using System;
using WorkNest.Infrastructure.Repositories;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 3.3: the e-mail names every booking's space with its number.</summary>
public class CombinedInvoiceEmailTests
{
    private static InvoiceBookingOnInvoice B(int id, string space, int sort) => new(id, sort, null, null, space, 0m);

    [Fact]
    public void Names_each_space_with_its_booking_number_in_the_invoice_order()
    {
        Assert.Equal("Office 345 (#592), Office 343 (#598)", InvoiceBookingsReader.SpacesLabel(new[] { B(592, "Office 345", 1), B(598, "Office 343", 2) }));
    }

    [Fact]
    public void A_missing_space_name_reads_Space_and_names_are_trimmed()
    {
        Assert.Equal("Space (#7), Desk 1 (#8)", InvoiceBookingsReader.SpacesLabel(new[] { B(7, " ", 1), B(8, " Desk 1 ", 2) }));
    }

    [Fact]
    public void A_multi_room_booking_on_a_combined_invoice_keeps_its_rooms_together()
    {
        Assert.Equal("Room A, Room B (#592), Office 343 (#598)", InvoiceBookingsReader.SpacesLabel(new[] { B(592, "Room A, Room B", 1), B(598, "Office 343", 2) }));
    }

    [Fact]
    public void No_bookings_give_an_empty_label()
    {
        Assert.Equal("", InvoiceBookingsReader.SpacesLabel(Array.Empty<InvoiceBookingOnInvoice>()));
    }
}
