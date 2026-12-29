using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Read-only Access Dashboard / Activity Log / Analytics over the HIK tables
    /// (WN_HIK_Events, WN_HIK_SyncLog, WN_HIK_Devices). The HIK sync engine archives the
    /// terminal events; this service only reads them.
    /// </summary>
    public class HikAccessService : IHikAccessService
    {
        private const string TimeFormat = "yyyy-MM-ddTHH:mm:ss";

        private readonly IDbRepository _db;

        private readonly IBusinessClock _clock;

        /// <summary>Unlock lines for "who opened the door" (null in tests that don't need them).</summary>
        private readonly IDoorControlRepository? _unlocks;

        /// <summary>The event codes' meanings (WN_HIK_EventCategories); null in tests that don't need them.</summary>
        private readonly IHikSyncRepository? _categories;

        public HikAccessService(IDbRepository db, IBusinessClock clock, IDoorControlRepository? unlocks = null, IHikSyncRepository? categories = null)
        {
            _unlocks = unlocks;
            _categories = categories;
            _db = db;
            _clock = clock;
        }

        public async Task<HikAccessDashboardDto> GetDashboardAsync(int expiringDays = 7, IReadOnlyCollection<int>? locationIds = null)
        {
            expiringDays = Math.Clamp(expiringDays, 1, 60);
            var today = _clock.Today;

            var statsTask = _db.GetHikAccessStatsDbAsync(locationIds);
            var devicesTask = _db.GetHikDevicesAsync(null, locationIds);
            var analyticsTask = _db.GetHikAccessAnalyticsDbAsync(today, today.AddDays(1), locationIds);
            var recentTask = _db.GetHikAccessEventsDbAsync(today, today.AddDays(1), null, null, null, 10, locationIds);
            var expiringTask = _db.GetHikExpiringDbAsync(expiringDays, locationIds);
            await Task.WhenAll(statsTask, devicesTask, analyticsTask, recentTask, expiringTask);

            var s = statsTask.Result;
            var stats = new HikAccessStatsDto
            {
                Devices = Int(s, "devices"),
                DevicesOnline = Int(s, "devicesOnline"),
                ActiveMembers = Int(s, "activeMembers"),
                ExpiredMembers = Int(s, "expiredMembers"),
                Cards = Int(s, "cards"),
                PendingSync = Int(s, "pendingSync"),
                TodayScans = Int(s, "todayScans"),
                YesterdayScans = Int(s, "yesterdayScans"),
                UniqueToday = Int(s, "uniqueToday"),
                DeniedToday = Int(s, "deniedToday")
            };
            stats.TrendPct = stats.YesterdayScans > 0
                ? (int)Math.Round((stats.TodayScans - stats.YesterdayScans) * 100.0 / stats.YesterdayScans)
                : (stats.TodayScans > 0 ? 100 : 0);

            var hourly = Hourly(analyticsTask.Result[0]);
            var (peakLabel, peakCount) = Peak(hourly);
            var recent = await MapEventsAsync(recentTask.Result);

            return new HikAccessDashboardDto
            {
                Stats = stats,
                Devices = devicesTask.Result.ToList(),
                HourlyToday = hourly,
                PeakHourLabel = peakLabel,
                PeakHourCount = peakCount,
                LastEvent = recent.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Name)),
                RecentEvents = recent,
                Expiring = GroupExpiring(expiringTask.Result),
                ExpiringHorizonDays = expiringDays
            };
        }

        public async Task<IEnumerable<HikAccessEventDto>> GetEventsAsync(DateTime? from, DateTime? to, int? deviceId, string? employeeNo, string? name, int limit = 500, IReadOnlyCollection<int>? locationIds = null)
        {
            var rows = await _db.GetHikAccessEventsDbAsync(from, to, deviceId, employeeNo, name, Math.Clamp(limit, 1, 2000), locationIds);
            return await MapEventsAsync(rows);
        }

        /// <summary>
        /// Maps the events and says what released the lock on each unlock: the app / Door control (one query over their
        /// time span), a scan just before, the exit button, or nothing recorded. Which code is which comes from
        /// WN_HIK_EventCategories.Kind (HIK_EVT_01); before that script has run the events show without it.
        /// </summary>
        private async Task<List<HikAccessEventDto>> MapEventsAsync(IEnumerable<IDictionary<string, object?>> rows)
        {
            var events = rows.Select(MapEvent).ToList();
            List<HikEventCategory> kinds;
            try { kinds = _categories == null ? new() : await _categories.GetEventCategoriesAsync(); }
            catch { kinds = new(); }
            var meaning = new DoorEventMeaning(kinds);
            if (!meaning.Known) return events;

            var openings = events
                .Where(e => meaning.IsAnonymousUnlock(e))
                .Select(e => (Event: e, At: DoorUnlockAttribution.At(e)))
                .Where(x => x.At != null)
                .Select(x => (x.Event, At: x.At!.Value))
                .ToList();
            if (_unlocks != null && openings.Count > 0)
            {
                try
                {
                    var unlocks = await _unlocks.GetUnlocksAsync(
                        openings.Min(o => o.At) - DoorUnlockAttribution.Window, openings.Max(o => o.At) + DoorUnlockAttribution.Window);
                    DoorUnlockAttribution.Attach(openings, unlocks);
                }
                catch (DoorControlNotInstalledException) { /* DOOR_01 not run yet: no app / Door control names */ }
                var named = await NameUnlockersAsync(events.Select(e => e.UnlockedBy));
                foreach (var e in events) e.UnlockedBy = named(e.UnlockedBy);
            }
            DoorUnlockAttribution.Explain(events, meaning);
            return events;
        }

        public async Task<IEnumerable<HikSyncActivityDto>> GetSyncActivityAsync(int limit = 200, IReadOnlyCollection<int>? locationIds = null)
        {
            var rows = (await _db.GetHikSyncActivityDbAsync(Math.Clamp(limit, 1, 1000))).ToList();
            if (locationIds != null)
            {
                // Location-bound callers: entries of their locations' machines (+ unassigned); entries with no machine stay.
                var allowed = (await _db.GetHikDevicesAsync(null, locationIds)).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                rows = rows.Where(r => string.IsNullOrWhiteSpace(Str(r, "device_name")) || allowed.Contains(Str(r, "device_name")!)).ToList();
            }
            var parsed = rows.Select(r => (Row: r, Who: DoorUnlockAttribution.Parse(Str(r, "action"), Str(r, "detail")))).ToList();
            var named = await NameUnlockersAsync(parsed.Select(p => p.Who));
            return parsed.Select(p => new HikSyncActivityDto
            {
                Id = Long(p.Row, "id"),
                Action = Str(p.Row, "action"),
                Ok = Bool(p.Row, "ok"),
                Detail = Str(p.Row, "detail"),
                UnlockedBy = named(p.Who),
                Time = Time(p.Row, "ts"),
                EmployeeName = Str(p.Row, "employee_name"),
                DeviceName = Str(p.Row, "device_name")
            }).ToList();
        }

        /// <summary>
        /// Unlock lines written with only an email as the name (e.g. "Unlocked remotely by a@b.com (a@b.com)") get the
        /// user's name from their account, so the log shows the person and their email. One lookup per distinct email.
        /// </summary>
        private async Task<Func<HikUnlockedByDto?, HikUnlockedByDto?>> NameUnlockersAsync(IEnumerable<HikUnlockedByDto?> people)
        {
            static bool NeedsName(HikUnlockedByDto? u) => u != null && u.Email.Length > 0
                && (string.IsNullOrWhiteSpace(u.Name) || u.Name.Equals(u.Email, StringComparison.OrdinalIgnoreCase));
            var emails = people.Where(NeedsName).Select(u => u!.Email).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var email in emails)
            {
                try
                {
                    var row = await _db.GetUserByEmailAsync(email);
                    var name = row?.FirstOrDefault(kv => kv.Key.Equals("Name", StringComparison.OrdinalIgnoreCase)).Value?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(name)) names[email] = name;
                }
                catch { /* keep the email */ }
            }
            return u => NeedsName(u) && names.TryGetValue(u!.Email, out var n) ? u with { Name = n } : u;
        }

        public async Task<HikAccessAnalyticsDto> GetAnalyticsAsync(DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null)
        {
            var (start, end) = Range(from, to);
            var setsTask = _db.GetHikAccessAnalyticsDbAsync(start, end, locationIds);
            var statsTask = _db.GetHikAccessStatsDbAsync(locationIds);
            await Task.WhenAll(setsTask, statsTask);
            var sets = setsTask.Result;

            var hourly = Hourly(sets[0]);
            var (peakLabel, peakCount) = Peak(hourly);
            var totals = sets[3].FirstOrDefault() ?? new Dictionary<string, object?>();

            return new HikAccessAnalyticsDto
            {
                From = start.ToString("yyyy-MM-dd"),
                To = end.AddDays(-1).ToString("yyyy-MM-dd"),
                TotalEvents = Int(totals, "total"),
                UniquePeople = Int(totals, "uniquePeople"),
                Denied = Int(totals, "denied"),
                Hourly = hourly,
                PeakHourLabel = peakLabel,
                PeakHourCount = peakCount,
                Daily = sets[4].Select(r => new HikDailyCountDto
                {
                    Date = r["d"] is DateTime d ? d.ToString("yyyy-MM-dd") : "",
                    Count = Int(r, "cnt")
                }).ToList(),
                Doors = WithPercent(sets[1].Select(r => new HikCountItemDto { Name = Str(r, "name") ?? "", Count = Int(r, "cnt") })),
                TopUsers = WithPercent(sets[2].Select(r => new HikCountItemDto
                {
                    EmployeeNo = Str(r, "employee_no"),
                    Name = Str(r, "name") ?? "",
                    Count = Int(r, "cnt")
                })),
                Methods = new HikMethodSplitDto
                {
                    Fingerprint = Int(totals, "fingerprint"),
                    Face = Int(totals, "face"),
                    Card = Int(totals, "card"),
                    Door = Int(totals, "door"),
                    Other = Math.Max(0, Int(totals, "total") - Int(totals, "fingerprint") - Int(totals, "face") - Int(totals, "card") - Int(totals, "door"))
                },
                DevicesCount = Int(statsTask.Result, "devices"),
                DevicesOnline = Int(statsTask.Result, "devicesOnline")
            };
        }

        public async Task<HikUserAnalyticsDto> GetUserAnalyticsAsync(string? employeeNo, string? name, DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null)
        {
            var (start, end) = Range(from, to);
            var setsTask = _db.GetHikUserAnalyticsDbAsync(employeeNo, name, start, end, locationIds);
            var recentTask = _db.GetHikAccessEventsDbAsync(start, end, null, employeeNo, name, 20, locationIds);
            await Task.WhenAll(setsTask, recentTask);
            var sets = setsTask.Result;

            var profile = sets[0].FirstOrDefault() ?? new Dictionary<string, object?>();
            var totals = sets[3].FirstOrDefault() ?? new Dictionary<string, object?>();
            var hourly = Hourly(sets[2]);
            var (peakLabel, peakCount) = Peak(hourly);

            return new HikUserAnalyticsDto
            {
                EmployeeNo = Str(profile, "employee_no") ?? employeeNo,
                Name = Str(profile, "name") ?? name,
                Room = Str(profile, "room"),
                CardNo = Str(profile, "card_no") ?? Str(totals, "cardNo"),
                Status = Str(profile, "status"),
                ValidEnd = Time(profile, "valid_end"),
                TotalScans = Int(totals, "total"),
                AllTimeScans = Int(sets[4].FirstOrDefault() ?? new Dictionary<string, object?>(), "total"),
                FirstScan = Time(totals, "firstScan"),
                LastScan = Time(totals, "lastScan"),
                PeakHourLabel = peakCount > 0 ? $"{peakLabel} ({peakCount} scans)" : "—",
                Hourly = hourly,
                Doors = WithPercent(sets[1].Select(r => new HikCountItemDto { Name = Str(r, "name") ?? "", Count = Int(r, "cnt") })),
                RecentEvents = recentTask.Result.Select(MapEvent).ToList()
            };
        }

        // ---- Mapping helpers --------------------------------------------------------

        private static HikAccessEventDto MapEvent(IDictionary<string, object?> r)
        {
            var code = r.TryGetValue("access_event", out var c) && c != null ? Convert.ToInt32(c) : (int?)null;
            var cardNo = Str(r, "card_no");
            var label = Str(r, "label");
            if (string.IsNullOrWhiteSpace(label))
                label = $"Event {code}"; // the procedure takes the label from WN_HIK_EventCategories

            return new HikAccessEventDto
            {
                Id = Long(r, "id"),
                DeviceId = Int(r, "device_id"),
                Device = Str(r, "device_name"),
                EmployeeNo = Str(r, "employee_no"),
                Name = Str(r, "name"),
                CardNo = cardNo,
                EventCode = code,
                Label = label!,
                IsDenied = Int(r, "is_denied") == 1,
                Method = MethodFor(code, cardNo),
                Time = Time(r, "event_time")
            };
        }

        private static string MethodFor(int? code, string? cardNo) => code switch
        {
            38 or 39 => "fingerprint",
            75 or 76 or 104 => "face",
            _ when !string.IsNullOrWhiteSpace(cardNo) => "card",
            >= 21 and <= 26 or 31 => "door",
            27 => "remote",
            _ => "other"
        };

        private static List<HikExpiringMemberDto> GroupExpiring(IEnumerable<IDictionary<string, object?>> rows)
        {
            var now = BusinessClock.Default.Now; // machine validity times are Pakistan wall-clock
            return rows
                .GroupBy(r => $"{Str(r, "employee_no")}||{(Str(r, "name") ?? "").Trim().ToLowerInvariant()}")
                .Select(g =>
                {
                    var first = g.First();
                    var end = first["valid_end"] as DateTime?;
                    return new HikExpiringMemberDto
                    {
                        EmployeeNo = Str(first, "employee_no"),
                        Name = Str(first, "name"),
                        ValidEnd = end?.ToString(TimeFormat),
                        Status = end.HasValue && end.Value < now ? "expired" : "expiring",
                        Devices = g.Select(r => Str(r, "device") ?? "").Where(d => d != "").Distinct().ToList()
                    };
                })
                .ToList();
        }

        private static int[] Hourly(IEnumerable<IDictionary<string, object?>> rows)
        {
            var hourly = new int[24];
            foreach (var r in rows)
            {
                var hr = Int(r, "hr");
                if (hr is >= 0 and < 24) hourly[hr] = Int(r, "cnt");
            }
            return hourly;
        }

        private static (string Label, int Count) Peak(int[] hourly)
        {
            var max = hourly.Max();
            if (max == 0) return ("—", 0);
            var hr = Array.IndexOf(hourly, max);
            return ($"{Hour12(hr)} – {Hour12((hr + 1) % 24)}", max);
        }

        private static string Hour12(int hr) => new DateTime(2000, 1, 1, hr, 0, 0).ToString("h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

        private static List<HikCountItemDto> WithPercent(IEnumerable<HikCountItemDto> items)
        {
            var list = items.ToList();
            var total = list.Sum(i => i.Count);
            foreach (var i in list) i.Percent = total > 0 ? (int)Math.Round(i.Count * 100.0 / total) : 0;
            return list;
        }

        /// <summary>Inclusive date range → [from 00:00, to+1 00:00).</summary>
        private static (DateTime Start, DateTime End) Range(DateTime from, DateTime to)
        {
            var start = from.Date;
            var end = to.Date < start ? start : to.Date;
            if ((end - start).TotalDays > 366) start = end.AddDays(-366);
            return (start, end.AddDays(1));
        }

        private static string? Str(IDictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v != null ? Convert.ToString(v) : null;

        private static int Int(IDictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v) : 0;

        private static long Long(IDictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v) : 0;

        private static bool Bool(IDictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v != null && Convert.ToBoolean(v);

        private static string? Time(IDictionary<string, object?> r, string key) =>
            r.TryGetValue(key, out var v) && v is DateTime d ? d.ToString(TimeFormat) : null;
    }
}
