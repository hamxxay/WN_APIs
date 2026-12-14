using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Multi-room quotation storage (script MRQ_01_quotation_rooms), plain SQL. <see cref="IsSetUpAsync"/> asks the catalog once
    /// (a yes is kept, a no is re-checked every minute).
    /// </summary>
    public sealed class QuotationRoomsRepository : IQuotationRoomsRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private readonly string _connectionString;

        public QuotationRoomsRepository(IConfiguration configuration)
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
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_QuotationRooms', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_QuotationRoomSchedule', N'U') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_Quotations', N'DiscountMode') IS NOT NULL
                THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        public async Task SaveAsync(int quotationId, string discountMode, IReadOnlyList<QuotationRoomWrite> rooms, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            await using (var upd = new SqlCommand("UPDATE dbo.WN_Quotations SET DiscountMode = @M WHERE Id = @Id", c, tx) { CommandTimeout = CommandTimeoutSeconds })
            {
                upd.Parameters.Add("@M", SqlDbType.NVarChar, 10).Value = discountMode;
                upd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
                await upd.ExecuteNonQueryAsync(ct);
            }
            foreach (var room in rooms)
            {
                int roomId;
                await using (var ins = new SqlCommand(@"INSERT INTO dbo.WN_QuotationRooms (QuotationId, SortOrder, SpaceId, OfferingTypeId, Seats, PerSeatPrice, MonthlyPrice,
                        MaxDiscountPercent, DiscountType, DiscountValue, SecurityDeposit)
                    OUTPUT INSERTED.Id
                    VALUES (@Q, @Sort, @Space, @Off, @Seats, @PSP, @MP, @Cap, @DT, @DV, @SD)", c, tx) { CommandTimeout = CommandTimeoutSeconds })
                {
                    ins.Parameters.Add("@Q", SqlDbType.Int).Value = quotationId;
                    ins.Parameters.Add("@Sort", SqlDbType.Int).Value = room.SortOrder;
                    ins.Parameters.Add("@Space", SqlDbType.Int).Value = room.SpaceId;
                    ins.Parameters.Add("@Off", SqlDbType.Int).Value = (object?)room.OfferingTypeId ?? DBNull.Value;
                    ins.Parameters.Add("@Seats", SqlDbType.Int).Value = room.Seats;
                    ins.Parameters.Add("@PSP", SqlDbType.Decimal).Value = room.PerSeatPrice;
                    ins.Parameters.Add("@MP", SqlDbType.Decimal).Value = room.MonthlyPrice;
                    ins.Parameters.Add("@Cap", SqlDbType.Decimal).Value = room.MaxDiscountPercent;
                    ins.Parameters.Add("@DT", SqlDbType.NVarChar, 20).Value = (object?)room.DiscountType ?? DBNull.Value;
                    ins.Parameters.Add("@DV", SqlDbType.Decimal).Value = (object?)room.DiscountValue ?? DBNull.Value;
                    ins.Parameters.Add("@SD", SqlDbType.Decimal).Value = room.SecurityDeposit;
                    roomId = Convert.ToInt32(await ins.ExecuteScalarAsync(ct));
                }
                await InsertRowsAsync(c, tx, roomId, room.Rows, ct);
            }
            await tx.CommitAsync(ct);
        }

        public async Task<IReadOnlyList<QuotationRoomDto>> GetAsync(int quotationId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT r.Id, r.SortOrder, r.SpaceId, s.Name, s.Code, r.OfferingTypeId, r.Seats, r.PerSeatPrice, r.MonthlyPrice,
                    r.MaxDiscountPercent, r.DiscountType, r.DiscountValue, r.SecurityDeposit
                FROM dbo.WN_QuotationRooms r WITH (NOLOCK)
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = r.SpaceId
                WHERE r.QuotationId = @Id ORDER BY r.SortOrder", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var list = new List<QuotationRoomDto>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new QuotationRoomDto
                {
                    Id = r.GetInt32(0), SortOrder = r.GetInt32(1), SpaceId = r.GetInt32(2),
                    SpaceName = r.IsDBNull(3) ? null : r.GetString(3), SpaceCode = r.IsDBNull(4) ? null : r.GetString(4),
                    OfferingTypeId = r.IsDBNull(5) ? null : r.GetInt32(5), Seats = r.GetInt32(6),
                    PerSeatPrice = r.GetDecimal(7), MonthlyPrice = r.GetDecimal(8), MaxDiscountPercent = r.GetDecimal(9),
                    DiscountType = r.IsDBNull(10) ? null : r.GetString(10), DiscountValue = r.IsDBNull(11) ? null : r.GetDecimal(11),
                    SecurityDeposit = r.GetDecimal(12)
                });
            return list;
        }

        public async Task<IReadOnlyDictionary<int, IReadOnlyList<StoredScheduleRow>>> GetRowsAsync(int quotationId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT s.QuotationRoomId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent,
                    s.DiscountType, s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total
                FROM dbo.WN_QuotationRoomSchedule s WITH (NOLOCK)
                JOIN dbo.WN_QuotationRooms r WITH (NOLOCK) ON r.Id = s.QuotationRoomId
                WHERE r.QuotationId = @Id ORDER BY s.QuotationRoomId, s.RowNo", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var map = new Dictionary<int, List<StoredScheduleRow>>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                int roomId = r.GetInt32(0);
                if (!map.TryGetValue(roomId, out var rows)) map[roomId] = rows = new List<StoredScheduleRow>();
                rows.Add(new StoredScheduleRow
                {
                    RowNo = r.GetInt32(1), PeriodStart = r.GetDateTime(2), PeriodEnd = r.GetDateTime(3), MonthFraction = r.GetDecimal(4),
                    MonthlyRent = r.GetDecimal(5), ServiceCharge = r.GetDecimal(6), RoomRent = r.GetDecimal(7),
                    DiscountType = r.GetString(8), DiscountValue = r.GetDecimal(9), DiscountAmount = r.GetDecimal(10),
                    OfferDiscount = r.IsDBNull(11) ? null : r.GetDecimal(11),
                    RentAfterDiscount = r.GetDecimal(12), Tax = r.GetDecimal(13),
                    SecurityDeposit = r.IsDBNull(14) ? null : r.GetDecimal(14), Total = r.GetDecimal(15)
                });
            }
            return map.ToDictionary(k => k.Key, k => (IReadOnlyList<StoredScheduleRow>)k.Value);
        }

        public async Task<string?> GetDiscountModeAsync(int quotationId, CancellationToken ct = default)
        {
            // Before MRQ_01 the column does not exist: that is a single-room quotation. The column is checked in its own query
            // first, because a batch that names a missing column fails to compile (Msg 207) whatever CASE guards it.
            if (!await IsSetUpAsync(ct)) return null;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT DiscountMode FROM dbo.WN_Quotations WITH (NOLOCK) WHERE Id = @Id", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var v = await cmd.ExecuteScalarAsync(ct);
            return v == null || v is DBNull ? null : (string)v;
        }

        public async Task ReplaceRoomsAsync(int quotationId, IReadOnlyList<QuotationRoomWrite> rooms, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            foreach (var room in rooms)
            {
                int roomId;
                await using (var upd = new SqlCommand(@"UPDATE dbo.WN_QuotationRooms SET DiscountType = @DT, DiscountValue = @DV, SecurityDeposit = @SD
                    OUTPUT INSERTED.Id WHERE QuotationId = @Q AND SpaceId = @Space", c, tx) { CommandTimeout = CommandTimeoutSeconds })
                {
                    upd.Parameters.Add("@DT", SqlDbType.NVarChar, 20).Value = (object?)room.DiscountType ?? DBNull.Value;
                    upd.Parameters.Add("@DV", SqlDbType.Decimal).Value = (object?)room.DiscountValue ?? DBNull.Value;
                    upd.Parameters.Add("@SD", SqlDbType.Decimal).Value = room.SecurityDeposit;
                    upd.Parameters.Add("@Q", SqlDbType.Int).Value = quotationId;
                    upd.Parameters.Add("@Space", SqlDbType.Int).Value = room.SpaceId;
                    var id = await upd.ExecuteScalarAsync(ct);
                    if (id == null || id is DBNull) throw new InvalidOperationException($"Space {room.SpaceId} is not a room of quotation {quotationId}.");
                    roomId = Convert.ToInt32(id);
                }
                await using (var del = new SqlCommand("DELETE FROM dbo.WN_QuotationRoomSchedule WHERE QuotationRoomId = @R", c, tx) { CommandTimeout = CommandTimeoutSeconds })
                {
                    del.Parameters.Add("@R", SqlDbType.Int).Value = roomId;
                    await del.ExecuteNonQueryAsync(ct);
                }
                await InsertRowsAsync(c, tx, roomId, room.Rows, ct);
            }
            await tx.CommitAsync(ct);
        }

        private static async Task InsertRowsAsync(SqlConnection c, SqlTransaction tx, int roomId, IReadOnlyList<StoredScheduleRow> rows, CancellationToken ct)
        {
            foreach (var r in rows)
            {
                await using var ins = new SqlCommand(@"INSERT INTO dbo.WN_QuotationRoomSchedule (QuotationRoomId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent,
                        ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, OfferDiscount, RentAfterDiscount, Tax, SecurityDeposit, Total)
                    VALUES (@R, @RowNo, @PS, @PE, @F, @MR, @SC, @RR, @DT, @DV, @DA, @OD, @RAD, @Tax, @SD, @Tot)", c, tx) { CommandTimeout = CommandTimeoutSeconds };
                ins.Parameters.Add("@R", SqlDbType.Int).Value = roomId;
                ins.Parameters.Add("@RowNo", SqlDbType.Int).Value = r.RowNo;
                ins.Parameters.Add("@PS", SqlDbType.Date).Value = r.PeriodStart.Date;
                ins.Parameters.Add("@PE", SqlDbType.Date).Value = r.PeriodEnd.Date;
                ins.Parameters.Add("@F", SqlDbType.Decimal).Value = r.MonthFraction;
                ins.Parameters.Add("@MR", SqlDbType.Decimal).Value = r.MonthlyRent;
                ins.Parameters.Add("@SC", SqlDbType.Decimal).Value = r.ServiceCharge;
                ins.Parameters.Add("@RR", SqlDbType.Decimal).Value = r.RoomRent;
                ins.Parameters.Add("@DT", SqlDbType.NVarChar, 20).Value = r.DiscountType;
                ins.Parameters.Add("@DV", SqlDbType.Decimal).Value = r.DiscountValue;
                ins.Parameters.Add("@DA", SqlDbType.Decimal).Value = r.DiscountAmount;
                ins.Parameters.Add("@OD", SqlDbType.Decimal).Value = (object?)r.OfferDiscount ?? DBNull.Value;
                ins.Parameters.Add("@RAD", SqlDbType.Decimal).Value = r.RentAfterDiscount;
                ins.Parameters.Add("@Tax", SqlDbType.Decimal).Value = r.Tax;
                ins.Parameters.Add("@SD", SqlDbType.Decimal).Value = (object?)r.SecurityDeposit ?? DBNull.Value;
                ins.Parameters.Add("@Tot", SqlDbType.Decimal).Value = r.Total;
                await ins.ExecuteNonQueryAsync(ct);
            }
        }
    }
}
