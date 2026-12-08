using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using Xunit;

namespace WorkNest.Tests;

/// <summary>
/// A person must not end up as two customers: a new customer that matches an existing one is refused until staff confirm
/// (CUS_04), and a staff booking goes to an existing customer with a customer code only, never to a login made on the spot.
/// </summary>
public class CustomerDuplicateGuardTests
{
    private static readonly Guid CustomerGuid = Guid.Parse("6f1a2b3c-0000-4000-8000-000000000076");

    private static Dictionary<string, object?> Customer(int id = 76, string? code = "WN00076", int? userId = 96,
        string? email = "zainraza20@gmail.com", bool isActive = true) => new()
    {
        ["Id"] = id, ["IdGUID"] = CustomerGuid, ["Code"] = code, ["FirstName"] = "Zain", ["LastName"] = "Raza Shah",
        ["FullName"] = "Zain Raza Shah", ["Company"] = "Triflux PVT LTD", ["Email"] = email,
        ["PhoneNumber"] = "+923001234567", ["UserId"] = userId, ["IsActive"] = isActive,
    };

    // ---- Create customer --------------------------------------------------------------------------------------------

    private static CustomerRequest NewCustomer(bool ignoreDuplicates = false) => new()
    {
        FirstName = "Zain", LastName = "Raza Shah", CustomerType = "Company", Company = "Triflux Pvt. Ltd.",
        Email = "zain@triflux.pk", PhoneNumber = "+923001234567", IgnorePossibleDuplicates = ignoreDuplicates,
    };

