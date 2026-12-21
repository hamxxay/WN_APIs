using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Invoices of multi-room bookings (scripts MRQ_41 and MRQ_42), through procedures (SQLMOVE_26). Each room's rent rows live in
    /// dbo.WN_BookingRoomSchedule (stage 3); each rent line of a multi-room invoice records its room in WN_InvoiceLines.BookingDetailId.
    /// <see cref="IsSetUpAsync"/> asks the catalog whether the scripts have run (multi-room invoices are refused by the callers until then).
    /// </summary>
    public sealed class MultiRoomInvoiceRepository : IMultiRoomInvoiceRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private readonly string _connectionString;

        public MultiRoomInvoiceRepository(IConfiguration configuration)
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

        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static decimal? DecN(object? v) => v is null or DBNull ? null : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static string? Str(object? v) => v is null or DBNull ? null : v.ToString();

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN COL_LENGTH(N'dbo.WN_InvoiceLines', N'BookingDetailId') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingRoomSchedule', N'U') IS NOT NULL
                AND EXISTS (SELECT 1 FROM sys.parameters WHERE object_id = OBJECT_ID(N'dbo.WN_InsertInvoiceLine') AND name = N'@BookingDetailId')
                THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        public async Task<IReadOnlyDictionary<int, IReadOnlyList<BookingScheduleRow>>> GetRoomRowsAsync(int bookingId, CancellationToken ct = default)
        {
            var map = new Dictionary<int, List<BookingScheduleRow>>();
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("dbo.WN_BookingRoomSchedule_GetByBooking", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@b", SqlDbType.Int).Value = bookingId;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var row = new BookingScheduleRow
                {
                    RowNo = Convert.ToInt32(r["RowNo"]),
                    PeriodStart = ((DateTime)r["PeriodStart"]).Date, PeriodEnd = ((DateTime)r["PeriodEnd"]).Date,
                    MonthFraction = Dec(r["MonthFraction"]), MonthlyRent = Dec(r["MonthlyRent"]), ServiceCharge = Dec(r["ServiceCharge"]),
                    RoomRent = Dec(r["RoomRent"]), DiscountType = Str(r["DiscountType"]), DiscountValue = Dec(r["DiscountValue"]),
                    DiscountAmount = Dec(r["DiscountAmount"]), OfferDiscount = DecN(r["OfferDiscount"]), RentAfterDiscount = Dec(r["RentAfterDiscount"]),
                    Tax = Dec(r["Tax"]), SecurityDeposit = DecN(r["SecurityDeposit"]), Total = Dec(r["Total"]),
                    InvoiceId = r["LiveInvoiceId"] is DBNull ? null : Convert.ToInt32(r["LiveInvoiceId"]), InvoiceNumber = Str(r["InvoiceNumber"])
                };
                row.Locked = row.InvoiceId != null;
                row.IsShort = row.MonthFraction < 1m;
                row.Label = BookingScheduleMath.Label(row.PeriodStart, row.PeriodEnd);
                int detailId = Convert.ToInt32(r["BookingDetailId"]);
                if (!map.TryGetValue(detailId, out var list)) map[detailId] = list = new List<BookingScheduleRow>();
                list.Add(row);
            }
            return map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<BookingScheduleRow>)kv.Value);
        }

        public async Task MarkRoomRowsInvoicedAsync(int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await MarkRoomRowsInvoicedAsync(c, null, bookingId, rowNos, invoiceId, ct);
        }

        // ---- statics for the API's own connections / transactions ---------------------------------------------------------------

        /// <summary>True when the booking has a DiscountMode (dbo.WN_Bookings_IsMultiRoom).</summary>
        public static async Task<bool> IsMultiRoomAsync(SqlConnection c, SqlTransaction? tx, int bookingId, CancellationToken ct = default)
        {
            await using var cmd = new SqlCommand("dbo.WN_Bookings_IsMultiRoom", c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        /// <summary>Stores the invoice on the booking's room rows with these RowNos that are not on a live invoice. No row-count check: an ended room has no row.</summary>
        public static async Task MarkRoomRowsInvoicedAsync(SqlConnection c, SqlTransaction? tx, int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            if (rowNos.Count == 0) return;
            string ids = string.Join(",", rowNos.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            await using var cmd = new SqlCommand("dbo.WN_BookingRoomSchedule_MarkRowsInvoiced", c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            cmd.Parameters.Add("@RowNos", SqlDbType.VarChar, -1).Value = ids;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        /// <summary>
        /// The rent lines (ChargeTypeId 1, in SortOrder, Id) of a multi-room invoice: room lines and the "Discount on total" line.
        /// Empty when no line of the invoice has a room (a single-room invoice). dbo.WN_InvoiceLines_GetRoomLines.
        /// </summary>
        public static async Task<IReadOnlyList<InvoiceRoomLineDto>> GetInvoiceRoomLinesAsync(SqlConnection c, int invoiceId, CancellationToken ct = default)
        {
            var list = new List<InvoiceRoomLineDto>();
            await using var cmd = new SqlCommand("dbo.WN_InvoiceLines_GetRoomLines", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = invoiceId;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                decimal rent = BookingScheduleMath.Round2(Dec(r["Quantity"]) * Dec(r["UnitPrice"]));
                decimal discount = Dec(r["DiscountAmount"]);
                list.Add(new InvoiceRoomLineDto
                {
                    BookingDetailId = r["BookingDetailId"] is DBNull ? null : Convert.ToInt32(r["BookingDetailId"]),
                    SpaceName = Str(r["SpaceName"]), Description = Str(r["Description"]) ?? "",
                    Rent = rent, Discount = discount, Net = rent - discount
                });
            }
            return list;
        }

        /// <summary>The rooms of a multi-room invoice (the SpaceNames of its lines with a room, in line order, joined by ", "); null for any other invoice.</summary>
        public static async Task<string?> RoomsLabelForInvoiceAsync(SqlConnection c, int invoiceId, CancellationToken ct = default)
        {
            var names = (await GetInvoiceRoomLinesAsync(c, invoiceId, ct)).Where(l => l.BookingDetailId != null).Select(l => l.SpaceName ?? "Room").ToList();
            return names.Count == 0 ? null : string.Join(", ", names);
        }
    }
}
