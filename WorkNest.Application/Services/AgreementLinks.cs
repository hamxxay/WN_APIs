using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace WorkNest.Application.Services
{
    /// <summary>What a valid agreement link opens: the agreement, the address it was e-mailed to, and when it stops working.</summary>
    public sealed record AgreementLinkClaim(int AgreementId, string Email, DateTimeOffset ExpiresAt);

    /// <summary>
    /// "View and sign your agreement" links in the agreement and reminder e-mails: open the agreement on the website and
    /// sign it without a login. Valid for <see cref="Lifetime"/>. The token is signed (HMAC-SHA256 with a key derived from
    /// the API's JWT secret), so nothing is stored; it goes after '#' in the URL, so it never reaches a server log.
    /// </summary>
    public interface IAgreementLinks
    {
        /// <summary>The website page with a new token for this agreement and recipient.</summary>
        string CreateUrl(int agreementId, string email);
        /// <summary>The claim of a valid, unexpired token; null otherwise.</summary>
        AgreementLinkClaim? Read(string? token);
    }

    public sealed class AgreementLinks : IAgreementLinks
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);
        public const string DefaultPageUrl = "https://worknestpk.com/sign-agreement";

        private readonly byte[] _key;
        private readonly string _pageUrl;
        private readonly TimeProvider _time;

        public AgreementLinks(string secret, string? pageUrl = null, TimeProvider? time = null)
        {
            if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("A secret is required.", nameof(secret));
            // Own key for this purpose, so a link signature is never usable as anything else.
            _key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("WorkNest agreement link v1"));
            _pageUrl = string.IsNullOrWhiteSpace(pageUrl) ? DefaultPageUrl : pageUrl.Trim();
            _time = time ?? TimeProvider.System;
        }

        public string CreateUrl(int agreementId, string email)
        {
            var expires = _time.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds();
            var payload = Encoding.UTF8.GetBytes(FormattableString.Invariant($"{agreementId}|{expires}|{Normalize(email)}"));
            return $"{_pageUrl}#{Base64Url(payload)}.{Base64Url(HMACSHA256.HashData(_key, payload))}";
        }

        public AgreementLinkClaim? Read(string? token)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length > 2048) return null;
            var parts = token.Trim().Split('.');
            if (parts.Length != 2) return null;
            var payload = FromBase64Url(parts[0]);
            var signature = FromBase64Url(parts[1]);
            if (payload == null || signature == null) return null;
            if (!CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(_key, payload))) return null;

            var fields = Encoding.UTF8.GetString(payload).Split('|', 3);
            if (fields.Length != 3
                || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var agreementId) || agreementId <= 0
                || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresUnix)
                || string.IsNullOrWhiteSpace(fields[2]))
                return null;
            var expires = DateTimeOffset.FromUnixTimeSeconds(expiresUnix);
            if (_time.GetUtcNow() > expires) return null;
            return new AgreementLinkClaim(agreementId, fields[2], expires);
        }

        private static string Normalize(string email) => (email ?? "").Trim().ToLowerInvariant();

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[]? FromBase64Url(string s)
        {
            if (s.Length == 0) return null;
            var b64 = s.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            try { return Convert.FromBase64String(b64); }
            catch (FormatException) { return null; }
        }
    }
}
