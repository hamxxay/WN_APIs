using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingEnds;
using WorkNest.Common.Responses;

using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using Microsoft.AspNetCore.RateLimiting;

namespace WorkNest.API.Controllers
{
    public class SendChallanEmailRequest
    {
        public string? PdfBase64 { get; set; }
    }
    [ApiController]
    [Authorize]
    [ValidateLocationScope]
    [RecordScope(RecordKind.Booking, "id", "bookingId", "publicId")] // location-bound staff: only records of their locations
    public class BookingController : ControllerBase
    {
        private readonly IBookingService _bookings;
        private readonly IDbRepository _db;
        private readonly IPdfService _pdf;
        private readonly IBookingRoomsRepository? _rooms;   // several-room bookings: extend is refused (WN_Bookings_Extend is not known to check the other rooms); list rows show the rooms
        public BookingController(IBookingService bookings, IDbRepository db, IPdfService pdf, IBookingRoomsRepository? rooms = null)
        {
            _bookings = bookings;
            _db = db;
            _pdf = pdf;
            _rooms = rooms;
        }

        // Staff = admin / super admin / sales executive / receptionist; customers (role "general") are not staff.
        private const string StaffRoles = "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive";

        /// <summary>Signed-in user's email from the JWT only (the x-user-email header is no longer trusted).</summary>
        private string? ResolveUserEmail() => User.GetEmail();

        /// <summary>End booking data (the "Ending on" badge, scheduledEndDate on list rows); null when not registered (tests).</summary>
        private IBookingEndRepository? BookingEnds => HttpContext?.RequestServices?.GetService<IBookingEndRepository>();

        [HttpGet("api/booking/available-spaces")]
        [AllowAnonymous]
        public async Task<IActionResult> AvailableSpaces(
            [FromQuery] int spaceTypeId,
            [FromQuery] DateTime startOn,
            [FromQuery] DateTime endOn,
            [FromQuery] int? capacity,
            [FromQuery] string? shiftType = "24_7") =>
            spaceTypeId <= 0 || startOn == default || endOn <= startOn
                ? BadRequest(ApiResponse.Fail("Choose a space type and a start date before the end date."))
                : Ok(await _bookings.GetAvailableSpacesForBookingAsync(spaceTypeId, startOn, endOn, capacity, shiftType));

        [HttpGet("api/booking/available-spaces-reassignment")]
        [Authorize(Roles = StaffRoles)] // used by the admin reassign dialog only
        public async Task<IActionResult> AvailableForReassignment(
            [FromQuery] int spaceTypeId,
            [FromQuery] DateTime startOn,
            [FromQuery] DateTime endOn,
            [FromQuery] int excludeBookingId,
            [FromQuery] string? shiftType = "24_7") =>
            Ok(await _bookings.GetAvailableSpacesForReassignmentAsync(spaceTypeId, startOn, endOn, excludeBookingId, shiftType));

        // locationId: only that location's spaces (the customer app's card); none = every location, as before.
        [HttpGet("api/booking/smart/available")]
        [AllowAnonymous]
        public async Task<IActionResult> SmartAvailable(
            [FromQuery] string categoryCode,
            [FromQuery] DateTime startOn,
            [FromQuery] DateTime endOn,
            [FromQuery] int? capacity,
            [FromQuery] string? shiftType = "24_7",
            [FromQuery] int? locationId = null) =>
            Ok(await _bookings.GetSmartAvailableSpacesAsync(categoryCode, startOn, endOn, capacity, shiftType, locationId is > 0 ? locationId : null));

        /// <summary>Choices of the Bookings list Status filter (dbo.WN_BookingStatuses), [{ value, label }].</summary>
        [HttpGet("api/booking/statuses")]
        [Authorize(Roles = StaffRoles)]
        public Task<IActionResult> ListStatuses([FromServices] IListFilterService lists) =>
            ListFilterResults.StatusOptionsAsync(lists, ListFilterRules.Bookings);

        [HttpGet("api/booking/my")]
        public async Task<IActionResult> MyBookings()
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            return Ok(await _bookings.GetMyBookingsAsync(email));
        }

