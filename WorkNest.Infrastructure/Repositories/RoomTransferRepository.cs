using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.DTOs.Transfer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>Transfer of one room of a multi-room booking: WN_BookingRoom_TransferPreview (MRQ_72) and WN_BookingRoom_Transfer (MRQ_73).</summary>
    public class RoomTransferRepository : IRoomTransferRepository
    {
        private const int CommandTimeoutSeconds = 60;
        private const string LiveInvoice = "ISNULL({0}.StatusId, 0) NOT IN (5, 40, 86)";
        private readonly string _connectionString;

        public RoomTransferRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("DefaultConnection string is missing.");
        }

        private async Task<SqlConnection> OpenAsync()
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            return c;
        }

        private static volatile bool _ready;
        private static DateTime _checkedAt = DateTime.MinValue;

        /// <summary>The catalog check behind <see cref="IsSetUpAsync"/> (public for review).</summary>
        public const string SetUpSql = @"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_BookingRoom_TransferPreview', N'P') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingRoom_Transfer', N'P') IS NOT NULL
                AND EXISTS (SELECT 1 FROM sys.parameters WHERE object_id = OBJECT_ID(N'dbo.WN_BookingRoom_Transfer') AND name = N'@OldRoomCutJson')
                AND COL_LENGTH(N'dbo.WN_BookingTransfers', N'OldBookingDetailId') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_BookingTransfers', N'NewBookingDetailId') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_InvoiceLines', N'BookingDetailId') IS NOT NULL
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_BookingRooms')) LIKE N'%d.StartDateTime%'
                AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_BookingRooms')) LIKE N'%WN_BookingTransfers t WHERE t.NewBookingDetailId%' THEN 1 ELSE 0 END";

        public async Task<bool> IsSetUpAsync()
        {
            if (_ready) return true;
            if ((DateTime.UtcNow - _checkedAt).TotalSeconds < 60) return false;
            _checkedAt = DateTime.UtcNow;
            await using var c = await OpenAsync();
            await using var cmd = new SqlCommand(SetUpSql, c) { CommandTimeout = CommandTimeoutSeconds };
            _ready = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            return _ready;
        }

        private static SqlCommand Preview(SqlConnection c, int bookingId, int bookingDetailId, int newSpaceId, DateTime effectiveDate)
        {
            var cmd = new SqlCommand("dbo.WN_BookingRoom_TransferPreview", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@BookingDetailId", SqlDbType.Int).Value = bookingDetailId;
            cmd.Parameters.Add("@NewSpaceId", SqlDbType.Int).Value = newSpaceId;
            cmd.Parameters.Add("@EffectiveDate", SqlDbType.Date).Value = effectiveDate.Date;
            return cmd;
        }

        private static async Task<List<BookingRoomOption>> ReadRoomsAsync(SqlDataReader r)
        {
            var rooms = new List<BookingRoomOption>();
            while (await r.ReadAsync())
                rooms.Add(new BookingRoomOption
                {
                    BookingDetailId = Convert.ToInt32(r["BookingDetailId"]),
                    SpaceId = Convert.ToInt32(r["SpaceId"]),
                    SpaceName = r["SpaceName"] as string
                });
            return rooms;
        }

        public async Task<RoomTransferFacts?> GetFactsAsync(int bookingId, int bookingDetailId, int newSpaceId, DateTime effectiveDate)
        {
            await using var c = await OpenAsync();
            await using var cmd = Preview(c, bookingId, bookingDetailId, newSpaceId, effectiveDate);
            await using var r = await cmd.ExecuteReaderAsync();
            RoomTransferFacts? f = null;
            if (await r.ReadAsync()) f = MapFacts(r);
            if (await r.NextResultAsync())
            {
                var rooms = await ReadRoomsAsync(r);
                if (f != null) f.Rooms = rooms;
            }
            return f;
        }

        public static RoomTransferFacts MapFacts(IDataRecord r) => new()
        {
            BookingId = Int(r["BookingId"]) ?? 0,
            BookingDetailId = Int(r["BookingDetailId"]) ?? 0,
            BookingStatusId = Int(r["BookingStatusId"]) ?? 0,
            LocationId = Int(r["LocationId"]) ?? 0,
            LocationName = r["LocationName"] as string,
            CustomerName = r["CustomerName"] as string,
            CustomerEmail = r["CustomerEmail"] as string,
            OldSpaceId = Int(r["OldSpaceId"]) ?? 0,
            OldSpaceName = r["OldSpaceName"] as string,
            OldSpaceCode = r["OldSpaceCode"] as string,
            RoomStart = r["RoomStart"] is DateTime rs ? rs.Date : DateTime.MinValue,
            ContractEnd = r["ContractEnd"] is DateTime ce ? ce.Date : DateTime.MinValue,
            RoomStatus = r["RoomStatus"] as string,
            RoomEndDate = r["RoomEndDate"] is DateTime re ? re.Date : null,
            Seats = Int(r["Seats"]) ?? 0,
            MonthlyRent = Dec(r["MonthlyRent"]),
            RoomDiscountType = r["RoomDiscountType"] as string,
            RoomDiscountAmount = DecN(r["RoomDiscountAmount"]),
            RoomDeposit = Dec(r["RoomDeposit"]),
            SecurityDepositMonths = Int(r["SecurityDepositMonths"]) ?? 0,
            DiscountMode = r["DiscountMode"] as string,
            DiscountPercent = DecN(r["DiscountPercent"]),
            NewSpaceId = Int(r["NewSpaceId"]) ?? 0,
            NewLocationId = Int(r["NewLocationId"]) ?? 0,
            NewSpaceName = r["NewSpaceName"] as string,
            NewSpaceCode = r["NewSpaceCode"] as string,
            NewCapacity = Int(r["NewCapacity"]) ?? 0,
            NewIsActive = r["NewIsActive"] is bool a && a,
            ListPerSeatPrice = Dec(r["ListPerSeatPrice"]),
            TargetDiscountCap = Dec(r["TargetDiscountCap"]),
            TargetTaken = r["TargetTaken"] is bool t && t,
            BlockingInvoiceCount = Int(r["BlockingInvoiceCount"]) ?? 0,
            CombinedInvoiceNote = (HasColumn(r, "CombinedInvoiceNote") ? r["CombinedInvoiceNote"] as string : null) ?? "",   // CMB_61
            ActiveRoomSpaceIds = ParseIds(r["ActiveRoomSpaceIds"] as string),
            RoomSpaceIdsEver = ParseIds((HasColumn(r, "RoomSpaceIdsEver") ? r["RoomSpaceIdsEver"] : r["ActiveRoomSpaceIds"]) as string)
        };

        private static bool HasColumn(IDataRecord r, string name)
        {
            for (int i = 0; i < r.FieldCount; i++)
                if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>"7,8" → [7, 8]; blanks and junk are skipped.</summary>
        public static IReadOnlyList<int> ParseIds(string? csv) =>
            string.IsNullOrWhiteSpace(csv) ? Array.Empty<int>()
                : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(x => int.TryParse(x, out var n) ? (int?)n : null).Where(n => n != null).Select(n => n!.Value).ToList();

        public async Task<IReadOnlyList<BookingRoomOption>> GetActiveRoomsAsync(int bookingId, DateTime asOf)
        {
            await using var c = await OpenAsync();
            await using var cmd = Preview(c, bookingId, 0, 0, asOf);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) { }   // set 1 is empty for detail 0
            return await r.NextResultAsync() ? await ReadRoomsAsync(r) : new List<BookingRoomOption>();
        }

        public static readonly string RoomRowsSql = $@"SELECT rs.RowNo, rs.PeriodStart, rs.PeriodEnd, rs.MonthFraction, rs.MonthlyRent, rs.ServiceCharge, rs.RoomRent,
                   rs.DiscountType, rs.DiscountValue, rs.DiscountAmount, rs.OfferDiscount, rs.RentAfterDiscount, rs.Tax, rs.SecurityDeposit, rs.Total,
                   COALESCE(ri.Id, ci.Id) AS LiveInvoiceId, COALESCE(ri.InvoiceNumber, ci.InvoiceNumber) AS InvoiceNumber,
                   CAST(CASE WHEN ISNULL(cs.TransferSettled, 0) = 1 THEN 1 ELSE 0 END AS BIT) AS MonthSettled
            FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
            LEFT JOIN dbo.WN_Invoices ri WITH (NOLOCK) ON ri.Id = rs.InvoiceId AND {string.Format(LiveInvoice, "ri")}
            LEFT JOIN dbo.WN_BookingSchedule cs WITH (NOLOCK) ON cs.BookingId = rs.BookingId AND cs.RowNo = rs.RowNo
            LEFT JOIN dbo.WN_Invoices ci WITH (NOLOCK) ON ci.Id = cs.InvoiceId AND {string.Format(LiveInvoice, "ci")}
            WHERE rs.BookingDetailId = @d
            ORDER BY rs.RowNo";

        public async Task<IReadOnlyList<BookingScheduleRow>> GetRoomScheduleRowsAsync(int bookingDetailId)
        {
            var list = new List<BookingScheduleRow>();
            await using var c = await OpenAsync();
            await using var cmd = new SqlCommand(RoomRowsSql, c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@d", SqlDbType.Int).Value = bookingDetailId;
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var row = new BookingScheduleRow
                {
                    RowNo = Convert.ToInt32(r["RowNo"]),
                    PeriodStart = ((DateTime)r["PeriodStart"]).Date, PeriodEnd = ((DateTime)r["PeriodEnd"]).Date,
                    MonthFraction = Dec(r["MonthFraction"]), MonthlyRent = Dec(r["MonthlyRent"]), ServiceCharge = Dec(r["ServiceCharge"]),
                    RoomRent = Dec(r["RoomRent"]), DiscountType = r["DiscountType"] as string ?? "", DiscountValue = Dec(r["DiscountValue"]),
                    DiscountAmount = Dec(r["DiscountAmount"]), OfferDiscount = DecN(r["OfferDiscount"]), RentAfterDiscount = Dec(r["RentAfterDiscount"]),
                    Tax = Dec(r["Tax"]), SecurityDeposit = DecN(r["SecurityDeposit"]), Total = Dec(r["Total"]),
                    InvoiceId = Int(r["LiveInvoiceId"]), InvoiceNumber = r["InvoiceNumber"] as string
                };
                row.Locked = row.InvoiceId != null || (r["MonthSettled"] is bool s && s);
                row.IsShort = row.MonthFraction < 1m;
                row.Label = BookingScheduleMath.Label(row.PeriodStart, row.PeriodEnd);
                list.Add(row);
            }
            return list;
        }

        public async Task<RoomTransferExecuteResult> ExecuteAsync(RoomTransferExecuteArgs a)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = new SqlCommand("dbo.WN_BookingRoom_Transfer", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
                void P(string name, SqlDbType type, object? v) => cmd.Parameters.Add(name, type).Value = v ?? DBNull.Value;
                P("@BookingId", SqlDbType.Int, a.BookingId);
                P("@BookingDetailId", SqlDbType.Int, a.BookingDetailId);
                P("@NewSpaceId", SqlDbType.Int, a.NewSpaceId);
                P("@EffectiveDate", SqlDbType.Date, a.EffectiveDate.Date);
                P("@TransferFee", SqlDbType.Decimal, a.TransferFee);
                P("@Notes", SqlDbType.NVarChar, a.Notes);
                P("@UpdatedById", SqlDbType.Int, a.UpdatedById);
                P("@UserEmail", SqlDbType.NVarChar, a.UserEmail);
                P("@PerSeatPrice", SqlDbType.Decimal, a.PerSeatPrice);
                P("@NewDeposit", SqlDbType.Decimal, a.NewDeposit);
                P("@SettleRent", SqlDbType.Decimal, a.SettleRent);
                P("@SettleServiceCharge", SqlDbType.Decimal, a.SettleServiceCharge);
                P("@SettleTax", SqlDbType.Decimal, a.SettleTax);
                P("@CreditAmount", SqlDbType.Decimal, a.CreditAmount);
                P("@ScheduleJson", SqlDbType.NVarChar, a.ScheduleJson);
                P("@OldRoomCutJson", SqlDbType.NVarChar, a.OldRoomCutJson);
                P("@TransferRequestId", SqlDbType.Int, a.TransferRequestId);
                foreach (SqlParameter p in cmd.Parameters)
                {
                    if (p.SqlDbType == SqlDbType.Decimal) { p.Precision = 18; p.Scale = 2; }
                    if (p.SqlDbType == SqlDbType.NVarChar) p.Size = p.ParameterName == "@UserEmail" ? 256 : -1;
                }
                await using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return new RoomTransferExecuteResult { Success = false, Message = "The room transfer returned no result." };
                return new RoomTransferExecuteResult
                {
                    Success = true,
                    Message = "Room moved.",
                    TransferId = Int(r["TransferId"]),
                    BookingId = Int(r["BookingId"]) ?? a.BookingId,
                    OldBookingDetailId = Int(r["OldBookingDetailId"]) ?? a.BookingDetailId,
                    NewBookingDetailId = Int(r["NewBookingDetailId"]) ?? 0,
                    SettlementInvoiceId = Int(r["SettlementInvoiceId"]),
                    SettlementInvoiceNumber = r["SettlementInvoiceNumber"] as string,
                    CreditAmount = Dec(r["CreditAmount"]),
                    CreditBalance = Dec(HasColumn(r, "CreditBalance") ? r["CreditBalance"] : r["CreditAmount"]),
                    Outcome = r["Outcome"] as string
                };
            }
            catch (SqlException ex)
            {
                return new RoomTransferExecuteResult { Success = false, Message = ex.Message, BookingId = a.BookingId, OldBookingDetailId = a.BookingDetailId };
            }
        }

        private static int? Int(object v) => v is null or DBNull ? null : Convert.ToInt32(v);
        private static decimal Dec(object v) => v is null or DBNull ? 0m : Convert.ToDecimal(v);
        private static decimal? DecN(object v) => v is null or DBNull ? null : Convert.ToDecimal(v);
    }
}
