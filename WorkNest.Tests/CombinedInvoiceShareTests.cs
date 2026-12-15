using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Dashboard;
using WorkNest.Application.Services;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.Repositories;
using Xunit;

namespace WorkNest.Tests;

/// <summary>
/// Combined invoices, step 3.5: each booking's share of the invoice. The PDF prints each booking's offer in its section (not again in
/// the totals); the invoice detail and approval queue add the offer parts up when the invoice has no offer record; the CEO
/// discounts count a combined invoice once though it gives a row per booking.
/// </summary>
public class CombinedInvoiceShareTests
{
    private static StatementInvoiceLineItemDto L(string text, decimal amount, int? booking = null) =>
        new() { Description = text, PriceExclVat = amount, UnitPrice = amount, BookingId = booking };

    private static StatementInvoicePdfDto Dto(params StatementInvoiceLineItemDto[] lines) => new()
    {
        LineItems = lines.ToList(), SecurityDepositAmount = 0m, PreviousOutstandingBalance = 0m, PaymentReceived = 0m,
        CurrentInvoiceTotal = lines.Sum(l => l.PriceExclVat), SubTotal = lines.Sum(l => l.PriceExclVat),
        InvoiceNumber = "INV-REC-C592-20270401", VendorLogoPath = "", OnlinePaymentUrl = ""
    };

    private static InvoiceBookingOnInvoice B(int id, decimal total, decimal offer = 0m) =>
        new(id, id, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), id == 592 ? "Office 345" : "Office 343", total, OfferDiscount: offer);

    private static InvoiceBookingsOnInvoice Read(params InvoiceBookingOnInvoice[] b) => new(b, b.Select(x => (int?)x.BookingId).ToList());

    [Fact]
    public void A_section_with_an_offer_shows_it_before_its_subtotal_and_the_subtotal_is_unchanged()
    {
        var dto = Dto(L("Rent A", 300000m, 592), L("Rent B", 800000m, 598));
        InvoiceBookingsReader.ApplyTo(dto, Read(B(592, 300000m, 30000m), B(598, 800000m)), new Dictionary<int, string?> { [592] = "Ramadan 10%" });
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.Equal(new[] { InvoiceTableRowKind.SectionHeading, InvoiceTableRowKind.Line, InvoiceTableRowKind.SectionOffer, InvoiceTableRowKind.SectionSubtotal,
                             InvoiceTableRowKind.SectionHeading, InvoiceTableRowKind.Line, InvoiceTableRowKind.SectionSubtotal }, rows.Select(r => r.Kind));
        Assert.Equal("Offer applied: Ramadan 10% (already deducted from the rent above)", rows[2].Text);
        Assert.Equal(30000m, rows[2].Amount);
        Assert.Equal(300000m, rows[3].Amount);   // the lines are after the offer: it is not taken off again
        Assert.True(StatementInvoicePdfGenerator.HasSections(dto));
    }

    [Fact]
    public void An_offer_with_no_name_still_prints()
    {
        var dto = Dto(L("Rent A", 1m, 592), L("Rent B", 2m, 598));
        InvoiceBookingsReader.ApplyTo(dto, Read(B(592, 1m, 5m), B(598, 2m, 7m)));
        var offers = StatementInvoicePdfGenerator.TableRows(dto).Where(r => r.Kind == InvoiceTableRowKind.SectionOffer).ToList();
        Assert.Equal(new[] { 5m, 7m }, offers.Select(r => r.Amount));
        Assert.All(offers, r => Assert.StartsWith("Offer applied: offer ", r.Text));
    }

    [Fact]
    public void An_ordinary_invoice_has_no_sections_and_keeps_its_offer_in_the_totals()
    {
        var dto = Dto(L("Rent", 100m));
        dto.OfferName = "Ramadan 10%"; dto.OfferDiscountAmount = 10m;
        Assert.False(StatementInvoicePdfGenerator.HasSections(dto));
        Assert.DoesNotContain(StatementInvoicePdfGenerator.TableRows(dto), r => r.Kind == InvoiceTableRowKind.SectionOffer);
    }

    [Fact]
    public void The_offer_from_the_shares_adds_the_parts_and_joins_the_distinct_names()
    {
        var read = Read(B(592, 1m, 30000m), B(598, 2m, 20000m), B(600, 3m, 5000m), B(601, 4m));
        var names = new Dictionary<int, string?> { [592] = "Ramadan 10%", [598] = "Summer", [600] = "ramadan 10% " };
        var o = InvoiceBookingsReader.OfferFromShares(read, names);
        Assert.Equal(55000m, o!.Value.Amount);
        Assert.Equal("Ramadan 10%, Summer", o.Value.Names);
        Assert.Null(InvoiceBookingsReader.OfferFromShares(Read(B(592, 1m), B(598, 2m)), names));
        Assert.Null(InvoiceBookingsReader.OfferFromShares(Read(B(592, 1m, 9m), B(598, 2m)), new Dictionary<int, string?>())!.Value.Names);
    }

    [Fact]
    public void The_ceo_discounts_count_a_combined_invoice_once_and_add_its_shares()
    {
        CeoDiscountInvoiceDto I(int id, int booking, decimal discount, bool paid = false) =>
            new() { InvoiceId = id, BookingId = booking, LocationId = 1, Location = "L1", Discount = discount, Paid = paid };
        var invoices = new[] { I(700, 592, 3000m, true), I(700, 598, 2000m, true), I(599, 598, 500m) };
        var sum = CeoDiscountsService.Summarize(Array.Empty<CeoDiscountBookingDto>(), invoices);
        Assert.Equal(2, sum.InvoicesDiscounted);
        Assert.Equal(5500m, sum.InvoiceDiscount);
        Assert.Equal(5000m, sum.InvoiceDiscountPaid);
        var loc = CeoDiscountsService.ByLocation(Array.Empty<CeoDiscountBookingDto>(), invoices).Single();
        Assert.Equal(2, loc.InvoicesDiscounted);
        Assert.Equal(5500m, loc.InvoiceDiscount);
    }
}
