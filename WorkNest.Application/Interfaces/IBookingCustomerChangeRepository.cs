using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Booking customer change (Database/Booking/BCC_01). Errors: <see cref="CustomerChangeRuleException"/> (a rule of the
    /// procedure, nothing saved), <see cref="CustomerChangeNotInstalledException"/> (script not run).
    /// </summary>
    public interface IBookingCustomerChangeRepository
    {
        Task<CustomerChangePreview> PreviewAsync(int bookingId, int newCustomerId, string mode);

        Task<CustomerChangeApplied> ApplyAsync(int bookingId, int newCustomerId, string mode, string? reason, int actorId, string? actorEmail,
            int? requestId = null, DateTime? expectedEffectiveDate = null);

        Task<int> CreateRequestAsync(int bookingId, int newCustomerId, string mode, DateTime? effectiveDate, string? reason,
            int? oldCustomerId, int? locationId, int requestedById);

        /// <summary>status: Declined | Cancelled.</summary>
        Task CloseRequestAsync(int id, string status, int byUserId, string? note);

        /// <summary>locationIds null = all, empty = none; requestedById = only that user's.</summary>
        Task<List<CustomerChangeRecord>> ListAsync(string? status, IReadOnlyCollection<int>? locationIds, int? requestedById,
            int? id = null, int? bookingId = null);

        Task<List<CustomerChangeCustomerOption>> SearchCustomersAsync(string query);
    }
}
