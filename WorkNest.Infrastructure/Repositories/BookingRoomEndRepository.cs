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
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// End room (scripts MRQ_51 to MRQ_57): dbo.WN_BookingRoomEnds and the changes ending one room makes, plain SQL on its own connection
    /// like BookingEndRepository.
    /// Columns checked on SAC400 (read-only, 2026-12-14):
    ///   WN_BookingRoomEnds     Id, BookingId, BookingDetailId, EndDate date, Reason, DepositAction, DepositAmount, DepositInvoiceId, DepositAdjustmentId,
    ///                          State, ScheduleSnapshotJson, InvoiceResultJson, DoorResultJson, CreatedBy, CreatedOn, DoneOn, CancelledOn, CancelledByUserId
    ///   WN_BookingRoomSchedule Id, BookingId, BookingDetailId, RowNo, PeriodStart/End date, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType,
    ///                          DiscountValue, DiscountAmount, OfferDiscount (null), RentAfterDiscount, Tax, SecurityDeposit (null), Total, InvoiceId (null)
    ///   WN_BookingDetails      RoomStatus nvarchar, RoomEndDate date;  WN_Bookings SecurityDepositMonths int;  WN_Invoices SecurityDepositAmount
    ///   WN_BookingAttendants   AssignedTo date, RemovedOn date (ATT_03);  WN_AccessStatus IsEnabled, RevokedAt
    ///   WN_SecurityDepositAdjustments Kind, BookingRoomEndId, Status (MRQ_52)
    /// Every change to a room row changes the WN_BookingSchedule row with the same RowNo by the same amounts, in the same transaction.
    /// </summary>
    public sealed class BookingRoomEndRepository : IBookingRoomEndRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private const string LiveInvoice = "ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)";
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;
        private static volatile bool _removedOnChecked;
        private static volatile bool _hasRemovedOn;
        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        private readonly string _connectionString;

        public BookingRoomEndRepository(IConfiguration configuration)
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

        private static SqlCommand Cmd(string sql, SqlConnection c, SqlTransaction? tx = null) => new(sql, c, tx) { CommandTimeout = CommandTimeoutSeconds };
        private static string? Str(object? v) => v is null or DBNull ? null : v.ToString();
        private static int? Int(object? v) => v is null or DBNull ? null : Convert.ToInt32(v, CultureInfo.InvariantCulture);
        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static decimal? DecN(object? v) => v is null or DBNull ? null : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static object Db(object? v) => v ?? DBNull.Value;

        /// <summary>A transaction doomed by XACT_ABORT inside a procedure is already rolled back: its Connection is null then.</summary>
        private static async Task RollbackQuietlyAsync(SqlTransaction tx)
        {
            if (tx.Connection == null) return;
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
        }

        // ---- set-up check ------------------------------------------------------------------------------------------------------

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_BookingRoomEnds', N'U') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_SecurityDepositAdjustments', N'Kind') IS NOT NULL THEN 1 ELSE 0 END", c);
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        // ---- reads -------------------------------------------------------------------------------------------------------------

        public async Task<BookingRoomEndTarget?> GetTargetAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd(@"SELECT Id, BookingStatusId, BookingKind, StartOn, EndOn, SecurityDepositMonths
                FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @b AND IsDeleted = 0", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new BookingRoomEndTarget
            {
                BookingId = Convert.ToInt32(r["Id"]), StatusId = Convert.ToByte(r["BookingStatusId"]), BookingKind = Str(r["BookingKind"]),
                StartOn = r["StartOn"] is DateTime so ? so : null, EndOn = r["EndOn"] is DateTime eo ? eo : null,
                SecurityDepositMonths = Int(r["SecurityDepositMonths"]) ?? 0
            };
        }

        public async Task<IReadOnlyList<RoomEndInvoice>> GetInvoicesAsync(int bookingId, CancellationToken ct = default)
        {
            var list = new List<RoomEndInvoice>();
            await using var c = await OpenAsync(ct);
            // Combined invoice (CMB_02): by booking through the view, so a combined invoice is listed with this booking's own months.
            string source = await InvoiceCoverageSql.SourceAsync(c, ct);
            await using var cmd = Cmd($@"SELECT i.Id, i.InvoiceNumber, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.ApprovalStatus, i.StatusId, i.SecurityDepositAmount, i.CreatedOn
                FROM {source} i WITH (NOLOCK)
                WHERE i.BookingId = @b AND i.BillingPeriodStart IS NOT NULL AND i.BillingPeriodEnd IS NOT NULL
                  AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0
                ORDER BY i.BillingPeriodStart, i.Id", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new RoomEndInvoice(Convert.ToInt32(r["Id"]), Str(r["InvoiceNumber"]) ?? "", ((DateTime)r["BillingPeriodStart"]).Date, ((DateTime)r["BillingPeriodEnd"]).Date,
                    Dec(r["GrandTotal"]), Dec(r["PaidTotal"]), Str(r["ApprovalStatus"]), Convert.ToInt32(r["StatusId"]), Dec(r["SecurityDepositAmount"]),
                    r["CreatedOn"] is DateTime created ? created : null));
            return list;
        }

        private const string RoomRowColumns = @"s.Id, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
                s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total";

        private static BookingScheduleRow MapRow(SqlDataReader r) => new()
        {
            RowNo = Convert.ToInt32(r["RowNo"]),
            PeriodStart = ((DateTime)r["PeriodStart"]).Date, PeriodEnd = ((DateTime)r["PeriodEnd"]).Date,
            MonthFraction = Dec(r["MonthFraction"]), MonthlyRent = Dec(r["MonthlyRent"]), ServiceCharge = Dec(r["ServiceCharge"]),
            RoomRent = Dec(r["RoomRent"]), DiscountType = Str(r["DiscountType"]), DiscountValue = Dec(r["DiscountValue"]),
            DiscountAmount = Dec(r["DiscountAmount"]), OfferDiscount = DecN(r["OfferDiscount"]), RentAfterDiscount = Dec(r["RentAfterDiscount"]), Tax = Dec(r["Tax"]),
            SecurityDeposit = DecN(r["SecurityDeposit"]), Total = Dec(r["Total"])
        };

        public async Task<IReadOnlyList<BookingScheduleRow>> GetRoomRowsAsync(int bookingId, int bookingDetailId, CancellationToken ct = default)
        {
            var list = new List<BookingScheduleRow>();
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd($@"SELECT {RoomRowColumns}, i.Id AS LiveInvoiceId, i.InvoiceNumber
                FROM dbo.WN_BookingRoomSchedule s WITH (NOLOCK)
                LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId AND {LiveInvoice}
                WHERE s.BookingId = @b AND s.BookingDetailId = @d ORDER BY s.RowNo", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.AddWithValue("@d", bookingDetailId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = MapRow(r);
                row.InvoiceId = Int(r["LiveInvoiceId"]);
                row.InvoiceNumber = Str(r["InvoiceNumber"]);
                row.Locked = row.InvoiceId != null;
                row.IsShort = row.MonthFraction < 1m;
                row.Label = BookingScheduleMath.Label(row.PeriodStart, row.PeriodEnd);
                list.Add(row);
            }
            return list;
        }

        public async Task<(decimal Free, IReadOnlyList<SdaInvoiceOption> Invoices)> GetDepositAsync(int bookingId, CancellationToken ct = default)
        {
            decimal free = 0m;
            var invoices = new List<SdaInvoiceOption>();
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("dbo.WN_SDA_Context", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@AllowedLocationIds", SqlDbType.NVarChar, -1).Value = DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) free = Dec(r["DepositFree"]);
            if (await r.NextResultAsync(ct))
                while (await r.ReadAsync(ct))
                {
                    if (r["HasOpenRequest"] is bool open && open) continue;
                    invoices.Add(new SdaInvoiceOption(Convert.ToInt32(r["InvoiceId"]), Str(r["InvoiceNumber"]) ?? "", Dec(r["NetAmount"]), r["IsWht"] is bool w && w));
                }
            while (await r.NextResultAsync(ct)) { }   // the history and requests sets: drained, not used
            return (free, invoices);
        }

        // ---- audit -------------------------------------------------------------------------------------------------------------

        private static async Task SetAuditAsync(SqlConnection c, int? userId, string? email, CancellationToken ct)
        {
            try
            {
                await using var cmd = new SqlCommand("dbo.WN_Audit_SetSessionContext", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
                cmd.Parameters.AddWithValue("@UserId", Db(userId));
                cmd.Parameters.AddWithValue("@UserEmail", Db(email));
                cmd.Parameters.AddWithValue("@SourceApp", "WorkNest.API.BookingRoomEnd");
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch { /* the session context is best-effort, as everywhere else */ }
        }

        // ---- room rows and the combined row ------------------------------------------------------------------------------------

        /// <summary>The room row as stored, locked for the transaction; Invoiced = its invoice is live.</summary>
        private static async Task<(int Id, BookingScheduleRow Row, bool Invoiced)?> ReadRoomRowAsync(SqlConnection c, SqlTransaction tx, int bookingId, int detailId, int rowNo, CancellationToken ct)
        {
            await using var cmd = Cmd($@"SELECT {RoomRowColumns},
                    CAST(CASE WHEN s.InvoiceId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND {LiveInvoice}) THEN 1 ELSE 0 END AS BIT) AS Invoiced
                FROM dbo.WN_BookingRoomSchedule s WITH (UPDLOCK, HOLDLOCK)
                WHERE s.BookingId = @b AND s.BookingDetailId = @d AND s.RowNo = @RowNo", c, tx);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.AddWithValue("@d", detailId);
            cmd.Parameters.AddWithValue("@RowNo", rowNo);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return (Convert.ToInt32(r["Id"]), MapRow(r), (bool)r["Invoiced"]);
        }

        /// <summary>
        /// Adds <paramref name="sign"/> × the row's money to the WN_BookingSchedule row with the same BookingId and RowNo. Its period stays as it is
        /// (the other rooms continue). When adding and that row is missing, it is inserted from the room row.
        /// </summary>
        private static async Task AdjustCombinedRowAsync(SqlConnection c, SqlTransaction tx, int bookingId, int rowNo, BookingScheduleRow delta, int sign, bool ofr, CancellationToken ct)
        {
            await using var cmd = Cmd($@"UPDATE dbo.WN_BookingSchedule SET
                    MonthlyRent = MonthlyRent + @s * @MonthlyRent, ServiceCharge = ServiceCharge + @s * @ServiceCharge, RoomRent = RoomRent + @s * @RoomRent,
                    DiscountAmount = DiscountAmount + @s * @DiscountAmount, RentAfterDiscount = RentAfterDiscount + @s * @RentAfterDiscount, Tax = Tax + @s * @Tax,
                    SecurityDeposit = CASE WHEN SecurityDeposit IS NULL AND @SecurityDeposit = 0 THEN NULL ELSE ISNULL(SecurityDeposit, 0) + @s * @SecurityDeposit END,
                    Total = Total + @s * @Total{(ofr ? ", OfferDiscount = CASE WHEN OfferDiscount IS NULL AND @OfferDiscount = 0 THEN NULL ELSE ISNULL(OfferDiscount, 0) + @s * @OfferDiscount END" : "")}
                WHERE BookingId = @b AND RowNo = @RowNo;
                IF @@ROWCOUNT = 0 AND @s > 0
                    INSERT INTO dbo.WN_BookingSchedule (BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
                        DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId{(ofr ? ", OfferDiscount" : "")})
                    VALUES (@b, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge, @RoomRent, @DiscountType, @DiscountValue,
                        @DiscountAmount, @RentAfterDiscount, @Tax, NULLIF(@SecurityDeposit, 0), @Total, NULL{(ofr ? ", NULLIF(@OfferDiscount, 0)" : "")});", c, tx);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.AddWithValue("@RowNo", rowNo);
            cmd.Parameters.AddWithValue("@s", sign);
            cmd.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = delta.PeriodStart.Date;
            cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = delta.PeriodEnd.Date;
            cmd.Parameters.Add("@DiscountType", SqlDbType.NVarChar, 40).Value = delta.DiscountType ?? "Amount";
            AddMoney(cmd, delta);
            cmd.Parameters.Add("@SecurityDeposit", SqlDbType.Decimal).Value = delta.SecurityDeposit ?? 0m;
            cmd.Parameters.Add("@OfferDiscount", SqlDbType.Decimal).Value = delta.OfferDiscount ?? 0m;
            await cmd.ExecuteNonQueryAsync(ct);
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
        }

        /// <summary>Deletes the room row (only when its invoice is not live) and takes its money off the combined row. True when deleted.</summary>
        private static async Task<bool> DeleteRoomRowAsync(SqlConnection c, SqlTransaction tx, int bookingId, int detailId, int rowNo, bool ofr, CancellationToken ct)
        {
            var cur = await ReadRoomRowAsync(c, tx, bookingId, detailId, rowNo, ct);
            if (cur is not { } row || row.Invoiced) return false;
            await AdjustCombinedRowAsync(c, tx, bookingId, rowNo, row.Row, -1, ofr, ct);
            await using var cmd = Cmd("DELETE FROM dbo.WN_BookingRoomSchedule WHERE Id = @id", c, tx);
            cmd.Parameters.AddWithValue("@id", row.Id);
            await cmd.ExecuteNonQueryAsync(ct);
            return true;
        }

        /// <summary>Writes <paramref name="row"/> over the room row (InvoiceId kept unless <paramref name="clearInvoice"/>) and moves the combined row by the difference.</summary>
        private static async Task ReplaceRoomRowAsync(SqlConnection c, SqlTransaction tx, int bookingId, int roomRowId, BookingScheduleRow old, BookingScheduleRow row, bool clearInvoice, bool ofr, CancellationToken ct)
        {
            await AdjustCombinedRowAsync(c, tx, bookingId, row.RowNo, old, -1, ofr, ct);
            await using (var cmd = Cmd($@"UPDATE dbo.WN_BookingRoomSchedule SET PeriodStart = @PeriodStart, PeriodEnd = @PeriodEnd, MonthFraction = @MonthFraction,
                    MonthlyRent = @MonthlyRent, ServiceCharge = @ServiceCharge, RoomRent = @RoomRent, DiscountType = @DiscountType, DiscountValue = @DiscountValue,
                    DiscountAmount = @DiscountAmount, OfferDiscount = @OfferDiscount, RentAfterDiscount = @RentAfterDiscount, Tax = @Tax,
                    SecurityDeposit = @SecurityDeposit, Total = @Total{(clearInvoice ? ", InvoiceId = NULL" : "")}
                WHERE Id = @id", c, tx))
            {
                cmd.Parameters.AddWithValue("@id", roomRowId);
                AddRow(cmd, row);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await AdjustCombinedRowAsync(c, tx, bookingId, row.RowNo, row, +1, ofr, ct);
        }

        private static void AddRow(SqlCommand cmd, BookingScheduleRow row)
        {
            cmd.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = row.PeriodStart.Date;
            cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = row.PeriodEnd.Date;
            cmd.Parameters.Add("@DiscountType", SqlDbType.NVarChar, 40).Value = row.DiscountType ?? "Amount";
            AddMoney(cmd, row);
            cmd.Parameters.Add("@OfferDiscount", SqlDbType.Decimal).Value = Db(row.OfferDiscount);
            cmd.Parameters.Add("@SecurityDeposit", SqlDbType.Decimal).Value = Db(row.SecurityDeposit);
        }

        // ---- stop ----------------------------------------------------------------------------------------------------------------

        /// <summary>Held to the end of the stop transaction, so two ends of the same booking run one after the other.</summary>
        public const string LockBookingSql = "SELECT 1 FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE Id = @b;";

        /// <summary>1 when another room of the booking is not Ended (the last-room rule, as BookingRoomEndRules.Validate), else 0.</summary>
        public const string OtherLiveRoomSql = @"IF EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d JOIN dbo.WN_Bookings b ON b.IdGUID = d.BookingGuid
                WHERE b.Id = @b AND d.Id <> @d AND d.SpaceId IS NOT NULL AND ISNULL(d.IsDeleted, 0) = 0 AND ISNULL(d.RoomStatus, N'Active') <> N'Ended')
                SELECT 1 ELSE SELECT 0;";

        public async Task<(int EndId, int? DepositRequestId)> ApplyRoomStopAsync(RoomStopWrite w, CancellationToken ct = default)
        {
            string action = Normalise(w.Deposit.Action);
            await using var c = await OpenAsync(ct);
            bool ofr = await RentScheduleRepository.HasOfferColumnAsync(c, null, ct);
            await SetAuditAsync(c, w.UserId, null, ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                // 0. Lock the booking: a concurrent end of another room waits here, then sees this room Ended (the last-room re-check below).
                await using (var cmd = Cmd(LockBookingSql, c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", w.BookingId);
                    await cmd.ExecuteScalarAsync(ct);
                }

                // 1. The end row. A double submit hits UX_WN_BookingRoomEnds_Live (one live end per room).
                int endId;
                await using (var cmd = Cmd(@"DECLARE @ids TABLE (Id INT);
                    INSERT INTO dbo.WN_BookingRoomEnds (BookingId, BookingDetailId, EndDate, Reason, DepositAction, DepositAmount, DepositInvoiceId, State, ScheduleSnapshotJson, CreatedBy, CreatedOn)
                    OUTPUT INSERTED.Id INTO @ids
                    VALUES (@b, @d, @EndDate, @Reason, @Action, @Amount, @InvoiceId, 'Scheduled', @Snapshot, @UserId, @Now);
                    SELECT TOP 1 Id FROM @ids;", c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", w.BookingId);
                    cmd.Parameters.AddWithValue("@d", w.BookingDetailId);
                    cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = w.EndDate.Date;
                    cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = string.IsNullOrWhiteSpace(w.Reason) ? DBNull.Value : w.Reason.Trim();
                    cmd.Parameters.Add("@Action", SqlDbType.VarChar, 10).Value = action;
                    cmd.Parameters.Add("@Amount", SqlDbType.Decimal).Value = action == "Keep" ? 0m : w.Deposit.Amount;
                    cmd.Parameters["@Amount"].Precision = 18; cmd.Parameters["@Amount"].Scale = 2;
                    cmd.Parameters.AddWithValue("@InvoiceId", action == "Adjust" ? Db(w.Deposit.InvoiceId) : DBNull.Value);
                    cmd.Parameters.Add("@Snapshot", SqlDbType.NVarChar, -1).Value = w.SnapshotJson;
                    cmd.Parameters.AddWithValue("@UserId", Db(w.UserId));
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
                    object? v;
                    try { v = await cmd.ExecuteScalarAsync(ct); }
                    catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new BookingEndException(BookingRoomEndRules.AlreadyEnded); }
                    endId = Convert.ToInt32(v);
                }

                // 2. The room is Ended; it stays held through RoomEndDate (WN_BookingRooms frees it from the next day).
                await using (var cmd = Cmd(@"UPDATE dbo.WN_BookingDetails SET RoomStatus = N'Ended', RoomEndDate = @EndDate
                        WHERE Id = @d AND ISNULL(RoomStatus, N'Active') = N'Active'; SELECT @@ROWCOUNT;", c, tx))
                {
                    cmd.Parameters.AddWithValue("@d", w.BookingDetailId);
                    cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = w.EndDate.Date;
                    if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 0) throw new BookingEndException(BookingRoomEndRules.AlreadyEnded);
                }

                // 2b. The last-room rule again, under the lock: another room must still be held.
                await using (var cmd = Cmd(OtherLiveRoomSql, c, tx))
                {
                    cmd.Parameters.AddWithValue("@b", w.BookingId);
                    cmd.Parameters.AddWithValue("@d", w.BookingDetailId);
                    if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 0) throw new BookingEndException(BookingRoomEndRules.LastRoom);
                }

                // 3. The room's rows after the end date (un-invoiced only) and the row that holds the end date (cut), combined rows in step.
                foreach (var rowNo in w.Cut.DeleteRowNos.OrderBy(n => n))
                    await DeleteRoomRowAsync(c, tx, w.BookingId, w.BookingDetailId, rowNo, ofr, ct);
                if (w.Cut.CutRow is { } cutRow && await ReadRoomRowAsync(c, tx, w.BookingId, w.BookingDetailId, cutRow.RowNo, ct) is { } cur)
                    await ReplaceRoomRowAsync(c, tx, w.BookingId, cur.Id, cur.Row, cutRow, clearInvoice: false, ofr, ct);

                // 4. The deposit request, on the same transaction: a refusal undoes the whole stop.
                int? requestId = null;
                if (action is "Adjust" or "Refund")
                {
                    await using (var cmd = new SqlCommand("dbo.WN_SDA_Request_Create", c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds })
                    {
                        cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = w.BookingId;
                        cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = action == "Adjust" ? Db(w.Deposit.InvoiceId) : DBNull.Value;
                        cmd.Parameters.Add("@Remarks", SqlDbType.NVarChar, 500).Value = string.IsNullOrWhiteSpace(w.Reason) ? DBNull.Value : w.Reason.Trim();
                        cmd.Parameters.Add("@RequestedById", SqlDbType.Int).Value = w.UserId ?? 0;
                        cmd.Parameters.Add("@Kind", SqlDbType.NVarChar, 20).Value = action == "Adjust" ? "RoomEndAdjust" : "Refund";
                        var amount = cmd.Parameters.Add("@Amount", SqlDbType.Decimal);
                        amount.Precision = 18; amount.Scale = 2; amount.Value = w.Deposit.Amount;
                        cmd.Parameters.Add("@BookingRoomEndId", SqlDbType.Int).Value = endId;
                        // The proc returns the Pending list: ExecuteNonQuery reads past every result set (and surfaces an error raised after them).
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    await using (var cmd = Cmd("SELECT TOP 1 Id FROM dbo.WN_SecurityDepositAdjustments WHERE BookingRoomEndId = @e ORDER BY Id DESC", c, tx))
                    {
                        cmd.Parameters.AddWithValue("@e", endId);
                        requestId = Int(await cmd.ExecuteScalarAsync(ct));
                    }
                    await using (var cmd = Cmd("UPDATE dbo.WN_BookingRoomEnds SET DepositAdjustmentId = @a WHERE Id = @e", c, tx))
                    {
                        cmd.Parameters.AddWithValue("@e", endId);
                        cmd.Parameters.AddWithValue("@a", Db(requestId));
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                }

                await tx.CommitAsync(ct);
                return (endId, requestId);
            }
            catch (SqlException ex) when (ex.Number == 50000)
            {
                // A deposit rule refused (WN_SDA_Request_Create RAISERROR, re-thrown under XACT_ABORT): nothing of the stop stays.
                await RollbackQuietlyAsync(tx);
                throw new BookingEndException(ex.Message);
            }
            catch
            {
                await RollbackQuietlyAsync(tx);
                throw;
            }
        }

        private static string Normalise(string? action) =>
            string.Equals(action, "Adjust", StringComparison.OrdinalIgnoreCase) ? "Adjust"
            : string.Equals(action, "Refund", StringComparison.OrdinalIgnoreCase) ? "Refund"
            : "Keep";

        public async Task<int> DeleteRoomRowsAsync(int bookingId, int bookingDetailId, IReadOnlyCollection<int> rowNos, CancellationToken ct = default)
        {
            if (rowNos.Count == 0) return 0;
            await using var c = await OpenAsync(ct);
            bool ofr = await RentScheduleRepository.HasOfferColumnAsync(c, null, ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                int deleted = 0;
                foreach (var rowNo in rowNos.Distinct().OrderBy(n => n))
                    if (await DeleteRoomRowAsync(c, tx, bookingId, bookingDetailId, rowNo, ofr, ct)) deleted++;
                await tx.CommitAsync(ct);
                return deleted;
            }
            catch { await RollbackQuietlyAsync(tx); throw; }
        }

        // ---- undo ----------------------------------------------------------------------------------------------------------------

        public async Task<string?> GetTakenRoomAsync(int endId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            return await SpaceHoldCheck.ForRoomEndAsync(c, null, endId, ct);
        }

        public async Task UndoRoomStopAsync(int endId, int? userId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            bool ofr = await RentScheduleRepository.HasOfferColumnAsync(c, null, ct);
            await SetAuditAsync(c, userId, null, ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                int bookingId, detailId; string? snapshot;
                await using (var cmd = Cmd("SELECT BookingId, BookingDetailId, ScheduleSnapshotJson FROM dbo.WN_BookingRoomEnds WITH (UPDLOCK, HOLDLOCK) WHERE Id = @id AND State = 'Scheduled'", c, tx))
                {
                    cmd.Parameters.AddWithValue("@id", endId);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) throw new BookingEndException(BookingEndService.AlreadyCarriedOut);
                    bookingId = Convert.ToInt32(r["BookingId"]);
                    detailId = Convert.ToInt32(r["BookingDetailId"]);
                    snapshot = Str(r["ScheduleSnapshotJson"]);
                }

                // Still free for the rest of the booking? Under the same locks a new booking takes, before the room is held again.
                if (await SpaceHoldCheck.ForRoomEndAsync(c, tx, endId, ct) is string taken)
                    throw new BookingEndException(BookingEndService.SpaceTakenMessage(taken));

                await using (var cmd = Cmd("UPDATE dbo.WN_BookingDetails SET RoomStatus = N'Active', RoomEndDate = NULL WHERE Id = @d", c, tx))
                {
                    cmd.Parameters.AddWithValue("@d", detailId);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                // The snapshot rows that are now missing or un-invoiced come back (InvoiceId cleared, as End booking's undo); invoiced rows stay.
                var rows = string.IsNullOrWhiteSpace(snapshot) ? new List<BookingScheduleRow>() : JsonSerializer.Deserialize<List<BookingScheduleRow>>(snapshot!, Json) ?? new();
                foreach (var row in rows.OrderBy(x => x.RowNo))
                {
                    var cur = await ReadRoomRowAsync(c, tx, bookingId, detailId, row.RowNo, ct);
                    if (cur is { } existing)
                    {
                        if (existing.Invoiced) continue;
                        await ReplaceRoomRowAsync(c, tx, bookingId, existing.Id, existing.Row, row, clearInvoice: true, ofr, ct);
                        continue;
                    }
                    await using (var cmd = Cmd(@"INSERT INTO dbo.WN_BookingRoomSchedule (BookingId, BookingDetailId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge,
                            RoomRent, DiscountType, DiscountValue, DiscountAmount, OfferDiscount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId)
                        VALUES (@b, @d, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge,
                            @RoomRent, @DiscountType, @DiscountValue, @DiscountAmount, @OfferDiscount, @RentAfterDiscount, @Tax, @SecurityDeposit, @Total, NULL)", c, tx))
                    {
                        cmd.Parameters.AddWithValue("@b", bookingId);
                        cmd.Parameters.AddWithValue("@d", detailId);
                        cmd.Parameters.AddWithValue("@RowNo", row.RowNo);
                        AddRow(cmd, row);
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    await AdjustCombinedRowAsync(c, tx, bookingId, row.RowNo, row, +1, ofr, ct);
                }

                await using (var cmd = Cmd("UPDATE dbo.WN_BookingRoomEnds SET State = 'Cancelled', CancelledOn = @Now, CancelledByUserId = @u WHERE Id = @id", c, tx))
                {
                    cmd.Parameters.AddWithValue("@id", endId);
                    cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
                    cmd.Parameters.AddWithValue("@u", Db(userId));
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch { await RollbackQuietlyAsync(tx); throw; }
        }

        // ---- invoice result ------------------------------------------------------------------------------------------------------

        public async Task SaveInvoiceResultAsync(int endId, string json, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd("UPDATE dbo.WN_BookingRoomEnds SET InvoiceResultJson = @inv WHERE Id = @id", c);
            cmd.Parameters.AddWithValue("@id", endId);
            cmd.Parameters.Add("@inv", SqlDbType.NVarChar, -1).Value = json;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task<string?> GetInvoiceResultAsync(int endId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd("SELECT InvoiceResultJson FROM dbo.WN_BookingRoomEnds WITH (NOLOCK) WHERE Id = @id", c);
            cmd.Parameters.AddWithValue("@id", endId);
            return Str(await cmd.ExecuteScalarAsync(ct));
        }

        // ---- ends ----------------------------------------------------------------------------------------------------------------

        private const string EndColumns = "Id, BookingId, BookingDetailId, EndDate, State, CreatedOn, DepositAction, DepositAmount, DepositAdjustmentId";

        private static BookingRoomEndRecord MapEnd(SqlDataReader r) =>
            new(Convert.ToInt32(r["Id"]), Convert.ToInt32(r["BookingId"]), Convert.ToInt32(r["BookingDetailId"]), ((DateTime)r["EndDate"]).Date,
                Str(r["State"]) ?? "", (DateTime)r["CreatedOn"], Str(r["DepositAction"]) ?? "Keep", Dec(r["DepositAmount"]), Int(r["DepositAdjustmentId"]));

        private async Task<List<BookingRoomEndRecord>> ReadEndsAsync(string where, Action<SqlCommand> bind, CancellationToken ct)
        {
            var list = new List<BookingRoomEndRecord>();
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd($"SELECT {EndColumns} FROM dbo.WN_BookingRoomEnds WITH (NOLOCK) WHERE {where} ORDER BY Id", c);
            bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(MapEnd(r));
            return list;
        }

        public async Task<BookingRoomEndRecord?> GetEndAsync(int endId, CancellationToken ct = default) =>
            (await ReadEndsAsync("Id = @id", c => c.Parameters.AddWithValue("@id", endId), ct)).FirstOrDefault();

        public async Task<IReadOnlyList<BookingRoomEndRecord>> GetEndsAsync(int bookingId, CancellationToken ct = default) =>
            await ReadEndsAsync("BookingId = @b", c => c.Parameters.AddWithValue("@b", bookingId), ct);

        public async Task<IReadOnlyList<BookingRoomEndRecord>> GetDueEndsAsync(DateTime today, CancellationToken ct = default) =>
            await ReadEndsAsync("State = 'Scheduled' AND (EndDate < @today OR (EndDate = @today AND CAST(CreatedOn AS DATE) = @today))",
                c => c.Parameters.Add("@today", SqlDbType.Date).Value = today.Date, ct);

        public async Task MarkDoneAsync(int endId, string doorResultJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd("UPDATE dbo.WN_BookingRoomEnds SET State = 'Done', DoneOn = @Now, DoorResultJson = @door WHERE Id = @id AND State = 'Scheduled'", c);
            cmd.Parameters.AddWithValue("@id", endId);
            cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
            cmd.Parameters.Add("@door", SqlDbType.NVarChar, -1).Value = doorResultJson;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task<bool> SupersedeAsync(int endId, string resultJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd(@"UPDATE dbo.WN_BookingRoomEnds SET State = 'Cancelled', CancelledOn = @Now, DoorResultJson = @json
                WHERE Id = @id AND State = 'Scheduled'; SELECT @@ROWCOUNT;", c);
            cmd.Parameters.AddWithValue("@id", endId);
            cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = BusinessClock.Default.Now;
            cmd.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = resultJson;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
        }

        public async Task<string?> GetDepositRequestStatusAsync(int adjustmentId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd("SELECT Status FROM dbo.WN_SecurityDepositAdjustments WITH (NOLOCK) WHERE Id = @id", c);
            cmd.Parameters.AddWithValue("@id", adjustmentId);
            return Str(await cmd.ExecuteScalarAsync(ct));
        }

        // ---- people of the room --------------------------------------------------------------------------------------------------

        public async Task EndRoomAssignmentsAsync(int bookingDetailId, DateTime endDate, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            if (!_removedOnChecked)
            {
                await using var chk = Cmd("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_BookingAttendants', N'RemovedOn') IS NOT NULL THEN 1 ELSE 0 END", c);
                _hasRemovedOn = Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) == 1;
                _removedOnChecked = true;
            }
            // As SoftRemoveAttendantFromBookingDbAsync, keyed to the end date: the removal day is remembered, the last day on the room is the day before.
            string sql = (_hasRemovedOn
                    ? @"UPDATE dbo.WN_BookingAttendants SET RemovedOn = @EndDate
                        WHERE BookingDetailId = @d AND (AssignedTo IS NULL OR AssignedTo >= @EndDate);
                    "
                    : "")
                + @"UPDATE dbo.WN_BookingAttendants SET AssignedTo = DATEADD(day, -1, @EndDate)
                    WHERE BookingDetailId = @d AND (AssignedTo IS NULL OR AssignedTo >= @EndDate);
                    UPDATE dbo.WN_AccessStatus SET IsEnabled = 0, RevokedAt = SYSUTCDATETIME() WHERE BookingDetailId = @d;";
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                await using (var cmd = Cmd(sql, c, tx))
                {
                    cmd.Parameters.AddWithValue("@d", bookingDetailId);
                    cmd.Parameters.Add("@EndDate", SqlDbType.Date).Value = endDate.Date;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch { await RollbackQuietlyAsync(tx); throw; }
        }

        public async Task<bool> IsRoomEndedAsync(int bookingDetailId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingRoomEnds WITH (NOLOCK) WHERE BookingDetailId = @d AND State = 'Done') THEN 1 ELSE 0 END", c);
            cmd.Parameters.AddWithValue("@d", bookingDetailId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }
    }
}
