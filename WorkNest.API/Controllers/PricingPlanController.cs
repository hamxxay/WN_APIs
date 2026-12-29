using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.Application.DTOs.PricingPlan;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Authorize]
    public class PricingPlanController : ControllerBase
    {
        private readonly IPricingPlanService _plans;
        public PricingPlanController(IPricingPlanService plans) => _plans = plans;

        private const string AdminRoles = "admin,Admin,super_admin,SuperAdmin";

        [HttpGet("api/pricingplan/all")]
        [AllowAnonymous]
        public async Task<IActionResult> All() =>
            Ok(ApiResponse.Ok(await _plans.GetAllPlansAsync()));

        [HttpGet("api/pricingplan")]
        [AllowAnonymous]
        public async Task<IActionResult> List(
            [FromQuery] int page = 1,
            [FromQuery] int limit = 10)
        {
            var (items, total) = await _plans.GetPlansAsync(page, limit);
            return Ok(new PaginatedResponse<object> { Data = items, Total = total });
        }

        [HttpPost("api/pricingplan")]
        [Authorize(Roles = AdminRoles)]
        public async Task<IActionResult> Create([FromBody] PricingPlanUpsertRequest request) =>
            StatusCode(201, await _plans.CreatePlanAsync(request, null));
    }
}
