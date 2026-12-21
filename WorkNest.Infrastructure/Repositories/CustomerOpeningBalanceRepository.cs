using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Customer opening balance (Database/Customers/COB_01..COB_03). Reads are inline SQL over dbo.WN_CustomerOpeningEntries and
    /// the invoices / fee receipts it points at; posting and reversing are dbo.WN_CustomerOpeningEntries_Post / _Reverse (one
    /// transaction each). The audit session context (AppUserId / AppUserEmail / SourceApp) is set before those run.
    /// </summary>
    public sealed class CustomerOpeningBalanceRepository : ICustomerOpeningBalanceRepository
    {
        private const int CommandTimeoutSeconds = 60;
        /// <summary>A database error that is not one of the procedures' own messages (the whole row was rolled back).</summary>
        private const string WriteFailed = "The database could not complete this. Nothing of it was saved. Please try again, or contact support if it keeps happening.";
        private readonly string _cs;

        public CustomerOpeningBalanceRepository(IConfiguration configuration)
        {
            _cs = configuration.GetConnectionString("DefaultConnection")
                  ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);
            return c;
        }

        private static SqlCommand Cmd(string sql, SqlConnection c) => new(sql, c) { CommandTimeout = CommandTimeoutSeconds };
        private static SqlCommand Proc(string name, SqlConnection c) => new(name, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };

        private static Exception Map(SqlException ex) => ex.Number switch
        {
            208 or 2812 => new OpeningBalanceNotInstalledException(ex),
            50404 => new OpeningBalanceNotFoundException(ex.Message),
            50000 => new OpeningBalanceRuleException(ex.Message),
            _ => ex
        };

        // ── Readiness (a yes is kept, a no is asked again after a minute) ─────────────────────────────────────

        private static volatile bool _ready;
        private static DateTime _checkedAt = DateTime.MinValue;

        public async Task<bool> IsInstalledAsync(CancellationToken ct = default)
        {
            if (_ready) return true;
            if ((DateTime.UtcNow - _checkedAt).TotalSeconds < 60) return false;
            await using var c = await OpenAsync(ct);
            await using var cmd = Cmd(@"SELECT CASE WHEN OBJECT_ID(N'dbo.WN_CustomerOpeningEntries', N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_CustomerOpeningEntries_Post', N'P') IS NOT NULL
                AND OBJECT_ID(N'dbo.WN_CustomerOpeningEntries_Reverse', N'P') IS NOT NULL THEN 1 ELSE 0 END", c);
            _ready = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            _checkedAt = DateTime.UtcNow;
            return _ready;
        }

        // ── Reads ─────────────────────────────────────────────────────────────────────────────────────────────

        private static T? Get<T>(SqlDataReader r, string name)
        {
            var i = r.GetOrdinal(name);
            if (r.IsDBNull(i)) return default;
            var v = r.GetValue(i);
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(v, target);
        }

        public async Task<OpeningCustomerInfo?> GetCustomerAsync(int customerId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            // Default location: the customer's latest booking (by code or user account), else their user account's location.
            await using var cmd = Proc("dbo.WN_CustomerOpening_GetCustomer", c);
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = customerId;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new OpeningCustomerInfo(Get<int>(r, "Id"), Get<string>(r, "Code"), Get<int?>(r, "UserId"), Get<int?>(r, "DefaultLocationId"));
        }

        public async Task<List<OpeningLocationDto>> GetLocationsAsync(CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = Proc("dbo.WN_CustomerOpening_GetLocations", c);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<OpeningLocationDto>();
            while (await r.ReadAsync(ct))
                list.Add(new OpeningLocationDto { Id = Get<int>(r, "Id"), Name = Get<string>(r, "Name") ?? "", CompanyId = Get<int?>(r, "CompanyId") });
            return list;
        }

        public async Task<List<OpeningEntryRecord>> GetEntriesAsync(int customerId, CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await using var cmd = Proc("dbo.WN_CustomerOpeningEntries_GetByCustomer", c);
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = customerId;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var list = new List<OpeningEntryRecord>();
                while (await r.ReadAsync(ct))
                {
                    list.Add(new OpeningEntryRecord
                    {
                        Id = Get<int>(r, "Id"),
                        EntryDate = Get<DateTime>(r, "EntryDate"),
                        Description = Get<string>(r, "Description") ?? "",
                        EntryType = Get<string>(r, "EntryType") ?? "",
                        Amount = Get<decimal>(r, "Amount"),
                        LocationId = Get<int>(r, "LocationId"),
                        LocationName = Get<string>(r, "LocationName"),
                        InvoiceId = Get<int?>(r, "InvoiceId"),
                        InvoiceNumber = Get<string>(r, "InvoiceNumber"),
                        InvoiceStatus = Get<string>(r, "InvoiceStatus"),
                        InvoiceGrandTotal = Get<decimal>(r, "InvoiceGrandTotal"),
                        InvoicePaidTotal = Get<decimal>(r, "InvoicePaidTotal"),
                        InvoiceCancelled = Get<bool>(r, "InvoiceCancelled"),
                        InvoiceHasActiveReceipts = Get<bool>(r, "InvoiceHasActiveReceipts"),
                        ReceiptCodes = Get<string>(r, "ReceiptCodes"),
                        CashAccountId = Get<int?>(r, "CashAccountId"),
                        CashAccountName = Get<string>(r, "CashAccountName"),
                        CreatedBy = Get<string>(r, "CreatedBy"),
                        CreatedOn = Get<DateTime?>(r, "CreatedOn"),
                        ReversedOn = Get<DateTime?>(r, "ReversedOn"),
                        ReversedBy = Get<string>(r, "ReversedBy"),
                        ReversalVoucherId = Get<int?>(r, "ReversalVoucherId")
                    });
                }
                return list;
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task<List<OpenOpeningInvoice>> GetOpenInvoicesAsync(int customerId, CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                // Same set as dbo.WN_CustomerOpeningEntries_Post applies a receipt to.
                await using var cmd = Proc("dbo.WN_CustomerOpeningEntries_GetOpenInvoices", c);
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = customerId;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var list = new List<OpenOpeningInvoice>();
                while (await r.ReadAsync(ct))
                    list.Add(new OpenOpeningInvoice(Get<int>(r, "InvoiceId"), Get<string>(r, "InvoiceNumber") ?? "", Get<DateTime>(r, "EntryDate"),
                        Get<int>(r, "EntryId"), Get<decimal>(r, "Balance")));
                return list;
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        // ── Writes ────────────────────────────────────────────────────────────────────────────────────────────

        private static async Task SetAuditContextAsync(SqlConnection c, int userId, string? email, CancellationToken ct)
        {
            await using var set = Cmd("dbo.WN_Audit_SetSessionContext", c);
            set.CommandType = CommandType.StoredProcedure;
            set.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
            set.Parameters.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)email ?? DBNull.Value;
            set.Parameters.Add("@SourceApp", SqlDbType.NVarChar, 50).Value = "OpeningBalance";
            await set.ExecuteNonQueryAsync(ct);
        }

        /// <summary>Reads past any result sets a nested procedure may return, to the one that has <paramref name="column"/>.</summary>
        private static async Task<Dictionary<string, object?>?> ReadRowWithAsync(SqlDataReader r, string column, CancellationToken ct)
        {
            do
            {
                var has = Enumerable.Range(0, r.FieldCount).Any(i => string.Equals(r.GetName(i), column, StringComparison.OrdinalIgnoreCase));
                if (has && await r.ReadAsync(ct))
                {
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
                    return row;
                }
            } while (await r.NextResultAsync(ct));
            return null;
        }

        private static string? S(Dictionary<string, object?> row, string k) => row.TryGetValue(k, out var v) && v != null ? Convert.ToString(v) : null;
        private static int? I(Dictionary<string, object?> row, string k) => row.TryGetValue(k, out var v) && v != null ? Convert.ToInt32(v) : null;

        public async Task<OpeningPostedEntry> PostAsync(int customerId, OpeningRow row, int userId, string? email, CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await SetAuditContextAsync(c, userId, email, ct);
                await using var cmd = new SqlCommand("dbo.WN_CustomerOpeningEntries_Post", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
                cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = row.LocationId;
                cmd.Parameters.Add("@EntryDate", SqlDbType.Date).Value = row.Date.Date;
                cmd.Parameters.Add("@Description", SqlDbType.NVarChar, 300).Value = row.Description;
                cmd.Parameters.Add("@EntryType", SqlDbType.VarChar, 20).Value = row.Type;
                var amount = cmd.Parameters.Add("@Amount", SqlDbType.Decimal);
                amount.Precision = 18; amount.Scale = 2; amount.Value = row.Amount;
                cmd.Parameters.Add("@CashAccountId", SqlDbType.Int).Value = (object?)row.CashAccountId ?? DBNull.Value;
                cmd.Parameters.Add("@CreatedById", SqlDbType.Int).Value = userId;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var result = await ReadRowWithAsync(r, "EntryId", ct)
                             ?? throw new OpeningBalanceRuleException("The row was posted but its result could not be read. Refresh the page.");
                return new OpeningPostedEntry(I(result, "EntryId") ?? 0, S(result, "InvoiceNumber"), S(result, "ReceiptCodes"));
            }
            catch (SqlException ex) { throw Map(ex) is SqlException ? new OpeningBalanceRuleException(WriteFailed) : Map(ex); }
        }

        public async Task<OpeningReverseResult> ReverseAsync(int customerId, int entryId, int userId, string? email, CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await SetAuditContextAsync(c, userId, email, ct);
                await using var cmd = new SqlCommand("dbo.WN_CustomerOpeningEntries_Reverse", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = 120 };
                cmd.Parameters.Add("@EntryId", SqlDbType.Int).Value = entryId;
                cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                cmd.Parameters.Add("@ReversedById", SqlDbType.Int).Value = userId;
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var result = await ReadRowWithAsync(r, "EntryId", ct)
                             ?? throw new OpeningBalanceRuleException("The row was reversed but its result could not be read. Refresh the page.");
                return new OpeningReverseResult(entryId, S(result, "Message") ?? "Reversed.",
                    result.TryGetValue("ReversedOn", out var on) && on is DateTime d ? d : null, I(result, "ReversalVoucherId"));
            }
            catch (SqlException ex) { throw Map(ex) is SqlException ? new OpeningBalanceRuleException(WriteFailed) : Map(ex); }
        }
    }
}
