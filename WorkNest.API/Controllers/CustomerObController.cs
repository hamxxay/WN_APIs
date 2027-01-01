using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Customer Opening Balance form (CMS customer page, "+ OB"): the accounts system's own opening balance of a customer
    /// (dbo.CustomersVendorsOB). Super admin only. Every call answers the form again (entries, total, lists). Errors: 400 rule,
    /// 403 not super admin, 404 customer / entry not found, 503 script CUS_05 has not run.
    /// The "Opening balance" tab is another feature: <see cref="CustomerOpeningBalanceController"/>.
    /// </summary>
    [ApiController]
    [Route("api/customer/{id:int}/customer-opening-balance")]
    [Authorize(Roles = CustomerOpeningBalanceController.SuperAdminRoles)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class CustomerObController : ControllerBase
    {
        private readonly ICustomerObService _service;
        private readonly IDbRepository _db;

        public CustomerObController(ICustomerObService service, IDbRepository db)
        {
            _service = service;
            _db = db;
        }

        [HttpGet]
        public Task<IActionResult> Get(int id, CancellationToken ct = default) =>
            Run(() => _service.GetAsync(id, ct), "Success");

        /// <summary>POST { date, type, transTypeId, provinceId, referenceNo, amount, locationId }.</summary>
        [HttpPost]
        public Task<IActionResult> Add(int id, [FromBody] CustomerObRequest? request, CancellationToken ct = default) =>
            Run(async () => await _service.AddAsync(id, request, await ResolveUserIdAsync(), User.GetEmail(), ct), "Opening balance saved.");

        [HttpPut("{entryId:int}")]
        public Task<IActionResult> Update(int id, int entryId, [FromBody] CustomerObRequest? request, CancellationToken ct = default) =>
            Run(async () => await _service.UpdateAsync(id, entryId, request, await ResolveUserIdAsync(), User.GetEmail(), ct), "Opening balance updated.");

        [HttpDelete("{entryId:int}")]
        public Task<IActionResult> Delete(int id, int entryId, CancellationToken ct = default) =>
            Run(async () => await _service.DeleteAsync(id, entryId, await ResolveUserIdAsync(), User.GetEmail(), ct), "Opening balance deleted.");

        /// <summary>The signed-in user's id: the JWT id claim, else looked up by the JWT email.</summary>
        private async Task<int?> ResolveUserIdAsync()
        {
            var idClaim = User.FindFirst("id")?.Value ?? User.FindFirst("userId")?.Value
                          ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out var userId) && userId > 0) return userId;
            var email = User.GetEmail();
            if (string.IsNullOrWhiteSpace(email)) return null;
            var row = await _db.GetUserByEmailAsync(email);
            return row?.TryGetValue("Id", out var v) == true && v != null ? Convert.ToInt32(v) : null;
        }

        private async Task<IActionResult> Run(Func<Task<CustomerObView>> action, string message)
        {
            try { return Ok(ApiResponse.Ok(await action(), message)); }
            catch (CustomerObNotInstalledException) { return StatusCode(503, ApiResponse.Fail(CustomerObNotInstalledException.UserMessage)); }
            catch (OpeningBalanceRuleException ex) { return BadRequest(ApiResponse.Fail(ex.Message)); }
            catch (OpeningBalanceNotFoundException ex) { return NotFound(ApiResponse.Fail(ex.Message)); }
        }
    }
}
