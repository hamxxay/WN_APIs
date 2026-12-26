using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>What the super admin preview page shows for one month.</summary>
    public sealed record CombinedInvoicePreviewResult(DateTime Month, DateTime Today, bool SwitchOn, bool SetUp, IReadOnlyList<PreviewCustomer> Customers);

    /// <summary>The super admin preview: which customers get a combined invoice for a month (see <see cref="CombinedInvoicePreview"/>). Changes nothing.</summary>
    public interface ICombinedInvoicePreviewer
    {
        Task<CombinedInvoicePreviewResult> PreviewAsync(DateTime month, CancellationToken ct = default);
    }

    public sealed class CombinedInvoicePreviewer : ICombinedInvoicePreviewer
    {
        private readonly ICombinedInvoiceRepository _repo;
        private readonly IBookingScheduleService _schedule;
        private readonly IBusinessClock _clock;

        public CombinedInvoicePreviewer(ICombinedInvoiceRepository repo, IBookingScheduleService schedule, IBusinessClock clock)
        {
            _repo = repo;
            _schedule = schedule;
            _clock = clock;
        }

        public async Task<CombinedInvoicePreviewResult> PreviewAsync(DateTime month, CancellationToken ct = default)
        {
            var today = _clock.Today.Date;
            var m = new DateTime(month.Year, month.Month, 1);
            bool setUp = await _repo.IsSetUpAsync(ct);
            bool switchOn = await _repo.IsSwitchOnAsync(ct);
            var rows = await _repo.GetPreviewRowsAsync(today, ct);
            // Old bookings: their projected rent schedule counts (read only).
            var filled = (await ProjectedRentSchedules.FillAsync(rows.Select(r => r.Candidate).ToList(), _schedule, today, ct)).ToDictionary(c => c.BookingId);
            rows = rows.Select(r => r with { Candidate = filled.TryGetValue(r.Candidate.BookingId, out var f) ? f : r.Candidate }).ToList();

            // A booking before its first invoice is judged by the month its monthly bills start, as on its booking page (3.1).
            var after = new Dictionary<int, DateTime?>();
            foreach (var c in rows.Select(r => r.Candidate).Where(c => !c.FirstInvoiceMade && c.HasRentSchedule).DistinctBy(c => c.BookingId))
                after[c.BookingId] = CombinedInvoiceForecaster.MonthAfterFirstInvoice(await _schedule.GetFirstPeriodAsync(c.BookingId, ct), c.EndOn);

            return new CombinedInvoicePreviewResult(m, today, switchOn, setUp, CombinedInvoicePreview.Build(rows, today, m, after));
        }
    }
}
