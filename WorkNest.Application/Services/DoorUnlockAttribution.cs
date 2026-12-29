using System.Text.RegularExpressions;
using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Services
{
    /// <summary>Who unlocked: read from the WN_HIK_SyncLog unlock lines, and put on the "door opened" events they caused.</summary>
    public static class DoorUnlockAttribution
    {
        /// <summary>
        /// How far apart the opening and its unlock line may be, either side: the line is written after the machine
        /// answers (usually 1-2 s after the "door opened" event), and the machine's clock differs a little.
        /// </summary>
        public static readonly TimeSpan Window = TimeSpan.FromSeconds(20);

        // The texts written by HikEnrollmentService.OpenDoorOfAsync (app) and DoorControlService (Door control).
        private static readonly Regex App = new(
            @"^(?:Unlocked from the app by (?<name>.+?) \((?<email>[^()]*)\) for |App unlock by (?<name>.+?) \((?<email>[^()]*)\) failed)",
            RegexOptions.Singleline);
        private static readonly Regex Remote = new(
            @"^(?:Unlocked remotely by (?<name>.+?) \((?<email>[^()]*)\) from Door control for |Remote unlock by (?<name>.+?) \((?<email>[^()]*)\) failed for )",
            RegexOptions.Singleline);

        public static HikUnlockedByDto? Parse(string? action, string? detail)
        {
            var (pattern, via) = action switch
            {
                "mobile-unlock" => (App, "app"),
                "remote-unlock" => (Remote, "remote"),
                _ => (null, "")
            };
            var match = pattern?.Match(detail ?? "");
            return match?.Success == true
                ? new HikUnlockedByDto(match.Groups["name"].Value.Trim(), match.Groups["email"].Value.Trim(), via)
                : null;
        }

        /// <summary>
        /// Sets UnlockedBy on "door opened" events with no person: same machine, inside the window, nearest first,
        /// and one unlock explains at most one opening.
        /// </summary>
        public static void Attach(IEnumerable<(HikAccessEventDto Event, DateTime At)> events, IReadOnlyList<DoorUnlockLogRow> unlocks)
        {
            var byDevice = unlocks.Select((u, i) => (Unlock: u, Index: i, Who: Parse(u.Action, u.Detail)))
                .Where(u => u.Who != null)
                .ToLookup(u => u.Unlock.DeviceId);
            var pairs =
                from e in events
                from u in byDevice[e.Event.DeviceId]
                let gap = e.At - u.Unlock.At
                where gap.Duration() <= Window
                orderby gap.Duration(), e.At
                select (e.Event, u.Index, u.Who);

            var used = new HashSet<int>();
            foreach (var (ev, index, who) in pairs)
                if (ev.UnlockedBy == null && used.Add(index)) ev.UnlockedBy = who;
        }

        /// <summary>How close an exit-button press is to the unlock it caused (same moment, machine time).</summary>
        public static readonly TimeSpan ExitWindow = TimeSpan.FromSeconds(2);
        /// <summary>How long before an unlock a person's scan can have caused it.</summary>
        public static readonly TimeSpan ScanBefore = TimeSpan.FromSeconds(3);

        public static DateTime? At(HikAccessEventDto e) =>
            DateTime.TryParse(e.Time, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null;

        /// <summary>
        /// Sets UnlockSource on every unlock event: app / remote (already named by Attach), the scan of a person on the
        /// same machine just before it (fingerprint / face / card), the exit button pressed at the same moment (exit),
        /// or none. Only events in the list are compared, so a filter that hides the neighbours shows "none".
        /// </summary>
        public static void Explain(List<HikAccessEventDto> events, DoorEventMeaning meaning)
        {
            var byDevice = events.Select(e => (Event: e, At: At(e))).Where(x => x.At != null)
                .Select(x => (x.Event, At: x.At!.Value)).ToLookup(x => x.Event.DeviceId);
            foreach (var group in byDevice)
            {
                var list = group.ToList();
                foreach (var (ev, at) in list.Where(x => meaning.IsUnlock(x.Event.EventCode)))
                {
                    if (ev.UnlockedBy != null) { ev.UnlockSource = ev.UnlockedBy.Via; continue; }
                    if (!string.IsNullOrWhiteSpace(ev.Name)) { ev.UnlockSource = "credential"; continue; }

                    var scan = list
                        .Where(x => meaning.IsCredentialOk(x.Event.EventCode)
                                    && !string.IsNullOrWhiteSpace(x.Event.Name ?? x.Event.EmployeeNo))
                        .Select(x => (x.Event, Gap: at - x.At))
                        .Where(x => x.Gap >= TimeSpan.FromSeconds(-1) && x.Gap <= ScanBefore)
                        .OrderBy(x => x.Gap.Duration())
                        .Select(x => x.Event)
                        .FirstOrDefault();
                    if (scan != null)
                    {
                        ev.UnlockSource = scan.Method is "fingerprint" or "face" or "card" ? scan.Method : "credential";
                        ev.UnlockPerson = scan.Name;
                        ev.UnlockPersonNo = scan.EmployeeNo;
                        continue;
                    }
                    var exit = list.Any(x => meaning.IsExitPress(x.Event.EventCode) && (x.At - at).Duration() <= ExitWindow);
                    ev.UnlockSource = exit ? "exit" : "none";
                }
            }
        }
    }

    /// <summary>What the machine event codes mean, from WN_HIK_EventCategories.Kind (HIK_EVT_01).</summary>
    public sealed class DoorEventMeaning
    {
        private readonly HashSet<int> _unlock, _exitPress, _credentialOk;

        public DoorEventMeaning(IEnumerable<HikEventCategory> categories)
        {
            var list = categories.ToList();
            HashSet<int> Of(string kind) =>
                list.Where(c => string.Equals(c.Kind, kind, StringComparison.OrdinalIgnoreCase)).Select(c => c.Code).ToHashSet();
            _unlock = Of("unlock");
            _exitPress = Of("exit-press");
            _credentialOk = Of("credential-ok");
        }

        /// <summary>False before HIK_EVT_01 has run (no code is marked).</summary>
        public bool Known => _unlock.Count > 0;
        public bool IsUnlock(int? code) => code is int c && _unlock.Contains(c);
        public bool IsExitPress(int? code) => code is int c && _exitPress.Contains(c);
        public bool IsCredentialOk(int? code) => code is int c && _credentialOk.Contains(c);
        public bool IsAnonymousUnlock(HikAccessEventDto e) =>
            IsUnlock(e.EventCode) && string.IsNullOrWhiteSpace(e.Name) && string.IsNullOrWhiteSpace(e.EmployeeNo);
    }
}
