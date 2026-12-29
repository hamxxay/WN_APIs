using WorkNest.Application.Helpers;
using System.Data;
using Microsoft.Data.SqlClient;
using WorkNest.Application.Interfaces;

namespace WorkNest.API.Services
{
    /// <summary>One row of dbo.WN_Billing_GetDueBookings.</summary>
    public sealed class DueBooking
    {
        public int BookingId { get; set; }
        public DateTime ContractStart { get; set; }
        public DateTime ContractEnd { get; set; }
        public decimal MonthlyRent { get; set; }
        public int BillingPeriodMonths { get; set; }
        public bool SecurityDepositCharged { get; set; }
        public DateTime? CurrentPeriodStart { get; set; }
        public DateTime? CurrentPeriodEnd { get; set; }
        public DateTime? NextBillingDate { get; set; }
    }

    public enum RecurringBillingOutcome
    {
        /// <summary>Nothing billed for this booking in this run (not due, ended, notice, locked elsewhere, already invoiced, every month billed).</summary>
        NotBilled,
        /// <summary>An invoice for this booking alone (its rent schedule's next month, or dbo.WN_Invoice_CreateRecurring).</summary>
        Billed,
        /// <summary>A combined invoice for this booking and the others in <see cref="RecurringBillingItem.CombinedWith"/>.</summary>
        BilledCombined,
        /// <summary>Already on a combined invoice made earlier in this run (from another booking of the customer): left alone.</summary>
        OnCombinedInvoice,
        /// <summary>The processing threw; logged, and the run went on with the next booking.</summary>
        Failed
    }

    /// <summary>What one run did with one due booking.</summary>
    public sealed record RecurringBillingItem(int BookingId, RecurringBillingOutcome Outcome, int? InvoiceId = null, string? Detail = null)
    {
        public IReadOnlyList<int> CombinedWith { get; init; } = Array.Empty<int>();
    }

    /// <summary>
    /// One run of the Billing Automation job over the due bookings (moved out of BillingAutomationService so it can be tested on its own).
    /// For each due booking, in the list's order: day pass, contract end and notice checks, the per-booking job lock, then
    /// <list type="number">
    /// <item>combined invoices (Tasks/combined_invoice_build_plan.md 2.6): <see cref="ICombinedInvoiceBuilder.TryBillAsync"/>. When it bills,
    /// every booking on the invoice is remembered, and a later due booking of this run that is on it is left alone: the due list is read
    /// once at the start of the run, and billing it again would bill its NEXT month early. "Skipped" (another path holds a lock) leaves the
    /// booking for the next run. "Not combined" and "Failed" (logged; everything rolled back) bill the booking on its own, as before;</item>
    /// <item>the rent schedule's next month (<see cref="RentScheduleJobInvoicer"/>);</item>
    /// <item>otherwise dbo.WN_Invoice_CreateRecurring after the duplicate check.</item>
    /// </list>
    /// </summary>
    public sealed class RecurringBillingRun
    {
        private readonly string _connectionString;
        private readonly ILogger _logger;
        private readonly IBookingScheduleService? _schedule;
        private readonly IBusinessClock? _clock;
        private readonly ICombinedInvoiceBuilder? _combined;
        private readonly HashSet<int> _onCombinedInvoice = new();

        public RecurringBillingRun(string connectionString, ILogger logger, IBookingScheduleService? schedule, IBusinessClock? clock, ICombinedInvoiceBuilder? combined)
        {
            _connectionString = connectionString;
            _logger = logger;
            _schedule = schedule;
            _clock = clock;
            _combined = combined;
        }

        /// <summary>The bookings billed on a combined invoice so far in this run.</summary>
        public IReadOnlyCollection<int> BilledOnCombinedInvoice => _onCombinedInvoice;

        public async Task<IReadOnlyList<RecurringBillingItem>> BillAsync(SqlConnection conn, IReadOnlyList<DueBooking> dueBookings, CancellationToken stoppingToken)
        {
            var items = new List<RecurringBillingItem>();
            foreach (var b in dueBookings)
            {
                if (stoppingToken.IsCancellationRequested) break;
                try
                {
                    items.Add(await BillOneAsync(conn, b, stoppingToken));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to process recurring invoice generation for Booking {BookingId}.", b.BookingId);
                    items.Add(new RecurringBillingItem(b.BookingId, RecurringBillingOutcome.Failed, null, ClientError.Message(ex)));
                }
            }
            return items;
        }

