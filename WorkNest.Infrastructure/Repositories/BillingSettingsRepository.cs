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
            await using var cmd = new SqlCommand(
                "SELECT SettingKey, SettingValue, Description, UpdatedOn FROM dbo.WN_BillingSettings WITH (NOLOCK) ORDER BY SettingKey;", c)
                { CommandTimeout = CommandTimeoutSeconds };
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
            await using var cmd = new SqlCommand(@"SET XACT_ABORT ON;
                BEGIN TRAN;
                DECLARE @old TABLE (SettingKey NVARCHAR(100), SettingValue NVARCHAR(MAX), Description NVARCHAR(MAX), UpdatedOn DATETIME2);
                UPDATE dbo.WN_BillingSettings SET SettingValue = @Value, UpdatedOn = SYSDATETIME()
                    OUTPUT deleted.SettingKey, deleted.SettingValue, deleted.Description, deleted.UpdatedOn INTO @old
                    WHERE SettingKey = @Key;
                IF EXISTS (SELECT 1 FROM @old)
                    INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ErrorMessage, ErrorSeverity, StackTrace,
                                                 ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
                    SELECT N'WN_BillingSettings', @Key, 'U',
                           (SELECT o.SettingKey, o.SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                           (SELECT @Key AS SettingKey, @Value AS SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                           NULL, NULL, NULL, ISNULL(@UserId, -1), @UserEmail, SYSUTCDATETIME(), N'WorkNest.API'
                    FROM @old o;
                COMMIT;
                SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM @old) THEN 1 ELSE 0 END AS INT), (SELECT TOP 1 SettingValue FROM @old);", c)
                { CommandTimeout = CommandTimeoutSeconds };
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
