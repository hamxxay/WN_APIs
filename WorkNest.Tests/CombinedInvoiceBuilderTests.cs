using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 2.5: the share figures and the builder's pure checks (Tasks/combined_invoice_build_plan.md).</summary>
public class CombinedInvoiceBuilderTests
{
    private static ScheduleInvoiceFigures Figures(decimal roomRent, decimal service, decimal tax, decimal discount = 0m, decimal offer = 0m,
        decimal deposit = 0m, decimal credit = 0m, string start = "2027-04-01", string end = "2027-04-30") => new()
    {
        PeriodStart = DateTime.Parse(start), PeriodEnd = DateTime.Parse(end), Months = 1, MonthsExact = 1m,
        Rent = roomRent + service + discount, Discount = discount, OfferDiscount = offer, RentAfterDiscount = roomRent + service,
        ServiceCharge = service, Tax = tax, Deposit = deposit, RoomRentExclTax = roomRent, TransferCredit = credit,
        GrandTotal = roomRent + service + tax + deposit, RowNos = new List<int> { 5 }
    };

    private static ScheduleInvoiceSource Source(ScheduleInvoiceFigures f, bool anyInvoiced = true, OfferSnapshot? offer = null) => new()
    {
        Booking = new BookingBillingInfo { Offer = offer }, Figures = f, AnyRowInvoiced = anyInvoiced
    };

    private static OfferSnapshot Offer(int id, decimal amount, decimal manual = 0m) => new()
    {
        OfferId = id, OfferName = $"Offer {id}", OfferDiscountType = "Percentage", OfferDiscountValue = 10m, FinalMonthlyRent = 50000m
    };

