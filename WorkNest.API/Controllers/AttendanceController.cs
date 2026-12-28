using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.Application.DTOs.Attendance;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// The customer's own attendance (website /my-attendance, app Attendance). Only the customer's MAIN account (the user
    /// linked to WN_Customers.UserId) and only when staff turned attendance on for a booking (ATT_05); anyone else (also an
    /// employee with their own login) gets 403, except api/attendance/my/status which answers enabled = false so the
    /// menu item stays hidden. Before the ATT_01 database update: 503.
    /// </summary>
    [ApiController]
    [Authorize] // ownership is checked per booking / customer, so a staff account that is also a customer works too
    public class AttendanceController : ControllerBase
    {
        public const string NotEnabledMessage = "Attendance is not enabled for your account";
        public const string BookingNotEnabledMessage = "Attendance is not enabled for this booking";

        private readonly IAttendanceService _attendance;
        private readonly IBookingEmployeeService _employees;

        public AttendanceController(IAttendanceService attendance, IBookingEmployeeService employees)
        {
            _attendance = attendance;
            _employees = employees;
        }

        /// <summary>The signed-in customer's bookings with attendance on (enabled = false, none, for everyone else).</summary>
        [HttpGet("api/attendance/my/status")]
        public Task<IActionResult> Status() =>
            Guarded(async () =>
            {
                var (userId, customer) = await MeAsync();
                var bookings = customer == null ? new List<AttendanceBookingDto>() : await _attendance.GetMyBookingsAsync(userId);
                return Ok(ApiResponse.Ok(new AttendanceStatusDto
                {
                    Enabled = bookings.Count > 0,
                    CustomerId = customer?.CustomerId,
                    CustomerName = customer?.CustomerName,
                    Bookings = bookings
                }));
            });

        /// <summary>Daily report from .. to (YYYY-MM-DD, default this month up to today, at most 62 days); personId narrows to one employee; bookingId default: the first enabled booking.</summary>
        [HttpGet("api/attendance/my/report")]
        public Task<IActionResult> Report([FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? personId, [FromQuery] int? bookingId = null) =>
            ForBooking(bookingId, (c, b) => _attendance.GetReportAsync(c, from, to, personId, b));

        [HttpGet("api/attendance/my/employees")]
        public Task<IActionResult> Employees([FromQuery] int? bookingId = null) =>
            ForBooking(bookingId, async (c, b) => AttendanceOutcome.Ok(await _attendance.GetEmployeesAsync(c.CustomerId, b)));

        [HttpGet("api/attendance/my/shifts")]
        public Task<IActionResult> Shifts() =>
            Enabled(async c => AttendanceOutcome.Ok(await _attendance.GetShiftsAsync(c.CustomerId)));

        [HttpPost("api/attendance/my/shifts")]
        public Task<IActionResult> AddShift([FromBody] AttendanceShiftInput? input) =>
            Enabled(c => _attendance.SaveShiftAsync(c.CustomerId, null, input, User.GetEmail()));

        [HttpPut("api/attendance/my/shifts/{id:int}")]
        public Task<IActionResult> UpdateShift(int id, [FromBody] AttendanceShiftInput? input) =>
            Enabled(c => _attendance.SaveShiftAsync(c.CustomerId, id, input, User.GetEmail()));

        /// <summary>Deletes a shift; its employees fall back to the default shift (or no shift).</summary>
        [HttpDelete("api/attendance/my/shifts/{id:int}")]
        public Task<IActionResult> DeleteShift(int id) =>
            Enabled(c => _attendance.DeleteShiftAsync(c.CustomerId, id, User.GetEmail()));

        /// <summary>An employee's own shift; shiftId null = the default shift (or no shift).</summary>
        [HttpPut("api/attendance/my/employees/{personId:int}/shift")]
        public Task<IActionResult> SetEmployeeShift(int personId, [FromBody] AttendanceShiftAssignInput? input) =>
            Enabled(c => _attendance.SetEmployeeShiftAsync(c.CustomerId, personId, input?.ShiftId, User.GetEmail()));

        /// <summary>Holidays of a year; without year all of them.</summary>
        [HttpGet("api/attendance/my/holidays")]
        public Task<IActionResult> Holidays([FromQuery] int? year) =>
            Enabled(async c => AttendanceOutcome.Ok(await _attendance.GetHolidaysAsync(c.CustomerId, year)));

        [HttpPost("api/attendance/my/holidays")]
        public Task<IActionResult> AddHoliday([FromBody] AttendanceHolidayInput? input) =>
            Enabled(c => _attendance.AddHolidayAsync(c.CustomerId, input, User.GetEmail()));

        [HttpDelete("api/attendance/my/holidays/{id:int}")]
        public Task<IActionResult> DeleteHoliday(int id) =>
            Enabled(c => _attendance.DeleteHolidayAsync(c.CustomerId, id));

        // ---- helpers ----

        private async Task<(int UserId, AttendanceCustomerRow? Customer)> MeAsync()
        {
            var userId = await _employees.ResolveUserIdAsync(User.GetEmail(), User.FindFirst(ClaimTypes.NameIdentifier)?.Value);
            return userId is > 0 ? (userId.Value, await _attendance.GetCustomerByUserAsync(userId.Value)) : (0, null);
        }

        /// <summary>Runs the action for one of the customer's bookings with attendance on; otherwise 403.</summary>
        private Task<IActionResult> ForBooking(int? bookingId, Func<AttendanceCustomerRow, int, Task<AttendanceOutcome>> action) =>
            Guarded(async () =>
            {
                var (userId, customer) = await MeAsync();
                var bookings = customer == null ? new List<AttendanceBookingDto>() : await _attendance.GetMyBookingsAsync(userId);
                var booking = bookingId == null ? bookings.FirstOrDefault() : bookings.FirstOrDefault(b => b.BookingId == bookingId);
                if (customer == null || booking == null)
                    return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail(BookingNotEnabledMessage));
                return ToResult(await action(customer, booking.BookingId));
            });

        /// <summary>Runs the action for the signed-in customer when attendance is on for them; otherwise 403.</summary>
        private Task<IActionResult> Enabled(Func<AttendanceCustomerRow, Task<AttendanceOutcome>> action) =>
            Guarded(async () =>
            {
                var (_, customer) = await MeAsync();
                if (customer is not { Enabled: true })
                    return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail(NotEnabledMessage));
                return ToResult(await action(customer));
            });

        /// <summary>ATT_01 not run yet: 503 with the contract's message.</summary>
        internal static async Task<IActionResult> Guarded(Func<Task<IActionResult>> action)
        {
            try
            {
                return await action();
            }
            catch (AttendanceNotInstalledException)
            {
                return new ObjectResult(ApiResponse.Fail(AttendanceNotInstalledException.UserMessage)) { StatusCode = StatusCodes.Status503ServiceUnavailable };
            }
        }

        internal static IActionResult ToResult(AttendanceOutcome o) =>
            new ObjectResult(new ApiResponse { IsSuccessful = o.IsSuccessful, Message = o.Message, Data = o.Data }) { StatusCode = o.StatusCode };
    }
}
