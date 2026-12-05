using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Interfaces
{
    public interface IHikEnrollmentService
    {
        Task<HikEnrollResultDto> EnrollFingerprintAsync(int bookingDetailId, int personId, HikEnrollRequest request);
        Task<HikEnrollResultDto> EnrollCardAsync(int bookingDetailId, int personId, HikEnrollRequest request);
        Task<HikEnrollResultDto> EnrollFaceAsync(int bookingDetailId, int personId, HikEnrollRequest request);
        Task<HikAccessSyncResultDto> SetAccessEnabledAsync(int bookingDetailId, int? personId, bool isEnabled);
        /// <summary>
        /// Ends a booking on the door machines. <paramref name="deleteCompletely"/> removes every enrolled person from the
        /// booked rooms' machines and the location's Entrance machines (queuing a delete-user op for unreachable ones) and
        /// then their vault / user rows; otherwise only blocks them on the booked rooms (the customer has another active booking).
        /// </summary>
        Task<WorkNest.Application.DTOs.Booking.BookingEndDoorResult> RemoveBookingPeopleAsync(int bookingId, bool deleteCompletely);
        /// <summary>The booked room's capture machine and whether enrolment can start (online).</summary>
        Task<HikRoomMachineStatusDto> GetRoomMachineAsync(int bookingDetailId);
    }
}
