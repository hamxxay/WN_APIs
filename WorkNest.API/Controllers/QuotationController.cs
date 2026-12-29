using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

using WorkNest.API.Extensions;
using WorkNest.API.Filters;
using WorkNest.Common.Constants;

namespace WorkNest.API.Controllers
{
    [ApiController]
    [Authorize]
    [ValidateLocationScope]
    [RecordScope(RecordKind.Quotation, "id")] // location-bound staff: only quotations of their locations
    public class QuotationController : ControllerBase
    {
        private readonly IQuotationService _quotations;
        private readonly IPdfService _pdf;
        private readonly IDbRepository _db;

        public QuotationController(IQuotationService quotations, IPdfService pdf, IDbRepository db)
        {
            _quotations = quotations;
            _pdf = pdf;
            _db = db;
        }

        // Staff = admin / super admin / sales executive / receptionist; customers (role "general") are not staff.
        private const string StaffRoles = "admin,Admin,super_admin,SuperAdmin,receptionist,Receptionist,sales_executive,SalesExecutive";

        /// <summary>A sales executive: the only role whose send of a discounted quotation waits for the sales manager (QAPR_01).</summary>
        private bool CallerIsSalesExecutive() =>
            User.IsInRole(Roles.SalesExecutive) || User.IsInRole("SalesExecutive") || string.Equals(User.GetRole(), Roles.SalesExecutive, StringComparison.OrdinalIgnoreCase);

        /// <summary>The held-for-approval answer: 200, nothing was sent to the customer.</summary>
        private IActionResult HeldForApproval(QuotationApprovalHold hold) =>
            Ok(ApiResponse.Ok(new { approvalStatus = hold.ApprovalStatus }, hold.Message));

        /// <summary>What a customer may read of a quotation: not while it waits for / was sent back by the sales manager; internal fields removed.</summary>
        private static bool VisibleToCustomer(QuotationResponse? q)
        {
            if (q == null || QuotationApprovalRules.IsHeldBack(q.ApprovalStatus)) return false;
            QuotationApprovalRules.Redact(q);
            return true;
        }

        /// <summary>Signed-in user's email from the JWT only (the x-user-email header is no longer trusted).</summary>
        private string? ResolveUserEmail() => User.GetEmail();

        /// <summary>
        /// Locations a location-bound admin / sales executive may see (an id that matches nothing when they have none);
        /// null for everyone else (all locations).
        /// </summary>
        private IReadOnlyCollection<int>? CallerLocations()
        {
            if (!User.IsLocationBoundRole()) return null;
            var mine = User.GetLocationIds();
            return mine.Count > 0 ? mine : new[] { -1 };
        }

