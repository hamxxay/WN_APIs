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
/// TRF_03: a space transfer on a day after the 1st keeps the whole month in row 1: the days before the effective date at the old row's
/// own figures (old space), the rest at the new rent. Booking 55's figures: 3 seats at 35,000 (105,000, 35,000 off) moved on 15 Nov 2026
/// to 7 seats at 35,000 (245,000).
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
        TaxPercent = 16m, SupportRate = 2000m, FullFirstMonth = fullFirstMonth
    };

    private static readonly TransferPlanRequest Req = new() { PriceMode = "keep", DepositMode = "keep", PrepaidMode = "atonce" };

    [Fact]
    public void Row1_is_the_whole_month_old_days_at_the_old_rent()
    {
        var res = TransferPlanCalculator.Calculate(Input(novInvoiced: false), Req);
        var r1 = res.Rows[0];

        Assert.Empty(res.Plan.Errors);
        Assert.Equal(new DateTime(2026, 11, 1), r1.PeriodStart);
        Assert.Equal(new DateTime(2026, 11, 30), r1.PeriodEnd);
        Assert.Equal("Nov 2026", r1.Label);
        Assert.Equal(1m, r1.MonthFraction);
        // 1-14 Nov: 105,000 x 14/30 = 49,000; 15-30 Nov: 245,000 x 0.533333 = 130,666.59
        Assert.Equal(179666.59m, r1.MonthlyRent);
        // discount: 35,000 x 14/30 = 16,333.33 (old) + 35,000 x 16/30 = 18,666.67 (new part)
        Assert.Equal(35000m, r1.DiscountAmount);
        Assert.Equal(144666.59m, r1.RentAfterDiscount);
        // service charge: 6,000 x 14/30 = 2,800 + 14,000 x 0.533333 = 7,466.66
        Assert.Equal(10266.66m, r1.ServiceCharge);
        Assert.Null(r1.PaidRent);
        Assert.False(r1.TransferSettled);
        // row 1 is billed on the new booking: the next billing date is its start
        Assert.Equal(new DateTime(2026, 11, 1), res.NextBillingDate);
        Assert.Equal(0m, res.SettleRent);
        Assert.Equal(new DateTime(2026, 12, 1), res.Rows[1].PeriodStart);
    }

    [Fact]
    public void Invoiced_month_counts_the_whole_old_invoice_as_paid_and_settles_the_same_difference()
    {
        var full = TransferPlanCalculator.Calculate(Input(novInvoiced: true), Req);
        var cut = TransferPlanCalculator.Calculate(Input(novInvoiced: true, fullFirstMonth: false), Req);
        var r1 = full.Rows[0];

        Assert.Equal(new DateTime(2026, 11, 1), r1.PeriodStart);
        Assert.Equal(70000m, r1.PaidRent);          // the whole old November invoice
        Assert.Equal(6000m, r1.PaidServiceCharge);
        Assert.Equal(960m, r1.PaidTax);
        Assert.True(r1.TransferSettled);
        Assert.Equal("INV-OLD", r1.InvoiceNumber);
        // the days before the transfer are on both sides: the settlement is the 15-30 Nov difference, as before (cents of rounding)
        Assert.InRange(full.SettleRent - cut.SettleRent, -0.02m, 0.02m);
        Assert.InRange(full.SettleTax - cut.SettleTax, -0.02m, 0.02m);
        Assert.Equal(new DateTime(2026, 12, 1), full.NextBillingDate);
    }

    [Fact]
    public void Transfer_on_the_1st_is_unchanged()
    {
        var input = Input(novInvoiced: false);
        input.EffectiveDate = new DateTime(2026, 11, 1);
        var res = TransferPlanCalculator.Calculate(input, Req);

        Assert.Equal(new DateTime(2026, 11, 1), res.Rows[0].PeriodStart);
        Assert.Equal(245000m, res.Rows[0].MonthlyRent);
        Assert.Equal(35000m, res.Rows[0].DiscountAmount);
    }

    [Fact]
    public void Room_transfer_still_starts_on_the_effective_date()
    {
        var res = TransferPlanCalculator.Calculate(Input(novInvoiced: false, fullFirstMonth: false), Req);
        Assert.Equal(Eff, res.Rows[0].PeriodStart);
        Assert.Equal(130666.59m, res.Rows[0].MonthlyRent);
    }

    [Fact]
    public void Row1_discount_edit_applies_to_the_whole_month()
    {
        var req = new TransferPlanRequest
        {
            PriceMode = "keep", DepositMode = "keep", PrepaidMode = "atonce",
            Rows = new List<TransferPlanRowEdit> { new() { RowNo = 1, DiscountType = "Amount", DiscountValue = 0m } }
        };
        var res = TransferPlanCalculator.Calculate(Input(novInvoiced: false), req);
        Assert.Equal(0m, res.Rows[0].DiscountAmount);
        Assert.Equal(179666.59m, res.Rows[0].RentAfterDiscount);
    }
}
