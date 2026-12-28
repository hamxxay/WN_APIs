using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Interfaces
{
    public interface IDoorControlRepository
    {
        /// <exception cref="DoorControlNotInstalledException">Script DOOR_01 has not run.</exception>
        Task<DoorSpaces> GetSpacesAsync();

        /// <summary>Successful app / Door control unlocks between two machine-local times.</summary>
        /// <exception cref="DoorControlNotInstalledException">Script DOOR_01 has not run.</exception>
        Task<List<DoorUnlockLogRow>> GetUnlocksAsync(DateTime from, DateTime to);
    }

    /// <summary>Super admin "Door control": the door machines by room, and a remote open on one machine.</summary>
    public interface IDoorControlService
    {
        Task<DoorListDto> ListAsync(int? locationId, string? type, string? search);
        Task<DoorUnlockResult> UnlockAsync(int deviceId, DoorStaff staff);
    }

    public class DoorControlNotInstalledException : Exception
    {
        public const string UserMessage =
            "Database update needed: run the script DOOR_01_door_control (Database/Access) to use Door control.";

        public DoorControlNotInstalledException(Exception? inner = null) : base(UserMessage, inner) { }
    }
}
