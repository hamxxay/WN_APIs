using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>Will a booking's monthly invoice be combined, with which bookings and from when (Tasks/combined_invoice_build_plan.md 3.1).</summary>
    public interface ICombinedInvoiceForecaster
    {
        /// <summary>Null when there is nothing to say: the combined-invoice scripts have not run, or the booking was not found.</summary>
        Task<CombineForecast?> ForecastAsync(int bookingId, CancellationToken ct = default);
    }

    /// <summary>
    /// Reads what <see cref="CombinedInvoiceRules.Forecast"/> needs: the customer's running bookings and the two controls (2.2), and, for a
    /// booking before its first invoice, the end of its first-invoice period (its rent table). Changes nothing.
    /// </summary>
    public sealed class CombinedInvoiceForecaster : ICombinedInvoiceForecaster
    {
        private readonly ICombinedInvoiceRepository _repo;
        private readonly IBookingScheduleService _schedule;
        private readonly IBusinessClock _clock;

        public CombinedInvoiceForecaster(ICombinedInvoiceRepository repo, IBookingScheduleService schedule, IBusinessClock clock)
        {
            _repo = repo;
            _schedule = schedule;
            _clock = clock;
        }

        public async Task<CombineForecast?> ForecastAsync(int bookingId, CancellationToken ct = default)
        {
            if (bookingId <= 0 || !await _repo.IsSetUpAsync(ct)) return null;
            var today = _clock.Today.Date;
            var candidates = await ProjectedRentSchedules.FillAsync(await _repo.GetCandidatesAsync(bookingId, today, ct), _schedule, today, ct);
            var me = candidates.FirstOrDefault(c => c.BookingId == bookingId);
            if (me == null) return null;
            var settings = await _repo.GetSettingsAsync(me.CustomerCode, ct);

            var after = new Dictionary<int, DateTime?>();
            if (settings.SwitchOn && !settings.CustomerKeepsSeparate)
                foreach (var c in candidates.Where(c => !c.FirstInvoiceMade && c.HasRentSchedule))
                    after[c.BookingId] = MonthAfterFirstInvoice(await _schedule.GetFirstPeriodAsync(c.BookingId, ct), c.EndOn);
            return CombinedInvoiceRules.Forecast(bookingId, candidates, settings, today, after);
        }

        /// <summary>The month the booking's monthly bills start: the one after its first-invoice period; null when that period reaches its end.</summary>
        public static DateTime? MonthAfterFirstInvoice(ScheduleInvoiceSource? firstPeriod, DateTime? endOn)
        {
            if (firstPeriod == null) return null;
            var end = firstPeriod.Figures.PeriodEnd.Date;
            if (endOn is { } e && e.Date <= end) return null;
            var next = end.AddDays(1);
            return new DateTime(next.Year, next.Month, 1);
        }

        /// <summary>
        /// The answer as API fields: combinedWith (booking numbers) and combinedFrom (the first month), or notCombinedReason; and
        /// combinedInvoiceMessage, one sentence for staff. Nothing is added when <paramref name="forecast"/> is null.
        /// </summary>
        public static void PutInto(IDictionary<string, object?> target, CombineForecast? forecast)
        {
            if (forecast == null) return;
            if (forecast.WillCombine)
            {
                target["combinedWith"] = forecast.CombinedWith;
                target["combinedFrom"] = forecast.CombinedFrom;
            }
            else target["notCombinedReason"] = forecast.NotCombinedReason;
            target["combinedInvoiceMessage"] = forecast.Message;
        }
    }
}
