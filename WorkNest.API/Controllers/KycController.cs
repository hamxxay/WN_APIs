using System;
using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Application.DTOs.Kyc;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Constants;
using WorkNest.Domain.Entities;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Authorize(Policy = "KycAccessPolicy")]
    [SalesManagerAllowed] // the sales manager verifies their executives' KYC uploads (KycService checks which)
    [Route("api/kyc")]
    public class KycController : ControllerBase
    {
        private readonly IKycService _kycService;
        private readonly IDbRepository _db;

        public KycController(IKycService kycService, IDbRepository db)
        {
            _kycService = kycService;
            _db = db;
        }

        /// <summary>
        /// WN_Users.Id of the signed-in staff member, found by the token's email (the token's own id is the user's GUID, not
        /// this number). Null when the account can't be found: the action is then refused, never recorded under another user.
        /// </summary>
        private async Task<int?> CurrentUserIdAsync()
        {
            var email = User.GetEmail();
            return string.IsNullOrWhiteSpace(email) ? null : (await _db.GetUserIdByEmailAsync(email)).Id;
        }

        private ObjectResult UnknownUser() =>
            StatusCode(403, new { success = false, message = "Your account could not be identified. Sign out and sign in again." });

        private string GetCurrentUserRole() => User.GetRole();
        // Admins and Sales Executives are limited to their locations (main + extra); Super Admins see every location (null).
        // One customer is reachable with the same rule as GET customer/{id} ([RecordScope]): customers of the caller's
        // locations and customers with no location yet; customers tied only to other locations are refused.
        private IReadOnlyCollection<int>? Scope() => User.IsLocationBoundRole() ? User.GetLocationIds() : null;

        /// <summary>
        /// KYC Portal - Customer List Page
        /// </summary>
        [HttpGet("")]
        public async Task<IActionResult> Index(
            [FromQuery] int page = 1,
            [FromQuery] int limit = 20,
            [FromQuery] string? search = null,
            [FromQuery] string? status = null,
            [FromQuery] bool awaitingMe = false)
        {
            var (items, total) = await _kycService.GetCustomerKycListAsync(page, limit, search, Scope(), status,
                GetCurrentUserRole(), await CurrentUserIdAsync(), awaitingMe);
            return Ok(new { items, total, page, limit });
        }

        /// <summary>Sales manager: how many customers have KYC documents waiting for their verification (the KYC Portal alert).</summary>
        [HttpGet("awaiting-me/count")]
        public async Task<IActionResult> AwaitingMeCount() =>
            Ok(new { count = await _kycService.CountAwaitingMeAsync(Scope(), GetCurrentUserRole(), await CurrentUserIdAsync()) });

        /// <summary>Verify every pending document of a customer that the caller may decide (the list row's Verify button).</summary>
        [HttpPost("verify-customer/{customerId:int}")]
        [Authorize(Policy = "KycVerifyPolicy")]
        public async Task<IActionResult> VerifyCustomer(int customerId)
        {
            if (await CurrentUserIdAsync() is not int userId) return UnknownUser();
            var (success, message, verified) = await _kycService.VerifyCustomerPendingAsync(customerId, userId, GetCurrentUserRole(), Scope());
            return success ? Ok(new { success = true, message, verified }) : BadRequest(new { success = false, message });
        }

        /// <summary>
        /// KYC Portal - Customer Details &amp; KYC Document Management Page
        /// </summary>
        [HttpGet("{id}")]
        public async Task<IActionResult> CustomerKyc(string id)
        {
            var model = await _kycService.GetCustomerKycPortalAsync(id, Scope(), GetCurrentUserRole(), await CurrentUserIdAsync());
            if (model == null)
            {
                return NotFound(new { message = "Customer not found or access is unauthorized for your location." });
            }

            return Ok(model);
        }

        /// <summary>
        /// Upload or Replace KYC Document
        /// </summary>
        [HttpPost("upload")]
        public async Task<IActionResult> UploadDocument([FromForm] UploadKycDocumentDto request)
        {
            if (request.File == null || request.File.Length == 0)
            {
                return BadRequest(new { success = false, message = "Please select a file to upload." });
            }
            if (await CurrentUserIdAsync() is not int userId) return UnknownUser();

            var (success, message, docId) = await _kycService.UploadOrReplaceDocumentAsync(
                request.CustomerId,
                request.DocumentTypeId,
                request.SlotNo <= 0 ? (byte)1 : request.SlotNo,
                request.HolderName,
                request.ExpiryDate,
                request.File,
                userId,
                Scope()
            );

            if (!success)
            {
                return BadRequest(new { success = false, message });
            }

            return Ok(new { success = true, message, documentId = docId });
        }

        /// <summary>
        /// Verify KYC Document (admins, or the uploading sales executive's sales manager)
        /// </summary>
        [HttpPost("verify")]
        [Authorize(Policy = "KycVerifyPolicy")]
        public async Task<IActionResult> VerifyDocument([FromBody] VerifyKycDocumentDto request)
        {
            if (await CurrentUserIdAsync() is not int userId) return UnknownUser();
            var (success, message) = await _kycService.VerifyOrRejectDocumentAsync(
                request.DocumentId,
                KycDocumentStatus.Verified,
                request.Remarks,
                userId,
                GetCurrentUserRole(),
                Scope()
            );

            if (!success)
            {
                return BadRequest(new { success = false, message });
            }

            return Ok(new { success = true, message });
        }

        /// <summary>
        /// Reject KYC Document (admins, or the uploading sales executive's sales manager)
        /// </summary>
        [HttpPost("reject")]
        [Authorize(Policy = "KycVerifyPolicy")]
        public async Task<IActionResult> RejectDocument([FromBody] VerifyKycDocumentDto request)
        {
            if (string.IsNullOrWhiteSpace(request.Remarks))
            {
                return BadRequest(new { success = false, message = "Rejection remarks are mandatory." });
            }
            if (await CurrentUserIdAsync() is not int userId) return UnknownUser();

            var (success, message) = await _kycService.VerifyOrRejectDocumentAsync(
                request.DocumentId,
                KycDocumentStatus.Rejected,
                request.Remarks,
                userId,
                GetCurrentUserRole(),
                Scope()
            );

            if (!success)
            {
                return BadRequest(new { success = false, message });
            }

            return Ok(new { success = true, message });
        }

        /// <summary>
        /// View or Download Document File (Authorized & Location-Scoped Stream)
        /// </summary>
        [HttpGet("document/{id}/download")]
        [HttpGet("document/{id}/view")]
        public async Task<IActionResult> StreamDocument(int id, [FromQuery] bool inline = false)
        {
            var (stream, contentType, fileName, error) = await _kycService.DownloadDocumentAsync(id, Scope());

            if (stream == null)
            {
                return NotFound(new { message = error });
            }

            Response.Headers.Append("X-Content-Type-Options", "nosniff");
            Response.Headers.Append("Content-Disposition", $"{(inline ? "inline" : "attachment")}; filename=\"{fileName}\"");

            return File(stream, contentType);
        }

        /// <summary>
        /// Document Version History
        /// </summary>
        [HttpGet("history/{customerId}/{documentTypeId}/{slotNo}")]
        public async Task<IActionResult> GetDocumentHistory(int customerId, int documentTypeId, byte slotNo = 1)
        {
            var history = await _kycService.GetDocumentHistoryAsync(customerId, documentTypeId, slotNo, Scope());
            if (history == null)
            {
                return NotFound(new { message = "Customer not found or access is unauthorized for your location." });
            }

            return Ok(history);
        }
    }
}
