using System;
using System.Collections.Generic;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 3.1: the forecast staff see when a booking is made and on the booking page.</summary>
public class CombinedInvoiceForecastTests
{
    private static readonly DateTime Today = new(2026, 12, 15);
    private static readonly CombineSettings On = new(true, false);
    private static readonly Dictionary<int, DateTime?> NoneNew = new();

    private static CombineCandidate B(int id, string? next, bool invoiced = true, int cycle = 1, int location = 4, string? end = "2027-12-31",
        string kind = "Monthly", int? receivable = 2958, bool wht = false) => new()
    {
        BookingId = id, CustomerCode = "WN00003", LocationId = location, StatusId = 1, EndOn = end == null ? null : DateTime.Parse(end),
        BookingKind = kind, HasRentSchedule = true, FirstInvoiceMade = invoiced,
        NextPeriodStart = next == null ? null : DateTime.Parse(next), NextPeriodEnd = next == null ? null : DateTime.Parse(next).AddMonths(cycle).AddDays(-1),
        BillingCycleMonths = cycle, SendsWhtInvoice = wht, ReceivableAccountId = receivable
    };

    private static CombineForecast F(int id, CombineSettings s, Dictionary<int, DateTime?>? after, params CombineCandidate[] c) =>
        CombinedInvoiceRules.Forecast(id, c, s, Today, after ?? NoneNew);

    [Fact]
    public void Two_running_bookings_combine_from_the_later_next_month()
    {
        var f = F(592, On, null, B(592, "2027-03-01"), B(598, "2027-04-01"));
        Assert.True(f.WillCombine);
        Assert.Equal(new[] { 598 }, f.CombinedWith);
        Assert.Equal(new DateTime(2027, 4, 1), f.CombinedFrom);
        Assert.Equal("This booking's monthly invoice will be combined with #598 from April 2027.", f.Message);
        Assert.Null(f.NotCombinedReason);
    }

    [Fact]
    public void A_new_booking_combines_from_the_month_after_its_first_invoice()
    {
        // The new booking's next row is its first month, but its monthly bills start in May (after its first-invoice period).
        var f = F(700, On, new() { [700] = new DateTime(2027, 5, 1) }, B(598, "2027-04-01"), B(700, "2027-02-01", invoiced: false));
        Assert.Equal("This booking's monthly invoice will be combined with #598 from May 2027.", f.Message);
    }

    [Fact]
    public void A_new_booking_billed_in_full_by_its_first_invoice_is_not_combined() =>
        Assert.Equal("This booking's first invoice bills its whole term.",
            F(700, On, new() { [700] = null }, B(598, "2027-04-01"), B(700, "2027-02-01", invoiced: false)).NotCombinedReason);

    [Fact]
    public void The_switch_and_the_customer_option_come_first()
    {
        Assert.Equal(CombinedInvoiceRules.SwitchedOff, F(592, new(false, false), null, B(592, "2027-03-01"), B(598, "2027-04-01")).Message);
        Assert.Equal(CombinedInvoiceRules.KeptSeparate, F(592, new(true, true), null, B(592, "2027-03-01"), B(598, "2027-04-01")).Message);
    }

    [Fact]
    public void Only_booking_says_so() =>
        Assert.Equal(CombinedInvoiceRules.NoOtherBooking, F(592, On, null, B(592, "2027-03-01")).Message);

    [Fact]
    public void Own_problems_are_named_for_this_booking()
    {
        Assert.Equal("This booking is a day pass.", F(592, On, null, B(592, "2027-03-01", kind: "DayPass"), B(598, "2027-04-01")).Message);
        Assert.Equal("This booking has nothing left to bill.", F(592, On, null, B(592, null), B(598, "2027-04-01")).Message);
        Assert.Equal("This booking has no receivable account.", F(592, On, null, B(592, "2027-03-01", receivable: null), B(598, "2027-04-01")).Message);
    }

    [Fact]
    public void The_others_reasons_are_listed()
    {
        var f = F(592, On, null, B(592, "2027-03-01"), B(598, "2027-04-01", location: 5), B(601, "2027-04-01", wht: true));
        Assert.False(f.WillCombine);
        Assert.Equal("Not combined: Booking #598 is at a different location. Booking #601 has a different withholding tax setting from this booking.",
            f.NotCombinedReason);
        Assert.Equal(2, f.LeftOut.Count);
    }

    [Fact]
    public void Many_reasons_are_cut_to_three_and_a_count()
    {
        var f = F(592, On, null, B(592, "2027-03-01"), B(601, "2027-04-01", location: 5), B(602, "2027-04-01", location: 5),
            B(603, "2027-04-01", location: 5), B(604, "2027-04-01", location: 5), B(605, "2027-04-01", location: 5));
        Assert.Equal("Not combined: Booking #601 is at a different location. Booking #602 is at a different location. " +
            "Booking #603 is at a different location. 2 more of the customer's bookings cannot be combined either.", f.Message);
        Assert.Equal(5, f.LeftOut.Count);
    }

    [Fact]
    public void Quarterly_bookings_combine_from_the_later_month()
    {
        // A booking with a rent table bills one row (one month) per bill, whatever its billing period, so the months move in step
        // (592 and 598 on SAC400 are both every 3 months and combine).
        Assert.Equal("This booking's monthly invoice will be combined with #598 from May 2027.",
            F(592, On, null, B(592, "2027-04-01", cycle: 3), B(598, "2027-05-01", cycle: 3)).Message);
    }

