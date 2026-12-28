using WorkNest.Application.DTOs.Attendant;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// "Unlock door" in the app for a verified access user: the booked room's door only (entrances are opened with
    /// card, fingerprint or face) and a remote open on it. Callers verify the person first.
    /// </summary>
    public interface IHikMobileDoorService
    {
        Task<MobileDoorsResult> GetDoorsAsync(int bookingDetailId, int personId);
        Task<MobileOpenDoorResult> OpenDoorAsync(int bookingDetailId, int personId, int deviceId, string? byEmail);
        /// <summary>The doors of the booking owner's room (the customer who made the booking, not an access user).</summary>
        Task<MobileDoorsResult> GetOwnerDoorsAsync(WorkNest.Application.DTOs.HikDevice.HikAttendantContext room);
        /// <summary>The booking owner unlocks their own room from the app's Unlock button.</summary>
        Task<MobileOpenDoorResult> OpenOwnerDoorAsync(WorkNest.Application.DTOs.HikDevice.HikAttendantContext room, int deviceId, string? byEmail);
    }
}
