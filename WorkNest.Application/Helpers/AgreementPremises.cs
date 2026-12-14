using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Helpers
{
    public sealed record PremisesRoom(string Name, int Seats, decimal MonthlyRent);

    /// <summary>Page-1 schedule of premises of a multi-room agreement: each room, the discount and the total monthly rent.</summary>
    public sealed record AgreementPremises(IReadOnlyList<PremisesRoom> Rooms, string DiscountLabel, decimal Discount, decimal Total)
    {
        public int Seats => Rooms.Sum(r => r.Seats);
        public decimal MonthlyRent => Rooms.Sum(r => r.MonthlyRent);

        /// <summary>
        /// Null unless the quotation has two or more rooms and a discount mode (single-room quotations print nothing new).
        /// The figures are each room's row of the fee month (the same rule as RentSchedule.MonthlyFeeOf and Annexure C's year 1), so page 1,
        /// Annexure C and the saved fee agree after the table was edited month by month. Form fields only when a room has no table.
        /// </summary>
        public static AgreementPremises? Of(QuotationResponse q)
        {
            if (q.Rooms is not { Count: >= 2 } || string.IsNullOrEmpty(q.DiscountMode)) return null;
            var rooms = q.Rooms.OrderBy(r => r.SortOrder).ToList();
            bool total = string.Equals(q.DiscountMode, "Total", StringComparison.OrdinalIgnoreCase);
            return FromTables(rooms, total) ?? FromForm(rooms, total);
        }

        /// <summary>The fee month's row of every room (by RowNo), or null when a room has no table or the tables do not line up.</summary>
        private static AgreementPremises? FromTables(List<QuotationRoomDto> rooms, bool total)
        {
            if (rooms.Any(r => r.Schedule?.Rows is not { Count: > 0 })) return null;
            var rowNos = rooms[0].Schedule!.Rows.Select(r => r.RowNo).OrderBy(n => n).ToList();
            var byRoom = rooms.Select(r => r.Schedule!.Rows.ToDictionary(x => x.RowNo)).ToList();
            if (byRoom.Any(d => d.Count != rowNos.Count || !rowNos.All(d.ContainsKey))) return null;

            // MonthlyFeeOf on the combined table: a full month without an offer (on any room), else a full month, else the first row.
            bool full(int n) => byRoom[0][n].MonthFraction >= 1m;
            bool noOffer(int n) => byRoom.All(d => (d[n].OfferDiscount ?? 0m) <= 0m);
            int rowNo = rowNos.Where(n => full(n) && noOffer(n)).Cast<int?>().FirstOrDefault()
                ?? rowNos.Where(full).Cast<int?>().FirstOrDefault()
                ?? rowNos[0];
            var rows = byRoom.Select(d => d[rowNo]).ToList();

            var list = rooms.Zip(rows, (r, row) => new PremisesRoom(RentScheduleCells.RoomName(r), r.Seats, row.MonthlyRent)).ToList();
            decimal discount = rows.Sum(r => r.DiscountAmount + (r.OfferDiscount ?? 0m));
            decimal after = rows.Sum(r => r.RentAfterDiscount);
            string label = "Discount";
            if (total)
            {
                // The combined row's % (Combine takes the first room's row); R10: the header discount is never read.
                var head = rows[0];
                label = string.Equals(head.DiscountType, RentSchedule.Percentage, StringComparison.OrdinalIgnoreCase)
                    ? $"Discount on total ({head.DiscountValue:0.##}%)"
                    : "Discount on total";
            }
            return new AgreementPremises(list, label, discount, Math.Max(0m, after));
        }

        private static AgreementPremises FromForm(List<QuotationRoomDto> rooms, bool total)
        {
            var list = rooms.Select(r => new PremisesRoom(RentScheduleCells.RoomName(r), r.Seats, r.MonthlyPrice)).ToList();
            decimal sum = rooms.Sum(r => r.MonthlyPrice);

            string label;
            decimal discount;
            if (total)
            {
                // R10: the % is stored on every room; the header discount is the whole-contract amount and is never read.
                decimal pct = rooms[0].DiscountValue ?? 0m;
                label = $"Discount on total ({pct:0.##}%)";
                discount = RentSchedule.R2(sum * pct / 100m);
            }
            else
            {
                label = "Discount";
                discount = rooms.Sum(r =>
                {
                    decimal v = r.DiscountValue ?? 0m;
                    return string.Equals(r.DiscountType, "Amount", StringComparison.OrdinalIgnoreCase)
                        ? Math.Min(v, r.MonthlyPrice)
                        : RentSchedule.R2(r.MonthlyPrice * v / 100m);
                });
            }
            return new AgreementPremises(list, label, discount, Math.Max(0m, sum - discount));
        }
    }
}
