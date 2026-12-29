using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>dbo.WN_RevokedTokens (script AUD_02). Raw SqlClient; missing objects (not run yet) are ignored.</summary>
    public sealed class RevokedTokenRepository : IRevokedTokenStore
    {
        private const int CommandTimeoutSeconds = 5;
        private readonly string _connectionString;

        public RevokedTokenRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        public void Add(string tokenHash, DateTime expiresAtUtc)
        {
            try
            {
                using var c = new SqlConnection(_connectionString);
                c.Open();
                using var cmd = Command(c, "dbo.WN_RevokedTokens_Add", tokenHash);
                cmd.Parameters.Add("@ExpiresAt", SqlDbType.DateTime2).Value = expiresAtUtc;
                cmd.ExecuteNonQuery();
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { }
        }

        public async Task<bool> ExistsAsync(string tokenHash)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = Command(c, "dbo.WN_RevokedTokens_Exists", tokenHash);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812) { return false; }
        }

        private static SqlCommand Command(SqlConnection c, string procedure, string tokenHash)
        {
            var cmd = new SqlCommand(procedure, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@TokenHash", SqlDbType.Char, 64).Value = tokenHash;
            return cmd;
        }
    }
}
