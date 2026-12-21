using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Rent schedule storage (script CQ_01_rent_schedule): dbo.WN_QuotationSchedule, dbo.WN_BookingSchedule, dbo.WN_BookingScheduleChanges, through procedures.
    /// <see cref="IsSetUpAsync"/> asks the catalog once (a yes is kept, a no is re-checked every minute).
    /// </summary>
    public sealed class RentScheduleRepository : IRentScheduleRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private readonly string _connectionString;

        public RentScheduleRepository(IConfiguration configuration)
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

        private static SqlCommand Proc(string name, SqlConnection c, SqlTransaction? tx = null) => new(name, c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_QuotationSchedule', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_BookingScheduleChanges', N'U') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_Quotations', N'ApprovalStatus') IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_WN_Quotations_ApprovalStatus'
                                AND parent_object_id = OBJECT_ID(N'dbo.WN_Quotations') AND definition NOT LIKE N'%NotSubmitted%')
                THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        // ---- OFFER_02 column (offer part of a month's discount) ---------------------------------------------------------------

        private static volatile bool _offerCol;
        private static long _lastOfferCheckTicks;

        /// <summary>True when script OFFER_02 has added OfferDiscount to WN_QuotationSchedule and WN_BookingSchedule. A yes is kept for the process, a no is
        /// re-checked every minute, so the code works before and after the script runs (before: offers are simply not applied to table quotations).</summary>
        public static async Task<bool> HasOfferColumnAsync(SqlConnection c, SqlTransaction? tx, CancellationToken ct = default)
        {
            if (_offerCol) return true;
            long last = Interlocked.Read(ref _lastOfferCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN COL_LENGTH(N'dbo.WN_QuotationSchedule', N'OfferDiscount') IS NOT NULL
                AND COL_LENGTH(N'dbo.WN_BookingSchedule', N'OfferDiscount') IS NOT NULL THEN 1 ELSE 0 END", c, tx) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _offerCol = true; else Interlocked.Exchange(ref _lastOfferCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        public async Task<bool> HasOfferColumnAsync(CancellationToken ct = default)
        {
            if (_offerCol) return true;
            await using var c = await OpenAsync(ct);
            return await HasOfferColumnAsync(c, null, ct);
        }

        public async Task<IReadOnlyList<StoredScheduleRow>> GetQuotationRowsAsync(int quotationId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_QuotationSchedule_GetRows", c);   // in RowNo order; OfferDiscount last
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var list = new List<StoredScheduleRow>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new StoredScheduleRow
                {
                    RowNo = r.GetInt32(0), PeriodStart = r.GetDateTime(1), PeriodEnd = r.GetDateTime(2), MonthFraction = r.GetDecimal(3),
                    MonthlyRent = r.GetDecimal(4), ServiceCharge = r.GetDecimal(5), RoomRent = r.GetDecimal(6),
                    DiscountType = r.GetString(7), DiscountValue = r.GetDecimal(8), DiscountAmount = r.GetDecimal(9),
                    RentAfterDiscount = r.GetDecimal(10), Tax = r.GetDecimal(11),
                    SecurityDeposit = r.IsDBNull(12) ? null : r.GetDecimal(12), Total = r.GetDecimal(13),
                    OfferDiscount = r.IsDBNull(14) ? null : r.GetDecimal(14)
                });
            return list;
        }

        public async Task ReplaceQuotationRowsAsync(int quotationId, IReadOnlyList<StoredScheduleRow> rows, QuotationScheduleHeader? header, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
            await using (var del = Proc("dbo.WN_QuotationSchedule_DeleteByQuotation", c, tx))
            {
                del.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
                await del.ExecuteNonQueryAsync(ct);
            }
            foreach (var r in rows)
            {
                await using var ins = Proc("dbo.WN_QuotationSchedule_InsertRow", c, tx);
                ins.Parameters.Add("@Q", SqlDbType.Int).Value = quotationId;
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
                ins.Parameters.Add("@RAD", SqlDbType.Decimal).Value = r.RentAfterDiscount;
                ins.Parameters.Add("@Tax", SqlDbType.Decimal).Value = r.Tax;
                ins.Parameters.Add("@SD", SqlDbType.Decimal).Value = (object?)r.SecurityDeposit ?? DBNull.Value;
                ins.Parameters.Add("@Tot", SqlDbType.Decimal).Value = r.Total;
                ins.Parameters.Add("@OD", SqlDbType.Decimal).Value = (object?)r.OfferDiscount ?? DBNull.Value;
                await ins.ExecuteNonQueryAsync(ct);
            }
            if (header != null)
            {
                await using var upd = Proc("dbo.WN_Quotations_SetScheduleTotals", c, tx);
                upd.Parameters.Add("@Sub", SqlDbType.Decimal).Value = header.Subtotal;
                upd.Parameters.Add("@Disc", SqlDbType.Decimal).Value = header.DiscountAmount;
                upd.Parameters.Add("@Dep", SqlDbType.Decimal).Value = header.SecurityDeposit;
                upd.Parameters.Add("@Tot", SqlDbType.Decimal).Value = header.TotalAmount;
                upd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
                await upd.ExecuteNonQueryAsync(ct);
                // OFFER_02: the offer snapshot's figures follow the edited table (same transaction; skipped when the snapshot columns are missing).
                if (header.Offer is { HasOffer: true } offer)
                    await OfferSnapshotStore.WriteAsync(c, OfferEntity.Quotation, quotationId, offer, ct, tx);
            }
            await tx.CommitAsync(ct);
        }

        public async Task VoidQuotationAsync(int quotationId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_Quotations_Void", c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task CopyQuotationRowsAsync(int sourceQuotationId, int newQuotationId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_QuotationSchedule_CopyToQuotation", c);
            cmd.Parameters.Add("@New", SqlDbType.Int).Value = newQuotationId;
            cmd.Parameters.Add("@Src", SqlDbType.Int).Value = sourceQuotationId;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
