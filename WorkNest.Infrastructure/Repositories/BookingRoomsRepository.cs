using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Rooms of a multi-room booking (scripts MRQ_03 to MRQ_14), plain SQL. <see cref="IsSetUpAsync"/> asks the catalog once (a yes is kept,
    /// a no is re-checked every minute). Until it is true every read answers "single room" without touching the new columns.
    /// </summary>
    public sealed class BookingRoomsRepository : IBookingRoomsRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;
        private static volatile bool _roomCols;
        private static long _lastRoomColsTicks;

        private readonly string _connectionString;

        public BookingRoomsRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            return c;
        }

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN COL_LENGTH(N'dbo.WN_BookingDetails', N'RoomStatus') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_Bookings', N'DiscountMode') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingRoomSchedule', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingRooms', N'IF') IS NOT NULL
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Quotations_ConvertToBooking')) LIKE N'%WN_QuotationRooms%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Bookings_Insert')) LIKE N'%WN_BookingRooms%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Bookings_InsertSmart')) LIKE N'%WN_BookingRooms%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Bookings_Update')) LIKE N'%WN_BookingRooms%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Bookings_Reassign')) LIKE N'%WN_BookingRooms%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_BookingCustomerChange_Run')) LIKE N'%WN_BookingRoomSchedule%'
                THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        // ---- facts about one booking -------------------------------------------------------------------------------------------

        public async Task<bool> IsMultiRoomAsync(int bookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @Id AND DiscountMode IS NOT NULL) THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<bool> IsMultiRoomDetailAsync(int bookingDetailId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE d.Id = @Id AND b.DiscountMode IS NOT NULL) THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingDetailId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<BookingRoomsInfo?> GetRoomsAsync(int bookingId, CancellationToken ct = default)
        {
            var map = await GetRoomsOfBookingsAsync(new[] { bookingId }, ct);
            return map.TryGetValue(bookingId, out var info) ? info : null;
        }

        public async Task<IReadOnlyDictionary<int, BookingRoomsInfo>> GetRoomsOfBookingsAsync(IReadOnlyCollection<int> bookingIds, CancellationToken ct = default)
        {
            var result = new Dictionary<int, BookingRoomsInfo>();
            if (bookingIds == null || bookingIds.Count == 0 || !await IsSetUpAsync(ct)) return result;
            await using var c = await OpenAsync(ct);
            // Ids are ints, so the IN list is built inline (no injection surface).
            string ids = string.Join(",", bookingIds.Distinct());
            await using var cmd = new SqlCommand(RoomsOfBookingsSql(ids), c) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var rooms = new Dictionary<int, List<BookingRoomDto>>();
            while (await r.ReadAsync(ct))
            {
                int bid = r.GetInt32(0);
                if (!result.ContainsKey(bid))
                {
                    var list = new List<BookingRoomDto>();
                    rooms[bid] = list;
                    result[bid] = new BookingRoomsInfo { DiscountMode = r.GetString(1), DiscountPercent = r.IsDBNull(2) ? null : r.GetDecimal(2), Rooms = list };
                }
                rooms[bid].Add(new BookingRoomDto
                {
                    BookingDetailId = r.GetInt32(3), SpaceId = r.GetInt32(4),
                    SpaceName = r.IsDBNull(5) ? null : r.GetString(5), SpaceCode = r.IsDBNull(6) ? null : r.GetString(6),
                    Seats = r.IsDBNull(7) ? 0 : r.GetInt32(7), MonthlyRent = r.IsDBNull(8) ? 0m : r.GetDecimal(8),
                    DiscountType = r.IsDBNull(9) ? null : r.GetString(9), DiscountValue = r.IsDBNull(10) ? null : r.GetDecimal(10),
                    RoomStatus = r.IsDBNull(11) ? "Active" : r.GetString(11), RoomEndDate = r.IsDBNull(12) ? null : r.GetDateTime(12)
                });
            }
            return result;
        }

        /// <summary>The rooms of the given bookings (ids: a comma list of ints). A room's name and code fall back to the detail row's own.</summary>
        public static string RoomsOfBookingsSql(string ids) => $@"SELECT b.Id, b.DiscountMode, b.DiscountPercent, d.Id, d.SpaceId, COALESCE(s.Name, d.SpaceName), COALESCE(s.Code, d.SpaceCode), d.Seats, d.MonthlyRent,
                    d.DiscountType, d.DiscountValue, d.RoomStatus, d.RoomEndDate
                FROM dbo.WN_Bookings b WITH (NOLOCK)
                JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.BookingGuid = b.IdGUID
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = d.SpaceId
                WHERE b.Id IN ({ids}) AND b.DiscountMode IS NOT NULL AND d.SpaceId IS NOT NULL AND ISNULL(d.IsDeleted, 0) = 0
                ORDER BY b.Id, d.Id";

        public async Task<bool> IsHeldAsExtraRoomAsync(int spaceId, DateTime from, DateTime to, int? exceptBookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                    JOIN dbo.WN_BookingRooms(NULL) br ON br.BookingId = b.Id
                    WHERE br.SpaceId = @s AND br.SpaceId <> b.SpaceId AND b.IsDeleted = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
                      AND @from < br.EndDate AND @to > br.StartDate AND (@except IS NULL OR b.Id <> @except)) THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@s", SqlDbType.Int).Value = spaceId;
            cmd.Parameters.Add("@from", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@to", SqlDbType.DateTime2).Value = to;
            cmd.Parameters.Add("@except", SqlDbType.Int).Value = (object?)exceptBookingId ?? DBNull.Value;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        // ---- statics for DbRepository (open connection) ------------------------------------------------------------------------

        /// <summary>True when WN_BookingDetails.SpaceId exists (MRQ_03). A yes is kept, a no is re-checked every minute.</summary>
        public static async Task<bool> HasRoomColumnsAsync(SqlConnection c, CancellationToken ct = default)
        {
            if (_roomCols) return true;
            long last = Interlocked.Read(ref _lastRoomColsTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var cmd = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_BookingDetails', N'SpaceId') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _roomCols = true; else Interlocked.Exchange(ref _lastRoomColsTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        /// <summary>True when the quotation has a DiscountMode. The column is checked in its own query first: a batch naming a missing column fails to compile.</summary>
        public static async Task<bool> IsMultiRoomQuotationAsync(SqlConnection c, int quotationId, CancellationToken ct = default)
        {
            await using (var has = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_Quotations', N'DiscountMode') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds })
                if (Convert.ToInt32(await has.ExecuteScalarAsync(ct)) != 1) return false;
            await using var cmd = new SqlCommand("SELECT DiscountMode FROM dbo.WN_Quotations WITH (NOLOCK) WHERE Id = @Id", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var v = await cmd.ExecuteScalarAsync(ct);
            return v != null && v is not DBNull;
        }

        /// <summary>
        /// Takes the offer out of each room's copied rows in WN_BookingRoomSchedule: the same per-row maths as
        /// <see cref="RentScheduleBookingRepository.RemoveOfferFromBookingRowsAsync"/>, with <paramref name="fullDeposit"/> split over the rooms
        /// in proportion to each room's current deposit sum.
        /// </summary>
        public static async Task RemoveOfferFromRoomRowsAsync(SqlConnection c, int bookingId, decimal fullDeposit, CancellationToken ct = default)
        {
            if (!await RentScheduleRepository.HasOfferColumnAsync(c, null, ct)) return;
            var rows = new List<(int DetailId, int RowNo, decimal Rent, string Type, decimal Value, decimal Tax, decimal Deposit)>();
            await using (var cmd = new SqlCommand("SELECT BookingDetailId, RowNo, MonthlyRent, DiscountType, DiscountValue, Tax, ISNULL(SecurityDeposit, 0) FROM dbo.WN_BookingRoomSchedule WHERE BookingId = @b ORDER BY BookingDetailId, RowNo", c) { CommandTimeout = CommandTimeoutSeconds })
            {
                cmd.Parameters.AddWithValue("@b", bookingId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    rows.Add((r.GetInt32(0), r.GetInt32(1), r.GetDecimal(2), r.GetString(3), r.GetDecimal(4), r.GetDecimal(5), r.GetDecimal(6)));
            }
            if (rows.Count == 0) return;
            var detailIds = rows.Select(x => x.DetailId).Distinct().ToList();
            var roomSums = detailIds.Select(id => rows.Where(x => x.DetailId == id).Sum(x => x.Deposit)).ToList();
            var roomShares = MultiRoomBooking.SplitDeposit(fullDeposit, roomSums);
            for (int k = 0; k < detailIds.Count; k++)
            {
                var roomRows = rows.Where(x => x.DetailId == detailIds[k]).ToList();
                decimal sum = roomSums[k], share = roomShares[k];
                var deposits = roomRows.Select(x => x.Deposit).ToList();
                if (sum > 0m && share > 0m && Math.Abs(sum - share) > 0.005m)
                {
                    for (int i = 0; i < deposits.Count; i++) deposits[i] = BookingScheduleMath.Round2(deposits[i] * share / sum);
                    int big = deposits.IndexOf(deposits.Max());
                    deposits[big] = BookingScheduleMath.Round2(deposits[big] + share - deposits.Sum());
                }
                for (int i = 0; i < roomRows.Count; i++)
                {
                    var x = roomRows[i];
                    var type = BookingScheduleMath.NormalizeDiscountType(x.Type) ?? BookingScheduleMath.Amount;
                    decimal v = Math.Max(0m, x.Value);
                    decimal manual = type == BookingScheduleMath.Percentage ? BookingScheduleMath.Round2(x.Rent * Math.Min(v, 100m) / 100m) : BookingScheduleMath.Round2(Math.Min(v, x.Rent));
                    decimal after = BookingScheduleMath.Round2(x.Rent - manual);
                    decimal dep = deposits[i];
                    await using var upd = new SqlCommand(@"UPDATE dbo.WN_BookingRoomSchedule SET DiscountAmount = @DA, RentAfterDiscount = @RAD, OfferDiscount = NULL,
                            SecurityDeposit = @SD, Total = @Tot WHERE BookingDetailId = @d AND RowNo = @n", c) { CommandTimeout = CommandTimeoutSeconds };
                    upd.Parameters.AddWithValue("@d", x.DetailId);
                    upd.Parameters.AddWithValue("@n", x.RowNo);
                    upd.Parameters.Add("@DA", SqlDbType.Decimal).Value = manual;
                    upd.Parameters.Add("@RAD", SqlDbType.Decimal).Value = after;
                    upd.Parameters.Add("@SD", SqlDbType.Decimal).Value = dep > 0m ? dep : DBNull.Value;
                    upd.Parameters.Add("@Tot", SqlDbType.Decimal).Value = BookingScheduleMath.Round2(after + x.Tax + dep);
                    await upd.ExecuteNonQueryAsync(ct);
                }
            }
        }
    }
}
