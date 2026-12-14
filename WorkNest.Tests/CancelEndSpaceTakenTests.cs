using Moq;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingEnds;
using Xunit;

namespace WorkNest.Tests
{
    /// <summary>Cancelling an end is refused when the space was booked again meanwhile, before any invoice, deposit request or date changes.</summary>
    public class CancelEndSpaceTakenTests
    {
        private static readonly DateTime Today = new(2027, 1, 10);
        private static readonly DateTime EndDate = new(2027, 1, 31);

        private static IBusinessClock Clock() => Mock.Of<IBusinessClock>(c => c.Today == Today && c.Now == Today);

        private static (BookingEndService Svc, Mock<IBookingEndRepository> Repo) Booking(string? taken, DateTime? endOn = null)
        {
            var repo = new Mock<IBookingEndRepository>();
            repo.Setup(r => r.GetOpenEndAsync(1, default)).ReturnsAsync(new BookingEndRecord(7, 1, EndDate, "Scheduled", Today.AddDays(-5), 3));
            repo.Setup(r => r.GetTargetAsync(1, default)).ReturnsAsync(new BookingEndTarget { BookingId = 1, StatusId = 2, EndOn = endOn ?? EndDate });
            repo.Setup(r => r.GetTakenSpaceAsync(7, default)).ReturnsAsync(taken);
            return (new BookingEndService(repo.Object, Mock.Of<IHikEnrollmentService>(), Mock.Of<IRentScheduleBookingRepository>(), Mock.Of<IRecurringInvoicer>(),
                Mock.Of<IDbRepository>(), Clock()), repo);
        }

        private static (BookingRoomEndService Svc, Mock<IBookingRoomEndRepository> RoomEnds, Mock<IBookingEndRepository> Ends) Room(string? taken)
        {
            var roomEnds = new Mock<IBookingRoomEndRepository>();
            roomEnds.Setup(r => r.IsSetUpAsync(default)).ReturnsAsync(true);
            roomEnds.Setup(r => r.GetEndAsync(9, default)).ReturnsAsync(new BookingRoomEndRecord(9, 1, 20, EndDate, "Scheduled", Today.AddDays(-5), "Keep", 0m, null));
            roomEnds.Setup(r => r.GetInvoicesAsync(1, default)).ReturnsAsync(Array.Empty<RoomEndInvoice>());
            roomEnds.Setup(r => r.GetTakenRoomAsync(9, default)).ReturnsAsync(taken);
            var rooms = new Mock<IBookingRoomsRepository>();
            rooms.Setup(r => r.IsSetUpAsync(default)).ReturnsAsync(true);
            var ends = new Mock<IBookingEndRepository>();
            return (new BookingRoomEndService(roomEnds.Object, rooms.Object, ends.Object, Mock.Of<IHikEnrollmentService>(), Mock.Of<IRecurringInvoicer>(),
                Mock.Of<ISecurityDepositAdjustmentRepository>(), Clock()), roomEnds, ends);
        }

        [Fact]
        public async Task Booking_end_is_not_cancelled_when_the_space_was_taken()
        {
            var (svc, repo) = Booking("Office 12");
            var ex = await Assert.ThrowsAsync<BookingEndException>(() => svc.CancelAsync(1, 3));
            Assert.Equal(BookingEndService.SpaceTakenMessage("Office 12"), ex.Message);
            repo.Verify(r => r.GetInvoiceResultAsync(It.IsAny<int>(), default), Times.Never);
            repo.Verify(r => r.UndoStopAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>(), default), Times.Never);
        }

        [Fact]
        public async Task Booking_end_is_cancelled_when_the_space_is_free()
        {
            var (svc, repo) = Booking(null);
            await svc.CancelAsync(1, 3);
            repo.Verify(r => r.UndoStopAsync(7, 3, true, default), Times.Once);
        }

        [Fact]
        public async Task Booking_end_whose_date_was_changed_since_gives_nothing_back_so_it_is_not_checked()
        {
            var (svc, repo) = Booking("Office 12", endOn: EndDate.AddMonths(1));
            await svc.CancelAsync(1, 3);
            repo.Verify(r => r.UndoStopAsync(7, 3, false, default), Times.Once);
        }

        [Fact]
        public async Task Room_end_is_not_cancelled_when_the_room_was_taken()
        {
            var (svc, roomEnds, ends) = Room("Office 12");
            var ex = await Assert.ThrowsAsync<BookingEndException>(() => svc.CancelAsync(1, 9, 3, null));
            Assert.Equal(BookingEndService.SpaceTakenMessage("Office 12"), ex.Message);
            roomEnds.Verify(r => r.UndoRoomStopAsync(It.IsAny<int>(), It.IsAny<int?>(), default), Times.Never);
            ends.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task Room_end_is_cancelled_when_the_room_is_free()
        {
            var (svc, roomEnds, _) = Room(null);
            await svc.CancelAsync(1, 9, 3, null);
            roomEnds.Verify(r => r.UndoRoomStopAsync(9, 3, default), Times.Once);
        }
    }
}
