using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.CombinedInvoices;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Combined invoices (Tasks/combined_invoice_build_plan.md 2.2), through the dbo.WN_Combine_* procedures (SQLMOVE_25). Reads the inputs
    /// of CombinedInvoiceRules and the share rows of WN_InvoiceBookings (CMB_01). <see cref="IsSetUpAsync"/> asks the catalog whether the
    /// CMB scripts have run (a yes is kept, a no is re-checked every minute).
    /// </summary>
    public sealed class CombinedInvoiceRepository : ICombinedInvoiceRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private readonly string _connectionString;

        public CombinedInvoiceRepository(IConfiguration configuration)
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

        private static SqlCommand Proc(string name, SqlConnection c) => new(name, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };

        /// <summary>What the CMB scripts have added: the share table, its view, the line's booking and the customer's "keep separate".</summary>
        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            if (_setUp) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_InvoiceBookings', N'U') IS NOT NULL
                    AND OBJECT_ID(N'dbo.WN_vw_InvoiceBookings', N'V') IS NOT NULL
                    AND COL_LENGTH(N'dbo.WN_InvoiceLines', N'BookingId') IS NOT NULL
                    AND COL_LENGTH(N'dbo.WN_Customers', N'KeepInvoicesSeparate') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _setUp = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        public async Task<bool> IsSwitchOnAsync(CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("dbo.WN_BillingSettings_IsCombineInvoicesOn", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<CombineSettings> GetSettingsAsync(string? customerCode, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            // the switch, and the customer's "keep separate" (0 for a blank code)
            await using var cmd = Proc("dbo.WN_Combine_GetSettings", c);
            cmd.Parameters.Add("@Code", SqlDbType.NVarChar, 50).Value = (object?)customerCode?.Trim() ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return new CombineSettings(r.GetInt32(0) == 1, r.GetInt32(1) == 1);
        }

        public async Task<IReadOnlyList<CombineCandidate>> GetCandidatesAsync(int bookingId, DateTime today, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            // the booking and its customer's other running monthly bookings
            var list = new List<CombineCandidate>();
            await using var cmd = Proc("dbo.WN_Combine_GetCandidates", c);
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadCandidate(r));
            return list;
        }

        public async Task<IReadOnlyList<CombinePreviewRow>> GetPreviewRowsAsync(DateTime today, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            // Only customers with two or more running monthly bookings: anyone else cannot be on a combined invoice.
            var list = new List<CombinePreviewRow>();
            await using var cmd = Proc("dbo.WN_Combine_GetPreviewRows", c);
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string? name = Str(r["CustomerName"]);
                list.Add(new CombinePreviewRow(ReadCandidate(r), string.IsNullOrWhiteSpace(name) ? null : name, Str(r["CustomerCompany"]),
                    Str(r["LocationName"]), Str(r["SpaceName"]), Convert.ToInt32(r["KeepsSeparate"]) == 1));
            }
            return list;
        }

        private static CombineCandidate ReadCandidate(SqlDataReader r) => new()
        {
            BookingId = Convert.ToInt32(r["BookingId"]),
            CustomerCode = Str(r["CustomerCode"]),
            LocationId = IntN(r["LocationId"]) ?? 0,
            StatusId = r["BookingStatusId"] is DBNull ? (byte)0 : Convert.ToByte(r["BookingStatusId"], CultureInfo.InvariantCulture),
            EndOn = DateN(r["EndOn"]),
            BookingKind = Str(r["BookingKind"]),
            HasRentSchedule = Convert.ToInt32(r["HasRentSchedule"]) == 1,
            FirstInvoiceMade = Convert.ToInt32(r["FirstInvoiceMade"]) == 1,
            NextPeriodStart = DateN(r["NextPeriodStart"]),
            NextPeriodEnd = DateN(r["NextPeriodEnd"]),
            BillingCycleMonths = Convert.ToInt32(r["BillingCycleMonths"]),
            SendsWhtInvoice = Convert.ToInt32(r["SendsWhtInvoice"]) == 1,
            WhtTaxId = IntN(r["WHTaxId"]),
            ReceivableAccountId = IntN(r["ReceivableAccountId"]),
            NoticeExitDate = DateN(r["NoticeExitDate"])
        };

        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static int? IntN(object? v) => v is null or DBNull ? null : Convert.ToInt32(v, CultureInfo.InvariantCulture);
        private static string? Str(object? v) => v is null or DBNull ? null : v.ToString();
        private static DateTime? DateN(object? v) => v is null or DBNull ? null : Convert.ToDateTime(v, CultureInfo.InvariantCulture);
    }
}
