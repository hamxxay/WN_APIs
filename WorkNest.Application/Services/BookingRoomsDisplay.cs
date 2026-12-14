using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingEnds;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Stage 6 (multi-room bookings): adds Rooms / DiscountMode / DiscountPercent (MultiRoomBooking.PutRooms) to the staff booking rows
    /// (GET api/booking, /row, {publicId}) from one query for all the rows. Never breaks a list: no repository, not set up (MRQ_03 to
    /// MRQ_14 not run) or a read error leave every row exactly as it was. A single-room row never gains a key.
    /// </summary>
    public static class BookingRoomsDisplay
    {
        /// <summary>Every dictionary row (rows of another shape are left alone).</summary>
        public static async Task PutAsync(IBookingRoomsRepository? repo, IEnumerable<object?> rows)
        {
            if (repo == null) return;
            var dicts = rows.OfType<IDictionary<string, object?>>().ToList();
            if (dicts.Count == 0) return;
            try
            {
                var ids = dicts.Select(ScheduledEndDates.BookingIdOf).Where(i => i > 0).Distinct().ToList();
                if (ids.Count == 0 || !await repo.IsSetUpAsync()) return;
                var rooms = await repo.GetRoomsOfBookingsAsync(ids);
                foreach (var r in dicts)
                    if (rooms.TryGetValue(ScheduledEndDates.BookingIdOf(r), out var info)) MultiRoomBooking.PutRooms(r, info);
            }
            catch (Exception)
            {
                // a display extra: the rows stay as they were
            }
        }

        /// <summary>One row (GET api/booking/{publicId}).</summary>
        public static Task PutAsync(IBookingRoomsRepository? repo, IDictionary<string, object?> row) =>
            PutAsync(repo, new object?[] { row });
    }
}
