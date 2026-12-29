using WorkNest.Application.DTOs.Booking;
using WorkNest.Common.Responses;

namespace WorkNest.Application.Interfaces
{
    public interface IBookingService
    {
        Task<(IEnumerable<object> Items, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId = null);
        /// <summary>
        /// Puts InitialPayable on these staff list rows (the total of the booking's confirmation, which is its first invoice's) and
        /// AppliedTaxPercentage, the rate it is worked out with. A row whose confirmation can't be read gets no InitialPayable.
        /// </summary>
        Task PutInitialPayableAsync(IEnumerable<object> rows);
        Task<ApiResponse> GetBookingByIdAsync(Guid publicId, string? userEmail);
        Task<IEnumerable<object>> GetMyBookingsAsync(string userEmail);
        /// <summary>
        /// The customer's Payments tab (GET api/invoice/my): their invoices plus the booking challans that have no
        /// invoice, each with paid / unpaid / overdue status, and the totals.
        /// </summary>
        Task<WorkNest.Application.DTOs.Payment.MyBillsDto> GetMyBillsAsync(string userEmail);
        Task<IEnumerable<object>> GetRecentBookingsAsync(int top = 10);
        /// <summary>Booked dates of a space in a month; <paramref name="includeBookings"/> adds the bookings (staff only).</summary>
        Task<ApiResponse> GetBookingCalendarAsync(int spaceId, int year, int month, bool includeBookings = false);
        Task<ApiResponse> CreateBookingAsync(BookingRequest request, string userEmail);
        Task<ApiResponse> CreateAdminBookingAsync(AdminBookingRequest request, string? actorEmail, IReadOnlyCollection<int>? allowedLocationIds = null, bool mayBackdate = true);
        Task<ApiResponse> CreateSmartBookingAsync(SmartBookingRequest request, string userEmail);
        Task<ApiResponse> UpdateBookingAsync(int id, BookingUpdateRequest request, int? actorId);
        Task<ApiResponse> UpdateBookingStatusAsync(int id, byte statusId, int? actorId);
        /// <summary>Pending bookings whose first invoice is Paid become Confirmed. Returns the booking IDs changed.</summary>
        Task<List<int>> ConfirmPaidBookingsAsync();
        Task<ApiResponse> CancelBookingAsync(int id, string userEmail, string? cancelReason);
        Task<ApiResponse> ReassignBookingAsync(int id, ReassignBookingRequest request, string userEmail);
        Task<ApiResponse> GetAvailableSpacesForBookingAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int? capacity, string? shiftType = "24_7");
        Task<ApiResponse> GetAvailableSpacesForReassignmentAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int excludeBookingId, string? shiftType = "24_7");
        Task<ApiResponse> GetSmartAvailableSpacesAsync(string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? shiftType = "24_7", int? locationId = null);
        Task<ApiResponse> GetBookingDetailsAsync(string bookingIdentifier, string? userEmail);
        Task<ApiResponse> GetChallanAsync(int bookingId);
        Task<ApiResponse> SendChallanEmailAsync(int bookingId, byte[]? pdfBytes = null);
        Task<ApiResponse> SendBookingConfirmationEmailAsync(int bookingId);
        /// <summary>
        /// Advance invoice PDF. <paramref name="secDepositMonths"/> null = the booking's stored Security Deposit (Months)
        /// and stored deposit; a value (0-3) shows that many months instead (always 0 for shared spaces / meeting rooms).
        /// </summary>
        Task<byte[]> GenerateAdvanceInvoicePdfAsync(int bookingId, int advanceMonths, int? secDepositMonths, decimal monthlyRate, decimal discountAmount);
        Task<ApiResponse> GetBookingFinancialBreakdownAsync(int bookingId);
    }
}
