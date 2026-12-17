using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.API.Controllers;
using WorkNest.Application.Services.CombinedInvoices;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices: the super admin preview of which customers get one invoice in a month.</summary>
public class CombinedInvoicePreviewTests
{
    private static readonly DateTime Today = new(2026, 12, 17);
    private static readonly DateTime Jan = new(2027, 1, 1);
    private static readonly Dictionary<int, DateTime?> NoneNew = new();

    private static CombinePreviewRow R(int id, string? next, string code = "WN00003", int location = 4, int cycle = 1, string? end = "2027-12-31",
        bool invoiced = true, bool schedule = true, int? receivable = 2958, bool keep = false, string? notice = null) => new(new CombineCandidate
        {
            BookingId = id, CustomerCode = code, LocationId = location, StatusId = 1, EndOn = end == null ? null : DateTime.Parse(end),
            BookingKind = "Monthly", HasRentSchedule = schedule, FirstInvoiceMade = invoiced,
            NextPeriodStart = next == null ? null : DateTime.Parse(next),
            NextPeriodEnd = next == null ? null : DateTime.Parse(next).AddMonths(cycle).AddDays(-1),
            BillingCycleMonths = cycle, ReceivableAccountId = receivable,
            NoticeExitDate = notice == null ? null : DateTime.Parse(notice)
        }, "Customer " + code, null, "Location " + location, "Space " + id, keep);

    private static IReadOnlyList<PreviewCustomer> P(DateTime month, params CombinePreviewRow[] rows) =>
        CombinedInvoicePreview.Build(rows, Today, month, NoneNew);

    [Fact]
    public void Two_bookings_due_in_the_month_are_one_invoice()
    {
        var c = Assert.Single(P(Jan, R(592, "2027-01-01"), R(598, "2027-01-01")));
        Assert.Equal(PreviewStatus.Combined, c.Status);
        Assert.Equal(new[] { 592, 598 }, Assert.Single(c.Invoices));
        Assert.All(c.Bookings, b => Assert.Equal(PreviewStatus.Combined, b.Status));
        Assert.Equal(new[] { 598 }, c.Bookings.Single(b => b.BookingId == 592).CombinedWith);
    }

    [Fact]
    public void Bookings_that_meet_in_a_later_month_are_shown_as_later()
    {
        var c = Assert.Single(P(Jan, R(592, "2027-01-01"), R(598, "2027-02-01")));
        Assert.Equal(PreviewStatus.Later, c.Status);
        Assert.Empty(c.Invoices);
        Assert.Equal(new DateTime(2027, 2, 1), c.CombinedFrom);
        Assert.All(c.Bookings, b => Assert.Equal(PreviewStatus.Later, b.Status));

        // The same customer, asked about February: combined.
        Assert.Equal(PreviewStatus.Combined, Assert.Single(P(new DateTime(2027, 2, 1), R(592, "2027-01-01"), R(598, "2027-02-01"))).Status);
    }

    [Fact]
    public void A_booking_without_a_rent_schedule_stays_separate_with_the_reason()
    {
        var c = Assert.Single(P(Jan, R(592, "2027-01-01"), R(598, null, schedule: false)));
        Assert.Equal(PreviewStatus.Separate, c.Status);
        Assert.Equal("This booking has no rent schedule.", c.Bookings.Single(b => b.BookingId == 598).Reason);
        Assert.Contains("Booking #598 has no rent schedule.", c.Bookings.Single(b => b.BookingId == 592).Reason);
    }

    [Fact]
    public void The_customer_option_keeps_them_separate()
    {
        var c = Assert.Single(P(Jan, R(592, "2027-01-01", keep: true), R(598, "2027-01-01", keep: true)));
        Assert.True(c.KeepsSeparate);
        Assert.Equal(PreviewStatus.Separate, c.Status);
        Assert.All(c.Bookings, b => Assert.Equal(CombinedInvoiceRules.KeptSeparate, b.Reason));
    }

