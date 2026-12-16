using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

namespace WorkNest.API.Services
{
    /// <summary>What the caller wants billed.</summary>
    public enum CombinedBillMode
    {
        /// <summary>The bookings' next un-invoiced month (the billing job, "generate next invoice").</summary>
        NextMonth,
        /// <summary>Only the month given (re-billing a month, phase 4: ending a booking). The month is required.</summary>
        ExactPeriod
    }

    public enum CombinedBillOutcome
    {
        /// <summary>The booking does not combine now: the caller bills it as it always did.</summary>
        NotCombined,
        /// <summary>One invoice was made for every booking in <see cref="CombinedBillResult.BookingIds"/>.</summary>
        Billed,
        /// <summary>Another path holds a lock, or the bookings changed while they were locked: bill none of them now, try on the next run.</summary>
        Skipped,
        /// <summary>The invoice could not be made; everything was rolled back. The message says why; nothing was billed.</summary>
        Failed
    }

    /// <summary>What a combined billing attempt did. <see cref="BookingIds"/> lists the bookings billed (empty unless Billed).</summary>
    public sealed record CombinedBillResult(CombinedBillOutcome Outcome, string? Message = null, int? InvoiceId = null, string? InvoiceNumber = null,
        decimal Total = 0m, DateTime? PeriodStart = null, DateTime? PeriodEnd = null, int? VoucherId = null)
    {
        public IReadOnlyList<int> BookingIds { get; init; } = Array.Empty<int>();
        /// <summary>The customer's other bookings that were not put on the invoice, and why.</summary>
        public IReadOnlyList<CombineExclusion> LeftOut { get; init; } = Array.Empty<CombineExclusion>();
    }

    public interface ICombinedInvoiceBuilder
    {
        /// <summary>
        /// Bills <paramref name="bookingId"/> together with the customer's other bookings that combine with it (2.1 rules), on one invoice.
        /// <paramref name="periodMonth"/>: bill only when the month to bill is this one (required for <see cref="CombinedBillMode.ExactPeriod"/>).
        /// </summary>
        Task<CombinedBillResult> TryBillAsync(int bookingId, DateTime today, CombinedBillMode mode = CombinedBillMode.NextMonth, DateTime? periodMonth = null,
            CancellationToken ct = default);

        /// <summary>True when every script the builder needs has run (CMB_01, CMB_02, CMB_40, CMB_42, CMB_43): the switch may be turned on (2.8).</summary>
        Task<bool> IsReadyAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Combined invoices (Tasks/combined_invoice_build_plan.md 2.5): one invoice for the same month of a customer's bookings at one location.
    /// The invoice is written the way the single-booking rent-schedule path (<see cref="RentScheduleJobInvoicer"/>) writes one, with the sums of the
    /// bookings' months, plus a share row per booking (WN_InvoiceBookings), every line tagged with its booking, and the voucher posted per share by
    /// dbo.WN_Invoice_PostCombinedVoucher (CMB_42) in the same transaction. Anything that fails rolls the whole invoice back.
    /// <para>
    /// Kept apart from the invoice (billed on their own by the single-booking path): a month with a deposit (the voucher procedure refuses one),
    /// a booking with two or more one-time discounts waiting for the month (WN_Invoices_Insert would claim the second against the whole invoice),
    /// a month that already has an invoice (the single path links it), and a different sales tax rate (one sales tax invoice per invoice).
    /// </para>
    /// <para>
    /// One-time discounts (step 4.6, CMB_67): each booking's one waiting discount is claimed before the invoice is made, worked out from that
    /// booking's share as WN_Invoices_Insert step 13.0 works it out from an invoice, taken off that share only, and written as its own line.
    /// Without CMB_67 on the database, a booking with a discount waiting is billed on its own, as before.
    /// </para>
    /// <para>
    /// Withholding tax: as in the single path, the procedures gross up the header, the rent lines and the breakdown from the net figures; the
    /// builder grosses up each share the same way (all bookings on one invoice have the same withholding tax setting, rule 2.1).
    /// </para>
    /// </summary>
    public sealed class CombinedInvoiceBuilder : ICombinedInvoiceBuilder
    {
        public const int LockTimeoutMs = 15000;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _scriptsReady;
        private static DateTime _scriptsCheckedUtc = DateTime.MinValue;

        private readonly string _connectionString;
        private readonly ICombinedInvoiceRepository _repo;
        private readonly IBookingScheduleService _schedule;
        private readonly ILogger _log;

        public CombinedInvoiceBuilder(IConfiguration config, ICombinedInvoiceRepository repo, IBookingScheduleService schedule, ILogger<CombinedInvoiceBuilder> log)
            : this(config.GetConnectionString("DefaultConnection") ?? config["ConnectionStrings:DefaultConnection"] ?? "", repo, schedule, log) { }

        /// <summary>For the billing job and tests: an explicit connection string and logger.</summary>
        public CombinedInvoiceBuilder(string connectionString, ICombinedInvoiceRepository repo, IBookingScheduleService schedule, ILogger log)
        {
            _connectionString = connectionString;
            _repo = repo;
            _schedule = schedule;
            _log = log;
        }

        /// <summary>The lock on a customer's bookings at one location, taken before the bookings' own rent-schedule locks.</summary>
        public static string GroupLockResource(string? customerCode, int locationId) =>
            $"wn-combined-{(customerCode ?? "").Trim().ToUpperInvariant()}-{locationId}";

