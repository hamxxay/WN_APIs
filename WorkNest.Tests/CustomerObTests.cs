using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Customer Opening Balance form ("+ OB"): the rules of the accounts system's CustVendOB form, and who may be saved.</summary>
public class CustomerObTests
{
    private static readonly DateTime Today = new(2027, 1, 1);
    private static readonly DateTime Min = new(2026, 6, 30);

    private static CustomerObView Lists() => new()
    {
        TransTypes = { new() { Id = 1, Name = "Contract" }, new() { Id = 2, Name = "Supplies" }, new() { Id = 3, Name = "Services" } },
        Provinces = { new() { Id = 4, Name = "Islamabad Capital Territory" } },
    };

    private static CustomerObRequest Form(Action<CustomerObRequest>? change = null)
    {
        var r = new CustomerObRequest { Date = "2026-06-30", Type = "Bill", TransTypeId = 2, ReferenceNo = " INV-7 ", Amount = 25000m, LocationId = 1 };
        change?.Invoke(r);
        return r;
    }

    private static CustomerObEntry Check(CustomerObRequest r) => CustomerObService.Check(r, Lists(), Min, Today);

    [Fact]
    public void Bill_is_plus_and_advance_is_minus()
    {
        Assert.Equal(25000m, Check(Form()).Amount);
        Assert.Equal(-25000m, Check(Form(r => r.Type = "Advance")).Amount);
        Assert.Equal("INV-7", Check(Form()).ReferenceNo);
    }

    [Fact]
    public void Province_is_for_services_only_and_contract_can_be_saved()
    {
        Assert.Equal(4, Check(Form(r => { r.TransTypeId = 3; r.ProvinceId = 4; })).ProvinceId);
        Assert.Null(Check(Form(r => r.ProvinceId = 4)).ProvinceId);
        Assert.Null(Check(Form(r => r.TransTypeId = 1)).ProvinceId);
    }

    public static IEnumerable<object[]> BadForms() => new[]
    {
        new object[] { "date", (Action<CustomerObRequest>)(r => r.Date = "") },
        new object[] { "before 30 Jun 2026", (Action<CustomerObRequest>)(r => r.Date = "2026-06-29") },
        new object[] { "future", (Action<CustomerObRequest>)(r => r.Date = "2027-01-02") },
        new object[] { "Advance or Bill", (Action<CustomerObRequest>)(r => r.Type = "Receipt") },
        new object[] { "trans type", (Action<CustomerObRequest>)(r => r.TransTypeId = 99) },
        new object[] { "province", (Action<CustomerObRequest>)(r => r.TransTypeId = 3) },
        new object[] { "reference number", (Action<CustomerObRequest>)(r => r.ReferenceNo = "  ") },
        new object[] { "at most 50", (Action<CustomerObRequest>)(r => r.ReferenceNo = new string('x', 51)) },
        new object[] { "more than zero", (Action<CustomerObRequest>)(r => r.Amount = 0) },
        new object[] { "more than zero", (Action<CustomerObRequest>)(r => r.Amount = -5) },
        new object[] { "2 decimals", (Action<CustomerObRequest>)(r => r.Amount = 1.005m) },
    };

    [Theory]
    [MemberData(nameof(BadForms))]
    public void A_broken_rule_is_refused_with_its_reason(string expected, Action<CustomerObRequest> change) =>
        Assert.Contains(expected, Assert.Throws<OpeningBalanceRuleException>(() => Check(Form(change))).Message);

    // ---- Service ----------------------------------------------------------------------------------------------------

    private static CustomerObLocation Loc(int id, bool booked, int? account = 2829) =>
        new() { Id = id, Name = $"L{id}", CompanyId = 486, BranchId = 269, MinDate = Min, AccountId = account, HasBooking = booked };

