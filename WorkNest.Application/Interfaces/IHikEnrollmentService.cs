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
        /// <summary>
        /// End room: blocks every enrolled person of the room on its machine (SetAccessEnabledAsync per person); the Entrance stays open while
        /// another room or booking still allows them. Nothing is deleted.
        /// </summary>
        Task<WorkNest.Application.DTOs.Booking.BookingEndDoorResult> BlockRoomPeopleAsync(int bookingDetailId);
        /// <summary>Distinct enrolled people (Machine IDs) on the room.</summary>
        Task<int> CountRoomPeopleAsync(int bookingDetailId);
        /// <summary>The booked room's capture machine and whether enrolment can start (online).</summary>
        Task<HikRoomMachineStatusDto> GetRoomMachineAsync(int bookingDetailId);
        /// <summary>
        /// Multi-room booking: puts an already enrolled person on the room machines of this room (entrances untouched) and copies their
        /// credentials there. <c>Skipped</c> when they are not enrolled yet.
        /// </summary>
        Task<HikRoomAccessResultDto> ExtendToRoomAsync(int bookingDetailId, int personId);

        /// <summary>Room transfer: the people of the new room (moved there by WN_BookingRoom_Transfer) are blocked on the old room's
        /// machine(s) and registered on the new room's machine(s), credentials copied. Entrance machines are not touched.</summary>
        Task<RoomDoorMoveResult> MoveRoomPeopleAsync(int newBookingDetailId, string? oldSpaceCode, string? oldSpaceName);
    }
}
