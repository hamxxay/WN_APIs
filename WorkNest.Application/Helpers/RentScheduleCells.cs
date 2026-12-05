using System.Globalization;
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
    }
}
