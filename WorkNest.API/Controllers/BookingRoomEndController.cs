using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// End one room of a multi-room booking (stage 5): context, preview, end on a date (today or later), cancel a scheduled room end.
    /// Same access as End booking: admin / super admin any booking, sales executive their locations only ([RecordScope] answers 404).
    /// </summary>
    [ApiController]
    [Route("api/booking/{id:int}/rooms")]
    [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
    [ValidateLocationScope]
    [RecordScope(RecordKind.Booking, "id")]
    public class BookingRoomEndController : ControllerBase
    {
        private readonly IBookingRoomEndService _roomEnds;
        private readonly IDbRepository _db;

        public BookingRoomEndController(IBookingRoomEndService roomEnds, IDbRepository db)
        {
            _roomEnds = roomEnds;
            _db = db;
        }

        /// <summary>The signed-in user's id: the JWT id claim, else looked up by the JWT email (as BookingEndController).</summary>
        private async Task<int?> ResolveUserIdAsync()
        {
            var idClaim = User.FindFirst("id")?.Value ?? User.FindFirst("userId")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(idClaim, out var id) && id > 0) return id;
            var email = User.GetEmail();
            if (string.IsNullOrWhiteSpace(email)) return null;
            var row = await _db.GetUserByEmailAsync(email);
            return row?.TryGetValue("Id", out var v) == true && v != null ? Convert.ToInt32(v) : null;
        }

        private IActionResult Refused(BookingEndException ex) =>
            ex.NotFound ? NotFound(ApiResponse.Fail(ex.Message)) : BadRequest(ApiResponse.Fail(ex.Message));

        /// <summary>GET api/booking/{id}/rooms/end/context: the rooms, deposit months and room ends (no rooms when not set up or single-room).</summary>
        [HttpGet("end/context")]
        public async Task<IActionResult> Context(int id) => Ok(ApiResponse.Ok(await _roomEnds.GetContextAsync(id)));

        /// <summary>GET api/booking/{id}/rooms/{detailId}/end/preview?date=yyyy-MM-dd: what ending the room would do; 400 with the reason when refused.</summary>
        [HttpGet("{detailId:int}/end/preview")]
        public async Task<IActionResult> Preview(int id, int detailId, [FromQuery] DateTime? date)
        {
            if (date == null) return BadRequest(ApiResponse.Fail("Choose an end date."));
            try
            {
                var preview = await _roomEnds.PreviewAsync(id, detailId, date.Value.Date);
                return preview.Error != null ? BadRequest(ApiResponse.Fail(preview.Error)) : Ok(ApiResponse.Ok(preview));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }

        /// <summary>POST api/booking/{id}/rooms/{detailId}/end { endDate, reason, depositAction, depositAmount, depositInvoiceId }.</summary>
        [HttpPost("{detailId:int}/end")]
        public async Task<IActionResult> End(int id, int detailId, [FromBody] BookingRoomEndRequest? body)
        {
            if (body?.EndDate == null) return BadRequest(ApiResponse.Fail("Choose an end date."));
            try
            {
                var result = await _roomEnds.EndAsync(id, detailId, body, await ResolveUserIdAsync(), User.GetEmail());
                return Ok(ApiResponse.Ok(result, result.State == "Done" ? "Room ended." : "Room end scheduled."));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }

        /// <summary>POST api/booking/{id}/rooms/end/{endId}/cancel: cancels a scheduled room end; 404 when there is no such end.</summary>
        [HttpPost("end/{endId:int}/cancel")]
        public async Task<IActionResult> Cancel(int id, int endId)
        {
            try
            {
                await _roomEnds.CancelAsync(id, endId, await ResolveUserIdAsync(), User.GetEmail());
                return Ok(ApiResponse.Ok("Scheduled room end cancelled."));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }
    }
}
