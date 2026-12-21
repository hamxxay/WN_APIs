using Microsoft.Data.SqlClient;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// WN_HIK_Devices.LocationId (added by WN_HIK_Devices_LocationId.txt) decides which location a machine belongs to.
    /// The machine queries are procedures (SQLMOVE_20 / SQLMOVE_21, @Locs); this check is left only for saving a machine's
    /// location, whose screen asks for the script when the column is missing.
    /// </summary>
    internal static class DeviceLocationSql
    {
        private static bool? _hasColumn;

        public static async Task<bool> HasColumnAsync(SqlConnection open)
        {
            if (_hasColumn == true) return true;  // once present it never goes away; a missing column is re-checked
            await using var cmd = new SqlCommand("dbo.WN_Schema_CheckColumn", open) { CommandType = System.Data.CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@TableName", "dbo.WN_HIK_Devices");
            cmd.Parameters.AddWithValue("@ColumnName", "LocationId");
            _hasColumn = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            return _hasColumn.Value;
        }
    }
}
