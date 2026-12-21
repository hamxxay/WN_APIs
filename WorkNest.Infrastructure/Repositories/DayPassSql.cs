using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Keeps Day Pass bookings (WN_Bookings.BookingKind = 'DayPass') out of the recurring paths.
    /// </summary>
    public static class DayPassSql
    {
        /// <summary>True when the booking is a day pass (dbo.WN_Bookings_IsDayPass, DP_01).</summary>
        public static async Task<bool> IsDayPassAsync(SqlConnection c, int bookingId, SqlTransaction? tx = null, CancellationToken ct = default)
        {
            await using var cmd = new SqlCommand("dbo.WN_Bookings_IsDayPass", c, tx) { CommandType = System.Data.CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@b", bookingId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }
    }
}