    private static (CustomerObService Service, Mock<ICustomerObRepository> Repo) Service(List<CustomerObLocation>? locations = null,
        List<CustomerObEntryDto>? entries = null, List<OpeningEntryRecord>? posted = null)
    {
        var repo = new Mock<ICustomerObRepository>();
        repo.Setup(r => r.GetCustomerAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new CustomerObCustomer { Id = 7, Name = "XYZ", CustomerVendorId = 95 });
        repo.Setup(r => r.GetLocationsAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(locations ?? new() { Loc(1, true), Loc(2, false) });
        repo.Setup(r => r.GetListsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Lists().TransTypes, Lists().Provinces));
        repo.Setup(r => r.GetEntriesAsync(95, It.IsAny<CancellationToken>())).ReturnsAsync(entries ?? new());
        var old = new Mock<ICustomerOpeningBalanceRepository>();
        old.Setup(r => r.IsInstalledAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        old.Setup(r => r.GetEntriesAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(posted ?? new());
        var clock = new Mock<IBusinessClock>();
        clock.Setup(c => c.Today).Returns(Today);
        return (new CustomerObService(repo.Object, old.Object, clock.Object), repo);
    }

    private static void NothingSaved(Mock<ICustomerObRepository> repo)
    {
        repo.Verify(r => r.InsertAsync(It.IsAny<CustomerObCustomer>(), It.IsAny<CustomerObLocation>(), It.IsAny<CustomerObEntry>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        repo.Verify(r => r.UpdateAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CustomerObEntry>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        repo.Verify(r => r.DeleteAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Location_is_preset_only_when_the_bookings_are_at_one()
    {
        var one = await Service().Service.GetAsync(7);
        Assert.Equal(1, one.DefaultLocationId);
        Assert.Null((await Service(new() { Loc(1, true), Loc(2, true) }).Service.GetAsync(7)).DefaultLocationId);
        Assert.Null((await Service(new() { Loc(1, false), Loc(2, false) }).Service.GetAsync(7)).DefaultLocationId);
    }

    [Fact]
    public async Task Customer_with_posted_opening_entries_is_refused_and_reversed_ones_do_not_count()
    {
        var (service, repo) = Service(posted: new() { new OpeningEntryRecord { Id = 1 } });
        var ex = await Assert.ThrowsAsync<OpeningBalanceRuleException>(() => service.AddAsync(7, Form(), 5, null));
        Assert.Equal(CustomerObService.PostedEntriesMessage, ex.Message);
        NothingSaved(repo);

        Assert.Null((await Service(posted: new() { new OpeningEntryRecord { Id = 1, ReversedOn = Today } }).Service.GetAsync(7)).BlockedReason);
    }

    [Fact]
    public async Task Second_advance_and_a_location_without_an_account_are_refused()
    {
        var (service, repo) = Service(entries: new() { new CustomerObEntryDto { Id = 3, Type = "Advance", Amount = -100 } });
        Assert.Contains("already has an advance", (await Assert.ThrowsAsync<OpeningBalanceRuleException>(
            () => service.AddAsync(7, Form(r => r.Type = "Advance"), 5, null))).Message);
        NothingSaved(repo);

        var (service2, repo2) = Service(new() { Loc(1, true, account: null) });
        Assert.Contains("No receivable account", (await Assert.ThrowsAsync<OpeningBalanceRuleException>(() => service2.AddAsync(7, Form(), 5, null))).Message);
        NothingSaved(repo2);
    }

    [Fact]
    public async Task Locked_unknown_or_retyped_entry_is_refused()
    {
        var (service, repo) = Service(entries: new()
        {
            new CustomerObEntryDto { Id = 3, Type = "Bill", Amount = 100, MinDate = Min, LockedReason = "This bill already has a receipt." },
            new CustomerObEntryDto { Id = 4, Type = "Bill", Amount = 100, MinDate = Min },
        });
        await Assert.ThrowsAsync<OpeningBalanceRuleException>(() => service.DeleteAsync(7, 3, 5, null));
        await Assert.ThrowsAsync<OpeningBalanceRuleException>(() => service.UpdateAsync(7, 3, Form(), 5, null));
        await Assert.ThrowsAsync<OpeningBalanceNotFoundException>(() => service.DeleteAsync(7, 999, 5, null));
        await Assert.ThrowsAsync<OpeningBalanceRuleException>(() => service.UpdateAsync(7, 4, Form(r => r.Type = "Advance"), 5, null));
        NothingSaved(repo);
    }

    [Fact]
    public async Task Good_bill_is_saved_to_the_customers_location()
    {
        var (service, repo) = Service();
        await service.AddAsync(7, Form(r => r.LocationId = null), 5, "a@b.c");
        repo.Verify(r => r.InsertAsync(It.Is<CustomerObCustomer>(c => c.CustomerVendorId == 95), It.Is<CustomerObLocation>(l => l.Id == 1),
            new CustomerObEntry(Min, "Bill", 2, null, "INV-7", 25000m), 5, "a@b.c", It.IsAny<CancellationToken>()), Times.Once);
    }
}
