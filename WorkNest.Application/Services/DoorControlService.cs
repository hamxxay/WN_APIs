using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>One unlock per user per machine every <see cref="Window"/>. Singleton (in memory, per server).</summary>
    public sealed class DoorUnlockThrottle
    {
        public static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _last = new();
        private readonly TimeProvider _time;

        public DoorUnlockThrottle(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

        public bool TryEnter(string userKey, int deviceId)
        {
            var key = $"{userKey}|{deviceId}";
            var now = _time.GetUtcNow();
            while (true)
            {
                if (!_last.TryGetValue(key, out var last))
                {
                    if (_last.TryAdd(key, now)) return true;
                }
                else if (now - last < Window) return false;
                else if (_last.TryUpdate(key, now, last)) return true;
            }
        }
    }

    public class DoorControlService : IDoorControlService
    {
        private const string LogAction = "remote-unlock";
        private static readonly string[] TypeOrder = { "private", "shared", "meeting", "entrance", "other" };

        private readonly IDbRepository _db;
        private readonly IDoorControlRepository _doors;
        private readonly IHikIsapiClient _isapi;
        private readonly DoorUnlockThrottle _throttle;
        private readonly ILogger<DoorControlService> _logger;

        public DoorControlService(IDbRepository db, IDoorControlRepository doors, IHikIsapiClient isapi,
            DoorUnlockThrottle throttle, ILogger<DoorControlService> logger)
        {
            _db = db;
            _doors = doors;
            _isapi = isapi;
            _throttle = throttle;
            _logger = logger;
        }

        public async Task<DoorListDto> ListAsync(int? locationId, string? type, string? search)
        {
            var spaces = await _doors.GetSpacesAsync();
            var rows = BuildRows((await _db.GetHikDevicesAsync()).ToList(), spaces.Spaces);

            // The dropdown lists every location, whatever the filters.
            var locations = spaces.Locations
                .Concat(rows.Where(r => r.Row.LocationId != null).Select(r => new DoorLocationDto(r.Row.LocationId!.Value, r.Row.LocationName)))
                .DistinctBy(l => l.Id)
                .OrderBy(l => l.Name, NaturalComparer.Instance)
                .ToList();

            var wanted = (type ?? "").Trim().ToLowerInvariant();
            var term = (search ?? "").Trim();
            var items = rows
                .Where(r => locationId is not > 0 || r.Row.LocationId == locationId)
                .Where(r => wanted.Length == 0 || wanted == "all" || r.Row.Type == wanted)
                .Where(r => term.Length == 0 || r.SearchText.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .Select(r => r.Row)
                .OrderBy(r => r.LocationName, NaturalComparer.Instance)
                .ThenBy(r => Array.IndexOf(TypeOrder, r.Type))
                .ThenBy(r => r.Name, NaturalComparer.Instance)
                .ToList();

            return new DoorListDto(locations, items);
        }

        public async Task<DoorUnlockResult> UnlockAsync(int deviceId, DoorStaff staff)
        {
            if (!_throttle.TryEnter(staff.UserKey, deviceId))
                return new DoorUnlockResult(DoorUnlockStatus.Refused, "Please wait a moment.");

            var device = (await _db.GetHikDeviceConnectionsDbAsync(new[] { deviceId })).FirstOrDefault(d => d.Id == deviceId);
            if (device == null) return new DoorUnlockResult(DoorUnlockStatus.Invalid, "That door machine was not found.");

            var rowName = await RowNameAsync(device);
            if (!device.Online)
            {
                await LogAsync(device, staff, rowName, "the machine is offline");
                return new DoorUnlockResult(DoorUnlockStatus.Invalid, $"{device.Name} is offline.");
            }

            HikIsapiResult result;
            try { result = await _isapi.RemoteControlDoorAsync(device, "open"); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Door control unlock of {Device} threw", device.Name);
                result = new HikIsapiResult { Error = ex.Message, Unreachable = true };
            }

            await LogAsync(device, staff, rowName, result.Ok ? null : result.Error ?? "unknown error");
            if (result.Ok) return new DoorUnlockResult(DoorUnlockStatus.Ok, $"{rowName} unlocked.");

            _logger.LogWarning("Door control unlock of {Device} by {Who} failed: {Error}", device.Name, staff.Email, result.Error);
            return result.Unreachable
                ? new DoorUnlockResult(DoorUnlockStatus.Invalid, $"{device.Name} can't be reached right now.")
                : new DoorUnlockResult(DoorUnlockStatus.Refused, $"{device.Name} did not unlock. Please try again.");
        }

        /// <summary>Same table and call as an app unlock (dbo.WN_HIK_SyncLog); error = null on success.</summary>
        private async Task LogAsync(HikDeviceConnection device, DoorStaff staff, string rowName, string? error)
        {
            var detail = error == null
                ? $"Unlocked remotely by {staff.Name} ({staff.Email}) from Door control for {rowName}"
                : $"Remote unlock by {staff.Name} ({staff.Email}) failed for {rowName}: {error}";
            try { await _db.InsertHikDoorLogDbAsync(device.Id, LogAction, error == null, detail); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not log the Door control unlock of device {Device}", device.Id); }
        }

        /// <summary>The name of the list row holding this machine; the machine's own name if the list can't be built.</summary>
        private async Task<string> RowNameAsync(HikDeviceConnection device)
        {
            try
            {
                var rows = BuildRows((await _db.GetHikDevicesAsync()).ToList(), (await _doors.GetSpacesAsync()).Spaces);
                return rows.FirstOrDefault(r => r.Row.Machines.Any(m => m.DeviceId == device.Id)).Row?.Name ?? device.Name;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not name the door of device {Device}", device.Id);
                return device.Name;
            }
        }

        private static List<(DoorRowDto Row, List<string> SearchText)> BuildRows(List<HikDeviceDto> devices, List<DoorSpaceRow> spaces)
        {
            var matched = devices
                .OrderBy(d => d.Name, NaturalComparer.Instance)
                .Select(d => (Device: d, Space: IsEntrance(d) ? null : MatchSpace(d, spaces)))
                .ToList();
            // Space codes repeat across categories and locations; a repeated one is made unique by the space id.
            var repeatedCodes = matched.Where(m => m.Space != null).Select(m => m.Space!).Distinct()
                .GroupBy(s => (s.Code ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            return matched
                .GroupBy(m => m.Space == null ? $"device-{m.Device.Id}" : $"space-{m.Space.SpaceId}")
                .Select(g =>
                {
                    var space = g.First().Space;
                    var first = g.First().Device;
                    var code = (space?.Code ?? "").Trim();
                    var key = space == null ? $"device-{first.Id}"
                        : code.Length == 0 || repeatedCodes.Contains(code) ? $"{code}-{space.SpaceId}" : code;
                    var occupant = space?.BookingId is int booking ? new DoorOccupantDto(space.CustomerName ?? "", booking) : null;
                    var row = new DoorRowDto(key, first.Name, IsEntrance(first) ? "entrance" : TypeOf(space?.CategoryCode),
                        first.LocationId ?? space?.LocationId,
                        first.LocationName ?? space?.LocationName ?? "Unassigned",
                        occupant,
                        g.Select(m => new DoorMachineDto(m.Device.Id, m.Device.Name, m.Device.Online == 1)).ToList());
                    var text = new[] { space?.Name, space?.Code, occupant?.CustomerName }
                        .Concat(g.SelectMany(m => new[] { m.Device.Name, m.Device.Code }))
                        .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
                    return (row, text);
                })
                .ToList();
        }

        private static bool IsEntrance(HikDeviceDto d) => (d.Grp ?? "").Trim().StartsWith("Entrance", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The space a room machine belongs to (<see cref="HikEnrollmentService.RoomMachines"/>). Room numbers repeat
        /// between categories ("1" is a meeting room and a shared space), so the machine's group decides first.
        /// </summary>
        private static DoorSpaceRow? MatchSpace(HikDeviceDto device, List<DoorSpaceRow> spaces)
        {
            var meetingGroup = (device.Grp ?? "").Trim().Equals("Meeting Room", StringComparison.OrdinalIgnoreCase);
            return spaces
                .Where(s => HikEnrollmentService.RoomMachines(new[] { device },
                    s.LocationId is int l ? new[] { l } : null, s.Code, s.Name).Any())
                .OrderBy(s => TypeOf(s.CategoryCode) == (meetingGroup ? "meeting" : "private") ? 0 : TypeOf(s.CategoryCode) == "shared" ? 2 : 1)
                .ThenBy(s => string.Equals((s.Code ?? "").Trim(), (device.Code ?? "").Trim(), StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => s.SpaceId)
                .FirstOrDefault();
        }

        private static string TypeOf(string? categoryCode) => (categoryCode ?? "").Replace(" ", "").ToLowerInvariant() switch
        {
            "privateoffice" => "private",
            "sharedspace" => "shared",
            "meetingroom" or "conference" => "meeting",
            _ => "other"
        };

        /// <summary>"Room 2" before "Room 10".</summary>
        private sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new();

            public int Compare(string? a, string? b) =>
                string.Compare(Pad(a), Pad(b), StringComparison.OrdinalIgnoreCase);

            private static string Pad(string? s) => Regex.Replace(s ?? "", @"\d+", m => m.Value.PadLeft(12, '0'));
        }
    }
}
