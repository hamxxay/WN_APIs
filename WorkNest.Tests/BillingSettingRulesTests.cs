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
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Common.Responses;
using Xunit;

namespace WorkNest.Tests;

/// <summary>Billing Settings: the checks on the generation day, send deadline, reminder days and custom-invoice auto-approve, and the action.</summary>
public class BillingSettingRulesTests
{
    /// <summary>SAC400 today: generation on the 15th, deadline the 18th, reminders 3 days before.</summary>
    private static Dictionary<string, string?> Now(string gen = "15", string deadline = "18", string reminders = "3", string auto = "false") => new()
    {
        ["CombineInvoices"] = "true", ["GenerationDayOfMonth"] = gen, ["SendDeadlineDay"] = deadline,
        ["ReminderDaysBeforeDeadline"] = reminders, ["CustomInvoiceAutoApprove"] = auto
    };

    [Theory]
    [InlineData("GenerationDayOfMonth", "10", "10")]
    [InlineData("GenerationDayOfMonth", " 12 ", "12")]
    [InlineData("SendDeadlineDay", "20", "20")]
    [InlineData("SendDeadlineDay", "28", "28")]
    [InlineData("ReminderDaysBeforeDeadline", "0", "0")]
    [InlineData("ReminderDaysBeforeDeadline", "3", "3")]
    [InlineData("CustomInvoiceAutoApprove", "true", "true")]
    [InlineData("CustomInvoiceAutoApprove", "Yes", "true")]
    [InlineData("CustomInvoiceAutoApprove", "no", "false")]
    public void Accepted_values_are_stored_in_the_tables_form(string key, string value, string stored)
    {
        var (v, e) = BillingSettingRules.Check(key, value, Now());
        Assert.Null(e);
        Assert.Equal(stored, v);
    }

    [Theory]
    [InlineData("GenerationDayOfMonth", "0")]
    [InlineData("GenerationDayOfMonth", "29")]      // not every month has it
    [InlineData("GenerationDayOfMonth", "15.5")]
    [InlineData("GenerationDayOfMonth", "-1")]
    [InlineData("GenerationDayOfMonth", "")]
    [InlineData("GenerationDayOfMonth", "18")]      // not before the deadline
    [InlineData("GenerationDayOfMonth", "16")]      // reminders (18 - 3 = the 15th) would start before it
    [InlineData("SendDeadlineDay", "31")]
    [InlineData("SendDeadlineDay", "15")]           // not after the generation day
    [InlineData("SendDeadlineDay", "17")]           // reminders would start on the 14th, before generation
    [InlineData("ReminderDaysBeforeDeadline", "4")] // more than the 3 days between the 15th and the 18th
    [InlineData("ReminderDaysBeforeDeadline", "-1")]
    [InlineData("ReminderDaysBeforeDeadline", "two")]
    [InlineData("CustomInvoiceAutoApprove", "maybe")]
    [InlineData("CombineInvoices", "true")]          // has its own switch
    [InlineData("SomethingElse", "1")]
    public void Refused_values_say_why(string key, string value)
    {
        var (v, e) = BillingSettingRules.Check(key, value, Now());
        Assert.Null(v);
        Assert.False(string.IsNullOrWhiteSpace(e));
    }

    [Fact]
    public void The_messages_name_the_days_in_words()
    {
        Assert.Equal("The send deadline must be after the generation day (the 15th).", BillingSettingRules.Check("SendDeadlineDay", "15", Now()).Error);
        Assert.Equal("The generation day must be before the send deadline (the 18th).", BillingSettingRules.Check("GenerationDayOfMonth", "18", Now()).Error);
        Assert.StartsWith("The reminder days must be a whole number from 0 to 3", BillingSettingRules.Check("ReminderDaysBeforeDeadline", "4", Now()).Error);
    }

    [Fact]
    public void A_later_deadline_leaves_room_for_more_reminder_days()
    {
        Assert.Equal("10", BillingSettingRules.Check("ReminderDaysBeforeDeadline", "10", Now(deadline: "25")).Value);
        Assert.Null(BillingSettingRules.Check("ReminderDaysBeforeDeadline", "11", Now(deadline: "25")).Value);
    }

