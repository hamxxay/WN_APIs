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
    /// End booking (spec 2026-12-05): preview, end on a date (today or later), cancel a scheduled end.
    /// Admin / super admin: any booking. Sales executive: bookings of their locations only ([RecordScope] answers 404). Receptionists: no.
    /// </summary>
    [ApiController]
    [Route("api/booking/{id:int}/end")]
    [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
    [ValidateLocationScope]
    [RecordScope(RecordKind.Booking, "id")]
    public class BookingEndController : ControllerBase
    {
        private readonly IBookingEndService _ends;
        private readonly IDbRepository _db;

        public BookingEndController(IBookingEndService ends, IDbRepository db)
        {
            _ends = ends;
            _db = db;
        }

        /// <summary>The signed-in user's id: the JWT id claim, else looked up by the JWT email (as InvoiceController / TransferController).</summary>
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

        /// <summary>GET api/booking/{id}/end/preview?date=yyyy-MM-dd: what the end would do; 400 with the reason when it can't end on that date.</summary>
        [HttpGet("preview")]
        public async Task<IActionResult> Preview(int id, [FromQuery] DateTime? date)
        {
            if (date == null) return BadRequest(ApiResponse.Fail("Choose an end date."));
            try
            {
                var preview = await _ends.PreviewAsync(id, date.Value.Date);
                return preview.Error != null ? BadRequest(ApiResponse.Fail(preview.Error)) : Ok(ApiResponse.Ok(preview));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }

        /// <summary>POST api/booking/{id}/end { endDate, reason }: ends the booking (today) or schedules the end (a later date).</summary>
        [HttpPost]
        public async Task<IActionResult> End(int id, [FromBody] BookingEndRequest? body)
        {
            if (body?.EndDate == null) return BadRequest(ApiResponse.Fail("Choose an end date."));
            try
            {
                var result = await _ends.EndAsync(id, body.EndDate.Value.Date, body.Reason, await ResolveUserIdAsync(), User.GetEmail());
                return Ok(ApiResponse.Ok(result, result.State == "Done" ? "Booking ended." : "Booking end scheduled."));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }

        /// <summary>POST api/booking/{id}/end/cancel: cancels a scheduled end; 404 when there is none.</summary>
        [HttpPost("cancel")]
        public async Task<IActionResult> Cancel(int id)
        {
            try
            {
                await _ends.CancelAsync(id, await ResolveUserIdAsync(), User.GetEmail());
                return Ok(ApiResponse.Ok("Scheduled end cancelled."));
            }
            catch (BookingEndException ex) { return Refused(ex); }
        }
    }
}
