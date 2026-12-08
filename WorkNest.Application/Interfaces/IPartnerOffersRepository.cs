using WorkNest.Application.DTOs.PartnerOffers;

namespace WorkNest.Application.Interfaces
{
    /// <summary>Validated values of a partner offer to save (what the procedure receives).</summary>
    public sealed record PartnerOfferSaveCommand(
        string CompanyName, string DiscountTag, string? ShortDescription, string? FullDetails, string? TermsAndConditions,
        string? HowToClaim, string? WebsiteUrl, DateTime? ValidFrom, DateTime? ValidTo, bool AppliesToAllLocations,
        bool IsActive, IReadOnlyList<int> LocationIds, string? ValidAt = null);

    /// <summary>
    /// Who is calling, taken from the sign-in token (never from the request body). Role is "super_admin" or "sales_executive";
    /// LocationIds are all the locations the user is assigned to (location_id + location_ids).
    /// </summary>
    public sealed record PartnerOfferCaller(string Role, IReadOnlyList<int> LocationIds, string? Email);

    /// <summary>
    /// Partner Offers: dbo.WN_PartnerOffers / WN_PartnerOfferLocations and their procedures (script
    /// Database/PartnerOffers/WN_PartnerOffers_Setup.sql). Every call is one stored procedure. Before the script has run every call
    /// throws <see cref="PartnerOffersMissingException"/>; procedure errors become <see cref="PartnerOfferRuleException"/> (50000),
    /// <see cref="PartnerOfferForbiddenException"/> (50403) and <see cref="PartnerOfferNotFoundException"/> (50404).
    /// </summary>
    public interface IPartnerOffersRepository
    {
        /// <summary>The offers a visitor sees; <paramref name="userEmail"/> null = not signed in (all-locations offers only).</summary>
        Task<IReadOnlyList<PartnerOfferCustomerDto>> GetForCustomerAsync(string? userEmail, CancellationToken ct = default);
        Task<IReadOnlyList<PartnerOfferAdminDto>> GetAdminListAsync(PartnerOfferCaller caller, CancellationToken ct = default);
        Task<PartnerOfferAdminDto?> GetByIdAsync(int id, PartnerOfferCaller caller, CancellationToken ct = default);
        /// <summary>Returns the new offer's Id.</summary>
        Task<int> InsertAsync(PartnerOfferSaveCommand command, PartnerOfferCaller caller, CancellationToken ct = default);
        Task UpdateAsync(int id, PartnerOfferSaveCommand command, PartnerOfferCaller caller, CancellationToken ct = default);
        Task SetActiveAsync(int id, bool isActive, PartnerOfferCaller caller, CancellationToken ct = default);
        /// <summary>Returns how many offers changed (offers the caller may not manage are skipped).</summary>
        Task<int> ReorderAsync(IReadOnlyList<(int OfferId, int DisplayOrder)> order, PartnerOfferCaller caller, CancellationToken ct = default);
        /// <summary>Sets the image path (null = no image) and returns the previous one, so its file can be deleted.</summary>
        Task<string?> UpdateImageAsync(int id, string? imagePath, PartnerOfferCaller caller, CancellationToken ct = default);
    }

    /// <summary>
    /// Saves, finds and deletes partner offer logos. They are stored outside wwwroot ("PartnerOfferStorage" settings, like KYC
    /// documents) and served by GET api/partner-offers/images/{fileName}. The database keeps only the file name.
    /// </summary>
    public interface IPartnerOfferImageStorage
    {
        /// <summary>The largest upload allowed (PartnerOfferStorage:MaxFileSizeBytes).</summary>
        long MaxFileSizeBytes { get; }
        /// <summary>True when the type is in PartnerOfferStorage:AllowedExtensions (".jpg" and ".jpeg" count as one).</summary>
        bool IsAllowedExtension(string extension);
        /// <summary>Saves the image under a new unique name; returns the file name to store, e.g. "3f2c....webp".</summary>
        Task<string> SaveAsync(Stream content, string extension, CancellationToken ct = default);
        /// <summary>Full path of a stored image, or null when the name is not one of ours or the file is gone.</summary>
        string? ResolvePath(string? fileName);
        /// <summary>Deletes a stored image. Names that are not ours are ignored. Never throws.</summary>
        void Delete(string? fileName);
    }

    /// <summary>The setup script has not run (SQL errors 208 / 2812).</summary>
    public sealed class PartnerOffersMissingException : Exception
    {
        public const string UserMessage = "Partner offers are not set up on this server yet.";
        public PartnerOffersMissingException(Exception? inner = null) : base(UserMessage, inner) { }
    }

    /// <summary>A rule of the procedure (THROW 50000): the message is plain English for the CMS.</summary>
    public sealed class PartnerOfferRuleException : Exception
    {
        public PartnerOfferRuleException(string message) : base(message) { }
    }

    /// <summary>The caller may not see or change this offer (THROW 50403).</summary>
    public sealed class PartnerOfferForbiddenException : Exception
    {
        public PartnerOfferForbiddenException(string message) : base(message) { }
    }

    /// <summary>The offer does not exist (THROW 50404).</summary>
    public sealed class PartnerOfferNotFoundException : Exception
    {
        public PartnerOfferNotFoundException(string message) : base(message) { }
    }
}
