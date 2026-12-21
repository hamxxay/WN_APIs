using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.InvoiceContent;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// dbo.WN_InvoiceContentVersions / dbo.WN_InvoiceContentSettings / WN_Invoices.InvoiceContentVersionId of script
    /// INVC_01_location_invoice_content, through procedures (SQLMOVE_15, SQLMOVE_27). SQL error 207 / 208 (column / table missing) = the script has not run:
    /// <see cref="InvoiceContentMissingException"/> (the PDFs then print today's wording, the admin endpoints answer 503).
    /// </summary>
    public sealed class InvoiceContentRepository : IInvoiceContentRepository
    {
        private const int CommandTimeoutSeconds = 15;
        private readonly string _connectionString;

        public InvoiceContentRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<T> Run<T>(Func<SqlConnection, Task<T>> action)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                return await action(c);
            }
            catch (SqlException ex) when (ex.Number is 207 or 208 or 2812) { throw new InvoiceContentMissingException(ex); }
        }

        private static SqlCommand Cmd(SqlConnection c, string sql, CancellationToken ct, params (string, SqlDbType, object?)[] ps)
        {
            var cmd = new SqlCommand(sql, c) { CommandTimeout = CommandTimeoutSeconds };
            foreach (var (n, t, v) in ps) cmd.Parameters.Add(n, t).Value = v ?? DBNull.Value;
            return cmd;
        }

        private static SqlCommand Proc(SqlConnection c, string name, CancellationToken ct, params (string, SqlDbType, object?)[] ps)
        {
            var cmd = Cmd(c, name, ct, ps);
            cmd.CommandType = CommandType.StoredProcedure;
            return cmd;
        }

        private static string? Str(IDataRecord r, string col) => r[col] is string s ? s : null;
        private static DateTime? Dt(IDataRecord r, string col) => r[col] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Unspecified) : null;

        private static InvoiceContentVersionRow Map(IDataRecord r) => new(
            (int)r["Id"], (int)r["LocationId"], r["VersionNo"] is int n ? n : null, (string)r["Status"], (string)r["ContentJson"],
            Dt(r, "CreatedAt")!.Value, Str(r, "CreatedBy"), Dt(r, "UpdatedAt"), Str(r, "UpdatedBy"), Dt(r, "PublishedAt"), Str(r, "PublishedBy"));

        private static async Task<List<InvoiceContentVersionRow>> Rows(SqlCommand cmd, CancellationToken ct)
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<InvoiceContentVersionRow>();
            while (await r.ReadAsync(ct)) list.Add(Map(r));
            return list;
        }

        public Task<IReadOnlyList<InvoiceContentLocationRow>> GetLocationsAsync(CancellationToken ct = default) => Run<IReadOnlyList<InvoiceContentLocationRow>>(async c =>
        {
            // Known locations (1, 2, 3: Location 3 may have no WN_Locations row yet) plus every real location; HasContent = has any version row.
            await using var cmd = Proc(c, "dbo.WN_InvoiceContent_GetLocations", ct);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<InvoiceContentLocationRow>();
            while (await r.ReadAsync(ct)) list.Add(new InvoiceContentLocationRow((int)r["LocationId"], Str(r, "LocationName"), (int)r["HasContent"] == 1));
            return list;
        });

        public Task<IReadOnlyList<InvoiceContentVersionRow>> GetVersionsAsync(int locationId, CancellationToken ct = default) => Run<IReadOnlyList<InvoiceContentVersionRow>>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_GetByLocation", ct, ("@loc", SqlDbType.Int, locationId));
            return await Rows(cmd, ct);
        });

        public Task<InvoiceContentVersionRow?> GetVersionAsync(int versionId, CancellationToken ct = default) => Run<InvoiceContentVersionRow?>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_GetById", ct, ("@id", SqlDbType.Int, versionId));
            return (await Rows(cmd, ct)).FirstOrDefault();
        });

        public Task<InvoiceContentVersionRow?> GetVersionByNoAsync(int locationId, int versionNo, CancellationToken ct = default) => Run<InvoiceContentVersionRow?>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_GetByNo", ct,
                ("@loc", SqlDbType.Int, locationId), ("@no", SqlDbType.Int, versionNo));
            return (await Rows(cmd, ct)).FirstOrDefault();
        });

        public Task<InvoiceContentVersionRow?> GetPublishedAsync(int locationId, CancellationToken ct = default) => Run<InvoiceContentVersionRow?>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_GetPublished", ct, ("@loc", SqlDbType.Int, locationId));
            return (await Rows(cmd, ct)).FirstOrDefault();
        });

        public Task<bool> EnsureSeedAsync(int locationId, string contentJson, string? by, CancellationToken ct = default) => Run(async c =>
        {
            try
            {
                await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_EnsureSeed", ct, ("@loc", SqlDbType.Int, locationId), ("@json", SqlDbType.NVarChar, contentJson), ("@by", SqlDbType.NVarChar, by));   // returns the rows written (NOCOUNT off)
                return await cmd.ExecuteNonQueryAsync(ct) > 0;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { return false; }   // seeded in parallel
        });

        public Task<InvoiceContentVersionRow> SaveDraftAsync(int locationId, string contentJson, string? by, CancellationToken ct = default) => Run(async c =>
        {
            try
            {
                // the draft is updated when there is one, else inserted (one transaction inside the procedure)
                await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_SaveDraft", ct, ("@loc", SqlDbType.Int, locationId), ("@json", SqlDbType.NVarChar, contentJson), ("@by", SqlDbType.NVarChar, by));
                return (await Rows(cmd, ct)).First();
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { throw new InvoiceContentConflictException("Someone else saved a draft at the same moment. Reload the page and try again."); }
        });

        public Task<bool> DeleteDraftAsync(int locationId, CancellationToken ct = default) => Run(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_DeleteDraft", ct, ("@loc", SqlDbType.Int, locationId));   // returns the rows deleted (NOCOUNT off)
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        });

        public Task<InvoiceContentVersionRow?> PublishDraftAsync(int locationId, string? by, CancellationToken ct = default) => Run<InvoiceContentVersionRow?>(async c =>
        {
            // no draft: no rows (the procedure rolls back its own transaction)
            await using var cmd = Proc(c, "dbo.WN_InvoiceContentVersions_PublishDraft", ct, ("@loc", SqlDbType.Int, locationId), ("@by", SqlDbType.NVarChar, by));
            return (await Rows(cmd, ct)).FirstOrDefault();
        });

        public Task<string?> GetLocationAddressAsync(int locationId, CancellationToken ct = default) => Run<string?>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_Locations_GetAddress", ct, ("@id", SqlDbType.Int, locationId));
            return await cmd.ExecuteScalarAsync(ct) is string a ? a : null;
        });

        private static async Task<HashSet<string>> LocationColumnsAsync(SqlConnection c, CancellationToken ct)
        {
            await using var cmd = Cmd(c, @"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.WN_Locations')
                                              AND name IN (N'OneBillEnabled', N'OneBillChangedBy', N'OneBillChangedAt', N'OneBillBillerCode', N'OneBillPrefix');", ct);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await r.ReadAsync(ct)) set.Add((string)r["name"]);
            return set;
        }

        public Task<OneBillSwitchRow> GetOneBillSwitchAsync(int locationId, CancellationToken ct = default) => Run(async c =>
        {
            // OB_08's columns (dbo.WN_Locations_GetOneBillSwitch); no row = no such location.
            await using var cmd = Proc(c, "dbo.WN_Locations_GetOneBillSwitch", ct, ("@id", SqlDbType.Int, locationId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return new OneBillSwitchRow(true, false, false, null, null);
            bool hasSetup = Convert.ToInt32(r["HasSetup"]) == 1;
            return new OneBillSwitchRow(true, Convert.ToInt32(r["Enabled"]) == 1, hasSetup, Str(r, "ChangedBy"), Dt(r, "ChangedAt"));
        });

        public Task<bool> SetOneBillEnabledAsync(int locationId, bool enabled, string? by, CancellationToken ct = default) => Run(async c =>
        {
            var cols = await LocationColumnsAsync(c, ct);
            if (!cols.Contains("OneBillEnabled") || !cols.Contains("OneBillChangedBy") || !cols.Contains("OneBillChangedAt")) throw new OneBillSwitchUnavailableException();
            await using var cmd = Proc(c, "dbo.WN_Locations_SetOneBillEnabled", ct, ("@id", SqlDbType.Int, locationId), ("@e", SqlDbType.Bit, enabled), ("@by", SqlDbType.NVarChar, by));
            return await cmd.ExecuteNonQueryAsync(ct) > 0;
        });

        public Task<InvoiceContentInvoiceRef?> GetInvoiceRefAsync(int invoiceId, CancellationToken ct = default) => Run<InvoiceContentInvoiceRef?>(async c =>
        {
            await using var cmd = Proc(c, "dbo.WN_Invoices_GetContentRef", ct, ("@id", SqlDbType.Int, invoiceId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new InvoiceContentInvoiceRef((int)r["Id"], r["LocationId"] is int l ? l : null, r["InvoiceContentVersionId"] is int v ? v : null, Convert.ToInt32(r["ActivatedFromInvoiceId"]));
        });

        public Task<int?> StampInvoiceAsync(int invoiceId, int versionId, CancellationToken ct = default) => Run<int?>(async c =>
        {
            // stamps the version only once; returns the version the invoice keeps
            await using var cmd = Proc(c, "dbo.WN_Invoices_StampContentVersion", ct, ("@id", SqlDbType.Int, invoiceId), ("@v", SqlDbType.Int, versionId));
            return await cmd.ExecuteScalarAsync(ct) is int stamped ? stamped : null;
        });
    }
}
