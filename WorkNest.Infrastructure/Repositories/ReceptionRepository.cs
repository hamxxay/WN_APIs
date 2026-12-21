using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Reception;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Front desk (api/reception/*): reads of dbo.WN_Contacts / WN_Bookings / WN_Spaces / WN_Invoices, and the writes of the
    /// columns script ROLE_01_receptionist adds, through procedures (SQLMOVE_26). Column checks (COL_LENGTH, the set-up checks for check-in and
    /// tour extras) are cached for a minute, so the API notices the script soon
    /// after it is run, no restart needed.
    /// </summary>
    public class ReceptionRepository : IReceptionRepository
    {
        private readonly string _connectionString;
        private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
        private static (bool Value, DateTime At) _checkIn, _tour;

        public ReceptionRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync()
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            return c;
        }

        private static SqlCommand SP(string name, SqlConnection c) => new(name, c) { CommandType = CommandType.StoredProcedure };

        private async Task<bool> ColumnsExistAsync(params (string Table, string Column)[] columns)
        {
            await using var c = await OpenAsync();
            var sql = string.Join(" AND ", columns.Select((_, i) => $"COL_LENGTH(@t{i}, @c{i}) IS NOT NULL"));
            await using var cmd = new SqlCommand($"SELECT CASE WHEN {sql} THEN 1 ELSE 0 END", c);
            for (var i = 0; i < columns.Length; i++)
            {
                cmd.Parameters.AddWithValue($"@t{i}", columns[i].Table);
                cmd.Parameters.AddWithValue($"@c{i}", columns[i].Column);
            }
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }

        public async Task<bool> HasCheckInColumnsAsync()
        {
            if (DateTime.UtcNow - _checkIn.At < CacheFor) return _checkIn.Value;
            var v = await ColumnsExistAsync(("dbo.WN_Bookings", "MeetingCheckedInAt"), ("dbo.WN_Bookings", "MeetingCheckedOutAt"),
                ("dbo.WN_Bookings", "MeetingCheckedInById"), ("dbo.WN_Bookings", "MeetingCheckedOutById"));
            _checkIn = (v, DateTime.UtcNow);
            return v;
        }

        public async Task<bool> HasTourColumnsAsync()
        {
            if (DateTime.UtcNow - _tour.At < CacheFor) return _tour.Value;
            var v = await ColumnsExistAsync(("dbo.WN_Contacts", "PreferredDate"), ("dbo.WN_Contacts", "PreferredTime"),
                ("dbo.WN_Contacts", "Company"), ("dbo.WN_Contacts", "SpaceType"));
            _tour = (v, DateTime.UtcNow);
            return v;
        }

        /// <summary>"1,2" for a locations filter; null = no filter.</summary>
        private static string? Csv(IReadOnlyList<int>? locations) =>
            locations == null ? null : (locations.Count == 0 ? "-1" : string.Join(",", locations));

        private static void AddLocs(SqlCommand cmd, IReadOnlyList<int>? locations) =>
            cmd.Parameters.Add("@Locs", SqlDbType.NVarChar, -1).Value = (object?)Csv(locations) ?? DBNull.Value;

        private static string? Str(SqlDataReader r, string col) => r[col] is DBNull ? null : Convert.ToString(r[col]);
        private static int? Int(SqlDataReader r, string col) => r[col] is DBNull ? null : Convert.ToInt32(r[col]);
        private static DateTime? Date(SqlDataReader r, string col) => r[col] is DBNull ? null : Convert.ToDateTime(r[col]);

        public async Task<List<ReceptionTourRow>> GetToursForDayAsync(IReadOnlyList<int>? locations, DateTime day)
        {
            await using var c = await OpenAsync();
            // Own branches plus the inquiries without a branch, as the Tour Inquiries list (dbo.WN_Reception_GetTours).
            await using var cmd = SP("dbo.WN_Reception_GetTours", c);
            cmd.Parameters.Add("@Day", SqlDbType.DateTime2).Value = day.Date;
            AddLocs(cmd, locations);
            var list = new List<ReceptionTourRow>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(new ReceptionTourRow(Convert.ToInt32(r["Id"]), r["PublicId"] is Guid g ? g : null, Str(r, "Name"), Str(r, "PhoneNumber"),
                    Str(r, "Email"), Date(r, "PreferredDate"), Str(r, "PreferredTime"), Convert.ToInt32(r["StatusId"]), Str(r, "LocationName")));
            return list;
        }

        public async Task<List<ReceptionRoomRow>> GetMeetingRoomsAsync(IReadOnlyList<int>? locations)
        {
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Reception_GetMeetingRooms", c);
            AddLocs(cmd, locations);
            var list = new List<ReceptionRoomRow>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(new ReceptionRoomRow(Convert.ToInt32(r["Id"]), Str(r, "Name"), Int(r, "LocationId"), Str(r, "LocationName"), Int(r, "Capacity")));
            return list;
        }

        private static ReceptionBookingRow ReadBooking(SqlDataReader r) =>
            new(Convert.ToInt32(r["Id"]), Convert.ToInt32(r["SpaceId"]), Str(r, "SpaceName"), Int(r, "LocationId"),
                r["UserId"] is DBNull ? 0 : Convert.ToInt32(r["UserId"]), Str(r, "CustomerName"),
                Convert.ToDateTime(r["StartOn"]), Convert.ToDateTime(r["EndOn"]), Convert.ToInt32(r["BookingStatusId"]),
                r["IsFree"] is not DBNull && Convert.ToBoolean(r["IsFree"]), Date(r, "CheckedInAt"), Date(r, "CheckedOutAt"), Str(r, "BookedBy"));

        public async Task<List<ReceptionBookingRow>> GetMeetingBookingsAsync(IReadOnlyList<int>? locations, DateTime from, DateTime to)
        {
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Reception_GetMeetingBookings", c);
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;
            AddLocs(cmd, locations);
            var list = new List<ReceptionBookingRow>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(ReadBooking(r));
            return list;
        }

        public async Task<ReceptionBookingRow?> GetMeetingBookingAsync(int bookingId)
        {
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Reception_GetMeetingBooking", c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ReadBooking(r) : null;
        }

        public async Task<List<ReceptionInvoiceRow>> GetInvoicesDueAsync(IReadOnlyList<int>? locations, DateTime day)
        {
            await using var c = await OpenAsync();
            // The invoice's own location, else the location of its booked space.
            await using var cmd = SP("dbo.WN_Reception_GetInvoicesDue", c);
            cmd.Parameters.Add("@Day", SqlDbType.Date).Value = day.Date;
            AddLocs(cmd, locations);
            var list = new List<ReceptionInvoiceRow>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(new ReceptionInvoiceRow(Convert.ToInt32(r["Id"]), Str(r, "InvoiceNumber"), Str(r, "CustomerName"), Date(r, "DueOn"),
                    r["BalanceDue"] is DBNull ? 0 : Convert.ToDecimal(r["BalanceDue"])));
            return list;
        }

        public async Task<bool> SetCheckInAsync(int bookingId, DateTime at, int? byUserId)
        {
            if (!await HasCheckInColumnsAsync()) throw new ReceptionNotSetUpException();
            await using var c = await OpenAsync();
            // Only a confirmed booking that is not checked in yet.
            await using var cmd = SP("dbo.WN_Bookings_SetMeetingCheckIn", c);   // returns the rows changed
            cmd.Parameters.Add("@At", SqlDbType.DateTime2).Value = at;
            cmd.Parameters.Add("@By", SqlDbType.Int).Value = (object?)byUserId ?? DBNull.Value;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> SetCheckOutAsync(int bookingId, DateTime at, int? byUserId)
        {
            if (!await HasCheckInColumnsAsync()) throw new ReceptionNotSetUpException();
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Bookings_SetMeetingCheckOut", c);   // returns the rows changed
            cmd.Parameters.Add("@At", SqlDbType.DateTime2).Value = at;
            cmd.Parameters.Add("@By", SqlDbType.Int).Value = (object?)byUserId ?? DBNull.Value;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task SetBookingCreatorAsync(int bookingId, int staffUserId)
        {
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Bookings_SetFreeBookingCreator", c);
            cmd.Parameters.Add("@By", SqlDbType.Int).Value = staffUserId;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> SaveTourExtrasAsync(int contactId, DateTime? preferredDate, string? preferredTime, string? company, string? spaceType)
        {
            if (!await HasTourColumnsAsync()) return false;
            await using var c = await OpenAsync();
            await using var cmd = SP("dbo.WN_Contacts_SaveTourExtras", c);   // returns the rows changed
            cmd.Parameters.Add("@D", SqlDbType.Date).Value = (object?)preferredDate?.Date ?? DBNull.Value;
            cmd.Parameters.Add("@T", SqlDbType.NVarChar, 20).Value = (object?)preferredTime ?? DBNull.Value;
            cmd.Parameters.Add("@C", SqlDbType.NVarChar, 200).Value = (object?)company ?? DBNull.Value;
            cmd.Parameters.Add("@S", SqlDbType.NVarChar, 100).Value = (object?)spaceType ?? DBNull.Value;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = contactId;
            return await cmd.ExecuteNonQueryAsync() > 0;
        }
    }
}
