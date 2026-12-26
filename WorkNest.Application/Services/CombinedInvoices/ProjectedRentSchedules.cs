using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>
    /// Old bookings have no stored rent schedule, only the table the Rent Schedule page projects from their own terms and invoices.
    /// For combined invoices that projected table counts as their schedule: the preview and the booking-page forecast read it (nothing is
    /// stored), and the billing run stores it just before combining (<see cref="IBookingScheduleService.EnsureStoredAsync"/>, as Create Booking does).
    /// </summary>
    public static class ProjectedRentSchedules
    {
        /// <summary>A booking that could combine if it had a schedule: running, not a day pass, none stored.</summary>
        public static bool NeedsOne(CombineCandidate c, DateTime today) =>
            !c.HasRentSchedule
            && CombinedInvoiceRules.IsRunning(c, today)
            && !string.Equals(c.BookingKind?.Trim(), "DayPass", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The candidates with each old booking's projected table filled in (HasRentSchedule, next un-invoiced month). Read only.
        /// A booking whose table cannot be projected (meeting room, no dates, scripts missing) is left as it was.
        /// </summary>
        public static async Task<IReadOnlyList<CombineCandidate>> FillAsync(IReadOnlyList<CombineCandidate> candidates, IBookingScheduleService schedule,
            DateTime today, CancellationToken ct = default)
        {
            var cache = new Dictionary<int, CombineCandidate>();
            var result = new List<CombineCandidate>(candidates.Count);
            foreach (var c in candidates)
            {
                if (!NeedsOne(c, today)) { result.Add(c); continue; }
                if (!cache.TryGetValue(c.BookingId, out var filled))
                {
                    filled = c;
                    try
                    {
                        var view = (await schedule.GetAsync(c.BookingId, ct)).Schedule;
                        if (view.Rows.Count > 0)
                        {
                            var next = view.Rows.OrderBy(r => r.PeriodStart).FirstOrDefault(r => r.InvoiceId == null && !r.Locked);
                            filled = c with { HasRentSchedule = true, NextPeriodStart = next?.PeriodStart, NextPeriodEnd = next?.PeriodEnd };
                        }
                    }
                    catch (Exception) { /* no projection for this booking: judged as before */ }
                    cache[c.BookingId] = filled;
                }
                result.Add(filled);
            }
            return result;
        }

        /// <summary>Stores the projected table of each old booking among the candidates. True when any was stored (read the candidates again).</summary>
        public static async Task<bool> StoreAsync(IReadOnlyList<CombineCandidate> candidates, IBookingScheduleService schedule, DateTime today,
            CancellationToken ct = default)
        {
            bool any = false;
            foreach (var id in candidates.Where(c => NeedsOne(c, today)).Select(c => c.BookingId).Distinct())
            {
                try { any |= await schedule.EnsureStoredAsync(id, ct) > 0; }
                catch (Exception) { /* left without a schedule: the rules say why */ }
            }
            return any;
        }
    }
}
