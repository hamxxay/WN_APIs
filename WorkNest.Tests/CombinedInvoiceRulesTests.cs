using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.Services.CombinedInvoices;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Build plan 2.1: one test per rule and per reason of Tasks/combined_invoice_plan.md section 2, plus SAC400's real groups.</summary>
public class CombinedInvoiceRulesTests
{
    private static readonly DateTime Today = new(2026, 12, 20);
    private static readonly CombineSettings On = new(SwitchOn: true, CustomerKeepsSeparate: false);

    /// <summary>A booking that combines: running monthly booking of WN00003 at location 1, January 2027 next, no WHT, receivable 2958.</summary>
    private static CombineCandidate C(int id) => new()
    {
        BookingId = id, CustomerCode = "WN00003", LocationId = 1, StatusId = 33, EndOn = new DateTime(2027, 10, 8),
        HasRentSchedule = true, FirstInvoiceMade = true,
        NextPeriodStart = new DateTime(2027, 1, 1), NextPeriodEnd = new DateTime(2027, 1, 31), BillingCycleMonths = 1,
        SendsWhtInvoice = false, WhtTaxId = null, ReceivableAccountId = 2958
    };

    private static CombineDecision Decide(int anchor, params CombineCandidate[] cs) => CombinedInvoiceRules.Decide(anchor, cs, On, Today);

    private static string ReasonFor(CombineDecision d, int bookingId) => Assert.Single(d.LeftOut, x => x.BookingId == bookingId).Reason;

    // ---------- Combining ----------

    [Fact]
    public void TwoBookings_SameMonth_OneInvoice()
    {
        var d = Decide(546, C(546), C(547));
        Assert.True(d.IsCombined);
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
        Assert.Equal(546, d.HeaderBookingId);
        Assert.Equal(new DateTime(2027, 1, 1), d.PeriodMonth);
        Assert.Empty(d.LeftOut);
    }

    [Fact]
    public void Header_IsTheLowestBooking_WhicheverIsDueFirst()
    {
        var d = Decide(547, C(547), C(546));
        Assert.Equal(547, d.AnchorBookingId);
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
        Assert.Equal(546, d.HeaderBookingId);
    }

    [Fact]
    public void ThreeBookings_AllOnOneInvoice()
    {
        var d = Decide(548, C(546), C(547), C(548));
        Assert.Equal(new[] { 546, 547, 548 }, d.BookingIds);
        Assert.Empty(d.LeftOut);
    }

    [Fact]
    public void ThreeBookings_OneLeftOut_TheOtherTwoStillCombine()
    {
        var d = Decide(546, C(546), C(547), C(548) with { HasRentSchedule = false });
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
        Assert.Equal("Booking #548 has no rent schedule.", ReasonFor(d, 548));
    }

    [Fact]
    public void OneBookingOnly_OrdinaryInvoice()
    {
        var d = Decide(546, C(546));
        Assert.False(d.IsCombined);
        Assert.Equal(new[] { 546 }, d.BookingIds);
        Assert.Equal(new DateTime(2027, 1, 1), d.PeriodMonth);
        Assert.Empty(d.LeftOut);
    }

    [Fact]
    public void QuarterlyBookings_SameQuarter_Combine()
    {
        var q = (CombineCandidate c) => c with { BillingCycleMonths = 3, NextPeriodEnd = new DateTime(2027, 3, 31) };
        var d = Decide(546, q(C(546)), q(C(547)));
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
    }

    [Fact]
    public void BookingEndingOnThe20th_StillCombines()
    {
        var ending = C(547) with { EndOn = new DateTime(2027, 1, 20), NextPeriodEnd = new DateTime(2027, 1, 20) };
        var d = Decide(546, C(546), ending);
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
    }

    [Fact]
    public void BookingUnderNotice_LeavingBeforeTheMonth_IsLeftOut()
    {
        // As the billing job: a period that starts after the notice exit date is not billed, so not combined either.
        var d = Decide(546, C(546), C(547) with { NoticeExitDate = new DateTime(2026, 12, 31) });
        Assert.Equal(new[] { 546 }, d.BookingIds);
        Assert.Equal("Booking #547 is under notice and leaves on 31 Dec 2026, before its next rent month.", ReasonFor(d, 547));
    }

