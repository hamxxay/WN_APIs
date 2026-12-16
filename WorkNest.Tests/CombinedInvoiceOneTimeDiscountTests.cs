using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.Services.CombinedInvoices;
using Xunit;

namespace WorkNest.Tests;

/// <summary>
/// Combined invoices, step 4.6: a booking's one-time discount comes off its own share only, as WN_Invoices_Insert step 13.0 takes one
/// off an invoice (room rent and total down, discount up), and the header (the sums) follows.
/// </summary>
public class CombinedInvoiceOneTimeDiscountTests
{
    private static CombinedShare S(int booking, int sort, decimal roomRent, decimal service, decimal tax, decimal discount = 0m) => new()
    {
        BookingId = booking, SortOrder = sort, PeriodStart = new DateTime(2027, 4, 1), PeriodEnd = new DateTime(2027, 4, 30),
        Rent = roomRent + service + discount, Discount = discount, ServiceCharge = service, RoomRentExclTax = roomRent, Tax = tax,
        Total = roomRent + service + tax
    };

    [Fact]
    public void The_discount_comes_off_the_room_rent_and_total_of_its_own_share()
    {
        var s = S(598, 2, 825000m, 50000m, 0m);
        var d = CombinedInvoiceShares.ApplyOneTimeDiscount(s, 82500m);
        Assert.Equal(742500m, d.RoomRentExclTax);
        Assert.Equal(792500m, d.Total);
        Assert.Equal(82500m, d.Discount);
        Assert.Equal(s.Rent, d.Rent);              // the rent before any discount is unchanged, as the invoice's SubTotal
        Assert.Equal(s.ServiceCharge, d.ServiceCharge);
        Assert.Equal(s.Tax, d.Tax);
    }

    [Fact]
    public void Only_that_booking_changes_and_the_header_sums_follow()
    {
        var shares = new List<CombinedShare> { S(592, 1, 300000m, 15000m, 0m), S(598, 2, 825000m, 50000m, 0m) };
        var before = CombinedInvoiceShares.Sum(shares);
        shares[1] = CombinedInvoiceShares.ApplyOneTimeDiscount(shares[1], 10000m);
        var after = CombinedInvoiceShares.Sum(shares);
        Assert.Equal(315000m, shares[0].Total);    // 592 untouched
        Assert.Equal(before.GrandTotal - 10000m, after.GrandTotal);
        Assert.Equal(before.RoomRentExclTax - 10000m, after.RoomRentExclTax);
        Assert.Equal(before.Discount + 10000m, after.Discount);
        Assert.Equal(before.Rent, after.Rent);
        Assert.Equal(after.GrandTotal, shares.Sum(x => x.Total));
    }

    [Fact]
    public void An_earlier_discount_on_the_share_is_kept_and_added_to()
    {
        var d = CombinedInvoiceShares.ApplyOneTimeDiscount(S(592, 1, 270000m, 15000m, 0m, discount: 30000m), 5000m);
        Assert.Equal(35000m, d.Discount);
        Assert.Equal(265000m, d.RoomRentExclTax);
    }

    [Fact]
    public void Zero_changes_nothing_and_more_than_the_room_rent_or_a_negative_amount_is_refused()
    {
        var s = S(592, 1, 300000m, 15000m, 0m);
        Assert.Same(s, CombinedInvoiceShares.ApplyOneTimeDiscount(s, 0m));
        Assert.Equal(0m, CombinedInvoiceShares.ApplyOneTimeDiscount(s, 300000m).RoomRentExclTax);   // the whole room rent, as step 13.0's cap
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedInvoiceShares.ApplyOneTimeDiscount(s, 300000.01m));
        Assert.Throws<ArgumentOutOfRangeException>(() => CombinedInvoiceShares.ApplyOneTimeDiscount(s, -1m));
    }

    [Fact]
    public void A_withholding_tax_invoice_grosses_up_the_discounted_share()
    {
        // step 13.0b: the gross-up runs after the discount, from the net room rent + service charge
        var shares = new List<CombinedShare> { S(592, 1, 300000m, 15000m, 0m), CombinedInvoiceShares.ApplyOneTimeDiscount(S(598, 2, 825000m, 50000m, 0m), 25000m) };
        decimal netHeader = shares.Sum(x => x.RoomRentExclTax + x.ServiceCharge);
        decimal header = Math.Round(netHeader / 0.9m, 2);
        var grossed = CombinedInvoiceShares.GrossUpForWithholdingTax(shares, 10m, header);
        Assert.Equal(Math.Round(850000m / 0.9m, 2) - 50000m, grossed[1].RoomRentExclTax);
        Assert.Equal(header, grossed.Sum(x => x.Total));
        Assert.Equal(25000m, grossed[1].Discount);
    }
}
