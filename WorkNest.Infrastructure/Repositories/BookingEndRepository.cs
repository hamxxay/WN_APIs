using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingEnds;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// End booking (script BE_01): dbo.WN_BookingEnds and the changes an end makes, plain SQL on its own connection.
    /// Columns checked on SAC400 (read-only, 2026-12-05):
    ///   WN_Bookings        Id, CustomerCode nvarchar(40), BookingStatusId tinyint, EndOn datetime2, BookingKind nvarchar(40), IsDeleted bit, UpdatedOn, UpdatedById
    ///   WN_Invoices        Id, InvoiceNumber, BookingId, BillingPeriodStart/End datetime, GrandTotal, PaidTotal, StatusId tinyint, ApprovalStatus nvarchar(100), InvoiceTypeId, IsCustom
    ///   WN_BookingSchedule Id, BookingId, RowNo, PeriodStart/PeriodEnd date, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount,
    ///                      RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId (+ TRF_02 Paid*, TransferCredit, TransferSettled; OfferDiscount)
    ///   WN_HIK_FpVault / WN_HIK_FaceVault / WN_HIK_Users   employee_no nvarchar(64) (their deletion lives in IDbRepository, not here)
    ///   procedures: WN_Invoices_DeleteUnapproved(@InvoiceId, @UserId), WN_Invoices_CancelById(@Id, @UpdatedBy),
    ///               WN_Audit_SetSessionContext(@UserId, @UserEmail, @SourceApp), WN_Bookings_UpdateStatus(@Id, @BookingStatusId, @UpdatedById)
    /// </summary>
    public sealed class BookingEndRepository : IBookingEndRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private readonly string _connectionString;

        public BookingEndRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            return c;
        }

        private static SqlCommand Proc(string name, SqlConnection c, SqlTransaction? tx = null) => new(name, c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
        private static string? Str(object? v) => v is null or DBNull ? null : v.ToString();
        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static object Db(object? v) => v ?? DBNull.Value;

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        // ---- reads -------------------------------------------------------------------------------------------------------------

        public async Task<BookingEndTarget?> GetTargetAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_Bookings_GetEndTarget", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new BookingEndTarget
            {
                BookingId = Convert.ToInt32(r["Id"]), StatusId = Convert.ToByte(r["BookingStatusId"]), BookingKind = Str(r["BookingKind"]),
                StartOn = r["StartOn"] is DateTime so ? so : null, EndOn = r["EndOn"] is DateTime eo ? eo : null, CustomerCode = Str(r["CustomerCode"]) ?? ""
            };
        }

        public async Task<bool> CustomerHasOtherActiveBookingAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_Bookings_CustomerHasOtherActive", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.Add("@today", SqlDbType.Date).Value = BusinessClock.Default.Today;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<IReadOnlyList<BookingEndInvoice>> GetInvoicesAsync(int bookingId, CancellationToken ct = default)
        {
            var list = new List<BookingEndInvoice>();
            await using var c = await OpenAsync(ct);
            // Combined invoice (CMB_02): by booking through the view, so a combined invoice is listed with this booking's own months.
            await using var cmd = Proc("dbo.WN_BookingEnds_GetInvoices", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new BookingEndInvoice(Convert.ToInt32(r["Id"]), Str(r["InvoiceNumber"]) ?? "", ((DateTime)r["BillingPeriodStart"]).Date, ((DateTime)r["BillingPeriodEnd"]).Date,
                    Dec(r["GrandTotal"]), Dec(r["PaidTotal"]), Str(r["ApprovalStatus"]), Convert.ToInt32(r["StatusId"])));
            return list;
        }

        public async Task<BookingEndRecord?> GetOpenEndAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingEnds_GetOpen", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? Map(r) : null;
        }

        public async Task<IReadOnlyList<BookingEndRecord>> GetDueEndsAsync(DateTime today, CancellationToken ct = default)
        {
            var list = new List<BookingEndRecord>();
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingEnds_GetDue", c);
            cmd.Parameters.Add("@today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(Map(r));
            return list;
        }

        private static BookingEndRecord Map(SqlDataReader r) =>
            new(Convert.ToInt32(r["Id"]), Convert.ToInt32(r["BookingId"]), ((DateTime)r["EndDate"]).Date, Str(r["State"]) ?? "", (DateTime)r["RequestedOn"],
                r["RequestedByUserId"] is DBNull ? null : Convert.ToInt32(r["RequestedByUserId"]));

        // ---- invoices ----------------------------------------------------------------------------------------------------------

        private static async Task SetAuditAsync(SqlConnection c, int? userId, string? email, CancellationToken ct)
        {
            try
            {
                await using var cmd = new SqlCommand("dbo.WN_Audit_SetSessionContext", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
                cmd.Parameters.AddWithValue("@UserId", Db(userId));
                cmd.Parameters.AddWithValue("@UserEmail", Db(email));
                cmd.Parameters.AddWithValue("@SourceApp", "WorkNest.API.BookingEnd");
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch { /* the session context is best-effort, as everywhere else */ }
        }

        public async Task DeleteUnapprovedInvoiceAsync(int invoiceId, int? userId, string? email, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await SetAuditAsync(c, userId, email, ct);
            await using var cmd = new SqlCommand("dbo.WN_Invoices_DeleteUnapproved", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            cmd.Parameters.AddWithValue("@UserId", Db(userId));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task CancelInvoiceAsync(int invoiceId, int? userId, string? email, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await SetAuditAsync(c, userId, email, ct);
            await using var cmd = new SqlCommand("dbo.WN_Invoices_CancelById", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue("@Id", invoiceId);
            cmd.Parameters.AddWithValue("@UpdatedBy", Db(userId));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // ---- stop / undo -------------------------------------------------------------------------------------------------------

        public async Task<int> ApplyStopAsync(int bookingId, DateTime endDate, ScheduleCut cut, string snapshotJson, string reason, int? userId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await SetAuditAsync(c, userId, null, ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                int endId;
                await using (var cmd = Proc("dbo.WN_BookingEnds_Insert", c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = endDate.Date;
                    cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = string.IsNullOrWhiteSpace(reason) ? DBNull.Value : reason.Trim();
                    cmd.Parameters.AddWithValue("@UserId", Db(userId));
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
                    cmd.Parameters.Add("@Snapshot", SqlDbType.NVarChar, -1).Value = snapshotJson;
                    object? v;
                    // A double submit: the second insert hits UX_WN_BookingEnds_Open (one Scheduled end per booking).
                    try { v = await cmd.ExecuteScalarAsync(ct); }
                    catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new BookingEndException(BookingEndService.AlreadyScheduled); }
                    if (v is null or DBNull) throw new InvalidOperationException("The booking was not found.");
                    endId = Convert.ToInt32(v);
                }

                // EndOn moves to the end date and keeps its time of day; an open-ended booking (EndOn NULL) gets the end date itself.
                await using (var cmd = Proc("dbo.WN_Bookings_MoveEndOn", c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = endDate.Date;
                    cmd.Parameters.AddWithValue("@UserId", Db(userId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                if (cut.DeleteRowNos.Count > 0)
                {
                    string rowNos = string.Join(",", cut.DeleteRowNos.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
                    // Un-invoiced rows: no invoice, or one that is cancelled / deleted (as GetRowsAsync and CutSchedule see them).
                    await using var cmd = Proc("dbo.WN_BookingSchedule_DeleteUninvoicedRows", c, tx);   // returns the count; not needed here
                    cmd.Parameters.Add("@RowNos", SqlDbType.VarChar, -1).Value = rowNos;
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                if (cut.CutRow is { } row)
                {
                    await using var cmd = Proc("dbo.WN_BookingSchedule_CutRow", c, tx);   // a transfer-settled row stays
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    cmd.Parameters.AddWithValue("@RowNo", row.RowNo);
                    cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = row.PeriodEnd.Date;
                    AddMoney(cmd, row);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return endId;
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }

        private static void AddMoney(SqlCommand cmd, BookingScheduleRow row)
        {
            cmd.Parameters.Add("@MonthFraction", SqlDbType.Decimal).Value = row.MonthFraction;
            cmd.Parameters.Add("@MonthlyRent", SqlDbType.Decimal).Value = row.MonthlyRent;
            cmd.Parameters.Add("@ServiceCharge", SqlDbType.Decimal).Value = row.ServiceCharge;
            cmd.Parameters.Add("@RoomRent", SqlDbType.Decimal).Value = row.RoomRent;
            cmd.Parameters.Add("@DiscountValue", SqlDbType.Decimal).Value = row.DiscountValue;
            cmd.Parameters.Add("@DiscountAmount", SqlDbType.Decimal).Value = row.DiscountAmount;
            cmd.Parameters.Add("@RentAfterDiscount", SqlDbType.Decimal).Value = row.RentAfterDiscount;
            cmd.Parameters.Add("@Tax", SqlDbType.Decimal).Value = row.Tax;
            cmd.Parameters.Add("@Total", SqlDbType.Decimal).Value = row.Total;
            cmd.Parameters.Add("@OfferDiscount", SqlDbType.Decimal).Value = Db(row.OfferDiscount);
        }

        public async Task<string?> GetTakenSpaceAsync(int endId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            return await SpaceHoldCheck.ForBookingEndAsync(c, null, endId, ct);
        }

        public async Task UndoStopAsync(int endId, int? userId, bool restoreEndOn, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await SetAuditAsync(c, userId, null, ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                int bookingId; DateTime endDate; DateTime? previousEndOn; string? snapshot;
                await using (var cmd = Proc("dbo.WN_BookingEnds_GetScheduledForUndo", c, tx))
                {
                    cmd.Parameters.AddWithValue("@id", endId);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    // Completed or cancelled by someone else since the service read it (a cancel race): 400, not 500.
                    if (!await r.ReadAsync(ct)) throw new BookingEndException(BookingEndService.NoScheduledEnd);
                    bookingId = Convert.ToInt32(r["BookingId"]);
                    endDate = ((DateTime)r["EndDate"]).Date;
                    previousEndOn = r["PreviousEndOn"] is DateTime p ? p : null;
                    snapshot = Str(r["ScheduleSnapshotJson"]);
                }

                // EndOn goes back only while it is still the end date: an EndOn changed after scheduling (an extension, say) is kept,
                // and so is the schedule that change made.
                int restored = 0;
                if (restoreEndOn && await SpaceHoldCheck.ForBookingEndAsync(c, tx, endId, ct) is string taken)
                    throw new BookingEndException(BookingEndService.SpaceTakenMessage(taken));
                if (restoreEndOn)
                    await using (var cmd = Proc("dbo.WN_Bookings_RestoreEndOn", c, tx))
                    {
                        cmd.Parameters.AddWithValue("@b", bookingId);
                        cmd.Parameters.Add("@e", SqlDbType.DateTime2).Value = Db(previousEndOn);
                        cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = endDate;
                        cmd.Parameters.AddWithValue("@u", Db(userId));
                        restored = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
                    }

                var rows = restored == 0 || string.IsNullOrWhiteSpace(snapshot) ? new List<BookingScheduleRow>() : JsonSerializer.Deserialize<List<BookingScheduleRow>>(snapshot!, Json) ?? new();
                foreach (var row in rows.OrderBy(x => x.RowNo))
                {
                    // A snapshot row comes back over an un-invoiced row (InvoiceId cleared), or is added when missing (dbo.WN_BookingSchedule_RestoreRow).
                    await using var cmd = Proc("dbo.WN_BookingSchedule_RestoreRow", c, tx);
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    cmd.Parameters.AddWithValue("@RowNo", row.RowNo);
                    cmd.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = row.PeriodStart.Date;
                    cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = row.PeriodEnd.Date;
                    cmd.Parameters.Add("@DiscountType", SqlDbType.NVarChar, 40).Value = row.DiscountType ?? "Amount";
                    cmd.Parameters.Add("@SecurityDeposit", SqlDbType.Decimal).Value = Db(row.SecurityDeposit);
                    AddMoney(cmd, row);
                    cmd.Parameters.Add("@PaidRent", SqlDbType.Decimal).Value = Db(row.PaidRent);
                    cmd.Parameters.Add("@PaidServiceCharge", SqlDbType.Decimal).Value = Db(row.PaidServiceCharge);
                    cmd.Parameters.Add("@PaidTax", SqlDbType.Decimal).Value = Db(row.PaidTax);
                    cmd.Parameters.Add("@TransferCredit", SqlDbType.Decimal).Value = Db(row.TransferCredit);
                    cmd.Parameters.Add("@TransferSettled", SqlDbType.Bit).Value = row.TransferSettled ? 1 : DBNull.Value;
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await using (var cmd = Proc("dbo.WN_BookingEnds_Cancel", c, tx))
                {
                    cmd.Parameters.AddWithValue("@id", endId);
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
                    cmd.Parameters.AddWithValue("@u", Db(userId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }

        // ---- invoice result, rows of removed invoices, list badge ---------------------------------------------------------------

        public async Task SaveInvoiceResultAsync(int endId, string invoiceResultJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingEnds_SaveInvoiceResult", c);
            cmd.Parameters.AddWithValue("@id", endId);
            cmd.Parameters.Add("@inv", SqlDbType.NVarChar, -1).Value = invoiceResultJson;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task<string?> GetInvoiceResultAsync(int endId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingEnds_GetInvoiceResult", c);
            cmd.Parameters.AddWithValue("@id", endId);
            return Str(await cmd.ExecuteScalarAsync(ct));
        }

        public async Task<int> DeleteScheduleRowsAsync(int bookingId, IReadOnlyCollection<int> rowNos, CancellationToken ct = default)
        {
            if (rowNos.Count == 0) return 0;
            await using var c = await OpenAsync(ct);
            string ids = string.Join(",", rowNos.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            await using var cmd = Proc("dbo.WN_BookingSchedule_DeleteUninvoicedRows", c);   // un-invoiced, not transfer-settled rows; returns the count
            cmd.Parameters.Add("@RowNos", SqlDbType.VarChar, -1).Value = ids;
            cmd.Parameters.AddWithValue("@b", bookingId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        public async Task<IReadOnlyDictionary<int, DateTime>> GetScheduledEndDatesAsync(IEnumerable<int> bookingIds, CancellationToken ct = default)
        {
            var result = new Dictionary<int, DateTime>();
            var ids = bookingIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            string list = string.Join(",", ids.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            await using var c = await OpenAsync(ct);
            // Before BE_01 the table does not exist: no row, no error (the procedure checks for it).
            await using var cmd = Proc("dbo.WN_BookingEnds_GetScheduledEndDates", c);
            cmd.Parameters.Add("@Ids", SqlDbType.VarChar, -1).Value = list;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                result[Convert.ToInt32(r["BookingId"])] = ((DateTime)r["EndDate"]).Date;
            return result;
        }

        public async Task<IReadOnlyDictionary<int, string?>> GetBookingKindsAsync(IEnumerable<int> bookingIds, CancellationToken ct = default)
        {
            var result = new Dictionary<int, string?>();
            var ids = bookingIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            string list = string.Join(",", ids.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_Bookings_GetKinds", c);
            cmd.Parameters.Add("@Ids", SqlDbType.VarChar, -1).Value = list;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) result[Convert.ToInt32(r["Id"])] = Str(r["BookingKind"]);
            return result;
        }

        // ---- completion --------------------------------------------------------------------------------------------------------

        public async Task<bool> SupersedeAsync(int endId, string resultJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingEnds_Supersede", c);
            cmd.Parameters.AddWithValue("@id", endId);
            cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
            cmd.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = resultJson;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
        }

        public async Task MarkDoneAsync(int endId, string? invoiceResultJson, string doorResultJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using (var who = Proc("dbo.WN_BookingEnds_GetRequestedBy", c))
            {
                who.Parameters.AddWithValue("@id", endId);
                var u = await who.ExecuteScalarAsync(ct);
                await SetAuditAsync(c, u is null or DBNull ? null : Convert.ToInt32(u), null, ct);
            }
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                int bookingId; int? userId;
                await using (var cmd = Proc("dbo.WN_BookingEnds_MarkDone", c, tx))
                {
                    cmd.Parameters.AddWithValue("@id", endId);
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
                    cmd.Parameters.Add("@inv", SqlDbType.NVarChar, -1).Value = Db(invoiceResultJson);
                    cmd.Parameters.Add("@door", SqlDbType.NVarChar, -1).Value = doorResultJson;
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) { await r.CloseAsync(); await tx.RollbackAsync(ct); return; }   // already done or cancelled: nothing to do
                    bookingId = Convert.ToInt32(r["BookingId"]);
                    userId = r["UserId"] is DBNull ? null : Convert.ToInt32(r["UserId"]);
                }
                // Only an active booking becomes Ended (as WN_Bookings_UpdateStatus, plus the guard): a transfer or cancellation made
                // meanwhile keeps its status.
                await using (var cmd = Proc("dbo.WN_Bookings_SetEndedIfActive", c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", bookingId);
                    cmd.Parameters.AddWithValue("@u", Db(userId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }
    }
}
