using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.API.Services
{
    /// <summary>
    /// Background service that runs every 15 minutes: WN_HIK_AccessSuspension_Run picks bookings with an invoice
    /// unpaid 3 days past its due date (or an expired unpaid booking challan); face and fingerprint for everyone
    /// on the booking are blocked on the Hikvision machines (room + Entrance) until it is paid, then unblocked on
    /// the next run. An offline machine gets the change from the pending-op queue (HikSyncService replays it when
    /// the machine is back). Manual extensions are honoured until their date.
    /// Disable with "HikAccessSuspension:Enabled": false in appsettings.
    /// </summary>
    public class ChallanAccessSuspensionService : BackgroundService
    {
        private readonly ILogger<ChallanAccessSuspensionService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly bool _enabled;
        private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(15);
        private readonly TimeSpan _startupDelay = TimeSpan.FromMinutes(2);
        private readonly ServiceSwitchGate _gate; // on/off switch (api/admin/services): off skips the cycle's work

        public ChallanAccessSuspensionService(ILogger<ChallanAccessSuspensionService> logger, IServiceScopeFactory scopeFactory, IConfiguration configuration,
            IServiceSwitch serviceSwitch)
        {
            _logger = logger;
            _gate = new ServiceSwitchGate(serviceSwitch, BackgroundServiceCatalog.ChallanAccessSuspension, logger);
            _scopeFactory = scopeFactory;
            _enabled = !string.Equals(configuration["HikAccessSuspension:Enabled"], "false", StringComparison.OrdinalIgnoreCase);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_enabled)
            {
                _logger.LogInformation("WorkNest Challan Access Suspension Service is disabled (HikAccessSuspension:Enabled = false).");
                return;
            }

            _logger.LogInformation("WorkNest Challan Access Suspension Service started.");
            try { await Task.Delay(_startupDelay, stoppingToken); } catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await _gate.IsOnAsync(stoppingToken))
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var suspension = scope.ServiceProvider.GetRequiredService<IHikAccessSuspensionService>();
                        var applied = await suspension.RunAccessSuspensionCycleAsync(stoppingToken);
                        _logger.LogInformation("Challan access suspension cycle complete. {Count} booking(s) updated on the machines.", applied);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error occurred during challan access suspension cycle.");
                }

                try { await Task.Delay(_checkInterval, stoppingToken); } catch (OperationCanceledException) { break; }
            }

            _logger.LogInformation("WorkNest Challan Access Suspension Service stopping.");
        }
    }
}
