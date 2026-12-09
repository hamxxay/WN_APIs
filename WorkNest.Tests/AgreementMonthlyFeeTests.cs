using System;
using System.Linq;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Helpers;
using Xunit;

namespace WorkNest.Tests
{
    /// <summary>WN_Agreements.FeeAmount for a table quotation is one normal month (not the whole term): RentSchedule.MonthlyFeeOf.</summary>
    public class AgreementMonthlyFeeTests
    {
        private static RentScheduleDto Table(DateTime start, DateTime end, decimal deposit = 0m)
        {
            var periods = RentSchedule.BuildPeriods(start, end);
            var inputs = new RentSchedule.Inputs(PerSeatPrice: 100_000m, Seats: 2, SupportRate: 2_000m, TaxPercent: 16m);
            return RentSchedule.Compute(periods, inputs, RentSchedule.DefaultRows(periods, "Percentage", 0m, deposit), deposit);
        }

        [Fact]
        public void Short_first_month_and_deposit_are_skipped()
        {
            // 10 Dec 2026 .. 9 Dec 2027: row 1 is the short 11-31 Dec with the deposit; Jan 2027 is the first full month.
            var t = Table(new DateTime(2026, 12, 10), new DateTime(2027, 12, 9), deposit: 400_000m);
            Assert.True(t.Rows[0].IsShort);
            // 200,000 rent (service charge included) + 16% PST on the 4,000 service charge
            Assert.Equal(200_640m, RentSchedule.MonthlyFeeOf(t));
            Assert.True(RentSchedule.MonthlyFeeOf(t) < t.Totals.Total - t.Totals.SecurityDeposit);   // not the whole term
        }

        [Fact]
        public void A_month_with_an_offer_is_skipped_when_a_normal_month_exists()
        {
            var t = Table(new DateTime(2027, 1, 1), new DateTime(2027, 6, 30));
            var first = t.Rows[0];
            first.OfferDiscount = 50_000m;
            first.RentAfterDiscount -= 50_000m;
            Assert.Equal(200_640m, RentSchedule.MonthlyFeeOf(t));
        }

        [Fact]
        public void Only_a_short_month_uses_it()
        {
            var t = Table(new DateTime(2027, 1, 10), new DateTime(2027, 1, 25));
            Assert.Single(t.Rows);
            Assert.Equal(t.Rows[0].RentAfterDiscount + t.Rows[0].Tax, RentSchedule.MonthlyFeeOf(t));
        }

        [Fact]
        public void No_table_is_zero() => Assert.Equal(0m, RentSchedule.MonthlyFeeOf(null));
    }
}
