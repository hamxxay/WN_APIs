using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.Interfaces
{
    /// <summary>Data access of "End booking" (script BE_01: dbo.WN_BookingEnds), plain SQL like RentScheduleBookingRepository.</summary>
    public interface IBookingEndRepository
    {
        Task<BookingEndTarget?> GetTargetAsync(int bookingId, CancellationToken ct = default);

        /// <summary>Another booking of the same customer (different Id, status 1/2/5/33, not a day pass, ends today or later).</summary>
        Task<bool> CustomerHasOtherActiveBookingAsync(int bookingId, CancellationToken ct = default);

        Task<IReadOnlyList<BookingEndInvoice>> GetInvoicesAsync(int bookingId, CancellationToken ct = default);

        /// <summary>WN_Audit_SetSessionContext, then WN_Invoices_DeleteUnapproved.</summary>
        Task DeleteUnapprovedInvoiceAsync(int invoiceId, int? userId, string? email, CancellationToken ct = default);

        /// <summary>WN_Audit_SetSessionContext, then WN_Invoices_CancelById.</summary>
        Task CancelInvoiceAsync(int invoiceId, int? userId, string? email, CancellationToken ct = default);

        /// <summary>One transaction: the WN_BookingEnds row (Scheduled), the booking's EndOn, the schedule rows deleted and the cut row. Returns the end id.</summary>
        Task<int> ApplyStopAsync(int bookingId, DateTime endDate, ScheduleCut cut, string snapshotJson, string reason, int? userId, CancellationToken ct = default);

        /// <summary>The name of a space of the booking that another booking holds in the period cancelling this end would give back; null when it is free.</summary>
        Task<string?> GetTakenSpaceAsync(int endId, CancellationToken ct = default);

        /// <summary>
        /// One transaction: EndOn back to PreviousEndOn and the snapshot rows restored (only rows still un-invoiced or missing), then State Cancelled.
        /// EndOn and the rows are restored only when <paramref name="restoreEndOn"/> is true and EndOn still equals the end date (checked again in SQL):
        /// an EndOn changed after scheduling is kept. Throws <see cref="BookingEndException"/> when the end is no longer Scheduled
        /// or another booking took the space meanwhile.
        /// </summary>
        Task UndoStopAsync(int endId, int? userId, bool restoreEndOn, CancellationToken ct = default);

        /// <summary>Marks a Scheduled end 'Cancelled' without doing anything else (the booking changed after it was scheduled); the reason goes in DoorResultJson. False when it was no longer Scheduled.</summary>
        Task<bool> SupersedeAsync(int endId, string resultJson, CancellationToken ct = default);

        Task<BookingEndRecord?> GetOpenEndAsync(int bookingId, CancellationToken ct = default);

        /// <summary>Scheduled ends with EndDate before today, or EndDate today when they were requested today (a same-day end).</summary>
        Task<IReadOnlyList<BookingEndRecord>> GetDueEndsAsync(DateTime today, CancellationToken ct = default);

        /// <summary>State Done, DoneOn, and the booking's status 88 (only while the booking is still active: 1, 2, 5, 33). Does nothing when the end is no longer Scheduled.
        /// A null <paramref name="invoiceResultJson"/> keeps the stored one (written by <see cref="SaveInvoiceResultAsync"/>).</summary>
        Task MarkDoneAsync(int endId, string? invoiceResultJson, string doorResultJson, CancellationToken ct = default);

        /// <summary>Stores what the end did to the invoices (InvoiceResultJson), right after it did it.</summary>
        Task SaveInvoiceResultAsync(int endId, string invoiceResultJson, CancellationToken ct = default);

        /// <summary>The stored InvoiceResultJson of an end; null when none.</summary>
        Task<string?> GetInvoiceResultAsync(int endId, CancellationToken ct = default);

        /// <summary>
        /// Deletes schedule rows whose invoice the end has just deleted or cancelled (rows after the end date, which would be billable again otherwise).
        /// Only rows whose invoice is no longer live are deleted. Returns the rows deleted.
        /// </summary>
        Task<int> DeleteScheduleRowsAsync(int bookingId, IReadOnlyCollection<int> rowNos, CancellationToken ct = default);

        /// <summary>The open (Scheduled) end date per booking, for the bookings list's "Ending on" badge. Empty when WN_BookingEnds does not exist yet.</summary>
        Task<IReadOnlyDictionary<int, DateTime>> GetScheduledEndDatesAsync(IEnumerable<int> bookingIds, CancellationToken ct = default);

        /// <summary>WN_Bookings.BookingKind per booking (null when not set), for the bookings list.</summary>
        Task<IReadOnlyDictionary<int, string?>> GetBookingKindsAsync(IEnumerable<int> bookingIds, CancellationToken ct = default);
    }
}
