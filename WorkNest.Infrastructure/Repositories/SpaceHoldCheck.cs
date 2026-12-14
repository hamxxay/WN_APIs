using System.Data;
using Microsoft.Data.SqlClient;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// "Is the space still free?" for a booking that is about to hold its space(s) for longer: an end that is cancelled, a room end that is
    /// cancelled, an extension. Only the added period is checked, against every room of every other live booking (dbo.WN_BookingRooms, MRQ_04),
    /// with the status and shift rule of WN_Bookings_Insert / WN_Bookings_Update. Before MRQ_04 each booking has its own space only.
    /// Inside a transaction the same UPDLOCK, HOLDLOCK range as those procedures is taken first, so a new booking of the space waits.
    /// </summary>
    public static class SpaceHoldCheck
    {
        private const int CommandTimeoutSeconds = 30;
        private const string Never = "CAST('9999-12-31' AS DATETIME2)";
        private const string Shift = "ISNULL(NULLIF({0}.ShiftType, N''), N'24_7')";

        /// <summary>The name of a space of the booking that someone else holds in the period a cancelled "End booking" gives back; null when all are free.</summary>
        public static async Task<string?> ForBookingEndAsync(SqlConnection c, SqlTransaction? tx, int endId, CancellationToken ct = default)
        {
            bool rooms = await HasRoomsAsync(c, tx, ct);
            // A room that ended earlier is given back only up to its own end.
            string mine = $@"SELECT b.Id AS BookingId, {(rooms ? "r.SpaceId" : "b.SpaceId")} AS SpaceId, {string.Format(Shift, "b")} AS Shift, b.EndOn AS FromOn,
                    {(rooms ? $"CASE WHEN d.RoomEndDate IS NOT NULL AND DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) < ISNULL(e.PreviousEndOn, {Never}) THEN DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) ELSE ISNULL(e.PreviousEndOn, {Never}) END" : $"ISNULL(e.PreviousEndOn, {Never})")} AS ToOn
                FROM dbo.WN_BookingEnds e JOIN dbo.WN_Bookings b ON b.Id = e.BookingId
                {(rooms ? "JOIN dbo.WN_BookingRooms(NULL) r ON r.BookingId = b.Id LEFT JOIN dbo.WN_BookingDetails d ON d.Id = r.BookingDetailId AND d.SpaceId IS NOT NULL" : "")}
                WHERE e.Id = @id AND e.State = 'Scheduled' AND CAST(b.EndOn AS DATE) = e.EndDate";
            return await FirstTakenAsync(c, tx, mine, rooms, p => p.Add("@id", SqlDbType.Int).Value = endId, ct);
        }

        /// <summary>The name of the room when someone else holds it in the period a cancelled "End room" gives back; null when it is free.</summary>
        public static Task<string?> ForRoomEndAsync(SqlConnection c, SqlTransaction? tx, int roomEndId, CancellationToken ct = default)
        {
            string mine = $@"SELECT b.Id AS BookingId, d.SpaceId, {string.Format(Shift, "b")} AS Shift,
                    DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) AS FromOn, ISNULL(b.EndOn, {Never}) AS ToOn
                FROM dbo.WN_BookingRoomEnds e JOIN dbo.WN_BookingDetails d ON d.Id = e.BookingDetailId JOIN dbo.WN_Bookings b ON b.Id = e.BookingId
                WHERE e.Id = @id AND e.State = 'Scheduled' AND d.RoomEndDate IS NOT NULL";
            return FirstTakenAsync(c, tx, mine, rooms: true, p => p.Add("@id", SqlDbType.Int).Value = roomEndId, ct);   // a room end exists only after MRQ_04
        }

        /// <summary>The name of a space of the booking that someone else holds between its end and <paramref name="newEndDate"/>; null when all are free.</summary>
        public static async Task<string?> ForExtensionAsync(SqlConnection c, int bookingId, DateTime newEndDate, CancellationToken ct = default)
        {
            bool rooms = await HasRoomsAsync(c, null, ct);
            string mine = $@"SELECT b.Id AS BookingId, {(rooms ? "r.SpaceId" : "b.SpaceId")} AS SpaceId, {string.Format(Shift, "b")} AS Shift, b.EndOn AS FromOn,
                    DATEADD(DAY, DATEDIFF(DAY, b.EndOn, @end), b.EndOn) AS ToOn
                FROM dbo.WN_Bookings b {(rooms ? "JOIN dbo.WN_BookingRooms(NULL) r ON r.BookingId = b.Id AND r.EndDate = b.EndOn" : "")}
                WHERE b.Id = @id";
            return await FirstTakenAsync(c, null, mine, rooms, p =>
            {
                p.Add("@id", SqlDbType.Int).Value = bookingId;
                p.Add("@end", SqlDbType.Date).Value = newEndDate.Date;
            }, ct);
        }

        /// <summary>Asked in its own query: a batch that names a missing function fails. Not cached, these are rare actions.</summary>
        private static async Task<bool> HasRoomsAsync(SqlConnection c, SqlTransaction? tx, CancellationToken ct)
        {
            await using var cmd = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_BookingRooms', N'IF') IS NOT NULL THEN 1 ELSE 0 END", c, tx) { CommandTimeout = CommandTimeoutSeconds };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        private static async Task<string?> FirstTakenAsync(SqlConnection c, SqlTransaction? tx, string mine, bool rooms, Action<SqlParameterCollection> bind, CancellationToken ct)
        {
            string held = rooms
                ? "dbo.WN_BookingRooms(NULL) h ON h.SpaceId = m.SpaceId JOIN dbo.WN_Bookings bk ON bk.Id = h.BookingId"
                : "(SELECT Id AS BookingId, SpaceId, StartOn AS StartDate, EndOn AS EndDate FROM dbo.WN_Bookings) h ON h.SpaceId = m.SpaceId JOIN dbo.WN_Bookings bk ON bk.Id = h.BookingId";
            string sql = $@"DECLARE @mine TABLE (BookingId INT, SpaceId INT, Shift NVARCHAR(20), FromOn DATETIME2, ToOn DATETIME2);
                INSERT INTO @mine (BookingId, SpaceId, Shift, FromOn, ToOn)
                {mine};
                DELETE FROM @mine WHERE SpaceId IS NULL OR FromOn >= ToOn;
                {(tx == null ? "" : "DECLARE @lock INT; SELECT @lock = COUNT(*) FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK) WHERE bk.SpaceId IN (SELECT SpaceId FROM @mine);")}
                SELECT TOP 1 COALESCE(NULLIF(s.Name, N''), s.Code, N'This space')
                FROM @mine m
                JOIN {held}
                LEFT JOIN dbo.WN_Spaces s ON s.Id = m.SpaceId
                WHERE bk.Id <> m.BookingId AND bk.IsDeleted = 0 AND bk.BookingStatusId IN (1, 2, 5, 33)
                  AND h.StartDate < m.ToOn AND ISNULL(h.EndDate, {Never}) > m.FromOn
                  AND (m.Shift = N'24_7' OR {string.Format(Shift, "bk")} = N'24_7' OR m.Shift = {string.Format(Shift, "bk")})
                ORDER BY h.StartDate;";
            await using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = CommandTimeoutSeconds };
            bind(cmd.Parameters);
            return await cmd.ExecuteScalarAsync(ct) as string;
        }
    }
}
