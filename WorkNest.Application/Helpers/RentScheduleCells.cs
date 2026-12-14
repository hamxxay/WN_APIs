using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Helpers
{
    /// <summary>The printed cells of a rent schedule table (PDF table and the agreement template's {{RENT_SCHEDULE}}).</summary>
    public static class RentScheduleCells
    {
        public static readonly string[] Heads = { "#", "Period", "Service Fee", "Discount", "Rent after discount", "Security deposit", "Tax", "Total" };

        public static string Money(decimal v) => v.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>Month, period, service fee, discount (manual + offer, so rent after discount adds up), after discount, deposit, tax, total.</summary>
        public static string[] Row(ScheduleRowDto r) => new[]
        {
            r.RowNo.ToString(), r.Label, Money(r.MonthlyRent), r.DiscountAmount + (r.OfferDiscount ?? 0m) > 0m ? Money(r.DiscountAmount + (r.OfferDiscount ?? 0m)) : "-",
            Money(r.RentAfterDiscount), r.SecurityDeposit is > 0m ? Money(r.SecurityDeposit.Value) : "-", r.Tax > 0m ? Money(r.Tax) : "-", Money(r.Total)
        };

        public static string[] Totals(ScheduleTotalsDto t) => new[]
        {
            "", "Total", Money(t.MonthlyRent), t.DiscountAmount + t.OfferDiscount > 0m ? Money(t.DiscountAmount + t.OfferDiscount) : "-",
            Money(t.RentAfterDiscount), t.SecurityDeposit > 0m ? Money(t.SecurityDeposit) : "-", t.Tax > 0m ? Money(t.Tax) : "-", Money(t.Total)
        };

        /// <summary>One year of a multi-room rent table: each room's monthly rent after discount, and the combined monthly total.</summary>
        public sealed record RoomYear(int Year, IReadOnlyList<string> RoomRents, string MonthlyTotal);

        public static string RoomName(QuotationRoomDto room) => room.SpaceName ?? room.SpaceCode ?? "Room";

        /// <summary>
        /// Rent by year: the combined rows in blocks of 12 (by RowNo). Each year shows a full month without an offer (same rule as
        /// RentSchedule.MonthlyFeeOf), so a short first month is never a year's rent. A later block with no full month is dropped.
        /// </summary>
        public static IReadOnlyList<RoomYear> ByYear(IReadOnlyList<QuotationRoomDto> rooms, RentScheduleDto combined)
        {
            var ordered = rooms.OrderBy(r => r.SortOrder).ToList();
            var rows = combined.Rows.OrderBy(r => r.RowNo).ToList();
            var result = new List<RoomYear>();
            for (int b = 0; b * 12 < rows.Count; b++)
            {
                var block = rows.Skip(b * 12).Take(12).ToList();
                var row = block.FirstOrDefault(r => r.MonthFraction >= 1m && (r.OfferDiscount ?? 0m) <= 0m)
                    ?? block.FirstOrDefault(r => r.MonthFraction >= 1m);
                if (row == null)
                {
                    if (b > 0) continue;
                    row = block[0];
                }
                var rents = ordered.Select(room =>
                {
                    var rr = room.Schedule?.Rows.FirstOrDefault(x => x.RowNo == row.RowNo);
                    return rr == null ? "-" : Money(rr.RentAfterDiscount);
                }).ToList();
                result.Add(new RoomYear(result.Count + 1, rents, Money(row.RentAfterDiscount)));
            }
            return result;
        }
    }
}
