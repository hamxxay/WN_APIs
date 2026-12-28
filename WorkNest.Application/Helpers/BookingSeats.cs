using System.Collections.Generic;
using System.Linq;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// Seats of a booking: a person takes ONE seat however many of its rooms they are on. The seat counts in their home
    /// room (their earliest assignment; else their earliest pending request); the other rooms are door access only. The
    /// owner takes one seat on the owner's room. Same rule as dbo.WN_fn_BookingSeatPeople (ATT_06).
    /// </summary>
    public sealed class BookingSeats
    {
        /// <summary>A person on a room; Order = WN_BookingAttendants.Id (or the request id).</summary>
        public readonly record struct Row(int RoomId, int PersonId, int Order);

        private readonly Dictionary<int, int> _home = new(); // PersonId -> home room
        private readonly int? _ownerPersonId;
        private readonly int? _ownerRoomId;

        /// <param name="ownerRoomId">The room holding the owner's seat; null = no owner to count.</param>
        public BookingSeats(IEnumerable<Row> attendants, IEnumerable<Row>? pending = null, int? ownerPersonId = null, int? ownerRoomId = null)
        {
            _ownerPersonId = ownerPersonId;
            _ownerRoomId = ownerRoomId;
            foreach (var rows in new[] { attendants, pending ?? Enumerable.Empty<Row>() })
                foreach (var row in rows.OrderBy(r => r.Order).ThenBy(r => r.RoomId))
                    if (row.PersonId != ownerPersonId) _home.TryAdd(row.PersonId, row.RoomId);
        }

        /// <summary>Seats used on a room.</summary>
        public int Used(int roomId) => _home.Values.Count(r => r == roomId) + (_ownerRoomId == roomId ? 1 : 0);

        /// <summary>Seats used by the booking: distinct people + the owner = the sum of the rooms.</summary>
        public int TotalUsed => _home.Count + (_ownerRoomId != null ? 1 : 0);

        /// <summary>The person already has a seat: adding them to another room is access only.</summary>
        public bool HasSeat(int personId) => _home.ContainsKey(personId) || (_ownerPersonId == personId && _ownerRoomId != null);
    }
}