    private static (CustomerService Service, Mock<IDbRepository> Db) CustomerServiceWith(
        IReadOnlyList<IDictionary<string, object?>>? duplicates)
    {
        var db = new Mock<IDbRepository>();
        db.Setup(x => x.GetCustomerByEmailAsync(It.IsAny<string>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.FindPossibleDuplicateCustomersAsync(It.IsAny<CustomerDuplicateQuery>())).ReturnsAsync(duplicates);
        db.Setup(x => x.SyncUserAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(((int?)200, (string?)"pid"));
        db.Setup(x => x.CreateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new Dictionary<string, object?> { ["Id"] = 150 });
        var service = new CustomerService(db.Object, new Mock<IOrderStatusService>().Object, new Mock<IBusinessClock>().Object);
        return (service, db);
    }

    private static void VerifyNotCreated(Mock<IDbRepository> db)
    {
        db.Verify(x => x.SyncUserAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int?>(), It.IsAny<int?>()), Times.Never);
        db.Verify(x => x.CreateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task CreateCustomer_MatchingAnExistingCustomer_IsRefusedWithTheMatches()
    {
        var match = Customer();
        match["MatchedOn"] = "phone,company";
        var (service, db) = CustomerServiceWith(new List<IDictionary<string, object?>> { match });

        var result = await service.CreateCustomerAsync(NewCustomer(), "staff@worknest.test");

        Assert.False(result.IsSuccessful);
        Assert.Contains("WN00076", result.Message);
        Assert.Contains("same phone, company", result.Message);
        var data = Assert.IsType<PossibleDuplicateCustomers>(result.Data);
        Assert.Same(match, Assert.Single(data.PossibleDuplicates));
        VerifyNotCreated(db);
    }

    [Fact]
    public async Task CreateCustomer_ComparesPhoneNameAndCompany_ButNotTheCnicOfACompany()
    {
        var (service, db) = CustomerServiceWith(new List<IDictionary<string, object?>>());

        await service.CreateCustomerAsync(NewCustomer(), null);

        db.Verify(x => x.FindPossibleDuplicateCustomersAsync(It.Is<CustomerDuplicateQuery>(q =>
            q.Phone == "+923001234567" && q.FirstName == "Zain" && q.LastName == "Raza Shah"
            && q.Company == "Triflux Pvt. Ltd." && q.Cnic == null)), Times.Once);
    }

    [Fact]
    public async Task CreateCustomer_ConfirmedAsADifferentPerson_IsCreatedWithoutTheCheck()
    {
        var (service, db) = CustomerServiceWith(new List<IDictionary<string, object?>> { Customer() });

        var result = await service.CreateCustomerAsync(NewCustomer(ignoreDuplicates: true), null);

        Assert.True(result.IsSuccessful);
        db.Verify(x => x.FindPossibleDuplicateCustomersAsync(It.IsAny<CustomerDuplicateQuery>()), Times.Never);
    }

    [Fact]
    public async Task CreateCustomer_NoMatch_IsCreated()
    {
        var (service, _) = CustomerServiceWith(new List<IDictionary<string, object?>>());

        var result = await service.CreateCustomerAsync(NewCustomer(), null);

        Assert.True(result.IsSuccessful);
        Assert.DoesNotContain("CUS_04", result.Message);
    }

    [Fact]
    public async Task CreateCustomer_BeforeTheScriptHasRun_IsCreatedAndSaysItWasNotChecked()
    {
        var (service, _) = CustomerServiceWith(null);

        var result = await service.CreateCustomerAsync(NewCustomer(), null);

        Assert.True(result.IsSuccessful);
        Assert.Contains("CUS_04_customer_duplicate_check", result.Message);
    }

    // ---- Staff booking: whose booking is it --------------------------------------------------------------------------

    private static (BookingService Service, Mock<IDbRepository> Db) BookingServiceWith(Action<Mock<IDbRepository>> setup)
    {
        var db = new Mock<IDbRepository>();
        db.Setup(x => x.GetCustomerByGuidAsync(It.IsAny<string>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.GetCustomerByEmailAsync(It.IsAny<string>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.GetCustomerByUserIdAsync(It.IsAny<int>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.GetUserByEmailAsync(It.IsAny<string>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.GetUserByPublicIdAsync(It.IsAny<Guid>())).ReturnsAsync((IDictionary<string, object?>?)null);
        db.Setup(x => x.GetUserByIdAsync(It.IsAny<int>())).ReturnsAsync((IDictionary<string, object?>?)null);
        setup(db);
        var service = new BookingService(db.Object, new Mock<IEmailService>().Object, new Mock<IPdfService>().Object,
            new Mock<IOrderStatusService>().Object, new Mock<IBusinessClock>().Object);
        return (service, db);
    }

    private static void VerifyNoLoginCreated(Mock<IDbRepository> db) =>
        db.Verify(x => x.SyncUserAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int?>(), It.IsAny<int?>()), Times.Never);

    [Fact]
    public async Task Booking_EmailThatNoCustomerHas_IsRefused_AndNoLoginIsCreated()
    {
        var (service, db) = BookingServiceWith(_ => { });

        var (userId, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { CustomerEmail = "zain.other@gmail.com", CustomerName = "Zain Raza Shah" });

        Assert.Equal(0, userId);
        Assert.Contains("No customer has the email zain.other@gmail.com", error);
        VerifyNoLoginCreated(db);
    }

    [Fact]
    public async Task Booking_PickedCustomer_GoesToThatCustomersLogin()
    {
        var (service, db) = BookingServiceWith(db =>
            db.Setup(x => x.GetCustomerByGuidAsync(CustomerGuid.ToString())).ReturnsAsync(Customer()));

        var (userId, customer, error) = await service.ResolveAdminBookingCustomerAsync(new AdminBookingRequest
        {
            CustomerIdGuid = CustomerGuid.ToString(),
            UserId = 173,                               // whatever else the form sends, the picked customer decides
            CustomerEmail = "someone.else@gmail.com",
        });

        Assert.Null(error);
        Assert.Equal(96, userId);
        Assert.Equal("WN00076", customer!["Code"]);
        VerifyNoLoginCreated(db);
    }

    [Fact]
    public async Task Booking_OlderFormSendingTheCustomerGuidAsUserIdGuid_StillFindsTheCustomer()
    {
        var (service, _) = BookingServiceWith(db =>
            db.Setup(x => x.GetCustomerByGuidAsync(CustomerGuid.ToString())).ReturnsAsync(Customer()));

        var (userId, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { UserIdGuid = CustomerGuid.ToString() });

        Assert.Null(error);
        Assert.Equal(96, userId);
    }

    [Fact]
    public async Task Booking_CustomerWithoutLinkedLogin_UsesTheLoginWithTheirEmail()
    {
        var (service, db) = BookingServiceWith(db =>
        {
            db.Setup(x => x.GetCustomerByGuidAsync(CustomerGuid.ToString())).ReturnsAsync(Customer(userId: null));
            db.Setup(x => x.GetUserByEmailAsync("zainraza20@gmail.com"))
                .ReturnsAsync(new Dictionary<string, object?> { ["Id"] = 96 });
        });

        var (userId, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { CustomerIdGuid = CustomerGuid.ToString() });

        Assert.Null(error);
        Assert.Equal(96, userId);
        VerifyNoLoginCreated(db);
    }

    [Fact]
    public async Task Booking_LoginWithoutACustomerRecord_IsRefused()
    {
        // The case behind bookings 68-74: a login (user 173) that has no customer record, so no customer code.
        var (service, _) = BookingServiceWith(db =>
            db.Setup(x => x.GetUserByIdAsync(173))
                .ReturnsAsync(new Dictionary<string, object?> { ["Id"] = 173, ["Email"] = "zain.other@gmail.com" }));

        var (_, _, error) = await service.ResolveAdminBookingCustomerAsync(new AdminBookingRequest { UserId = 173 });

        Assert.Contains("no customer record with a customer code", error);
    }

    [Fact]
    public async Task Booking_LoginFoundByEmail_WithItsCustomerRecord_IsAccepted()
    {
        var (service, _) = BookingServiceWith(db =>
        {
            db.Setup(x => x.GetUserByEmailAsync("zainraza20@gmail.com"))
                .ReturnsAsync(new Dictionary<string, object?> { ["Id"] = 96 });
            db.Setup(x => x.GetCustomerByUserIdAsync(96)).ReturnsAsync(Customer());
        });

        var (userId, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { CustomerEmail = "zainraza20@gmail.com" });

        Assert.Null(error);
        Assert.Equal(96, userId);
    }

    [Fact]
    public async Task Booking_CustomerWithoutACode_IsRefused()
    {
        var (service, _) = BookingServiceWith(db =>
            db.Setup(x => x.GetCustomerByGuidAsync(CustomerGuid.ToString())).ReturnsAsync(Customer(code: null)));

        var (_, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { CustomerIdGuid = CustomerGuid.ToString() });

        Assert.Contains("no customer record with a customer code", error);
    }

    [Fact]
    public async Task Booking_InactiveCustomer_IsRefused()
    {
        var (service, _) = BookingServiceWith(db =>
            db.Setup(x => x.GetCustomerByGuidAsync(CustomerGuid.ToString())).ReturnsAsync(Customer(isActive: false)));

        var (_, _, error) = await service.ResolveAdminBookingCustomerAsync(
            new AdminBookingRequest { CustomerIdGuid = CustomerGuid.ToString() });

        Assert.Contains("WN00076 is inactive", error);
    }
}
