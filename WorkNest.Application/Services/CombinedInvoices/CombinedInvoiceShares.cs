using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>One booking's part of a combined invoice: the figures written to its WN_InvoiceBookings row (script CMB_01).</summary>
    public sealed record CombinedShare
    {
        public int BookingId { get; init; }
        public int SortOrder { get; init; }
        public DateTime PeriodStart { get; init; }
        public DateTime PeriodEnd { get; init; }
        /// <summary>Rent before the discount, including the service charge part (the invoice's SubTotal for this booking).</summary>
        public decimal Rent { get; init; }
        public decimal Discount { get; init; }
        public decimal OfferDiscount { get; init; }
        public decimal ServiceCharge { get; init; }
        public decimal RoomRentExclTax { get; init; }
        public decimal Tax { get; init; }
        public decimal TransferCredit { get; init; }
        /// <summary>This booking's part of the invoice total; the shares add up to the header.</summary>
        public decimal Total { get; init; }
    }

    /// <summary>The header figures of a combined invoice: the sums of its shares.</summary>
    public sealed record CombinedTotals(decimal Rent, decimal Discount, decimal OfferDiscount, decimal ServiceCharge, decimal RoomRentExclTax,
        decimal Tax, decimal TransferCredit, decimal GrandTotal);

    /// <summary>
    /// The money side of a combined invoice (Tasks/combined_invoice_build_plan.md 2.5), pure and static: each booking's share from its
    /// rent-schedule figures, the header sums, and the withholding-tax gross-up of the shares.
    /// </summary>
    public static class CombinedInvoiceShares
    {
        /// <summary>A share can be at most this far from the header after rounding; more means something else changed the header.</summary>
        public const decimal MaxRoundingDifference = 1.00m;

        private static decimal Round2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        /// <summary>
        /// A booking's share, as the single-booking path would bill these figures (net of withholding tax, the transfer credit already taken off).
        /// A combined invoice carries no deposit, so the figures must have none.
        /// </summary>
        public static CombinedShare FromFigures(int bookingId, int sortOrder, ScheduleInvoiceFigures f)
        {
            ArgumentNullException.ThrowIfNull(f);
            if (f.Deposit != 0m) throw new ArgumentException($"Booking {bookingId}'s month carries a deposit; a combined invoice never does.", nameof(f));
            return new CombinedShare
            {
                BookingId = bookingId,
                SortOrder = sortOrder,
                PeriodStart = f.PeriodStart.Date,
                PeriodEnd = f.PeriodEnd.Date,
                Rent = f.Rent,
                Discount = f.Discount,
                OfferDiscount = f.OfferDiscount,
                ServiceCharge = f.ServiceCharge,
                RoomRentExclTax = f.RoomRentExclTax,
                Tax = f.Tax,
                TransferCredit = f.TransferCredit,
                Total = f.GrandTotal
            };
        }

        /// <summary>
        /// A one-time discount of this share's booking (plan step 4.6), as WN_Invoices_Insert step 13.0 takes one off an invoice: room rent and
        /// total down, discount up, rent (before any discount), service charge and tax unchanged. The amount is at most the room rent.
        /// </summary>
        public static CombinedShare ApplyOneTimeDiscount(CombinedShare share, decimal amount)
        {
            ArgumentNullException.ThrowIfNull(share);
            if (amount < 0m) throw new ArgumentOutOfRangeException(nameof(amount), "A one-time discount cannot be negative.");
            if (amount > share.RoomRentExclTax)
                throw new ArgumentOutOfRangeException(nameof(amount), $"A one-time discount of {amount:N2} is more than booking {share.BookingId}'s room rent of {share.RoomRentExclTax:N2}.");
            if (amount == 0m) return share;
            return share with { Discount = share.Discount + amount, RoomRentExclTax = share.RoomRentExclTax - amount, Total = share.Total - amount };
        }

        public static CombinedTotals Sum(IReadOnlyCollection<CombinedShare> shares)
        {
            ArgumentNullException.ThrowIfNull(shares);
            return new CombinedTotals(
                Round2(shares.Sum(s => s.Rent)), Round2(shares.Sum(s => s.Discount)), Round2(shares.Sum(s => s.OfferDiscount)),
                Round2(shares.Sum(s => s.ServiceCharge)), Round2(shares.Sum(s => s.RoomRentExclTax)), Round2(shares.Sum(s => s.Tax)),
                Round2(shares.Sum(s => s.TransferCredit)), Round2(shares.Sum(s => s.Total)));
        }

        /// <summary>
        /// A withholding-tax invoice: each share grossed up exactly as WN_Invoices_Insert step 13.0b grosses up the header
        /// (rent line = ROUND((room rent + service) / (1 - rate/100), 2) - service; total = rent line + service + tax; SubTotal = rent line +
        /// service + discount). The header is grossed up once from the sums, so the shares can differ from it by a few paisa of rounding:
        /// that difference goes to the first share's rent, as WN_Invoices_Insert step 11 puts a rounding difference on the rent.
        /// <paramref name="headerGrandTotal"/> is the header's grossed-up total. Throws when the difference is over <see cref="MaxRoundingDifference"/>.
        /// </summary>
        public static IReadOnlyList<CombinedShare> GrossUpForWithholdingTax(IReadOnlyList<CombinedShare> shares, decimal whtRatePercent, decimal headerGrandTotal)
        {
            ArgumentNullException.ThrowIfNull(shares);
            if (shares.Count == 0) throw new ArgumentException("No shares.", nameof(shares));
            if (whtRatePercent <= 0m || whtRatePercent >= 100m) throw new ArgumentOutOfRangeException(nameof(whtRatePercent), "The withholding tax rate must be above 0 and below 100.");
            decimal divisor = 1m - whtRatePercent / 100m;
            var grossed = shares.Select(s =>
            {
                decimal net = s.RoomRentExclTax + s.ServiceCharge;
                decimal room = Round2(net / divisor) - s.ServiceCharge;
                return s with { RoomRentExclTax = room, Rent = room + s.ServiceCharge + s.Discount, Total = room + s.ServiceCharge + s.Tax };
            }).ToList();
            return SettleRounding(grossed, headerGrandTotal);
        }

        /// <summary>
        /// Puts the difference between <paramref name="headerGrandTotal"/> and the shares' total on the first share's rent (room rent, rent and
        /// total together), so the shares add up to the header exactly. Throws when it is over <see cref="MaxRoundingDifference"/>.
        /// </summary>
        public static IReadOnlyList<CombinedShare> SettleRounding(IReadOnlyList<CombinedShare> shares, decimal headerGrandTotal)
        {
            ArgumentNullException.ThrowIfNull(shares);
            if (shares.Count == 0) throw new ArgumentException("No shares.", nameof(shares));
            decimal diff = Round2(headerGrandTotal) - Round2(shares.Sum(s => s.Total));
            if (diff == 0m) return shares.ToList();
            if (Math.Abs(diff) > MaxRoundingDifference)
                throw new InvalidOperationException($"The bookings' shares add up to {shares.Sum(s => s.Total):N2} but the invoice total is {headerGrandTotal:N2}.");
            var list = shares.ToList();
            var first = list[0];
            list[0] = first with { RoomRentExclTax = first.RoomRentExclTax + diff, Rent = first.Rent + diff, Total = first.Total + diff };
            return list;
        }
    }
}
