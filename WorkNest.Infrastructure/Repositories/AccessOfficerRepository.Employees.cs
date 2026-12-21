using Microsoft.Data.SqlClient;
using WorkNest.Application.DTOs.AccessOfficer;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>The Employees tab of the Access page: every person on a confirmed, running booking of the caller's locations.</summary>
    public partial class AccessOfficerRepository
    {
        // Same people, bookings, location and customer rules as dbo.WN_AccessOfficer_Lookup (AO_01), for everyone at once.
        // Added on / by: the customer's request (WN_BookingEmployeeRequests) for this booking and person, if any.
        // Stage 6 (multi-room bookings): the Room column and its location come from the detail's own room (dbo.WN_AccessOfficer_GetEmployees).
        public async Task<List<AccessOfficerEmployeeRow>> EmployeesAsync(string? locationIds)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = new SqlCommand("dbo.WN_AccessOfficer_GetEmployees", c) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 60 };
                cmd.Parameters.Add("@LocationIds", System.Data.SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;

                var list = new List<AccessOfficerEmployeeRow>();
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new AccessOfficerEmployeeRow
                    {
                        PersonId = Int(r, "PersonId") ?? 0,
                        Name = Str(r, "Name") ?? "",
                        IdType = Str(r, "IdType"),
                        IdNumber = Str(r, "IdNumber"),
                        Phone = Str(r, "Phone"),
                        Email = Str(r, "Email"),
                        Customer = Str(r, "Customer"),
                        BookingId = Int(r, "BookingId") ?? 0,
                        BookingDetailId = Int(r, "BookingDetailId") ?? 0,
                        Room = Str(r, "Room") ?? "",
                        SpaceCode = Str(r, "SpaceCode"),
                        SpaceName = Str(r, "SpaceName"),
                        LocationId = Int(r, "LocationId"),
                        Location = Str(r, "Location"),
                        StartOn = Date(r, "StartOn"),
                        AddedAtUtc = r["AddedAt"] is DBNull ? null : DateTime.SpecifyKind(Convert.ToDateTime(r["AddedAt"]), DateTimeKind.Utc),
                        AddedByEmail = Str(r, "AddedByEmail"),
                        AddedByCustomer = Convert.ToBoolean(r["AddedByCustomer"]),
                        OnRoom = Convert.ToBoolean(r["OnRoom"]),
                        AccessEnabled = Convert.ToBoolean(r["AccessEnabled"]),
                        MachineId = Str(r, "MachineId")
                    });
                }
                return list;
            }
            catch (SqlException ex) when (ex.Number is 2812 or 208)
            {
                throw new AccessOfficerDatabaseUpdateMissingException(ex);
            }
        }
    }
}
