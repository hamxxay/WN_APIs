using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.Attendant;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// "Employees" on a customer's own booking (website My Bookings, app booking detail). Only the customer who booked
    /// it (any signed-in account, also a staff account that booked; WN_Bookings.UserId, or the booking is invoiced to
    /// their customer record) - anyone else, also
    /// an employee with their own login, gets 404. People they add go on the room at once (no sales check) and the
    /// customer enrols their fingerprint / face at the room's machine (not cards).
    /// Several-room booking: every route takes ?room={bookingDetailId} to work on that room (default: the booking's own room).
    /// </summary>
    [ApiController]
    [Authorize] // ownership is checked per booking / customer, so a staff account that is also a customer works too
    public class CustomerEmployeeController : ControllerBase
    {
        private readonly IBookingEmployeeService _employees;

        public CustomerEmployeeController(IBookingEmployeeService employees)
        {
            _employees = employees;
        }

        /// <summary>The booking's employees (on the room), seats, and the customer's other people.</summary>
        [HttpGet("api/booking/my/{bookingId:int}/employees")]
        public Task<IActionResult> Get(int bookingId, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.GetAsync(bookingId, userId, room));

        /// <summary>Add an employee (mode "new" or "existing"); they are on the room at once.</summary>
        [HttpPost("api/booking/my/{bookingId:int}/employees")]
        public Task<IActionResult> Add(int bookingId, [FromBody] AddBookingEmployeeRequest? request, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.AddAsync(bookingId, userId, request, room));

        /// <summary>Remove an employee; one already on the room also loses their door access right away.</summary>
        [HttpDelete("api/booking/my/{bookingId:int}/employees/{personId:int}")]
        public Task<IActionResult> Remove(int bookingId, int personId, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.RemoveAsync(bookingId, userId, personId, room));

        /// <summary>Set (or correct) a person's e-mail: the account they sign in to the app with to open the room door.</summary>
        [HttpPut("api/booking/my/{bookingId:int}/employees/{personId:int}/email")]
        public Task<IActionResult> SetEmail(int bookingId, int personId, [FromBody] SetBookingEmployeeEmailRequest? request, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.SetEmailAsync(bookingId, userId, personId, request, room));

        /// <summary>
        /// Fingerprint or face (kind) on the room's machine, then copied to the Entrance machines. Long-running: it waits
        /// for the person at the machine (fingerprint about 45 s, face up to about 90 s).
        /// </summary>
        [HttpPost("api/booking/my/{bookingId:int}/employees/{personId:int}/enroll/{kind}")]
        public Task<IActionResult> Enroll(int bookingId, int personId, string kind, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.EnrollAsync(bookingId, userId, personId, kind, room));

        /// <summary>
        /// The owner's own fingerprint or face on the room's machine (long-running, like the employee one). Several-room
        /// booking: ?bookingDetailId= (or ?room=) picks the room.
        /// </summary>
        [HttpPost("api/booking/my/{bookingId:int}/employees/me/enroll/{kind}")]
        public Task<IActionResult> EnrollMe(int bookingId, string kind, [FromQuery] int? bookingDetailId = null, [FromQuery] int? room = null) =>
            RunAsync(userId => _employees.EnrollOwnerAsync(bookingId, userId, kind, bookingDetailId ?? room));

        private async Task<IActionResult> RunAsync(Func<int, Task<BookingEmployeeOutcome>> action)
        {
            var userId = await _employees.ResolveUserIdAsync(User.GetEmail(), User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
            if (userId is not > 0) return NotFound(ApiResponse.Fail("Booking not found."));
            try
            {
                return ToResult(await action(userId.Value));
            }
            catch (BookingEmployeesNotInstalledException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail(BookingEmployeesNotInstalledException.UserMessage));
            }
        }

        internal static IActionResult ToResult(BookingEmployeeOutcome o) =>
            new ObjectResult(new ApiResponse { IsSuccessful = o.IsSuccessful, Message = o.Message, Data = o.Data }) { StatusCode = o.StatusCode };
    }
}
