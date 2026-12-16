using System.Globalization;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// The billing settings staff may change on the Billing Settings page (dbo.WN_BillingSettings), and the checks on a new value. Pure: the
    /// caller passes the current values. The combined-invoices switch has its own action and is not changed here.
    /// <list type="bullet">
    /// <item><c>GenerationDayOfMonth</c>: the day monthly invoices are made (WN_Billing_GetDueBookings). 1-28, so it exists in every month
    /// (the procedure falls back to 15 outside that), and before the send deadline.</item>
    /// <item><c>SendDeadlineDay</c>: the day by which monthly invoices should be approved and sent (BillingAutomationService). 1-28, after the
    /// generation day.</item>
    /// <item><c>ReminderDaysBeforeDeadline</c>: how many days before the deadline sales executives are reminded (BillingAutomationService).
    /// 0 up to the days between the generation day and the deadline, so reminders never start before the invoices exist.</item>
    /// <item><c>CustomInvoiceAutoApprove</c>: custom invoices are saved already approved (WN_CustomInvoice_Insert, WN_CreateCustomInvoice).
    /// "true" or "false".</item>
    /// </list>
    /// </summary>
    public static class BillingSettingRules
    {
        public const string GenerationDay = "GenerationDayOfMonth";
        public const string SendDeadlineDay = "SendDeadlineDay";
        public const string ReminderDays = "ReminderDaysBeforeDeadline";
        public const string CustomInvoiceAutoApprove = "CustomInvoiceAutoApprove";

        /// <summary>The defaults the code uses when a setting is missing or unreadable.</summary>
        public const int DefaultGenerationDay = 15, DefaultSendDeadlineDay = 18, DefaultReminderDays = 3;

        public static readonly IReadOnlyList<string> Editable = new[] { GenerationDay, SendDeadlineDay, ReminderDays, CustomInvoiceAutoApprove };

        public static bool IsEditable(string? key) => key != null && Editable.Contains(key, StringComparer.Ordinal);

        /// <summary>
        /// Checks <paramref name="value"/> for <paramref name="key"/> against the other current values (<paramref name="current"/>: key to value).
        /// Returns the value to store ("20", "true") or the reason it is refused, written for staff.
        /// </summary>
        public static (string? Value, string? Error) Check(string key, string? value, IReadOnlyDictionary<string, string?> current)
        {
            ArgumentNullException.ThrowIfNull(current);
            string v = (value ?? "").Trim();
            int Current(string k, int fallback) => current.TryGetValue(k, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : fallback;
            int generation = Current(GenerationDay, DefaultGenerationDay), deadline = Current(SendDeadlineDay, DefaultSendDeadlineDay);
            if (generation is < 1 or > 28) generation = DefaultGenerationDay;   // as WN_Billing_GetDueBookings reads it

            switch (key)
            {
                case CustomInvoiceAutoApprove:
                    return v.ToLowerInvariant() switch
                    {
                        "true" or "yes" or "1" => ("true", null),
                        "false" or "no" or "0" => ("false", null),
                        _ => (null, "Choose Yes or No.")
                    };
                case GenerationDay:
                    {
                        if (!TryDay(v, out int day)) return (null, "The generation day must be a whole number from 1 to 28 (a day every month has).");
                        if (day >= deadline) return (null, $"The generation day must be before the send deadline (the {Ordinal(deadline)}).");
                        int reminders = Current(ReminderDays, DefaultReminderDays);
                        if (deadline - reminders < day)
                            return (null, $"Reminders start {reminders} days before the send deadline (the {Ordinal(deadline - reminders)}), before this generation day. Lower the reminder days first.");
                        return (day.ToString(CultureInfo.InvariantCulture), null);
                    }
                case SendDeadlineDay:
                    {
                        if (!TryDay(v, out int day)) return (null, "The send deadline must be a whole number from 1 to 28 (a day every month has).");
                        if (day <= generation) return (null, $"The send deadline must be after the generation day (the {Ordinal(generation)}).");
                        int reminders = Current(ReminderDays, DefaultReminderDays);
                        if (day - reminders < generation)
                            return (null, $"Reminders start {reminders} days before the deadline, which would be before the generation day (the {Ordinal(generation)}). Lower the reminder days first.");
                        return (day.ToString(CultureInfo.InvariantCulture), null);
                    }
                case ReminderDays:
                    {
                        int max = Math.Max(0, deadline - generation);
                        if (!int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int days) || days < 0 || days > max)
                            return (null, $"The reminder days must be a whole number from 0 to {max} (the days between the generation day, the {Ordinal(generation)}, and the send deadline, the {Ordinal(deadline)}).");
                        return (days.ToString(CultureInfo.InvariantCulture), null);
                    }
                default:
                    return (null, "This setting can't be changed here.");
            }
        }

        /// <summary>"1st", "2nd", "3rd", "11th", "22nd".</summary>
        public static string Ordinal(int n)
        {
            int t = n % 100;
            string s = t is >= 11 and <= 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
            return n.ToString(CultureInfo.InvariantCulture) + s;
        }

        private static bool TryDay(string v, out int day) =>
            int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out day) && day is >= 1 and <= 28;
    }
}
