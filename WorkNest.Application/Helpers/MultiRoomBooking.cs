using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.Helpers
{
    /// <summary>Rules of a booking that holds several rooms (pure, no I/O).</summary>
    public static class MultiRoomBooking
    {
        public const string NotSetUpMessage = "Bookings with several rooms are not set up yet (database scripts MRQ_03 to MRQ_14). Ask your administrator to run them.";
        public const string MoveRoomMessage = "This booking has several rooms. Moving it to another space is not available yet.";
        public const string ExtendMessage = "This booking has several rooms. Extending it is not available yet.";
        public const string ScheduleEditMessage = "This booking has several rooms. Its rent table can't be changed yet.";

        public static string TargetHeldMessage(string? spaceName) =>
            $"{(string.IsNullOrWhiteSpace(spaceName) ? "This space" : spaceName.Trim())} is already booked for those dates.";

        public static string RoomsLabel(BookingRoomsInfo info) =>
            string.Join(", ", info.Rooms.Select(r => r.SpaceName ?? r.SpaceCode ?? "Room"));

        /// <summary>Shares of <paramref name="full"/> in proportion to <paramref name="parts"/>, 2 places; the largest part takes the rounding difference.
        /// All parts 0: the first gets everything. The shares always sum to <paramref name="full"/>.</summary>
        public static IReadOnlyList<decimal> SplitDeposit(decimal full, IReadOnlyList<decimal> parts)
        {
            var shares = new decimal[parts.Count];
            if (shares.Length == 0) return shares;
            decimal sum = parts.Sum();
            if (sum <= 0m) { shares[0] = full; return shares; }
            for (int i = 0; i < shares.Length; i++) shares[i] = Math.Round(full * parts[i] / sum, 2, MidpointRounding.AwayFromZero);
            int big = 0;
            for (int i = 1; i < parts.Count; i++) if (parts[i] > parts[big]) big = i;
            shares[big] += full - shares.Sum();
            return shares;
        }

        /// <summary>Adds Rooms, DiscountMode and DiscountPercent to a JSON row; a single-room booking (null) adds nothing.</summary>
        public static void PutRooms(IDictionary<string, object?> row, BookingRoomsInfo? info)
        {
            if (info == null) return;
            row["Rooms"] = info.Rooms;
            row["DiscountMode"] = info.DiscountMode;
            row["DiscountPercent"] = info.DiscountPercent;
        }
    }
}
