using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Interfaces
{
    /// <summary>End booking (spec 2026-12-05): preview, end, cancel a scheduled end, and complete the ends that are due.</summary>
    public interface IBookingEndService
    {
        /// <summary>What ending on <paramref name="endDate"/> would do. Throws <see cref="BookingEndException"/> (NotFound) when the booking does not exist.</summary>
        Task<BookingEndPreview> PreviewAsync(int bookingId, DateTime endDate);

        /// <summary>Stops billing, cleans the invoices and, for today, removes the doors and marks the booking Ended. Throws <see cref="BookingEndException"/> when refused.</summary>
        Task<BookingEndResult> EndAsync(int bookingId, DateTime endDate, string? reason, int? userId, string? email);

        /// <summary>
        /// Cancels a scheduled end: the re-billed invoice the end made is deleted (pending approval) or cancelled (approved, unpaid) first, then
        /// EndOn and the rent schedule rows are restored. Refused when that invoice is already paid or part-paid.
        /// Invoices the end deleted or cancelled are NOT restored; their months become billable again.
        /// Throws <see cref="BookingEndException"/> (NotFound when there is no scheduled end).
        /// </summary>
        Task CancelAsync(int bookingId, int? userId, string? email = null);

        /// <summary>Completes every due scheduled end (doors and Ended status). Safe to run twice. Returns how many were completed.</summary>
        Task<int> CompleteDueAsync();

        /// <summary>
        /// Ends, on their exit date, the active bookings whose issued (or settled) notice period has passed that date: as End Booking with the
        /// exit date (billing stopped, invoices after it handled, status Ended, doors removed). Run by the end-booking job. Returns how many ended.
        /// </summary>
        Task<int> EndAfterNoticesAsync() => Task.FromResult(0);
    }
}
