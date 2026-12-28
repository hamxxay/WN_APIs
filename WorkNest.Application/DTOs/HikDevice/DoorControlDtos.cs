namespace WorkNest.Application.DTOs.HikDevice
{
    /// <summary>A space with today's occupant (dbo.WN_DoorControl_Spaces_Get).</summary>
    public sealed record DoorSpaceRow(int SpaceId, string? Code, string? Name, int? LocationId, string? LocationName,
        string? CategoryCode, int? BookingId, string? CustomerName);

    public sealed record DoorSpaces(List<DoorSpaceRow> Spaces, List<DoorLocationDto> Locations);

    public sealed record DoorLocationDto(int Id, string Name);

    public sealed record DoorOccupantDto(string CustomerName, int BookingId);

    public sealed record DoorMachineDto(int DeviceId, string Name, bool Online);

    public sealed record DoorRowDto(string Key, string Name, string Type, int? LocationId, string LocationName,
        DoorOccupantDto? Occupant, List<DoorMachineDto> Machines);

    public sealed record DoorListDto(List<DoorLocationDto> Locations, List<DoorRowDto> Items);

    /// <summary>The super admin pressing Unlock, from their sign-in.</summary>
    public sealed record DoorStaff(string UserKey, string Name, string Email);

    /// <summary>A successful unlock line of WN_HIK_SyncLog.</summary>
    public sealed record DoorUnlockLogRow(int DeviceId, DateTime At, string Action, string? Detail);

    public enum DoorUnlockStatus { Ok, Invalid, Refused }

    public sealed record DoorUnlockResult(DoorUnlockStatus Status, string Message);
}