    [Fact]
    public void BookingUnderNotice_LeavingInsideTheMonth_StillCombines()
    {
        var d = Decide(546, C(546), C(547) with { NoticeExitDate = new DateTime(2027, 1, 1) });
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
        Assert.Equal(new[] { 546, 547 }, Decide(546, C(546), C(547) with { NoticeExitDate = new DateTime(2027, 1, 14) }).BookingIds);
    }

    [Fact]
    public void SameCustomerCode_IgnoresCaseAndSpaces()
    {
        var d = Decide(546, C(546), C(547) with { CustomerCode = " wn00003 " });
        Assert.True(d.IsCombined);
    }

    [Fact]
    public void DuplicateCandidateRows_CountOnce()
    {
        var d = Decide(546, C(546), C(547), C(547));
        Assert.Equal(new[] { 546, 547 }, d.BookingIds);
    }

    // ---------- The two controls ----------

    [Fact]
    public void SwitchOff_EveryBookingAlone()
    {
        var d = CombinedInvoiceRules.Decide(546, new[] { C(546), C(547) }, new CombineSettings(false, false), Today);
        Assert.False(d.IsCombined);
        Assert.Equal(CombinedInvoiceRules.SwitchedOff, ReasonFor(d, 547));
    }

    [Fact]
    public void KeepSeparate_EveryBookingAlone()
    {
        var d = CombinedInvoiceRules.Decide(546, new[] { C(546), C(547) }, new CombineSettings(true, true), Today);
        Assert.False(d.IsCombined);
        Assert.Equal(CombinedInvoiceRules.KeptSeparate, ReasonFor(d, 547));
        Assert.Equal(new DateTime(2027, 1, 1), d.PeriodMonth);
    }

    // ---------- Each reason, for the other booking ----------

    [Fact]
    public void DifferentCustomer_Separate() =>
        Assert.Equal("Booking #547 belongs to another customer.", ReasonFor(Decide(546, C(546), C(547) with { CustomerCode = "WN00018" }), 547));

    [Fact]
    public void DifferentLocation_Separate() =>
        Assert.Equal("Booking #547 is at a different location.", ReasonFor(Decide(546, C(546), C(547) with { LocationId = 2 }), 547));

    [Theory]
    [InlineData((byte)33, "2026-12-20")]   // ended today
    [InlineData((byte)33, "2026-11-30")]   // ended before
    [InlineData((byte)3, "2027-10-08")]    // not an active status
    public void NotRunning_Separate(byte status, string endOn) =>
        Assert.Equal("Booking #547 is not running.",
            ReasonFor(Decide(546, C(546), C(547) with { StatusId = status, EndOn = DateTime.Parse(endOn) }), 547));

    [Fact]
    public void OpenEndedBooking_IsRunning() =>
        Assert.True(Decide(546, C(546), C(547) with { EndOn = null }).IsCombined);

    [Fact]
    public void DayPass_Separate() =>
        Assert.Equal("Booking #547 is a day pass.", ReasonFor(Decide(546, C(546), C(547) with { BookingKind = "DayPass" }), 547));

    [Fact]
    public void NoRentSchedule_Separate() =>
        Assert.Equal("Booking #547 has no rent schedule.", ReasonFor(Decide(546, C(546), C(547) with { HasRentSchedule = false }), 547));

    [Fact]
    public void FirstInvoiceNotMade_Separate() =>
        Assert.Equal("Booking #547 has not had its first invoice yet.", ReasonFor(Decide(546, C(546), C(547) with { FirstInvoiceMade = false }), 547));

    [Fact]
    public void NothingLeftToBill_Separate() =>
        Assert.Equal("Booking #547 has nothing left to bill.",
            ReasonFor(Decide(546, C(546), C(547) with { NextPeriodStart = null, NextPeriodEnd = null }), 547));

    [Fact]
    public void FirstInvoiceCoveredAdvanceMonths_CombinesOnlyAfterThem()
    {
        // #547's first invoice covered January and February: its next rent is March, so January is billed without it.
        var advance = C(547) with { NextPeriodStart = new DateTime(2027, 3, 1), NextPeriodEnd = new DateTime(2027, 3, 31) };
        var d = Decide(546, C(546), advance);
        Assert.False(d.IsCombined);
        Assert.Equal("Booking #547's next rent is for March 2027, not January 2027.", ReasonFor(d, 547));
    }