        /// <summary>
        /// Latest bookings. Location-bound staff: only bookings whose space is in their locations (SEC_LOC_02
        /// dbo.WN_Bookings_GetRecentScoped; 503 "Run SEC_LOC_02 on the database." until it has run).
        /// </summary>
        [HttpGet("api/booking/recent")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive")]
        public async Task<IActionResult> Recent([FromQuery] int top = 10)
        {
            try
            {
                var rows = await _db.GetRecentBookingsScopedAsync(top, LocationScopeLists.Csv(User.ScopedLocationIds(null)));
                return Ok(rows.Cast<object>());
            }
            catch (LocationScopeUpdateMissingException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail(ex.Message));
            }
        }

        [HttpGet("api/booking/calendar")]
        [AllowAnonymous]
        public async Task<IActionResult> Calendar(
            [FromQuery] string spaceId,
            [FromQuery] int year,
            [FromQuery] int month)
        {
            if (int.TryParse(spaceId, out var intId))
                return Ok(await _bookings.GetBookingCalendarAsync(intId, year, month, User.IsStaff()));

            if (Guid.TryParse(spaceId, out var guid))
            {
                var (rows, _) = await _db.GetSpacesAsync(1, 10000, null);
                var match = rows.FirstOrDefault(r => (r.TryGetValue("IdGUID", out var idg) && idg?.ToString() == guid.ToString()) || (r.TryGetValue("PublicId", out var g) && g?.ToString() == guid.ToString()));
                if (match is null) return NotFound(new { isSuccessful = false, message = "Space not found" });
                intId = match.TryGetValue("Id", out var rid) ? Convert.ToInt32(rid) : 0;
                return Ok(await _bookings.GetBookingCalendarAsync(intId, year, month, User.IsStaff()));
            }

            return BadRequest(new { isSuccessful = false, message = "Invalid spaceId" });
        }