    [Fact]
    public void Different_locations_and_customers_are_separate_groups_and_single_bookings_are_left_out()
    {
        var list = P(Jan, R(1, "2027-01-01", location: 4), R(2, "2027-01-01", location: 5), R(3, "2027-01-01", code: "WN00009"), R(4, "2027-01-01", code: "WN00009"));
        var c = Assert.Single(list);
        Assert.Equal("WN00009", c.CustomerCode);
        Assert.Equal(new[] { 3, 4 }, Assert.Single(c.Invoices));
    }

    [Fact]
    public void A_booking_ending_before_the_month_is_not_on_its_invoice()
    {
        var c = Assert.Single(P(Jan, R(1, "2026-12-01", end: "2026-12-25"), R(2, "2026-12-01"), R(3, "2026-12-01")));
        Assert.Equal(new[] { 2, 3 }, Assert.Single(c.Invoices));
        var ending = c.Bookings.Single(b => b.BookingId == 1);
        Assert.Equal(PreviewStatus.Separate, ending.Status);
        Assert.Equal("This booking ends before January 2027.", ending.Reason);
    }

    [Fact]
    public void Two_cycles_make_two_invoices()
    {
        var c = Assert.Single(P(Jan, R(1, "2027-01-01"), R(2, "2027-01-01"), R(3, "2027-01-01", cycle: 3), R(4, "2027-01-01", cycle: 3)));
        Assert.Equal(2, c.Invoices.Count);
        Assert.Equal(new[] { 1, 2 }, c.Invoices[0]);
        Assert.Equal(new[] { 3, 4 }, c.Invoices[1]);
    }

    [Fact]
    public void A_booking_left_off_an_invoice_gets_one_reason_against_a_combined_booking()
    {
        var c = Assert.Single(P(Jan, R(1, null, schedule: false), R(2, "2027-01-01"), R(3, "2027-01-01"), R(4, "2027-01-01", cycle: 3)));
        Assert.Equal(new[] { 2, 3 }, Assert.Single(c.Invoices));
        Assert.Equal("Booking #2 is billed every month, and this booking every 3 months.", c.Bookings.Single(b => b.BookingId == 4).Reason);
    }

    [Fact]
    public void With_no_invoice_the_reason_is_against_a_booking_that_could_combine()
    {
        // As SAC400's #594: two bookings without a rent schedule, and one with a different withholding tax setting.
        var rows = new[] { R(1, null, schedule: false), R(2, null, schedule: false), R(3, "2027-01-01"), R(4, "2027-01-01") };
        rows[3] = rows[3] with { Candidate = rows[3].Candidate with { SendsWhtInvoice = true } };
        var c = Assert.Single(P(Jan, rows));
        Assert.Equal("Booking #4 has a different withholding tax setting from this booking.", c.Bookings.Single(b => b.BookingId == 3).Reason);
        Assert.Equal("This booking has no rent schedule.", c.Bookings.Single(b => b.BookingId == 1).Reason);
    }

    [Fact]
    public void Combined_customers_come_first()
    {
        var list = P(Jan, R(1, "2027-01-01", code: "A"), R(2, null, code: "A", schedule: false), R(3, "2027-01-01", code: "B"), R(4, "2027-01-01", code: "B"));
        Assert.Equal(new[] { "B", "A" }, list.Select(x => x.CustomerCode));
    }

    [Theory]
    [InlineData(null, "2027-01")]
    [InlineData("", "2027-01")]
    [InlineData("2026-12", "2026-12")]
    [InlineData("2027-12", "2027-12")]
    public void The_month_defaults_to_next_month(string? value, string expected)
    {
        var (m, error) = CombinedInvoicePreviewController.ParseMonth(value, new DateTime(2026, 12, 1));
        Assert.Null(error);
        Assert.Equal(expected, m!.Value.ToString("yyyy-MM"));
    }

    [Theory]
    [InlineData("2026-11")]
    [InlineData("2028-01")]
    [InlineData("Jan 2027")]
    public void A_month_outside_the_range_is_refused(string value)
    {
        var (m, error) = CombinedInvoicePreviewController.ParseMonth(value, new DateTime(2026, 12, 1));
        Assert.Null(m);
        Assert.False(string.IsNullOrEmpty(error));
    }
}
