using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.PartnerOffers;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Constants;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// GET api/partner-offers: the partner offers (MOU discounts) the signed-in customer sees, display only. Customers (role
    /// "general") only; the list is decided by dbo.WN_PartnerOffers_GetForCustomer from the email in the sign-in token.
    /// </summary>
    [ApiController]
    [Route("api/partner-offers")]
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class PartnerOffersController : ControllerBase
    {
        private readonly IPartnerOffersRepository _offers;
        private readonly ILogger<PartnerOffersController> _log;

        public PartnerOffersController(IPartnerOffersRepository offers, ILogger<PartnerOffersController> log)
        {
            _offers = offers;
            _log = log;
        }

        /// <summary>
        /// A customer = any signed-in user whose role is not a staff role (the same rule the website uses). Customers normally
        /// carry the role "general"; a role spelled differently (or none) still counts as a customer. Staff are refused.
        /// </summary>
        public static bool IsStaffRole(string? role) =>
            !string.IsNullOrWhiteSpace(role)
            && Roles.ReverseMap.TryGetValue(role.Trim(), out var id)
            && id != Roles.GeneralId;

        [HttpGet]
        public async Task<IActionResult> List(CancellationToken ct = default)
        {
            var role = User.GetRole();
            if (IsStaffRole(role) || User.IsStaff())
            {
                _log.LogInformation("Partner offers refused: the token's role is {Role} (customers only).", role);
                return StatusCode(403, ApiResponse.Fail(
                    $"Partner offers are for customers. You are signed in with a staff account ({role}); sign in with your customer account."));
            }
            var email = User.GetEmail();
            if (string.IsNullOrWhiteSpace(email)) return Unauthorized(ApiResponse.Fail("Please sign in again."));
            try
            {
                return Ok(ApiResponse.Ok(await _offers.GetForCustomerAsync(email, ct)));
            }
            catch (PartnerOffersMissingException)
            {
                return Ok(ApiResponse.Ok(Array.Empty<PartnerOfferCustomerDto>()));   // not set up yet: nothing to show
            }
        }

        /// <summary>
        /// A partner offer logo (stored outside wwwroot, see PartnerOfferStorage settings). Anonymous because an &lt;img&gt; tag
        /// cannot send the sign-in token; logos are public brand images and the file names are random GUIDs. Only names of the
        /// stored shape ("&lt;32 hex&gt;.jpg|png|webp") are served. A name never changes content, so browsers may cache it for a year.
        /// </summary>
        [HttpGet("images/{fileName}")]
        [AllowAnonymous]
        [ResponseCache(Duration = 31536000, Location = ResponseCacheLocation.Any)]
        public IActionResult Image(string fileName, [FromServices] IPartnerOfferImageStorage images)
        {
            var path = images.ResolvePath(fileName);
            if (path == null) return NotFound();
            var contentType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            return PhysicalFile(path, contentType);
        }
    }

    /// <summary>
    /// Partner Offers admin (CMS): super admin (every offer) and sales executive (offers of their own locations only). The admin
    /// role is not allowed. The caller's role and locations come from the sign-in token, never from the request; the procedures
    /// apply the rules (Database/PartnerOffers/WN_PartnerOffers_Setup.sql). Errors: 400 rule, 403 not your offer, 404 not found,
    /// 503 before the script has run. The checks here only give plain errors early.
    /// </summary>
    [ApiController]
    [Route("api/admin/partner-offers")]
    [Authorize(Roles = AdminRoles)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class PartnerOffersAdminController : ControllerBase
    {
        public const string AdminRoles = "super_admin,SuperAdmin,sales_executive,SalesExecutive";
        /// <summary>Hard ceiling on an upload request; the real limit is PartnerOfferStorage:MaxFileSizeBytes.</summary>
        public const long MaxUploadRequestBytes = 10 * 1024 * 1024;

        private static string SizeText(long bytes) =>
            bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.#} MB" : $"{Math.Max(1, bytes / 1024)} KB";

        private readonly IPartnerOffersRepository _offers;
        private readonly IPartnerOfferImageStorage _images;

        public PartnerOffersAdminController(IPartnerOffersRepository offers, IPartnerOfferImageStorage images)
        {
            _offers = offers;
            _images = images;
        }

        [HttpGet]
        public Task<IActionResult> List(CancellationToken ct = default) => Run(async caller =>
            Ok(ApiResponse.Ok(await _offers.GetAdminListAsync(caller, ct))));

        [HttpGet("{id:int}")]
        public Task<IActionResult> Get(int id, CancellationToken ct = default) => Run(async caller =>
        {
            var offer = await _offers.GetByIdAsync(id, caller, ct);
            return offer == null ? NotFound(ApiResponse.Fail("The offer was not found.")) : Ok(ApiResponse.Ok(offer));
        });

        [HttpPost]
        public Task<IActionResult> Create([FromBody] PartnerOfferSaveRequest? request, CancellationToken ct = default) => Run(async caller =>
        {
            var (command, error) = Validate(request);
            if (command == null) return BadRequest(ApiResponse.Fail(error!));
            var id = await _offers.InsertAsync(command, caller, ct);
            return Ok(ApiResponse.Ok(new { id }, "Offer saved."));
        });

        [HttpPut("{id:int}")]
        public Task<IActionResult> Update(int id, [FromBody] PartnerOfferSaveRequest? request, CancellationToken ct = default) => Run(async caller =>
        {
            var (command, error) = Validate(request);
            if (command == null) return BadRequest(ApiResponse.Fail(error!));
            await _offers.UpdateAsync(id, command, caller, ct);
            return Ok(ApiResponse.Ok(new { id }, "Offer saved."));
        });

        [HttpPatch("{id:int}/active")]
        public Task<IActionResult> SetActive(int id, [FromBody] PartnerOfferSetActiveRequest? request, CancellationToken ct = default) => Run(async caller =>
        {
            if (request == null) return BadRequest(ApiResponse.Fail("Request body is required."));
            await _offers.SetActiveAsync(id, request.IsActive, caller, ct);
            return Ok(ApiResponse.Ok(new { id, isActive = request.IsActive }, request.IsActive ? "Offer enabled." : "Offer disabled."));
        });

        /// <summary>The new display order. Offers the caller may not manage are skipped.</summary>
        [HttpPut("order")]
        public Task<IActionResult> Reorder([FromBody] PartnerOfferReorderRequest? request, CancellationToken ct = default) => Run(async caller =>
        {
            var items = request?.Items;
            if (items == null || items.Count == 0) return BadRequest(ApiResponse.Fail("Send the offers in their new order."));
            if (items.Count > 1000) return BadRequest(ApiResponse.Fail("Too many offers in one request."));
            if (items.Any(i => i.OfferId <= 0)) return BadRequest(ApiResponse.Fail("Every offer needs its id."));
            if (items.Select(i => i.OfferId).Distinct().Count() != items.Count) return BadRequest(ApiResponse.Fail("An offer is listed twice."));
            var updated = await _offers.ReorderAsync(items.Select(i => (i.OfferId, i.DisplayOrder)).ToList(), caller, ct);
            return Ok(ApiResponse.Ok(new { updated }, "Order saved."));
        });

        /// <summary>
        /// Upload (or replace) the offer's logo: one file named "file". Type and size come from the PartnerOfferStorage settings
        /// (default JPG / PNG / WebP, at most 2 MB); the type is checked by the file's content, not only its name. Saved outside
        /// wwwroot under a new unique name; the old file is deleted once the database points at the new one.
        /// </summary>
        [HttpPost("{id:int}/image")]
        [RequestSizeLimit(MaxUploadRequestBytes)]
        public Task<IActionResult> UploadImage(int id, IFormFile? file, CancellationToken ct = default) => Run(async caller =>
        {
            var maxBytes = Math.Min(_images.MaxFileSizeBytes, MaxUploadRequestBytes - 64 * 1024);
            if (file == null || file.Length == 0) return BadRequest(ApiResponse.Fail("Choose an image to upload."));
            if (file.Length > maxBytes) return BadRequest(ApiResponse.Fail($"The image can be at most {SizeText(maxBytes)}."));

            using var buffer = new MemoryStream((int)file.Length);
            await using (var s = file.OpenReadStream()) await s.CopyToAsync(buffer, ct);
            var extension = DetectImageExtension(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            if (extension == null || !_images.IsAllowedExtension(extension))
                return BadRequest(ApiResponse.Fail("Only JPG, PNG or WebP images are allowed."));

            buffer.Position = 0;
            var newPath = await _images.SaveAsync(buffer, extension, ct);
            string? oldPath;
            try
            {
                oldPath = await _offers.UpdateImageAsync(id, newPath, caller, ct);
            }
            catch
            {
                _images.Delete(newPath);   // the offer did not take it: do not leave the file behind
                throw;
            }
            if (!string.IsNullOrWhiteSpace(oldPath) && !string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                _images.Delete(oldPath);
            return Ok(ApiResponse.Ok(new { id, imagePath = newPath }, "Image saved."));
        });

        // ── Helpers ────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>".jpg" / ".png" / ".webp" from the file's first bytes, or null.</summary>
        public static string? DetectImageExtension(ReadOnlySpan<byte> b)
        {
            if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) return ".png";
            if (b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
                && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P') return ".webp";
            return null;
        }

        /// <summary>Plain-English checks; the values returned are what the procedure receives. Null command = the message.</summary>
        public static (PartnerOfferSaveCommand? Command, string? Error) Validate(PartnerOfferSaveRequest? r)
        {
            if (r == null) return (null, "Request body is required.");
            static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

            var company = Clean(r.CompanyName);
            if (company == null) return (null, "Enter the company name.");
            if (company.Length > 150) return (null, "The company name can be at most 150 characters.");
            var tag = Clean(r.DiscountTag);
            if (tag == null) return (null, "Enter the discount tag (for example 20% OFF).");
            if (tag.Length > 50) return (null, "The discount tag can be at most 50 characters.");
            var shortDescription = Clean(r.ShortDescription);
            if (shortDescription is { Length: > 300 }) return (null, "The short description can be at most 300 characters.");

            var website = Clean(r.WebsiteUrl);
            if (website != null)
            {
                if (website.Length > 300) return (null, "The website link can be at most 300 characters.");
                if (!Uri.TryCreate(website, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return (null, "The website link must be a full address starting with http:// or https://.");
            }

            var validAt = Clean(r.ValidAt);
            if (validAt is { Length: > 150 }) return (null, "Valid at can be at most 150 characters.");

            DateTime? from = null, to = null;
            if (Clean(r.ValidFrom) is { } f)
            {
                if (!DateTime.TryParseExact(f, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return (null, "The start date must look like 2026-12-31.");
                from = d;
            }
            if (Clean(r.ValidTo) is { } t)
            {
                if (!DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return (null, "The end date must look like 2026-12-31.");
                to = d;
            }
            if (from.HasValue && to.HasValue && to < from) return (null, "The end date cannot be before the start date.");

            var locations = (r.LocationIds ?? new List<int>()).Distinct().ToList();
            if (locations.Any(l => l <= 0)) return (null, "A chosen location is not valid.");

            return (new PartnerOfferSaveCommand(company, tag, shortDescription, Clean(r.FullDetails), Clean(r.TermsAndConditions),
                Clean(r.HowToClaim), website, from, to, r.AppliesToAllLocations, r.IsActive, locations, validAt), null);
        }

        /// <summary>The caller from the token: "super_admin" or "sales_executive" plus all their locations; null for anyone else.</summary>
        private PartnerOfferCaller? Caller()
        {
            string? role = null;
            if (User.IsSuperAdmin() || User.IsInRole("super_admin") || User.IsInRole("SuperAdmin")) role = Roles.SuperAdmin;
            else if (User.IsInRole("sales_executive") || User.IsInRole("SalesExecutive")
                     || (Roles.ReverseMap.TryGetValue(User.GetRole(), out var rid) && rid == Roles.SalesExecutiveId)) role = Roles.SalesExecutive;
            return role == null ? null : new PartnerOfferCaller(role, User.GetLocationIds(), User.GetEmail());
        }

        private async Task<IActionResult> Run(Func<PartnerOfferCaller, Task<IActionResult>> action)
        {
            var caller = Caller();
            if (caller == null) return StatusCode(403, ApiResponse.Fail("You do not have permission to manage partner offers."));
            try { return await action(caller); }
            catch (PartnerOffersMissingException) { return StatusCode(503, ApiResponse.Fail(PartnerOffersMissingException.UserMessage)); }
            catch (PartnerOfferRuleException ex) { return BadRequest(ApiResponse.Fail(ex.Message)); }
            catch (PartnerOfferForbiddenException ex) { return StatusCode(403, ApiResponse.Fail(ex.Message)); }
            catch (PartnerOfferNotFoundException ex) { return NotFound(ApiResponse.Fail(ex.Message)); }
        }
    }
}
