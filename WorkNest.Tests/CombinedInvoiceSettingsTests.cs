using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Common.Responses;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Combined invoices, step 2.8: the switch (api/admin/billing-settings) and the customer's "keep invoices separate" option.</summary>
public class CombinedInvoiceSettingsTests
{
    // ---- the switch ----

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" 1 ", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData("yes", false)]
    [InlineData(null, false)]
    public void IsOn_reads_the_switch_as_the_builder_does(string? value, bool expected) =>
        Assert.Equal(expected, BillingSettingsController.IsOn(value));

    private static (Mock<IBillingSettingsRepository> Repo, BillingSettingsController Ctl) Switch(bool ready, bool found = true, string? old = "false")
    {
        var repo = new Mock<IBillingSettingsRepository>();
        repo.Setup(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((found, old));
        var builder = new Mock<ICombinedInvoiceBuilder>();
        builder.Setup(b => b.IsReadyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ready);
        var ctl = new BillingSettingsController(repo.Object, builder.Object, NullLogger<BillingSettingsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (repo, ctl);
    }

    private static (int Status, ApiResponse Body) Of(IActionResult r)
    {
        var o = Assert.IsAssignableFrom<ObjectResult>(r);
        return (o.StatusCode ?? 200, Assert.IsType<ApiResponse>(o.Value));
    }

    [Fact]
    public async Task Switch_on_is_refused_before_the_scripts_have_run_and_nothing_is_saved()
    {
        var (repo, ctl) = Switch(ready: false);
        var (status, body) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
        Assert.Equal(409, status);
        Assert.Equal(BillingSettingsController.ScriptsMissingMessage, body.Message);
        repo.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Switch_off_is_allowed_even_before_the_scripts()
    {
        var (repo, ctl) = Switch(ready: false, old: "true");
        var (status, body) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = false }));
        Assert.Equal(200, status);
        Assert.True(body.IsSuccessful);
        Assert.StartsWith("Combined invoices are off.", body.Message);
        repo.Verify(r => r.SetAsync("CombineInvoices", "false", null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Switch_on_saves_true()
    {
        var (repo, ctl) = Switch(ready: true);
        var (status, body) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
        Assert.Equal(200, status);
        Assert.StartsWith("Combined invoices are on.", body.Message);
        repo.Verify(r => r.SetAsync("CombineInvoices", "true", null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Switch_on_when_already_on_says_so()
    {
        var (_, ctl) = Switch(ready: true, old: "true");
        var (_, body) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
        Assert.Equal("Combined invoices were already on.", body.Message);
    }

    [Fact]
    public async Task Switch_without_a_value_is_refused()
    {
        var (repo, ctl) = Switch(ready: true);
        var (status, _) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest()));
        Assert.Equal(400, status);
        repo.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Switch_row_missing_answers_503()
    {
        var (_, ctl) = Switch(ready: true, found: false, old: null);
        var (status, body) = Of(await ctl.SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
        Assert.Equal(503, status);
        Assert.Equal(BillingSettingsController.SwitchMissingMessage, body.Message);
    }

    // ---- the customer's option ----

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData("True", true)]
    [InlineData(null, false)]
    public void CurrentKeepInvoicesSeparate_reads_the_value(object? value, bool expected) =>
        Assert.Equal(expected, CustomerService.CurrentKeepInvoicesSeparate(new Dictionary<string, object?> { { "KeepInvoicesSeparate", value } }));

    [Fact]
    public void CurrentKeepInvoicesSeparate_is_false_when_missing() =>
        Assert.False(CustomerService.CurrentKeepInvoicesSeparate(new Dictionary<string, object?> { { "Id", 10 } }));

    private static (Mock<IDbRepository> Db, CustomerService Service) Customer(bool? keep)
    {
        var current = new Dictionary<string, object?>
        {
            { "Id", 10 }, { "Code", "C-10" }, { "FirstName", "Jane" }, { "LastName", "Doe" }, { "Email", "jane@example.com" }, { "PhoneNumber", null }
        };
        if (keep.HasValue) current["KeepInvoicesSeparate"] = keep.Value;
        var db = new Mock<IDbRepository>();
        db.Setup(d => d.GetCustomerByGuidAsync("10")).ReturnsAsync(current);
        db.Setup(d => d.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool?>()))
          .ReturnsAsync(new Dictionary<string, object?> { { "Id", 10 } });
        return (db, new CustomerService(db.Object, new Mock<IOrderStatusService>().Object, new Mock<IBusinessClock>().Object));
    }

    private static void SentKeep(Mock<IDbRepository> db, bool? expected) =>
        db.Verify(d => d.UpdateCustomerAsync("10", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), expected), Times.Once);

    private static CustomerRequest Jane(bool? keep) => new() { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", KeepInvoicesSeparate = keep };

    [Fact]
    public async Task Admin_turning_the_option_on_sends_true()
    {
        var (db, service) = Customer(keep: false);
        var r = await service.UpdateCustomerAsync("10", Jane(true), canChangeDetails: true);
        Assert.True(r.IsSuccessful);
        SentKeep(db, true);
    }

    [Fact]
    public async Task Admin_turning_the_option_off_sends_false()
    {
        var (db, service) = Customer(keep: true);
        var r = await service.UpdateCustomerAsync("10", Jane(false), canChangeDetails: true);
        Assert.True(r.IsSuccessful);
        SentKeep(db, false);
    }

    [Theory]
    [InlineData(false, false)]   // the form saves the value it read
    [InlineData(true, true)]
    [InlineData(null, false)]    // an older form that does not know the option
    [InlineData(null, true)]
    public async Task Unchanged_option_is_not_sent(bool? sent, bool current)
    {
        var (db, service) = Customer(keep: current);
        var r = await service.UpdateCustomerAsync("10", Jane(sent), canChangeDetails: true);
        Assert.True(r.IsSuccessful);
        SentKeep(db, null);
    }

    [Fact]
    public async Task Before_CMB_01_the_form_saving_false_still_works()
    {
        var (db, service) = Customer(keep: null);   // the read has no KeepInvoicesSeparate
        var r = await service.UpdateCustomerAsync("10", Jane(false), canChangeDetails: true);
        Assert.True(r.IsSuccessful);
        SentKeep(db, null);
    }

    [Fact]
    public async Task Booking_form_cannot_change_the_option()
    {
        var (db, service) = Customer(keep: false);
        var r = await service.UpdateCustomerAsync("10", new CustomerRequest { KeepInvoicesSeparate = true });
        Assert.False(r.IsSuccessful);
        Assert.Equal(CustomerService.OnlySuperAdminMessage, r.Message);
        db.Verify(d => d.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
            It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool?>()), Times.Never);
    }

    [Fact]
    public async Task Booking_form_sending_the_current_value_is_fine_and_sends_nothing()
    {
        var (db, service) = Customer(keep: false);
        var r = await service.UpdateCustomerAsync("10", new CustomerRequest { PhoneNumber = "03001234567", KeepInvoicesSeparate = false });
        Assert.True(r.IsSuccessful);
        SentKeep(db, null);
    }

    [Fact]
    public async Task Before_CMB_44_a_change_is_refused_with_the_script_name_and_nothing_else_runs()
    {
        var (db, service) = Customer(keep: false);
        db.Setup(d => d.UpdateCustomerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(),
                It.IsAny<bool?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), true))
          .ThrowsAsync(new CustomerOptionMissingException());
        var r = await service.UpdateCustomerAsync("10", Jane(true), canChangeDetails: true);
        Assert.False(r.IsSuccessful);
        Assert.Equal(CustomerOptionMissingException.UserMessage, r.Message);
        Assert.Contains("CMB_44_customer_option", r.Message);
        db.Verify(d => d.SyncCustomerDetailsAsync(It.IsAny<int>(), It.IsAny<string?>()), Times.Never);
    }
}
