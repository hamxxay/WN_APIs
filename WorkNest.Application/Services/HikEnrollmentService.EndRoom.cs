using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Services
{
    /// <summary>End room (multi-room booking): the room's people leave that room's door machine.</summary>
    public partial class HikEnrollmentService
    {
        /// <summary>
        /// Blocks every enrolled person of the room on its machine through <see cref="SetAccessEnabledAsync"/>, which keeps the Entrance
        /// open while another room or booking still allows the person. Nothing is deleted: credentials stay, as when one person is removed.
        /// </summary>
        public async Task<BookingEndDoorResult> BlockRoomPeopleAsync(int bookingDetailId)
        {
            var queued = new List<string>();
            var errors = new List<string>();
            var blocked = new HashSet<string>();

            var enrolled = (await _db.GetHikAttendantContextsDbAsync(bookingDetailId, null))
                .Where(p => !string.IsNullOrWhiteSpace(p.EmployeeNo))
                .GroupBy(p => p.PersonId).Select(g => g.First()).ToList();

            foreach (var person in enrolled)
            {
                blocked.Add(person.EmployeeNo!);
                var r = await SetAccessEnabledAsync(bookingDetailId, person.PersonId, false);
                if (r.Error != null) errors.Add($"{person.Name}: {r.Error}");
                foreach (var line in r.Devices)
                {
                    if (line.Queued) { if (!queued.Contains(line.Device)) queued.Add(line.Device); }
                    else if (!line.Ok) errors.Add($"{person.Name} on {line.Device}: {line.Error}");
                }
            }
            return new BookingEndDoorResult(blocked.Count, 0, blocked.Count, queued, errors);
        }

        /// <summary>Distinct enrolled people (Machine IDs) on the room.</summary>
        public async Task<int> CountRoomPeopleAsync(int bookingDetailId) =>
            (await _db.GetHikAttendantContextsDbAsync(bookingDetailId, null))
                .Where(p => !string.IsNullOrWhiteSpace(p.EmployeeNo))
                .Select(p => p.EmployeeNo!).Distinct().Count();
    }
}
