using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingCustomerChanges;
using WorkNest.Application.Services.Transfers;
using Xunit;

namespace WorkNest.Tests;

public class BookingCustomerChangeTests
{
    private static TransferCaller Super() => new(1, true, false, false, false, null);
    private static TransferCaller Manager(params int[] locs) => new(2, false, false, true, false, locs);
    private static TransferCaller Exec(params int[] locs) => new(3, false, false, false, true, locs);
    private static TransferCaller Admin() => new(4, false, true, false, false, null);

    private static CustomerChangePreview OkPreview(string mode, int location = 7) => new()
    {
        BookingId = 10, NewCustomerId = 20, Mode = mode, LocationId = location, OldCustomerId = 5,
        EffectiveDate = mode == CustomerChangeModes.NewCustomer ? new DateTime(2027, 1, 1) : null
    };

    private static CustomerChangeSubmitRequest Req(string mode) => new() { BookingId = 10, NewCustomerId = 20, Mode = mode, Reason = "Company takeover" };

    [Fact]
    public void Access_RolesFollowTransfers_ButAdminHasNoPart()
    {
        Assert.True(CustomerChangeAccess.CanUse(Super()));
        Assert.True(CustomerChangeAccess.CanUse(Manager()));
        Assert.True(CustomerChangeAccess.CanUse(Exec()));
        Assert.False(CustomerChangeAccess.CanUse(Admin()));

        Assert.True(CustomerChangeAccess.NeedsApproval(Exec()));
        Assert.False(CustomerChangeAccess.NeedsApproval(Super()));
        Assert.False(CustomerChangeAccess.NeedsApproval(Manager()));

        Assert.True(CustomerChangeAccess.CanDecide(Manager()));
        Assert.True(CustomerChangeAccess.CanDecide(Super()));
        Assert.False(CustomerChangeAccess.CanDecide(Exec()));
    }

