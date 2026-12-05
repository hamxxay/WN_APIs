using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// The quotation PDF is always sent in the original layout (one facility line x advance months, security deposit,
    /// advance / deposit / total payable, terms), also for a quotation with a rent schedule table: the table itself is
    /// printed in the agreement as "Annexure C – Rent Schedule". The original layout bills the first billing period
    /// (BillingPeriodMonths); a table quotation stores whole-term totals, so this gives the PDF a copy whose figures are
    /// the table's first billing period.
    /// </summary>
    public static class QuotationOldStyle
    {
        public static QuotationResponse FirstBillingView(QuotationResponse q)
        {
            if (q.Schedule is not { Rows.Count: > 0 } sched) return q;

            var v = JsonSerializer.Deserialize<QuotationResponse>(JsonSerializer.Serialize(q))!;
            v.Schedule = null;

            int months = Math.Clamp(q.BillingPeriodMonths > 0 ? q.BillingPeriodMonths : 3, 1, sched.Rows.Count);
            var first = sched.Rows.OrderBy(r => r.RowNo).Take(months).ToList();

            decimal rent = first.Sum(r => r.MonthlyRent);
            // Full months: the month's own price; a short first month: the period's average, so price x months = the period's rent.
            decimal unit = first.All(r => !r.IsShort) ? first[0].MonthlyRent : RentSchedule.R2(rent / months);
            decimal manual = first.Sum(r => r.DiscountAmount);
            decimal offer = first.Sum(r => r.OfferDiscount ?? 0m);

            v.BillingPeriodMonths = months;
            v.MonthlyRent = unit;
            v.DiscountType = RentSchedule.Amount;
            v.DiscountPercentage = 0m;
            v.DiscountValue = RentSchedule.R2(manual / months);   // the layout takes min(value x months, advance rent)
            v.DiscountAmount = manual;
            v.ManualFirstCycleDiscount = manual;
            v.OfferFirstCycleDiscount = offer > 0m ? offer : null;
            v.SupportChargeAmount = first.Sum(r => r.ServiceCharge);
            v.TaxAmountOnAdvanceRent = first.Sum(r => r.Tax);
            v.TaxAmount = v.TaxAmountOnAdvanceRent;
            if (q.SendWhtInvoice)
            {
                decimal pct = q.WhtRatePercent > 0 ? q.WhtRatePercent : (q.WithholdingTaxRate > 0 ? q.WithholdingTaxRate : 15m);
                v.WhtAmount = Math.Round(unit * months * (pct > 1m ? pct / 100m : pct), 2);
            }

            var details = new List<QuotationDetailDto>();
            foreach (var d in q.Details ?? new List<QuotationDetailDto>())
            {
                bool deposit = string.Equals(d.FeeType, "SecurityDeposit", StringComparison.OrdinalIgnoreCase)
                    || (d.Description?.Contains("Security Deposit", StringComparison.OrdinalIgnoreCase) ?? false);
                details.Add(deposit ? d : new QuotationDetailDto
                {
                    FeeType = d.FeeType, Description = d.Description, Quantity = months, UnitPrice = unit, Amount = RentSchedule.R2(unit * months)
                });
            }
            v.Details = details;
            return v;
        }
    }
}
