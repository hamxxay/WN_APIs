using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdfSharpCore.Pdf.IO;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using Xunit;

namespace WorkNest.Tests
{
    public class QuotationPdfOnePageTests
    {
        private static byte[] Quotation(int rooms, string? remarks)
        {
            var start = new DateTime(2027, 1, 1);
            List<ScheduleRowDto> Rows(decimal rent, decimal? deposit) => Enumerable.Range(0, 12).Select(i => new ScheduleRowDto
            {
                RowNo = i + 1, MonthlyRent = rent, RentAfterDiscount = rent, RoomRent = rent, Total = rent, MonthFraction = 1m,
                SecurityDeposit = i == 0 ? deposit : null
            }).ToList();
            var q = new QuotationResponse
            {
                QuotationNumber = "WN-QT-TEST", CustomerName = "Test Customer", CustomerAddress = "Test address", SpaceName = "Office 301",
                SpaceTypeName = "Private Office", SpaceType = "PrivateRoom", LocationName = "I-8", CityName = "Islamabad",
                QuotationDate = start, ValidUntil = start.AddDays(14), StartDateTime = start, EndDateTime = start.AddYears(1).AddDays(-1),
                Capacity = 5 * rooms, PerSeatBasePrice = 35000m, MonthlyBasePrice = 175000m * rooms, MonthlyRent = 175000m * rooms,
                SubtotalAmount = 2100000m * rooms, SecurityDeposit = 350000m * rooms, SecurityDepositMonths = 2, BillingPeriodMonths = 1, Remarks = remarks,
                Details = new List<QuotationDetailDto>
                {
                    new() { FeeType = "RoomRent", Description = "Room rent", Quantity = 1, UnitPrice = 175000m * rooms, Amount = 175000m * rooms },
                    new() { FeeType = "SecurityDeposit", Description = "Security Deposit (2 Months) (Refundable)", Quantity = 2, UnitPrice = 175000m * rooms, Amount = 350000m * rooms }
                }
            };
            if (rooms > 1)
            {
                q.DiscountMode = "PerRoom";
                q.Schedule = new RentScheduleDto { Rows = Rows(175000m * rooms, 350000m * rooms) };
                q.Rooms = Enumerable.Range(1, rooms).Select(i => new QuotationRoomDto
                {
                    SortOrder = i, SpaceId = i, SpaceName = $"Office {300 + i}", Seats = 5, PerSeatPrice = 35000m, MonthlyPrice = 175000m,
                    Schedule = new RentScheduleDto { Rows = Rows(175000m, 350000m) }
                }).ToList();
            }
            var pdf = new PdfService().GenerateQuotationPdf(q);
            var dir = Environment.GetEnvironmentVariable("PDF_OUT");
            if (!string.IsNullOrEmpty(dir)) File.WriteAllBytes(Path.Combine(dir, $"t{rooms}.pdf"), pdf);
            return pdf;
        }

        private static int Pages(byte[] pdf)
        {
            using var ms = new MemoryStream(pdf);
            using var doc = PdfReader.Open(ms, PdfDocumentOpenMode.InformationOnly);
            return doc.PageCount;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Quotation_FitsOnePage(int rooms) => Assert.Equal(1, Pages(Quotation(rooms, "Test quotation remarks.")));

        [Fact]
        public void LongQuotation_StillPrints() => Assert.True(Pages(Quotation(30, "Long.")) >= 2);

        [Fact]
        public void BookingConfirmation_FitsOnePage()
        {
            var c = new ChallanResponseDto
            {
                ChallanNumber = "WN-TEST", CustomerName = "Test Customer", SpaceName = "Office 301", SpaceCode = "301", SpaceType = "PrivateRoom",
                StartOn = new DateTime(2027, 1, 1), EndOn = new DateTime(2027, 12, 31), BillingPeriodMonths = 1, CurrentCycleAmount = 175000m,
                SecurityDeposit = 350000m, TotalPayable = 525000m, SpaceCapacity = 5, ChallanNotes = "Test notes.",
                Details = Enumerable.Range(1, 6).Select(i => new ChallanLineDto { ChargeTypeCode = "RENT", ChargeTypeLabel = "Rent", Description = $"Room rent {i}", Quantity = 1, UnitPrice = 1000m, LineTotal = 1000m }).ToList()
            };
            Assert.Equal(1, Pages(new PdfService().GenerateBookingConfirmationPdf(c)));
        }
    }
}
