using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.API.Services
{
    /// <summary>
    /// Background service that runs every 15 minutes: completes the booking ends whose end date has passed (door removal and status 88 Ended),
    /// through IBookingEndService.CompleteDueAsync, then the due room ends of multi-room bookings (IBookingRoomEndService.CompleteDueAsync), in a new DI scope per run. Safe to run often or twice: an end that is no longer
    /// Scheduled is skipped, and a same-day end is normally finished by the end request itself.
    /// On/off: the BookingEndCompletion service switch (api/admin/services); no appsettings flag.
    /// </summary>
    public class BookingEndCompletionService : BackgroundService
    {
        private readonly ILogger<BookingEndCompletionService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(15);
        private readonly TimeSpan _startupDelay = TimeSpan.FromSeconds(30);
        private readonly ServiceSwitchGate _gate; // on/off switch (api/admin/services): off skips the cycle's work

        public BookingEndCompletionService(ILogger<BookingEndCompletionService> logger, IServiceScopeFactory scopeFactory, IServiceSwitch serviceSwitch)
        {
            _logger = logger;
            _gate = new ServiceSwitchGate(serviceSwitch, BackgroundServiceCatalog.BookingEndCompletion, logger);
            _scopeFactory = scopeFactory;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("WorkNest End Booking Completion Service started.");
            try { await Task.Delay(_startupDelay, stoppingToken); } catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await _gate.IsOnAsync(stoppingToken))
                    {
                        using var scope = _scopeFactory.CreateScope();
                        try
                        {
                            var ends = scope.ServiceProvider.GetRequiredService<IBookingEndService>();
                            // Bookings whose notice exit date has passed: ended on that date (status Ended, doors removed).
                            var afterNotice = await ends.EndAfterNoticesAsync();
                            if (afterNotice > 0)
                                _logger.LogInformation("Notice periods: {Count} booking(s) ended on their exit date.", afterNotice);
                            var completed = await ends.CompleteDueAsync();
                            if (completed > 0)
                                _logger.LogInformation("End booking completion: {Count} booking end(s) completed.", completed);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                        {
                            _logger.LogError(ex, "Error occurred during end booking completion.");
                        }

                        // End room (multi-room bookings): its own try, so a failure in one never stops the other.
                        try
                        {
                            // GetService: a host without the room-end service (older wiring, tests) just skips this part.
                            var roomEnds = scope.ServiceProvider.GetService<IBookingRoomEndService>();
                            var completedRooms = roomEnds == null ? 0 : await roomEnds.CompleteDueAsync();
                            if (completedRooms > 0)
                                _logger.LogInformation("End room completion: {Count} room end(s) completed.", completedRooms);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                        {
                            _logger.LogError(ex, "Error occurred during end room completion.");
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error occurred during end booking completion.");
                }

                try { await Task.Delay(_checkInterval, stoppingToken); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
