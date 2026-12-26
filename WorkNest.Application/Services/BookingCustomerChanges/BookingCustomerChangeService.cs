using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.Transfers;
using WorkNest.Common.Responses;

namespace WorkNest.Application.Services.BookingCustomerChanges
{
    /// <summary>
    /// Who may change a booking's customer, the transfer way: a sales executive's change is a request the sales manager (or a
    /// super admin) approves or declines; a super admin or sales manager applies it directly. Admins have no part in it.
    /// Location-bound callers only see / change bookings of their locations.
    /// </summary>
    public static class CustomerChangeAccess
    {
        public static bool CanUse(TransferCaller c) => c.IsSuperAdmin || c.IsSalesManager || c.IsSalesExecutive;

        public static bool NeedsApproval(TransferCaller c) => c.IsSalesExecutive && !c.IsSuperAdmin && !c.IsSalesManager;

        public static bool CanDecide(TransferCaller c) => c.IsSuperAdmin || c.IsSalesManager;

        public static bool InScope(TransferCaller c, int? locationId) =>
            c.LocationIds == null || (locationId != null && c.LocationIds.Contains(locationId.Value));

        public static bool CanSee(TransferCaller c, CustomerChangeRecord r)
        {
            if (CanDecide(c)) return InScope(c, r.LocationId);
            return c.IsSalesExecutive && c.UserId != null && r.RequestedById == c.UserId;
        }
    }

    /// <summary>The outcome of a call: HTTP status and body.</summary>
    public sealed record CustomerChangeResponse(int StatusCode, ApiResponse Body)
    {
        public static CustomerChangeResponse Ok(object? data, string message = "Success") => new(200, ApiResponse.Ok(data, message));
        public static CustomerChangeResponse Bad(string message) => new(400, ApiResponse.Fail(message));
        public static CustomerChangeResponse Forbidden(string message) => new(403, ApiResponse.Fail(message));
        public static CustomerChangeResponse NotFound(string message) => new(404, ApiResponse.Fail(message));
        public static CustomerChangeResponse Unavailable(string message) => new(503, ApiResponse.Fail(message));
    }

    public interface IBookingCustomerChangeService
    {
        Task<CustomerChangeResponse> SearchCustomersAsync(TransferCaller caller, string query);
        Task<CustomerChangeResponse> PreviewAsync(TransferCaller caller, int bookingId, int newCustomerId, string? mode);
        Task<CustomerChangeResponse> SubmitAsync(TransferCaller caller, CustomerChangeSubmitRequest request, string? email);
        Task<CustomerChangeResponse> ListAsync(TransferCaller caller, bool pendingOnly, int? bookingId);
        Task<CustomerChangeResponse> GetAsync(TransferCaller caller, int id);
        Task<CustomerChangeResponse> ApproveAsync(TransferCaller caller, int id, string? email);
        Task<CustomerChangeResponse> DeclineAsync(TransferCaller caller, int id, string? note);
        Task<CustomerChangeResponse> CancelAsync(TransferCaller caller, int id);
    }

    public sealed class BookingCustomerChangeService : IBookingCustomerChangeService
    {
        public const string NoAccessMessage = "Only a super admin, sales manager or sales executive can change a booking's customer.";
        public const string NotDeciderMessage = "Only the sales manager or a super admin can decide a customer change.";
        public const string NoUserMessage = "Your user account could not be found. Sign in again.";

        private readonly IBookingCustomerChangeRepository _repo;
        private readonly IHikSyncService? _doors;

        private readonly IManagerAlerts? _alerts;

        public BookingCustomerChangeService(IBookingCustomerChangeRepository repo, IHikSyncService? doors = null, IManagerAlerts? alerts = null)
        {
            _repo = repo;
            _doors = doors;
            _alerts = alerts;
        }

        private static async Task<CustomerChangeResponse> Guard(Func<Task<CustomerChangeResponse>> run)
        {
            try { return await run(); }
            catch (CustomerChangeRuleException ex) { return CustomerChangeResponse.Bad(ex.Message); }
            catch (CustomerChangeNotInstalledException ex) { return CustomerChangeResponse.Unavailable(ex.Message); }
        }

