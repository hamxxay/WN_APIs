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

        /// <summary>Null unless the quotation has two or more rooms and a discount mode (single-room quotations print nothing new).</summary>
        public static AgreementPremises? Of(QuotationResponse q)
        {
            if (q.Rooms is not { Count: >= 2 } || string.IsNullOrEmpty(q.DiscountMode)) return null;
            var rooms = q.Rooms.OrderBy(r => r.SortOrder).ToList();
            var list = rooms.Select(r => new PremisesRoom(RentScheduleCells.RoomName(r), r.Seats, r.MonthlyPrice)).ToList();
            decimal sum = rooms.Sum(r => r.MonthlyPrice);

            string label;
            decimal discount;
            if (string.Equals(q.DiscountMode, "Total", StringComparison.OrdinalIgnoreCase))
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
