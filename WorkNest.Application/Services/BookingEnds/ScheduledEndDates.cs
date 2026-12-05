using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.BookingEnds
{
    /// <summary>
    /// The "Ending on" badge: adds ScheduledEndDate ("yyyy-MM-dd", or null; scheduledEndDate in the JSON) to booking rows, from one
    /// query for all the rows (the open WN_BookingEnds row). Never breaks a list: no repository, no table yet (BE_01 not run)
    /// or a read error all give null.
    /// </summary>
    public static class ScheduledEndDates
    {
        public const string Key = "ScheduledEndDate";
        /// <summary>The booking kind ("DayPass", ...; bookingKind in the JSON), so the list can hide "End booking" for a day pass. Added only when the row has none.</summary>
        public const string KindKey = "BookingKind";

        public static int BookingIdOf(IDictionary<string, object?> r) =>
            (r.TryGetValue("BookingId", out var v) || r.TryGetValue("Id", out v)) && v is not null && v is not DBNull && int.TryParse(v.ToString(), out var id) ? id : 0;

        /// <summary>The open end date of each booking; empty when there is no repository or it can't be read.</summary>
        public static async Task<IReadOnlyDictionary<int, DateTime>> OfAsync(IBookingEndRepository? repo, IEnumerable<int> bookingIds)
        {
            var ids = bookingIds.Where(i => i > 0).Distinct().ToList();
            if (repo == null || ids.Count == 0) return new Dictionary<int, DateTime>();
            try { return await repo.GetScheduledEndDatesAsync(ids); }
            catch (Exception) { return new Dictionary<int, DateTime>(); }
        }

        /// <summary>The booking kind of each booking; empty when there is no repository or it can't be read.</summary>
        public static async Task<IReadOnlyDictionary<int, string?>> KindsAsync(IBookingEndRepository? repo, IEnumerable<int> bookingIds)
        {
            var ids = bookingIds.Where(i => i > 0).Distinct().ToList();
            if (repo == null || ids.Count == 0) return new Dictionary<int, string?>();
            try { return await repo.GetBookingKindsAsync(ids) ?? new Dictionary<int, string?>(); }
            catch (Exception) { return new Dictionary<int, string?>(); }
        }

        public static string? Format(IReadOnlyDictionary<int, DateTime> ends, int bookingId) =>
            ends.TryGetValue(bookingId, out var d) ? d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;

        /// <summary>Adds the key to every dictionary row (rows of another shape are left alone). Does nothing without a repository.</summary>
        public static async Task PutAsync(IBookingEndRepository? repo, IEnumerable<object?> rows)
        {
            if (repo == null) return;
            var dicts = rows.OfType<IDictionary<string, object?>>().ToList();
            if (dicts.Count == 0) return;
            var ids = dicts.Select(BookingIdOf).ToList();
            var ends = await OfAsync(repo, ids);
            var kinds = await KindsAsync(repo, ids);
            foreach (var r in dicts)
            {
                int id = BookingIdOf(r);
                r[Key] = Format(ends, id);
                if (!r.ContainsKey(KindKey)) r[KindKey] = kinds.TryGetValue(id, out var k) ? k : null;
            }
        }
    }
}
