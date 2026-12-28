using System.Text.RegularExpressions;
using WorkNest.Application.DTOs.HikDevice;

namespace WorkNest.Application.Services
{
    /// <summary>Who unlocked: read from the WN_HIK_SyncLog unlock lines, and put on the "door opened" events they caused.</summary>
    public static class DoorUnlockAttribution
    {
        public const int DoorOpenedEvent = 21;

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
                where IsAnonymousOpening(e.Event)
                from u in byDevice[e.Event.DeviceId]
                let gap = e.At - u.Unlock.At
                where gap.Duration() <= Window
                orderby gap.Duration(), e.At
                select (e.Event, u.Index, u.Who);

            var used = new HashSet<int>();
            foreach (var (ev, index, who) in pairs)
                if (ev.UnlockedBy == null && used.Add(index)) ev.UnlockedBy = who;
        }

        public static bool IsAnonymousOpening(HikAccessEventDto e) =>
            e.EventCode == DoorOpenedEvent && string.IsNullOrWhiteSpace(e.Name) && string.IsNullOrWhiteSpace(e.EmployeeNo);
    }
}
