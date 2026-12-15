using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.Repositories;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 3.2: the PDF prints a section per booking and one total; every other invoice prints as before.</summary>
public class CombinedInvoicePdfTests
{
    private static StatementInvoiceLineItemDto L(string text, decimal amount, int? booking = null, decimal vat = 0m) =>
        new() { Description = text, PriceExclVat = amount, UnitPrice = amount, VatAmount = vat, BookingId = booking };

    private static StatementInvoiceSectionDto S(int booking, string space) =>
        new() { BookingId = booking, SpaceName = space, PeriodStart = new DateTime(2027, 4, 1), PeriodEnd = new DateTime(2027, 4, 30) };

    private static InvoiceBookingsOnInvoice Read(int?[] lines, params int[] bookings) => new(
        bookings.Select((b, i) => new InvoiceBookingOnInvoice(b, i + 1, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), b == 592 ? "Office 345" : "Office 343", 0m)).ToList(),
        lines);

    private static StatementInvoicePdfDto Dto(params StatementInvoiceLineItemDto[] lines) => new()
    {
        LineItems = lines.ToList(), SecurityDepositAmount = 0m, PreviousOutstandingBalance = 0m, PaymentReceived = 0m,
        CurrentInvoiceTotal = lines.Sum(l => l.PriceExclVat + l.VatAmount), SubTotal = lines.Sum(l => l.PriceExclVat),
        TaxTotal = lines.Sum(l => l.VatAmount), InvoiceNumber = "INV-REC-C592-20270401", VendorLogoPath = "", OnlinePaymentUrl = ""
    };

    [Fact]
    public void An_ordinary_invoice_gets_one_row_per_line_in_order()
    {
        var dto = Dto(L("Rent", 100m), L("Support", 20m));
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.Equal(new[] { "Rent", "Support" }, rows.Select(r => r.Text));
        Assert.All(rows, r => Assert.Equal(InvoiceTableRowKind.Line, r.Kind));
        Assert.Same(dto.LineItems[0], rows[0].Line);
    }

    [Fact]
    public void A_combined_invoice_gets_a_heading_its_lines_and_a_subtotal_per_booking()
    {
        var dto = Dto(L("Rent A", 300000m, 592), L("Support A", 15000m, 592), L("Rent B", 800000m, 598), L("Support B", 75000m, 598));
        dto.Sections = new() { S(592, "Office 345"), S(598, "Office 343") };
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.Equal(new[]
        {
            "Booking #592 - Office 345 (01 Apr 2027 to 30 Apr 2027)", "Rent A", "Support A", "Subtotal for booking #592",
            "Booking #598 - Office 343 (01 Apr 2027 to 30 Apr 2027)", "Rent B", "Support B", "Subtotal for booking #598"
        }, rows.Select(r => r.Text));
        Assert.Equal(315000m, rows[3].Amount);
        Assert.Equal(875000m, rows[7].Amount);
        Assert.Equal(dto.LineItems.Sum(l => l.PriceExclVat), rows.Where(r => r.Kind == InvoiceTableRowKind.SectionSubtotal).Sum(r => r.Amount));
    }

    [Fact]
    public void Sections_follow_the_invoice_order_not_the_line_order()
    {
        var dto = Dto(L("Rent B", 2m, 598), L("Rent A", 1m, 592));
        dto.Sections = new() { S(592, "Office 345"), S(598, "Office 343") };
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.StartsWith("Booking #592", rows[0].Text);
        Assert.Equal("Rent A", rows[1].Text);
        Assert.StartsWith("Booking #598", rows[3].Text);
    }

    [Fact]
    public void Lines_of_no_listed_booking_follow_the_last_section()
    {
        var dto = Dto(L("Rent A", 1m, 592), L("Rent B", 2m, 598), L("Security Deposit (Refundable)", 5m), L("Odd", 7m, 999));
        dto.Sections = new() { S(592, "Office 345"), S(598, "Office 343") };
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.Equal(new[] { "Security Deposit (Refundable)", "Odd" }, rows.TakeLast(2).Select(r => r.Text));
        Assert.Equal(dto.LineItems.Count, rows.Count(r => r.Kind == InvoiceTableRowKind.Line));
    }

    [Fact]
    public void One_section_with_lines_prints_as_an_ordinary_invoice()
    {
        var dto = Dto(L("Rent A", 1m, 592), L("Support A", 2m, 592));
        dto.Sections = new() { S(592, "Office 345"), S(598, "Office 343") };   // 598 has no line: it would be an empty section
        var rows = StatementInvoicePdfGenerator.TableRows(dto);
        Assert.All(rows, r => Assert.Equal(InvoiceTableRowKind.Line, r.Kind));
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void Heading_leaves_out_what_is_not_known()
    {
        Assert.Equal("Booking #7", new StatementInvoiceSectionDto { BookingId = 7 }.Heading);
        Assert.Equal("Booking #7 - Desk 1", new StatementInvoiceSectionDto { BookingId = 7, SpaceName = " Desk 1 ", PeriodStart = new DateTime(2027, 1, 1) }.Heading);
    }

    [Fact]
    public void ApplyTo_pairs_lines_by_position_and_sets_the_sections()
    {
        var dto = Dto(L("Rent A", 1m), L("Rent B", 2m), L("Security Deposit (Refundable)", 5m));
        InvoiceBookingsReader.ApplyTo(dto, Read(new int?[] { 592, 598 }, 592, 598));
        Assert.Equal(new int?[] { 592, 598, null }, dto.LineItems.Select(l => l.BookingId));
        Assert.Equal(new[] { 592, 598 }, dto.Sections.Select(s => s.BookingId));
        Assert.Equal("Office 345", dto.Sections[0].SpaceName);
    }

    [Fact]
    public void ApplyTo_leaves_an_invoice_that_is_not_combined_alone()
    {
        var dto = Dto(L("Rent", 1m));
        InvoiceBookingsReader.ApplyTo(dto, InvoiceBookingsOnInvoice.None);
        InvoiceBookingsReader.ApplyTo(dto, Read(new int?[] { 592 }, 592));
        Assert.Empty(dto.Sections);
        Assert.Null(dto.LineItems[0].BookingId);
    }

    [Fact]
    public void ApplyTo_sets_nothing_when_the_builder_has_fewer_lines_than_the_invoice()
    {
        var dto = Dto(L("Rent A", 1m));
        InvoiceBookingsReader.ApplyTo(dto, Read(new int?[] { 592, 598 }, 592, 598));
        Assert.Empty(dto.Sections);
        Assert.Null(dto.LineItems[0].BookingId);
    }

    [Fact]
    public void The_pdf_renders_with_sections_and_without()
    {
        var plain = Dto(L("Rent", 100m), L("Support", 20m));
        var combined = Dto(L("Rent A", 300000m, 592), L("Rent B", 800000m, 598));
        combined.Sections = new() { S(592, "Office 345"), S(598, "Office 343") };
        var a = StatementInvoicePdfGenerator.GeneratePdf(plain);
        var b = StatementInvoicePdfGenerator.GeneratePdf(combined);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(a, 0, 4));
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(b, 0, 4));
    }
}
