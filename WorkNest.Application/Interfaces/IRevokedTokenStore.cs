using System;
using System.Threading.Tasks;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Signed-out tokens kept in the database (script AUD_02), so a logout survives an API restart.
    /// Before the script has run both calls do nothing / answer false.
    /// </summary>
    public interface IRevokedTokenStore
    {
        void Add(string tokenHash, DateTime expiresAtUtc);
        Task<bool> ExistsAsync(string tokenHash);
    }
}
