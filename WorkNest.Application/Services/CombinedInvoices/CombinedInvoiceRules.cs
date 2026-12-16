using System.Globalization;
using WorkNest.Application.Services.BookingEnds;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>
    /// One running booking of a customer, as the combining rules see it (build plan 2.1). The repository (2.2) fills it in;
    /// nothing here reads the database.
    /// </summary>
    public sealed record CombineCandidate
    {
        public int BookingId { get; init; }
        /// <summary>WN_Bookings.CustomerCode: bookings combine only within one customer.</summary>
        public string? CustomerCode { get; init; }
        public int LocationId { get; init; }
        /// <summary>WN_Bookings.BookingStatusId. Running means 1, 2, 5 or 33 (as WN_Billing_GetDueBookings) and EndOn after today.</summary>
        public byte StatusId { get; init; }
        public DateTime? EndOn { get; init; }
        /// <summary>WN_Bookings.BookingKind: "DayPass" never combines.</summary>
        public string? BookingKind { get; init; }
        public bool HasRentSchedule { get; init; }
        /// <summary>The booking's first invoice (deposit, part month, advance rent) has been made. Until then it is billed on its own.</summary>
        public bool FirstInvoiceMade { get; init; }
        /// <summary>The first rent schedule row not on a live invoice; null when nothing is left to bill.</summary>
        public DateTime? NextPeriodStart { get; init; }
        public DateTime? NextPeriodEnd { get; init; }
        /// <summary>WN_Bookings.BillingPeriodMonths, already defaulted by the caller as the billing job does.</summary>
        public int BillingCycleMonths { get; init; }
        /// <summary>WN_Bookings.SendWHTInvoice.</summary>
        public bool SendsWhtInvoice { get; init; }
        /// <summary>WN_Bookings.WHTaxId. Compared even when no WHT invoice is sent, because WN_Invoices_Insert reads it either way.</summary>
        public int? WhtTaxId { get; init; }
        /// <summary>The receivable account WN_Invoices_Insert would use (build plan 2.3); null when it cannot be found.</summary>
        public int? ReceivableAccountId { get; init; }
        /// <summary>The exit date of the booking's issued notice (the latest WN_NoticePeriods row with Status 'Issued'), if any. As the
        /// billing job: a rent period that starts after it is not billed, so the booking is not put on that month's combined invoice.</summary>
        public DateTime? NoticeExitDate { get; init; }
    }

    /// <summary>The two controls: the system switch (WN_BillingSettings CombineInvoices) and the customer's "keep invoices separate" option.</summary>
    public sealed record CombineSettings(bool SwitchOn, bool CustomerKeepsSeparate);

    /// <summary>A booking that is not on the invoice, with the reason to show staff.</summary>
    public sealed record CombineExclusion(int BookingId, string Reason);

    /// <summary>
    /// The result for one booking due for billing. <see cref="BookingIds"/> is in ascending order and always holds the booking
    /// asked about; with one id the invoice is an ordinary one, exactly as today. The first id is the header booking
    /// (WN_Invoices.BookingId), so the header is the same whichever booking the billing job reaches first.
    /// </summary>
    public sealed record CombineDecision(int AnchorBookingId, IReadOnlyList<int> BookingIds, DateTime? PeriodMonth, IReadOnlyList<CombineExclusion> LeftOut)
    {
        public bool IsCombined => BookingIds.Count > 1;
        public int HeaderBookingId => BookingIds[0];
    }

    /// <summary>One booking a booking's monthly invoice will be combined with, and from which month (3.1).</summary>
    public sealed record CombineForecastPart(int BookingId, DateTime From);

    /// <summary>
    /// What <see cref="CombinedInvoiceRules.Forecast"/> says about a booking (3.1): the bookings it will be combined with and from when, or
    /// why it will not be. <see cref="LeftOut"/>: the customer's other bookings that will not be on it, and why.
    /// </summary>
    public sealed record CombineForecast(IReadOnlyList<CombineForecastPart> With, string? NotCombinedReason, IReadOnlyList<CombineExclusion> LeftOut)
    {
        public bool WillCombine => With.Count > 0;
        public IReadOnlyList<int> CombinedWith => With.Select(w => w.BookingId).ToList();
        /// <summary>The first month the booking is on a combined invoice; null when it will not be.</summary>
        public DateTime? CombinedFrom => With.Count == 0 ? null : With.Min(w => w.From);
        /// <summary>One sentence for staff.</summary>
        public string Message => WillCombine
            ? $"This booking's monthly invoice will be combined with {CombinedInvoiceRules.WithText(With)}."
            : NotCombinedReason ?? "";

        public static CombineForecast NotCombined(string reason, IReadOnlyList<CombineExclusion>? leftOut = null) =>
            new(Array.Empty<CombineForecastPart>(), reason, leftOut ?? Array.Empty<CombineExclusion>());
    }

    /// <summary>
    /// The rules of combining a customer's monthly rent invoices (Tasks/combined_invoice_plan.md section 2), pure and static.
    /// Every rule lives here and nowhere else. Only the monthly rent invoice is decided here: first invoices, surcharges,
    /// custom and transfer invoices never come to these rules and stay separate.
    /// </summary>
    public static class CombinedInvoiceRules
    {
        public const string SwitchedOff = "Combined invoices are switched off.";
        public const string KeptSeparate = "The customer's invoices are kept separate.";

        /// <summary>
        /// Which of <paramref name="candidates"/> go on one invoice with <paramref name="anchorBookingId"/> (the booking due for billing).
        /// <paramref name="candidates"/> are the customer's bookings and must include the anchor; <paramref name="today"/> is the business date.
        /// </summary>
        public static CombineDecision Decide(int anchorBookingId, IReadOnlyList<CombineCandidate> candidates, CombineSettings settings, DateTime today)
        {
            ArgumentNullException.ThrowIfNull(candidates);
            ArgumentNullException.ThrowIfNull(settings);
            var anchor = candidates.FirstOrDefault(c => c.BookingId == anchorBookingId)
                ?? throw new ArgumentException($"Booking {anchorBookingId} is not among the candidates.", nameof(candidates));
            var others = candidates.Where(c => c.BookingId != anchorBookingId).GroupBy(c => c.BookingId).Select(g => g.First())
                .OrderBy(c => c.BookingId).ToList();

            string? anchorProblem = OwnProblem(anchor, today);
            DateTime? month = anchorProblem == null ? MonthOf(anchor.NextPeriodStart!.Value) : null;

            string? everyone = !settings.SwitchOn ? SwitchedOff
                : settings.CustomerKeepsSeparate ? KeptSeparate
                : anchorProblem;
            if (everyone != null)
                return Alone(anchor, month, others.Select(o => new CombineExclusion(o.BookingId, everyone)));

            var ids = new List<int> { anchor.BookingId };
            var leftOut = new List<CombineExclusion>();
            foreach (var o in others)
            {
                string? why = Difference(anchor, o, today);
                if (why == null) ids.Add(o.BookingId); else leftOut.Add(new CombineExclusion(o.BookingId, why));
            }
            ids.Sort();
            return new CombineDecision(anchor.BookingId, ids, month, leftOut);
        }

        /// <summary>Null when the booking can be on a combined invoice at all, otherwise why not. Checked in this order.</summary>
        public static string? OwnProblem(CombineCandidate c, DateTime today)
        {
            string b = Name(c);
            if (!IsRunning(c, today)) return $"{b} is not running.";
            if (string.Equals(c.BookingKind?.Trim(), "DayPass", StringComparison.OrdinalIgnoreCase)) return $"{b} is a day pass.";
            if (!c.HasRentSchedule) return $"{b} has no rent schedule.";
            if (!c.FirstInvoiceMade) return $"{b} has not had its first invoice yet.";
            if (c.NextPeriodStart == null || c.NextPeriodEnd == null) return $"{b} has nothing left to bill.";
            if (LeavesBefore(c, c.NextPeriodStart.Value)) return $"{b} is under notice and leaves on {Day(c.NoticeExitDate!.Value)}, before its next rent month.";
            if (c.ReceivableAccountId is not > 0) return $"{b} has no receivable account.";
            return null;
        }

        /// <summary>Running: an active status (as WN_Billing_GetDueBookings) and not ended by today.</summary>
        public static bool IsRunning(CombineCandidate c, DateTime today) =>
            BookingEndRules.IsActive(c.StatusId) && (c.EndOn == null || c.EndOn.Value.Date > today.Date);

        private static string? Difference(CombineCandidate a, CombineCandidate o, DateTime today)
        {
            string b = Name(o);
            if (!string.Equals(Code(a), Code(o), StringComparison.OrdinalIgnoreCase)) return $"{b} belongs to another customer.";
            if (o.LocationId != a.LocationId) return $"{b} is at a different location.";
            string? own = OwnProblem(o, today);
            if (own != null) return own;
            DateTime am = MonthOf(a.NextPeriodStart!.Value), om = MonthOf(o.NextPeriodStart!.Value);
            if (om != am) return $"{b}'s next rent is for {MonthName(om)}, not {MonthName(am)}.";
            if (o.BillingCycleMonths != a.BillingCycleMonths)
                return $"{b} is billed {Cycle(o.BillingCycleMonths)}, and {Name(a).ToLowerInvariant()} {Cycle(a.BillingCycleMonths)}.";
            if (o.SendsWhtInvoice != a.SendsWhtInvoice || o.WhtTaxId != a.WhtTaxId)
                return $"{b} has a different withholding tax setting from {Name(a).ToLowerInvariant()}.";
            if (o.ReceivableAccountId != a.ReceivableAccountId)
                return $"{b} posts to a different receivable account from {Name(a).ToLowerInvariant()}.";
            return null;
        }

        private static CombineDecision Alone(CombineCandidate anchor, DateTime? month, IEnumerable<CombineExclusion> leftOut) =>
            new(anchor.BookingId, new[] { anchor.BookingId }, month, leftOut.ToList());

        // ---- the forecast (3.1): what staff are told when a booking is made, and on the booking page ----------------------------------

        public const string NoOtherBooking = "The customer has no other running booking.";

        /// <summary>
        /// Will <paramref name="bookingId"/>'s monthly invoice be combined with the customer's other running bookings, and from which month.
        /// Unlike <see cref="Decide"/> (this month's bill) it looks ahead: each booking's "next month" is its next unbilled month, or, before its
        /// first invoice, the month after its first-invoice period (<paramref name="monthAfterFirstInvoice"/>; null = its first invoice bills
        /// it in full). Two bookings that pass the rules are combined from the later of their next months, when both still run then: a booking
        /// with a rent table bills one row (one month) per bill, so their months move in step. What only the bill itself can know (a deposit month, a pending one-time discount, a
        /// different tax rate) may still bill a month on its own.
        /// </summary>
        public static CombineForecast Forecast(int bookingId, IReadOnlyList<CombineCandidate> candidates, CombineSettings settings, DateTime today,
            IReadOnlyDictionary<int, DateTime?> monthAfterFirstInvoice)
        {
            ArgumentNullException.ThrowIfNull(candidates);
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(monthAfterFirstInvoice);
            var me = candidates.FirstOrDefault(c => c.BookingId == bookingId)
                ?? throw new ArgumentException($"Booking {bookingId} is not among the candidates.", nameof(candidates));
            var others = candidates.Where(c => c.BookingId != bookingId).GroupBy(c => c.BookingId).Select(g => g.First())
                .OrderBy(c => c.BookingId).ToList();

            DateTime? NextMonth(CombineCandidate c) => c.FirstInvoiceMade
                ? (c.NextPeriodStart is { } s ? MonthOf(s) : null)
                : (monthAfterFirstInvoice.TryGetValue(c.BookingId, out var m) && m is { } mm ? MonthOf(mm) : null);

            if (!settings.SwitchOn) return CombineForecast.NotCombined(SwitchedOff);
            if (settings.CustomerKeepsSeparate) return CombineForecast.NotCombined(KeptSeparate);
            string? mine = ForecastProblem(me, NextMonth(me), today, "This booking");
            if (mine != null) return CombineForecast.NotCombined(mine);
            if (others.Count == 0) return CombineForecast.NotCombined(NoOtherBooking);

            DateTime myMonth = NextMonth(me)!.Value;
            var with = new List<CombineForecastPart>();
            var leftOut = new List<CombineExclusion>();
            foreach (var o in others)
            {
                string b = Name(o);
                DateTime? theirs = NextMonth(o);
                string? why = !string.Equals(Code(me), Code(o), StringComparison.OrdinalIgnoreCase) ? $"{b} belongs to another customer."
                    : o.LocationId != me.LocationId ? $"{b} is at a different location."
                    : ForecastProblem(o, theirs, today, b);
                DateTime from = default;
                if (why == null)
                {
                    from = myMonth > theirs!.Value ? myMonth : theirs.Value;
                    why = o.BillingCycleMonths != me.BillingCycleMonths ? $"{b} is billed {Cycle(o.BillingCycleMonths)}, and this booking {Cycle(me.BillingCycleMonths)}."
                        : o.SendsWhtInvoice != me.SendsWhtInvoice || o.WhtTaxId != me.WhtTaxId ? $"{b} has a different withholding tax setting from this booking."
                        : o.ReceivableAccountId != me.ReceivableAccountId ? $"{b} posts to a different receivable account from this booking."
                        : EndsBefore(o, from) ? $"{b} ends before {MonthName(from)}."
                        : EndsBefore(me, from) ? $"This booking ends before {MonthName(from)}, when it would join {b.ToLowerInvariant()}."
                        : LeavesBefore(o, from) ? $"{b} is under notice and leaves before {MonthName(from)}."
                        : LeavesBefore(me, from) ? $"This booking is under notice and leaves before {MonthName(from)}, when it would join {b.ToLowerInvariant()}."
                        : null;
                }
                if (why == null) with.Add(new CombineForecastPart(o.BookingId, from)); else leftOut.Add(new CombineExclusion(o.BookingId, why));
            }
            return with.Count > 0
                ? new CombineForecast(with, null, leftOut)
                : CombineForecast.NotCombined(NotCombinedText(leftOut), leftOut);
        }

        /// <summary>"Not combined: " and the first three reasons; with more, how many more (the full list is <see cref="CombineForecast.LeftOut"/>).</summary>
        public static string NotCombinedText(IReadOnlyList<CombineExclusion> leftOut)
        {
            var reasons = leftOut.Select(x => x.Reason).Distinct().ToList();
            string text = "Not combined: " + string.Join(" ", reasons.Take(3));
            return reasons.Count <= 3 ? text : text + $" {reasons.Count - 3} more of the customer's bookings cannot be combined either.";
        }

        /// <summary>Like <see cref="OwnProblem"/>, but a booking before its first invoice is judged by the month its monthly bills start.</summary>
        private static string? ForecastProblem(CombineCandidate c, DateTime? nextMonth, DateTime today, string name)
        {
            if (!IsRunning(c, today)) return $"{name} is not running.";
            if (string.Equals(c.BookingKind?.Trim(), "DayPass", StringComparison.OrdinalIgnoreCase)) return $"{name} is a day pass.";
            if (!c.HasRentSchedule) return $"{name} has no rent schedule.";
            if (nextMonth == null) return c.FirstInvoiceMade ? $"{name} has nothing left to bill." : $"{name}'s first invoice bills its whole term.";
            if (LeavesBefore(c, nextMonth.Value)) return $"{name} is under notice and leaves on {Day(c.NoticeExitDate!.Value)}, before its next rent month.";
            if (c.ReceivableAccountId is not > 0) return $"{name} has no receivable account.";
            return null;
        }

        /// <summary>The booking has ended by the start of <paramref name="month"/>, so it is not billed for that month.</summary>
        private static bool EndsBefore(CombineCandidate c, DateTime month) => c.EndOn is { } e && e.Date < month;

        /// <summary>Under an issued notice whose exit date is before <paramref name="periodStart"/>: the billing job does not bill that period
        /// (WN_Billing_GetDueBookings and RecurringBillingRun), so neither does a combined invoice.</summary>
        private static bool LeavesBefore(CombineCandidate c, DateTime periodStart) => c.NoticeExitDate is { } x && x.Date < periodStart.Date;

        /// <summary>"#592 and #598 from April 2027", or "#592 from April 2027 and #598 from May 2027".</summary>
        public static string WithText(IReadOnlyList<CombineForecastPart> parts)
        {
            static string Join(IReadOnlyList<string> s) => s.Count <= 1 ? string.Concat(s) : string.Join(", ", s.Take(s.Count - 1)) + " and " + s[^1];
            if (parts.Select(p => p.From).Distinct().Count() == 1)
                return Join(parts.Select(p => "#" + p.BookingId).ToList()) + " from " + MonthName(parts[0].From);
            return Join(parts.Select(p => $"#{p.BookingId} from {MonthName(p.From)}").ToList());
        }

        private static string Name(CombineCandidate c) => $"Booking #{c.BookingId}";
        private static string Code(CombineCandidate c) => (c.CustomerCode ?? "").Trim();
        private static DateTime MonthOf(DateTime d) => new(d.Year, d.Month, 1);
        private static string MonthName(DateTime m) => m.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        private static string Day(DateTime d) => d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        private static string Cycle(int months) => months == 1 ? "every month" : $"every {months} months";
    }
}
