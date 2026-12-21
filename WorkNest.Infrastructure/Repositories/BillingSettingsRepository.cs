using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// dbo.WN_BillingSettings, plain SQL (Tasks/combined_invoice_build_plan.md 2.8). The table has no audit trigger, so a change
    /// writes its own WN_AuditLog row, in the same shape as the triggers' rows, in the same transaction.
    /// </summary>
    public sealed class BillingSettingsRepository : IBillingSettingsRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private readonly string _connectionString;

        public BillingSettingsRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        public async Task<IReadOnlyList<BillingSetting>> GetAllAsync(CancellationToken ct = default)
        {
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand("dbo.WN_BillingSettings_GetAll", c)
                { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<BillingSetting>();
            while (await r.ReadAsync(ct))
                list.Add(new BillingSetting(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : Convert.ToDateTime(r.GetValue(3))));
            return list;
        }

        public async Task<(bool Found, string? OldValue)> SetAsync(string key, string value, int? userId, string? userEmail, CancellationToken ct = default)
        {
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            // The new value and its audit row in one transaction; returns (found, the old value).
            await using var cmd = new SqlCommand("dbo.WN_BillingSettings_Set", c)
                { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Key", SqlDbType.NVarChar, 100).Value = key;
            cmd.Parameters.Add("@Value", SqlDbType.NVarChar, -1).Value = value;
            cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = (object?)userId ?? DBNull.Value;
            cmd.Parameters.Add("@UserEmail", SqlDbType.NVarChar, 512).Value = (object?)userEmail ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return (false, null);
            return (r.GetInt32(0) == 1, r.IsDBNull(1) ? null : r.GetString(1));
        }
    }
}