    [Fact]
    public void DifferentCycle_Separate() =>
        Assert.Equal("Booking #547 is billed every 3 months, and booking #546 every month.",
            ReasonFor(Decide(546, C(546), C(547) with { BillingCycleMonths = 3 }), 547));

    [Theory]
    [InlineData(true, 2)]     // #547 sends a WHT invoice, #546 does not
    [InlineData(false, 2)]    // neither sends one, but WN_Invoices_Insert still reads the tax id
    public void DifferentWithholdingTax_Separate(bool sends, int taxId) =>
        Assert.Equal("Booking #547 has a different withholding tax setting from booking #546.",
            ReasonFor(Decide(546, C(546), C(547) with { SendsWhtInvoice = sends, WhtTaxId = taxId }), 547));

    [Fact]
    public void SameWithholdingTax_Combines()
    {
        var w = (CombineCandidate c) => c with { SendsWhtInvoice = true, WhtTaxId = 2 };
        Assert.True(Decide(546, w(C(546)), w(C(547))).IsCombined);
    }

    [Fact]
    public void DifferentReceivable_Separate() =>
        Assert.Equal("Booking #547 posts to a different receivable account from booking #546.",
            ReasonFor(Decide(546, C(546), C(547) with { ReceivableAccountId = 2860 }), 547));

    [Fact]
    public void NoReceivable_Separate() =>
        Assert.Equal("Booking #547 has no receivable account.", ReasonFor(Decide(546, C(546), C(547) with { ReceivableAccountId = null }), 547));

    // ---------- The booking due for billing cannot combine ----------

    [Fact]
    public void DueBookingWithoutRentSchedule_EveryOtherBookingGetsItsReason()
    {
        var d = Decide(546, C(546) with { HasRentSchedule = false }, C(547), C(548));
        Assert.False(d.IsCombined);
        Assert.Null(d.PeriodMonth);
        Assert.All(d.LeftOut, x => Assert.Equal("Booking #546 has no rent schedule.", x.Reason));
        Assert.Equal(2, d.LeftOut.Count);
    }

    [Fact]
    public void DueBookingMissingFromCandidates_Throws() =>
        Assert.Throws<ArgumentException>(() => Decide(999, C(546)));

    // ---------- SAC400, 15 December 2026 (CMB_00 output) ----------

    private static readonly DateTime Sac400Day = new(2026, 12, 15);

