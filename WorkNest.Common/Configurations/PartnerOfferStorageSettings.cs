namespace WorkNest.Common.Configurations
{
    /// <summary>
    /// Partner offer logos ("PartnerOfferStorage" in appsettings). Stored outside wwwroot (like KYC documents) and served by
    /// GET api/partner-offers/images/{fileName}. A relative RootPath is under the API's content root.
    /// </summary>
    public class PartnerOfferStorageSettings
    {
        public string RootPath { get; set; } = "WorkNest_Uploads/Partner Offers";
        public long MaxFileSizeBytes { get; set; } = 2 * 1024 * 1024; // 2 MB default
        public string[] AllowedExtensions { get; set; } = new[] { ".jpg", ".jpeg", ".png", ".webp" };
    }
}
