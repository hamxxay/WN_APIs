using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Configurations;

namespace WorkNest.Infrastructure.ExternalServices.FileStorage
{
    /// <summary>
    /// Partner offer logos, stored outside wwwroot like KYC documents ("PartnerOfferStorage": RootPath, MaxFileSizeBytes,
    /// AllowedExtensions; default WorkNest_Uploads/Partner Offers under the content root, beside KYC Documents). The database keeps only the file name, which
    /// is always a new GUID plus the extension found from the file's content (e.g. "3f2c9a...e1.png"); nothing from the uploaded
    /// file name is used. Files are served by GET api/partner-offers/images/{fileName}. Only names of that exact shape are read
    /// or deleted, so a path can never leave the folder.
    /// </summary>
    public sealed class LocalPartnerOfferImageStorage : IPartnerOfferImageStorage
    {
        private static readonly Regex StoredName = new(@"^[0-9a-f]{32}\.(jpg|png|webp)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly string _root;
        private readonly HashSet<string> _allowed;
        private readonly ILogger<LocalPartnerOfferImageStorage> _log;

        public LocalPartnerOfferImageStorage(IWebHostEnvironment env, IOptions<PartnerOfferStorageSettings> settings, ILogger<LocalPartnerOfferImageStorage> log)
        {
            _log = log;
            var s = settings.Value;
            var configPath = string.IsNullOrWhiteSpace(s.RootPath) ? "WorkNest_Uploads/Partner Offers" : s.RootPath;
            _root = Path.GetFullPath(Path.IsPathRooted(configPath) ? configPath : Path.Combine(env.ContentRootPath, configPath));
            MaxFileSizeBytes = s.MaxFileSizeBytes > 0 ? s.MaxFileSizeBytes : 2 * 1024 * 1024;
            _allowed = new HashSet<string>(
                (s.AllowedExtensions is { Length: > 0 } ? s.AllowedExtensions : new[] { ".jpg", ".jpeg", ".png", ".webp" })
                    .Select(e => "." + e.Trim().TrimStart('.').ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
        }

        public long MaxFileSizeBytes { get; }

        public bool IsAllowedExtension(string extension)
        {
            var ext = "." + extension.Trim().TrimStart('.').ToLowerInvariant();
            // ".jpg" and ".jpeg" are the same type: allowing either allows both.
            if (ext is ".jpg" or ".jpeg") return _allowed.Contains(".jpg") || _allowed.Contains(".jpeg");
            return _allowed.Contains(ext);
        }

        public async Task<string> SaveAsync(Stream content, string extension, CancellationToken ct = default)
        {
            var ext = "." + extension.Trim().TrimStart('.').ToLowerInvariant();
            if (ext == ".jpeg") ext = ".jpg";
            if (ext is not (".jpg" or ".png" or ".webp")) throw new ArgumentException("Unsupported image type.", nameof(extension));

            Directory.CreateDirectory(_root);
            var fileName = $"{Guid.NewGuid():N}{ext}";
            await using (var dest = new FileStream(Path.Combine(_root, fileName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await content.CopyToAsync(dest, ct);
            return fileName;
        }

        public string? ResolvePath(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || !StoredName.IsMatch(fileName)) return null;
            var full = Path.Combine(_root, fileName);
            return File.Exists(full) ? full : null;
        }

        public void Delete(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || !StoredName.IsMatch(fileName)) return;   // not one of ours
            try
            {
                var full = Path.Combine(_root, fileName);
                if (File.Exists(full)) File.Delete(full);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Partner offer image {File} could not be deleted.", fileName);
            }
        }
    }
}