        private async Task<RecurringBillingItem> BillOneAsync(SqlConnection conn, DueBooking b, CancellationToken stoppingToken)
        {
            RecurringBillingItem NotBilled(string why) => new(b.BookingId, RecurringBillingOutcome.NotBilled, null, why);

            // Combined invoice (2.6): billed earlier in this run on another booking's combined invoice.
            if (_onCombinedInvoice.Contains(b.BookingId))
            {
                _logger.LogInformation("Booking {BookingId} was billed on a combined invoice earlier in this run. Skipping.", b.BookingId);
                return new RecurringBillingItem(b.BookingId, RecurringBillingOutcome.OnCombinedInvoice);
            }

            // A day pass is paid once: never billed again (WN_Billing_GetDueBookings leaves it out after DP_01; this is the second guard).
            if (await WorkNest.Infrastructure.Repositories.DayPassSql.IsDayPassAsync(conn, b.BookingId, null, stoppingToken)) return NotBilled("Day pass.");

            // Calculate Next Billing Period
            DateTime nextPeriodStart = b.NextBillingDate ?? (b.CurrentPeriodEnd?.AddDays(1) ?? b.ContractStart);

            // Cap at Contract End Date
            if (nextPeriodStart >= b.ContractEnd)
            {
                _logger.LogInformation("Booking {BookingId} has reached or exceeded contract end date {ContractEnd}. Skipping invoice creation.", b.BookingId, b.ContractEnd);
                return NotBilled("Contract ended.");
            }

            // Check if an Issued notice exists with ExitDate on or before nextPeriodStart
            using (var noticeCmd = new SqlCommand("dbo.WN_NoticePeriods_GetIssuedExitDate", conn) { CommandType = CommandType.StoredProcedure })
            {
                noticeCmd.Parameters.AddWithValue("@BookingId", b.BookingId);
                var exitDateObj = await noticeCmd.ExecuteScalarAsync(stoppingToken);
                if (exitDateObj != null && exitDateObj != DBNull.Value)
                {
                    var exitDate = Convert.ToDateTime(exitDateObj).Date;
                    if (nextPeriodStart.Date > exitDate)
                    {
                        _logger.LogInformation("Booking {BookingId} has an issued notice with ExitDate {ExitDate:yyyy-MM-dd}. Skipping billing period starting {Start:yyyy-MM-dd}.", b.BookingId, exitDate, nextPeriodStart);
                        return NotBilled("Notice issued.");
                    }
                }
            }

            // All subsequent recurring cycles after initial advance rent are billed monthly (1 month at a time).
            const int recurringBillingMonths = 1;
            DateTime rawPeriodEnd = WorkNest.Application.Services.BillingPeriods.PeriodEnd(b.ContractStart, nextPeriodStart, recurringBillingMonths);
            DateTime nextPeriodEnd = rawPeriodEnd > b.ContractEnd ? b.ContractEnd : rawPeriodEnd;

            // One instance at a time per booking (IIS overlapped recycle, a second server): the check below and
            // the insert run under a session lock, and an instance that can't get it skips this booking.
            if (!await TryLockBookingAsync(conn, b.BookingId, stoppingToken))
            {
                _logger.LogInformation("Booking {BookingId} is being billed by another instance. Skipping.", b.BookingId);
                return NotBilled("Locked by another instance.");
            }
            try
            {
                if (_schedule != null && _clock != null)
                {
                    // Combined invoice (2.6): before the booking's own rent schedule. The builder bills the bookings' next month, as the
                    // rent-schedule path below does; a booking that does not combine (or whose combined invoice failed) goes on as before.
                    if (_combined != null)
                    {
                        var combined = await _combined.TryBillAsync(b.BookingId, _clock.Today, CombinedBillMode.NextMonth, null, stoppingToken);
                        switch (combined.Outcome)
                        {
                            case CombinedBillOutcome.Billed:
                                foreach (int id in combined.BookingIds) _onCombinedInvoice.Add(id);
                                return new RecurringBillingItem(b.BookingId, RecurringBillingOutcome.BilledCombined, combined.InvoiceId, combined.InvoiceNumber)
                                    { CombinedWith = combined.BookingIds };
                            case CombinedBillOutcome.Skipped:
                                _logger.LogInformation("Booking {BookingId}: {Message} Left for the next run.", b.BookingId, combined.Message);
                                return NotBilled(combined.Message ?? "Skipped.");
                            case CombinedBillOutcome.Failed:
                                _logger.LogWarning("Booking {BookingId}: the combined invoice failed ({Message}); billing the booking on its own.", b.BookingId, combined.Message);
                                break;
                        }
                    }

                    var scheduled = await RentScheduleJobInvoicer.TryBillNextRowDetailedAsync(conn, _connectionString, _schedule, b.BookingId, _clock.Today, _logger, stoppingToken);
                    if (scheduled.Outcome == RentScheduleJobOutcome.Billed)
                        return new RecurringBillingItem(b.BookingId, RecurringBillingOutcome.Billed, scheduled.InvoiceId, scheduled.InvoiceNumber);
                    if (scheduled.Outcome != RentScheduleJobOutcome.NotScheduled)   // nothing to bill from the table
                        return NotBilled(scheduled.Message ?? "Nothing to bill from the rent schedule.");
                }

                // Step 2: Idempotent Duplicate Invoice Check
                bool invoiceExists = false;
                using (var checkCmd = new SqlCommand("dbo.WN_Invoice_CheckExistingBillingPeriod", conn))
                {
                    checkCmd.CommandType = CommandType.StoredProcedure;
                    checkCmd.Parameters.AddWithValue("@BookingId", b.BookingId);
                    checkCmd.Parameters.AddWithValue("@BillingPeriodStart", nextPeriodStart);
                    checkCmd.Parameters.AddWithValue("@BillingPeriodEnd", nextPeriodEnd);

                    var res = await checkCmd.ExecuteScalarAsync(stoppingToken);
                    invoiceExists = Convert.ToInt32(res) == 1;
                }

                if (invoiceExists)
                {
                    _logger.LogInformation("Invoice already exists for Booking {BookingId} period [{Start:yyyy-MM-dd} to {End:yyyy-MM-dd}]. Skipping duplicate generation.", b.BookingId, nextPeriodStart, nextPeriodEnd);
                    return NotBilled("Invoice already exists for the period.");
                }

                // Step 3: Generate Recurring Invoice via SP
                using (var genCmd = new SqlCommand("dbo.WN_Invoice_CreateRecurring", conn))
                {
                    genCmd.CommandType = CommandType.StoredProcedure;
                    genCmd.Parameters.AddWithValue("@BookingId", b.BookingId);
                    genCmd.Parameters.AddWithValue("@BillingPeriodStart", nextPeriodStart);
                    genCmd.Parameters.AddWithValue("@BillingPeriodEnd", nextPeriodEnd);

                    using var genReader = await genCmd.ExecuteReaderAsync(stoppingToken);
                    int invIdOrd = -1, numOrd = -1, totOrd = -1;
                    do
                    {
                        if (await genReader.ReadAsync(stoppingToken))
                        {
                            try { invIdOrd = genReader.GetOrdinal("InvoiceId"); } catch { }
                            try { numOrd = genReader.GetOrdinal("InvoiceNumber"); } catch { }
                            try { totOrd = genReader.GetOrdinal("TotalAmount"); } catch { }

                            if (invIdOrd >= 0 && !genReader.IsDBNull(invIdOrd))
                            {
                                if (totOrd >= 0) break;
                            }
                        }
                    } while (await genReader.NextResultAsync(stoppingToken));

                    if (invIdOrd >= 0 && !genReader.IsDBNull(invIdOrd))
                    {
                        var invoiceId = genReader.GetInt32(invIdOrd);
                        var invoiceNo = numOrd >= 0 && !genReader.IsDBNull(numOrd) ? genReader.GetString(numOrd) : "";
                        var total = totOrd >= 0 && !genReader.IsDBNull(totOrd) ? genReader.GetDecimal(totOrd) : 0m;

                        _logger.LogInformation("Successfully generated recurring invoice {InvoiceNo} (ID: {InvoiceId}) for Booking {BookingId}. Total: PKR {Total}.", invoiceNo, invoiceId, b.BookingId, total);
                        return new RecurringBillingItem(b.BookingId, RecurringBillingOutcome.Billed, invoiceId, invoiceNo);
                    }
                }
                return NotBilled("dbo.WN_Invoice_CreateRecurring made no invoice.");
            }
            finally
            {
                await UnlockBookingAsync(conn, b.BookingId);
            }
        }

        private static async Task<bool> TryLockBookingAsync(SqlConnection conn, int bookingId, CancellationToken ct)
        {
            using var cmd = new SqlCommand("dbo.WN_Lock_AcquireAppLock", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@Resource", $"wn-billing-{bookingId}");
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) >= 0; // 0 / 1 = granted, negative = held elsewhere
        }

        private static async Task UnlockBookingAsync(SqlConnection conn, int bookingId)
        {
            try
            {
                using var cmd = new SqlCommand("dbo.WN_Lock_ReleaseAppLock", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@Resource", $"wn-billing-{bookingId}");
                await cmd.ExecuteNonQueryAsync();
            }
            catch { /* the lock also ends when the connection closes */ }
        }
    }
}
