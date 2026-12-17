using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.CombinedInvoices
{
    /// <summary>One running booking for the preview: the rules' inputs plus what the page shows (the repository fills it in).</summary>
    public sealed record CombinePreviewRow(CombineCandidate Candidate, string? CustomerName, string? CustomerCompany, string? LocationName,
        string? SpaceName, bool KeepsSeparate);

    /// <summary>Where one booking stands for the month asked about.</summary>
    public static class PreviewStatus
    {
        /// <summary>On a combined invoice for the month.</summary>
        public const string Combined = "combined";
        /// <summary>Will be combined, but from a later month.</summary>
        public const string Later = "later";
        /// <summary>Billed on its own; the reason says why.</summary>
        public const string Separate = "separate";
    }

    public sealed record PreviewBooking(int BookingId, string? SpaceName, DateTime? NextMonth, string Status,
        IReadOnlyList<int> CombinedWith, DateTime? CombinedFrom, string? Reason);

    /// <summary>
    /// One customer at one location with two or more running bookings. <see cref="Invoices"/>: the combined invoices the month will have,
    /// each as its booking numbers in ascending order (usually one; two when, say, two bookings are monthly and two quarterly).
    /// <see cref="Status"/> is the best of its bookings' statuses; <see cref="CombinedFrom"/> is, for "later", the first month any combine.
    /// </summary>
    public sealed record PreviewCustomer(string CustomerCode, string? CustomerName, string? CustomerCompany, int LocationId, string? LocationName,
        bool KeepsSeparate, string Status, IReadOnlyList<IReadOnlyList<int>> Invoices, DateTime? CombinedFrom, IReadOnlyList<PreviewBooking> Bookings);

    /// <summary>
    /// The super admin preview: which customers get a combined invoice for a given month, and why the others do not. Pure, built on
    /// <see cref="CombinedInvoiceRules.Forecast"/>, so it says exactly what each booking's page says. The system switch is taken as on (the
    /// preview shows what the switch would do); the customer's "keep invoices separate" option is respected.
    /// </summary>
    public static class CombinedInvoicePreview
    {
        /// <summary>
        /// <paramref name="month"/> is any day of the month asked about. <paramref name="monthAfterFirstInvoice"/>: for a booking before its
        /// first invoice, the month its monthly bills start (see <see cref="CombinedInvoiceForecaster.MonthAfterFirstInvoice"/>).
        /// </summary>
        public static IReadOnlyList<PreviewCustomer> Build(IReadOnlyList<CombinePreviewRow> rows, DateTime today, DateTime month,
            IReadOnlyDictionary<int, DateTime?> monthAfterFirstInvoice)
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentNullException.ThrowIfNull(monthAfterFirstInvoice);
            var m = new DateTime(month.Year, month.Month, 1);
            var result = new List<PreviewCustomer>();

            var groups = rows
                .Where(r => !string.IsNullOrWhiteSpace(r.Candidate.CustomerCode))
                .GroupBy(r => (Code: r.Candidate.CustomerCode!.Trim().ToUpperInvariant(), r.Candidate.LocationId))
                .Where(g => g.Select(r => r.Candidate.BookingId).Distinct().Count() >= 2);

            foreach (var g in groups)
            {
                var list = g.GroupBy(r => r.Candidate.BookingId).Select(x => x.First()).OrderBy(r => r.Candidate.BookingId).ToList();
                var candidates = list.Select(r => r.Candidate).ToList();
                var byId = candidates.ToDictionary(c => c.BookingId);
                bool keep = list.Any(r => r.KeepsSeparate);
                var settings = new CombineSettings(SwitchOn: true, CustomerKeepsSeparate: keep);

                // Each booking's forecast, and the partners it is billed with for the month.
                var forecasts = new Dictionary<int, CombineForecast>();
                var parent = candidates.ToDictionary(c => c.BookingId, c => c.BookingId);
                int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
                foreach (var c in candidates)
                {
                    var f = CombinedInvoiceRules.Forecast(c.BookingId, candidates, settings, today, monthAfterFirstInvoice);
                    forecasts[c.BookingId] = f;
                    if (!f.WillCombine || OutBy(c, m)) continue;
                    foreach (var w in f.With.Where(w => w.From <= m && byId.TryGetValue(w.BookingId, out var o) && !OutBy(o, m)))
                    {
                        int a = Find(c.BookingId), b = Find(w.BookingId);
                        if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
                    }
                }
                var invoices = candidates.GroupBy(c => Find(c.BookingId))
                    .Where(x => x.Count() > 1)
                    .Select(x => (IReadOnlyList<int>)x.Select(c => c.BookingId).OrderBy(id => id).ToList())
                    .OrderBy(x => x[0]).ToList();
                var onInvoice = invoices.SelectMany(x => x.Select(id => (id, x))).ToDictionary(t => t.id, t => t.x);

                var bookings = new List<PreviewBooking>();
                foreach (var r in list)
                {
                    var c = r.Candidate;
                    var f = forecasts[c.BookingId];
                    DateTime? next = NextMonth(c, monthAfterFirstInvoice);
                    if (onInvoice.TryGetValue(c.BookingId, out var inv))
                        bookings.Add(new PreviewBooking(c.BookingId, r.SpaceName, next, PreviewStatus.Combined,
                            inv.Where(id => id != c.BookingId).ToList(), f.CombinedFrom, null));
                    else if (f.WillCombine && f.With.Any(w => w.From > m))
                        bookings.Add(new PreviewBooking(c.BookingId, r.SpaceName, next, PreviewStatus.Later,
                            f.CombinedWith, f.With.Where(w => w.From > m).Min(w => w.From), f.Message));
                    else
                        bookings.Add(new PreviewBooking(c.BookingId, r.SpaceName, next, PreviewStatus.Separate,
                            Array.Empty<int>(), null, SeparateReason(c, f, m, onInvoice, forecasts)));
                }

                string status = bookings.Any(b => b.Status == PreviewStatus.Combined) ? PreviewStatus.Combined
                    : bookings.Any(b => b.Status == PreviewStatus.Later) ? PreviewStatus.Later
                    : PreviewStatus.Separate;
                DateTime? from = status == PreviewStatus.Later ? bookings.Where(b => b.Status == PreviewStatus.Later).Min(b => b.CombinedFrom) : null;
                var first = list[0];
                result.Add(new PreviewCustomer(first.Candidate.CustomerCode!.Trim(), first.CustomerName, first.CustomerCompany,
                    g.Key.LocationId, first.LocationName, keep, status, invoices, from, bookings));
            }

            static int Rank(string s) => s == PreviewStatus.Combined ? 0 : s == PreviewStatus.Later ? 1 : 2;
            return result.OrderBy(x => Rank(x.Status)).ThenBy(x => x.CombinedFrom).ThenBy(x => x.CustomerName ?? x.CustomerCode, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.LocationId).ToList();
        }

        /// <summary>The booking is not billed for <paramref name="m"/>: it has ended, or its notice exit date is before the month.</summary>
        private static bool OutBy(CombineCandidate c, DateTime m) => CombinedInvoiceRules.EndsBefore(c, m) || CombinedInvoiceRules.LeavesBefore(c, m);

        private static DateTime? NextMonth(CombineCandidate c, IReadOnlyDictionary<int, DateTime?> after)
        {
            DateTime? d = c.FirstInvoiceMade ? c.NextPeriodStart : (after.TryGetValue(c.BookingId, out var x) ? x : null);
            return d is { } v ? new DateTime(v.Year, v.Month, 1) : null;
        }

        /// <summary>
        /// Why a booking is not on a combined invoice for the month, in one sentence. Its own problem (no rent schedule, kept separate...) as
        /// the forecast gives it. Otherwise one of the forecast's reasons, against: a booking on the month's combined invoice, else a booking
        /// that could combine with others, else the first. When the forecast combines it, what stops it in this month.
        /// </summary>
        private static string SeparateReason(CombineCandidate c, CombineForecast f, DateTime m,
            IReadOnlyDictionary<int, IReadOnlyList<int>> onInvoice, IReadOnlyDictionary<int, CombineForecast> forecasts)
        {
            if (!f.WillCombine)
            {
                if (f.LeftOut.Count == 0) return f.NotCombinedReason ?? "";
                bool CouldCombine(int id) => forecasts.TryGetValue(id, out var o) && (o.WillCombine || o.LeftOut.Count > 0);
                var pick = f.LeftOut.FirstOrDefault(x => onInvoice.ContainsKey(x.BookingId))
                    ?? f.LeftOut.FirstOrDefault(x => CouldCombine(x.BookingId))
                    ?? f.LeftOut[0];
                return pick.Reason;
            }
            string month = CombinedInvoiceRules.MonthName(m);
            if (CombinedInvoiceRules.EndsBefore(c, m)) return $"This booking ends before {month}.";
            if (CombinedInvoiceRules.LeavesBefore(c, m)) return $"This booking is under notice and leaves before {month}.";
            return $"The bookings it would be combined with are not billed for {month}.";
        }
    }
}