        /// <summary>The number of a combined invoice: INV-REC-C{first booking}-{period start}; "-R{n}" is added by the caller when it is taken.</summary>
        public static string BaseNumber(int headerBookingId, DateTime periodStart) =>
            $"INV-REC-C{headerBookingId}-{periodStart:yyyyMMdd}";

        /// <summary>"#592 and #598", "#592, #598 and #601".</summary>
        public static string BookingList(IReadOnlyList<int> ids) =>
            ids.Count <= 1 ? string.Concat(ids.Select(i => "#" + i))
                : string.Join(", ", ids.Take(ids.Count - 1).Select(i => "#" + i)) + " and #" + ids[^1];

        /// <summary>
        /// The answer of a manual button when it made a combined invoice (2.7): which invoice, which bookings, which month, and that it waits for
        /// approval. A combined invoice is never approved or sent by the button: its PDF and e-mail per booking come in phase 3.
        /// </summary>
        public static string CreatedMessage(CombinedBillResult r) =>
            string.Create(CultureInfo.InvariantCulture,
                $"Combined invoice {r.InvoiceNumber} for bookings {BookingList(r.BookingIds)} ({r.PeriodStart:d MMM yyyy} - {r.PeriodEnd:d MMM yyyy}) ") +
            "was created and placed in the PendingApproval queue. It is sent once it is approved.";

        private static DateTime MonthOf(DateTime d) => new(d.Year, d.Month, 1);
        private static string MonthName(DateTime d) => d.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        private static CombinedBillResult NotCombined(string message, IReadOnlyList<CombineExclusion>? leftOut = null) =>
            new(CombinedBillOutcome.NotCombined, message) { LeftOut = leftOut ?? Array.Empty<CombineExclusion>() };
        private static CombinedBillResult Skipped(string message) => new(CombinedBillOutcome.Skipped, message);

        public async Task<CombinedBillResult> TryBillAsync(int bookingId, DateTime today, CombinedBillMode mode = CombinedBillMode.NextMonth, DateTime? periodMonth = null,
            CancellationToken ct = default)
        {
            today = today.Date;
            if (mode == CombinedBillMode.ExactPeriod && periodMonth == null)
                throw new ArgumentException("An exact-period bill needs the month.", nameof(periodMonth));
            DateTime? wanted = periodMonth == null ? null : MonthOf(periodMonth.Value);
            // Re-billing a month (phase 4.1, ending a booking): a booking ending today still has that month's days to bill, so "running" is judged
            // on the day before the month starts when that is earlier than today. Only who goes on the invoice uses it; the invoice is dated today.
            DateTime decideDay = mode == CombinedBillMode.ExactPeriod && wanted!.Value.AddDays(-1) < today ? wanted.Value.AddDays(-1) : today;

            // 1. Switch off or scripts missing: bill as today.
            if (!await _repo.IsSetUpAsync(ct) || !await ScriptsReadyAsync(ct))
                return NotCombined("The combined-invoice scripts have not run on this database.");
            if (!await _repo.IsSwitchOnAsync(ct)) return NotCombined(CombinedInvoiceRules.SwitchedOff);

            // 2. Candidates and rules.
            var (first, anchor) = await DecideAsync(bookingId, decideDay, ct);
            if (first == null || anchor == null) return NotCombined($"Booking {bookingId} was not found.");
            if (!first.IsCombined) return NotCombined(Why(first, bookingId), first.LeftOut);
            if (wanted != null && first.PeriodMonth != wanted)
                return NotCombined($"Booking #{bookingId}'s next rent is for {MonthName(first.PeriodMonth!.Value)}, not {MonthName(wanted.Value)}.", first.LeftOut);

            // 3. Locks: the customer's location, then each booking's rent-schedule lock in booking-number order (two runs cannot deadlock).
            await using var groupLock = await RentScheduleLock.AcquireResourceAsync(_connectionString, GroupLockResource(anchor.CustomerCode, anchor.LocationId), LockTimeoutMs, ct);
            if (groupLock == null)
            {
                _log.LogInformation("Combined invoice for booking {BookingId}: the customer's bookings are being billed by another path. Skipping.", bookingId);
                return Skipped("These bookings are being invoiced right now - try again in a moment.");
            }
            var locks = new List<RentScheduleLock>();
            try
            {
                foreach (int id in first.BookingIds.OrderBy(i => i))
                {
                    var l = await RentScheduleLock.AcquireAsync(_connectionString, id, LockTimeoutMs, ct);
                    if (l == null)
                    {
                        _log.LogInformation("Combined invoice for booking {BookingId}: booking {Other} is being billed by another path. Skipping.", bookingId, id);
                        return Skipped($"Booking #{id} is being invoiced right now - try again in a moment.");
                    }
                    locks.Add(l);
                }

                // 4. Under the locks: the rules again (stop if anything changed), then each booking's next month.
                var (again, _) = await DecideAsync(bookingId, decideDay, ct);
                if (again == null || !again.IsCombined || !again.BookingIds.SequenceEqual(first.BookingIds) || again.PeriodMonth != first.PeriodMonth)
                {
                    _log.LogInformation("Combined invoice for booking {BookingId}: the bookings changed while they were locked. Skipping.", bookingId);
                    return Skipped("The customer's bookings changed meanwhile - try again.");
                }

                await using var conn = await OpenAsync(ct);
                var leftOut = new List<CombineExclusion>(again.LeftOut);
                var picked = new List<(int Id, ScheduleInvoiceSource Src)>();
                foreach (int id in again.BookingIds)
                {
                    bool has;
                    ScheduleInvoiceSource? next;
                    try { (has, next) = await _schedule.GetNextInvoiceSourceAsync(id, ct); }
                    catch (BookingScheduleRuleException e) { leftOut.Add(new CombineExclusion(id, e.Message)); continue; }
                    string? why = SourceProblem(id, has, next, again.PeriodMonth!.Value) ?? await DatabaseProblemAsync(conn, id, next!.Figures, ct);
                    if (why != null) leftOut.Add(new CombineExclusion(id, why)); else picked.Add((id, next!));
                }
                var anchorPick = picked.FirstOrDefault(p => p.Id == bookingId);
                if (anchorPick.Src != null)
                {
                    decimal rate = anchorPick.Src.Booking.TaxPercent;
                    foreach (var p in picked.Where(p => p.Id != bookingId && p.Src.Booking.TaxPercent != rate).ToList())
                    {
                        picked.Remove(p);
                        leftOut.Add(new CombineExclusion(p.Id, $"Booking #{p.Id} charges sales tax at {p.Src.Booking.TaxPercent:0.##}%, not {rate:0.##}%."));
                    }
                }
                if (anchorPick.Src == null || picked.Count < 2)
                {
                    string msg = leftOut.FirstOrDefault(x => x.BookingId == bookingId)?.Reason
                        ?? "No other booking of the customer can go on the same invoice this month.";
                    return NotCombined(msg, leftOut);
                }

                // 5-7. One transaction.
                return await BillAsync(conn, picked.OrderBy(p => p.Id).ToList(), leftOut, today, ct);
            }
            finally
            {
                for (int i = locks.Count - 1; i >= 0; i--) await locks[i].DisposeAsync();
            }
        }

