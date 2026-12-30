using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Authorize]
    public class BranchController : ControllerBase
    {
        private readonly IBranchService _branch;
        public BranchController(IBranchService branch) => _branch = branch;

        // Branches and companies (names, emails, phones) are internal: CMS roles only. No website or app page reads them.
        [HttpGet("api/branch")]
        public async Task<IActionResult> Branches() =>
            User.IsAnyStaff() ? Ok(await _branch.GetAllBranchesAsync()) : Forbid();

        [HttpGet("api/company")]
        public async Task<IActionResult> Companies() =>
            User.IsAnyStaff() ? Ok(await _branch.GetAllCompaniesAsync()) : Forbid();

        [HttpGet("api/city")]
        [AllowAnonymous]
        public async Task<IActionResult> Cities() =>
            Ok(await _branch.GetAllCitiesAsync());
    }
}