    [Fact]
    public void Different_cycles_are_not_combined() =>
        Assert.Equal("Not combined: Booking #598 is billed every 3 months, and this booking every month.",
            F(592, On, null, B(592, "2027-04-01"), B(598, "2027-04-01", cycle: 3)).Message);

    [Fact]
    public void A_booking_ending_before_the_month_is_not_combined()
    {
        Assert.Equal("Not combined: Booking #598 ends before May 2027.",
            F(700, On, new() { [700] = new DateTime(2027, 5, 1) }, B(598, "2027-04-01", end: "2027-04-30"), B(700, "2027-02-01", invoiced: false)).Message);
        Assert.Equal("Not combined: This booking ends before May 2027, when it would join booking #598.",
            F(592, On, null, B(592, "2027-03-01", end: "2027-04-30"), B(598, "2027-05-01")).Message);
    }

    [Fact]
    public void A_booking_under_notice_is_not_combined_after_its_exit_date()
    {
        var noticed = B(598, "2027-03-01") with { NoticeExitDate = new DateTime(2027, 1, 14) };
        Assert.Equal("Not combined: Booking #598 is under notice and leaves on 14 Jan 2027, before its next rent month.",
            F(592, On, null, B(592, "2027-03-01"), noticed).Message);
        Assert.Equal("This booking is under notice and leaves on 14 Jan 2027, before its next rent month.",
            F(598, On, null, B(592, "2027-03-01"), noticed).Message);
        Assert.Equal("Not combined: Booking #598 is under notice and leaves before May 2027.",
            F(700, On, new() { [700] = new DateTime(2027, 5, 1) }, B(598, "2027-04-01") with { NoticeExitDate = new DateTime(2027, 4, 20) }, B(700, "2027-02-01", invoiced: false)).Message);
        Assert.Equal("This booking's monthly invoice will be combined with #598 from March 2027.",
            F(592, On, null, B(592, "2027-03-01"), B(598, "2027-03-01") with { NoticeExitDate = new DateTime(2027, 3, 1) }).Message);
    }

    [Fact]
    public void Several_bookings_from_different_months_are_each_named()
    {
        var f = F(592, On, null, B(592, "2027-03-01"), B(598, "2027-04-01"), B(601, "2027-05-01"));
        Assert.Equal(new[] { 598, 601 }, f.CombinedWith);
        Assert.Equal(new DateTime(2027, 4, 1), f.CombinedFrom);
        Assert.Equal("This booking's monthly invoice will be combined with #598 from April 2027 and #601 from May 2027.", f.Message);
    }

    [Fact]
    public void Several_bookings_from_one_month_are_named_once()
    {
        var f = F(592, On, null, B(592, "2027-04-01"), B(598, "2027-04-01"), B(601, "2027-03-01"));
        Assert.Equal("This booking's monthly invoice will be combined with #598 and #601 from April 2027.", f.Message);
    }

    [Fact]
    public void Another_new_booking_without_its_month_is_left_out() =>
        Assert.Equal("Not combined: Booking #601's first invoice bills its whole term.",
            F(592, On, null, B(592, "2027-03-01"), B(601, "2027-01-01", invoiced: false)).Message);

    [Theory]
    [InlineData("2027-01-31", "2027-12-31", "2027-02-01")]
    [InlineData("2027-03-31", null, "2027-04-01")]
    [InlineData("2027-01-31", "2027-01-31", null)]
    [InlineData("2027-01-31", "2027-01-15", null)]
    public void MonthAfterFirstInvoice_is_the_month_after_the_first_period(string periodEnd, string? endOn, string? expected)
    {
        var src = new ScheduleInvoiceSource { Figures = new ScheduleInvoiceFigures { PeriodStart = DateTime.Parse(periodEnd).AddMonths(-3), PeriodEnd = DateTime.Parse(periodEnd) } };
        Assert.Equal(expected == null ? null : DateTime.Parse(expected),
            CombinedInvoiceForecaster.MonthAfterFirstInvoice(src, endOn == null ? null : DateTime.Parse(endOn)));
    }

    [Fact]
    public void MonthAfterFirstInvoice_without_a_rent_table_is_null() =>
        Assert.Null(CombinedInvoiceForecaster.MonthAfterFirstInvoice(null, null));

    [Fact]
    public void PutInto_writes_the_api_fields()
    {
        var yes = new Dictionary<string, object?>();
        CombinedInvoiceForecaster.PutInto(yes, F(592, On, null, B(592, "2027-03-01"), B(598, "2027-04-01")));
        Assert.Equal(new[] { "combinedWith", "combinedFrom", "combinedInvoiceMessage" }, yes.Keys);
        var no = new Dictionary<string, object?>();
        CombinedInvoiceForecaster.PutInto(no, F(592, On, null, B(592, "2027-03-01")));
        Assert.Equal(new[] { "notCombinedReason", "combinedInvoiceMessage" }, no.Keys);
        var none = new Dictionary<string, object?>();
        CombinedInvoiceForecaster.PutInto(none, null);
        Assert.Empty(none);
    }
}