        private async Task<(CombineDecision? Decision, CombineCandidate? Anchor)> DecideAsync(int bookingId, DateTime today, CancellationToken ct)
        {
            var candidates = await _repo.GetCandidatesAsync(bookingId, today, ct);
            var anchor = candidates.FirstOrDefault(c => c.BookingId == bookingId);
            if (anchor == null) return (null, null);
            var settings = await _repo.GetSettingsAsync(anchor.CustomerCode, ct);
            return (CombinedInvoiceRules.Decide(bookingId, candidates, settings, today), anchor);
        }

        private static string Why(CombineDecision d, int bookingId) =>
            d.LeftOut.Count == 0 ? "The customer has no other running booking." :
            d.LeftOut.Select(x => x.Reason).Distinct().Count() == 1 && d.LeftOut[0].Reason is CombinedInvoiceRules.SwitchedOff or CombinedInvoiceRules.KeptSeparate
                ? d.LeftOut[0].Reason
                : $"No other booking can go on booking #{bookingId}'s invoice: " + string.Join(" ", d.LeftOut.Select(x => x.Reason).Distinct());

        /// <summary>Why this booking's next month cannot go on the combined invoice (null = it can).</summary>
        public static string? SourceProblem(int bookingId, bool hasSchedule, ScheduleInvoiceSource? next, DateTime month)
        {
            string b = $"Booking #{bookingId}";
            if (!hasSchedule) return $"{b} has no rent schedule.";
            if (next == null) return $"{b} has nothing left to bill.";
            if (!next.AnyRowInvoiced) return $"{b} has not had its first invoice yet.";
            var f = next.Figures;
            if (MonthOf(f.PeriodStart) != MonthOf(month)) return $"{b}'s next rent is for {MonthName(MonthOf(f.PeriodStart))}, not {MonthName(MonthOf(month))}.";
            if (f.Deposit != 0m) return $"{b}'s month carries a security deposit, so it is billed on its own.";
            return null;
        }

        private static async Task<string?> DatabaseProblemAsync(SqlConnection conn, int bookingId, ScheduleInvoiceFigures f, CancellationToken ct)
        {
            using (var chk = new SqlCommand("dbo.WN_Invoice_CheckExistingBillingPeriod", conn) { CommandType = CommandType.StoredProcedure })
            {
                chk.Parameters.AddWithValue("@BookingId", bookingId);
                chk.Parameters.AddWithValue("@BillingPeriodStart", f.PeriodStart);
                chk.Parameters.AddWithValue("@BillingPeriodEnd", f.PeriodEnd);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync(ct)) == 1)
                    return $"Booking #{bookingId} already has an invoice for {f.PeriodStart:yyyy-MM-dd} to {f.PeriodEnd:yyyy-MM-dd}; it is linked on its own.";
            }
            // One-time discounts (step 4.6): one waiting is applied to the booking's share (CMB_67); two or more, or no CMB_67, bill it on its own.
            using var otd = new SqlCommand(@"
                IF OBJECT_ID(N'dbo.WN_OneTimeDiscounts', N'U') IS NULL SELECT 0;
                ELSE IF OBJECT_ID(N'dbo.WN_CombinedInvoice_ClaimOneTimeDiscount', N'P') IS NULL
                    SELECT CASE WHEN EXISTS (
                        SELECT 1 FROM dbo.WN_OneTimeDiscounts WITH (NOLOCK)
                         WHERE BookingId = @b AND Status = 'Pending'
                           AND (AppliesTo = 'Invoice' OR (AppliesTo = 'Month' AND TargetMonth <= @e AND EOMONTH(TargetMonth) >= @s))) THEN -1 ELSE 0 END;
                ELSE SELECT COUNT(*) FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(@b, @s, @e);", conn);
            otd.Parameters.AddWithValue("@b", bookingId);
            otd.Parameters.Add("@s", SqlDbType.Date).Value = f.PeriodStart.Date;
            otd.Parameters.Add("@e", SqlDbType.Date).Value = f.PeriodEnd.Date;
            int waiting = Convert.ToInt32(await otd.ExecuteScalarAsync(ct));
            if (waiting == -1)
                return $"Booking #{bookingId} has a one-time discount waiting, so it is billed on its own.";
            if (waiting > 1)
                return $"Booking #{bookingId} has {waiting} one-time discounts waiting for this month, so it is billed on its own.";
            return null;
        }

