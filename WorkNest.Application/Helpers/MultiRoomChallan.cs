using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// The booking confirmation (challan) with the figures of the first invoice (the booking's rent table), so both documents ask for the same
    /// amount; pure. On a several-room booking every room is named and has its own rent line.
    /// </summary>
    public static class MultiRoomChallan
    {
        /// <summary>Before the figures are worked out: the names and seats of all the rooms instead of the first room's.</summary>
        public static void PutRooms(ChallanResponseDto c, BookingRoomsInfo info)
        {
            if (info.Rooms.Count == 0) return;
            c.Rooms = info.Rooms.ToList();
            c.DiscountMode = info.DiscountMode;
            c.DiscountPercent = info.DiscountPercent;
            c.SpaceName = MultiRoomBooking.RoomsLabel(info);
            c.SpaceCode = string.Join(", ", info.Rooms.Select(r => r.SpaceCode ?? r.SpaceName ?? "Room"));
            c.SpaceNumber = c.SpaceCode;
            c.SpaceCapacity = Math.Max(1, info.Rooms.Sum(r => r.Seats));
        }

        /// <summary>The first billing period's lines and amounts, as on the first invoice.</summary>
        public static void PutFigures(ChallanResponseDto c, ScheduleInvoiceSource src)
        {
            if ((src.Rooms == null) != (c.Rooms == null)) return;   // only one of the two reads knew the rooms
            var f = src.Figures;
            if (src.Rooms == null)
                ChallanCalculationService.PutItemLines(c, PeriodLabel(src.Rows), f.Rent, f.Discount, f.Deposit);
            else
                c.Details = RoomLines(c.Rooms!, src.Rooms, f.Deposit);

            c.FirstCycleRent = c.CurrentCycleAmount = c.SubtotalAmount = f.Rent;
            c.DiscountAmount = f.Discount;
            c.SupportChargeAmount = f.ServiceCharge;
            c.TaxAmount = c.TaxAmountOnAdvanceRent = f.Tax;
            if (f.Tax > 0m && f.ServiceCharge > 0m) c.AppliedTaxPercentage = Math.Round(f.Tax * 100m / f.ServiceCharge, 1);   // the rate these rows were made with, not a later one
            c.SecurityDeposit = f.Deposit;
            c.TotalPayable = f.GrandTotal;

            PutField(c, "advanceRent", "Advance Rent", f.Rent);
            PutField(c, "securityDeposit", "Security Deposit (Refundable)", f.Deposit);
            PutField(c, "tax", "Provincial Sales Tax", f.Tax);
            PutField(c, "offerDiscount", "Offer", f.OfferDiscount);
            PutField(c, "discount", "Discount", f.Discount - f.OfferDiscount);
            PutField(c, "totalAmount", "TOTAL INITIAL AMOUNT PAYABLE", f.GrandTotal);
        }

        /// <summary>"20 days + 2 Months": what the rows bill (fewer than the billing period when the booking ends inside it).</summary>
        private static string PeriodLabel(IReadOnlyList<BookingScheduleRow> rows)
        {
            int months = rows.Count(r => r.MonthFraction >= 1m);
            int days = (int)Math.Round(rows.Where(r => r.MonthFraction < 1m).Sum(r => r.MonthFraction) * InvoiceCalculationEngine.ProrationDaysPerMonth, MidpointRounding.AwayFromZero);
            var parts = new List<string>();
            if (days > 0) parts.Add($"{days} day{(days > 1 ? "s" : "")}");
            if (months > 0) parts.Add($"{months} Month{(months > 1 ? "s" : "")}");
            return string.Join(" + ", parts);
        }

        private static List<ChallanLineDto> RoomLines(List<BookingRoomDto> rooms, MultiRoomInvoice invoice, decimal deposit)
        {
            var codes = rooms.ToDictionary(r => r.BookingDetailId, r => r.SpaceCode ?? r.SpaceName);
            var lines = new List<ChallanLineDto>();
            foreach (var l in invoice.AllLines)
                lines.Add(new ChallanLineDto
                {
                    LineId = lines.Count + 1, ChargeTypeCode = "RENT", ChargeTypeLabel = "Rent", Description = l.Description, Quantity = l.Quantity,
                    UnitPrice = l.UnitPrice, DiscountAmount = l.DiscountAmount, LineTotal = l.UnitPrice * l.Quantity - l.DiscountAmount,
                    SpaceCode = l.BookingDetailId is int id && codes.TryGetValue(id, out var code) ? code : null
                });
            if (deposit > 0m)
                lines.Add(new ChallanLineDto
                {
                    LineId = lines.Count + 1, ChargeTypeCode = "DEPOSIT", ChargeTypeLabel = "Security Deposit", Description = "Security Deposit (Refundable)",
                    Quantity = 1m, UnitPrice = deposit, LineTotal = deposit
                });
            return lines;
        }

        /// <summary>Sets a printed amount: 0 removes its row, a missing row goes above the total.</summary>
        private static void PutField(ChallanResponseDto c, string key, string label, decimal amount)
        {
            string value = string.Create(CultureInfo.InvariantCulture, $"PKR {amount:N0}");
            var field = c.Fields.FirstOrDefault(x => x.Key == key);
            if (amount <= 0m && key != "totalAmount") { if (field != null) c.Fields.Remove(field); return; }
            if (field != null) { field.Value = value; return; }
            int total = c.Fields.FindIndex(x => x.Key == "totalAmount");
            c.Fields.Insert(total < 0 ? c.Fields.Count : total, new ChallanFieldDto { Key = key, Label = label, Value = value });
        }
    }
}