        private async Task<int?> ResolveActorIdAsync()
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email)) return null;
            var actorRow = await _db.GetUserByEmailAsync(email);
            return actorRow?.TryGetValue("Id", out var aid) == true && aid != null ? System.Convert.ToInt32(aid) : (int?)null;
        }

        /// <summary>The caller's customer id (0 when the signed-in user has no customer record).</summary>
        private async Task<int> ResolveCallerCustomerIdAsync()
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email)) return 0;
            var userRow = await _db.GetUserByEmailAsync(email);
            if (userRow == null) return 0;
            int customerId = userRow.TryGetValue("CustomerId", out var cid) && cid != null ? Convert.ToInt32(cid) : 0;
            int userId = userRow.TryGetValue("Id", out var uid) && uid != null ? Convert.ToInt32(uid) : 0;
            if (customerId <= 0 && userId > 0)
            {
                var custRow = await _db.GetCustomerByUserIdAsync(userId);
                if (custRow != null && custRow.TryGetValue("Id", out var custId) && custId != null) customerId = Convert.ToInt32(custId);
            }
            return customerId;
        }

        /// <summary>Staff see every quotation; a customer only quotations issued to their own customer record.</summary>
        private async Task<bool> CanSeeCustomerAsync(int customerId)
        {
            if (User.IsStaff()) return true;
            var own = await ResolveCallerCustomerIdAsync();
            return own > 0 && own == customerId;
        }

        private const string OutsideLocationsMessage = "You can only create quotations for the locations you're assigned to.";
        internal const string FirstRoomMismatchMessage = "The first room must be the quotation's space.";

        /// <summary>
        /// True when the caller is location-bound and any of these spaces is at a location they are not assigned to (the rule of a single-room
        /// quotation, applied to every room of a multi-room one). Ids of 0 or less are skipped.
        /// </summary>
        private async Task<bool> AnyRoomOutsideCallerLocationsAsync(IEnumerable<int> spaceIds)
        {
            if (!User.IsLocationBoundRole()) return false;
            var allowed = User.GetLocationIds();
            foreach (var spaceId in spaceIds.Where(id => id > 0).Distinct())
                if (await _db.GetSpaceLocationIdAsync(spaceId) is int spaceLocationId && !allowed.Contains(spaceLocationId))
                    return true;
            return false;
        }

        [HttpPost("api/quotation")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> Create([FromBody] QuotationRequest request)
        {
            int? actorId = await ResolveActorIdAsync();

            // Location-bound staff (Admin / Sales Executive) may only quote spaces in the location they are working in.
            if (request != null && User.IsLocationBoundRole()
                && await _db.GetSpaceLocationIdAsync(request.SpaceId) is int spaceLocationId && !User.GetLocationIds().Contains(spaceLocationId))
                return BadRequest(ApiResponse.Fail(OutsideLocationsMessage));
            // Several rooms: the first room is the header's space, and every room is checked (the service prices the rooms, not SpaceId).
            if (request?.Rooms is { Count: >= 2 })
            {
                if (request.Rooms[0].SpaceId != request.SpaceId) return BadRequest(ApiResponse.Fail(FirstRoomMismatchMessage));
                if (await AnyRoomOutsideCallerLocationsAsync(request.Rooms.Select(r => r.SpaceId))) return BadRequest(ApiResponse.Fail(OutsideLocationsMessage));
            }

            try
            {
                var res = await _quotations.CreateQuotationAsync(request, actorId);
                // A sales executive's discount stays hidden from the customer until the sales manager approves it.
                var approvals = HttpContext.RequestServices.GetService(typeof(IQuotationApprovalService)) as IQuotationApprovalService;
                if (approvals != null && res != null)
                {
                    await approvals.MarkNotSubmittedIfDiscountedAsync(res.Id, CallerIsSalesExecutive());
                    if (CallerIsSalesExecutive() && await _quotations.GetQuotationByIdAsync(res.Id) is { } fresh) res = fresh;
                }
                return Ok(ApiResponse.Ok(res, "Quotation generated successfully."));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        /// <summary>
        /// The rent schedule (month-by-month table) for the staff form: without rows the default table built from the form, with rows the
        /// user's values applied and checked (400 with the reason). 503 before the script CQ_01 has run. Staff and the sales manager.
        /// </summary>
        [HttpPost("api/quotation/schedule-preview")]
        [Authorize(Roles = StaffRoles + ",sales_manager,SalesManager")]
        [SalesManagerAllowed]
        public async Task<IActionResult> SchedulePreview([FromBody] SchedulePreviewRequest request)
        {
            if (request == null) return BadRequest(ApiResponse.Fail("The request is empty."));
            // Location-bound staff: only spaces of the locations they are assigned to (same rule as creating a quotation).
            if (User.IsLocationBoundRole()
                && await _db.GetSpaceLocationIdAsync(request.SpaceId) is int spaceLocationId && !User.GetLocationIds().Contains(spaceLocationId))
                return BadRequest(ApiResponse.Fail("You can only create quotations for the locations you're assigned to."));
            try
            {
                return Ok(ApiResponse.Ok(await _quotations.PreviewScheduleAsync(request)));
            }
            catch (RentScheduleNotSetUpException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail(ex.Message));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        /// <summary>
        /// The rent schedule of a multi-room form (2 or more rooms): the same body as schedule-preview plus rooms / discountMode. Returns the combined
        /// table (row-by-row sum) and each room with its own table, priced exactly as saving would; nothing is saved. 400 with the reason, 503 before CQ_01.
        /// </summary>
        [HttpPost("api/quotation/schedule-preview-rooms")]
        [Authorize(Roles = StaffRoles + ",sales_manager,SalesManager")]
        [SalesManagerAllowed]
        public async Task<IActionResult> SchedulePreviewRooms([FromBody] SchedulePreviewRequest request)
        {
            if (request == null) return BadRequest(ApiResponse.Fail("The request is empty."));
            // Location-bound staff: only spaces of the locations they are assigned to (every room; same rule as creating a quotation).
            if (await AnyRoomOutsideCallerLocationsAsync((request.Rooms ?? new List<QuotationRoomInput>()).Select(r => r.SpaceId).Append(request.SpaceId)))
                return BadRequest(ApiResponse.Fail(OutsideLocationsMessage));
            try
            {
                return Ok(ApiResponse.Ok(await _quotations.PreviewMultiRoomAsync(request)));
            }
            catch (RentScheduleNotSetUpException ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, ApiResponse.Fail(ex.Message));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        [AllowAnonymous]
        [HttpGet("api/quotation/offering-types")]
        [HttpGet("api/offering-types")]
        public async Task<IActionResult> GetOfferingTypes([FromQuery] bool? activeOnly = null)
        {
            try
            {
                var types = await _quotations.GetOfferingTypesAsync(activeOnly);
                return Ok(ApiResponse.Ok(types));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        [AllowAnonymous]
        [HttpGet("api/quotation/tax-rate")]
        [HttpGet("api/tax-rate")]
        public async Task<IActionResult> GetTaxRate([FromQuery] int? locationId = null, [FromQuery] int? spaceId = null)
        {
            try
            {
                var (taxPercentage, taxApplicable) = await _db.GetSupportTaxRateAsync(locationId, spaceId);
                return Ok(ApiResponse.Ok(new { taxPercentage, taxApplicable }));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        // Login required (was anonymous and trusted an x-user-email header): the caller's own quotations only.
        [HttpGet("api/quotations")]
        [HttpGet("api/quotation/my")]
        public async Task<IActionResult> GetMyQuotations()
        {
            try
            {
                var email = ResolveUserEmail();
                if (string.IsNullOrWhiteSpace(email)) return Unauthorized(ApiResponse.Fail("User identity required."));
                var userRow = await _db.GetUserByEmailAsync(email);
                if (userRow == null) return Unauthorized(ApiResponse.Fail("User not found."));
                int customerId = await ResolveCallerCustomerIdAsync();
                if (customerId <= 0) return Ok(ApiResponse.Ok(new List<object>()));
                // Only quotations sent to the customer (not Draft / not-yet-sent ones).
                var (res, _) = await _quotations.GetQuotationsByCustomerPageAsync(customerId, null, null, sentToCustomerOnly: true);
                return Ok(ApiResponse.Ok(res.Where(VisibleToCustomer).ToList()));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        // Was anonymous: staff, or the customer themselves.
        // Optional page / limit: without limit every quotation is returned (as before, the CMS relies on it);
        // totalCount is the number before paging.
        [HttpGet("api/quotation/by-customer/{customerId:int}")]
        [RecordScope(RecordKind.Customer, "customerId")]
        public async Task<IActionResult> GetByCustomer(int customerId, [FromQuery] int? page = null, [FromQuery] int? limit = null)
        {
            try
            {
                if (!await CanSeeCustomerAsync(customerId))
                    return NotFound(ApiResponse.Fail("Quotations not found."));
                if (limit is > 100) limit = 100;
                // A customer reading their own list sees only quotations sent to them (same rule as quotation/my).
                var (res, total) = await _quotations.GetQuotationsByCustomerPageAsync(customerId, page, limit, sentToCustomerOnly: !User.IsStaff());
                if (!User.IsStaff()) res = res.Where(VisibleToCustomer).ToList();
                bool paged = limit is > 0;
                return Ok(new
                {
                    isSuccessful = true,
                    message = "Success",
                    data = res,
                    errors = (object?)null,
                    totalCount = total,
                    page = paged ? Math.Max(page ?? 1, 1) : (int?)null,
                    limit = paged ? limit : null
                });
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        // Was anonymous: login required; staff see any quotation, a customer only their own
        // (the public /quotation/:id page sends an anonymous visitor to the login page on 401 and back afterwards).
        [HttpGet("api/quotation/{id:int}")]
        [HttpGet("api/quotations/{id:int}")]
        public async Task<IActionResult> GetById(int id)
        {
            var res = await _quotations.GetQuotationByIdAsync(id);
            if (res == null || !await CanSeeCustomerAsync(res.CustomerId)) return NotFound(ApiResponse.Fail("Quotation not found."));
            if (!User.IsStaff() && !VisibleToCustomer(res)) return NotFound(ApiResponse.Fail("Quotation not found."));
            return Ok(ApiResponse.Ok(res));
        }

        // status (a quotation status from api/quotation/statuses), from / to (quotation date, both included): only then
        // the LST_01 procedure is used; without them the list is read exactly as before.
        [HttpGet("api/quotation")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> GetList(
            [FromServices] IListFilterService lists,
            [FromQuery] int page = 1,
            [FromQuery] int limit = 10,
            [FromQuery] string? search = null,
            [FromQuery] int? locationId = null,
            [FromQuery] string? status = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null)
        {
            var filter = new ListFilter { Status = status, From = from, To = to };
            if (filter.HasStatusOrDates)
                return await ListFilterResults.RunAsync(async () =>
                {
                    var (items, count) = await MultiLocationList.FetchAsync(User.ScopedLocations(locationId), page, limit,
                        (p, l, loc) => lists.GetQuotationsAsync(p, l, search, loc, filter));
                    return Ok(new { data = items, total = count, page = page, limit = limit });
                });

            var (rows, total) = await MultiLocationList.FetchAsync(User.ScopedLocations(locationId), page, limit,
                (p, l, loc) => _quotations.GetQuotationsAsync(p, l, search, loc));
            return Ok(new { data = rows, total = total, page = page, limit = limit });
        }

        /// <summary>Choices of the Quotations list Status filter (the statuses the quotations have), [{ value, label }].</summary>
        [HttpGet("api/quotation/statuses")]
        [Authorize(Roles = StaffRoles)]
        public Task<IActionResult> ListStatuses([FromServices] IListFilterService lists) =>
            ListFilterResults.StatusOptionsAsync(lists, ListFilterRules.Quotations);

        [HttpGet("api/quotation/history")]
        [Authorize(Roles = StaffRoles)]
        [RecordScope(RecordKind.Customer, "customerId", FromQuery = true)]
        public async Task<IActionResult> GetHistory([FromQuery] int customerId, [FromQuery] int spaceId)
        {
            var res = await _quotations.GetQuotationHistoryAsync(customerId, spaceId);
            return Ok(ApiResponse.Ok(res));
        }

        [HttpPost("api/quotation/{id:int}/send-email")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> SendEmail(int id, [FromBody] SendQuotationEmailRequest request, [FromServices] IQuotationApprovalService approvals)
        {
            try
            {
                int? actorId = await ResolveActorIdAsync();
                // A sales executive's discounted quotation goes to the sales manager first (QAPR_01); nothing is e-mailed.
                var hold = await approvals.HoldForApprovalAsync(id, actorId, CallerIsSalesExecutive());
                if (hold != null) return HeldForApproval(hold);

                await _quotations.SendQuotationEmailAsync(id, request.Email);
                await approvals.RecordSentAsync(id, actorId);
                return Ok(ApiResponse.Ok("Quotation emailed successfully."));
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ApiResponse.Fail(ex.Message));
            }
        }

        [HttpPost("api/quotation/{id:int}/convert")]
        [Authorize(Roles = StaffRoles)]
        public async Task<IActionResult> ConvertQuotation(int id)
        {
            // Bookings from quotations are created only when the signed agreement comes back
            // (POST api/agreements/{id}/sign). Admins can still create a booking directly from the booking form.
            await Task.CompletedTask;
            return BadRequest(ApiResponse.Fail("A quotation becomes a booking only when its signed agreement is uploaded. Send the agreement, then upload the signed copy."));
        }

        // Login required (was anonymous and trusted an x-user-email header); the caller must own the quotation.
        [HttpPost("api/quotation/{id:int}/accept")]
        [HttpPost("api/quotation/{id:int}/versions/{version:int}/accept")]
        [HttpPost("api/quotations/{id:int}/accept")]
        [HttpPost("api/quotations/{id:int}/versions/{version:int}/accept")]
        public async Task<IActionResult> AcceptQuotation(int id, [FromBody] AcceptQuotationRequest request, [FromRoute] int version = 1)
        {
            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(ApiResponse.Fail("User identity required."));

            var userRow = await _db.GetUserByEmailAsync(email);
            if (userRow == null) return Unauthorized(ApiResponse.Fail("User not found."));

            int customerId = await ResolveCallerCustomerIdAsync();
            int? userId = userRow.TryGetValue("Id", out var uid) && uid != null ? Convert.ToInt32(uid) : (int?)null;

            if (customerId <= 0)
                return BadRequest(ApiResponse.Fail("Customer account not associated with this user."));

            try
            {
                var q = await _quotations.GetQuotationByIdAsync(id);
                if (q == null || q.CustomerId != customerId || QuotationApprovalRules.IsHeldBack(q.ApprovalStatus))
                    return NotFound(ApiResponse.Fail("Quotation not found."));
                if (q != null && version == 1 && q.Version > 1) version = q.Version;

                var res = await _quotations.AcceptQuotationAsync(id, version, customerId, request?.Note, userId);
                return Ok(ApiResponse.Ok(res, "Quotation accepted successfully."));
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail(ex.Message));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        // Login required (was anonymous and trusted an x-user-email header); the caller must own the quotation.
        [HttpPost("api/quotation/{id:int}/decline")]
        [HttpPost("api/quotation/{id:int}/versions/{version:int}/decline")]
        [HttpPost("api/quotations/{id:int}/decline")]
        [HttpPost("api/quotations/{id:int}/versions/{version:int}/decline")]
        public async Task<IActionResult> DeclineQuotation(int id, [FromBody] DeclineQuotationRequest request, [FromRoute] int version = 1)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Note))
                return BadRequest(ApiResponse.Fail("Decline reason note is mandatory."));

            var email = ResolveUserEmail();
            if (string.IsNullOrWhiteSpace(email))
                return Unauthorized(ApiResponse.Fail("User identity required."));

            var userRow = await _db.GetUserByEmailAsync(email);
            if (userRow == null) return Unauthorized(ApiResponse.Fail("User not found."));

            int customerId = await ResolveCallerCustomerIdAsync();
            int? userId = userRow.TryGetValue("Id", out var uid) && uid != null ? Convert.ToInt32(uid) : (int?)null;

            if (customerId <= 0)
                return BadRequest(ApiResponse.Fail("Customer account not associated with this user."));

            try
            {
                var q = await _quotations.GetQuotationByIdAsync(id);
                if (q == null || q.CustomerId != customerId || QuotationApprovalRules.IsHeldBack(q.ApprovalStatus))
                    return NotFound(ApiResponse.Fail("Quotation not found."));
                if (q != null && version == 1 && q.Version > 1) version = q.Version;

                var res = await _quotations.DeclineQuotationAsync(id, version, customerId, request.Note, userId);
                return Ok(ApiResponse.Ok(res, "Quotation declined successfully."));
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, ApiResponse.Fail(ex.Message));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        private const string RespondOnBehalfRoles = "admin,Admin,super_admin,SuperAdmin,sales_executive,SalesExecutive";

        // Staff record the customer's answer for them (phone / walk-in). Same rules as the customer's own accept / decline; the
        // activity names the staff member who did it.
        [HttpPost("api/quotation/{id:int}/accept-on-behalf")]
        [Authorize(Roles = RespondOnBehalfRoles)]
        public Task<IActionResult> AcceptOnBehalf(int id, [FromBody] AcceptQuotationRequest? request) =>
            RespondOnBehalfAsync(id, accept: true, request?.Note);

        [HttpPost("api/quotation/{id:int}/decline-on-behalf")]
        [Authorize(Roles = RespondOnBehalfRoles)]
        public async Task<IActionResult> DeclineOnBehalf(int id, [FromBody] DeclineQuotationRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Note))
                return BadRequest(ApiResponse.Fail("Decline reason note is mandatory."));
            return await RespondOnBehalfAsync(id, accept: false, request.Note);
        }

        private async Task<IActionResult> RespondOnBehalfAsync(int id, bool accept, string? note)
        {
            var actor = ResolveUserEmail();
            var actorId = await ResolveActorIdAsync();
            if (string.IsNullOrWhiteSpace(actor) || actorId == null)
                return Unauthorized(ApiResponse.Fail("User identity required."));
            try
            {
                var q = await _quotations.GetQuotationByIdAsync(id);
                if (q == null) return NotFound(ApiResponse.Fail("Quotation not found."));
                if (QuotationApprovalRules.IsHeldBack(q.ApprovalStatus))
                    return BadRequest(ApiResponse.Fail("This quotation's discount is not approved yet, so the customer has not received it."));

                var version = q.Version > 1 ? q.Version : 1;
                // The note is also shown with the customer's responses: say that staff entered it.
                var stored = "Entered by WorkNest staff on the customer's behalf." + (string.IsNullOrWhiteSpace(note) ? "" : " " + note.Trim());
                return accept
                    ? Ok(ApiResponse.Ok(await _quotations.AcceptQuotationAsync(id, version, q.CustomerId, stored, actorId, actor), "Quotation accepted on the customer's behalf."))
                    : Ok(ApiResponse.Ok(await _quotations.DeclineQuotationAsync(id, version, q.CustomerId, stored, actorId, actor), "Quotation declined on the customer's behalf."));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        [HttpPost("api/quotation/{id:int}/create-version")]
        [Authorize(Roles = StaffRoles)]
        [HttpPost("api/quotation/{id:int}/versions")]
        [HttpPost("api/quotations/{id:int}/create-version")]
        [HttpPost("api/quotations/{id:int}/versions")]
        public async Task<IActionResult> CreateNewVersion(int id, [FromServices] IQuotationApprovalService approvals,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] QuotationRequest? request = null)
        {
            int? actorId = await ResolveActorIdAsync();
            // Several rooms (R15b: a request with 2+ rooms is from the form even without SpaceId): every room at the caller's locations, and a
            // SpaceId, when given, is the first room's.
            if (request?.Rooms is { Count: >= 2 })
            {
                if (request.SpaceId > 0 && request.Rooms[0].SpaceId != request.SpaceId) return BadRequest(ApiResponse.Fail(FirstRoomMismatchMessage));
                if (await AnyRoomOutsideCallerLocationsAsync(request.Rooms.Select(r => r.SpaceId))) return BadRequest(ApiResponse.Fail(OutsideLocationsMessage));
            }

            try
            {
                // With the staff form (CMS "new version" / "edit the discount and send again") the version is built from the form;
                // without a body it is a copy of the source version as before.
                bool fromForm = request != null && (request.SpaceId > 0 || request.Rooms is { Count: >= 2 });
                var res = await _quotations.CreateNewVersionAsync(id, actorId, fromForm ? request : null);
                if (!fromForm) await approvals.RecordNewVersionAsync(id, res.Id, actorId);   // keeps the discount reason; history "edited"
                await approvals.MarkNotSubmittedIfDiscountedAsync(res.Id, CallerIsSalesExecutive());   // the new version's discount needs approval again
                return Ok(ApiResponse.Ok(res, "New quotation version created successfully."));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        // Was anonymous: staff, or the customer the quotation was issued to.
        [HttpGet("api/quotation/{id:int}/versions")]
        [HttpGet("api/quotations/{id:int}/versions")]
        public async Task<IActionResult> GetVersions(int id)
        {
            var q = await _quotations.GetQuotationByIdAsync(id);
            if (q == null || !await CanSeeCustomerAsync(q.CustomerId)) return NotFound(ApiResponse.Fail("Quotation not found."));
            var res = await _quotations.GetVersionsAsync(id);
            if (!User.IsStaff()) res = res.Where(VisibleToCustomer).ToList();
            return Ok(ApiResponse.Ok(res));
        }

        // Was anonymous: staff, or the customer the quotation was issued to.
        [HttpGet("api/quotation/{id:int}/versions/{version:int}")]
        [HttpGet("api/quotations/{id:int}/versions/{version:int}")]
        public async Task<IActionResult> GetVersionById(int id, int version)
        {
            var root = await _quotations.GetQuotationByIdAsync(id);
            if (root == null || !await CanSeeCustomerAsync(root.CustomerId)) return NotFound(ApiResponse.Fail("Quotation version not found."));
            var versions = await _quotations.GetVersionsAsync(id);
            var specificVersion = versions.FirstOrDefault(v => v.Version == version);
            if (specificVersion == null)
            {
                specificVersion = await _quotations.GetQuotationByIdAsync(version);
            }
            if (specificVersion == null || specificVersion.CustomerId != root.CustomerId) return NotFound(ApiResponse.Fail("Quotation version not found."));
            if (!User.IsStaff() && !VisibleToCustomer(specificVersion)) return NotFound(ApiResponse.Fail("Quotation version not found."));
            return Ok(ApiResponse.Ok(specificVersion));
        }

        // Was anonymous: activity feed across all quotations, staff only.
        [HttpGet("api/quotation/activities")]
        [Authorize(Roles = StaffRoles)]
        [RecordScope(RecordKind.Quotation, "quotationId", FromQuery = true)]
        public async Task<IActionResult> GetActivities([FromQuery] int? quotationId = null, [FromQuery] int limit = 20)
        {
            var res = await _quotations.GetActivitiesAsync(quotationId, Math.Clamp(limit, 1, 200), CallerLocations()); // goes into SELECT TOP
            return Ok(ApiResponse.Ok(res));
        }

        [HttpGet("api/quotation/responses")]
        [Authorize(Roles = StaffRoles)]
        [HttpGet("api/quotations/responses")]
        [HttpGet("api/quotation-responses")]
        public async Task<IActionResult> GetResponses([FromQuery] int page = 1, [FromQuery] int limit = 20, [FromQuery] string? search = null)
        {
            var (rows, total) = await _quotations.GetQuotationResponsesAsync(page, limit, search, CallerLocations());
            return Ok(new { data = rows, total = total, page = page, limit = limit });
        }

        [HttpPost("api/quotation/{id:int}/send")]
        [Authorize(Roles = StaffRoles)]
        [HttpPost("api/quotations/{id:int}/send")]
        [HttpPost("api/quotation/{id:int}/versions/{version:int}/send")]
        [HttpPost("api/quotations/{id:int}/versions/{version:int}/send")]
        public async Task<IActionResult> SendQuotation(int id, [FromServices] IQuotationApprovalService approvals, [FromRoute] int version = 1)
        {
            int? actorId = await ResolveActorIdAsync();

            try
            {
                int targetId = id;
                if (version > 0)
                {
                    var versions = await _quotations.GetVersionsAsync(id);
                    var specificVersion = versions.FirstOrDefault(v => v.Version == version);
                    if (specificVersion != null)
                    {
                        targetId = specificVersion.Id;
                    }
                }

                // A sales executive's discounted quotation goes to the sales manager first (QAPR_01): 200, nothing is sent yet.
                var hold = await approvals.HoldForApprovalAsync(targetId, actorId, CallerIsSalesExecutive());
                if (hold != null) return HeldForApproval(hold);

                await _quotations.SendQuotationAsync(targetId, actorId);
                await approvals.RecordSentAsync(targetId, actorId);
                return Ok(ApiResponse.Ok("Quotation sent successfully."));
            }
            catch (Exception ex)
            {
                return BadRequest(ApiResponse.Fail(ClientError.Message(ex)));
            }
        }

        /// <summary>
        /// The quotation's history (created, submitted, discount edited, approved, sent, sent back, edited): [{ at, byName, action,
        /// fromDiscount, toDiscount, note }]. Super admin / admin / receptionist: any quotation they may see; a sales executive or sales
        /// manager: only one they made, were asked to approve, or acted on. Empty before the script QAPR_01 has run.
        /// </summary>
        [HttpGet("api/quotation/{id:int}/history")]
        [Authorize(Roles = StaffRoles + ",sales_manager,SalesManager")]
        [SalesManagerAllowed]
        public async Task<IActionResult> GetQuotationHistory(int id, [FromServices] IQuotationApprovalService approvals)
        {
            bool restricted = CallerIsSalesExecutive() || User.IsSalesManager();
            var rows = await approvals.GetHistoryAsync(id, await ResolveActorIdAsync(), callerSeesAll: !restricted);
            if (rows == null) return NotFound(ApiResponse.Fail("Quotation not found."));
            return Ok(ApiResponse.Ok(rows));
        }

        [EnableRateLimiting("pdf")]
        [HttpGet("api/quotation/{id:int}/pdf")]
        [HttpGet("api/quotations/{id:int}/pdf")]
        [HttpGet("api/quotation/{id:int}/download-pdf")]
        [HttpGet("api/quotations/{id:int}/download-pdf")]
        public async Task<IActionResult> GetQuotationPdf(int id)
        {
            var q = await _quotations.GetQuotationByIdAsync(id);
            if (q == null || !await CanSeeCustomerAsync(q.CustomerId) || (!User.IsStaff() && QuotationApprovalRules.IsHeldBack(q.ApprovalStatus)))
                return NotFound(ApiResponse.Fail("Quotation not found."));

            var pdfBytes = _pdf.GenerateQuotationPdf(q);
            var filename = $"Quotation-{q.QuotationNumber ?? id.ToString()}-v{q.Version}.pdf";
            return File(pdfBytes, "application/pdf", filename);
        }

        [EnableRateLimiting("pdf")]
        [HttpGet("api/quotation/{id:int}/versions/{version:int}/pdf")]
        [HttpGet("api/quotations/{id:int}/versions/{version:int}/pdf")]
        [HttpGet("api/quotation/{id:int}/versions/{version:int}/download-pdf")]
        [HttpGet("api/quotations/{id:int}/versions/{version:int}/download-pdf")]
        public async Task<IActionResult> GetQuotationVersionPdf(int id, int version)
        {
            var root = await _quotations.GetQuotationByIdAsync(id);
            if (root == null || !await CanSeeCustomerAsync(root.CustomerId))
                return NotFound(ApiResponse.Fail("Quotation version not found."));

            var versions = await _quotations.GetVersionsAsync(id);
            var specificVersion = versions.FirstOrDefault(v => v.Version == version);
            if (specificVersion == null)
            {
                specificVersion = await _quotations.GetQuotationByIdAsync(version);
            }
            if (specificVersion == null || specificVersion.CustomerId != root.CustomerId
                || (!User.IsStaff() && QuotationApprovalRules.IsHeldBack(specificVersion.ApprovalStatus)))
                return NotFound(ApiResponse.Fail("Quotation version not found."));

            var pdfBytes = _pdf.GenerateQuotationPdf(specificVersion);
            var filename = $"Quotation-{specificVersion.QuotationNumber ?? id.ToString()}-v{specificVersion.Version}.pdf";
            return File(pdfBytes, "application/pdf", filename);
        }
    }
}