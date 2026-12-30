using System;
using System.Linq;
using System.Security.Claims;
using WorkNest.Common.Constants;

namespace WorkNest.API.Extensions
{
    public static class ClaimsPrincipalExtensions
    {
        public static int? GetLocationId(this ClaimsPrincipal user)
        {
            if (user == null) return null;

            foreach (var claimType in new[] { "location_id", "LocationId", "locationId", ClaimTypes.GroupSid })
            {
                var val = user.FindFirst(claimType)?.Value;
                if (!string.IsNullOrWhiteSpace(val) && int.TryParse(val, out var id))
                {
                    return id;
                }
            }
            return null;
        }

        /// <summary>All locations the user is assigned to (location_ids claim), falling back to the single location_id.</summary>
        public static System.Collections.Generic.List<int> GetLocationIds(this ClaimsPrincipal user)
        {
            var ids = new System.Collections.Generic.List<int>();
            var csv = user?.FindFirst("location_ids")?.Value;
            if (!string.IsNullOrWhiteSpace(csv))
                foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (int.TryParse(part, out var id) && id > 0 && !ids.Contains(id)) ids.Add(id);
            var primary = user?.GetLocationId();
            if (primary is > 0 && !ids.Contains(primary.Value)) ids.Insert(0, primary.Value);
            return ids;
        }

        /// <summary>
        /// Locations a list should cover. Location-bound users: the requested one if it is theirs, otherwise all
        /// of theirs. Everyone else: the requested one (null = all locations).
        /// </summary>
        public static System.Collections.Generic.List<int?> ScopedLocations(this ClaimsPrincipal user, int? requested)
        {
            if (user?.Identity?.IsAuthenticated == true && user.IsLocationBoundRole())
            {
                var allowed = user.GetLocationIds();
                if (allowed.Count == 0) return new System.Collections.Generic.List<int?> { -1 }; // matches nothing
                if (requested is > 0 && allowed.Contains(requested.Value)) return new System.Collections.Generic.List<int?> { requested };
                return allowed.Select(x => (int?)x).ToList();
            }
            return new System.Collections.Generic.List<int?> { requested };
        }

        public static string GetRole(this ClaimsPrincipal user)
        {
            if (user == null) return Roles.General;

            var roleClaim = user.FindFirst(ClaimTypes.Role)?.Value
                         ?? user.FindFirst("role")?.Value;

            if (string.IsNullOrWhiteSpace(roleClaim)) return Roles.General;

            if (Roles.ReverseMap.ContainsKey(roleClaim.ToLowerInvariant()))
            {
                return roleClaim.ToLowerInvariant();
            }

            if (int.TryParse(roleClaim, out var roleId))
            {
                return Roles.MapRole(roleId);
            }

            return roleClaim;
        }

        public static bool IsSuperAdmin(this ClaimsPrincipal user)
        {
            return Roles.IsSuperAdmin(user.GetRole());
        }

        /// <summary>
        /// Super admin only: the one role that may see machine-admin users (device admins) on the access machines.
        /// </summary>
        public static bool CanSeeMachineAdmins(this ClaimsPrincipal user) =>
            user.IsSuperAdmin() || user.IsInRole("super_admin") || user.IsInRole("SuperAdmin");

        /// <summary>
        /// Admin or super admin.
        /// </summary>
        public static bool IsAdminOrSuperAdmin(this ClaimsPrincipal user)
        {
            return user.IsInRole("admin") || user.IsInRole("Admin") || user.IsInRole("super_admin") || user.IsInRole("SuperAdmin")
                   || user.IsSuperAdmin() || user.GetRole() == "admin";
        }

        public static bool IsLocationBoundRole(this ClaimsPrincipal user)
        {
            return Roles.IsLocationBoundRole(user.GetRole());
        }

        /// <summary>
        /// Branch routing of tour inquiries and complaints: location-bound users see their locations (location_id +
        /// location_ids) plus the items without a branch; everyone else (super admin, CEO) sees everything.
        /// </summary>
        public static WorkNest.Application.Helpers.BranchScope GetBranchScope(this ClaimsPrincipal user) =>
            user?.Identity?.IsAuthenticated == true && user.IsLocationBoundRole()
                ? WorkNest.Application.Helpers.BranchScope.Bound(user.GetLocationIds())
                : WorkNest.Application.Helpers.BranchScope.Everything;