    /// <summary>Every booking of CMB_00's four groups on SAC400 on 2026-12-15, as the repository would read them.</summary>
    private static List<CombineCandidate> Sac400()
    {
        CombineCandidate R(int id, string code, int loc, byte st, string end, int cyc, bool sw, int? wid, bool sch, bool first,
            string? from = null, string? to = null, int rec = 2958) => new()
        {
            BookingId = id, CustomerCode = code, LocationId = loc, StatusId = st, EndOn = DateTime.Parse(end), BillingCycleMonths = cyc,
            SendsWhtInvoice = sw, WhtTaxId = wid, HasRentSchedule = sch, FirstInvoiceMade = first,
            NextPeriodStart = from == null ? null : DateTime.Parse(from), NextPeriodEnd = to == null ? null : DateTime.Parse(to),
            ReceivableAccountId = rec
        };
        const string A = "WN00003", B = "WN00018", K = "WN00089";
        return new()
        {
            R(546, A, 1, 33, "2027-10-08", 1, false, null, false, true), R(547, A, 1, 33, "2027-10-08", 1, true, 2, false, true),
            R(548, A, 1, 33, "2027-10-08", 1, true, 2, false, true),     R(550, A, 1, 33, "2027-10-08", 3, false, null, false, true),
            R(552, A, 1, 33, "2027-10-09", 3, false, null, false, true), R(553, A, 1, 33, "2027-10-09", 3, false, null, false, true),
            R(558, A, 1, 33, "2027-10-12", 3, false, null, false, true), R(554, A, 1, 33, "2027-10-15", 1, false, null, false, true),
            R(559, A, 1, 33, "2027-10-15", 3, false, null, false, false), R(562, A, 1, 5, "2027-10-16", 3, false, null, false, true),
            R(563, A, 1, 5, "2027-10-16", 3, false, null, false, false), R(565, A, 1, 5, "2027-10-20", 3, false, null, false, true),
            R(566, A, 1, 33, "2027-10-20", 3, false, null, false, true), R(567, A, 1, 33, "2027-10-20", 3, false, null, false, true),
            R(564, A, 1, 33, "2027-10-30", 3, false, null, false, true), R(538, A, 1, 5, "2027-11-01", 3, false, null, false, true),
            R(539, A, 1, 5, "2027-11-01", 3, true, 15, false, true),     R(541, A, 1, 5, "2027-11-01", 3, true, 4, false, true),
            R(542, A, 1, 33, "2027-11-01", 3, true, 16, false, true),    R(543, A, 1, 5, "2027-11-01", 3, false, null, false, false),
            R(549, A, 1, 33, "2027-11-01", 3, true, 2, false, true),
            R(592, A, 1, 33, "2027-11-20", 3, false, null, true, true, "2027-03-01", "2027-03-31"),
            R(598, A, 1, 5, "2027-12-14", 3, false, null, true, true, "2027-04-01", "2027-04-30"),
            R(569, A, 2, 5, "2027-11-01", 3, false, null, false, true, rec: 2829),
            R(568, A, 2, 33, "2027-10-21", 3, false, null, false, true, rec: 2779),
            R(551, B, 1, 33, "2027-10-08", 3, true, 1, false, true),     R(557, B, 1, 33, "2027-11-05", 3, true, 1, false, true),
            R(594, B, 1, 33, "2027-12-01", 3, true, 1, true, true, "2027-03-01", "2027-03-31"),
            R(595, B, 1, 5, "2027-12-05", 3, false, null, true, false, "2026-12-06", "2026-12-31"),
            R(561, K, 1, 33, "2027-10-15", 3, false, null, false, true), R(560, K, 1, 33, "2027-11-01", 3, false, null, false, true),
        };
    }

    private static CombineDecision Sac400Decide(List<CombineCandidate> all, int anchor)
    {
        string code = all.Single(c => c.BookingId == anchor).CustomerCode!;
        return CombinedInvoiceRules.Decide(anchor, all.Where(c => c.CustomerCode == code).ToList(), On, Sac400Day);
    }

    [Fact]
    public void Sac400_NoGroupCombinesToday_AsCmb00Found()
    {
        var all = Sac400();
        Assert.Equal(31, all.Count);
        Assert.All(all, c => Assert.False(Sac400Decide(all, c.BookingId).IsCombined));
    }

    [Fact]
    public void Sac400_Reasons()
    {
        var all = Sac400();
        var d592 = Sac400Decide(all, 592);
        Assert.Equal("Booking #598's next rent is for April 2027, not March 2027.", ReasonFor(d592, 598));
        Assert.Equal("Booking #546 has no rent schedule.", ReasonFor(d592, 546));
        Assert.Equal("Booking #569 is at a different location.", ReasonFor(d592, 569));

        var d594 = Sac400Decide(all, 594);
        Assert.Equal("Booking #595 has not had its first invoice yet.", ReasonFor(d594, 595));
        Assert.Equal("Booking #551 has no rent schedule.", ReasonFor(d594, 551));

        var d568 = Sac400Decide(all, 568);   // no rent schedule: billed on its own, and says why
        Assert.Null(d568.PeriodMonth);
        Assert.All(d568.LeftOut, x => Assert.Equal("Booking #568 has no rent schedule.", x.Reason));
    }

    [Fact]
    public void Sac400_WhenTheMonthsMeet_592And598Combine()
    {
        var all = Sac400();
        int i = all.FindIndex(c => c.BookingId == 598);
        all[i] = all[i] with { NextPeriodStart = new DateTime(2027, 3, 1), NextPeriodEnd = new DateTime(2027, 3, 31) };
        var d = Sac400Decide(all, 598);
        Assert.Equal(new[] { 592, 598 }, d.BookingIds);
        Assert.Equal(592, d.HeaderBookingId);
        Assert.Equal(new DateTime(2027, 3, 1), d.PeriodMonth);
    }
}
