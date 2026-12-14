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
    /// Invoices of multi-room bookings (scripts MRQ_41 and MRQ_42), plain SQL. Each room's rent rows live in dbo.WN_BookingRoomSchedule (stage 3);
    /// each rent line of a multi-room invoice records its room in WN_InvoiceLines.BookingDetailId. Every read checks the catalog first, so the
    /// API keeps working before the scripts run (single-room invoices are untouched; multi-room invoices are refused by the callers).
    /// </summary>
    public sealed class MultiRoomInvoiceRepository : IMultiRoomInvoiceRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;
        private static volatile bool _lineCol;
        private static long _lastLineColTicks;

        /// <summary>An invoice that no longer counts (cancelled / deleted): the row it was stored on is billable again.</summary>
        private const string LiveInvoice = "ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)";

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
            await using (var has = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_BookingRoomSchedule', N'U') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds })
                if (Convert.ToInt32(await has.ExecuteScalarAsync(ct)) != 1) return new Dictionary<int, IReadOnlyList<BookingScheduleRow>>();
            string sql = $@"SELECT s.BookingDetailId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
                       s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total, i.Id AS LiveInvoiceId, i.InvoiceNumber
                FROM dbo.WN_BookingRoomSchedule s WITH (NOLOCK)
                LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId AND {LiveInvoice}
                WHERE s.BookingId = @b ORDER BY s.BookingDetailId, s.RowNo";
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = CommandTimeoutSeconds };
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

        /// <summary>True when the booking has a DiscountMode. The column is checked in its own query first: a batch naming a missing column fails to compile.</summary>
        public static async Task<bool> IsMultiRoomAsync(SqlConnection c, SqlTransaction? tx, int bookingId, CancellationToken ct = default)
        {
            await using (var has = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_Bookings', N'DiscountMode') IS NOT NULL THEN 1 ELSE 0 END", c, tx) { CommandTimeout = CommandTimeoutSeconds })
                if (Convert.ToInt32(await has.ExecuteScalarAsync(ct)) != 1) return false;
            await using var cmd = new SqlCommand("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @Id AND DiscountMode IS NOT NULL) THEN 1 ELSE 0 END", c, tx) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        /// <summary>Stores the invoice on the booking's room rows with these RowNos that are not on a live invoice. No row-count check: an ended room has no row.</summary>
        public static async Task MarkRoomRowsInvoicedAsync(SqlConnection c, SqlTransaction? tx, int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            if (rowNos.Count == 0) return;
            string ids = string.Join(",", rowNos.Select(n => n.ToString(CultureInfo.InvariantCulture)));   // ints only
            string sql = $@"UPDATE s SET InvoiceId = @InvoiceId
                FROM dbo.WN_BookingRoomSchedule s
                WHERE s.BookingId = @BookingId AND s.RowNo IN ({ids})
                  AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND {LiveInvoice}));";
            await using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        /// <summary>True when WN_InvoiceLines.BookingDetailId exists (MRQ_41). A yes is kept, a no is re-checked every minute.</summary>
        private static async Task<bool> HasLineColumnAsync(SqlConnection c, CancellationToken ct)
        {
            if (_lineCol) return true;
            long last = Interlocked.Read(ref _lastLineColTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var cmd = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_InvoiceLines', N'BookingDetailId') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _lineCol = true; else Interlocked.Exchange(ref _lastLineColTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        /// <summary>
        /// The rent lines (ChargeTypeId 1, in SortOrder, Id) of a multi-room invoice: room lines and the "Discount on total" line.
        /// Empty when MRQ_41 has not run or no line of the invoice has a room (a single-room invoice).
        /// </summary>
        public static async Task<IReadOnlyList<InvoiceRoomLineDto>> GetInvoiceRoomLinesAsync(SqlConnection c, int invoiceId, CancellationToken ct = default)
        {
            var list = new List<InvoiceRoomLineDto>();
            if (!await HasLineColumnAsync(c, ct)) return list;
            await using var cmd = new SqlCommand(@"SELECT l.BookingDetailId, COALESCE(s.Name, bd.SpaceName) AS SpaceName, l.Description, l.Quantity, l.UnitPrice, l.DiscountAmount
                FROM dbo.WN_InvoiceLines l WITH (NOLOCK)
                LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = l.BookingDetailId
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = bd.SpaceId
                WHERE l.InvoiceId = @Id AND l.ChargeTypeId = 1
                  AND EXISTS (SELECT 1 FROM dbo.WN_InvoiceLines x WITH (NOLOCK) WHERE x.InvoiceId = @Id AND x.BookingDetailId IS NOT NULL)
                ORDER BY l.SortOrder, l.Id", c) { CommandTimeout = CommandTimeoutSeconds };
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
