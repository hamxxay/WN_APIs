using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Billing settings (dbo.WN_BillingSettings), super admin only. Combined invoices (Tasks/combined_invoice_build_plan.md 2.8): the
    /// CombineInvoices switch is read here and changed through its own action, which refuses to turn it on before the scripts have run.
    /// The generation day, send deadline, reminder days and custom-invoice auto-approve are changed through SetValue, with the checks in
    /// BillingSettingRules.
    /// </summary>
    [ApiController]
    [Route("api/admin/billing-settings")]
    [Authorize(Roles = ServiceSwitchController.SuperAdminRoles)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class BillingSettingsController : ControllerBase
    {
        public const string CombineInvoicesKey = "CombineInvoices";
        public const string ScriptsMissingMessage =
            "Combined invoices cannot be turned on yet: the database needs the combined-invoice scripts (CMB_01, CMB_02, CMB_40, CMB_42, CMB_43).";
        public const string SwitchMissingMessage =
            "The CombineInvoices setting is missing from the database: run script CMB_01_tables.";

        private readonly IBillingSettingsRepository _settings;
        private readonly ICombinedInvoiceBuilder _builder;
        private readonly ILogger<BillingSettingsController> _log;

        public BillingSettingsController(IBillingSettingsRepository settings, ICombinedInvoiceBuilder builder, ILogger<BillingSettingsController> log)
        {
            _settings = settings;
            _builder = builder;
            _log = log;
        }

        public sealed class CombineInvoicesRequest { public bool? Enabled { get; set; } }

        /// <summary>True only for 'true' or '1', as the builder reads it.</summary>
        public static bool IsOn(string? value) => value?.Trim().ToLowerInvariant() is "true" or "1";

        /// <summary>{ combineInvoices, combineInvoicesReady, settings: [{ key, value, description, updatedOn }] }.</summary>
        [HttpGet]
        public async Task<IActionResult> Get(CancellationToken ct = default)
        {
            var all = await _settings.GetAllAsync(ct);
            var combine = all.FirstOrDefault(s => s.Key == CombineInvoicesKey);
            return Ok(ApiResponse.Ok(new
            {
                combineInvoices = IsOn(combine?.Value),
                combineInvoicesFound = combine != null,
                combineInvoicesReady = await _builder.IsReadyAsync(ct),
                settings = all.Select(s => new { key = s.Key, value = s.Value, description = s.Description, updatedOn = s.UpdatedOn }).ToList()
            }));
        }

        /// <summary>
        /// Turns combined invoices on or off for the whole system ({ "enabled": true }). Takes effect at the next bill: invoices already made
        /// are not changed. Turning it on is refused until the scripts have run. The change is written to the audit log.
        /// </summary>
        [HttpPut("combine-invoices")]
        public async Task<IActionResult> SetCombineInvoices([FromBody] CombineInvoicesRequest? request, CancellationToken ct = default)
        {
            if (request?.Enabled is not bool enabled) return BadRequest(ApiResponse.Fail("Send { \"enabled\": true } or { \"enabled\": false }."));
            if (enabled && !await _builder.IsReadyAsync(ct)) return Conflict(ApiResponse.Fail(ScriptsMissingMessage));

            var idClaim = User.FindFirst("id")?.Value ?? User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            int? userId = int.TryParse(idClaim, out var uid) && uid > 0 ? uid : null;
            var email = User.GetEmail();
            var (found, old) = await _settings.SetAsync(CombineInvoicesKey, enabled ? "true" : "false", userId, email, ct);
            if (!found) return StatusCode(503, ApiResponse.Fail(SwitchMissingMessage));

            bool was = IsOn(old);
            _log.LogInformation("Combined invoices switched {State} by {Email} (was {Was}).", enabled ? "on" : "off", email ?? "unknown", was ? "on" : "off");
            string message = was == enabled
                ? $"Combined invoices were already {(enabled ? "on" : "off")}."
                : enabled
                    ? "Combined invoices are on. From the next bill, a customer's running bookings at one location are billed on one invoice (except customers who keep invoices separate)."
                    : "Combined invoices are off. From the next bill, every booking is billed on its own invoice. Combined invoices already made are not changed.";
            return Ok(ApiResponse.Ok(new { combineInvoices = enabled, wasOn = was }, message));
        }

        public sealed class SettingValueRequest { public string? Value { get; set; } }

        /// <summary>
        /// Changes one of the other billing settings ({ "value": "20" }): GenerationDayOfMonth, SendDeadlineDay, ReminderDaysBeforeDeadline or
        /// CustomInvoiceAutoApprove (see <see cref="BillingSettingRules"/> for the checks). The billing job and the procedures read the table each
        /// time, so the change applies from their next run; invoices already made do not change. Written to the audit log.
        /// </summary>
        [HttpPut("{key}")]
        public async Task<IActionResult> SetValue(string key, [FromBody] SettingValueRequest? request, CancellationToken ct = default)
        {
            if (key == CombineInvoicesKey) return BadRequest(ApiResponse.Fail("Combined invoices are turned on or off with their own switch."));
            if (!BillingSettingRules.IsEditable(key)) return NotFound(ApiResponse.Fail("This setting can't be changed here."));

            var all = await _settings.GetAllAsync(ct);
            var current = all.GroupBy(s => s.Key).ToDictionary(g => g.Key, g => (string?)g.First().Value);
            if (!current.ContainsKey(key)) return NotFound(ApiResponse.Fail($"The setting {key} is missing from the database."));
            var (value, error) = BillingSettingRules.Check(key, request?.Value, current);
            if (value == null) return BadRequest(ApiResponse.Fail(error ?? "The value was not accepted."));

            var idClaim = User.FindFirst("id")?.Value ?? User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            int? userId = int.TryParse(idClaim, out var uid) && uid > 0 ? uid : null;
            var email = User.GetEmail();
            var (found, old) = await _settings.SetAsync(key, value, userId, email, ct);
            if (!found) return NotFound(ApiResponse.Fail($"The setting {key} is missing from the database."));

            _log.LogInformation("Billing setting {Key} changed from {Old} to {New} by {Email}.", key, old, value, email ?? "unknown");
            string message = old?.Trim() == value
                ? "Nothing changed: the setting already had that value."
                : key == BillingSettingRules.CustomInvoiceAutoApprove
                    ? (value == "true"
                        ? "Custom invoices are now approved as soon as they are made. Ones already waiting for approval are not changed."
                        : "Custom invoices now wait for approval again. Ones already approved are not changed.")
                    : "Saved. It applies from the next billing run; invoices already made are not changed.";
            return Ok(ApiResponse.Ok(new { key, value, oldValue = old }, message));
        }
    }
}