    [Fact]
    public void An_unreadable_generation_day_counts_as_the_15th_as_the_procedure_reads_it()
    {
        Assert.Null(BillingSettingRules.Check("SendDeadlineDay", "14", Now(gen: "abc")).Value);
        Assert.Equal("16", BillingSettingRules.Check("SendDeadlineDay", "16", Now(gen: "40", reminders: "1")).Value);
    }

    [Theory]
    [InlineData(1, "1st")]
    [InlineData(2, "2nd")]
    [InlineData(3, "3rd")]
    [InlineData(11, "11th")]
    [InlineData(12, "12th")]
    [InlineData(13, "13th")]
    [InlineData(21, "21st")]
    [InlineData(22, "22nd")]
    [InlineData(28, "28th")]
    public void Ordinal(int n, string text) => Assert.Equal(text, BillingSettingRules.Ordinal(n));

    // ---- the action (PUT api/admin/billing-settings/{key}) --------------------------------------------------------------------------

    private static (Mock<IBillingSettingsRepository> Repo, BillingSettingsController Ctl) Controller(Dictionary<string, string?> now, string? old)
    {
        var repo = new Mock<IBillingSettingsRepository>();
        var rows = new List<BillingSetting>();
        foreach (var (k, v) in now) rows.Add(new BillingSetting(k, v, null, null));
        repo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rows);
        repo.Setup(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, old));
        var ctl = new BillingSettingsController(repo.Object, new Mock<ICombinedInvoiceBuilder>().Object, NullLogger<BillingSettingsController>.Instance)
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

    private static void NothingSaved(Mock<IBillingSettingsRepository> repo) =>
        repo.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task A_valid_deadline_is_saved_as_given()
    {
        var (repo, ctl) = Controller(Now(), old: "18");
        var (status, body) = Of(await ctl.SetValue("SendDeadlineDay", new BillingSettingsController.SettingValueRequest { Value = "20" }));
        Assert.Equal(200, status);
        Assert.StartsWith("Saved.", body.Message);
        repo.Verify(r => r.SetAsync("SendDeadlineDay", "20", null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Auto_approve_on_says_what_it_does()
    {
        var (repo, ctl) = Controller(Now(), old: "false");
        var (status, body) = Of(await ctl.SetValue("CustomInvoiceAutoApprove", new BillingSettingsController.SettingValueRequest { Value = "yes" }));
        Assert.Equal(200, status);
        Assert.StartsWith("Custom invoices are now approved as soon as they are made.", body.Message);
        repo.Verify(r => r.SetAsync("CustomInvoiceAutoApprove", "true", null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_refused_value_answers_400_and_saves_nothing()
    {
        var (repo, ctl) = Controller(Now(), old: "15");
        var (status, body) = Of(await ctl.SetValue("GenerationDayOfMonth", new BillingSettingsController.SettingValueRequest { Value = "30" }));
        Assert.Equal(400, status);
        Assert.False(body.IsSuccessful);
        NothingSaved(repo);
    }

    [Fact]
    public async Task The_switch_and_unknown_keys_are_not_changed_here()
    {
        var (repo, ctl) = Controller(Now(), old: "true");
        Assert.Equal(400, Of(await ctl.SetValue("CombineInvoices", new BillingSettingsController.SettingValueRequest { Value = "false" })).Status);
        Assert.Equal(404, Of(await ctl.SetValue("PasswordPolicy", new BillingSettingsController.SettingValueRequest { Value = "x" })).Status);
        NothingSaved(repo);
    }

    [Fact]
    public async Task A_setting_missing_from_the_table_answers_404()
    {
        var now = Now();
        now.Remove("ReminderDaysBeforeDeadline");
        var (repo, ctl) = Controller(now, old: null);
        Assert.Equal(404, Of(await ctl.SetValue("ReminderDaysBeforeDeadline", new BillingSettingsController.SettingValueRequest { Value = "2" })).Status);
        NothingSaved(repo);
    }
}
