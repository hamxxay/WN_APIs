using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Interfaces
{
    /// <summary>End one room of a multi-room booking (stage 5): context, preview, end, cancel a scheduled room end, and complete the due ones.</summary>
    public interface IBookingRoomEndService
    {
        /// <summary>The rooms, the deposit months and the room ends of the booking; no rooms when not set up or single-room.</summary>
        Task<BookingRoomEndContext> GetContextAsync(int bookingId);

        /// <summary>What ending the room on <paramref name="endDate"/> would do. Throws <see cref="BookingEndException"/> (NotFound / not set up).</summary>
        Task<BookingRoomEndPreview> PreviewAsync(int bookingId, int bookingDetailId, DateTime endDate);

        /// <summary>Stops the room's billing, raises the deposit request, cleans and re-bills the invoices and, for today, blocks the doors. Throws <see cref="BookingEndException"/> when refused.</summary>
        Task<BookingRoomEndResult> EndAsync(int bookingId, int bookingDetailId, BookingRoomEndRequest request, int? userId, string? email);

        /// <summary>Cancels a scheduled room end. Refused once its deposit request is approved, a re-billed invoice is paid, or it is due.</summary>
        Task CancelAsync(int bookingId, int endId, int? userId, string? email);

        /// <summary>Completes every due scheduled room end (doors, assignments, Done). Returns how many were completed.</summary>
        Task<int> CompleteDueAsync();
    }
}
