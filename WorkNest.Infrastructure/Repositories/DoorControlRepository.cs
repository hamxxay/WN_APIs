using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>dbo.WN_DoorControl_Spaces_Get (script DOOR_01_door_control).</summary>
    public sealed class DoorControlRepository : IDoorControlRepository
    {
        private readonly string _connectionString;

        public DoorControlRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        public async Task<DoorSpaces> GetSpacesAsync()
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = new SqlCommand("dbo.WN_DoorControl_Spaces_Get", c) { CommandType = CommandType.StoredProcedure };
                await using var r = await cmd.ExecuteReaderAsync();

                var spaces = new List<DoorSpaceRow>();
                while (await r.ReadAsync())
                    spaces.Add(new DoorSpaceRow(Convert.ToInt32(r["SpaceId"]), r["Code"] as string, r["Name"] as string,
                        r["LocationId"] as int?, r["LocationName"] as string, r["CategoryCode"] as string,
                        r["BookingId"] as int?, r["CustomerName"] as string));

                var locations = new List<DoorLocationDto>();
                if (await r.NextResultAsync())
                    while (await r.ReadAsync())
                        locations.Add(new DoorLocationDto(Convert.ToInt32(r["Id"]), r["Name"] as string ?? ""));

                return new DoorSpaces(spaces, locations);
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { throw new DoorControlNotInstalledException(ex); }
        }

        public async Task<List<DoorUnlockLogRow>> GetUnlocksAsync(DateTime from, DateTime to)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = new SqlCommand("dbo.WN_DoorControl_Unlocks_Get", c) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
                cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;
                await using var r = await cmd.ExecuteReaderAsync();
                var rows = new List<DoorUnlockLogRow>();
                while (await r.ReadAsync())
                    rows.Add(new DoorUnlockLogRow(Convert.ToInt32(r["DeviceId"]), Convert.ToDateTime(r["UnlockedAt"]),
                        r["Action"] as string ?? "", r["Detail"] as string));
                return rows;
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { throw new DoorControlNotInstalledException(ex); }
        }
    }
}
