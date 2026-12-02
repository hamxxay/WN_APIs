using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.ExternalServices.FileStorage
{
    /// <summary>
    /// Partner offer images, kept in the API's wwwroot/Offers folder so UseStaticFiles serves them (they are shown to customers).
    /// The stored path is relative to wwwroot with forward slashes, e.g. "Offers/3f2c9a....webp". The file name is always a new
    /// GUID: nothing from the uploaded file name is used. Delete only touches files inside the Offers folder.
    /// </summary>
    public sealed class LocalPartnerOfferImageStorage : IPartnerOfferImageStorage
    {
        public const string FolderName = "Offers";
        private readonly string _folder;
        private readonly ILogger<LocalPartnerOfferImageStorage> _log;

        public LocalPartnerOfferImageStorage(IWebHostEnvironment env, ILogger<LocalPartnerOfferImageStorage> log)
        {
            _log = log;
            var webRoot = string.IsNullOrWhiteSpace(env.WebRootPath) ? Path.Combine(env.ContentRootPath, "wwwroot") : env.WebRootPath;
            _folder = Path.GetFullPath(Path.Combine(webRoot, FolderName));
        }

        public async Task<string> SaveAsync(Stream content, string extension, CancellationToken ct = default)
        {
            var ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
            if (ext is not (".jpg" or ".png" or ".webp")) throw new ArgumentException("Unsupported image type.", nameof(extension));

            Directory.CreateDirectory(_folder);
            var fileName = $"{Guid.NewGuid():N}{ext}";
            var fullPath = Path.Combine(_folder, fileName);
            await using (var dest = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await content.CopyToAsync(dest, ct);
            return $"{FolderName}/{fileName}";
        }

        public void Delete(string? relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return;
            try
            {
                var name = Path.GetFileName(relativePath.Replace('\\', '/'));
                if (string.IsNullOrEmpty(name) || !relativePath.Replace('\\', '/').Equals($"{FolderName}/{name}", StringComparison.OrdinalIgnoreCase))
                    return;   // not one of ours
                var fullPath = Path.GetFullPath(Path.Combine(_folder, name));
                if (!fullPath.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Partner offer image {Path} could not be deleted.", relativePath);
            }
        }
    }
}
