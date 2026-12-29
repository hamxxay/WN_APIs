using WorkNest.Application.Helpers;
using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkNest.Application.DTOs.Agreement;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Common.Configurations;
using Microsoft.AspNetCore.RateLimiting;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Route("api/agreements")]
    [Authorize]
    [RecordScope(RecordKind.Agreement, "id")] // location-bound staff: only records of their locations
    public class AgreementController : ControllerBase
    {
        private readonly IAgreementService _agreement;
        private readonly IWebHostEnvironment _env;
        private readonly FileStorageSettings _storageSettings;
        private readonly IBusinessClock _clock;
        private readonly ILogger<AgreementController> _logger;

        public AgreementController(
            IAgreementService agreement,
            IWebHostEnvironment env,
            IOptions<FileStorageSettings> storageSettings,
            IBusinessClock clock,
            ILogger<AgreementController> logger)
        {
            _clock = clock;
            _logger = logger;
            _agreement = agreement;
            _env = env;
            _storageSettings = storageSettings.Value;
        }

        public const string OverrideEmailNotAllowed = "Only a super admin can send the agreement to another e-mail.";

        /// <summary>
        /// Sending the agreement to an e-mail other than the customer's own (OverrideEmail) is for super admins only;
        /// anyone else may only name one of the customer's e-mails on file. Null = fine.
        /// </summary>
        public static async Task<string?> OverrideEmailErrorAsync(ClaimsPrincipal user, IAgreementService agreements, int quotationId, string? overrideEmail)
        {
            if (string.IsNullOrWhiteSpace(overrideEmail)) return null;
            if (user.IsSuperAdmin() || user.IsInRole("super_admin") || user.IsInRole("SuperAdmin")) return null;
            var known = await agreements.GetQuotationCustomerEmailsAsync(quotationId) ?? Array.Empty<string>();
            var wanted = overrideEmail.Trim();
            return known.Any(e => string.Equals(e?.Trim(), wanted, StringComparison.OrdinalIgnoreCase)) ? null : OverrideEmailNotAllowed;
        }

        /// <summary>
        /// The signed-in user's WN_Users.Id: the numeric id claim when the token carries one, else looked up by the token's
        /// e-mail (current tokens carry the public id and e-mail, not the numeric id; agreements were saved with no sender).
        /// </summary>
        private async Task<int?> ResolveActorIdAsync()
        {
            var idClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? User.FindFirst("id")?.Value
                       ?? User.FindFirst("sub")?.Value;
            if (int.TryParse(idClaim, out var id)) return id;

            var email = User.GetEmail();
            if (string.IsNullOrWhiteSpace(email)) return null;
            try
            {
                var db = HttpContext.RequestServices.GetService(typeof(IDbRepository)) as IDbRepository;
                if (db == null) return null;
                var (userId, _) = await db.GetUserIdByEmailAsync(email);
                return userId is > 0 ? userId : null;
            }
            catch (Exception) { return null; }
        }

        private bool CallerIsSalesExecutive() =>
            User.IsInRole(WorkNest.Common.Constants.Roles.SalesExecutive) || User.IsInRole("SalesExecutive")
            || string.Equals(User.GetRole(), WorkNest.Common.Constants.Roles.SalesExecutive, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Can the caller send this quotation's agreement now? Asked when "Send agreement" is clicked, so a sales executive
        /// whose discount the sales manager has not approved is told at once (the send itself checks again).
        /// </summary>
        [HttpGet("can-send/{quotationId:int}")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> CanSendAgreement(int quotationId, [FromServices] IQuotationApprovalService approvals)
        {
            if (quotationId <= 0)
                return BadRequest(new { isSuccessful = false, message = "Valid QuotationId is required." });
            if (!await RecordScopeAttribute.AllowsAsync(HttpContext, RecordKind.Quotation, quotationId.ToString()))
                return NotFound(new { isSuccessful = false, message = "Quotation not found." });
            var reason = await approvals.AgreementBlockReasonAsync(quotationId, await ResolveActorIdAsync(), CallerIsSalesExecutive());
            return Ok(new { isSuccessful = true, data = new { canSend = reason == null, message = reason } });
        }

        [EnableRateLimiting("pdf")]
        [HttpPost("send")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")] // staff only
        public async Task<IActionResult> SendAgreement([FromBody] SendAgreementRequest request, [FromServices] IQuotationApprovalService approvals,
            [FromServices] IQuotationService quotations)
        {
            try
            {
                if (request == null || request.QuotationId <= 0)
                    return BadRequest(new { isSuccessful = false, message = "Valid QuotationId is required." });
                // Location-bound staff: only quotations of their own locations (the id is in the body, not the route).
                if (!await RecordScopeAttribute.AllowsAsync(HttpContext, RecordKind.Quotation, request.QuotationId.ToString()))
                    return NotFound(new { isSuccessful = false, message = "Quotation not found." });
                var emailError = await OverrideEmailErrorAsync(User, _agreement, request.QuotationId, request.OverrideEmail);
                if (emailError != null)
                    return BadRequest(new { isSuccessful = false, message = emailError });

                var cnicError = WorkNest.Application.Helpers.Cnic.Validate(request.Cnic);
                if (cnicError != null)
                    return BadRequest(new { isSuccessful = false, message = cnicError });

                var phoneError = WorkNest.Application.Helpers.Phone.Validate(request.PhoneNumber);
                if (phoneError != null)
                    return BadRequest(new { isSuccessful = false, message = phoneError });

                int? actorId = await ResolveActorIdAsync();

                // Discount approval (QAPR_01) cannot be got round by sending the agreement instead of the quotation: a manual
                // discount waiting for / sent back by the sales manager, or a sales executive's discount the manager has not
                // approved, stops the agreement (nothing is generated or e-mailed).
                var approvalBlock = await approvals.AgreementBlockReasonAsync(request.QuotationId, actorId, CallerIsSalesExecutive());
                if (approvalBlock != null)
                    return BadRequest(new { isSuccessful = false, message = approvalBlock });

                // A sales executive cannot lower the rent in the agreement below the quotation's (approved) figure: that would be
                // a discount nobody approved. A whole-term offer sets the fee itself (AgreementService), so it is not checked here.
                if (CallerIsSalesExecutive() && await quotations.GetQuotationByIdAsync(request.QuotationId) is { Schedule: null } quote   // a quotation with a rent schedule has no fee box, so no floor
                    && !string.Equals(quote.OfferApplyTo, WorkNest.Application.Services.OfferPricing.WholeTerm, StringComparison.OrdinalIgnoreCase)
                    && WorkNest.Application.Helpers.QuotationApprovalRules.AgreementFeeFloor(quote.MonthlyRent, quote.DiscountType, quote.DiscountPercentage,
                           quote.DiscountValue, quote.BillingPeriodMonths) is decimal floor
                    && request.FeeAmount < floor - 1m)
                    return BadRequest(new { isSuccessful = false, message = WorkNest.Application.Helpers.QuotationApprovalRules.AgreementFeeTooLowMessage(floor, quote.BillingPeriodMonths) });

                var result = await _agreement.SendAgreementAsync(request, actorId);

                return Ok(new
                {
                    isSuccessful = true,
                    data = result,
                    message = "Lease agreement generated and sent successfully."
                });
            }
            catch (InvalidOperationException ex)
            {
                // A detail the agreement needs is missing or wrong (fee, address, dates, quotation): the staff member
                // can fix it, so it is a 400 with the reason, not a server error.
                return BadRequest(new { isSuccessful = false, message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        [HttpGet]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")] // all customers' agreements: staff only
        public async Task<IActionResult> GetAgreements(
            [FromQuery] int page = 1,
            [FromQuery] int limit = 10,
            [FromQuery] string? search = null,
            [FromQuery] string? status = null)
        {
            try
            {
                // Admins / sales executives see the agreements of their own locations only (like invoices and
                // bookings); super admins see every agreement.
                var locations = User.IsLocationBoundRole() ? User.GetLocationIds() : null;
                var (rows, total) = await _agreement.GetAgreementsListAsync(page, limit, search, status, locations);
                return Ok(new
                {
                    isSuccessful = true,
                    data = rows,
                    totalCount = total,
                    page = page,
                    limit = limit
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        [EnableRateLimiting("pdf")]
        [HttpGet("{id:int}/pdf")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")] // was anonymous; customers use my/{id}/pdf (own agreements only)
        public async Task<IActionResult> DownloadAgreementPdf(int id)
        {
            try
            {
                var pdfBytes = await _agreement.GetAgreementPdfAsync(id);
                return File(pdfBytes, "application/pdf", $"Agreement-{id}.pdf");
            }
            catch (Exception ex)
            {
                return NotFound(new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        [HttpPost("{id:int}/mark-signed")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")] // creates a booking: staff incl. sales executives
        public async Task<IActionResult> MarkSigned(int id, [FromBody] MarkAgreementSignedRequest? req)
        {
            try
            {
                var existing = await _agreement.GetAgreementByIdAsync(id);
                if (existing == null)
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                if (string.IsNullOrWhiteSpace(existing.SignedPdfPath))
                    return BadRequest(new { isSuccessful = false, message = "Upload the signed agreement first — a booking is only created once the signed copy is on file." });

                int? actorId = await ResolveActorIdAsync();
                var result = await _agreement.MarkAgreementSignedAsync(id, actorId, req?.Note, existing.SignedDate ?? _clock.Today);

                return Ok(await SignedAnswerAsync(result, "Agreement marked as Signed. Booking created and confirmed."));
            }
            catch (ProviderSignatureRequiredException ex)
            {
                return Conflict(new { isSuccessful = false, code = ProviderSignatureRequiredException.Code, message = ex.Message });
            }
            catch (WorkNest.Application.Helpers.MultiRoomNotAvailableException ex)
            {
                return BadRequest(new { isSuccessful = false, message = ex.Message });   // multi-room before MRQ_03 to MRQ_14
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        // ---------------- Customer portal (own agreements only) ----------------

        private string? CurrentUserEmail() =>
            User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? User.FindFirst("email")?.Value;

        /// <summary>The refusal message when the agreement's quotation has several rooms and the booking scripts (MRQ_03 to MRQ_14) have not run, else null.
        /// Asked before any signed copy is stored or a status changes.</summary>
        private async Task<string?> MultiRoomRefusalAsync(int quotationId)
        {
            try { await _agreement.EnsureQuotationBookableAsync(quotationId); return null; }
            catch (WorkNest.Application.Helpers.MultiRoomNotAvailableException ex) { return ex.Message; }
        }

        /// <summary>My Agreements: the logged-in customer's agreements.</summary>
        [HttpGet("my")]
        public async Task<IActionResult> GetMyAgreements()
        {
            var email = CurrentUserEmail();
            if (string.IsNullOrWhiteSpace(email)) return Unauthorized(new { isSuccessful = false, message = "User identity required." });
            var rows = await _agreement.GetMyAgreementsAsync(email);
            return Ok(new { isSuccessful = true, data = rows });
        }

        /// <summary>My Agreements: download the agreement sent to me.</summary>
        [EnableRateLimiting("pdf")]
        [HttpGet("my/{id:int}/pdf")]
        public async Task<IActionResult> DownloadMyAgreementPdf(int id)
        {
            var email = CurrentUserEmail();
            if (string.IsNullOrWhiteSpace(email) || !await _agreement.IsOwnAgreementAsync(email, id))
                return NotFound(new { isSuccessful = false, message = "Agreement not found." });
            try
            {
                var pdfBytes = await _agreement.GetAgreementPdfAsync(id);
                return File(pdfBytes, "application/pdf", $"WorkNest-Agreement-{id}.pdf");
            }
            catch (Exception ex)
            {
                return NotFound(new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>My Agreements: download the signed copy I uploaded.</summary>
        [HttpGet("my/{id:int}/signed-pdf")]
        public async Task<IActionResult> DownloadMySignedPdf(int id)
        {
            var email = CurrentUserEmail();
            if (string.IsNullOrWhiteSpace(email) || !await _agreement.IsOwnAgreementAsync(email, id))
                return NotFound(new { isSuccessful = false, message = "Agreement not found." });
            var esigned = await _agreement.GetESignedAgreementPdfAsync(id);   // e-signed: signatures on page 1 + certificate
            if (esigned != null) return File(esigned, "application/pdf", $"WorkNest-Agreement-{id}-signed.pdf");
            var agreement = await _agreement.GetAgreementByIdAsync(id);
            if (agreement == null || string.IsNullOrWhiteSpace(agreement.SignedPdfPath))
                return NotFound(new { isSuccessful = false, message = "No signed copy has been uploaded yet." });
            var path = Path.IsPathRooted(agreement.SignedPdfPath) ? agreement.SignedPdfPath : Path.Combine(_env.ContentRootPath, agreement.SignedPdfPath);
            if (!System.IO.File.Exists(path)) return NotFound(new { isSuccessful = false, message = "Signed copy is missing on the server." });
            return File(await System.IO.File.ReadAllBytesAsync(path), "application/pdf", $"WorkNest-Agreement-{id}-signed.pdf");
        }

        /// <summary>
        /// My Agreements: upload my signed copy + the date I signed. Held for admin verification
        /// (status SignedUploaded); the booking is created when an admin confirms it.
        /// </summary>
        [HttpPost("my/{id:int}/upload-signed")]
        [RequestSizeLimit(10 * 1024 * 1024)]
        public async Task<IActionResult> UploadMySignedAgreement(int id, IFormFile? file, [FromForm] DateTime? signedDate)
        {
            System.Threading.SemaphoreSlim? gate = null;
            try
            {
                var email = CurrentUserEmail();
                if (string.IsNullOrWhiteSpace(email) || !await _agreement.IsOwnAgreementAsync(email, id))
                    return NotFound(new { isSuccessful = false, message = "Agreement not found." });
                if (signedDate == null)
                    return BadRequest(new { isSuccessful = false, message = "Enter the date you signed the agreement." });
                var date = signedDate.Value.Date;
                if (date > _clock.Today)
                    return BadRequest(new { isSuccessful = false, message = "The signed date cannot be in the future." });

                // Same lock as e-signing: one signature of an agreement at a time.
                gate = ESignLocks.GetOrAdd(id, _ => new System.Threading.SemaphoreSlim(1, 1));
                if (!await gate.WaitAsync(0))
                {
                    gate = null;
                    return Conflict(new { isSuccessful = false, message = "Your signature is already being processed. Please wait a moment." });
                }

                var agreement = await _agreement.GetAgreementByIdAsync(id);
                if (agreement == null) return NotFound(new { isSuccessful = false, message = "Agreement not found." });
                if (agreement.BookingId != null)
                    return BadRequest(new { isSuccessful = false, message = "This agreement is already signed and your booking has been created." });
                // Same rules as e-sign. Staff removing a copy from a "SignedUploaded" agreement lets the customer send it again.
                var status = (agreement.Status ?? "").Trim();
                bool waiting = status.Equals("SignedUploaded", StringComparison.OrdinalIgnoreCase);
                if (waiting && !string.IsNullOrWhiteSpace(agreement.SignedPdfPath))
                    return BadRequest(new { isSuccessful = false, message = "Your signed agreement is already with our team. We will confirm your booking shortly." });
                if (!waiting && !IsSignableStatus(status))
                    return BadRequest(new { isSuccessful = false, message = "This agreement can no longer be signed online. Please contact us." });
                if (await IsSupersededAsync(email, agreement))
                    return BadRequest(new { isSuccessful = false, message = "A newer version of this agreement was sent to you. Please sign the latest one." });
                if (agreement.SentDate != default && date < agreement.SentDate.Date)
                    return BadRequest(new { isSuccessful = false, message = $"The signed date cannot be before the agreement was sent ({agreement.SentDate:d MMM yyyy})." });
                // Multi-room before MRQ_03 to MRQ_14: refused before the copy is stored or the status changes.
                if (await MultiRoomRefusalAsync(agreement.QuotationId) is string multiRoom)
                    return BadRequest(new { isSuccessful = false, message = multiRoom });

                var upload = await SaveSignedPdfAsync(id, file,
                    new SignedCopyInfo(SignedCopySource.CustomerUpload, await ResolveActorIdAsync(), Truncate(email, 256)));
                if (upload.Error != null)
                    return BadRequest(new { isSuccessful = false, message = upload.Error });

                await _agreement.MarkCustomerSignedUploadAsync(id, date);
                return Ok(new { isSuccessful = true, message = "Thank you — your signed agreement was received. We will verify it and confirm your booking." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
            finally
            {
                gate?.Release();
            }
        }

        // One e-signature at a time per agreement (double click / two tabs): the second request is turned away.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Threading.SemaphoreSlim> ESignLocks = new();
        private const int MaxSignatureImageBytes = 300 * 1024;
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// My Agreements: sign electronically. Stores the agreement + an "Electronic signature certificate" page
        /// (signer, Pakistan time, email, IP, browser, signature image, SHA-256 of the agreement) as the signed copy,
        /// then creates the booking like admin "mark signed". If the booking can't be created automatically the
        /// signed copy is kept as "SignedUploaded" and staff confirm it.
        /// </summary>
        [EnableRateLimiting("pdf")]
        [HttpPost("my/{id:int}/esign")]
        [RequestSizeLimit(1024 * 1024)]
        public async Task<IActionResult> ESignMyAgreement(int id, [FromBody] ESignAgreementRequest? req)
        {
            var email = CurrentUserEmail();
            if (string.IsNullOrWhiteSpace(email) || !await _agreement.IsOwnAgreementAsync(email, id))
                return NotFound(new { isSuccessful = false, message = "Agreement not found." });
            return await ESignCoreAsync(id, email, req, a => IsSupersededAsync(email, a));
        }

        /// <summary>Statuses an agreement can be signed online in (no booking yet, no signed copy waiting).</summary>
        private static bool IsSignableStatus(string? status) =>
            status is not null && new[] { "AgreementSent", "Sent", "EmailFailed", "EmailHeld", "EmailDiscarded" }
                .Any(s => s.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// E-signature of agreement <paramref name="id"/> by <paramref name="email"/> (signed-in customer, or the address a
        /// sign link was e-mailed to): checks, signed PDF with certificate page, evidence, activity and booking.
        /// </summary>
        private async Task<IActionResult> ESignCoreAsync(int id, string email, ESignAgreementRequest? req, Func<AgreementResponseDto, Task<bool>> isSuperseded)
        {
            // 1. Request
            if (req == null) return BadRequest(new { isSuccessful = false, message = "Please sign the agreement first." });
            if (!req.Consent)
                return BadRequest(new { isSuccessful = false, message = "Please confirm that you have read the agreement and agree to sign it electronically." });
            var signerName = (req.SignerName ?? "").Trim();
            if (signerName.Length < 2 || signerName.Length > 100)
                return BadRequest(new { isSuccessful = false, message = "Enter your full name (2 to 100 characters)." });
            var signature = DecodePngDataUrl(req.SignatureImage, out var signatureError);
            if (signature == null) return BadRequest(new { isSuccessful = false, message = signatureError });

            var gate = ESignLocks.GetOrAdd(id, _ => new System.Threading.SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(0))
                return Conflict(new { isSuccessful = false, message = "Your signature is already being processed. Please wait a moment." });
            try
            {
                // 2. Agreement can be signed (read under the lock)
                var agreement = await _agreement.GetAgreementByIdAsync(id);
                if (agreement == null) return NotFound(new { isSuccessful = false, message = "Agreement not found." });
                if (agreement.BookingId != null)
                    return BadRequest(new { isSuccessful = false, message = "This agreement is already signed and your booking has been created." });
                var status = (agreement.Status ?? "").Trim();
                if (status.Equals("SignedUploaded", StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { isSuccessful = false, message = "Your signed agreement is already with our team. We will confirm your booking shortly." });
                if (!IsSignableStatus(status))
                    return BadRequest(new { isSuccessful = false, message = "This agreement can no longer be signed online. Please contact us." });
                // Multi-room before MRQ_03 to MRQ_14: refused before the signed copy is built or stored.
                if (await MultiRoomRefusalAsync(agreement.QuotationId) is string multiRoom)
                    return BadRequest(new { isSuccessful = false, message = multiRoom });
                if (await isSuperseded(agreement))
                    return BadRequest(new { isSuccessful = false, message = "A newer version of this agreement was sent to you. Please sign the latest one." });

                // 3. Signed PDF = agreement as downloaded + certificate page
                var evidence = new AgreementESignatureEvidence
                {
                    AgreementId = id,
                    QuotationNumber = agreement.QuotationNumber,
                    CustomerName = !string.IsNullOrWhiteSpace(agreement.CompanyName) ? $"{agreement.CompanyName} ({agreement.CustomerName})" : agreement.CustomerName,
                    SignerName = signerName,
                    SignerEmail = Truncate(email, 256),
                    SignedAt = _clock.Now,
                    IpAddress = Truncate(HttpContext.Connection.RemoteIpAddress?.ToString(), 64),
                    UserAgent = Truncate(Request.Headers.UserAgent.ToString(), 400),
                    SignatureImage = signature
                };
                byte[] signedPdf;
                try
                {
                    signedPdf = await _agreement.BuildESignedPdfAsync(evidence);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "E-sign: could not build the signed PDF of agreement {AgreementId}.", id);
                    return StatusCode(500, new { isSuccessful = false, message = "We could not prepare your signed agreement. Please try again in a few minutes." });
                }

                // 4. Store it as the signed copy (same folder + DB update as upload-signed)
                await StoreSignedPdfBytesAsync(id, signedPdf,
                    new SignedCopyInfo(SignedCopySource.ESign, await ResolveActorIdAsync(), evidence.SignerEmail));

                // 5. Evidence, activity and booking
                var result = await _agreement.CompleteESignatureAsync(evidence, await ResolveActorIdAsync());
                return Ok(new
                {
                    isSuccessful = true,
                    data = result,
                    message = result.Completed
                        ? "Thank you — your agreement is signed and your booking has been created."
                        : "Signed. Our team will confirm your booking shortly."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "E-sign of agreement {AgreementId} failed.", id);
                return StatusCode(500, new { isSuccessful = false, message = "We could not complete your signature. Please try again." });
            }
            finally
            {
                gate.Release();
            }
        }

        // ── Sign link ("View and sign your agreement" in the e-mails): no login, valid 2 days ──────────────────────
        // The website sends the token from the URL's #fragment in this header, so it is never in a URL or server log.
        public const string LinkHeader = "X-Agreement-Link";
        public const string LinkInvalidMessage = "This link has expired or is not valid. Sign in at worknestpk.com with your email address and open My Agreements, or ask WorkNest to send you a new link.";

        /// <summary>The agreement a valid sign link opens, or an error result (404 for a bad or expired link).</summary>
        private async Task<(AgreementLinkClaim? Claim, AgreementResponseDto? Agreement, IActionResult? Error)> ReadLinkAsync()
        {
            var links = HttpContext.RequestServices.GetService(typeof(IAgreementLinks)) as IAgreementLinks;
            var claim = links?.Read(Request.Headers[LinkHeader].ToString());
            if (claim == null) return (null, null, NotFound(new { isSuccessful = false, message = LinkInvalidMessage }));
            var agreement = await _agreement.GetAgreementByIdAsync(claim.AgreementId);
            if (agreement == null) return (null, null, NotFound(new { isSuccessful = false, message = LinkInvalidMessage }));
            return (claim, agreement, null);
        }

        /// <summary>Sign link: the agreement's details and whether it can still be signed (and if not, why).</summary>
        [AllowAnonymous]
        [EnableRateLimiting("pdf")]
        [HttpGet("link")]
        public async Task<IActionResult> GetLinkedAgreement()
        {
            var (claim, a, error) = await ReadLinkAsync();
            if (error != null) return error;
            string? reason = null;
            var status = (a!.Status ?? "").Trim();
            if (a.BookingId != null || status.Equals("Signed", StringComparison.OrdinalIgnoreCase) || status.Equals("Converted", StringComparison.OrdinalIgnoreCase))
                reason = "This agreement is already signed and your booking has been created.";
            else if (status.Equals("SignedUploaded", StringComparison.OrdinalIgnoreCase))
                reason = "Your signed agreement is already with our team. We will confirm your booking shortly.";
            else if (!IsSignableStatus(status))
                reason = "This agreement can no longer be signed online. Please contact us.";
            else if (await _agreement.HasNewerAgreementAsync(a))
                reason = "A newer version of this agreement was sent to you. Please use the link in the newest email.";
            // Multi-room: shown on the page; not signable online until MRQ_03 to MRQ_14 have run (same wording as the e-sign refusal).
            string? rooms = null;
            if (HttpContext.RequestServices?.GetService(typeof(IQuotationService)) is IQuotationService quotations)
            {
                try { rooms = await quotations.GetRoomsLabelAsync(a.QuotationId); }
                catch (Exception ex) { _logger.LogWarning(ex, "Sign link: could not read the rooms of agreement {AgreementId}.", a.Id); }
            }
            if (rooms != null && reason == null) reason = await MultiRoomRefusalAsync(a.QuotationId);
            return Ok(new
            {
                isSuccessful = true,
                data = new
                {
                    agreementId = a.Id,
                    quotationNumber = a.QuotationNumber,
                    customerName = a.CustomerName,
                    companyName = a.CompanyName,
                    email = claim!.Email,
                    expiresAt = claim.ExpiresAt,
                    canSign = reason == null,
                    reason,
                    rooms
                }
            });
        }

        /// <summary>Sign link: the agreement PDF (same as My Agreements → Download).</summary>
        [AllowAnonymous]
        [EnableRateLimiting("pdf")]
        [HttpGet("link/pdf")]
        public async Task<IActionResult> DownloadLinkedAgreementPdf()
        {
            var (_, a, error) = await ReadLinkAsync();
            if (error != null) return error;
            try
            {
                var pdfBytes = await _agreement.GetAgreementPdfAsync(a!.Id);
                return File(pdfBytes, "application/pdf", $"WorkNest-Agreement-{a.Id}.pdf");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sign link: could not build the PDF of agreement {AgreementId}.", a!.Id);
                return NotFound(new { isSuccessful = false, message = "We could not load the agreement. Please try again in a few minutes." });
            }
        }

        /// <summary>Sign link: sign electronically, exactly like My Agreements (the signer e-mail is the address the link was sent to).</summary>
        [AllowAnonymous]
        [EnableRateLimiting("pdf")]
        [HttpPost("link/esign")]
        [RequestSizeLimit(1024 * 1024)]
        public async Task<IActionResult> ESignLinkedAgreement([FromBody] ESignAgreementRequest? req)
        {
            var (claim, a, error) = await ReadLinkAsync();
            if (error != null) return error;
            return await ESignCoreAsync(a!.Id, claim!.Email, req, _agreement.HasNewerAgreementAsync);
        }

        /// <summary>AGR_02: the WorkNest signature of an agreement and whether the signed-in user may sign it.</summary>
        [HttpGet("{id:int}/provider-signature")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> GetProviderSignature(int id)
        {
            try
            {
                var dto = await _agreement.GetProviderSignatureAsync(id, await ResolveActorIdAsync());
                return Ok(new { isSuccessful = true, data = dto });
            }
            catch (KeyNotFoundException ex) { return NotFound(new { isSuccessful = false, message = ex.Message }); }
            catch (Exception ex) { return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) }); }
        }

        /// <summary>
        /// AGR_02: the sales executive who sent the agreement signs it for WorkNest (before or after the customer). When the customer
        /// has already e-signed, the booking is created now.
        /// </summary>
        [HttpPost("{id:int}/provider-sign")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [RequestSizeLimit(2 * 1024 * 1024)]
        public async Task<IActionResult> SignForProvider(int id, [FromBody] ProviderSignRequest? req)
        {
            byte[]? png = DecodeSignaturePng(req?.SignatureImage);
            if (png == null)
                return BadRequest(new { isSuccessful = false, message = "Draw the signature before saving it." });
            try
            {
                var dto = await _agreement.SignForProviderAsync(id, await ResolveActorIdAsync(), png, HttpContext.Connection.RemoteIpAddress?.ToString());
                string message = dto.BookingCreated ? $"Signed for WorkNest. Booking #{dto.BookingId} has been created." : dto.Note ?? "Signed for WorkNest.";
                return Ok(new { isSuccessful = true, message, data = dto });
            }
            catch (KeyNotFoundException ex) { return NotFound(new { isSuccessful = false, message = ex.Message }); }
            catch (UnauthorizedAccessException ex) { return StatusCode(403, new { isSuccessful = false, message = ex.Message }); }
            catch (ProviderAlreadySignedException ex) { return Conflict(new { isSuccessful = false, message = ex.Message }); }
            catch (Exception ex) { return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) }); }
        }

        /// <summary>A drawn signature: "data:image/png;base64,..." or bare base64 of a PNG up to 1 MB; null when empty or not a PNG.</summary>
        private static byte[]? DecodeSignaturePng(string? image)
        {
            if (string.IsNullOrWhiteSpace(image)) return null;
            string b64 = image.Trim();
            int comma = b64.IndexOf(',');
            if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (comma < 0 || !b64.Substring(0, comma).Contains("image/png", StringComparison.OrdinalIgnoreCase)) return null;
                b64 = b64.Substring(comma + 1);
            }
            try
            {
                var bytes = Convert.FromBase64String(b64);
                bool isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;
                return isPng && bytes.Length <= 1024 * 1024 ? bytes : null;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>Staff: how an agreement was e-signed (signer, time, email, IP, browser, document hash, signature).</summary>
        [HttpGet("{id:int}/esignature")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> GetESignature(int id)
        {
            try
            {
                var row = await _agreement.GetAgreementESignatureAsync(id);
                return Ok(new { isSuccessful = true, data = row });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>True when a newer agreement was sent to this customer for the same quotation.</summary>
        private async Task<bool> IsSupersededAsync(string email, AgreementResponseDto agreement)
        {
            var mine = await _agreement.GetMyAgreementsAsync(email);
            return mine.Any(r => r.TryGetValue("QuotationId", out var q) && q != null && Convert.ToInt32(q) == agreement.QuotationId
                              && r.TryGetValue("Id", out var aid) && aid != null && Convert.ToInt32(aid) > agreement.Id);
        }

        /// <summary>"data:image/png;base64,..." → PNG bytes (max 300 KB), or null with a message for the customer.</summary>
        private static byte[]? DecodePngDataUrl(string? dataUrl, out string error)
        {
            error = "Please draw or type your signature.";
            const string prefix = "data:image/png;base64,";
            if (string.IsNullOrWhiteSpace(dataUrl) || !dataUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
            var b64 = dataUrl.Substring(prefix.Length).Trim();
            if (b64.Length == 0) return null;
            if (b64.Length > (MaxSignatureImageBytes / 3 + 1) * 4)
            {
                error = "The signature image is too large. Please clear it and sign again.";
                return null;
            }
            var buffer = new byte[b64.Length * 3 / 4 + 3];
            if (!Convert.TryFromBase64String(b64, buffer, out int written))
            {
                error = "The signature could not be read. Please clear it and sign again.";
                return null;
            }
            // PNG signature + IHDR with a sensible size (a signature, not a page-sized image)
            if (written < 33 || written > MaxSignatureImageBytes || !buffer.AsSpan(0, 8).SequenceEqual(PngSignature))
            {
                error = "The signature could not be read. Please clear it and sign again.";
                return null;
            }
            int width = (buffer[16] << 24) | (buffer[17] << 16) | (buffer[18] << 8) | buffer[19];
            int height = (buffer[20] << 24) | (buffer[21] << 16) | (buffer[22] << 8) | buffer[23];
            if (width < 10 || height < 10 || width > 4000 || height > 2000)
            {
                error = "The signature could not be read. Please clear it and sign again.";
                return null;
            }
            return buffer.AsSpan(0, written).ToArray();
        }

        private static string? Truncate(string? value, int max) =>
            string.IsNullOrEmpty(value) ? null : (value.Length <= max ? value : value.Substring(0, max));

        /// <summary>Signed agreements folder (FileStorage:SignedAgreementsPath, default App_Data/SignedAgreements).</summary>
        private string SignedAgreementsDirectory()
        {
            var configPath = string.IsNullOrWhiteSpace(_storageSettings.SignedAgreementsPath) ? "App_Data/SignedAgreements" : _storageSettings.SignedAgreementsPath;
            var targetDir = Path.IsPathRooted(configPath) ? configPath : Path.Combine(_env.ContentRootPath, configPath);
            if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);
            return targetDir;
        }

        /// <summary>Stores a generated signed agreement PDF the same way as an uploaded one; records its path on the agreement.</summary>
        private async Task StoreSignedPdfBytesAsync(int id, byte[] pdf, SignedCopyInfo info)
        {
            var fullFilePath = Path.Combine(SignedAgreementsDirectory(), $"{id}_{Guid.NewGuid():N}.pdf");
            await System.IO.File.WriteAllBytesAsync(fullFilePath, pdf);
            await _agreement.AddSignedCopyAsync(id, fullFilePath, DateTime.UtcNow, info);
        }

        /// <summary>
        /// Signed agreement came back (one step): upload the signed scan + the date written on it.
        /// Marks the agreement signed, creates the booking from its quotation and dates the agreement,
        /// booking and challan on that date. The first invoice is then issued with the same date
        /// (POST api/booking/{bookingId}/send-initial-invoice?issuedOn=yyyy-MM-dd).
        /// </summary>
        [HttpPost("{id:int}/sign")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [RequestSizeLimit(10 * 1024 * 1024)]
        public async Task<IActionResult> SignAgreement(int id, IFormFile? file, [FromForm] DateTime? signedDate, [FromForm] string? note)
        {
            try
            {
                if (signedDate == null)
                    return BadRequest(new { isSuccessful = false, message = "Enter the date written on the signed agreement." });
                var date = signedDate.Value.Date;
                if (date > _clock.Today)
                    return BadRequest(new { isSuccessful = false, message = "The signed date cannot be in the future." });

                var agreement = await _agreement.GetAgreementByIdAsync(id);
                if (agreement == null)
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                if (agreement.BookingId != null)
                    return BadRequest(new { isSuccessful = false, message = $"This agreement is already signed (booking #{agreement.BookingId})." });
                if (agreement.SentDate != default && date < agreement.SentDate.Date)
                    return BadRequest(new { isSuccessful = false, message = $"The signed date cannot be before the agreement was sent ({agreement.SentDate:d MMM yyyy})." });
                // Multi-room before MRQ_03 to MRQ_14: refused before the scan is stored (MarkAgreementSignedAsync refuses too, but only after the store).
                if (await MultiRoomRefusalAsync(agreement.QuotationId) is string multiRoom)
                    return BadRequest(new { isSuccessful = false, message = multiRoom });

                // AGR_02: WorkNest signs first; refuse before the scan is stored.
                var providerSig = await _agreement.GetProviderSignatureAsync(id, null);
                if (providerSig.Required && !providerSig.Signed)
                    return Conflict(new
                    {
                        isSuccessful = false, code = ProviderSignatureRequiredException.Code,
                        message = $"WorkNest has not signed this agreement yet. {providerSig.SentByName ?? "The sales executive who sent it"} must sign it for WorkNest (Agreement Details > Sign for WorkNest) before the booking is created."
                    });

                // 1. Store the signed scan (same checks as upload-signed). When the customer already uploaded
                //    it from the portal, the admin is verifying that copy and a new file is optional.
                bool customerCopyOnFile = !string.IsNullOrWhiteSpace(agreement.SignedPdfPath);
                if (file != null || !customerCopyOnFile)
                {
                    var upload = await SaveSignedPdfAsync(id, file,
                        new SignedCopyInfo(SignedCopySource.StaffUpload, await ResolveActorIdAsync(), User.GetEmail()));
                    if (upload.Error != null)
                        return BadRequest(new { isSuccessful = false, message = upload.Error });
                }

                // 2. Mark signed + create the booking, dated on the agreement
                int? actorId = await ResolveActorIdAsync();
                var result = await _agreement.MarkAgreementSignedAsync(id, actorId, note, date);

                return Ok(await SignedAnswerAsync(result, $"Signed agreement saved. Booking #{result.BookingId} created, dated {date:d MMM yyyy}."));
            }
            catch (ProviderSignatureRequiredException ex)
            {
                return Conflict(new { isSuccessful = false, code = ProviderSignatureRequiredException.Code, message = ex.Message });
            }
            catch (WorkNest.Application.Helpers.MultiRoomNotAvailableException ex)
            {
                return BadRequest(new { isSuccessful = false, message = ex.Message });   // multi-room before MRQ_03 to MRQ_14
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>
        /// The answer of the two staff paths that make a booking from a signed agreement: { isSuccessful, data, message } as before, plus, when
        /// the combined-invoice scripts have run (CMB 3.1), whether the new booking's monthly invoice will be combined with the customer's
        /// other bookings: combinedWith and combinedFrom, or notCombinedReason, and combinedInvoiceMessage. Worked out after the booking was
        /// dated on the agreement. Only an answer: a failure is logged and the booking stands.
        /// </summary>
        private async Task<Dictionary<string, object?>> SignedAnswerAsync(AgreementResponseDto result, string message)
        {
            var answer = new Dictionary<string, object?> { ["isSuccessful"] = true, ["data"] = result, ["message"] = message };
            var forecaster = HttpContext?.RequestServices.GetService<ICombinedInvoiceForecaster>();
            if (forecaster != null && result.BookingId is int bookingId && bookingId > 0)
            {
                try { CombinedInvoiceForecaster.PutInto(answer, await forecaster.ForecastAsync(bookingId, HttpContext?.RequestAborted ?? default)); }
                catch (Exception ex) { _logger.LogWarning(ex, "Booking {BookingId}: the combined-invoice forecast failed; the booking was made.", bookingId); }
            }
            return answer;
        }

        /// <summary>Validates and stores a signed agreement PDF as the agreement's current copy (earlier copies are kept).</summary>
        private async Task<(string? Error, string? FileName, DateTime UploadedAtUtc)> SaveSignedPdfAsync(int id, IFormFile? file, SignedCopyInfo info)
        {
            if (file == null || file.Length == 0) return ("Attach the signed agreement (PDF).", null, default);
            var ext = Path.GetExtension(file.FileName);
            if (string.IsNullOrWhiteSpace(ext) || !ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                return ("Only PDF files (.pdf) are allowed.", null, default);
            if (file.Length > 10 * 1024 * 1024) return ("File size exceeds the 10MB limit.", null, default);
            await using (var stream = file.OpenReadStream())
            {
                var header = new byte[5];
                int read = await stream.ReadAsync(header, 0, 5);
                if (read < 5 || Encoding.ASCII.GetString(header) != "%PDF-")
                    return ("Invalid file signature. Uploaded file is not a valid PDF document.", null, default);
            }
            var fileName = $"{id}_{Guid.NewGuid():N}.pdf";
            var fullFilePath = Path.Combine(SignedAgreementsDirectory(), fileName);
            await using (var destStream = new FileStream(fullFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await file.CopyToAsync(destStream);
            var uploadedAtUtc = DateTime.UtcNow;
            await _agreement.AddSignedCopyAsync(id, fullFilePath, uploadedAtUtc, info);
            return (null, fileName, uploadedAtUtc);
        }

        [HttpPost("{id:int}/upload-signed")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [RequestSizeLimit(10 * 1024 * 1024)]
        public async Task<IActionResult> UploadSignedAgreement(int id, IFormFile? file)
        {
            try
            {
                var agreement = await _agreement.GetAgreementByIdAsync(id);
                if (agreement == null)
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                if (agreement.BookingId != null)
                    return BadRequest(new { isSuccessful = false, message = $"This agreement is linked to booking #{agreement.BookingId}. Use Amend signed copy." });
                // Multi-room before MRQ_03 to MRQ_14: refused before the copy is stored.
                if (await MultiRoomRefusalAsync(agreement.QuotationId) is string multiRoom)
                    return BadRequest(new { isSuccessful = false, message = multiRoom });

                var upload = await SaveSignedPdfAsync(id, file,
                    new SignedCopyInfo(SignedCopySource.StaffUpload, await ResolveActorIdAsync(), User.GetEmail()));
                if (upload.Error != null)
                    return BadRequest(new { isSuccessful = false, message = upload.Error });

                return Ok(new
                {
                    isSuccessful = true,
                    data = new { agreementId = id, signedPdfUploadedAt = upload.UploadedAtUtc, fileName = upload.FileName },
                    message = "Signed agreement uploaded successfully."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>A new version of the signed copy, with the reason for it. The earlier versions are kept in the history.</summary>
        [HttpPost("{id:int}/amend-signed")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [RequestSizeLimit(10 * 1024 * 1024)]
        public async Task<IActionResult> AmendSignedAgreement(int id, IFormFile? file, [FromForm] string? reason)
        {
            try
            {
                var why = (reason ?? "").Trim();
                if (why.Length == 0)
                    return BadRequest(new { isSuccessful = false, message = "Enter the reason for amending the signed copy." });
                if (why.Length > 500)
                    return BadRequest(new { isSuccessful = false, message = "The reason can be at most 500 characters." });
                if (await _agreement.GetAgreementByIdAsync(id) == null)
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });

                var upload = await SaveSignedPdfAsync(id, file,
                    new SignedCopyInfo(SignedCopySource.Amendment, await ResolveActorIdAsync(), User.GetEmail(), why));
                if (upload.Error != null)
                    return BadRequest(new { isSuccessful = false, message = upload.Error });

                return Ok(new
                {
                    isSuccessful = true,
                    data = new { agreementId = id, signedPdfUploadedAt = upload.UploadedAtUtc, fileName = upload.FileName },
                    message = "Signed copy amended."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>Staff: every version of the signed copy, newest first.</summary>
        [HttpGet("{id:int}/signed-copies")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> GetSignedCopies(int id)
        {
            try
            {
                return Ok(new { isSuccessful = true, data = await _agreement.GetSignedCopiesAsync(id) });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        [HttpGet("{id:int}/signed-copies/{copyId:int}/download")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> DownloadSignedCopy(int id, int copyId)
        {
            try
            {
                var copy = (await _agreement.GetSignedCopiesAsync(id)).FirstOrDefault(c => c.Id == copyId);
                if (copy == null)
                    return NotFound(new { isSuccessful = false, message = "Signed copy not found." });
                var path = Path.IsPathRooted(copy.FilePath) ? copy.FilePath : Path.Combine(_env.ContentRootPath, copy.FilePath);
                if (!System.IO.File.Exists(path))
                    return NotFound(new { isSuccessful = false, message = "Signed copy is missing on the server." });
                return File(await System.IO.File.ReadAllBytesAsync(path), "application/pdf", $"signed-lease-{id}-copy-{copyId}.pdf");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        [HttpGet("{id:int}/signed-pdf")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> DownloadSignedAgreementPdf(int id)
        {
            try
            {
                var agreement = await _agreement.GetAgreementByIdAsync(id);
                if (agreement == null)
                {
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                }

                var esigned = await _agreement.GetESignedAgreementPdfAsync(id);   // e-signed: signatures on page 1 + certificate
                if (esigned != null) return File(esigned, "application/pdf", $"signed-lease-{id}.pdf");

                if (string.IsNullOrWhiteSpace(agreement.SignedPdfPath))
                {
                    return NotFound(new { isSuccessful = false, message = $"No signed PDF has been uploaded for Agreement #{id}." });
                }

                var fullFilePath = agreement.SignedPdfPath;
                if (!Path.IsPathRooted(fullFilePath))
                {
                    fullFilePath = Path.Combine(_env.ContentRootPath, fullFilePath);
                }

                if (!System.IO.File.Exists(fullFilePath))
                {
                    return NotFound(new { isSuccessful = false, message = "Signed PDF file is missing on disk." });
                }

                var fileBytes = await System.IO.File.ReadAllBytesAsync(fullFilePath);
                return File(fileBytes, "application/pdf", $"signed-lease-{id}.pdf");
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        /// <summary>Why the agreement or its signed copy may not be deleted (a booking depends on it, or it is signed), else null.</summary>
        private async Task<string?> DeleteRefusalAsync(int id)
        {
            var a = await _agreement.GetAgreementByIdAsync(id);
            if (a == null) return null;   // the delete itself answers 404
            if (a.BookingId != null) return $"This agreement is linked to booking #{a.BookingId} and cannot be deleted.";
            var status = (a.Status ?? "").Trim();
            return status.Equals("Signed", StringComparison.OrdinalIgnoreCase) || status.Equals("Converted", StringComparison.OrdinalIgnoreCase)
                ? "This agreement is signed and cannot be deleted."
                : null;
        }

        [HttpDelete("{id:int}")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin")]
        public async Task<IActionResult> DeleteAgreement(int id)
        {
            try
            {
                if (await DeleteRefusalAsync(id) is string refusal)
                    return BadRequest(new { isSuccessful = false, message = refusal });
                var success = await _agreement.DeleteAgreementAsync(id);
                if (!success)
                {
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                }

                return Ok(new { isSuccessful = true, message = $"Agreement #{id} deleted successfully." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }

        public sealed class VoidSignedCopyRequest { public string? Reason { get; set; } }

        /// <summary>Voids the signed copy (super admin only). The file and its history row stay on record, marked voided.</summary>
        [HttpDelete("{id:int}/signed-pdf")]
        [Authorize(Roles = "super_admin,SuperAdmin")]
        public async Task<IActionResult> DeleteSignedPdf(int id, [FromBody] VoidSignedCopyRequest? body)
        {
            try
            {
                var reason = body?.Reason?.Trim();
                if (string.IsNullOrWhiteSpace(reason))
                    return BadRequest(new { isSuccessful = false, message = "Enter the reason for voiding the signed copy." });
                if (await DeleteRefusalAsync(id) is string refusal)
                    return BadRequest(new { isSuccessful = false, message = refusal });
                var success = await _agreement.DeleteSignedPdfAsync(id, await ResolveActorIdAsync(), Truncate(reason, 500));
                if (!success)
                {
                    return NotFound(new { isSuccessful = false, message = $"Agreement #{id} not found." });
                }

                return Ok(new { isSuccessful = true, message = $"Signed copy of Agreement #{id} voided. It stays on record." });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { isSuccessful = false, message = ClientError.Message(ex) });
            }
        }
    }
}
