using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Application.DTOs.Attendance;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Staff view of customer attendance (CMS customer detail > Attendance, Reports > Attendance): read-only, also for
    /// customers with attendance off. Admins / super admins / sales executives turn attendance on or off per booking. Location-bound staff see
    /// only customers of their own locations (others answer 404). Before the ATT_01 database update: 503.
    /// </summary>
    [ApiController]
    [Authorize(Roles = StaffRoles)]
    [CeoAllowed]
    [SalesManagerAllowed]
    [RecordScope(RecordKind.Customer, "customerId")] // location-bound staff: only customers of their locations
    public class AdminAttendanceController : ControllerBase
    {
        private const string StaffRoles =
            "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive,sales_manager,ceo";
        // Who may switch a customer's attendance on/off (location-bound staff only for their locations' customers).
        private const string AdminRoles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive";

        private const string SwitchReadRoles = AdminRoles + ",receptionist,Receptionist";

        private readonly IAttendanceService _attendance;

        public AdminAttendanceController(IAttendanceService attendance)
        {
            _attendance = attendance;
        }

        /// <summary>Customers with attendance on, with employees, or with a booking active in the last 2 months (attendance on first), [{ customerId, customerName, enabled, employeeCount }].</summary>
        [ReceptionistAllowed]
        [HttpGet("api/admin/attendance/customers")]
        public Task<IActionResult> Customers() =>
            AttendanceController.Guarded(async () =>
                {
                    var customers = await _attendance.GetCustomersAsync(User.ScopedLocationIds(null));
                    // The receptionist only sees the customers who have attendance turned on.
                    if (User.IsReceptionist()) customers = customers.Where(c => c.Enabled).ToList();
                    return Ok(ApiResponse.Ok(customers));
                });

        /// <summary>Turns attendance on / off for the customer; returns the customer's AttendanceStatus.</summary>
        [HttpPut("api/admin/customers/{customerId:int}/attendance")]
        [Authorize(Roles = AdminRoles)]
        public Task<IActionResult> SetEnabled(int customerId, [FromBody] AttendanceEnableInput? input) =>
            AttendanceController.Guarded(async () =>
            {
                if (input == null) return BadRequest(ApiResponse.Fail("enabled is required."));
                return AttendanceController.ToResult(await _attendance.SetEnabledAsync(customerId, input.Enabled, User.GetEmail()));
            });

        [ReceptionistAllowed]
        [HttpGet("api/admin/bookings/{bookingId:int}/attendance")]
        [Authorize(Roles = SwitchReadRoles)]
        [RecordScope(RecordKind.Booking, "bookingId")]
        public Task<IActionResult> GetBooking(int bookingId) =>
            AttendanceController.Guarded(async () => AttendanceController.ToResult(await _attendance.GetBookingAttendanceAsync(bookingId)));

        [HttpPut("api/admin/bookings/{bookingId:int}/attendance")]
        [Authorize(Roles = AdminRoles)]
        [RecordScope(RecordKind.Booking, "bookingId")]
        public Task<IActionResult> SetBooking(int bookingId, [FromBody] AttendanceEnableInput? input) =>
            AttendanceController.Guarded(async () =>
            {
                if (input == null) return BadRequest(ApiResponse.Fail("enabled is required."));
                return AttendanceController.ToResult(await _attendance.SetBookingEnabledAsync(bookingId, input.Enabled, User.GetEmail()));
            });

        /// <summary>The customer's status with every booking and its switch (receptionist too, also when all are off).</summary>
        [ReceptionistAllowed]
        [HttpGet("api/admin/customers/{customerId:int}/attendance")]
        public Task<IActionResult> Bookings(int customerId) =>
            AttendanceController.Guarded(async () =>
            {
                var customer = customerId > 0 ? await _attendance.GetCustomerAsync(customerId) : null;
                return customer == null
                    ? NotFound(ApiResponse.Fail("Customer not found."))
                    : Ok(ApiResponse.Ok(await StatusOfAsync(customer)));
            });

        [ReceptionistAllowed]
        [HttpGet("api/admin/customers/{customerId:int}/attendance/status")]
        public Task<IActionResult> Status(int customerId) =>
            ForCustomer(customerId, async c => AttendanceOutcome.Ok(await StatusOfAsync(c)));

        private async Task<AttendanceStatusDto> StatusOfAsync(AttendanceCustomerRow c) => new()
        {
            Enabled = c.Enabled, CustomerId = c.CustomerId, CustomerName = c.CustomerName,
            Bookings = await _attendance.GetCustomerBookingsAsync(c.CustomerId)
        };

        /// <summary>The customer's daily report (also when attendance is off), same parameters as the customer's own.</summary>
        [ReceptionistAllowed]
        [HttpGet("api/admin/attendance/report")]
        [RecordScope(RecordKind.Customer, "customerId", FromQuery = true)]
        public Task<IActionResult> Report([FromQuery] int customerId, [FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? personId, [FromQuery] int? bookingId = null) =>
            ForCustomer(customerId, c => _attendance.GetReportAsync(c, from, to, personId, bookingId));

        [ReceptionistAllowed]
        [HttpGet("api/admin/customers/{customerId:int}/attendance/shifts")]
        public Task<IActionResult> Shifts(int customerId) =>
            ForCustomer(customerId, async c => AttendanceOutcome.Ok(await _attendance.GetShiftsAsync(c.CustomerId)));

        /// <summary>Holidays of a year; without year all of them.</summary>
        [ReceptionistAllowed]
        [HttpGet("api/admin/customers/{customerId:int}/attendance/holidays")]
        public Task<IActionResult> Holidays(int customerId, [FromQuery] int? year) =>
            ForCustomer(customerId, async c => AttendanceOutcome.Ok(await _attendance.GetHolidaysAsync(c.CustomerId, year)));

        [ReceptionistAllowed]
        [HttpGet("api/admin/customers/{customerId:int}/attendance/employees")]
        public Task<IActionResult> Employees(int customerId, [FromQuery] int? bookingId = null) =>
            ForCustomer(customerId, async c => AttendanceOutcome.Ok(await _attendance.GetEmployeesAsync(c.CustomerId, bookingId)));

        private Task<IActionResult> ForCustomer(int customerId, Func<AttendanceCustomerRow, Task<AttendanceOutcome>> action) =>
            AttendanceController.Guarded(async () =>
            {
                var customer = customerId > 0 ? await _attendance.GetCustomerAsync(customerId) : null;
                if (customer == null) return NotFound(ApiResponse.Fail("Customer not found."));
                if (User.IsReceptionist() && !customer.Enabled)
                    return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail("Attendance is not turned on for this customer."));
                return AttendanceController.ToResult(await action(customer));
            });
    }
}
