using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Data;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.API.Services
{
    /// <summary>
    /// Background Service that automatically generates recurring invoices 5 days before
    /// each active booking's current billing cycle ends.
    /// Ensures idempotency (prevents duplicate invoices) and charges security deposit ONLY ONCE.
    /// </summary>
    public class BillingAutomationService : BackgroundService
    {
        private readonly ILogger<BillingAutomationService> _logger;
        private readonly string _connectionString;
        private readonly TimeSpan _checkInterval = TimeSpan.FromHours(1); // Runs hourly
        private readonly ServiceSwitchGate _gate; // on/off switch (api/admin/services): off skips the cycle's work

        private readonly IServiceProvider _serviceProvider;
        /// <summary>The staff CMS the e-mail's button opens (Approvals:CmsBaseUrl, default https://cms.worknestpk.com).</summary>
        private readonly string _cmsBaseUrl;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _remindersSentToday = new();

        public BillingAutomationService(ILogger<BillingAutomationService> logger, IConfiguration configuration, IServiceSwitch serviceSwitch, IServiceProvider serviceProvider)
        {
            _cmsBaseUrl = WorkNest.Application.Services.ApprovalEmail.BaseUrl(configuration["Approvals:CmsBaseUrl"]);
            _logger = logger;
            _gate = new ServiceSwitchGate(serviceSwitch, BackgroundServiceCatalog.BillingAutomation, logger);
            _connectionString = configuration.GetConnectionString("DefaultConnection") 
                ?? throw new InvalidOperationException("DefaultConnection string is missing.");
            _serviceProvider = serviceProvider;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("WorkNest Billing Automation Service started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await _gate.IsOnAsync(stoppingToken))
                    {
                        await ProcessRecurringBillingAsync(stoppingToken);
                        await CheckAndSendPendingApprovalRemindersAsync(stoppingToken);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error occurred during automatic billing processing cycle.");
                }

                await Task.Delay(_checkInterval, stoppingToken);
            }

            _logger.LogInformation("WorkNest Billing Automation Service stopping.");
        }

        private async Task CheckAndSendPendingApprovalRemindersAsync(CancellationToken stoppingToken)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var clock = scope.ServiceProvider.GetRequiredService<IBusinessClock>();
                var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
                var today = clock.Today;

                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync(stoppingToken);

                int deadlineDay = 18;
                int reminderDaysBefore = 3;

                using (var setCmd = new SqlCommand("dbo.WN_BillingSettings_GetBatch", conn) { CommandType = CommandType.StoredProcedure })
                using (var r = await setCmd.ExecuteReaderAsync(stoppingToken))
                {
                    while (await r.ReadAsync(stoppingToken))
                    {
                        var key = r.GetString(0);
                        var val = r.GetString(1);
                        if (key == "SendDeadlineDay" && int.TryParse(val, out var d)) deadlineDay = d;
                        if (key == "ReminderDaysBeforeDeadline" && int.TryParse(val, out var rm)) reminderDaysBefore = rm;
                    }
                }

                int reminderStartDay = Math.Max(1, deadlineDay - reminderDaysBefore);
                if (today.Day < reminderStartDay || today.Day > deadlineDay)
                {
                    return; // Outside reminder window
                }

                // Find PendingApproval invoices grouped by location
                var locationSummaries = new List<(int LocationId, string LocationName, int Count, decimal Total)>();
                using (var cmd = new SqlCommand("dbo.WN_Invoices_GetPendingApprovalLocationSummary", conn) { CommandType = CommandType.StoredProcedure })
                using (var r = await cmd.ExecuteReaderAsync(stoppingToken))
                {
                    while (await r.ReadAsync(stoppingToken))
                    {
                        locationSummaries.Add((
                            LocationId: r.GetInt32(0),
                            LocationName: r.GetString(1),
                            Count: r.GetInt32(2),
                            Total: r.GetDecimal(3)
                        ));
                    }
                }

                foreach (var loc in locationSummaries)
                {
                    if (stoppingToken.IsCancellationRequested) break;

                    string key = $"{loc.LocationId}_{today:yyyyMMdd}";
                    if (_remindersSentToday.ContainsKey(key)) continue;

                    // Query sales executives (RoleId 16) for this location
                    var recipients = new List<(string Email, string Name)>();
                    using (var userCmd = new SqlCommand("dbo.WN_Users_GetSalesExecutivesForLocation", conn) { CommandType = CommandType.StoredProcedure })
                    {
                        userCmd.Parameters.AddWithValue("@LocationId", loc.LocationId);
                        using var ur = await userCmd.ExecuteReaderAsync(stoppingToken);
                        while (await ur.ReadAsync(stoppingToken))
                        {
                            recipients.Add((ur.GetString(0), ur.IsDBNull(1) ? "Team Member" : ur.GetString(1)));
                        }
                    }

                    if (recipients.Count == 0) continue;

                    foreach (var (email, name) in recipients)
                    {
                        try
                        {
                            var html = $@"
                                <div style='font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; padding: 20px; border: 1px solid #e2e8f0; border-radius: 8px;'>
                                    <h2 style='color: #1e293b; margin-top: 0;'>Pending Recurring Invoices Action Required</h2>
                                    <p>Dear {name},</p>
                                    <p>There are currently <strong>{loc.Count}</strong> recurring invoice(s) totaling <strong>PKR {loc.Total:N0}</strong> pending your review and approval for <strong>{loc.LocationName}</strong>.</p>
                                    <p style='color: #b91c1c; font-weight: bold;'>Approval deadline: {deadlineDay}th of this month. Invoices must be inspected and approved individually before delivery.</p>
                                    <p>Please log in to the WorkNest portal and open the approval queue:</p>
                                    <div style='margin: 25px 0;'>
                                        <a href='{_cmsBaseUrl}/admin/invoice-approvals' style='background: #2563eb; color: #ffffff; padding: 12px 24px; border-radius: 6px; text-decoration: none; font-weight: bold; display: inline-block;'>Open Approval Queue</a>
                                    </div>
                                    <p style='font-size: 13px; color: #64748b;'>Note: Invoices are never sent automatically. Each invoice requires personal inspection before approval.</p>
                                </div>";

                            await emailService.SendTypedEmailAsync(EmailTypes.PendingInvoices, email, $"[WorkNest Action Required] {loc.Count} Pending Invoices for {loc.LocationName}", html, "WorkNest Billing");
                            _logger.LogInformation("Sent pending invoice reminder to {Email} for {LocationName} ({Count} invoices).", email, loc.LocationName, loc.Count);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to send pending invoice reminder to {Email}.", email);
                        }
                    }

                    _remindersSentToday.TryAdd(key, today);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in pending approval reminders check.");
            }
        }

        private async Task ProcessRecurringBillingAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Checking for active bookings due for recurring invoice generation...");

            using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync(stoppingToken);
            using var setCmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;", conn);
            await setCmd.ExecuteNonQueryAsync(stoppingToken);

            // Step 1: Fetch active bookings due for next billing cycle (within 5 days of cycle end)
            var dueBookings = new List<DueBooking>();

            using (var cmd = new SqlCommand("dbo.WN_Billing_GetDueBookings", conn))
            {
                cmd.CommandType = CommandType.StoredProcedure;
                using var reader = await cmd.ExecuteReaderAsync(stoppingToken);
                while (await reader.ReadAsync(stoppingToken))
                {
                    dueBookings.Add(new DueBooking
                    {
                        BookingId = reader.GetInt32(reader.GetOrdinal("BookingId")),
                        ContractStart = reader.GetDateTime(reader.GetOrdinal("ContractStart")),
                        ContractEnd = reader.GetDateTime(reader.GetOrdinal("ContractEnd")),
                        MonthlyRent = reader.GetDecimal(reader.GetOrdinal("MonthlyRent")),
                        BillingPeriodMonths = reader.GetInt32(reader.GetOrdinal("BillingPeriodMonths")),
                        SecurityDepositCharged = reader.GetBoolean(reader.GetOrdinal("SecurityDepositCharged")),
                        CurrentPeriodStart = reader.IsDBNull(reader.GetOrdinal("CurrentPeriodStart")) ? null : reader.GetDateTime(reader.GetOrdinal("CurrentPeriodStart")),
                        CurrentPeriodEnd = reader.IsDBNull(reader.GetOrdinal("CurrentPeriodEnd")) ? null : reader.GetDateTime(reader.GetOrdinal("CurrentPeriodEnd")),
                        NextBillingDate = reader.IsDBNull(reader.GetOrdinal("NextBillingDate")) ? null : reader.GetDateTime(reader.GetOrdinal("NextBillingDate")),
                    });
                }
            }

            _logger.LogInformation("Found {Count} active booking(s) due for billing processing.", dueBookings.Count);

            // Rent schedule (CQ_01) and combined invoices (CMB, build plan 2.6): the per-booking work is RecurringBillingRun.
            using var scheduleScope = _serviceProvider.CreateScope();
            var run = new RecurringBillingRun(_connectionString, _logger,
                scheduleScope.ServiceProvider.GetService<IBookingScheduleService>(),
                scheduleScope.ServiceProvider.GetService<IBusinessClock>(),
                scheduleScope.ServiceProvider.GetService<ICombinedInvoiceBuilder>());
            await run.BillAsync(conn, dueBookings, stoppingToken);
        }
    }
}
