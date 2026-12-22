using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.DTOs.Transfer;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.Transfers;
using Xunit;

namespace WorkNest.Tests;

/// <summary>
/// TRF_04: a space transfer on a day after the 1st splits that month in two rows: the days before the effective date at the old row's
/// own figures (old space), then the rest at the new rent. Booking 55's figures: 3 seats at 35,000 (105,000, 35,000 off) moved on
/// 15 Nov 2026 to 7 seats at 35,000 (245,000).
/// </summary>
public class TransferPlanFullFirstMonthTests
{
    private static readonly DateTime Eff = new(2026, 11, 15);

    private static BookingScheduleRow OldRow(int no, DateTime start, bool locked)
    {
        var end = start.AddMonths(1).AddDays(-1);
        var r = new BookingScheduleRow
        {
            RowNo = no, PeriodStart = start, PeriodEnd = end, MonthFraction = 1m, MonthlyRent = 105000m, ServiceCharge = 6000m,
            DiscountType = BookingScheduleMath.Amount, DiscountValue = 35000m, Label = BookingScheduleMath.Label(start, end),
            Locked = locked, InvoiceNumber = locked ? "INV-OLD" : null
        };
        BookingScheduleMath.Recompute(r, 16m);
        return r;
    }

    private static TransferPlanInput Input(bool novInvoiced, bool fullFirstMonth = true) => new()
    {
        BookingId = 55, NewSpaceId = 318, EffectiveDate = Eff, ContractEnd = new DateTime(2027, 9, 30),
        OldRows = Enumerable.Range(0, 12).Select(i => OldRow(i + 1, new DateTime(2026, 10, 1).AddMonths(i), i == 0 || (novInvoiced && i == 1))).ToList(),
        OldSeats = 3, OldPerSeatPrice = 35000m, OldDeposit = 70000m, NewSeats = 7, ListPerSeatPrice = 35000m,
        TaxPercent = 16m, SupportRate = 2000m, DiscountCapPercent = 10m, FullFirstMonth = fullFirstMonth
    };

    private static readonly TransferPlanRequest Req = new() { PriceMode = "keep", DepositMode = "keep", PrepaidMode = "atonce" };

    [Fact]
    public void Month_not_invoiced_is_two_rows_old_days_then_new_days()
    {
        var res = TransferPlanCalculator.Calculate(Input(novInvoiced: false), Req);
        var (pre, post) = (res.Rows[0], res.Rows[1]);

        Assert.Empty(res.Plan.Errors);
        // row 1: 1-14 Nov, old space: 105,000 x 14/30 = 49,000, 35,000 x 14/30 = 16,333.33 off
        Assert.Equal(new DateTime(2026, 11, 1), pre.PeriodStart);
        Assert.Equal(new DateTime(2026, 11, 14), pre.PeriodEnd);
        Assert.Equal("1 Nov - 14 Nov 2026", pre.Label);
        Assert.Equal(49000m, pre.MonthlyRent);
        Assert.Equal(16333.33m, pre.DiscountAmount);
        Assert.Equal(32666.67m, pre.RentAfterDiscount);
        Assert.Equal(2800m, pre.ServiceCharge);
        Assert.Equal(448m, pre.Tax);
        Assert.Null(pre.PaidRent);
        Assert.False(pre.TransferSettled);
        // row 2: 15-30 Nov, new space: 245,000 x 0.533333 = 130,666.59, 35,000 x 16/30 = 18,666.67 off
        Assert.Equal(Eff, post.PeriodStart);
        Assert.Equal(new DateTime(2026, 11, 30), post.PeriodEnd);
        Assert.Equal(130666.59m, post.MonthlyRent);
        Assert.Equal(18666.67m, post.DiscountAmount);
        Assert.Equal(new DateTime(2026, 12, 1), res.Rows[2].PeriodStart);
        // both are billed on the new booking, from row 1
        Assert.Equal(new DateTime(2026, 11, 1), res.NextBillingDate);
        Assert.Equal(0m, res.SettleRent);
        // the old space's days are not checked against the new space's discount cap
        Assert.DoesNotContain(res.Plan.Warnings, w => w.StartsWith("1 Nov - 14 Nov"));
    }

    [Fact]
    public void Month_invoiced_settles_the_old_days_and_the_same_difference_as_before()
    {
        var split = TransferPlanCalculator.Calculate(Input(novInvoiced: true), Req);
        var cut = TransferPlanCalculator.Calculate(Input(novInvoiced: true, fullFirstMonth: false), Req);
        var pre = split.Rows[0];

        Assert.Equal(32666.67m, pre.PaidRent);      // its share of the old November invoice
        Assert.Equal(448m, pre.PaidTax);
        Assert.True(pre.TransferSettled);
        Assert.Equal("INV-OLD", pre.InvoiceNumber);
        Assert.Equal(0m, BookingScheduleMath.Difference(pre));
        // 15-30 Nov is the row it was before: the settlement does not change
        Assert.Equal(cut.SettleRent, split.SettleRent);
        Assert.Equal(cut.SettleServiceCharge, split.SettleServiceCharge);
        Assert.Equal(cut.SettleTax, split.SettleTax);
        Assert.Equal(cut.CreditAmount, split.CreditAmount);
        Assert.Equal(cut.NextBillingDate, split.NextBillingDate);
        Assert.Equal(cut.Rows.Count + 1, split.Rows.Count);
    }

    [Fact]
    public void Transfer_on_the_1st_is_one_row()
    {
        var input = Input(novInvoiced: false);
        input.EffectiveDate = new DateTime(2026, 11, 1);
        var res = TransferPlanCalculator.Calculate(input, Req);

        Assert.Equal(new DateTime(2026, 11, 1), res.Rows[0].PeriodStart);
        Assert.Equal(new DateTime(2026, 11, 30), res.Rows[0].PeriodEnd);
        Assert.Equal(245000m, res.Rows[0].MonthlyRent);
    }

    [Fact]
    public void Room_transfer_still_starts_on_the_effective_date()
    {
        var res = TransferPlanCalculator.Calculate(Input(novInvoiced: false, fullFirstMonth: false), Req);
        Assert.Equal(Eff, res.Rows[0].PeriodStart);
        Assert.Equal(130666.59m, res.Rows[0].MonthlyRent);
    }

    [Fact]
    public void Old_offer_is_kept_as_an_amount_discount()
    {
        var input = Input(novInvoiced: false);
        var nov = input.OldRows[1];
        nov.OfferDiscount = 10000m;
        BookingScheduleMath.Recompute(nov, 16m);   // 105,000 - 35,000 - 10,000 = 60,000
        var pre = TransferPlanCalculator.Calculate(input, Req).Rows[0];

        Assert.Equal(BookingScheduleMath.Amount, pre.DiscountType);
        Assert.Null(pre.OfferDiscount);
        Assert.Equal(28000m, pre.RentAfterDiscount);   // 60,000 x 14/30
    }
}
