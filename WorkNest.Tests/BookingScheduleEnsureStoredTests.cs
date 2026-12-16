using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using Xunit;

namespace WorkNest.Tests;

/// <summary>
/// "Create Booking" stores the booking's rent schedule (BookingScheduleService.EnsureStoredAsync): the projected table, unchanged, so the
/// booking bills from it and can be on a combined invoice. Nothing is stored when the booking has a schedule, is a meeting room, or has no dates.
/// </summary>
public class BookingScheduleEnsureStoredTests
{
    private static BookingBillingInfo Office(int id = 837) => new()
    {
        BookingId = id, StartOn = new DateTime(2026, 12, 1), EndOn = new DateTime(2027, 11, 30), MonthlyRent = 245000m, Seats = 7,
        SupportRate = 2000m, TaxPercent = 16m, BillingPeriodMonths = 1, SecurityDepositRequired = 490000m,
        SpaceName = "Office 334", SpaceTypeName = "Private Office", CategoryCode = "PrivateOffice"
    };

    private static Mock<IRentScheduleBookingRepository> Repo(BookingBillingInfo? info, IReadOnlyList<BookingScheduleRow>? stored = null)
    {
        var repo = new Mock<IRentScheduleBookingRepository>();
        repo.Setup(r => r.IsSetUpAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        repo.Setup(r => r.GetBillingInfoAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(info);
        repo.Setup(r => r.GetRowsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(stored ?? Array.Empty<BookingScheduleRow>());
        repo.Setup(r => r.EnsureBookingScheduleFromQuotationAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        repo.Setup(r => r.GetInvoicedPeriodsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<InvoicedPeriod>());
        return repo;
    }

    private static void NothingSaved(Mock<IRentScheduleBookingRepository> repo) =>
        repo.Verify(r => r.SaveRowsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<BookingScheduleRow>>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task A_booking_without_a_schedule_gets_its_projected_table_stored()
    {
        var repo = Repo(Office());
        IReadOnlyList<BookingScheduleRow>? saved = null;
        repo.Setup(r => r.SaveRowsAsync(837, It.IsAny<IReadOnlyList<BookingScheduleRow>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyList<BookingScheduleRow>, CancellationToken>((_, rows, _) => saved = rows).Returns(Task.CompletedTask);

        int n = await new BookingScheduleService(repo.Object).EnsureStoredAsync(837);

        Assert.Equal(12, n);
        Assert.NotNull(saved);
        Assert.Equal(12, saved!.Count);
        Assert.Equal(new DateTime(2026, 12, 1), saved.Min(r => r.PeriodStart));
        Assert.Equal(new DateTime(2027, 11, 30), saved.Max(r => r.PeriodEnd));
        Assert.Equal(490000m, saved.Sum(r => r.SecurityDeposit));   // the deposit once, on the first row
    }

    [Fact]
    public async Task A_booking_that_has_a_schedule_is_left_alone()
    {
        var repo = Repo(Office(), stored: new[] { new BookingScheduleRow { RowNo = 1, PeriodStart = new DateTime(2026, 12, 1), PeriodEnd = new DateTime(2026, 12, 31) } });
        Assert.Equal(0, await new BookingScheduleService(repo.Object).EnsureStoredAsync(837));
        NothingSaved(repo);
    }

    [Fact]
    public async Task A_meeting_room_has_no_schedule()
    {
        var info = Office();
        info.SpaceTypeName = "Meeting Room"; info.CategoryCode = "MeetingRoom";
        var repo = Repo(info);
        Assert.Equal(0, await new BookingScheduleService(repo.Object).EnsureStoredAsync(837));
        NothingSaved(repo);
    }

    [Fact]
    public async Task A_booking_without_dates_or_before_the_scripts_stores_nothing()
    {
        var noDates = Office(); noDates.EndOn = null;
        var repo = Repo(noDates);
        Assert.Equal(0, await new BookingScheduleService(repo.Object).EnsureStoredAsync(837));
        NothingSaved(repo);

        var notSetUp = Repo(Office());
        notSetUp.Setup(r => r.IsSetUpAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Assert.Equal(0, await new BookingScheduleService(notSetUp.Object).EnsureStoredAsync(837));
        NothingSaved(notSetUp);
    }
}