        // status (a WN_BookingStatuses id from api/booking/statuses), from / to (start date, business dates, both
        // included): only then the LST_01 procedure is used; without them the list is read exactly as before.
        [HttpGet("api/booking")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> List(
            [FromServices] IListFilterService lists,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 10,
            [FromQuery] string? search = null,
            [FromQuery] int? locationId = null,
            [FromQuery] string? status = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null,
            [FromQuery] bool amounts = false)   // the bookings screen and its Excel export ask for the Amount column; the pickers (1000 rows) don't
        {
            var filter = new ListFilter { Status = status, From = from, To = to };
            if (filter.HasStatusOrDates)
                return await ListFilterResults.RunAsync(async () =>
                {
                    var (rows, count) = await MultiLocationList.FetchAsync(User.ScopedLocations(locationId), page, limit,
                        (p, l, loc) => lists.GetBookingsAsync(p, l, search, loc, filter));
                    await ScheduledEndDates.PutAsync(BookingEnds, rows);
                    await BookingRoomsDisplay.PutAsync(_rooms, rows);   // several-room bookings (stage 6)
                    if (amounts) await _bookings.PutInitialPayableAsync(rows);
                    return Ok(new PaginatedResponse<object> { Data = rows, Total = count });
                });

            var (items, total) = await MultiLocationList.FetchAsync(User.ScopedLocations(locationId), page, limit,
                (p, l, loc) => _bookings.GetBookingsAsync(p, l, search, loc));
            await ScheduledEndDates.PutAsync(BookingEnds, items);
            if (amounts) await _bookings.PutInitialPayableAsync(items);
            return Ok(new PaginatedResponse<object> { Data = items, Total = total });
        }

        [HttpGet("api/booking/{publicId:guid}")]
        public async Task<IActionResult> Get(Guid publicId)
        {
            bool isAdmin = User.IsStaff();
            var email = isAdmin ? null : ResolveUserEmail();
            if (!isAdmin && string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var result = await _bookings.GetBookingByIdAsync(publicId, email);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        [HttpGet("api/booking/{id:int}")]
        public async Task<IActionResult> GetDetails(int id)
        {
            bool isAdmin = User.IsStaff();
            var email = isAdmin ? null : ResolveUserEmail();
            if (!isAdmin && string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var result = await _bookings.GetBookingDetailsAsync(id.ToString(), email);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        /// <summary>One booking in the same shape as a row of GET api/booking (used to open the first-invoice window).</summary>
        [HttpGet("api/booking/{id:int}/row")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive,receptionist,Receptionist")]
        public async Task<IActionResult> GetListRow(int id, [FromServices] IDbRepository db)
        {
            var row = await db.GetBookingSummaryRowDbAsync(id);
            if (row != null)
            {
                await ScheduledEndDates.PutAsync(BookingEnds, new object[] { row });
                await BookingRoomsDisplay.PutAsync(_rooms, new object[] { row });   // several-room bookings (stage 6)
            }
            return row == null ? NotFound(ApiResponse.Fail($"Booking #{id} not found.")) : Ok(ApiResponse.Ok(row));
        }

        // Staff see every booking; a customer only their own (it used to call GetChallan(id, null), so ownership was never checked).
        [HttpGet("api/booking/{id:int}/billing-summary")]
        public async Task<IActionResult> GetBillingSummary(int id)
        {
            if (!await CanSeeBookingAsync(id))
                return NotFound(ApiResponse.Fail("Booking not found."));
            return await GetChallan(id);
        }

        [HttpGet("api/booking/{id:int}/challan")]
        public async Task<IActionResult> GetChallan(int id)
        {
            bool isAdmin = User.IsStaff();
            var email = isAdmin ? null : ResolveUserEmail();
            if (!isAdmin && string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var result = await _bookings.GetChallanAsync(id);
            if (!result.IsSuccessful) return NotFound(result);
            
            if (email != null)
            {
                var dto = result.Data as WorkNest.Application.DTOs.Booking.ChallanResponseDto;
                if (dto == null || !string.Equals(dto.CustomerEmail, email, StringComparison.OrdinalIgnoreCase))
                {
                    return Forbid();
                }
            }
            if (result.Data is WorkNest.Application.DTOs.Booking.ChallanResponseDto challan)
                challan.PaymentInstructions = await PaymentInstructionsAsync(id);
            return Ok(result);
        }

        /// <summary>The booking location's payment instructions (CMS invoice content); null when they cannot be read.</summary>
        private async Task<WorkNest.Application.DTOs.Booking.ChallanPaymentInstructionsDto?> PaymentInstructionsAsync(int bookingId)
        {
            try
            {
                var services = HttpContext?.RequestServices;
                var resolver = services?.GetService(typeof(WorkNest.Application.InvoiceContent.IInvoiceContentResolver)) as WorkNest.Application.InvoiceContent.IInvoiceContentResolver;
                var scope = services?.GetService(typeof(IRecordScopeRepository)) as IRecordScopeRepository;
                if (resolver == null || scope == null) return null;
                var locations = await scope.GetLocationIdsAsync(RecordKind.Booking, bookingId.ToString());
                int? locationId = locations?.FirstOrDefault(l => l > 0);
                if (locationId is not > 0) return null;
                var content = await resolver.ResolveForLocationAsync(locationId);
                var f = content.Fields;
                static string? T(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
                return new WorkNest.Application.DTOs.Booking.ChallanPaymentInstructionsDto
                {
                    OneBillEnabled = content.OneBillEnabled,
                    OneBillLine = content.OneBillEnabled ? T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.OneBillWithoutNumber)) : null,
                    BankIntro = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.BankIntro)),
                    BankName = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.BankName)),
                    AccountTitle = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.AccountTitle)),
                    AccountNumber = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.AccountNumber)),
                    Iban = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.Iban)),
                    BankBranch = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.BankBranch)),
                    BranchCode = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.BranchCode)),
                    SwiftCode = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.SwiftCode)),
                    BankAddress = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.BankAddress)),
                    ReceiptLeadIn = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.ReceiptLeadIn)),
                    ReceiptContact = T(f.Get(WorkNest.Application.InvoiceContent.InvoiceContentKeys.ReceiptContact)),
                };
            }
            catch (Exception) { return null; }
        }

        [HttpPost("api/booking/create-admin")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive")]
        public async Task<IActionResult> AdminCreate([FromBody] AdminBookingRequest request)
        {
            if (request == null)
                return BadRequest(new { isSuccessful = false, message = "Booking request payload is required." });

            if ((request.SpaceId ?? 0) == 0 && string.IsNullOrWhiteSpace(request.SpaceIdGuid))
                return BadRequest(new { isSuccessful = false, message = "SpaceId or SpaceIdGuid is required." });

            if ((request.UserId ?? 0) == 0 && string.IsNullOrWhiteSpace(request.UserIdGuid) && string.IsNullOrWhiteSpace(request.CustomerEmail))
                return BadRequest(new { isSuccessful = false, message = "UserId, UserIdGuid, or CustomerEmail is required." });

            var actor = ResolveUserEmail();
            var result = await _bookings.CreateAdminBookingAsync(request, actor, User.IsLocationBoundRole() ? User.GetLocationIds() : null,
                mayBackdate: User.IsSuperAdmin() || User.IsInRole("super_admin") || User.IsInRole("SuperAdmin"));
            if (!result.IsSuccessful)
                return BadRequest(result);

            return StatusCode(201, result);
        }

        [HttpPost("api/booking")]
        public async Task<IActionResult> Create([FromBody] BookingRequest request)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            
            var result = await _bookings.CreateBookingAsync(request, email);
            if (!result.IsSuccessful && result.Message == "CustomerProfileRequired")
            {
                return BadRequest(result);
            }
            return StatusCode(201, result);
        }

        [HttpPost("api/booking/smart")]
        public async Task<IActionResult> Smart([FromBody] SmartBookingRequest request)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            
            var result = await _bookings.CreateSmartBookingAsync(request, email);
            if (!result.IsSuccessful && result.Message == "CustomerProfileRequired")
            {
                return BadRequest(result);
            }
            // The same booking sent again (e.g. after a time-out): the booking made a moment ago, nothing new created.
            if (result.IsSuccessful && result.Data is IDictionary<string, object?> made && SmartBookingRules.IsDuplicate(made))
                return Ok(result);
            return StatusCode(201, result);
        }

        [HttpPut("api/booking/{id:int}")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> Update(int id, [FromBody] BookingUpdateRequest request)
        {
            var result = await _bookings.UpdateBookingAsync(id, request, null);
            return result.IsSuccessful ? Ok(result) : BadRequest(result);   // e.g. a deposit outside 0-3 months
        }

        [HttpPut("api/booking/{publicId:guid}")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> UpdateByGuid(Guid publicId, [FromBody] BookingUpdateRequest request)
        {
            var booking = await _db.GetBookingByPublicIdAsync(publicId, null);
            if (booking is null) return NotFound(new { isSuccessful = false, message = "Booking not found" });
            var id = booking.TryGetValue("Id", out var bid) ? Convert.ToInt32(bid) : 0;
            var result = await _bookings.UpdateBookingAsync(id, request, null);
            return result.IsSuccessful ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Extends the booking's contract end date. The extra period is billed by the normal recurring-invoice
        /// automation (it bills cycle by cycle until the booking's end date). Logged in WN_BookingExtensionLog.
        /// </summary>
        [HttpPost("api/booking/{id:int}/extend")]
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        public async Task<IActionResult> Extend(int id, [FromBody] BookingExtendRequest request)
        {
            if (id <= 0 || request == null) return BadRequest(ApiResponse.Fail("Booking is required."));
            if (!DateTime.TryParse(request.NewEndDate, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var newEnd))
                return BadRequest(ApiResponse.Fail("Choose a valid new end date."));
            var remarks = string.IsNullOrWhiteSpace(request.Remarks) ? null : request.Remarks.Trim();
            if (remarks == null || remarks.Length < 3) return BadRequest(ApiResponse.Fail("Enter a reason for the extension."));
            if (remarks.Length > 500) remarks = remarks[..500];
            if (_rooms != null && await _rooms.IsMultiRoomAsync(id)) return BadRequest(ApiResponse.Fail(MultiRoomBooking.ExtendMessage));

            var user = User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? User.Identity?.Name ?? "unknown";
            var (ok, error) = await _db.ExtendBookingDbAsync(id, newEnd.Date, user, remarks);
            if (!ok) return BadRequest(ApiResponse.Fail(error ?? "Could not extend the booking."));
            return Ok(ApiResponse.Ok(new { bookingId = id, newEndDate = newEnd.Date }, "Booking extended. The extra period will be billed by the recurring invoices as usual."));
        }

        [HttpPatch("api/booking/{id:int}/cancel")]
        public async Task<IActionResult> Cancel(int id, [FromBody] CancelBookingRequest? request)
        {
            // WN_Bookings_Cancel checks that the booking belongs to this (JWT) email.
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var refused = await RefuseCustomerCancelAsync(id, email);
            if (refused is not null) return refused;
            var result = await _bookings.CancelBookingAsync(id, email, request?.CancelReason);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        [HttpPatch("api/booking/{publicId:guid}/cancel")]
        public async Task<IActionResult> CancelByGuid(Guid publicId, [FromBody] CancelBookingRequest? request)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var booking = await _db.GetBookingByPublicIdAsync(publicId, email);
            if (booking is null) return NotFound(new { isSuccessful = false, message = "Booking not found" });
            // WN_Bookings_GetByPublicId returns WN_vw_BookingSummary, whose id column is BookingId (there is no "Id").
            var id = booking.TryGetValue("Id", out var bid) && bid is not null ? Convert.ToInt32(bid)
                   : booking.TryGetValue("BookingId", out var vbid) && vbid is not null ? Convert.ToInt32(vbid) : 0;
            var refused = await RefuseCustomerCancelAsync(id, email);
            if (refused is not null) return refused;
            var result = await _bookings.CancelBookingAsync(id, email, request?.CancelReason);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        [HttpPatch("api/booking/{id:int}/status")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> UpdateStatus(int id, [FromBody] BookingStatusUpdateRequest request)
        {
            // 400 for an id that is not in dbo.WN_BookingStatuses (BookingService checks it against the table).
            var result = await _bookings.UpdateBookingStatusAsync(id, request.StatusId, null);
            return result.IsSuccessful ? Ok(result) : BadRequest(result);
        }

        [HttpPatch("api/booking/{publicId:guid}/status")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> UpdateStatusByGuid(Guid publicId, [FromBody] BookingStatusUpdateRequest request)
        {
            var booking = await _db.GetBookingByPublicIdAsync(publicId, null);
            if (booking is null) return NotFound(new { isSuccessful = false, message = "Booking not found" });
            var id = booking.TryGetValue("Id", out var bid) ? Convert.ToInt32(bid) : 0;
            var result = await _bookings.UpdateBookingStatusAsync(id, request.StatusId, null);
            return result.IsSuccessful ? Ok(result) : BadRequest(result);
        }

        
        [EnableRateLimiting("pdf")]
        [HttpGet("api/booking/{id:int}/challan-pdf")]
        public async Task<IActionResult> GetChallanPdf(int id)
        {
            if (!await CanSeeBookingAsync(id))
                return NotFound(new { isSuccessful = false, message = "Challan details not found." });
            var challanResult = await _bookings.GetChallanAsync(id);
            if (!challanResult.IsSuccessful || challanResult.Data is null)
                return NotFound(new { isSuccessful = false, message = "Challan details not found." });

            var dto = (ChallanResponseDto)challanResult.Data;
            var pdfBytes = _pdf.GenerateBookingConfirmationPdf(dto);
            var filename = $"Challan-{dto.ChallanNumber ?? id.ToString()}.pdf";
            return File(pdfBytes, "application/pdf", filename);
        }

        // Staff: any booking, optionally with their own PDF. A customer: only their own booking (404 otherwise, as for a missing
        // one); the body is ignored, so the PDF is built here and goes to the booking's registered e-mail only.
        [EnableRateLimiting("pdf")]
        [HttpPost("api/booking/{id:int}/send-challan-email")]
        public async Task<IActionResult> SendChallanEmail(int id, [FromBody] SendChallanEmailRequest? request)
        {
            byte[]? pdfBytes = null;
            if (!User.IsStaff())
            {
                var email = ResolveUserEmail();
                var challan = string.IsNullOrWhiteSpace(email) ? null : await _bookings.GetChallanAsync(id);
                if (challan is not { IsSuccessful: true } || challan.Data is not ChallanResponseDto own
                    || !string.Equals(own.CustomerEmail, email, StringComparison.OrdinalIgnoreCase))
                    return NotFound(ApiResponse.Fail("Booking not found."));
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(request?.PdfBase64))
                {
                    try { pdfBytes = Convert.FromBase64String(request.PdfBase64); }
                    catch { return BadRequest(new { isSuccessful = false, message = "Invalid base64 PDF data." }); }
                }
                if (await _bookings.GetChallanAsync(id) is not { IsSuccessful: true })
                    return NotFound(ApiResponse.Fail("Booking not found."));
            }
            // The booking exists here, so a failure is the sending itself (e.g. Email Sending switched off): say so, not "not found".
            var result = await _bookings.SendChallanEmailAsync(id, pdfBytes, customerRequested: !User.IsStaff());
            if (!result.IsSuccessful) return BadRequest(result);
            return Ok(result);
        }

        [HttpPatch("api/booking/{id:int}/reassign")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> Reassign(int id, [FromBody] ReassignBookingRequest request)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var result = await _bookings.ReassignBookingAsync(id, request, email);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        [HttpPatch("api/booking/{publicId:guid}/reassign")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> ReassignByGuid(Guid publicId, [FromBody] ReassignBookingRequest request)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(new { isSuccessful = false, message = "User identity required" });
            var booking = await _db.GetBookingByPublicIdAsync(publicId, null);
            if (booking is null) return NotFound(new { isSuccessful = false, message = "Booking not found" });
            var id = booking.TryGetValue("Id", out var bid) ? Convert.ToInt32(bid) : 0;
            var result = await _bookings.ReassignBookingAsync(id, request, email);
            if (!result.IsSuccessful) return NotFound(result);
            return Ok(result);
        }

        /// <summary>
        /// A customer may cancel their own booking only while it is Pending and nothing has been paid on it (a paid
        /// WN_Payments row, or an invoice with PaidTotal > 0); WN_Bookings_Cancel itself only checks the owner's email.
        /// Null = go ahead. Staff are not affected (they cancel with PATCH booking/{id}/status, status 86).
        /// </summary>
        private async Task<IActionResult?> RefuseCustomerCancelAsync(int bookingId, string email)
        {
            if (User.IsStaff()) return null;
            var check = await _db.GetBookingCancelCheckDbAsync(bookingId, email);
            if (check is null)
                return NotFound(ApiResponse.Fail("Booking not found."));
            if (check.Value.HasPayment)
                return BadRequest(ApiResponse.Fail("This booking has a payment recorded and can't be cancelled from the app. Please contact WorkNest."));
            if (check.Value.StatusId != 1 && check.Value.StatusId != (int)WorkNest.Domain.Enums.BookingStatus.Pending) // 1 = older "pending" value
                return BadRequest(ApiResponse.Fail("Only bookings that are still pending payment can be cancelled from the app. Please contact WorkNest."));
            return null;
        }

        /// <summary>Staff see every booking; a customer only their own (these were anonymous before).</summary>
        private async Task<bool> CanSeeBookingAsync(int bookingId)
        {
            if (User.IsStaff()) return true;
            var email = User.GetEmail();
            if (string.IsNullOrWhiteSpace(email)) return false;
            var db = HttpContext.RequestServices.GetRequiredService<IDbRepository>();
            return await db.IsBookingOwnedByDbAsync(bookingId, email);
        }
}

}