    // ---- shares ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Share_copies_the_figures_of_the_month()
    {
        var s = CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m, discount: 5000m, offer: 3000m, credit: 700m));
        Assert.Equal((546, 1, 55000m, 5000m, 3000m, 8000m, 42000m, 1280m, 700m, 51280m),
            (s.BookingId, s.SortOrder, s.Rent, s.Discount, s.OfferDiscount, s.ServiceCharge, s.RoomRentExclTax, s.Tax, s.TransferCredit, s.Total));
        Assert.Equal((new DateTime(2027, 4, 1), new DateTime(2027, 4, 30)), (s.PeriodStart, s.PeriodEnd));
    }

    [Fact]
    public void Share_refuses_a_month_with_a_deposit() =>
        Assert.Throws<ArgumentException>(() => CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m, deposit: 100000m)));

    [Fact]
    public void Header_is_the_sum_of_the_shares_design_example()
    {
        // Design plan section 3: #430 (42,000 + 8,000 + 1,280) and #431 (26,000 + 4,000 + 640) = 81,920.
        var shares = new[]
        {
            CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)),
            CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m))
        };
        var t = CombinedInvoiceShares.Sum(shares);
        Assert.Equal((80000m, 68000m, 12000m, 1920m, 81920m), (t.Rent, t.RoomRentExclTax, t.ServiceCharge, t.Tax, t.GrandTotal));
    }

    [Fact]
    public void Withholding_tax_grosses_up_each_share_as_the_header()
    {
        // 10%: 50,000 / 0.9 = 55,555.56 -> rent 47,555.56; 30,000 / 0.9 = 33,333.33 -> rent 29,333.33. Header: 80,000 / 0.9 = 88,888.89 -> total 90,808.89.
        var shares = new[]
        {
            CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)),
            CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m))
        };
        var g = CombinedInvoiceShares.GrossUpForWithholdingTax(shares, 10m, 90808.89m);
        Assert.Equal((47555.56m, 55555.56m, 56835.56m), (g[0].RoomRentExclTax, g[0].Rent, g[0].Total));
        Assert.Equal((29333.33m, 33333.33m, 33973.33m), (g[1].RoomRentExclTax, g[1].Rent, g[1].Total));
        Assert.Equal(90808.89m, g.Sum(s => s.Total));
        Assert.Equal((8000m, 1280m), (g[0].ServiceCharge, g[0].Tax));   // service charge and tax are never grossed up
    }

    [Fact]
    public void Withholding_tax_rounding_difference_goes_to_the_first_share_rent()
    {
        // 7.5%: 54,054.05 + 32,432.43 = 86,486.48, but the header grosses up 80,000 once: 86,486.49. The 0.01 goes to the first share.
        var shares = new[]
        {
            CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)),
            CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m))
        };
        decimal header = 86486.49m - 12000m + 12000m + 1920m;
        var g = CombinedInvoiceShares.GrossUpForWithholdingTax(shares, 7.5m, header);
        Assert.Equal(header, g.Sum(s => s.Total));
        Assert.Equal(46054.06m, g[0].RoomRentExclTax);   // 54,054.05 - 8,000 + 0.01
        Assert.Equal(28432.43m, g[1].RoomRentExclTax);
        Assert.Equal(g[0].RoomRentExclTax + g[0].ServiceCharge + g[0].Tax, g[0].Total);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(-5)]
    public void Withholding_tax_rate_must_be_between_0_and_100(double rate) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedInvoiceShares.GrossUpForWithholdingTax(
            new[] { CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)) }, (decimal)rate, 51280m));

    [Fact]
    public void Settle_rounding_leaves_equal_shares_alone()
    {
        var shares = new[] { CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)), CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m)) };
        Assert.Equal(shares, CombinedInvoiceShares.SettleRounding(shares, 81920m));
    }

    [Fact]
    public void Settle_rounding_moves_up_to_one_rupee_to_the_first_share()
    {
        var shares = new[] { CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)), CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m)) };
        var s = CombinedInvoiceShares.SettleRounding(shares, 81919.00m);
        Assert.Equal((41999m, 51279m), (s[0].RoomRentExclTax, s[0].Total));
        Assert.Equal(shares[1], s[1]);
    }

    [Fact]
    public void Settle_rounding_refuses_more_than_one_rupee()
    {
        var shares = new[] { CombinedInvoiceShares.FromFigures(546, 1, Figures(42000m, 8000m, 1280m)), CombinedInvoiceShares.FromFigures(547, 2, Figures(26000m, 4000m, 640m)) };
        var e = Assert.Throws<InvalidOperationException>(() => CombinedInvoiceShares.SettleRounding(shares, 81918.99m));
        Assert.Contains("81,918.99", e.Message);
    }

    // ---- the builder's checks of each booking's month -----------------------------------------------------------------------------

    private static readonly DateTime April = new(2027, 4, 1);

    [Fact]
    public void Source_ok_for_the_month() =>
        Assert.Null(CombinedInvoiceBuilder.SourceProblem(592, true, Source(Figures(42000m, 8000m, 1280m)), April));

    [Fact]
    public void Source_problems_in_order()
    {
        Assert.Equal("Booking #592 has no rent schedule.", CombinedInvoiceBuilder.SourceProblem(592, false, null, April));
        Assert.Equal("Booking #592 has nothing left to bill.", CombinedInvoiceBuilder.SourceProblem(592, true, null, April));
        Assert.Equal("Booking #592 has not had its first invoice yet.",
            CombinedInvoiceBuilder.SourceProblem(592, true, Source(Figures(1m, 0m, 0m), anyInvoiced: false), April));
        Assert.Equal("Booking #592's next rent is for May 2027, not April 2027.",
            CombinedInvoiceBuilder.SourceProblem(592, true, Source(Figures(1m, 0m, 0m, start: "2027-05-01", end: "2027-05-31")), April));
        Assert.Equal("Booking #592's month carries a security deposit, so it is billed on its own.",
            CombinedInvoiceBuilder.SourceProblem(592, true, Source(Figures(1m, 0m, 0m, deposit: 5m)), April));
    }

    [Fact]
    public void Source_part_month_in_the_same_month_is_fine() =>
        Assert.Null(CombinedInvoiceBuilder.SourceProblem(592, true, Source(Figures(1m, 0m, 0m, start: "2027-04-14", end: "2027-04-30")), April));

    [Fact]
    public void Lock_and_number_names()
    {
        Assert.Equal("wn-combined-WN00003-1", CombinedInvoiceBuilder.GroupLockResource(" wn00003 ", 1));
        Assert.Equal("INV-REC-C592-20270401", CombinedInvoiceBuilder.BaseNumber(592, April));
    }

    // ---- the invoice's offer record -----------------------------------------------------------------------------------------------

    [Fact]
    public void Offer_none_when_no_month_has_an_offer_part() =>
        Assert.Null(CombinedInvoiceBuilder.CombinedOffer(new List<(int, ScheduleInvoiceSource)>
        {
            (592, Source(Figures(42000m, 8000m, 1280m), offer: Offer(7, 0m))),   // offer on the booking, but no offer part this month
            (598, Source(Figures(26000m, 4000m, 640m)))
        }));

    [Fact]
    public void Offer_of_the_one_booking_that_has_one()
    {
        var o = CombinedInvoiceBuilder.CombinedOffer(new List<(int, ScheduleInvoiceSource)>
        {
            (592, Source(Figures(42000m, 8000m, 1280m))),
            (598, Source(Figures(26000m, 4000m, 640m, discount: 5000m, offer: 3000m), offer: Offer(7, 3000m)))
        });
        Assert.NotNull(o);
        Assert.Equal((7, 3000m, 2000m, 50000m), (o!.OfferId, o.OfferDiscountAmount, o.ManualDiscountAmount, o.FinalMonthlyRent));
    }

    [Fact]
    public void Offer_same_offer_on_both_adds_the_parts()
    {
        var o = CombinedInvoiceBuilder.CombinedOffer(new List<(int, ScheduleInvoiceSource)>
        {
            (592, Source(Figures(42000m, 8000m, 1280m, discount: 4000m, offer: 4000m), offer: Offer(7, 0m))),
            (598, Source(Figures(26000m, 4000m, 640m, discount: 5000m, offer: 3000m), offer: Offer(7, 0m)))
        });
        Assert.NotNull(o);
        Assert.Equal((7, 7000m, 2000m), (o!.OfferId, o.OfferDiscountAmount, o.ManualDiscountAmount));
        Assert.Null(o.FinalMonthlyRent);
    }

    [Fact]
    public void Offer_none_when_the_bookings_carry_different_offers() =>
        Assert.Null(CombinedInvoiceBuilder.CombinedOffer(new List<(int, ScheduleInvoiceSource)>
        {
            (592, Source(Figures(42000m, 8000m, 1280m, discount: 4000m, offer: 4000m), offer: Offer(7, 0m))),
            (598, Source(Figures(26000m, 4000m, 640m, discount: 3000m, offer: 3000m), offer: Offer(8, 0m)))
        }));

    // ---- 2.7: the manual buttons' answer ----

    [Theory]
    [InlineData(new[] { 592 }, "#592")]
    [InlineData(new[] { 592, 598 }, "#592 and #598")]
    [InlineData(new[] { 592, 598, 601 }, "#592, #598 and #601")]
    public void BookingList_names_every_booking(int[] ids, string expected) =>
        Assert.Equal(expected, CombinedInvoiceBuilder.BookingList(ids));

    [Fact]
    public void BookingList_of_none_is_empty() => Assert.Equal("", CombinedInvoiceBuilder.BookingList(Array.Empty<int>()));

    [Fact]
    public void CreatedMessage_names_the_invoice_its_bookings_and_month_and_says_it_waits_for_approval()
    {
        var r = new CombinedBillResult(CombinedBillOutcome.Billed, "", 700, "INV-REC-C592-20270401", 1190000m,
            new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), 460) { BookingIds = new[] { 592, 598 } };
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("fr-FR");   // the month must not follow the server's culture
            Assert.Equal("Combined invoice INV-REC-C592-20270401 for bookings #592 and #598 (1 Apr 2027 - 30 Apr 2027) " +
                "was created and placed in the PendingApproval queue. It is sent once it is approved.", CombinedInvoiceBuilder.CreatedMessage(r));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = prev; }
    }
}
