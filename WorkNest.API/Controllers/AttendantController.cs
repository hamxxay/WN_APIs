using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Attendant;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Interfaces;

using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using Microsoft.AspNetCore.RateLimiting;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive")]
    [ValidateLocationScope]
    // Location-bound staff: access actions only on bookings / customers of their own locations.
    [RecordScope(RecordKind.BookingDetail, "bookingDetailId")]
    [RecordScope(RecordKind.Customer, "customerId")]
    public class AttendantController : ControllerBase
    {
        private readonly IAttendantService _attendants;
        private readonly IHikEnrollmentService _hikEnrollment;
        private readonly IHikAccessSuspensionService _accessSuspension;
        private readonly IConfiguration _configuration;
        private readonly IBookingEmployeeService _employees;
        private readonly IDbRepository _db;

        public AttendantController(IAttendantService attendants, IHikEnrollmentService hikEnrollment,
            IHikAccessSuspensionService accessSuspension, IConfiguration configuration, IBookingEmployeeService employees,
            IDbRepository db)
        {
            _db = db;
            _attendants = attendants;
            _hikEnrollment = hikEnrollment;
            _accessSuspension = accessSuspension;
            _configuration = configuration;
            _employees = employees;
        }

        /// <summary>
        /// Add attendant to a customer (upsert into WN_Persons, link to WN_CustomerAttendants).
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/attendants")]
        public async Task<IActionResult> AddAttendant([FromBody] CreateAttendantRequest request)
        {
            if (request == null || request.CustomerId <= 0)
                return BadRequest(new { message = "Valid CustomerId is required." });
            // Location-bound staff: only customers of their own locations (the id is in the body, not the route).
            if (!await RecordScopeAttribute.AllowsAsync(HttpContext, RecordKind.Customer, request.CustomerId.ToString()))
                return NotFound(new { message = "Customer not found." });
            // Passports keep their own format; anything sent as (or defaulting to) CNIC must be 13 digits.
            if (!string.Equals(request.IdType, "Passport", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(request.IdNumber)
                && !WorkNest.Application.Helpers.Cnic.IsValid(request.IdNumber))
                return BadRequest(new { message = WorkNest.Application.Helpers.Cnic.ErrorMessage });
            var phoneError = WorkNest.Application.Helpers.Phone.Validate(request.Phone);
            if (phoneError != null)
                return BadRequest(new { message = phoneError });

            var result = await _attendants.AddAttendantAsync(request);
            return StatusCode(201, new
            {
                message = "Attendant successfully added/linked to customer.",
                personId = result.PersonId,
                personGuid = result.PersonGuid
            });
        }

        /// <summary>
        /// Update contact details for an existing person.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPut("api/attendants/{personId}")]
        public async Task<IActionResult> UpdateAttendant(int personId, [FromBody] UpdateAttendantRequest request)
        {
            var phoneError = WorkNest.Application.Helpers.Phone.Validate(request?.Phone);
            if (phoneError != null)
                return BadRequest(new { message = phoneError });
            if (!await PersonInScopeAsync(personId))
                return NotFound(new { message = "Attendant not found." });

            await _attendants.UpdateAttendantAsync(personId, request!);
            return Ok(new { message = "Attendant contact details updated." });
        }

        /// <summary>
        /// Get all active attendants for a given customer.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpGet("api/customers/{customerId}/attendants")]
        public async Task<IActionResult> GetCustomerAttendants(int customerId)
        {
            var list = await _attendants.GetCustomerAttendantsAsync(customerId);
            if (IsSalesExecutiveOnly())
            {
                // Customer-added people waiting for the CNIC check stay hidden from sales until they enter the CNIC
                // ("Add User"), so nobody is picked from this list without being checked.
                var pendingOnly = await _employees.GetPendingOnlyPersonIdsAsync(customerId);
                if (pendingOnly.Count > 0)
                    list = list.Where(r => !(r.TryGetValue("PersonId", out var p) && p is not null && pendingOnly.Contains(Convert.ToInt32(p)))).ToList();
            }
            return Ok(list);
        }

        /// <summary>
        /// Get active booked spaces/rooms for a customer.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpGet("api/customers/{customerId}/active-spaces")]
        public async Task<IActionResult> GetCustomerActiveSpaces(int customerId)
        {
            var list = await _attendants.GetCustomerActiveSpacesAsync(customerId);
            return Ok(list);
        }

        /// <summary>
        /// Get attendants currently assigned to a specific booking detail.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpGet("api/bookings/{bookingDetailId}/attendants")]
        public async Task<IActionResult> GetBookingAttendants(int bookingDetailId)
        {
            var list = await _attendants.GetBookingAttendantsAsync(bookingDetailId);
            var owner = await _employees.GetOwnerForRoomAsync(bookingDetailId);
            return Ok(owner == null ? list : WithOwnerFirst(list, owner, bookingDetailId));
        }

        /// <summary>
        /// The room's people with the booking's owner first (isOwner), listed once. Not on the room: a synthetic row from
        /// the customer record (personId 0 until they have a person). Still a plain list, so older apps keep working.
        /// </summary>
        public static List<BookingAttendantDetailDto> WithOwnerFirst(IEnumerable<BookingAttendantDetailDto> list, BookingOwnerDto owner, int bookingDetailId)
        {
            var people = list.ToList();
            var row = owner.PersonId is int id ? people.FirstOrDefault(a => a.PersonId == id) : null;
            if (row != null) people.RemoveAll(a => a.PersonId == row.PersonId);
            else row = new BookingAttendantDetailDto
            {
                BookingDetailId = bookingDetailId, PersonId = owner.PersonId ?? 0, Name = owner.Name, Email = owner.Email,
                IdType = "CNIC", IdNumber = owner.Cnic, Synthetic = true
            };
            row.IsOwner = true;
            row.Fingerprint = owner.Access.Fingerprint;
            row.Face = owner.Access.Face;
            people.Insert(0, row);
            return people;
        }

        /// <summary>The booking owner's fingerprint / face on the booked room's machine (they are put on the room first).</summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/bookings/{bookingDetailId}/owner/enroll/{kind}")]
        public async Task<IActionResult> EnrollOwner(int bookingDetailId, string kind, [FromBody] HikEnrollRequest? request)
        {
            var type = (kind ?? "").Trim().ToLowerInvariant();
            if (type != "fingerprint" && type != "face")
                return BadRequest(new HikEnrollResultDto { Type = type, Ok = false, Error = "Choose fingerprint or face." });
            var (personId, error) = await _employees.EnsureOwnerForRoomAsync(bookingDetailId);
            if (personId is not int id)
                return BadRequest(new HikEnrollResultDto { Type = type, Ok = false, Error = error });
            var result = type == "face"
                ? await _hikEnrollment.EnrollFaceAsync(bookingDetailId, id, request ?? new HikEnrollRequest())
                : await _hikEnrollment.EnrollFingerprintAsync(bookingDetailId, id, request ?? new HikEnrollRequest { FingerNo = 1 });
            return result.Ok ? Ok(result) : BadRequest(result);
        }

        /// <summary>The owner enrolled through an attendant route (their listed row): put them on the room first.</summary>
        private async Task<int> OwnerOnRoomAsync(int bookingDetailId, int personId)
        {
            var owner = await _employees.GetOwnerForRoomAsync(bookingDetailId);
            if (owner == null || (owner.PersonId ?? 0) != personId) return personId;
            var (ensured, _) = await _employees.EnsureOwnerForRoomAsync(bookingDetailId);
            return ensured ?? personId;
        }

        /// <summary>
        /// Check room capacity and estimated surcharge before committing an assignment.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpGet("api/bookings/{bookingDetailId}/capacity-check")]
        public async Task<IActionResult> CheckCapacity(int bookingDetailId, [FromQuery] int? personId = null)
        {
            var check = await _attendants.CheckCapacityBeforeAssignAsync(bookingDetailId, personId);
            // Sales executives fill a room only up to its capacity; over-capacity (billed) seats are for admins.
            if (IsSalesExecutiveOnly()) check.AllowsOverCapacity = false;
            return Ok(check);
        }

        /// <summary>
        /// Assign an existing attendant to a booking detail.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/bookings/{bookingDetailId}/attendants")]
        public async Task<IActionResult> AssignToBooking(int bookingDetailId, [FromBody] AssignBookingAttendantRequest request)
        {
            if (request == null) return BadRequest("Invalid request payload.");
            request.BookingDetailId = bookingDetailId;

            if (IsSalesExecutiveOnly() && await _employees.HasPendingRequestAsync(bookingDetailId, request.PersonId))
                return BadRequest(new { message = "The customer added this person and they still need the CNIC check. Use Add User and enter their CNIC." });

            // The customer must be this booked space's customer and the person one of that customer's people.
            var partyError = await BookingDetailPartyErrorAsync(bookingDetailId, request.CustomerId, request.PersonId);
            if (partyError != null) return BadRequest(new { message = partyError });

            if (IsSalesExecutiveOnly())
            {
                var cap = await _attendants.CheckCapacityBeforeAssignAsync(bookingDetailId, request.PersonId);
                if (cap.WouldExceedCapacity)
                    return BadRequest(new { message = $"{cap.FullText} Only an admin can add more people to this room." });
            }

            // The check above can race with another assignment; the procedure re-checks under a per-room lock.
            var result = await _attendants.AssignAttendantToBookingAsync(request, allowOverCapacity: !IsSalesExecutiveOnly());
            // A person the customer asked for on this booking ("Employees") is now on it: their request is done.
            await _employees.MarkVerifiedIfRequestedAsync(bookingDetailId, request.PersonId, await StaffUserIdAsync());
            return Ok(new
            {
                message = "Attendant successfully assigned to booking.",
                data = result
            });
        }

        /// <summary>
        /// Sales executive / admin at the branch: find the employee the customer added to this booking ("Employees" on the
        /// website / app) by CNIC, mark the request verified and add the person to this space (same assignment as above).
        /// 404 with data.canAddManually when the customer added nobody with this CNIC; 409 when they are already on it.
        /// </summary>
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [HttpPost("api/bookings/{bookingDetailId}/attendants/by-cnic")]
        public async Task<IActionResult> VerifyByCnic(int bookingDetailId, [FromBody] VerifyBookingEmployeeRequest? request)
        {
            try
            {
                var outcome = await _employees.VerifyByCnicAsync(bookingDetailId, request?.IdNumber, await StaffUserIdAsync(),
                    allowOverCapacity: !IsSalesExecutiveOnly());
                return CustomerEmployeeController.ToResult(outcome);
            }
            catch (BookingEmployeesNotInstalledException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    WorkNest.Common.Responses.ApiResponse.Fail(BookingEmployeesNotInstalledException.UserMessage));
            }
        }

        /// <summary>
        /// Sales executive: the room is full, so ask an admin to approve adding this person (over-capacity, billed).
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/bookings/{bookingDetailId}/capacity-requests")]
        public async Task<IActionResult> RequestOverCapacity(int bookingDetailId, [FromBody] CreateCapacityRequestBody body)
        {
            if (body == null || body.PersonId <= 0 || body.CustomerId <= 0)
                return BadRequest(new { message = "Choose the person to add." });
            var partyError = await BookingDetailPartyErrorAsync(bookingDetailId, body.CustomerId, body.PersonId);
            if (partyError != null) return BadRequest(new { message = partyError });
            var cap = await _attendants.CheckCapacityBeforeAssignAsync(bookingDetailId, body.PersonId);
            if (!cap.WouldExceedCapacity)
                return BadRequest(new { message = $"{cap.SpaceName} still has free seats. Add the person directly." });

            var id = await _attendants.RequestOverCapacityAsync(bookingDetailId, body.PersonId, body.CustomerId, User.GetEmail() ?? "");
            return id switch
            {
                -1 => StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Requests aren't set up yet. Run WN_AttendantCapacityRequests.txt and WN_AttendantCapacityRequests_Procedures.txt on the database first." }),
                0 => Ok(new { isSuccessful = true, message = "A request for this person is already waiting for an admin." }),
                _ => Ok(new { isSuccessful = true, id, message = $"{cap.FullText} An admin has been asked to approve adding this person." })
            };
        }

        /// <summary>
        /// Over-capacity requests (default: pending) for the staff member's locations; optionally for one room.
        /// </summary>
        [Authorize]
        [HttpGet("api/capacity-requests")]
        public async Task<IActionResult> GetCapacityRequests([FromQuery] string? status = "Pending", [FromQuery] int? bookingDetailId = null)
        {
            var rows = await _attendants.GetCapacityRequestsAsync(
                string.Equals(status, "all", StringComparison.OrdinalIgnoreCase) ? null : status,
                bookingDetailId,
                User.IsLocationBoundRole() ? User.GetLocationIds() : null);
            return Ok(rows);
        }

        /// <summary>Admin / super admin: approve a request; the person is assigned to the room (over-capacity billed).</summary>
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin")]
        [HttpPost("api/capacity-requests/{requestId:int}/approve")]
        public async Task<IActionResult> ApproveCapacityRequest(int requestId)
        {
            var denied = await CapacityRequestAccessAsync(requestId);
            if (denied != null) return denied;
            try
            {
                await _attendants.ApproveCapacityRequestAsync(requestId, User.GetEmail() ?? "");
                return Ok(new { isSuccessful = true, message = "Approved. The person has been added to the room." });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        /// <summary>Admin / super admin: reject a request (optional note for the sales executive).</summary>
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin")]
        [HttpPost("api/capacity-requests/{requestId:int}/reject")]
        public async Task<IActionResult> RejectCapacityRequest(int requestId, [FromBody] CapacityRequestDecisionBody? body)
        {
            var denied = await CapacityRequestAccessAsync(requestId);
            if (denied != null) return denied;
            return await _attendants.CloseCapacityRequestAsync(requestId, "Rejected", User.GetEmail() ?? "", body?.Note)
                ? Ok(new { isSuccessful = true, message = "Request rejected." })
                : BadRequest(new { message = "This request has already been handled." });
        }

        /// <summary>The sales executive who asked (or an admin) withdraws a pending request.</summary>
        [Authorize]
        [HttpPost("api/capacity-requests/{requestId:int}/cancel")]
        public async Task<IActionResult> CancelCapacityRequest(int requestId)
        {
            var denied = await CapacityRequestAccessAsync(requestId);
            if (denied != null) return denied;
            var req = await _attendants.GetCapacityRequestAsync(requestId);
            var mine = string.Equals(req?["RequestedByEmail"]?.ToString(), User.GetEmail(), StringComparison.OrdinalIgnoreCase);
            if (!mine && !User.IsAdminOrSuperAdmin())
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Only the person who asked, or an admin, can withdraw this request." });
            return await _attendants.CloseCapacityRequestAsync(requestId, "Cancelled", User.GetEmail() ?? "", null)
                ? Ok(new { isSuccessful = true, message = "Request withdrawn." })
                : BadRequest(new { message = "This request has already been handled." });
        }

        /// <summary>404 if the request doesn't exist; 403 if it's for a room at another location.</summary>
        private async Task<IActionResult?> CapacityRequestAccessAsync(int requestId)
        {
            var req = await _attendants.GetCapacityRequestAsync(requestId);
            if (req == null) return NotFound(new { message = "Request not found." });
            if (User.IsLocationBoundRole())
            {
                var loc = req.TryGetValue("LocationId", out var l) && l != null ? Convert.ToInt32(l) : (int?)null;
                if (loc is not int id || !User.GetLocationIds().Contains(id))
                    return StatusCode(StatusCodes.Status403Forbidden, new { message = "This request is for a room at another location." });
            }
            return null;
        }

        /// <summary>
        /// Soft remove an attendant from a booking detail (sets AssignedTo date and revokes access status) and cancel
        /// their door access: blocked on the room machine + every Entrance machine (queued for offline machines).
        /// Same flow as a customer removing an employee from their booking.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpDelete("api/bookings/{bookingDetailId}/attendants/{personId}")]
        public async Task<IActionResult> SoftRemoveFromBooking(int bookingDetailId, int personId)
        {
            var machines = await _attendants.RemoveAttendantAndRevokeAccessAsync(bookingDetailId, personId);
            return Ok(new { message = "Attendant soft-removed from booking assignment and access revoked.", machines });
        }

        /// <summary>
        /// Toggle access status (single attendant or batch for entire customer/booking).
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPatch("api/access-status")]
        public async Task<IActionResult> ToggleAccessStatus([FromBody] ToggleAccessStatusRequest request)
        {
            if (request == null || request.BookingDetailId <= 0 || request.CustomerId <= 0)
                return BadRequest("BookingDetailId and CustomerId are required.");
            // Batch Space Access (no person = everyone on the booked space) is not for the receptionist.
            if (User.IsReceptionist() && !request.PersonId.HasValue)
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Switching access for the whole space is not available to the Receptionist." });
            // Location-bound staff: only booked spaces of their own locations (the id is in the body, not the route).
            if (!await RecordScopeAttribute.AllowsAsync(HttpContext, RecordKind.BookingDetail, request.BookingDetailId.ToString()))
                return NotFound(new { message = "Booking not found." });
            // The person / customer must already be on this booked space: otherwise the procedure would insert a new
            // (enabled) access row for someone who was never assigned here.
            if (request.PersonId.HasValue)
            {
                // Enabling needs a current assignment; disabling may also close an ended one.
                if (!await _db.HasBookingAttendantAsync(request.BookingDetailId, request.CustomerId, request.PersonId, activeOnly: request.IsEnabled))
                    return BadRequest(new { message = "This person is not assigned to this booked space for this customer." });
            }
            else if (!await _db.IsCustomerOfBookingDetailAsync(request.BookingDetailId, request.CustomerId))
                return BadRequest(new { message = "This customer is not the customer of this booked space." });

            int rows = await _attendants.ToggleAccessStatusAsync(request);

            // Apply the tick on the machines: block (untick) / unblock (tick) on the room + Entrance machines.
            var machines = await _hikEnrollment.SetAccessEnabledAsync(request.BookingDetailId, request.PersonId, request.IsEnabled);

            return Ok(new
            {
                message = request.PersonId.HasValue 
                    ? $"Access status toggled to {(request.IsEnabled ? "Enabled" : "Disabled")} for attendant." 
                    : $"Batch access status toggled to {(request.IsEnabled ? "Enabled" : "Disabled")} for {rows} attendants.",
                rowsUpdated = rows,
                machines
            });
        }

        /// <summary>
        /// The booked room's capture machine (online or not) before an enrolment: the staff app disables fingerprint /
        /// face / card with the reason while the room machine is offline or missing.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpGet("api/bookings/{bookingDetailId}/room-machine")]
        public async Task<IActionResult> GetRoomMachine(int bookingDetailId)
        {
            var status = await _hikEnrollment.GetRoomMachineAsync(bookingDetailId);
            return Ok(status);
        }

        /// <summary>
        /// Enroll a fingerprint for a booking attendant. The terminal prompts for the finger,
        /// then the template is copied to the other selected machines.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/bookings/{bookingDetailId}/attendants/{personId}/hik/fingerprint")]
        public async Task<IActionResult> EnrollFingerprint(int bookingDetailId, int personId, [FromBody] HikEnrollRequest request)
        {
            var result = await _hikEnrollment.EnrollFingerprintAsync(bookingDetailId, await OwnerOnRoomAsync(bookingDetailId, personId), request);
            return result.Ok ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Enroll an RFID card for a booking attendant. The terminal waits for the card to be tapped,
        /// then the card is attached on the other selected machines.
        /// </summary>
        [Authorize]
        [HttpPost("api/bookings/{bookingDetailId}/attendants/{personId}/hik/card")]
        public async Task<IActionResult> EnrollCard(int bookingDetailId, int personId, [FromBody] HikEnrollRequest request)
        {
            var result = await _hikEnrollment.EnrollCardAsync(bookingDetailId, await OwnerOnRoomAsync(bookingDetailId, personId), request);
            return result.Ok ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Enroll a face for a booking attendant. The terminal opens its face-capture screen,
        /// then the photo is uploaded to the other selected machines.
        /// </summary>
        [Authorize]
        [ReceptionistAllowed]
        [HttpPost("api/bookings/{bookingDetailId}/attendants/{personId}/hik/face")]
        public async Task<IActionResult> EnrollFace(int bookingDetailId, int personId, [FromBody] HikEnrollRequest request)
        {
            var result = await _hikEnrollment.EnrollFaceAsync(bookingDetailId, await OwnerOnRoomAsync(bookingDetailId, personId), request);
            return result.Ok ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Challan-based access suspension for the booking behind a booked space (overdue unpaid challan).
        /// </summary>
        [ReceptionistAllowed]
        [HttpGet("api/bookings/{bookingDetailId}/access-suspension")]
        public async Task<IActionResult> GetAccessSuspension(int bookingDetailId)
        {
            var result = await _accessSuspension.GetAccessSuspensionAsync(bookingDetailId);
            return Ok(result);
        }

        /// <summary>
        /// Challans (invoices) of the booking behind a booked space, with paid / overdue status.
        /// </summary>
        [HttpGet("api/bookings/{bookingDetailId}/challans")]
        public async Task<IActionResult> GetBookingChallans(int bookingDetailId)
        {
            var result = await _accessSuspension.GetBookingChallansAsync(bookingDetailId);
            return Ok(result);
        }

        /// <summary>
        /// Dashboard "Door access" card: machines online / offline, operations queued for offline machines,
        /// and running bookings that are suspended or on temporary access (location-scoped for admins / sales executives).
        /// </summary>
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [HttpGet("api/access-suspensions/overview")]
        public async Task<IActionResult> GetAccessOverview()
        {
            // Admins / sales executives see suspended bookings of their own locations; super admins see all.
            var result = await _accessSuspension.GetAccessOverviewAsync(User.IsLocationBoundRole() ? User.GetLocationIds() : null);
            return Ok(result);
        }

        /// <summary>
        /// Extend door access manually until a date while the challan is unpaid (sales executive / admin / super admin).
        /// </summary>
        [Authorize(Roles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive")]
        [HttpPost("api/bookings/{bookingDetailId}/access-suspension/extend")]
        public async Task<IActionResult> ExtendAccess(int bookingDetailId, [FromBody] HikAccessExtendRequest request)
        {
            var email = User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value;
            var result = await _accessSuspension.ExtendAccessAsync(bookingDetailId, request, email);
            return result.Error == null ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Access-status export (Hikvision fingerprint / access control integration).
        /// Allowed for: a staff JWT (the admin Attendants page — the only current caller), or a machine caller
        /// sending X-Hikvision-Api-Key, which is accepted ONLY when "Hikvision:ApiKey" is configured and non-empty
        /// (there is no built-in default key) and is compared in constant time. Customers and anonymous callers get 401/403.
        /// </summary>
        [DisableRateLimiting] // machine-to-machine caller: never throttle
        [AllowAnonymous] // the class-level role check is done below so the configured API key can be used without a JWT
        [HttpGet("api/access-status/export")]
        public async Task<IActionResult> ExportAccessStatus()
        {
            // The Hikvision machine caller keeps the full export.
            if (HasValidHikvisionApiKey())
                return Ok(await _attendants.GetAccessStatusExportAsync());

            if (User.IsStaff())
            {
                var data = await _attendants.GetAccessStatusExportAsync();
                // Location-bound staff (admin / sales executive): only the booked spaces of their own locations.
                if (User.IsLocationBoundRole())
                {
                    var mine = await _db.GetBookingDetailIdsInLocationsAsync(User.GetLocationIds());
                    data = data.Where(r => mine.Contains(r.BookingDetailId)).ToList();
                }
                return Ok(data);
            }

            if (User.Identity?.IsAuthenticated == true)
                return Forbid();

            return Unauthorized(new { message = "Staff sign-in or a valid X-Hikvision-Api-Key header is required." });
        }

        private bool HasValidHikvisionApiKey()
        {
            var configuredKey = _configuration["Hikvision:ApiKey"];
            // No key configured: the export needs a staff sign-in (there used to be a built-in fallback key, public in the repo).
            if (string.IsNullOrWhiteSpace(configuredKey)) return false;
            if (!Request.Headers.TryGetValue("X-Hikvision-Api-Key", out var apiKeyHeader)) return false;
            var supplied = apiKeyHeader.ToString();
            if (string.IsNullOrEmpty(supplied)) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configuredKey), Encoding.UTF8.GetBytes(supplied));
        }

        /// <summary>
        /// Location-bound staff may edit a person only when they are on a booking at one of their locations; a person on
        /// no booking yet is reachable through a customer they are linked to (same rule as the customer record).
        /// Everyone else: always.
        /// </summary>
        private async Task<bool> PersonInScopeAsync(int personId)
        {
            if (!User.IsLocationBoundRole()) return true;
            var (exists, bookingLocations, customers) = await _db.GetPersonScopeAsync(personId);
            if (!exists) return false;
            var mine = User.GetLocationIds();
            if (bookingLocations.Count > 0) return bookingLocations.Any(mine.Contains);
            foreach (var customerId in customers)
                if (await RecordScopeAttribute.AllowsAsync(HttpContext, RecordKind.Customer, customerId.ToString()))
                    return true;
            return false;
        }

        /// <summary>The body's customer must be the booked space's customer and the person one of that customer's people.</summary>
        private async Task<string?> BookingDetailPartyErrorAsync(int bookingDetailId, int customerId, int personId)
        {
            if (customerId <= 0 || personId <= 0) return "Choose the customer and the person.";
            if (!await _db.IsCustomerOfBookingDetailAsync(bookingDetailId, customerId))
                return "This customer is not the customer of this booked space.";
            if (!await _db.IsActiveCustomerAttendantAsync(customerId, personId))
                return "This person is not one of this customer's people.";
            return null;
        }

        /// <summary>The signed-in staff member's WN_Users.Id (null if they can't be matched).</summary>
        private Task<int?> StaffUserIdAsync() =>
            _employees.ResolveUserIdAsync(User.GetEmail(), User.FindFirst(ClaimTypes.NameIdentifier)?.Value);

        /// <summary>Sales executive without an admin role: may not assign people beyond a room's capacity.</summary>
        private bool IsSalesExecutiveOnly() =>
            (User.IsInRole("sales_executive") || User.IsInRole("SalesExecutive")) && !User.IsAdminOrSuperAdmin();
    }
}