    [Fact]
    public async Task SalesExecutive_Submit_CreatesPendingRequest_AndAppliesNothing()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.PreviewAsync(10, 20, CustomerChangeModes.NewCustomer)).ReturnsAsync(OkPreview(CustomerChangeModes.NewCustomer));
        repo.Setup(r => r.CreateRequestAsync(10, 20, CustomerChangeModes.NewCustomer, new DateTime(2027, 1, 1), "Company takeover", 5, 7, 3))
            .ReturnsAsync(99);
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.SubmitAsync(Exec(7), Req("newcustomer"), "exec@x.com");

        Assert.Equal(200, res.StatusCode);
        var data = Assert.IsType<CustomerChangeSubmitResult>(res.Body.Data);
        Assert.Equal("Pending", data.Status);
        Assert.Equal(99, data.ChangeId);
        repo.Verify(r => r.ApplyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public async Task SuperAdmin_HandOver_AppliesAndMovesDoorAccess()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.PreviewAsync(10, 20, CustomerChangeModes.NewCustomer)).ReturnsAsync(OkPreview(CustomerChangeModes.NewCustomer));
        repo.Setup(r => r.ApplyAsync(10, 20, CustomerChangeModes.NewCustomer, "Company takeover", 1, "sa@x.com", null, null))
            .ReturnsAsync(new CustomerChangeApplied { ChangeId = 5, BookingId = 10, NewBookingId = 11, EffectiveDate = new DateTime(2027, 1, 1) });
        var doors = new Mock<IHikSyncService>();
        doors.Setup(d => d.MoveBookingAccessAsync(10, 11)).ReturnsAsync(3);
        var svc = new BookingCustomerChangeService(repo.Object, doors.Object);

        var res = await svc.SubmitAsync(Super(), Req(CustomerChangeModes.NewCustomer), "sa@x.com");

        Assert.Equal(200, res.StatusCode);
        var data = Assert.IsType<CustomerChangeSubmitResult>(res.Body.Data);
        Assert.Equal("Applied", data.Status);
        Assert.Equal(3, data.Applied!.DoorAccessMoved);
        doors.Verify(d => d.MoveBookingAccessAsync(10, 11), Times.Once);
    }

    [Fact]
    public async Task Edit_DoesNotMoveDoorAccess()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.PreviewAsync(10, 20, CustomerChangeModes.Edit)).ReturnsAsync(OkPreview(CustomerChangeModes.Edit));
        repo.Setup(r => r.ApplyAsync(10, 20, CustomerChangeModes.Edit, It.IsAny<string?>(), 2, It.IsAny<string?>(), null, null))
            .ReturnsAsync(new CustomerChangeApplied { ChangeId = 6, BookingId = 10 });
        var doors = new Mock<IHikSyncService>();
        var svc = new BookingCustomerChangeService(repo.Object, doors.Object);

        var res = await svc.SubmitAsync(Manager(7), Req(CustomerChangeModes.Edit), null);

        Assert.Equal(200, res.StatusCode);
        doors.Verify(d => d.MoveBookingAccessAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task PreviewError_IsRefused()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        var p = OkPreview(CustomerChangeModes.Edit);
        p.Error = "The new customer has no login yet. Create their login on the Customers page first.";
        repo.Setup(r => r.PreviewAsync(10, 20, CustomerChangeModes.Edit)).ReturnsAsync(p);
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.SubmitAsync(Super(), Req(CustomerChangeModes.Edit), null);

        Assert.Equal(400, res.StatusCode);
        Assert.Equal(p.Error, res.Body.Message);
    }

    [Fact]
    public async Task BookingOfAnotherLocation_IsNotFound()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.PreviewAsync(10, 20, CustomerChangeModes.Edit)).ReturnsAsync(OkPreview(CustomerChangeModes.Edit, location: 9));
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.SubmitAsync(Exec(7), Req(CustomerChangeModes.Edit), null);

        Assert.Equal(404, res.StatusCode);
    }

    [Fact]
    public async Task Reason_IsRequired()
    {
        var svc = new BookingCustomerChangeService(new Mock<IBookingCustomerChangeRepository>().Object);
        var req = Req(CustomerChangeModes.Edit);
        req.Reason = "  ";

        var res = await svc.SubmitAsync(Super(), req, null);

        Assert.Equal(400, res.StatusCode);
    }

    [Fact]
    public async Task Approve_HandOver_PassesTheRequestedDate_SoAStaleRequestFails()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        var rec = new CustomerChangeRecord
        {
            Id = 99, BookingId = 10, NewCustomerId = 20, Mode = CustomerChangeModes.NewCustomer, Status = "Pending",
            LocationId = 7, RequestedById = 3, EffectiveDate = new DateTime(2027, 1, 1), Reason = "x"
        };
        repo.Setup(r => r.ListAsync(null, null, null, 99, null)).ReturnsAsync(new List<CustomerChangeRecord> { rec });
        repo.Setup(r => r.ApplyAsync(10, 20, CustomerChangeModes.NewCustomer, "x", 2, null, 99, new DateTime(2027, 1, 1)))
            .ThrowsAsync(new CustomerChangeRuleException("The booking was invoiced since this request"));
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.ApproveAsync(Manager(7), 99, null);

        Assert.Equal(400, res.StatusCode);
        Assert.StartsWith("The booking was invoiced since this request", res.Body.Message);
    }

    [Fact]
    public async Task SalesExecutive_CannotApprove()
    {
        var svc = new BookingCustomerChangeService(new Mock<IBookingCustomerChangeRepository>().Object);
        var res = await svc.ApproveAsync(Exec(7), 99, null);
        Assert.Equal(403, res.StatusCode);
    }

    [Fact]
    public async Task Decline_NeedsANote()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.ListAsync(null, null, null, 99, null)).ReturnsAsync(new List<CustomerChangeRecord>
        {
            new() { Id = 99, BookingId = 10, NewCustomerId = 20, Mode = "Edit", Status = "Pending", LocationId = 7, RequestedById = 3 }
        });
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.DeclineAsync(Manager(7), 99, "");

        Assert.Equal(400, res.StatusCode);
        repo.Verify(r => r.CloseRequestAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task NotInstalled_Says_RunTheScript()
    {
        var repo = new Mock<IBookingCustomerChangeRepository>();
        repo.Setup(r => r.PreviewAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>()))
            .ThrowsAsync(new CustomerChangeNotInstalledException(new Exception("Could not find stored procedure")));
        var svc = new BookingCustomerChangeService(repo.Object);

        var res = await svc.PreviewAsync(Super(), 10, 20, "Edit");

        Assert.Equal(503, res.StatusCode);
        Assert.Equal(CustomerChangeNotInstalledException.DbUpdateMessage, res.Body.Message);
    }
}
