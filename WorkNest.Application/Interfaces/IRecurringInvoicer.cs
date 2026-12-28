namespace WorkNest.Application.Interfaces
{
    /// <summary>What a bill-now attempt did.</summary>
    public enum RecurringInvoiceStatus
    {
        /// <summary>A new invoice was made (PendingApproval).</summary>
        Created,
        /// <summary>The period already had an invoice (returned, or linked to the rent schedule row).</summary>
        AlreadyExists,
        /// <summary>Another request is billing this booking right now.</summary>
        Busy,
        NotFound,
        /// <summary>Nothing billed: inactive booking, day pass, nothing left to bill, contract ended, or the period asked for is not the next one.</summary>
        Refused,
        /// <summary>The procedure returned no invoice.</summary>
        Failed
    }

    /// <param name="BookingId">The booking to bill.</param>
    /// <param name="PeriodStart">Optional period start; none = the day after the last invoiced period (ignored for a rent-schedule booking unless <paramref name="ExactPeriod"/>).</param>
    /// <param name="PeriodEnd">Optional period end; none = one billing month, capped at the contract end.</param>
    /// <param name="ExactPeriod">
    /// Bill exactly PeriodStart → PeriodEnd (End booking's re-bill): a rent-schedule booking is billed only when its next un-invoiced row is that
    /// period, and a period ending on the contract end's own day is allowed.
    /// </param>
    /// <param name="UserId">For the audit session context.</param>
    /// <param name="UserEmail">For the audit session context.</param>
    /// <param name="OnlyUpToNextMonth">
    /// The "Generate recurring invoice" button (not a super admin): refuse a month further ahead than the billing job would bill now
    /// (next month, or a period starting within 15 days). End booking / End room re-bills leave it false.
    /// </param>
    public sealed record RecurringInvoiceRequest(int BookingId, DateTime? PeriodStart = null, DateTime? PeriodEnd = null, bool ExactPeriod = false,
        int? UserId = null, string? UserEmail = null, bool OnlyUpToNextMonth = false);

    /// <param name="FromSchedule">The invoice comes from (or was linked to) the booking's rent schedule.</param>
    /// <param name="ApprovalStatus">The approval status of an invoice that already existed (the procedure path).</param>
    /// <param name="CombinedBookingIds">A combined invoice (Tasks/combined_invoice_build_plan.md 2.7): every booking on it; null for an invoice of one booking.</param>
    public sealed record RecurringInvoiceResult(RecurringInvoiceStatus Status, string? Message = null, int? InvoiceId = null, string? InvoiceNumber = null,
        decimal Total = 0m, DateTime? PeriodStart = null, DateTime? PeriodEnd = null, bool FromSchedule = false, string? ApprovalStatus = null,
        IReadOnlyList<int>? CombinedBookingIds = null);

    /// <summary>
    /// The bill-now path behind "generate recurring invoice" (POST api/booking/{id}/generate-recurring-invoice): a rent-schedule booking bills its next
    /// un-invoiced row, any other booking goes through dbo.WN_Invoice_CreateRecurring, with duplicate detection and a per-booking lock.
    /// Approval and e-mail stay with the caller.
    /// </summary>
    public interface IRecurringInvoicer
    {
        Task<RecurringInvoiceResult> CreateAsync(RecurringInvoiceRequest request, CancellationToken ct = default);
    }
}
