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

        private static string Name(CombineCandidate c) => $"Booking #{c.BookingId}";
        private static string Code(CombineCandidate c) => (c.CustomerCode ?? "").Trim();
        private static DateTime MonthOf(DateTime d) => new(d.Year, d.Month, 1);
        private static string MonthName(DateTime m) => m.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        private static string Cycle(int months) => months == 1 ? "every month" : $"every {months} months";
    }
}
