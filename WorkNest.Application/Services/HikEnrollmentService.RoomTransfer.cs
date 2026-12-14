using Microsoft.Extensions.Logging;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>Room transfer (multi-room booking): the room's people leave the old room's machine and get the new room's machine.</summary>
    public partial class HikEnrollmentService
    {
        /// <summary>
        /// Block = old room's machines the person no longer needs (not the new room's, not another room they keep);
        /// Add = new room's machines they were not on already. Entrance machines are never passed in, so never touched.
        /// </summary>
        public static (IReadOnlyList<int> Block, IReadOnlyList<int> Add) RoomDoorPlan(IReadOnlyCollection<int> oldRoom, IReadOnlyCollection<int> newRoom, IReadOnlyCollection<int> keep) =>
            (oldRoom.Except(newRoom).Except(keep).Distinct().ToList(), newRoom.Except(oldRoom).Distinct().ToList());

        internal const string OldRoomValidityBegin = "2020-01-01T00:00:00";

        /// <summary>The last second the old room's machine admits a person whose room moves on <paramref name="effective"/>: the day before, 23:59:59.</summary>
        public static string OldRoomValidityEnd(DateTime effective) => effective.Date.AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Runs after WN_BookingRoom_Transfer moved the people to <paramref name="newBookingDetailId"/>, so their contexts carry the new room.
        /// Per enrolled person: blocked on the old room's machine(s) (or, for a transfer effective after today, kept there with validity ending the
        /// day before the effective date), registered on the new room's machine(s) with the new room's validity,
        /// credentials copied there. Offline / unreachable machines get a queued op, as everywhere else.
        /// </summary>
        public async Task<RoomDoorMoveResult> MoveRoomPeopleAsync(int newBookingDetailId, string? oldSpaceCode, string? oldSpaceName)
        {
            var result = new RoomDoorMoveResult();
            var enrolled = (await _db.GetHikAttendantContextsDbAsync(newBookingDetailId, null)).Where(p => !string.IsNullOrWhiteSpace(p.EmployeeNo)).ToList();
            if (enrolled.Count == 0) return result;

            var devices = (await _db.GetHikDevicesAsync()).ToList();
            var locations = await _scope.GetLocationIdsAsync(RecordKind.BookingDetail, newBookingDetailId.ToString());
            var oldRoomIds = RoomMachines(devices, locations, oldSpaceCode, oldSpaceName).Select(d => d.Id).ToList();
            var connections = new Dictionary<int, HikDeviceConnection>();

            foreach (var ctx in enrolled)
            {
                var emp = ctx.EmployeeNo!;
                result.People++;
                var newRoomIds = RoomMachines(devices, locations, ctx.SpaceCode, ctx.SpaceName).Select(d => d.Id).ToList();
                var keep = new List<int>();
                foreach (var other in await _db.GetHikAttendantContextsDbAsync(null, ctx.PersonId))
                    if (other.BookingDetailId != ctx.BookingDetailId && other.AllowedOnMachines)
                        keep.AddRange(RoomMachines(devices, null, other.SpaceCode, other.SpaceName).Select(d => d.Id));
                var (block, add) = RoomDoorPlan(oldRoomIds, newRoomIds, keep);

                var missing = block.Concat(add).Where(id => !connections.ContainsKey(id)).Distinct().ToList();
                if (missing.Count > 0)
                    foreach (var c in await _db.GetHikDeviceConnectionsDbAsync(missing)) connections[c.Id] = c;

                // 1. The old room's machine(s): a transfer effective later keeps the person there until the day before (the machine's own
                //    validity end cuts them off, as the new room's validity start lets them in); effective today or earlier: blocked now.
                var pending = await _db.GetHikPendingOpDeviceIdsForEmployeeDbAsync(emp);
                var effective = ctx.StartDateTime?.Date;
                if (effective is DateTime eff && eff > _clock.Today.Date)
                {
                    var oldEnd = OldRoomValidityEnd(eff);
                    var olds = block.Where(connections.ContainsKey).Select(id => connections[id]).ToList();
                    foreach (var line in await Task.WhenAll(olds.Select(d => RegisterAsync(d, emp, ctx.Name, OldRoomValidityBegin, oldEnd, ctx.AllowedOnMachines,
                                 live: d.Online && !pending.Contains(d.Id)))))
                    {
                        if (line.Queued) { if (!result.Queued.Contains(line.Device)) result.Queued.Add(line.Device); }
                        else if (!line.Ok) result.Errors.Add($"{ctx.Name} on {line.Device}: {line.Error}");
                    }
                    block = Array.Empty<int>();
                }
                foreach (var id in block)
                {
                    if (!connections.TryGetValue(id, out var device)) continue;
                    if (device.Online && !pending.Contains(id))
                    {
                        var r = await _isapi.SetPersonEnabledAsync(device, emp, false);
                        if (r.Ok || r.SubStatusCode == "employeeNoNotExist") continue;
                        if (!r.Unreachable) { result.Errors.Add($"{ctx.Name} on {device.Name}: {r.Error}"); continue; }
                    }
                    try
                    {
                        await _db.QueueHikPendingOpDbAsync(device.Id, "block", emp, "{}");
                        if (!result.Queued.Contains(device.Name)) result.Queued.Add(device.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to queue Hik block for employee #{Emp} on device {Device}", emp, device.Id);
                        result.Errors.Add($"{ctx.Name} on {device.Name}: machine offline and the block could not be queued.");
                    }
                }

                // 2. Register on the new room's machine(s)
                var targets = add.Where(connections.ContainsKey).Select(id => connections[id]).ToList();
                if (targets.Count == 0) continue;
                var (begin, end) = ValidityWindow(ctx);
                foreach (var line in await Task.WhenAll(targets.Select(d => RegisterAsync(d, emp, ctx.Name, begin, end, ctx.AllowedOnMachines, live: d.Online))))
                {
                    if (line.Queued) { if (!result.Queued.Contains(line.Device)) result.Queued.Add(line.Device); }
                    else if (!line.Ok) result.Errors.Add($"{ctx.Name} on {line.Device}: {line.Error}");
                }

                // 3. Copy fingerprints / cards / face to the new room's online machine(s)
                var live = targets.Where(d => d.Online).Select(d => d.Id).ToList();
                if (_sync == null || live.Count == 0) continue;
                try
                {
                    var copy = await _sync.CopyPersonCredentialsAsync(emp, ctx.Name ?? string.Empty, live);
                    if (copy.Conflicts.Count > 0)
                        result.Warning = DuplicateFingerprintMessage(ctx.Name, copy.Conflicts);
                    else if (copy.FingerprintNeedsRecapture)
                        result.Warning = $"{ctx.Name}'s fingerprint was registered directly on a machine, and the machines cannot share it. " +
                                         "Capture the fingerprint once here (Fingerprint button): it is then saved and copied to all of their machines.";
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Copying credentials of {EmployeeNo} to the new room's machines failed; the periodic sync retries.", emp);
                    result.Warning = "Access was updated, but fingerprints could not be copied right now; they are copied automatically within a few minutes.";
                }
            }
            return result;
        }
    }
}
