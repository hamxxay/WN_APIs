using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// A booking's rent table (script CQ_01_rent_schedule): dbo.WN_BookingSchedule and dbo.WN_BookingScheduleChanges, plain SQL on its own
    /// connection. <see cref="IsSetUpAsync"/> asks OBJECT_ID once (a yes is kept, a no is re-checked every minute) so every booking keeps its
    /// old behaviour on a server where CQ_01 has not run. A row is "invoiced" while its InvoiceId points at a live invoice (StatusId not 5 / 40 / 86).
    /// </summary>
    public sealed class RentScheduleBookingRepository : IRentScheduleBookingRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private readonly string _connectionString;

        public RentScheduleBookingRepository(IConfiguration configuration)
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
        private static int? Int(object? v) => v is null or DBNull ? null : Convert.ToInt32(v, CultureInfo.InvariantCulture);
        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static DateTime? Utc(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;

        // ---- set-up check ------------------------------------------------------------------------------------------------------

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            bool ok = await TablesExistAsync(c, null, ct);
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        private static async Task<bool> TablesExistAsync(SqlConnection c, SqlTransaction? tx, CancellationToken ct)
        {
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_QuotationSchedule', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingScheduleChanges', N'U') IS NOT NULL THEN 1 ELSE 0 END", c, tx) { CommandTimeout = CommandTimeoutSeconds };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        // ---- TRF_02 columns (space transfer) ------------------------------------------------------------------------------------

        private static decimal? DecN(object? v) => v is null or DBNull ? null : Convert.ToDecimal(v, CultureInfo.InvariantCulture);

        // ---- booking facts -----------------------------------------------------------------------------------------------------

        public async Task<BookingBillingInfo?> GetBillingInfoAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            BookingBillingInfo? info = null;
            await using (var cmd = new SqlCommand("dbo.WN_GetBookingInvoiceDetails", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.AddWithValue("@BookingId", bookingId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    var cols = new HashSet<string>(Enumerable.Range(0, r.FieldCount).Select(r.GetName), StringComparer.OrdinalIgnoreCase);
                    object? V(string n) => cols.Contains(n) ? r[n] : null;
                    info = new BookingBillingInfo
                    {
                        BookingId = bookingId,
                        UserId = Int(V("UserId")) ?? 0,
                        StartOn = V("StartOn") is DateTime so ? so : null,
                        EndOn = V("EndOn") is DateTime eo ? eo : null,
                        MonthlyRent = Dec(V("MonthlyRent")),
                        SubtotalAmount = Dec(V("SubtotalAmount")),
                        TotalAmount = Dec(V("TotalAmount")),
                        DiscountAmount = Dec(V("DiscountAmount")),
                        DiscountPercentage = Dec(V("DiscountPercentage")),
                        BillingPeriodMonths = Int(V("BillingPeriodMonths")) is > 0 and var bpm ? bpm : 3,
                        SecurityDepositRequired = Dec(V("SecurityDepositRequired")),
                        ResolvedSecurityDeposit = Dec(V("ResolvedSecurityDeposit")),
                        Seats = Int(V("SpaceCapacity")) is > 0 and var seats ? seats : 1,
                        SupportRate = Dec(V("PerSeatSupportRate")) is > 0m and var rate ? rate : 2000m,
                        TaxPercent = V("AppliedTaxPercentage") is null or DBNull ? 16m : Dec(V("AppliedTaxPercentage")),
                        SpaceName = Str(V("SpaceName")),
                        SpaceTypeName = Str(V("SpaceTypeName")),
                        CategoryCode = Str(V("CategoryCode")),
                        CustomerName = Str(V("CustomerName")),
                        RentAccountId = Int(V("RentAccountId")), SecurityReceivedId = Int(V("SecurityReceivedId")),
                        ServicesIncomeId = Int(V("ServicesIncomeId")), SalesTaxId = Int(V("SalesTaxId")), AccountReceivableId = Int(V("AccountReceivableId"))
                    };
                }
            }
            if (info == null) return null;
            await using (var cmd = Proc("dbo.WN_Bookings_GetLocation", c))
            {
                cmd.Parameters.AddWithValue("@b", bookingId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) { info.LocationId = Int(r[0]); info.LocationName = Str(r[1]); }
            }
            info.Offer = await OfferSnapshotStore.ReadOneAsync(c, OfferEntity.Booking, bookingId, ct);   // null without an offer / before OFFER_01
            if (await TransferCreditStore.IsAvailableAsync(c, null, ct))
                info.TransferCreditBalance = await TransferCreditStore.GetBalanceAsync(c, null, bookingId, ct);
            return info;
        }

        public async Task<IReadOnlyDictionary<int, BookingBillingTerms>> GetBillingTermsAsync(IReadOnlyCollection<int> bookingIds, CancellationToken ct = default)
        {
            var result = new Dictionary<int, BookingBillingTerms>();
            var ids = bookingIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            await using var c = await OpenAsync(ct);
            foreach (var chunk in ids.Chunk(100))
            {
                await using var cmd = new SqlCommand { Connection = c, CommandTimeout = CommandTimeoutSeconds };
                cmd.CommandText = string.Concat(chunk.Select((_, i) => $"EXEC dbo.WN_GetBookingInvoiceDetails @BookingId = @b{i};\n"));
                for (int i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue("@b" + i, chunk[i]);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                do   // one result set per booking (empty when it does not exist)
                {
                    while (await r.ReadAsync(ct))
                        result[Convert.ToInt32(r["BookingId"])] = new BookingBillingTerms(
                            r["AppliedTaxPercentage"] is null or DBNull ? 16m : Dec(r["AppliedTaxPercentage"]), Dec(r["DiscountPercentage"]), Dec(r["DiscountAmount"]));
                } while (await r.NextResultAsync(ct));
            }
            return result;
        }

        public async Task<IReadOnlyList<InvoicedPeriod>> GetInvoicedPeriodsAsync(int bookingId, CancellationToken ct = default)
        {
            var list = new List<InvoicedPeriod>();
            await using var c = await OpenAsync(ct);
            // Combined invoice (CMB_02): by booking through the view; a combined invoice gives this booking's own months and, from its
            // share row, its own figures, never the whole invoice's (dbo.WN_BookingSchedule_GetInvoicedPeriods, SQLMOVE_22).
            await using var cmd = Proc("dbo.WN_BookingSchedule_GetInvoicedPeriods", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new InvoicedPeriod
                {
                    InvoiceId = Convert.ToInt32(r["Id"]), InvoiceNumber = Str(r["InvoiceNumber"]),
                    Start = ((DateTime)r["BillingPeriodStart"]).Date, End = ((DateTime)r["BillingPeriodEnd"]).Date,
                    SubTotal = Dec(r["SubTotal"]), DiscountTotal = Dec(r["DiscountTotal"]), TaxTotal = Dec(r["TaxTotal"]),
                    ServiceCharges = Dec(r["ServiceCharges"]), SecurityDeposit = Dec(r["SecurityDepositAmount"]), GrandTotal = Dec(r["GrandTotal"]),
                    Months = 0m
                });
            return list;
        }

        public async Task<IReadOnlyDictionary<int, InvoicePayment>> GetInvoicePaymentsAsync(int bookingId, CancellationToken ct = default)
        {
            var map = new Dictionary<int, InvoicePayment>();
            try
            {
                await using var c = await OpenAsync(ct);
                await using var cmd = Proc("dbo.WN_BookingSchedule_GetInvoicePayments", c);   // SCHED_PAY_01
                cmd.Parameters.AddWithValue("@b", bookingId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    map[Convert.ToInt32(r["Id"])] = new InvoicePayment(Str(r["StatusLabel"]), Dec(r["GrandTotal"]), Dec(r["PaidTotal"]), Dec(r["BalanceDue"]));
            }
            catch (SqlException ex) when (ex.Number == 2812)   // SCHED_PAY_01 not run yet: the schedule shows invoice numbers only
            {
            }
            return map;
        }

        // ---- the booking's rows ------------------------------------------------------------------------------------------------

        public async Task<IReadOnlyList<BookingScheduleRow>> GetRowsAsync(int bookingId, CancellationToken ct = default)
        {
            var list = new List<BookingScheduleRow>();
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingSchedule_GetRows", c);   // transfer columns (TRF_02) and OfferDiscount (OFFER_02) included
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = new BookingScheduleRow
                {
                    RowNo = Convert.ToInt32(r["RowNo"]),
                    PeriodStart = ((DateTime)r["PeriodStart"]).Date, PeriodEnd = ((DateTime)r["PeriodEnd"]).Date,
                    MonthFraction = Dec(r["MonthFraction"]), MonthlyRent = Dec(r["MonthlyRent"]), ServiceCharge = Dec(r["ServiceCharge"]),
                    RoomRent = Dec(r["RoomRent"]), DiscountType = Str(r["DiscountType"]), DiscountValue = Dec(r["DiscountValue"]),
                    DiscountAmount = Dec(r["DiscountAmount"]), RentAfterDiscount = Dec(r["RentAfterDiscount"]), Tax = Dec(r["Tax"]),
                    SecurityDeposit = r["SecurityDeposit"] is DBNull ? null : Dec(r["SecurityDeposit"]), Total = Dec(r["Total"]),
                    InvoiceId = Int(r["LiveInvoiceId"]), InvoiceNumber = Str(r["InvoiceNumber"])
                };
                row.OfferDiscount = DecN(r["OfferDiscount"]);
                row.PaidRent = DecN(r["PaidRent"]); row.PaidServiceCharge = DecN(r["PaidServiceCharge"]); row.PaidTax = DecN(r["PaidTax"]);
                row.TransferCredit = DecN(r["TransferCredit"]);
                row.TransferSettled = r["TransferSettled"] is bool ts && ts;
                row.Locked = row.InvoiceId != null || row.TransferSettled;
                row.IsShort = row.MonthFraction < 1m;
                row.Label = BookingScheduleMath.Label(row.PeriodStart, row.PeriodEnd);
                list.Add(row);
            }
            return list;
        }

        public async Task<int?> FindLiveInvoiceForPeriodAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            return await FindLiveInvoiceForPeriodAsync(c, bookingId, start, end, ct);
        }

        /// <summary>Invoices made by CreateCustomInvoice have IsCustom = 0 (WN_Invoices_Insert never sets it), so the same filter as the billing job's duplicate check finds them.</summary>
        public static async Task<int?> FindLiveInvoiceForPeriodAsync(SqlConnection c, int bookingId, DateTime start, DateTime end, CancellationToken ct = default)
        {
            // Combined invoice (CMB_02): by booking through the view, so a combined invoice counts for each booking's own months.
            await using var cmd = Proc("dbo.WN_Invoices_FindLiveForPeriod", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.Add("@s", SqlDbType.Date).Value = start.Date;
            cmd.Parameters.Add("@e", SqlDbType.Date).Value = end.Date;
            var v = await cmd.ExecuteScalarAsync(ct);
            return v is null or DBNull ? null : Convert.ToInt32(v);
        }

        public async Task<int> EnsureBookingScheduleFromQuotationAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            int quotationId;
            await using (var cmd = Proc("dbo.WN_QuotationSchedule_GetLatestQuotationByBooking", c))
            {
                cmd.Parameters.AddWithValue("@b", bookingId);
                var v = await cmd.ExecuteScalarAsync(ct);
                if (v is null or DBNull) return 0;
                quotationId = Convert.ToInt32(v);
            }
            return await CopyQuotationScheduleToBookingAsync(c, quotationId, bookingId, ct);
        }

        public async Task SaveRowsAsync(int bookingId, IReadOnlyList<BookingScheduleRow> rows, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            // A transfer-settled row is never touched (nobody can unlock it); the transfer columns of an existing row are never overwritten by the UPDATE.
            // dbo.WN_BookingSchedule_SaveRow (SQLMOVE_22): update the row, or add it when it is not there.
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                foreach (var row in rows.OrderBy(r => r.RowNo))
                {
                    await using var cmd = Proc("dbo.WN_BookingSchedule_SaveRow", c, tx);
                    cmd.Parameters.AddWithValue("@BookingId", bookingId);
                    cmd.Parameters.AddWithValue("@RowNo", row.RowNo);
                    cmd.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = row.PeriodStart.Date;
                    cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = row.PeriodEnd.Date;
                    cmd.Parameters.Add("@MonthFraction", SqlDbType.Decimal).Value = row.MonthFraction;
                    cmd.Parameters.Add("@MonthlyRent", SqlDbType.Decimal).Value = row.MonthlyRent;
                    cmd.Parameters.Add("@ServiceCharge", SqlDbType.Decimal).Value = row.ServiceCharge;
                    cmd.Parameters.Add("@RoomRent", SqlDbType.Decimal).Value = row.RoomRent;
                    cmd.Parameters.Add("@DiscountType", SqlDbType.NVarChar, 20).Value = row.DiscountType ?? BookingScheduleMath.Amount;
                    cmd.Parameters.Add("@DiscountValue", SqlDbType.Decimal).Value = row.DiscountValue;
                    cmd.Parameters.Add("@DiscountAmount", SqlDbType.Decimal).Value = row.DiscountAmount;
                    cmd.Parameters.Add("@RentAfterDiscount", SqlDbType.Decimal).Value = row.RentAfterDiscount;
                    cmd.Parameters.Add("@Tax", SqlDbType.Decimal).Value = row.Tax;
                    cmd.Parameters.Add("@SecurityDeposit", SqlDbType.Decimal).Value = (object?)row.SecurityDeposit ?? DBNull.Value;
                    cmd.Parameters.Add("@Total", SqlDbType.Decimal).Value = row.Total;
                    cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = (object?)row.InvoiceId ?? DBNull.Value;
                    cmd.Parameters.Add("@OfferDiscount", SqlDbType.Decimal).Value = (object?)row.OfferDiscount ?? DBNull.Value;
                    cmd.Parameters.Add("@PaidRent", SqlDbType.Decimal).Value = (object?)row.PaidRent ?? DBNull.Value;
                    cmd.Parameters.Add("@PaidServiceCharge", SqlDbType.Decimal).Value = (object?)row.PaidServiceCharge ?? DBNull.Value;
                    cmd.Parameters.Add("@PaidTax", SqlDbType.Decimal).Value = (object?)row.PaidTax ?? DBNull.Value;
                    cmd.Parameters.Add("@TransferCredit", SqlDbType.Decimal).Value = (object?)row.TransferCredit ?? DBNull.Value;
                    cmd.Parameters.Add("@TransferSettled", SqlDbType.Bit).Value = row.TransferSettled ? 1 : (object)DBNull.Value;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }

        public async Task<bool> MarkRowsInvoicedAsync(int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                bool ok = await MarkRowsInvoicedAsync(c, tx, bookingId, rowNos, invoiceId, ct);
                if (ok) await tx.CommitAsync(ct); else await tx.RollbackAsync(ct);
                return ok;
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }

        /// <summary>
        /// The same on a connection / transaction the caller owns (the billing job stores the rows in the transaction that creates the invoice).
        /// Only rows that are not invoiced take the invoice; false when fewer rows than asked for could be marked (the caller rolls back).
        /// </summary>
        public static async Task<bool> MarkRowsInvoicedAsync(SqlConnection c, SqlTransaction? tx, int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            if (rowNos.Count == 0) return true;
            string ids = string.Join(",", rowNos.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            await using var cmd = Proc("dbo.WN_BookingSchedule_MarkRowsInvoiced", c, tx);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            cmd.Parameters.Add("@RowNos", SqlDbType.VarChar, -1).Value = ids;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == rowNos.Count;
        }

        // ---- OFFER_02: a quotation past its validity gives no offer to its booking ---------------------------------------------------

        /// <summary>True when the quotation's table has a month with an offer part (OFFER_02; dbo.WN_QuotationSchedule_HasOfferRows).</summary>
        public static async Task<bool> QuotationHasOfferRowsAsync(SqlConnection c, int quotationId, CancellationToken ct = default)
        {
            await using var cmd = Proc("dbo.WN_QuotationSchedule_HasOfferRows", c);
            cmd.Parameters.AddWithValue("@q", quotationId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        /// <summary>
        /// Takes the offer out of a booking's copied rows: the manual discount is worked out again from its type / value (it may have been cut to make
        /// room for the offer), OfferDiscount goes NULL, and the deposits are spread over the rows that have one so they add up to <paramref name="fullDeposit"/>.
        /// </summary>
        public static async Task RemoveOfferFromBookingRowsAsync(SqlConnection c, int bookingId, decimal fullDeposit, CancellationToken ct = default)
        {
            var rows = new List<(int RowNo, decimal Rent, string Type, decimal Value, decimal Tax, decimal Deposit)>();
            await using (var cmd = Proc("dbo.WN_BookingSchedule_GetRowsForOfferRemoval", c))
            {
                cmd.Parameters.AddWithValue("@b", bookingId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    rows.Add((r.GetInt32(0), r.GetDecimal(1), r.GetString(2), r.GetDecimal(3), r.GetDecimal(4), r.GetDecimal(5)));
            }
            decimal sum = rows.Sum(x => x.Deposit);
            var deposits = rows.Select(x => x.Deposit).ToList();
            if (sum > 0m && fullDeposit > 0m && Math.Abs(sum - fullDeposit) > 0.005m)
            {
                for (int i = 0; i < deposits.Count; i++) deposits[i] = BookingScheduleMath.Round2(deposits[i] * fullDeposit / sum);
                int big = deposits.IndexOf(deposits.Max());
                deposits[big] = BookingScheduleMath.Round2(deposits[big] + fullDeposit - deposits.Sum());
            }
            for (int i = 0; i < rows.Count; i++)
            {
                var x = rows[i];
                var row = new BookingScheduleRow { MonthlyRent = x.Rent, DiscountType = x.Type, DiscountValue = x.Value, Tax = x.Tax };
                var type = BookingScheduleMath.NormalizeDiscountType(x.Type) ?? BookingScheduleMath.Amount;
                decimal v = Math.Max(0m, x.Value);
                decimal manual = type == BookingScheduleMath.Percentage ? BookingScheduleMath.Round2(x.Rent * Math.Min(v, 100m) / 100m) : BookingScheduleMath.Round2(Math.Min(v, x.Rent));
                decimal after = BookingScheduleMath.Round2(x.Rent - manual);
                decimal dep = deposits[i];
                await using var upd = Proc("dbo.WN_BookingSchedule_RemoveOfferRow", c);
                upd.Parameters.AddWithValue("@b", bookingId);
                upd.Parameters.AddWithValue("@n", x.RowNo);
                upd.Parameters.Add("@DA", SqlDbType.Decimal).Value = manual;
                upd.Parameters.Add("@RAD", SqlDbType.Decimal).Value = after;
                upd.Parameters.Add("@SD", SqlDbType.Decimal).Value = dep > 0m ? dep : DBNull.Value;
                upd.Parameters.Add("@Tot", SqlDbType.Decimal).Value = BookingScheduleMath.Round2(after + x.Tax + dep);
                await upd.ExecuteNonQueryAsync(ct);
            }
        }

        // ---- quotation -> booking ----------------------------------------------------------------------------------------------

        public async Task<int> CopyQuotationScheduleToBookingAsync(int quotationId, int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            return await CopyQuotationScheduleToBookingAsync(c, quotationId, bookingId, ct);
        }

        /// <summary>Static form on an open connection, called by the quotation conversion right after the booking exists.</summary>
        public static async Task<int> CopyQuotationScheduleToBookingAsync(SqlConnection c, int quotationId, int bookingId, CancellationToken ct = default)
        {
            if (quotationId <= 0 || bookingId <= 0) return 0;
            if (!_setUp)
            {
                if (!await TablesExistAsync(c, null, ct)) return 0;
                _setUp = true;
            }
            await using var cmd = Proc("dbo.WN_BookingSchedule_CopyFromQuotation", c);   // OfferDiscount copied too (OFFER_02)
            cmd.Parameters.AddWithValue("@q", quotationId);
            cmd.Parameters.AddWithValue("@b", bookingId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        // ---- changes -----------------------------------------------------------------------------------------------------------

        private static BookingScheduleChange MapChange(SqlDataReader r) => new()
        {
            Id = Convert.ToInt32(r["Id"]), BookingId = Convert.ToInt32(r["BookingId"]), RequestedById = Int(r["RequestedById"]) ?? 0,
            RequestedByName = Str(r["RequestedByName"]), RequestedByManagerId = Int(r["RequestedByManagerId"]),
            RequestedAt = Utc(r["RequestedAt"]) ?? DateTime.UtcNow, Status = Str(r["Status"]) ?? "Pending", RowsJson = Str(r["RowsJson"]) ?? "[]",
            DecidedById = Int(r["DecidedById"]), DecidedByName = Str(r["DecidedByName"]), DecidedAt = Utc(r["DecidedAt"]), Note = Str(r["Note"]),
            CustomerName = Str(r["CustomerName"]), SpaceName = Str(r["SpaceName"]), LocationId = Int(r["LocationId"]), LocationName = Str(r["LocationName"])
        };

        public async Task<BookingScheduleChange?> GetPendingChangeAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingScheduleChanges_GetPendingByBooking", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? MapChange(r) : null;
        }

        public async Task<BookingScheduleChange?> GetChangeAsync(int changeId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingScheduleChanges_GetById", c);
            cmd.Parameters.AddWithValue("@id", changeId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return await r.ReadAsync(ct) ? MapChange(r) : null;
        }

        public async Task<IReadOnlyList<BookingScheduleChange>> ListChangesAsync(bool pendingOnly, int? managerUserId, IReadOnlyCollection<int>? locationIds, CancellationToken ct = default)
        {
            var list = new List<BookingScheduleChange>();
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingScheduleChanges_GetList", c);
            cmd.Parameters.Add("@PendingOnly", SqlDbType.Bit).Value = pendingOnly;
            if (managerUserId != null)
            {
                // The manager's team, plus the bookings in these locations ("1,2,3"; none given = the team only).
                cmd.Parameters.AddWithValue("@mgr", managerUserId.Value);
                if (locationIds is { Count: > 0 })
                    cmd.Parameters.Add("@Locs", SqlDbType.VarChar, -1).Value = string.Join(",", locationIds.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            }
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(MapChange(r));
            return list;
        }

        public async Task<IReadOnlyList<BookingScheduleListItem>> ListBookingsAsync(string? search, IReadOnlyCollection<int>? locationIds, bool activeOnly, CancellationToken ct = default)
        {
            var list = new List<BookingScheduleListItem>();
            if (locationIds is { Count: 0 }) return list;
            await using var c = await OpenAsync(ct);
            // dbo.WN_BookingSchedule_ListBookings (SQLMOVE_22): NULL = filter not used; a day pass has no rent schedule.
            await using var cmd = Proc("dbo.WN_BookingSchedule_ListBookings", c);
            cmd.Parameters.Add("@ActiveOnly", SqlDbType.Bit).Value = activeOnly;
            cmd.Parameters.Add("@Locs", SqlDbType.VarChar, -1).Value = locationIds is null ? DBNull.Value
                : string.Join(",", locationIds.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            if (search != null)
            {
                cmd.Parameters.Add("@q", SqlDbType.NVarChar, 120).Value = "%" + search.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
                cmd.Parameters.Add("@id", SqlDbType.VarChar, 12).Value = search.Length <= 12 ? search : "";
            }
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new BookingScheduleListItem
                {
                    BookingId = Convert.ToInt32(r["Id"]), CustomerName = Str(r["CustomerName"]), CustomerCode = Str(r["CustomerCode"]),
                    SpaceName = Str(r["SpaceName"]), SpaceTypeName = Str(r["SpaceTypeName"]), LocationId = Int(r["LocationId"]), LocationName = Str(r["LocationName"]),
                    StartOn = r["StartOn"] is DateTime so ? so : null, EndOn = r["EndOn"] is DateTime eo ? eo : null, Status = Str(r["StatusName"]),
                    HasSchedule = Convert.ToInt32(r["HasSchedule"]) == 1, HasPendingChange = Convert.ToInt32(r["HasPending"]) == 1
                });
            }
            return list;
        }

        public async Task<int?> InsertChangeAsync(int bookingId, int requestedById, string rowsJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            try
            {
                await using var cmd = Proc("dbo.WN_BookingScheduleChanges_InsertIfNoPending", c, tx);   // NULL when a request is already pending
                cmd.Parameters.AddWithValue("@b", bookingId);
                cmd.Parameters.AddWithValue("@u", requestedById);
                cmd.Parameters.Add("@at", SqlDbType.DateTime2).Value = DateTime.UtcNow;
                cmd.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = rowsJson;
                var v = await cmd.ExecuteScalarAsync(ct);
                await tx.CommitAsync(ct);
                return v is null or DBNull ? null : Convert.ToInt32(v);
            }
            catch { try { await tx.RollbackAsync(CancellationToken.None); } catch { } throw; }
        }

        public async Task<bool> DecideChangeAsync(int changeId, string status, int decidedById, string? note, string? rowsJson, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_BookingScheduleChanges_Decide", c);   // returns the rows changed (NOCOUNT off)
            cmd.Parameters.AddWithValue("@id", changeId);
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@u", decidedById);
            cmd.Parameters.Add("@at", SqlDbType.DateTime2).Value = DateTime.UtcNow;
            cmd.Parameters.Add("@n", SqlDbType.NVarChar, -1).Value = (object?)note ?? DBNull.Value;
            cmd.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = (object?)rowsJson ?? DBNull.Value;
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }
    }
}