        /// <summary>
        /// The CEO: read-only, every location (not location-bound, like a super admin), but only the endpoints marked
        /// [CeoAllowed] (CeoAccessFilter answers 403 everywhere else). Not staff.
        /// </summary>
        public static bool IsCeo(this ClaimsPrincipal user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            return user.IsInRole(Roles.Ceo) || Roles.IsCeo(user.GetRole());
        }

        /// <summary>
        /// The Sales Manager: read-only, limited to the locations a Super Admin assigned (location_id + location_ids,
        /// like an admin), and only the endpoints marked [SalesManagerAllowed] (SalesManagerAccessFilter answers 403
        /// everywhere else). Not staff.
        /// </summary>
        public static bool IsSalesManager(this ClaimsPrincipal user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            return user.IsInRole(Roles.SalesManager) || Roles.IsSalesManager(user.GetRole());
        }

        /// <summary>
        /// The Access Officer: door access by CNIC only, limited to the locations a Super Admin assigned (location_id +
        /// location_ids, like a Sales Manager), and only the endpoints marked [AccessOfficerAllowed]
        /// (AccessOfficerAccessFilter answers 403 everywhere else). Not staff.
        /// </summary>
        public static bool IsAccessOfficer(this ClaimsPrincipal user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            return user.IsInRole(Roles.AccessOfficer) || Roles.IsAccessOfficer(user.GetRole());
        }

        /// <summary>
        /// The Network Engineer: full access to network pages, limited to the locations a Super Admin assigned
        /// (location_id + location_ids), and only the endpoints marked [NetworkEngineerAllowed]
        /// (NetworkEngineerAccessFilter answers 403 everywhere else). Not staff.
        /// </summary>
        public static bool IsNetworkEngineer(this ClaimsPrincipal user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            return user.IsInRole(Roles.NetworkEngineer) || Roles.IsNetworkEngineer(user.GetRole());
        }

        /// <summary>
        /// The Receptionist: front-desk staff limited to the locations a Super Admin assigned (location_id + location_ids),
        /// and only the endpoints marked [ReceptionistAllowed] (ReceptionistAccessFilter answers 403 everywhere else).
        /// Counts as staff (the staff-only endpoints list the role), but never sees another location's data.
        /// </summary>
        public static bool IsReceptionist(this ClaimsPrincipal user)
        {
            if (user?.Identity?.IsAuthenticated != true) return false;
            return user.IsInRole(Roles.Receptionist) || user.IsInRole("Receptionist") || Roles.IsReceptionist(user.GetRole());
        }

        /// <summary>
        /// Staff = admin, super admin, sales executive, receptionist (same role names as the [Authorize] attributes).
        /// Customers (role "general") are not staff.
        /// </summary>
        public static bool IsStaff(this ClaimsPrincipal user)
        {
            if (user == null) return false;
            return user.IsInRole("admin") || user.IsInRole("Admin") || user.IsInRole("super_admin") || user.IsInRole("SuperAdmin")
                   || user.IsInRole("sales_executive") || user.IsInRole("SalesExecutive") || user.IsInRole("receptionist") || user.IsInRole("Receptionist");
        }

        /// <summary>Any CMS role: staff (above) plus CEO, sales manager, access officer and network engineer. Customers are not.</summary>
        public static bool IsAnyStaff(this ClaimsPrincipal user) =>
            user.IsStaff() || user.IsCeo() || user.IsSalesManager() || user.IsAccessOfficer() || user.IsNetworkEngineer();

        /// <summary>
        /// The signed-in user's email, taken ONLY from the JWT (never from a client header such as x-user-email).
        /// </summary>
        public static string? GetEmail(this ClaimsPrincipal user)
        {
            if (user == null || user.Identity?.IsAuthenticated != true) return null;
            var email = user.FindFirst(ClaimTypes.Email)?.Value ?? user.FindFirst("email")?.Value;
            return string.IsNullOrWhiteSpace(email) ? null : email;
        }
    }
}
