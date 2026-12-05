using Microsoft.Extensions.Logging;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Services
{
    /// <summary>End booking: the booking's people leave the door machines.</summary>
    public partial class HikEnrollmentService
    {
        /// <summary>
        /// Removes the booking's enrolled people from the door machines.
        /// <paramref name="deleteCompletely"/> false (the customer keeps another active booking): everyone loses this booking's room only.
        /// <paramref name="deleteCompletely"/> true: decided per person. A person still on another active booking (any customer's) loses this
        /// booking's room only; everyone else is deleted from every machine (room + Entrance), and their vault, user, grant and person-map rows go too.
        /// A machine that is offline or refuses the delete gets a queued delete-user op (retried by the replay); that counts as handled.
        /// </summary>
        public async Task<BookingEndDoorResult> RemoveBookingPeopleAsync(int bookingId, bool deleteCompletely)
        {
            var queued = new List<string>();
            var errors = new List<string>();
            var people = new HashSet<string>();

            var byDetail = new List<(int DetailId, List<HikAttendantContext> Enrolled)>();
            foreach (var detailId in await _db.GetBookingDetailIdsForBookingDbAsync(bookingId))
            {
                var enrolled = (await _db.GetHikAttendantContextsDbAsync(detailId, null)).Where(p => !string.IsNullOrWhiteSpace(p.EmployeeNo)).ToList();
                if (enrolled.Count > 0) byDetail.Add((detailId, enrolled));
            }

            var personIds = byDetail.SelectMany(x => x.Enrolled).Select(p => p.PersonId).Distinct().ToList();
            // People who keep their machine records: everyone when the customer keeps another booking, otherwise those on another active booking.
            HashSet<int> keep = deleteCompletely
                ? (personIds.Count == 0 ? new HashSet<int>() : await _db.GetPeopleOnOtherActiveBookingsDbAsync(bookingId, personIds) ?? new HashSet<int>())
                : personIds.ToHashSet();

            // 1. Block on this booking's room only. SetAccessEnabledAsync leaves the Entrance machines on while another booking allows the person.
            var blocked = new HashSet<string>();
            foreach (var (detailId, enrolled) in byDetail)
            {
                foreach (var person in enrolled.Where(p => keep.Contains(p.PersonId)))
                {
                    people.Add(person.EmployeeNo!);
                    blocked.Add(person.EmployeeNo!);
                    var r = await SetAccessEnabledAsync(detailId, person.PersonId, false);
                    if (r.Error != null) errors.Add($"{person.Name}: {r.Error}");
                    foreach (var line in r.Devices)
                    {
                        if (line.Queued) { if (!queued.Contains(line.Device)) queued.Add(line.Device); }
                        else if (!line.Ok) errors.Add($"{person.Name} on {line.Device}: {line.Error}");
                    }
                }
            }

            // 2. Delete from every machine each remaining person sits on: the booked rooms' machines + the Entrance machines of the location.
            var machinesByPerson = new Dictionary<string, (string Name, Dictionary<int, HikDeviceConnection> Machines)>();
            foreach (var (_, enrolled) in byDetail)
            {
                var leaving = enrolled.Where(p => !keep.Contains(p.PersonId)).ToList();
                if (leaving.Count == 0) continue;
                var (devices, _) = await ResolveBookingMachinesAsync(enrolled[0]);
                foreach (var person in leaving)
                {
                    var emp = person.EmployeeNo!;
                    if (!machinesByPerson.TryGetValue(emp, out var entry))
                        machinesByPerson[emp] = entry = (person.Name, new Dictionary<int, HikDeviceConnection>());
                    foreach (var d in devices) entry.Machines[d.Id] = d;
                }
            }

            var deleted = 0;
            foreach (var (emp, entry) in machinesByPerson)
            {
                people.Add(emp);
                var failed = false;
                foreach (var d in entry.Machines.Values)
                {
                    var r = d.Online ? await _isapi.DeletePersonAsync(d, emp) : HikIsapiResult.Fail("Machine offline.");
                    if (d.Online && (r.Ok || r.SubStatusCode == "employeeNoNotExist")) continue;

                    // Offline, unreachable or refused (auth, busy, HTTP 500, ...): queue a delete-user op, so the replay retries it.
                    if (d.Online && !r.Unreachable)
                        _logger.LogWarning("End booking {BookingId}: delete of #{Emp} on device {Device} failed ({Error}); queued for retry.", bookingId, emp, d.Id, r.Error);
                    try
                    {
                        await _db.QueueHikPendingOpDbAsync(d.Id, "delete-user", emp, "{}");
                        if (!queued.Contains(d.Name)) queued.Add(d.Name);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "End booking {BookingId}: could not queue delete-user for #{Emp} on device {Device}", bookingId, emp, d.Id);
                        errors.Add(d.Online && !r.Unreachable
                            ? $"{entry.Name} on {d.Name}: {r.Error}; the retry could not be queued."
                            : $"{entry.Name} on {d.Name}: offline and the removal could not be queued.");
                        failed = true;
                    }
                }

                if (failed) continue; // the records stay until the person is really gone (or queued to go) from every machine
                try
                {
                    await _db.DeleteHikPersonRecordsDbAsync(emp);
                    deleted++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "End booking {BookingId}: could not delete the HIK records of #{Emp}", bookingId, emp);
                    errors.Add($"{entry.Name}: the saved fingerprint, face and user records could not be deleted.");
                }
            }
            return new BookingEndDoorResult(people.Count, deleted, blocked.Count, queued, errors);
        }
    }
}
