using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingCustomerChanges;
using WorkNest.Application.Services.Transfers;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Change the customer of an active booking (BCC_01). Super admin and sales manager apply a change directly; a sales
    /// executive's change waits for the sales manager (like space transfers). Location-bound callers see their locations only.
    /// Modes: Edit (the same booking moves to the other customer) or NewCustomer (handed over on the next billing-period start).
    /// </summary>
    [ApiController]
    [Route("api/booking-customer-changes")]
    [Authorize(Roles = "super_admin,SuperAdmin,sales_manager,SalesManager,sales_executive,SalesExecutive")]
    [SalesManagerAllowed]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class BookingCustomerChangeController : ControllerBase
    {
        private readonly IBookingCustomerChangeService _changes;
        private readonly IDbRepository _db;

        public BookingCustomerChangeController(IBookingCustomerChangeService changes, IDbRepository db)
        {
            _changes = changes;
            _db = db;
        }

        private async Task<TransferCaller> CallerAsync()
        {
            var email = User.GetEmail();
            var row = string.IsNullOrWhiteSpace(email) ? null : await _db.GetUserByEmailAsync(email);
            int? id = row != null && row.TryGetValue("Id", out var v) && v != null ? Convert.ToInt32(v) : null;
            return User.ToTransferCaller(id);
        }

        private IActionResult Answer(CustomerChangeResponse r) => StatusCode(r.StatusCode, r.Body);

        /// <summary>Customers to pick as the new customer (?q=, at least 2 characters).</summary>
        [HttpGet("customers")]
        public async Task<IActionResult> Customers([FromQuery] string? q) =>
            Answer(await _changes.SearchCustomersAsync(await CallerAsync(), q ?? ""));

        /// <summary>What the change would do: invoices, balance and deposit moved, handover date, or why it cannot be done (data.error).</summary>
        [HttpGet("preview")]
        public async Task<IActionResult> Preview([FromQuery] int bookingId, [FromQuery] int newCustomerId, [FromQuery] string? mode) =>
            Answer(await _changes.PreviewAsync(await CallerAsync(), bookingId, newCustomerId, mode));

        /// <summary>Apply now (super admin, sales manager) or send for approval (sales executive).</summary>
        [HttpPost("")]
        public async Task<IActionResult> Submit([FromBody] CustomerChangeSubmitRequest request) =>
            Answer(await _changes.SubmitAsync(await CallerAsync(), request ?? new CustomerChangeSubmitRequest(), User.GetEmail()));

        /// <summary>?status=pending (default) | all; ?bookingId= the changes of one booking.</summary>
        [HttpGet("")]
        public async Task<IActionResult> List([FromQuery] string? status = null, [FromQuery] int? bookingId = null) =>
            Answer(await _changes.ListAsync(await CallerAsync(), !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase), bookingId));

        [HttpGet("{id:int}")]
        public async Task<IActionResult> Get(int id) => Answer(await _changes.GetAsync(await CallerAsync(), id));

        [HttpPost("{id:int}/approve")]
        public async Task<IActionResult> Approve(int id) =>
            Answer(await _changes.ApproveAsync(await CallerAsync(), id, User.GetEmail()));

        [HttpPost("{id:int}/decline")]
        public async Task<IActionResult> Decline(int id, [FromBody] CustomerChangeDecisionRequest? body) =>
            Answer(await _changes.DeclineAsync(await CallerAsync(), id, body?.Note));

        /// <summary>The requester withdraws a request still waiting.</summary>
        [HttpPost("{id:int}/cancel")]
        public async Task<IActionResult> Cancel(int id) => Answer(await _changes.CancelAsync(await CallerAsync(), id));
    }
}
