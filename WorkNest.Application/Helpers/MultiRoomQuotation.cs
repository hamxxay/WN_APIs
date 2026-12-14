using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Helpers
{
    /// <summary>Pricing rules of a quotation that covers several rooms (pure, no I/O). Each room is priced on its own; this adds the rules between rooms.</summary>
    public static class MultiRoomQuotation
    {
        public const string PerRoom = "PerRoom", Total = "Total";

        /// <summary>An error message for the room list, or null: at least 2 rooms, each space only once.</summary>
        public static string? ValidateRooms(IReadOnlyList<QuotationRoomInput> rooms)
        {
            if (rooms == null || rooms.Count < 2) return "A multi-room quotation needs at least 2 rooms.";
            var seen = new HashSet<int>();
            for (int i = 0; i < rooms.Count; i++)
                if (!seen.Add(rooms[i].SpaceId)) return $"Room {i + 1} is already in this quotation.";
            return null;
        }

        /// <summary>The rooms of a multi-room quotation as one text for emails and lists ("Room 101, Room 204"); a single-room quotation shows its space name.</summary>
        public static string RoomsLabel(QuotationResponse q) =>
            q.Rooms is { Count: >= 2 } ? string.Join(", ", q.Rooms.Select(r => r.SpaceName ?? r.SpaceCode ?? $"Space {r.SpaceId}")) : (q.SpaceName ?? "");

        public static string NormalizeMode(string? mode)
        {
            if (string.Equals(mode, PerRoom, StringComparison.OrdinalIgnoreCase)) return PerRoom;
            if (string.Equals(mode, Total, StringComparison.OrdinalIgnoreCase)) return Total;
            throw new ArgumentException("Choose the discount: per room or on the total.");
        }

        /// <summary>The discount on the total as a %: a Percentage passes through, an Amount is its share of the monthly total. Always 0 to 100.</summary>
        public static decimal TotalPercent(string discountType, decimal discountValue, decimal monthlyTotal)
        {
            decimal percent = string.Equals(discountType, RentSchedule.Amount, StringComparison.OrdinalIgnoreCase)
                ? (monthlyTotal > 0m ? Math.Round(discountValue / monthlyTotal * 100m, 4, MidpointRounding.AwayFromZero) : 0m)
                : discountValue;
            return Math.Min(100m, Math.Max(0m, percent));
        }

        /// <summary>An error message when the total discount % is above the lowest room cap, else null.</summary>
        public static string? CheckTotalCap(decimal percent, IReadOnlyList<decimal> roomCaps)
        {
            if (roomCaps == null || roomCaps.Count == 0) return null;
            decimal cap = roomCaps.Min();
            return percent > cap ? $"The discount on the total is {percent:0.##}%, more than the lowest room limit of {cap:0.##}%." : null;
        }

        /// <summary>
        /// One room's rows from the combined table of a Total-mode quotation: each month's discount type and value as entered, and this room's own
        /// deposit on the combined table's (first) deposit row. Null in = null out (the room's default table).
        /// </summary>
        public static List<ScheduleInputRow>? RoomRowsFromTotal(IReadOnlyList<ScheduleInputRow>? totalRows, decimal roomDeposit)
        {
            if (totalRows == null) return null;
            int? depositRow = totalRows.Where(r => r.SecurityDeposit is > 0m).OrderBy(r => r.RowNo).Select(r => (int?)r.RowNo).FirstOrDefault();
            return totalRows.Select(r => new ScheduleInputRow
            {
                RowNo = r.RowNo, DiscountType = r.DiscountType, DiscountValue = r.DiscountValue,
                SecurityDeposit = r.RowNo == depositRow && roomDeposit > 0m ? roomDeposit : null
            }).ToList();
        }

        /// <summary>The row-by-row sum of the rooms' tables (by RowNo). Throws when the rooms' periods differ.</summary>
        public static RentScheduleDto Combine(IReadOnlyList<RentScheduleDto> rooms, string mode)
        {
            mode = NormalizeMode(mode);
            if (rooms == null || rooms.Count == 0) throw new InvalidOperationException("There are no rooms to combine.");
            var first = rooms[0];
            foreach (var room in rooms.Skip(1))
            {
                bool same = room.Rows.Count == first.Rows.Count
                    && room.Rows.Zip(first.Rows).All(p => p.First.RowNo == p.Second.RowNo && p.First.PeriodStart == p.Second.PeriodStart && p.First.PeriodEnd == p.Second.PeriodEnd);
                if (!same) throw new InvalidOperationException("The rooms must have the same rent periods.");
            }
            var dto = new RentScheduleDto
            {
                TaxPercent = first.TaxPercent, SupportRate = first.SupportRate,
                Seats = rooms.Sum(r => r.Seats), DefaultSecurityDeposit = rooms.Sum(r => r.DefaultSecurityDeposit)
            };
            for (int i = 0; i < first.Rows.Count; i++)
            {
                var head = first.Rows[i];
                var at = rooms.Select(r => r.Rows[i]).ToList();
                decimal discount = at.Sum(r => r.DiscountAmount);
                decimal deposit = at.Sum(r => r.SecurityDeposit ?? 0m);
                decimal offer = at.Sum(r => r.OfferDiscount ?? 0m);
                dto.Rows.Add(new ScheduleRowDto
                {
                    RowNo = head.RowNo, Label = head.Label, PeriodStart = head.PeriodStart, PeriodEnd = head.PeriodEnd,
                    MonthFraction = head.MonthFraction, IsShort = head.IsShort,
                    MonthlyRent = at.Sum(r => r.MonthlyRent), ServiceCharge = at.Sum(r => r.ServiceCharge), RoomRent = at.Sum(r => r.RoomRent),
                    DiscountType = mode == PerRoom ? RentSchedule.Amount : RentSchedule.Percentage,
                    DiscountValue = mode == PerRoom ? discount : head.DiscountValue,
                    DiscountAmount = discount, OfferDiscount = at.Any(r => r.OfferDiscount.HasValue) ? offer : null,
                    RentAfterDiscount = at.Sum(r => r.RentAfterDiscount), Tax = at.Sum(r => r.Tax),
                    SecurityDeposit = deposit > 0m ? deposit : null, Total = at.Sum(r => r.Total)
                });
            }
            dto.Totals = RentSchedule.TotalsOf(dto.Rows);
            return dto;
        }
    }

    /// <summary>
    /// A multi-room quotation's agreement is signed (marked, e-signed, sign link, signed upload by the customer or staff) and converted to a booking only once
    /// the booking scripts (MRQ_03 to MRQ_14) have run; until then this is thrown with <see cref="MultiRoomBooking.NotSetUpMessage"/> (the R14 guard, lifted in stage 3).
    /// An <see cref="InvalidOperationException"/>, so every path that already answers 400 for one keeps doing so.
    /// </summary>
    public sealed class MultiRoomNotAvailableException : InvalidOperationException
    {
        public const string DefaultMessage = "This quotation has several rooms. Signing and bookings for several rooms are not available yet.";
        public MultiRoomNotAvailableException() : base(DefaultMessage) { }
        public MultiRoomNotAvailableException(string message) : base(message) { }
    }
}
