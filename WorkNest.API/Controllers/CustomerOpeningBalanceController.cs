using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Customer opening balance (CMS customer page, "Opening balance" tab): past Service Fee / Security / Receipt rows of a
    /// customer from before WorkNest, each posted to the ledger (invoices and fee receipts), and reversed instead of edited.
    /// Super admin only. Database: Database/Customers/COB_01..COB_03; before they run every call answers 503
    /// "Run COB_01…COB_03 on the database.". Errors: 400 rule, 403 not super admin, 404 customer / row not found.
    /// </summary>
    [ApiController]
    [Route("api/customer/{id:int}/opening-balance")]
    [Authorize(Roles = SuperAdminRoles)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class CustomerOpeningBalanceController : ControllerBase
    {
        public const string SuperAdminRoles = "super_admin,SuperAdmin";

        private readonly ICustomerOpeningBalanceService _service;
        private readonly IDbRepository? _db;

        public CustomerOpeningBalanceController(ICustomerOpeningBalanceService service, IDbRepository? db = null)
        {
            _service = service;
            _db = db;
        }

        /// <summary>GET: the statement (running balance, totals), the locations and the default location (latest booking's).</summary>
        [HttpGet]
        public Task<IActionResult> Get(int id, CancellationToken ct = default) => Run(async () =>
            Ok(ApiResponse.Ok(await _service.GetAsync(id, ct))));

        /// <summary>
        /// POST { rows: [{ date, description, type, amount, cashAccountId, locationId }] }: checks every row, then posts them in
        /// date order. 200 when at least one row was posted (isSuccessful = all posted), 400 when none was; data = per-row results.
        /// </summary>
        [HttpPost]
        public Task<IActionResult> Post(int id, [FromBody] OpeningPostRequest? request, CancellationToken ct = default) => Run(async () =>
        {
            var result = await _service.PostAsync(id, request, await ResolveUserIdAsync(), User.GetEmail(), ct);
            var response = new ApiResponse { IsSuccessful = result.AllPosted, Message = result.Message, Data = result };
            return result.Posted == 0 ? BadRequest(response) : Ok(response);
        });

        /// <summary>POST {entryId}/reverse: posts the opposite entry of one row ("Reverse the receipt first." for a paid invoice).</summary>
        [HttpPost("{entryId:int}/reverse")]
        public Task<IActionResult> Reverse(int id, int entryId, CancellationToken ct = default) => Run(async () =>
        {
            var result = await _service.ReverseAsync(id, entryId, await ResolveUserIdAsync(), User.GetEmail(), ct);
            return Ok(ApiResponse.Ok(result, result.Message));
        });

        /// <summary>The signed-in user's id: the JWT id claim, else looked up by the JWT email.</summary>
        private async Task<int?> ResolveUserIdAsync()
        {
            var idClaim = User.FindFirst("id")?.Value ?? User.FindFirst("userId")?.Value
                          ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out var userId) && userId > 0) return userId;
            var email = User.GetEmail();
            if (_db == null || string.IsNullOrWhiteSpace(email)) return null;
            var row = await _db.GetUserByEmailAsync(email);
            return row?.TryGetValue("Id", out var v) == true && v != null ? Convert.ToInt32(v) : null;
        }

        private bool CallerIsSuperAdmin() =>
            User.IsSuperAdmin() || User.IsInRole("super_admin") || User.IsInRole("SuperAdmin");

        private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
        {
            if (!CallerIsSuperAdmin()) return StatusCode(403, ApiResponse.Fail("Only a super admin can manage opening balances."));
            try { return await action(); }
            catch (OpeningBalanceNotInstalledException) { return StatusCode(503, ApiResponse.Fail(OpeningBalanceNotInstalledException.UserMessage)); }
            catch (OpeningBalanceRuleException ex) { return BadRequest(ApiResponse.Fail(ex.Message)); }
            catch (OpeningBalanceNotFoundException ex) { return NotFound(ApiResponse.Fail(ex.Message)); }
        }
    }
}
