using System.Data;
using Microsoft.Data.SqlClient;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// "Is the space still free?" for a booking that is about to hold its space(s) for longer: an end that is cancelled, a room end that is
    /// cancelled, an extension. Only the added period is checked, against every room of every other live booking (dbo.WN_BookingRooms, MRQ_04),
    /// with the status and shift rule of WN_Bookings_Insert / WN_Bookings_Update (dbo.WN_SpaceHold_* procedures, SQLMOVE_28).
    /// Inside a transaction the same UPDLOCK, HOLDLOCK range as those procedures is taken first, so a new booking of the space waits.
    /// </summary>
    public static class SpaceHoldCheck
    {
        private const int CommandTimeoutSeconds = 30;

        /// <summary>The name of a space of the booking that someone else holds in the period a cancelled "End booking" gives back; null when all are free.</summary>
        public static Task<string?> ForBookingEndAsync(SqlConnection c, SqlTransaction? tx, int endId, CancellationToken ct = default) =>
            FirstTakenAsync(c, tx, "dbo.WN_SpaceHold_ForBookingEnd", p => p.Add("@id", SqlDbType.Int).Value = endId, takeLock: tx != null, ct);

        /// <summary>The name of the room when someone else holds it in the period a cancelled "End room" gives back; null when it is free.</summary>
        public static Task<string?> ForRoomEndAsync(SqlConnection c, SqlTransaction? tx, int roomEndId, CancellationToken ct = default) =>
            FirstTakenAsync(c, tx, "dbo.WN_SpaceHold_ForRoomEnd", p => p.Add("@id", SqlDbType.Int).Value = roomEndId, takeLock: tx != null, ct);

        /// <summary>The name of a space of the booking that someone else holds between its end and <paramref name="newEndDate"/>; null when all are free.</summary>
        public static Task<string?> ForExtensionAsync(SqlConnection c, int bookingId, DateTime newEndDate, CancellationToken ct = default) =>
            FirstTakenAsync(c, null, "dbo.WN_SpaceHold_ForExtension", p =>
            {
                p.Add("@id", SqlDbType.Int).Value = bookingId;
                p.Add("@end", SqlDbType.Date).Value = newEndDate.Date;
            }, takeLock: null, ct);

        /// <param name="takeLock">true / false: the procedure's @TakeLock (true inside a transaction); null: the procedure has no lock step.</param>
        private static async Task<string?> FirstTakenAsync(SqlConnection c, SqlTransaction? tx, string procedure, Action<SqlParameterCollection> bind, bool? takeLock, CancellationToken ct)
        {
            await using var cmd = new SqlCommand(procedure, c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            bind(cmd.Parameters);
            if (takeLock is bool l) cmd.Parameters.Add("@TakeLock", SqlDbType.Bit).Value = l;
            return await cmd.ExecuteScalarAsync(ct) as string;
        }
    }
}
