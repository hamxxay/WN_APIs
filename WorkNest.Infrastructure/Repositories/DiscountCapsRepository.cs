using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Discount caps = dbo.WN_OfferingType.DiscountCap. Raw SqlClient. UpdatedBy / UpdatedAt are used only when the columns exist
    /// (script DISC_01_discount_caps), so the page works before the script runs. There is no cache: quotations and bookings read the
    /// table on every request (DbRepository.GetOfferingTypesAsync), so a saved cap applies at once.
    /// </summary>
    public sealed class DiscountCapsRepository : IDiscountCapsRepository
    {
        private const int CommandTimeoutSeconds = 15;
        private readonly string _connectionString;

        public DiscountCapsRepository(IConfiguration configuration)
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

        private static DiscountCapRow Map(SqlDataReader r) => new(
            r.GetInt32(r.GetOrdinal("Id")),
            r.IsDBNull(r.GetOrdinal("Description")) ? "" : r.GetString(r.GetOrdinal("Description")),
            r.IsDBNull(r.GetOrdinal("DiscountCap")) ? 0m : Convert.ToDecimal(r.GetValue(r.GetOrdinal("DiscountCap"))),
            Convert.ToBoolean(r.GetValue(r.GetOrdinal("Status"))),
            r.IsDBNull(r.GetOrdinal("LocationId")) ? null : Convert.ToInt32(r.GetValue(r.GetOrdinal("LocationId"))),
            r.IsDBNull(r.GetOrdinal("LocationName")) ? null : r.GetString(r.GetOrdinal("LocationName")),
            r.IsDBNull(r.GetOrdinal("UpdatedBy")) ? null : r.GetString(r.GetOrdinal("UpdatedBy")),
            r.IsDBNull(r.GetOrdinal("UpdatedAt")) ? null : DateTime.SpecifyKind(r.GetDateTime(r.GetOrdinal("UpdatedAt")), DateTimeKind.Utc));

        public async Task<IReadOnlyList<DiscountCapRow>> GetAllAsync(CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                return await ReadAsync(c, null, ct);
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { throw new DiscountCapsMissingException(ex); }
        }

        public async Task<IReadOnlyList<(int Id, string Name)>> GetLocationsAsync(CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await using var cmd = new SqlCommand("dbo.WN_Locations_GetActiveIdName", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var list = new List<(int, string)>();
                while (await r.ReadAsync(ct)) list.Add((r.GetInt32(0), r.IsDBNull(1) ? "" : r.GetString(1)));
                return list;
            }
            catch (SqlException) { return Array.Empty<(int, string)>(); }   // the caps still show without the location list
        }

        private static async Task<IReadOnlyList<DiscountCapRow>> ReadAsync(SqlConnection c, int? id, CancellationToken ct)
        {
            await using var cmd = new SqlCommand("dbo.WN_OfferingType_GetDiscountCaps", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = (object?)id ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<DiscountCapRow>();
            while (await r.ReadAsync(ct)) list.Add(Map(r));
            return list;
        }

        /// <summary>The audit identity (WN_AuditLog triggers read SESSION_CONTEXT), as OffersRepository sets it. Never blocks the change.</summary>
        private static async Task SetAuditContextAsync(SqlConnection c, string? userEmail, CancellationToken ct)
        {
            try
            {
                await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; EXEC dbo.WN_SessionContext_Set @UserIdOrGuid = NULL, @UserEmail = @UserEmail;", c);
                cmd.Parameters.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)userEmail ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        public async Task<DiscountCapRow?> UpdateAsync(int id, decimal discountCap, string? userEmail, CancellationToken ct = default)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                if ((await ReadAsync(c, id, ct)).Count == 0) return null;
                await SetAuditContextAsync(c, userEmail, ct);
                await using (var cmd = new SqlCommand("dbo.WN_OfferingType_SetDiscountCap", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds })
                {
                    var p = cmd.Parameters.Add("@Cap", SqlDbType.Decimal); p.Precision = 5; p.Scale = 2; p.Value = discountCap;
                    cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
                    cmd.Parameters.Add("@By", SqlDbType.NVarChar, 256).Value = (object?)userEmail ?? DBNull.Value;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                return (await ReadAsync(c, id, ct)).FirstOrDefault();
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { throw new DiscountCapsMissingException(ex); }
        }
    }
}
