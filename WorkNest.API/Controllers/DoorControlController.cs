using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

namespace WorkNest.API.Controllers
{
    /// <summary>Super admin "Door control": list the door machines by room and open one. No bulk unlock.</summary>
    [ApiController]
    [Authorize(Roles = "super_admin,SuperAdmin")]
    public class DoorControlController : ControllerBase
    {
        private readonly IDoorControlService _doors;
        private readonly IDbRepository _db;

        public DoorControlController(IDoorControlService doors, IDbRepository db)
        {
            _doors = doors;
            _db = db;
        }

        [HttpGet("api/admin/doors")]
        public async Task<IActionResult> List([FromQuery] int? locationId = null, [FromQuery] string? type = null, [FromQuery] string? search = null)
        {
            try { return Ok(await _doors.ListAsync(locationId, type, search)); }
            catch (DoorControlNotInstalledException ex) { return StatusCode(503, new { ok = false, message = ex.Message }); }
        }

        [HttpPost("api/admin/doors/{deviceId:int}/unlock")]
        public async Task<IActionResult> Unlock(int deviceId)
        {
            var result = await _doors.UnlockAsync(deviceId, await StaffAsync());
            var body = new { ok = result.Status == DoorUnlockStatus.Ok, message = result.Message };
            return result.Status switch
            {
                DoorUnlockStatus.Ok => Ok(body),
                DoorUnlockStatus.Invalid => BadRequest(body),
                _ => Conflict(body)
            };
        }

        /// <summary>The token has the user id and email; the full name is on the user record.</summary>
        private async Task<DoorStaff> StaffAsync()
        {
            var email = User.GetEmail() ?? "";
            var id = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "";
            string? name = null;
            try
            {
                // The token's id is the user's public id (a GUID); older tokens carried the number.
                var row = Guid.TryParse(id, out var publicId) ? await _db.GetUserByPublicIdAsync(publicId)
                        : int.TryParse(id, out var userId) ? await _db.GetUserByIdAsync(userId)
                        : null;
                if (row == null && email.Length > 0) row = await _db.GetUserByEmailAsync(email);
                name = row?.FirstOrDefault(kv => kv.Key.Equals("Name", StringComparison.OrdinalIgnoreCase)).Value?.ToString()?.Trim();
            }
            catch { /* the email still identifies them */ }
            return new DoorStaff(id.Length > 0 ? id : email, string.IsNullOrEmpty(name) ? email : name, email);
        }
    }
}