        public Task<CustomerChangeResponse> SearchCustomersAsync(TransferCaller caller, string query) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanUse(caller)) return CustomerChangeResponse.Forbidden(NoAccessMessage);
            if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2) return CustomerChangeResponse.Ok(new List<CustomerChangeCustomerOption>());
            return CustomerChangeResponse.Ok(await _repo.SearchCustomersAsync(query.Trim()));
        });

        public Task<CustomerChangeResponse> PreviewAsync(TransferCaller caller, int bookingId, int newCustomerId, string? mode) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanUse(caller)) return CustomerChangeResponse.Forbidden(NoAccessMessage);
            var m = CustomerChangeModes.Normalize(mode);
            if (m == null) return CustomerChangeResponse.Bad("Choose how to change the customer: edit this booking or hand it over to a new customer.");
            if (bookingId <= 0 || newCustomerId <= 0) return CustomerChangeResponse.Bad("Choose the booking and the new customer.");

            var p = await _repo.PreviewAsync(bookingId, newCustomerId, m);
            if (p.LocationId != null && !CustomerChangeAccess.InScope(caller, p.LocationId))
                return CustomerChangeResponse.NotFound("Booking not found.");
            p.RequiresApproval = CustomerChangeAccess.NeedsApproval(caller);
            return CustomerChangeResponse.Ok(p);
        });

        public Task<CustomerChangeResponse> SubmitAsync(TransferCaller caller, CustomerChangeSubmitRequest request, string? email) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanUse(caller)) return CustomerChangeResponse.Forbidden(NoAccessMessage);
            if (caller.UserId is not int actorId) return CustomerChangeResponse.Bad(NoUserMessage);
            var m = CustomerChangeModes.Normalize(request.Mode);
            if (m == null) return CustomerChangeResponse.Bad("Choose how to change the customer: edit this booking or hand it over to a new customer.");
            var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
            if (reason == null) return CustomerChangeResponse.Bad("Give the reason for the change.");
            if (reason.Length > 1000) return CustomerChangeResponse.Bad("The reason can be at most 1000 characters.");

            var p = await _repo.PreviewAsync(request.BookingId, request.NewCustomerId, m);
            if (p.LocationId != null && !CustomerChangeAccess.InScope(caller, p.LocationId))
                return CustomerChangeResponse.NotFound("Booking not found.");
            if (p.Error != null) return CustomerChangeResponse.Bad(p.Error);

            if (CustomerChangeAccess.NeedsApproval(caller))
            {
                var id = await _repo.CreateRequestAsync(request.BookingId, request.NewCustomerId, m, p.EffectiveDate, reason,
                    p.OldCustomerId, p.LocationId, actorId);
                if (_alerts != null)
                {
                    string exec = await _alerts.NameOfAsync(actorId) ?? "A sales executive";
                    await _alerts.NotifyManagerAsync(actorId, "Customer change needs your approval",
                        $"{exec} asked to change the customer of booking #{request.BookingId}{(string.IsNullOrWhiteSpace(p.SpaceName) ? "" : " (" + p.SpaceName + ")")} " +
                        $"from {p.OldCustomerName ?? "the current customer"} to {p.NewCustomerName ?? "a new customer"}. Reason: {reason}",
                        "/admin/customer-change-approvals");
                }
                return CustomerChangeResponse.Ok(new CustomerChangeSubmitResult { Status = "Pending", ChangeId = id },
                    "Sent to the sales manager for approval.");
            }

            var applied = await ApplyAndMoveDoorsAsync(request.BookingId, request.NewCustomerId, m, reason, actorId, email, null, null);
            return CustomerChangeResponse.Ok(new CustomerChangeSubmitResult { Status = "Applied", ChangeId = applied.ChangeId, Applied = applied },
                AppliedMessage(m, applied));
        });

        public Task<CustomerChangeResponse> ListAsync(TransferCaller caller, bool pendingOnly, int? bookingId) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanUse(caller)) return CustomerChangeResponse.Forbidden(NoAccessMessage);
            var status = pendingOnly ? "Pending" : null;
            var list = CustomerChangeAccess.CanDecide(caller)
                ? await _repo.ListAsync(status, caller.LocationIds, null, null, bookingId)
                : await _repo.ListAsync(status, null, caller.UserId ?? -1, null, bookingId);
            return CustomerChangeResponse.Ok(list);
        });

        public Task<CustomerChangeResponse> GetAsync(TransferCaller caller, int id) => Guard(async () =>
        {
            var rec = await LoadVisibleAsync(caller, id);
            return rec == null ? CustomerChangeResponse.NotFound("Customer change not found.") : CustomerChangeResponse.Ok(rec);
        });

        public Task<CustomerChangeResponse> ApproveAsync(TransferCaller caller, int id, string? email) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanDecide(caller)) return CustomerChangeResponse.Forbidden(NotDeciderMessage);
            if (caller.UserId is not int actorId) return CustomerChangeResponse.Bad(NoUserMessage);
            var rec = await LoadVisibleAsync(caller, id);
            if (rec == null) return CustomerChangeResponse.NotFound("Customer change not found.");
            if (rec.Status != "Pending") return CustomerChangeResponse.Bad("This request was already decided.");

            var applied = await ApplyAndMoveDoorsAsync(rec.BookingId, rec.NewCustomerId, rec.Mode, rec.Reason, actorId, email,
                rec.Id, rec.Mode == CustomerChangeModes.NewCustomer ? rec.EffectiveDate : null);
            return CustomerChangeResponse.Ok(new CustomerChangeSubmitResult { Status = "Applied", ChangeId = applied.ChangeId, Applied = applied },
                AppliedMessage(rec.Mode, applied));
        });

        public Task<CustomerChangeResponse> DeclineAsync(TransferCaller caller, int id, string? note) => Guard(async () =>
        {
            if (!CustomerChangeAccess.CanDecide(caller)) return CustomerChangeResponse.Forbidden(NotDeciderMessage);
            if (caller.UserId is not int actorId) return CustomerChangeResponse.Bad(NoUserMessage);
            var rec = await LoadVisibleAsync(caller, id);
            if (rec == null) return CustomerChangeResponse.NotFound("Customer change not found.");
            var n = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            if (n == null) return CustomerChangeResponse.Bad("Say why the request is declined.");
            await _repo.CloseRequestAsync(id, "Declined", actorId, n.Length > 1000 ? n[..1000] : n);
            return CustomerChangeResponse.Ok(new { id, status = "Declined" }, "Request declined.");
        });

        public Task<CustomerChangeResponse> CancelAsync(TransferCaller caller, int id) => Guard(async () =>
        {
            if (caller.UserId is not int actorId) return CustomerChangeResponse.Bad(NoUserMessage);
            var rec = await LoadVisibleAsync(caller, id);
            if (rec == null) return CustomerChangeResponse.NotFound("Customer change not found.");
            if (rec.RequestedById != actorId) return CustomerChangeResponse.Forbidden("Only the person who asked can withdraw the request.");
            await _repo.CloseRequestAsync(id, "Cancelled", actorId, "Withdrawn by the requester");
            return CustomerChangeResponse.Ok(new { id, status = "Cancelled" }, "Request withdrawn.");
        });

        private async Task<CustomerChangeRecord?> LoadVisibleAsync(TransferCaller caller, int id)
        {
            if (!CustomerChangeAccess.CanUse(caller) || id <= 0) return null;
            var rec = (await _repo.ListAsync(null, null, null, id)).FirstOrDefault();
            return rec != null && CustomerChangeAccess.CanSee(caller, rec) ? rec : null;
        }

        private async Task<CustomerChangeApplied> ApplyAndMoveDoorsAsync(int bookingId, int newCustomerId, string mode, string? reason, int actorId,
            string? email, int? requestId, DateTime? expectedDate)
        {
            var applied = await _repo.ApplyAsync(bookingId, newCustomerId, mode, reason, actorId, email, requestId, expectedDate);

            // NewCustomer: the people with door access move from the old booking to the new one (the change itself is saved already).
            if (mode == CustomerChangeModes.NewCustomer && applied.NewBookingId is int newId && _doors != null)
            {
                try { applied.DoorAccessMoved = await _doors.MoveBookingAccessAsync(bookingId, newId); }
                catch (Exception)
                {
                    applied.DoorAccessWarning = "The customer was changed, but door access could not be moved to the new booking yet. " +
                                                "Run the door sync's renewals job, or re-add the people on the new booking.";
                }
            }
            return applied;
        }

        private static string AppliedMessage(string mode, CustomerChangeApplied a)
        {
            var parts = new List<string>();
            parts.Add(mode == CustomerChangeModes.NewCustomer
                ? $"Handed over: booking #{a.NewBookingId} starts {a.EffectiveDate:d MMM yyyy} for the new customer"
                : "The booking now belongs to the new customer");
            if (a.InvoicesMoved > 0) parts.Add($"{a.InvoicesMoved} invoice{(a.InvoicesMoved == 1 ? "" : "s")} moved");
            if (a.VoucherCode != null) parts.Add($"journal voucher {a.VoucherCode}");
            if (mode == CustomerChangeModes.NewCustomer) parts.Add("send the new customer their agreement");
            return string.Join("; ", parts) + ".";
        }
    }
}
