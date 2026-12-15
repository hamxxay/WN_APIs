using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.Services;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 3.6: the customer's bill and door notice name every booking on the invoice.</summary>
public class CombinedInvoiceBillsTests
{
    [Fact]
    public void The_spaces_label_names_each_space_with_its_booking_in_order()
    {
        var label = CustomerBills.CombinedSpacesLabel(new[] { new CombinedInvoiceBooking(592, " Office 345 "), new CombinedInvoiceBooking(598, "") });
        Assert.Equal("Office 345 (#592), Space (#598)", label);
    }

    [Fact]
    public void The_door_notice_names_every_booking_of_a_combined_invoice_and_is_unchanged_otherwise()
    {
        var due = new DateTime(2027, 4, 5);
        Assert.Equal("Door access to this space is suspended because invoice INV-1, which covers Office 345 (#592), Office 343 (#598), is unpaid " +
                     "(it was due on 5 Apr 2027). Access comes back once the payment is recorded. Contact WorkNest if you have already paid.",
            CustomerBills.SuspensionMessage("INV-1", due, null, "Office 345 (#592), Office 343 (#598)"));
        Assert.Equal("Door access to this space is suspended because invoice INV-1 is unpaid (it was due on 5 Apr 2027). " +
                     "Access comes back once the payment is recorded. Contact WorkNest if you have already paid.",
            CustomerBills.SuspensionMessage("INV-1", due, null));
    }
}
