using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using Xunit;

namespace WorkNest.Tests;

public class CustomerUpdateUserCountTests
{
    [Fact]
    public async Task UpdateCustomer_DoesNotCreateNewUser_AndUpdatesExistingLinkedUser()
    {
        // Arrange
        var mockDb = new Mock<IDbRepository>();
        var mockOrderStatus = new Mock<IOrderStatusService>();
        var mockClock = new Mock<IBusinessClock>();

        IDictionary<string, object?> updatedCustomerDict = new Dictionary<string, object?>
        {
            { "Id", 10 },
            { "UserId", 42 },
            { "Email", "updated@example.com" },
            { "FirstName", "Jane" },
            { "LastName", "Doe" },
            { "PhoneNumber", "03001234567" },
            { "Address", "123 New St" },
            { "CityId", 5 },
            { "CnicOrPassport", "35201-1234567-1" }
        };

        mockDb.Setup(db => db.UpdateCustomerAsync(
            "10",
            "Jane",
            "Doe",
            "updated@example.com",
            "03001234567",
            "35201-1234567-1",
            "123 New St",
            5,
            It.IsAny<string?>(),
            It.IsAny<bool?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<bool?>()
        )).ReturnsAsync(updatedCustomerDict);

        mockDb.Setup(db => db.UpdateUserAsync(
            42,
            "Jane Doe",
            "03001234567",
            null,
            5,
            "123 New St",
            "35201-1234567-1",
            null,
            null,
            null,
            "updated@example.com"
        )).Returns(Task.CompletedTask);

        mockDb.Setup(db => db.GetCustomerByGuidAsync("10")).ReturnsAsync(new Dictionary<string, object?>
        {
            { "Id", 10 }, { "Code", "C-10" }, { "FirstName", "Jane" }, { "LastName", "Doe" },
            { "Email", "old@example.com" }, { "PhoneNumber", "03001234567" }
        });
        mockDb.Setup(db => db.CustomerEmailInUseAsync(10, "updated@example.com")).ReturnsAsync(false);
        mockDb.Setup(db => db.SyncCustomerDetailsAsync(10, "old@example.com")).ReturnsAsync(2);

        var service = new CustomerService(mockDb.Object, mockOrderStatus.Object, mockClock.Object);

        var request = new CustomerRequest
        {
            FirstName = "Jane",
            LastName = "Doe",
            Email = "updated@example.com",
            PhoneNumber = "03001234567",
            Address = "123 New St",
            CityId = 5,
            CnicOrPassport = "35201-1234567-1"
        };

        // Act
        var response = await service.UpdateCustomerAsync("10", request, canChangeDetails: true);

        // Assert
        Assert.True(response.IsSuccessful);

        // Verify that the existing user record was updated in-place with the new email and details
        mockDb.Verify(db => db.UpdateUserAsync(
            42,
            "Jane Doe",
            "03001234567",
            null,
            5,
            "123 New St",
            "35201-1234567-1",
            null,
            null,
            null,
            "updated@example.com"
        ), Times.Once);

        // Every booking of the customer follows the new email
        mockDb.Verify(db => db.SyncCustomerDetailsAsync(10, "old@example.com"), Times.Once);

        // Verify that user creation/sync is NEVER called on customer update
        mockDb.Verify(db => db.CreateUserAsync(
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<int?>()
        ), Times.Never);

        mockDb.Verify(db => db.SyncUserAsync(
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<int?>(),
            It.IsAny<int?>()
        ), Times.Never);
    }

    private static (Mock<IDbRepository> Db, CustomerService Service) NewService(IDictionary<string, object?> current)
    {
        var db = new Mock<IDbRepository>();
        db.Setup(d => d.GetCustomerByGuidAsync("10")).ReturnsAsync(current);
        db.Setup(d => d.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool?>()))
          .ReturnsAsync(new Dictionary<string, object?> { { "Id", 10 } });
        return (db, new CustomerService(db.Object, new Mock<IOrderStatusService>().Object, new Mock<IBusinessClock>().Object));
    }

    private static Dictionary<string, object?> Jane() => new()
    {
        { "Id", 10 }, { "Code", "C-10" }, { "FirstName", "Jane" }, { "LastName", "Doe" },
        { "Email", "jane@example.com" }, { "PhoneNumber", null }
    };

    [Fact]
    public async Task UpdateCustomer_OtherStaff_ChangingName_IsRefused()
    {
        var (db, service) = NewService(Jane());

        var response = await service.UpdateCustomerAsync("10", new CustomerRequest { FirstName = "Janet", Email = "jane@example.com" });

        Assert.False(response.IsSuccessful);
        Assert.Equal(CustomerService.OnlySuperAdminMessage, response.Message);
        db.Verify(d => d.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool?>()), Times.Never);
    }

    [Fact]
    public async Task UpdateCustomer_OtherStaff_FillingEmptyPhone_KeepsNameAndEmail()
    {
        var (db, service) = NewService(Jane());

        // The booking form sends only the phone; FirstName / Email arrive blank.
        var response = await service.UpdateCustomerAsync("10", new CustomerRequest { PhoneNumber = "03001234567" });

        Assert.True(response.IsSuccessful);
        db.Verify(d => d.UpdateCustomerAsync("10", null, null, null, "03001234567", null, null, null, null,
            null, It.IsAny<string?>(), null, null, null), Times.Once);
    }

    [Fact]
    public async Task UpdateCustomer_CanChangeDetails_EmailUsedByAnother_IsRefused()
    {
        var (db, service) = NewService(Jane());
        db.Setup(d => d.CustomerEmailInUseAsync(10, "taken@example.com")).ReturnsAsync(true);

        var response = await service.UpdateCustomerAsync("10",
            new CustomerRequest { FirstName = "Jane", Email = "taken@example.com" }, canChangeDetails: true);

        Assert.False(response.IsSuccessful);
        db.Verify(d => d.SyncCustomerDetailsAsync(It.IsAny<int>(), It.IsAny<string?>()), Times.Never);
    }
}
