using System.Collections.Generic;
using WorkNest.Application.Services;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 3.4: the fee-receipt list carries the invoice's booking numbers.</summary>
public class CombinedInvoiceListTests
{
    private static Dictionary<string, object?> Row(object? bookingNumbers, bool withColumn = true)
    {
        var r = new Dictionary<string, object?> { ["InvoiceId"] = 702, ["InvoiceNumber"] = "INV-REC-C592-20270401", ["BookingId"] = 592, ["GrandTotal"] = 1190000m };
        if (withColumn) r["BookingNumbers"] = bookingNumbers;
        return r;
    }

    [Fact]
    public void A_combined_invoice_row_keeps_both_booking_numbers()
    {
        var dto = FeeReceiptService.MapToUnpaidInvoiceDto(Row("592, 598"));
        Assert.Equal("592, 598", dto.BookingNumbers);
        Assert.Equal(592, dto.BookingId);
    }

    [Fact]
    public void Before_CMB_54_or_without_a_booking_it_is_null()
    {
        Assert.Null(FeeReceiptService.MapToUnpaidInvoiceDto(Row(null, withColumn: false)).BookingNumbers);
        Assert.Null(FeeReceiptService.MapToUnpaidInvoiceDto(Row(null)).BookingNumbers);
    }
}
