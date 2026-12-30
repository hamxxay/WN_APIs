using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Challan-based door access suspension: an overdue unpaid challan suspends the booking's access
    /// on the machines until it is paid; staff can extend access manually until a chosen date.
    /// </summary>
    public interface IHikAccessSuspensionService
    {
        /// <summary>15-minute cycle: open/close suspensions and block/unblock the affected bookings' people.</summary>
        Task<int> RunAccessSuspensionCycleAsync(CancellationToken cancellationToken = default);
        /// <summary>Switch off: close every block and unblock those bookings' people (offline machines get it from the queue).</summary>
        Task<int> ReleaseAllAccessSuspensionsAsync(CancellationToken cancellationToken = default);
        /// <summary>CMS Unpaid Bill Blocks: people blocked now (null locations = all).</summary>
        Task<UnpaidBlocksPeopleDto> GetBlockedPeopleAsync(IReadOnlyCollection<int>? locationIds, bool switchOn, int? graceDays);
        /// <summary>CMS Unpaid Bill Blocks: overdue unpaid invoices and when each blocks (null locations = all).</summary>
        Task<UnpaidBlocksInvoicesDto> GetOverdueInvoicesAsync(IReadOnlyCollection<int>? locationIds, bool switchOn, int? graceDays);
        Task<HikAccessSuspensionDto> GetAccessSuspensionAsync(int bookingDetailId);
        Task<HikBookingChallansDto> GetBookingChallansAsync(int bookingDetailId);
        Task<HikAccessSyncResultDto> ExtendAccessAsync(int bookingDetailId, HikAccessExtendRequest request, string? createdByEmail);
        /// <summary>Admin dashboard: machines online/offline, queued operations, suspended bookings.</summary>
        /// <summary>Machines (all) and suspended bookings, limited to <paramref name="locationIds"/> when given.</summary>
        Task<HikAccessOverviewDto> GetAccessOverviewAsync(IReadOnlyCollection<int>? locationIds = null);
    }
}
