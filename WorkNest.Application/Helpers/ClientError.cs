using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// The text of an exception that may be sent to the client. Messages written for users (business rules thrown by
    /// the app, RAISERROR / THROW 50000+ of the procedures) are kept; anything else is logged and replaced.
    /// </summary>
    public static class ClientError
    {
        public const string Generic = "Something went wrong. Please try again or contact support.";

        /// <summary>Set once at startup (Program.cs).</summary>
        public static ILogger? Logger { get; set; }

        public static string Message(Exception ex)
        {
            if (IsForUser(ex)) return ex.Message;
            Logger?.LogError(ex, "Exception hidden from the client");
            // SqlException has no reference in this project: its Number is read by name.
            return ex.GetType().GetProperty("Number")?.GetValue(ex) switch
            {
                2601 or 2627 => "This record already exists.",
                547 => "This item is linked to other records, so it can't be changed or removed.",
                _ => Generic
            };
        }

        private static bool IsForUser(Exception ex)
        {
            if (ex.GetType().Name == "SqlException")
                return ex.GetType().GetProperty("Number")?.GetValue(ex) is int number && number >= 50000;
            if (ex is ArgumentNullException or ObjectDisposedException) return false;
            // The app's own rule exceptions, and the standard ones it throws with a sentence for the user.
            return ex.GetType().Namespace?.StartsWith("WorkNest", StringComparison.Ordinal) == true
                || ex is ArgumentException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException;
        }
    }
}