        private sealed record Heads(int? Receivable, int? Rent, int? Services, int? SalesTax, int? Security);

        private async Task<CombinedBillResult> BillAsync(SqlConnection conn, List<(int Id, ScheduleInvoiceSource Src)> picked, List<CombineExclusion> leftOut,
            DateTime today, CancellationToken ct)
        {
            var header = picked[0];
            var hb = header.Src.Booking;
            var ids = picked.Select(p => p.Id).ToList();
            var shares = picked.Select((p, i) => CombinedInvoiceShares.FromFigures(p.Id, i + 1, p.Src.Figures)).ToList();
            var sum = CombinedInvoiceShares.Sum(shares);   // again after the one-time discounts are claimed (step 4.6)
            DateTime start = shares.Min(s => s.PeriodStart), end = shares.Max(s => s.PeriodEnd);
            int months = picked.Max(p => p.Src.Figures.Months);

            string baseNumber = BaseNumber(header.Id, start);
            string number = baseNumber;
            for (int seq = 2; await InvoiceNumberExistsAsync(conn, number, ct); seq++) number = $"{baseNumber}-R{seq}";
            var due = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
            string notes = $"Recurring Invoice for Period {start:yyyy-MM-dd} to {end:yyyy-MM-dd} - Combined invoice for bookings "
                + string.Join(", ", ids.Select(i => "#" + i))
                + string.Concat(picked.Select(p => RentScheduleInvoiceShape.CreditNote(p.Src.Figures)));
            var offer = CombinedOffer(picked);

            using var tx = conn.BeginTransaction();
            try
            {
                var heads = new Dictionary<int, Heads>();
                foreach (int id in ids) heads[id] = await ResolveHeadsAsync(conn, tx, id, today, ct);
                var h = heads[header.Id];

                // 5.0 One-time discounts (step 4.6, CMB_67): each booking's waiting discount is claimed now, from its share, so WN_Invoices_Insert
                // finds none left for the header booking; the share (and so the sums) carry it from here on. A booking with two or more waiting
                // was left out (DatabaseProblemAsync).
                var otds = new List<(int BookingId, int OtdId)>();
                // The table too: a CMB_67 run on a database without one-time discounts could leave the procedure behind, failing every bill.
                if (Convert.ToInt32(await ScalarAsync(conn, tx, @"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_OneTimeDiscounts', N'U') IS NULL
                        OR OBJECT_ID(N'dbo.WN_CombinedInvoice_ClaimOneTimeDiscount', N'P') IS NULL THEN 0 ELSE 1 END;", ct)) == 1)
                {
                    for (int i = 0; i < shares.Count; i++)
                    {
                        var s = shares[i];
                        using var claim = new SqlCommand("dbo.WN_CombinedInvoice_ClaimOneTimeDiscount", conn, tx) { CommandType = CommandType.StoredProcedure };
                        claim.Parameters.AddWithValue("@BookingId", s.BookingId);
                        claim.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = s.PeriodStart;
                        claim.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = s.PeriodEnd;
                        claim.Parameters.AddWithValue("@BillingPeriodMonths", picked[i].Src.Figures.Months);
                        claim.Parameters.AddWithValue("@RoomRentExclTax", s.RoomRentExclTax);
                        claim.Parameters.AddWithValue("@DiscountTotal", s.Discount);
                        claim.Parameters.AddWithValue("@SubTotal", s.Rent);
                        var pOtd = new SqlParameter("@OtdId", SqlDbType.Int) { Direction = ParameterDirection.Output };
                        var pAmt = new SqlParameter("@OtdAmount", SqlDbType.Decimal) { Direction = ParameterDirection.Output, Precision = 18, Scale = 2 };
                        claim.Parameters.Add(pOtd);
                        claim.Parameters.Add(pAmt);
                        await claim.ExecuteNonQueryAsync(ct);
                        if (pOtd.Value is DBNull or null) continue;
                        shares[i] = CombinedInvoiceShares.ApplyOneTimeDiscount(s, Convert.ToDecimal(pAmt.Value));
                        otds.Add((s.BookingId, Convert.ToInt32(pOtd.Value)));
                    }
                    sum = CombinedInvoiceShares.Sum(shares);
                }

                // 5.1 The invoice, as the single path writes one, with the sums; no voucher yet (posted per share at the end).
                int invoiceId;
                string generatedNumber;
                using (var cmd = new SqlCommand("dbo.WN_Invoices_Insert", conn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    cmd.Parameters.AddWithValue("@UserId", hb.UserId);
                    cmd.Parameters.AddWithValue("@BookingId", header.Id);
                    cmd.Parameters.AddWithValue("@InvoiceNumber", number);
                    cmd.Parameters.AddWithValue("@IssuedOn", today);
                    cmd.Parameters.AddWithValue("@DueOn", due);
                    cmd.Parameters.AddWithValue("@SubTotal", sum.Rent);
                    cmd.Parameters.AddWithValue("@DiscountTotal", sum.Discount);
                    cmd.Parameters.AddWithValue("@TaxTotal", sum.Tax);
                    cmd.Parameters.AddWithValue("@GrandTotal", sum.GrandTotal);
                    cmd.Parameters.AddWithValue("@PaidTotal", 0m);
                    cmd.Parameters.AddWithValue("@CurrencyCode", "PKR");
                    cmd.Parameters.AddWithValue("@Notes", notes);
                    cmd.Parameters.AddWithValue("@InvoiceTypeId", 2);
                    cmd.Parameters.AddWithValue("@AdvanceRentMonths", months);
                    cmd.Parameters.AddWithValue("@SecurityDepositMonths", 0);    // 0: never adds the booking's deposit
                    cmd.Parameters.AddWithValue("@SecurityDepositAmount", 0m);
                    cmd.Parameters.AddWithValue("@BillingPeriodMonths", months);
                    cmd.Parameters.AddWithValue("@BillingPeriodStart", start);
                    cmd.Parameters.AddWithValue("@BillingPeriodEnd", end);
                    // The header booking's heads as WN_Invoices_Insert would resolve them (CMB_40), so the stored columns equal the voucher's.
                    cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)h.Receivable ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@RentAccountId", (object?)h.Rent ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@AccountsCoaId", (object?)h.Rent ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)h.Services ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SalesTaxId", (object?)h.SalesTax ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)h.Security ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SyncCustomerVendor", true);
                    cmd.Parameters.AddWithValue("@PostToLedger", false);
                    cmd.Parameters.AddWithValue("@RoomRentExclTax", sum.RoomRentExclTax);
                    cmd.Parameters.AddWithValue("@ServiceCharges", sum.ServiceCharge);
                    cmd.Parameters.AddWithValue("@TaxOnServiceCharges", sum.Tax);
                    var pId = new SqlParameter("@InvoiceId", SqlDbType.Int) { Direction = ParameterDirection.Output };
                    var pNum = new SqlParameter("@GeneratedInvoiceNumber", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
                    cmd.Parameters.Add(pId);
                    cmd.Parameters.Add(pNum);
                    var rc = cmd.Parameters.Add("@RetVal", SqlDbType.Int);
                    rc.Direction = ParameterDirection.ReturnValue;
                    await cmd.ExecuteNonQueryAsync(ct);
                    if (rc.Value is int r && r != 0 || pId.Value is DBNull or null || Convert.ToInt32(pId.Value) <= 0)
                        throw new InvalidOperationException($"WN_Invoices_Insert failed to create the combined invoice for bookings {string.Join(", ", ids)}.");
                    invoiceId = Convert.ToInt32(pId.Value);
                    generatedNumber = pNum.Value is string s ? s : number;
                }

                // 5.2 Approval queue, as the single path.
                await ExecAsync(conn, tx, "UPDATE dbo.WN_Invoices SET ApprovalStatus = 'PendingApproval' WHERE Id = @id", ct, ("@id", invoiceId));

                // WN_Invoices_Insert claims a one-time discount of the header booking only, against the whole invoice: the waiting ones were
                // claimed in 5.0 (or their bookings left out), so it must have claimed none.
                if (Convert.ToInt32(await ScalarAsync(conn, tx, @"IF OBJECT_ID(N'dbo.WN_OneTimeDiscounts', N'U') IS NULL SELECT 0;
                        ELSE SELECT COUNT(*) FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @id;", ct, ("@id", invoiceId))) > 0)
                    throw new InvalidOperationException("A one-time discount was applied to the combined invoice; it must be billed per booking.");

                // The header as the procedure wrote it: a withholding-tax invoice is grossed up, and each share is grossed up the same way.
                decimal headerTotal;
                decimal? whtRate = null;
                using (var rd = new SqlCommand("SELECT GrandTotal, InvoiceTypeId, WHTRate FROM dbo.WN_Invoices WHERE Id = @id", conn, tx))
                {
                    rd.Parameters.AddWithValue("@id", invoiceId);
                    await using var r = await rd.ExecuteReaderAsync(ct);
                    await r.ReadAsync(ct);
                    headerTotal = Convert.ToDecimal(r.GetValue(0));
                    int type = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1));
                    decimal rate = r.IsDBNull(2) ? 0m : Convert.ToDecimal(r.GetValue(2));
                    if (type == 6 && rate > 0m && rate < 100m) whtRate = rate;
                }
                IReadOnlyList<CombinedShare> finalShares = whtRate != null
                    ? CombinedInvoiceShares.GrossUpForWithholdingTax(shares, whtRate.Value, headerTotal)
                    : CombinedInvoiceShares.SettleRounding(shares, headerTotal);

                // OFFER_02: one offer record per invoice; each booking's offer part is on its share.
                if (offer != null)
                    await OfferSnapshotStore.WriteAsync(conn, OfferEntity.Invoice, invoiceId, offer, ct, tx);

                // 5.3 Each booking's transfer credit, as the single path (0 rows = the balance changed: roll back).
                foreach (var p in picked.Where(p => p.Src.Figures.TransferCredit > 0m))
                {
                    var f = p.Src.Figures;
                    if (!await TransferCreditStore.IsAvailableAsync(conn, tx, ct)
                        || await TransferCreditStore.ConsumeAsync(conn, tx, p.Id, f.TransferCredit, invoiceId, $"Applied to invoice {generatedNumber}", ct) == null)
                        throw new InvalidOperationException($"The transfer credit of booking {p.Id} changed meanwhile; nothing was billed.");
                    await TransferCreditStore.SetRowCreditsAsync(conn, tx, p.Id, TransferCreditMath.SplitOverRows(p.Src.Rows, f.TransferCredit), ct);
                }

                // 5.4 Each booking's lines, tagged with the booking (CMB_43).
                short sort = 1;
                foreach (var p in picked)
                    foreach (var line in RentScheduleInvoiceShape.JobLines(p.Src, p.Src.Booking.SpaceName))
                        await InsertLineAsync(conn, tx, invoiceId, p.Id, line.ChargeTypeId, line.Description, line.Quantity, line.UnitPrice, sort++, line.DiscountAmount, line.BookingDetailId, ct);

                // 5.5 The share rows, each with its booking's heads.
                foreach (var s in finalShares)
                    await InsertShareAsync(conn, tx, invoiceId, s, heads[s.BookingId], ct);

                // 5.5b Each claimed one-time discount: linked to the invoice, with its line tagged with its booking and its audit row (CMB_67).
                foreach (var (bookingId, otdId) in otds)
                {
                    using var fin = new SqlCommand("dbo.WN_CombinedInvoice_FinishOneTimeDiscount", conn, tx) { CommandType = CommandType.StoredProcedure };
                    fin.Parameters.AddWithValue("@OtdId", otdId);
                    fin.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    fin.Parameters.AddWithValue("@BookingId", bookingId);
                    fin.Parameters.AddWithValue("@SortOrder", sort++);
                    await fin.ExecuteNonQueryAsync(ct);
                }

                // 5.6 The breakdown and the sales tax invoice with the sums, as the single path (net figures; the procedure keeps a WHT gross-up).
                using (var upd = new SqlCommand("dbo.WN_UpdateInvoiceBreakdown", conn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    upd.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    upd.Parameters.AddWithValue("@SubTotal", sum.Rent);
                    upd.Parameters.AddWithValue("@DiscountTotal", sum.Discount);
                    upd.Parameters.AddWithValue("@TaxTotal", sum.Tax);
                    upd.Parameters.AddWithValue("@GrandTotal", sum.GrandTotal);
                    upd.Parameters.AddWithValue("@BillingPeriodStart", start);
                    upd.Parameters.AddWithValue("@BillingPeriodEnd", end);
                    upd.Parameters.AddWithValue("@AdvanceRentMonths", months);
                    upd.Parameters.AddWithValue("@SecurityDepositMonths", 0);
                    upd.Parameters.AddWithValue("@SecurityDepositAmount", 0m);
                    upd.Parameters.AddWithValue("@RoomRentExclTax", sum.RoomRentExclTax);
                    upd.Parameters.AddWithValue("@ServiceCharges", sum.ServiceCharge);
                    upd.Parameters.AddWithValue("@TaxOnServiceCharges", sum.Tax);
                    upd.Parameters.AddWithValue("@RentAccountId", (object?)h.Rent ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@SecurityReceivedId", (object?)h.Security ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@ServicesIncomeId", (object?)h.Services ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@SalesTaxId", (object?)h.SalesTax ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@AccountReceivableId", (object?)h.Receivable ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@AccountsCoaId", (object?)h.Rent ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@DueOn", due);
                    await upd.ExecuteNonQueryAsync(ct);
                }
                if (sum.Tax > 0)
                {
                    using var ens = new SqlCommand("dbo.WN_EnsureCustomerSTInvoice", conn, tx) { CommandType = CommandType.StoredProcedure };
                    ens.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    ens.Parameters.AddWithValue("@PublicId", DBNull.Value);
                    ens.Parameters.AddWithValue("@STInvoiceNumber", generatedNumber.Replace("INV-", "ST-INV-"));
                    ens.Parameters.AddWithValue("@RoomRentAmount", sum.RoomRentExclTax);
                    ens.Parameters.AddWithValue("@ServiceChargeAmount", sum.ServiceCharge);
                    ens.Parameters.AddWithValue("@STTaxRate", hb.TaxPercent);
                    ens.Parameters.AddWithValue("@SubTotal", sum.ServiceCharge);
                    ens.Parameters.AddWithValue("@TaxAmount", sum.Tax);
                    ens.Parameters.AddWithValue("@GrandTotal", sum.ServiceCharge + sum.Tax);
                    await ens.ExecuteNonQueryAsync(ct);
                }

                // 5.7 Withholding tax: nothing more. The single path has no step of its own: WN_Invoices_Insert, WN_InsertInvoiceLine and
                // WN_UpdateInvoiceBreakdown gross up from the net figures, and the voucher posts the grossed-up total (no WHT line).
                await CheckHeaderAsync(conn, tx, invoiceId, finalShares, ct);

                // 5.8 Each booking's schedule rows (and room rows); a row taken meanwhile rolls everything back.
                foreach (var p in picked)
                {
                    var f = p.Src.Figures;
                    if (!await RentScheduleBookingRepository.MarkRowsInvoicedAsync(conn, tx, p.Id, f.RowNos, invoiceId, ct))
                        throw new InvalidOperationException($"The rent schedule rows of booking {p.Id} were invoiced meanwhile; nothing was billed.");
                    if (p.Src.Rooms != null)
                        await MultiRoomInvoiceRepository.MarkRoomRowsInvoicedAsync(conn, tx, p.Id, f.RowNos, invoiceId, ct);
                }

                // 5.9 The voucher, per share (CMB_42). It refuses (and dooms the transaction) when anything does not add up.
                int? voucherId;
                using (var v = new SqlCommand("dbo.WN_Invoice_PostCombinedVoucher", conn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    v.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    var pV = new SqlParameter("@VoucherId", SqlDbType.Int) { Direction = ParameterDirection.Output };
                    v.Parameters.Add(pV);
                    await v.ExecuteNonQueryAsync(ct);
                    voucherId = pV.Value is DBNull or null ? null : Convert.ToInt32(pV.Value);
                }

                await tx.CommitAsync(ct);
                decimal total = finalShares.Sum(s => s.Total);
                _log.LogInformation("Generated combined invoice {InvoiceNo} (ID: {InvoiceId}) for bookings {Bookings}, period {Start:yyyy-MM-dd} to {End:yyyy-MM-dd}, voucher {VoucherId}. Total: PKR {Total}.",
                    generatedNumber, invoiceId, string.Join(",", ids), start, end, voucherId, total);
                return new CombinedBillResult(CombinedBillOutcome.Billed, null, invoiceId, generatedNumber, total, start, end, voucherId)
                    { BookingIds = ids, LeftOut = leftOut };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
                _log.LogError(e, "Combined invoice for bookings {Bookings} failed; nothing was billed.", string.Join(",", ids));
                return new CombinedBillResult(CombinedBillOutcome.Failed, e.Message) { LeftOut = leftOut };
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
                throw;
            }
        }

        /// <summary>
        /// The invoice's offer record (OFFER_02): written when the bookings whose month has an offer part all carry the same offer, with the parts
        /// added up; otherwise none (each booking's offer part is on its share either way). Null when no month has an offer part.
        /// </summary>
        public static OfferSnapshot? CombinedOffer(IReadOnlyList<(int Id, ScheduleInvoiceSource Src)> picked)
        {
            var withOffer = picked.Select(p => (p.Id, Offer: RentScheduleInvoiceShape.InvoiceOffer(p.Src))).Where(x => x.Offer != null).ToList();
            if (withOffer.Count == 0) return null;
            if (withOffer.Select(x => x.Offer!.OfferId).Distinct().Count() > 1) return null;
            var o = withOffer[0].Offer!;
            if (withOffer.Count == 1) return o;
            return new OfferSnapshot
            {
                OfferId = o.OfferId, OfferName = o.OfferName, OfferDiscountType = o.OfferDiscountType, OfferDiscountValue = o.OfferDiscountValue,
                OfferApplyTo = o.OfferApplyTo, OfferApplyToDeposit = o.OfferApplyToDeposit,
                OfferDiscountAmount = withOffer.Sum(x => x.Offer!.OfferDiscountAmount ?? 0m),
                ManualDiscountAmount = withOffer.Sum(x => x.Offer!.ManualDiscountAmount ?? 0m),
                FinalMonthlyRent = null, FinalSecurityDeposit = null   // per booking; not one figure for several bookings
            };
        }

        /// <summary>The header after the breakdown must equal the shares: total, room rent, service charge and tax; no deposit.</summary>
        private static async Task CheckHeaderAsync(SqlConnection conn, SqlTransaction tx, int invoiceId, IReadOnlyList<CombinedShare> shares, CancellationToken ct)
        {
            using var rd = new SqlCommand(@"SELECT ISNULL(GrandTotal, 0), ISNULL(RoomRentExclTax, 0), ISNULL(ServiceCharges, 0), ISNULL(TaxOnServiceCharges, 0),
                ISNULL(SecurityDepositAmount, 0) FROM dbo.WN_Invoices WHERE Id = @id", conn, tx);
            rd.Parameters.AddWithValue("@id", invoiceId);
            await using var r = await rd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            decimal D(int i) => Math.Round(Convert.ToDecimal(r.GetValue(i)), 2);
            var checks = new[]
            {
                ("total", D(0), shares.Sum(s => s.Total)),
                ("room rent", D(1), shares.Sum(s => s.RoomRentExclTax)),
                ("service charge", D(2), shares.Sum(s => s.ServiceCharge)),
                ("tax", D(3), shares.Sum(s => s.Tax)),
                ("deposit", D(4), 0m)
            };
            foreach (var (name, header, parts) in checks)
                if (Math.Abs(header - parts) > 0.005m)
                    throw new InvalidOperationException($"The combined invoice's {name} is {header:N2} but the bookings' shares add up to {parts:N2}.");
        }

        private static async Task<Heads> ResolveHeadsAsync(SqlConnection conn, SqlTransaction tx, int bookingId, DateTime onDate, CancellationToken ct)
        {
            using var cmd = new SqlCommand(@"SELECT AccountReceivableId, RentAccountId, ServicesIncomeId, SalesTaxId, SecurityReceivedId
                FROM dbo.WN_Invoice_ResolveAccounts(@b, @d)", conn, tx);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.Add("@d", SqlDbType.Date).Value = onDate.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return new Heads(null, null, null, null, null);
            int? I(int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i));
            return new Heads(I(0), I(1), I(2), I(3), I(4));
        }

        private static async Task InsertShareAsync(SqlConnection conn, SqlTransaction tx, int invoiceId, CombinedShare s, Heads h, CancellationToken ct)
        {
            using var cmd = new SqlCommand(@"INSERT INTO dbo.WN_InvoiceBookings
                    (InvoiceId, BookingId, SortOrder, PeriodStart, PeriodEnd, Rent, Discount, OfferDiscount, ServiceCharge, RoomRentExclTax, Tax,
                     TransferCredit, Total, RentAccountId, ServicesIncomeId, SalesTaxId)
                VALUES (@InvoiceId, @BookingId, @SortOrder, @PeriodStart, @PeriodEnd, @Rent, @Discount, @OfferDiscount, @ServiceCharge, @RoomRentExclTax, @Tax,
                     @TransferCredit, @Total, @RentAccountId, @ServicesIncomeId, @SalesTaxId);", conn, tx);
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            cmd.Parameters.AddWithValue("@BookingId", s.BookingId);
            cmd.Parameters.AddWithValue("@SortOrder", s.SortOrder);
            cmd.Parameters.Add("@PeriodStart", SqlDbType.Date).Value = s.PeriodStart.Date;
            cmd.Parameters.Add("@PeriodEnd", SqlDbType.Date).Value = s.PeriodEnd.Date;
            foreach (var (name, value) in new[] { ("@Rent", s.Rent), ("@Discount", s.Discount), ("@OfferDiscount", s.OfferDiscount), ("@ServiceCharge", s.ServiceCharge),
                         ("@RoomRentExclTax", s.RoomRentExclTax), ("@Tax", s.Tax), ("@TransferCredit", s.TransferCredit), ("@Total", s.Total) })
                cmd.Parameters.Add(new SqlParameter(name, SqlDbType.Decimal) { Precision = 18, Scale = 2, Value = value });
            cmd.Parameters.AddWithValue("@RentAccountId", (object?)h.Rent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)h.Services ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SalesTaxId", (object?)h.SalesTax ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static async Task InsertLineAsync(SqlConnection conn, SqlTransaction tx, int invoiceId, int bookingId, byte chargeTypeId, string description, decimal qty,
            decimal unitPrice, short sort, decimal discountAmount, int? bookingDetailId, CancellationToken ct)
        {
            using var cmd = new SqlCommand("dbo.WN_InsertInvoiceLine", conn, tx) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            cmd.Parameters.AddWithValue("@ChargeTypeId", chargeTypeId);
            cmd.Parameters.AddWithValue("@Description", description);
            cmd.Parameters.AddWithValue("@Quantity", qty);
            cmd.Parameters.AddWithValue("@UnitPrice", unitPrice);
            cmd.Parameters.AddWithValue("@DiscountAmount", discountAmount);
            cmd.Parameters.AddWithValue("@TaxRate", 0m);
            cmd.Parameters.AddWithValue("@SortOrder", sort);
            if (bookingDetailId != null) cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId.Value);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);   // CMB_43
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static async Task<bool> InvoiceNumberExistsAsync(SqlConnection conn, string number, CancellationToken ct)
        {
            using var cmd = new SqlCommand("SELECT COUNT(1) FROM dbo.WN_Invoices WITH (NOLOCK) WHERE InvoiceNumber = @n", conn);
            cmd.Parameters.AddWithValue("@n", number);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
        }

        private static async Task ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] ps)
        {
            using var cmd = new SqlCommand(sql, conn, tx);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static async Task<object?> ScalarAsync(SqlConnection conn, SqlTransaction tx, string sql, CancellationToken ct, params (string Name, object Value)[] ps)
        {
            using var cmd = new SqlCommand(sql, conn, tx);
            foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
            return await cmd.ExecuteScalarAsync(ct);
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync(ct);
            using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;", conn);
            await cmd.ExecuteNonQueryAsync(ct);
            return conn;
        }

        public async Task<bool> IsReadyAsync(CancellationToken ct = default) => await _repo.IsSetUpAsync(ct) && await ScriptsReadyAsync(ct);

        /// <summary>CMB_40 (the resolver), CMB_42 (the voucher procedure) and CMB_43 (the line's booking) have run. A yes is kept, a no rechecked every minute.</summary>
        private async Task<bool> ScriptsReadyAsync(CancellationToken ct)
        {
            if (_scriptsReady) return true;
            if (DateTime.UtcNow - _scriptsCheckedUtc < RecheckEvery) return false;
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync(ct);
            using var cmd = new SqlCommand(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_Invoice_ResolveAccounts', N'IF') IS NOT NULL
                  AND OBJECT_ID(N'dbo.WN_Invoice_PostCombinedVoucher', N'P') IS NOT NULL
                  AND EXISTS (SELECT 1 FROM sys.parameters WHERE object_id = OBJECT_ID(N'dbo.WN_InsertInvoiceLine') AND name = N'@BookingId')
                THEN 1 ELSE 0 END", conn);
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            _scriptsCheckedUtc = DateTime.UtcNow;
            _scriptsReady = ok;
            return ok;
        }
    }
}
