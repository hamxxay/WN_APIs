using System.Data;
using Microsoft.Data.SqlClient;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.API.Services
{
    /// <summary>
    /// The bill-now part of POST api/booking/{id}/generate-recurring-invoice, moved out of InvoiceController so End booking can re-bill a month too.
    /// Order (unchanged): per-booking session lock, booking dates and status, day pass refused, rent schedule first (next un-invoiced row),
    /// otherwise the period (asked for or the next one), the duplicate check and dbo.WN_Invoice_CreateRecurring.
    /// </summary>
    public sealed class RecurringInvoicer : IRecurringInvoicer
    {
        private readonly string _connectionString;
        private readonly IBusinessClock _clock;
        private readonly IBookingScheduleService? _schedule;
        private readonly ICombinedInvoiceBuilder? _combined;
        private readonly ILogger _log;

        public RecurringInvoicer(IConfiguration config, IBusinessClock clock, ILogger<RecurringInvoicer> log, IBookingScheduleService? schedule = null,
            ICombinedInvoiceBuilder? combined = null)
            : this(config, clock, (ILogger)log, schedule, combined) { }

        /// <summary>For InvoiceController when the service is not registered (its tests): same behaviour, the controller's logger.</summary>
        internal RecurringInvoicer(IConfiguration config, IBusinessClock clock, ILogger log, IBookingScheduleService? schedule, ICombinedInvoiceBuilder? combined = null)
        {
            _connectionString = config.GetConnectionString("DefaultConnection") ?? config["ConnectionStrings:DefaultConnection"] ?? "";
            _clock = clock;
            _log = log;
            _schedule = schedule;
            _combined = combined;
        }

        private async Task<SqlConnection> OpenConnectionAsync()
        {
            var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync();
            using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;", conn);
            await cmd.ExecuteNonQueryAsync();
            return conn;
        }

        private static async Task SetAuditContextAsync(SqlConnection conn, int? userId, string? email)
        {
            try
            {
                using var setCtx = new SqlCommand("dbo.WN_Audit_SetSessionContext", conn) { CommandType = CommandType.StoredProcedure };
                setCtx.Parameters.Add("@UserId", SqlDbType.Int).Value = (object?)userId ?? DBNull.Value;
                setCtx.Parameters.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)email ?? DBNull.Value;
                await setCtx.ExecuteNonQueryAsync();
            }
            catch { /* session context is best-effort */ }
        }

        /// <summary>
        /// The latest period start the billing job would bill today: the 1st of next month, or anything starting within 15 days
        /// (WN_Billing_GetDueBookings: last billed period ends by the end of this month, or within 14 days).
        /// </summary>
        public static DateTime LatestStartBillableNow(DateTime today)
        {
            var firstOfNextMonth = new DateTime(today.Year, today.Month, 1).AddMonths(1);
            var soon = today.Date.AddDays(15);
            return firstOfNextMonth > soon ? firstOfNextMonth : soon;
        }

        public static string TooFarAheadMessage(DateTime periodStart) =>
            $"{periodStart:MMMM yyyy} can't be billed yet. Generate recurring invoice bills up to next month only; the billing job bills {periodStart:MMMM yyyy} on time.";

        private RecurringInvoiceResult? RefuseIfTooFarAhead(RecurringInvoiceRequest request, DateTime periodStart) =>
            request.OnlyUpToNextMonth && periodStart.Date > LatestStartBillableNow(_clock.Today)
                ? new(RecurringInvoiceStatus.Refused, TooFarAheadMessage(periodStart))
                : null;

        public async Task<RecurringInvoiceResult> CreateAsync(RecurringInvoiceRequest request, CancellationToken ct = default)
        {
            int bookingId = request.BookingId;
            var lockResource = $"WN_RecurringInvoice_{bookingId}";
            await using var lockConn = new SqlConnection(_connectionString);
            await lockConn.OpenAsync();
            bool lockTaken = false;
            try
            {
                using (var getLock = new SqlCommand("sp_getapplock", lockConn))
                {
                    getLock.CommandType = CommandType.StoredProcedure;
                    getLock.CommandTimeout = 60;
                    getLock.Parameters.AddWithValue("@Resource", lockResource);
                    getLock.Parameters.AddWithValue("@LockMode", "Exclusive");
                    getLock.Parameters.AddWithValue("@LockOwner", "Session");
                    getLock.Parameters.AddWithValue("@LockTimeout", 30000);
                    var ret = getLock.Parameters.Add("@ReturnValue", SqlDbType.Int);
                    ret.Direction = ParameterDirection.ReturnValue;
                    await getLock.ExecuteNonQueryAsync();
                    var code = ret.Value is int c ? c : -999;
                    if (code < 0)
                        return new(RecurringInvoiceStatus.Busy, "A recurring invoice for this booking is already being processed - try again in a moment.");
                    lockTaken = true;
                }

                using var conn = await OpenConnectionAsync();
                await SetAuditContextAsync(conn, request.UserId, request.UserEmail);

                // 1. Fetch booking info
                DateTime contractStart, contractEnd;
                int bookingStatusId;
                using (var bCmd = new SqlCommand("dbo.WN_Bookings_GetDatesAndStatus", conn) { CommandType = CommandType.StoredProcedure })
                {
                    bCmd.Parameters.AddWithValue("@BookingId", bookingId);
                    using var r = await bCmd.ExecuteReaderAsync();
                    if (!await r.ReadAsync())
                        return new(RecurringInvoiceStatus.NotFound, $"Booking #{bookingId} not found.");

                    contractStart = r.IsDBNull(0) ? _clock.Today : r.GetDateTime(0);
                    contractEnd = r.IsDBNull(1) ? contractStart.AddYears(1) : r.GetDateTime(1);
                    bookingStatusId = Convert.ToInt32(r.GetValue(2));
                }

                if (!new[] { 1, 2, 5, 33 }.Contains(bookingStatusId))
                    return new(RecurringInvoiceStatus.Refused, $"Booking #{bookingId} is not in an active status (Current status ID: {bookingStatusId}).");
                if (await WorkNest.Infrastructure.Repositories.DayPassSql.IsDayPassAsync(conn, bookingId))
                    return new(RecurringInvoiceStatus.Refused, "A day pass is paid once and has no recurring invoices.");

                // Rent schedule: a booking with rent schedule rows bills its next un-invoiced row (never the procedure, which would price the month
                // from the booking and ignore the table, a transfer's paid amounts and the transfer credit). A period sent in the request is ignored then,
                // unless ExactPeriod: then the next row must be that period.
                if (_schedule != null)
                {
                    bool exact = request.ExactPeriod && request.PeriodStart != null && request.PeriodEnd != null;
                    if (exact)
                    {
                        bool has; ScheduleInvoiceSource? next;
                        try { (has, next) = await _schedule.GetNextInvoiceSourceAsync(bookingId, ct); }
                        catch (BookingScheduleRuleException e) { return new(RecurringInvoiceStatus.Refused, e.Message); }   // multi-room before MRQ_41 / MRQ_42
                        if (has && next != null && (next.Figures.PeriodStart.Date != request.PeriodStart!.Value.Date || next.Figures.PeriodEnd.Date != request.PeriodEnd!.Value.Date))
                            return new(RecurringInvoiceStatus.Refused,
                                $"The rent schedule's next month to bill is {next.Figures.PeriodStart:d MMM yyyy} - {next.Figures.PeriodEnd:d MMM yyyy}, not {request.PeriodStart:d MMM yyyy} - {request.PeriodEnd:d MMM yyyy}.");
                    }

                    // The Generate button bills up to next month only: look at the rent schedule's next month before billing anything.
                    if (request.OnlyUpToNextMonth)
                    {
                        try
                        {
                            var (hasRows, nextRow) = await _schedule.GetNextInvoiceSourceAsync(bookingId, ct);
                            if (hasRows && nextRow != null && RefuseIfTooFarAhead(request, nextRow.Figures.PeriodStart) is { } tooFar) return tooFar;
                        }
                        catch (BookingScheduleRuleException) { /* answered by the billing below */ }
                    }

                    // Combined invoice (Tasks/combined_invoice_build_plan.md 2.7): first, as the billing job. Like the rent-schedule path below it bills
                    // the next month (a period in the request is ignored), so pressing again bills the following month, as for any booking.
                    // An exact period (4.1 / 4.2, End booking's and End room's re-bill): that month only, for every booking that combines in it, so a
                    // removed combined invoice is rebuilt as one invoice with the ending booking cut to its end date. If that fails (rolled back, logged)
                    // nothing is billed: the month stays unbilled for every booking on it and the next billing run bills it. Not combined: the booking
                    // is billed on its own below, as before.
                    if (_combined != null)
                    {
                        var combined = exact
                            ? await _combined.TryBillAsync(bookingId, _clock.Today, CombinedBillMode.ExactPeriod, request.PeriodStart, ct)
                            : await _combined.TryBillAsync(bookingId, _clock.Today, CombinedBillMode.NextMonth, null, ct);
                        switch (combined.Outcome)
                        {
                            case CombinedBillOutcome.Billed:
                                return new(RecurringInvoiceStatus.Created, CombinedInvoiceBuilder.CreatedMessage(combined), combined.InvoiceId, combined.InvoiceNumber,
                                    combined.Total, combined.PeriodStart, combined.PeriodEnd, FromSchedule: true, ApprovalStatus: "PendingApproval",
                                    CombinedBookingIds: combined.BookingIds);
                            case CombinedBillOutcome.Skipped:
                                return new(RecurringInvoiceStatus.Busy, combined.Message);
                            case CombinedBillOutcome.Failed when exact:
                                _log.LogWarning("Booking {BookingId}: re-billing the combined invoice failed ({Message}); the month stays unbilled for the next billing run.",
                                    bookingId, combined.Message);
                                return new(RecurringInvoiceStatus.Failed, $"The combined invoice could not be rebuilt ({combined.Message}). The month stays unbilled and the next billing run bills it.");
                            case CombinedBillOutcome.Failed:
                                _log.LogWarning("Booking {BookingId}: the combined invoice failed ({Message}); billing the booking on its own.", bookingId, combined.Message);
                                break;
                        }
                    }

                    var scheduled = await RentScheduleJobInvoicer.TryBillNextRowDetailedAsync(conn, _connectionString, _schedule, bookingId,
                        _clock.Today, _log, ct, requireInvoicedMonth: true);
                    if (scheduled.Outcome == RentScheduleJobOutcome.Billed)
                        return new(RecurringInvoiceStatus.Created, null, scheduled.InvoiceId, scheduled.InvoiceNumber, scheduled.Total,
                            scheduled.PeriodStart, scheduled.PeriodEnd, FromSchedule: true);
                    if (scheduled.Outcome == RentScheduleJobOutcome.Skipped && scheduled.InvoiceId != null)
                        return new(RecurringInvoiceStatus.AlreadyExists, scheduled.Message, scheduled.InvoiceId, scheduled.InvoiceNumber, scheduled.Total,
                            scheduled.PeriodStart, scheduled.PeriodEnd, FromSchedule: true);
                    if (scheduled.Outcome == RentScheduleJobOutcome.Skipped)
                        return new(RecurringInvoiceStatus.Refused, scheduled.Message ?? "Nothing to invoice from the rent schedule.");
                }

                // 2. Determine Period Start & End
                DateTime periodStart;
                if (request.PeriodStart.HasValue)
                {
                    periodStart = request.PeriodStart.Value.Date;
                }
                else
                {
                    using var lastEndCmd = new SqlCommand("dbo.WN_GetBookingLastInvoicePeriodEnd", conn);
                    lastEndCmd.CommandType = CommandType.StoredProcedure;
                    lastEndCmd.Parameters.AddWithValue("@BookingId", bookingId);
                    var lastEndVal = await lastEndCmd.ExecuteScalarAsync();
                    periodStart = lastEndVal != null && lastEndVal != DBNull.Value ? ((DateTime)lastEndVal).Date.AddDays(1) : contractStart.Date;
                }

                if (RefuseIfTooFarAhead(request, periodStart) is { } tooFarAhead) return tooFarAhead;

                // An exact period (End booking) may be a single last day: it ends on the contract end, which is then also its start.
                bool contractOver = request.ExactPeriod ? periodStart > contractEnd.Date : periodStart >= contractEnd.Date;
                if (contractOver)
                    return new(RecurringInvoiceStatus.Refused, $"The contract ended on {contractEnd:MMM d, yyyy}; there is no further recurring period to invoice.");

                DateTime periodEnd;
                if (request.PeriodEnd.HasValue)
                {
                    periodEnd = request.PeriodEnd.Value.Date;
                }
                else
                {
                    DateTime rawEnd = BillingPeriods.PeriodEnd(contractStart, periodStart, 1);
                    periodEnd = rawEnd > contractEnd.Date ? contractEnd.Date : rawEnd;
                }

                // 3. Duplicate check
                using (var checkCmd = new SqlCommand("dbo.WN_Invoice_CheckExistingBillingPeriod", conn))
                {
                    checkCmd.CommandType = CommandType.StoredProcedure;
                    checkCmd.Parameters.AddWithValue("@BookingId", bookingId);
                    checkCmd.Parameters.AddWithValue("@BillingPeriodStart", periodStart);
                    checkCmd.Parameters.AddWithValue("@BillingPeriodEnd", periodEnd);
                    var res = await checkCmd.ExecuteScalarAsync();
                    if (Convert.ToInt32(res) == 1)
                    {
                        using var exCmd = new SqlCommand("dbo.WN_Invoices_FindExistingPeriodInvoice", conn) { CommandType = CommandType.StoredProcedure };
                        exCmd.Parameters.AddWithValue("@BookingId", bookingId);
                        exCmd.Parameters.AddWithValue("@BillingPeriodStart", periodStart);
                        exCmd.Parameters.AddWithValue("@BillingPeriodEnd", periodEnd);

                        int existingId = 0;
                        string existingNo = "";
                        decimal existingTotal = 0;
                        string existingStatus = "";
                        using var exReader = await exCmd.ExecuteReaderAsync();
                        if (await exReader.ReadAsync())
                        {
                            existingId = exReader.GetInt32(0);
                            existingNo = exReader.GetString(1);
                            existingTotal = exReader.GetDecimal(2);
                            existingStatus = exReader.IsDBNull(3) ? "Approved" : exReader.GetString(3);
                        }
                        return new(RecurringInvoiceStatus.AlreadyExists, null, existingId, existingNo, existingTotal, periodStart, periodEnd, ApprovalStatus: existingStatus);
                    }
                }

                // 4. Create Recurring Invoice via dbo.WN_Invoice_CreateRecurring
                using (var genCmd = new SqlCommand("dbo.WN_Invoice_CreateRecurring", conn))
                {
                    genCmd.CommandType = CommandType.StoredProcedure;
                    genCmd.Parameters.AddWithValue("@BookingId", bookingId);
                    genCmd.Parameters.AddWithValue("@BillingPeriodStart", periodStart);
                    genCmd.Parameters.AddWithValue("@BillingPeriodEnd", periodEnd);

                    using var genReader = await genCmd.ExecuteReaderAsync();
                    int invIdOrd = -1, numOrd = -1, totOrd = -1;
                    bool readOk = false;
                    do
                    {
                        if (await genReader.ReadAsync())
                        {
                            try { invIdOrd = genReader.GetOrdinal("InvoiceId"); } catch { }
                            try { numOrd = genReader.GetOrdinal("InvoiceNumber"); } catch { }
                            try { totOrd = genReader.GetOrdinal("TotalAmount"); } catch { }

                            if (invIdOrd >= 0 && !genReader.IsDBNull(invIdOrd))
                            {
                                readOk = true;
                                if (totOrd >= 0) break;
                            }
                        }
                    } while (await genReader.NextResultAsync());

                    if (!readOk || invIdOrd < 0 || genReader.IsDBNull(invIdOrd))
                        return new(RecurringInvoiceStatus.Failed, "Recurring invoice generation returned null. Check booking details and active status.");

                    int createdInvoiceId = genReader.GetInt32(invIdOrd);
                    string createdInvoiceNumber = numOrd >= 0 && !genReader.IsDBNull(numOrd) ? genReader.GetString(numOrd) : "";
                    decimal createdTotal = totOrd >= 0 && !genReader.IsDBNull(totOrd) ? genReader.GetDecimal(totOrd) : 0m;
                    return new(RecurringInvoiceStatus.Created, null, createdInvoiceId, createdInvoiceNumber, createdTotal, periodStart, periodEnd);
                }
            }
            finally
            {
                if (lockTaken)
                {
                    try
                    {
                        using var releaseLock = new SqlCommand("sp_releaseapplock", lockConn);
                        releaseLock.CommandType = CommandType.StoredProcedure;
                        releaseLock.Parameters.AddWithValue("@Resource", lockResource);
                        releaseLock.Parameters.AddWithValue("@LockOwner", "Session");
                        await releaseLock.ExecuteNonQueryAsync();
                    }
                    catch
                    {
                        SqlConnection.ClearPool(lockConn);
                    }
                }
            }
        }
    }
}
