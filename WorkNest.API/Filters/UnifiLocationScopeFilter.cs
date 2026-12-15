using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using WorkNest.API.Extensions;
using WorkNest.Application.Interfaces;

namespace WorkNest.API.Filters
{
    /// <summary>Marks a UniFi endpoint that any staff member may call, whatever their location (e.g. the scope check itself).</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class AnyUnifiLocationAttribute : Attribute { }

    /// <summary>
    /// The UniFi network belongs to the locations saved on Network Overview (WN_UNIFI_Settings "LocationIds").
    /// Admins and sales executives with none of those locations get 403; super admins always pass. While no
    /// location is saved, everyone passes (as before).
    /// </summary>
    public sealed class UnifiLocationScopeFilter : IAsyncActionFilter
    {
        private readonly IUnifiService _unifi;
        public UnifiLocationScopeFilter(IUnifiService unifi) => _unifi = unifi;

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var user = context.HttpContext.User;
            var any = context.ActionDescriptor.EndpointMetadata.OfType<AnyUnifiLocationAttribute>().Any();
            var siteId = context.HttpContext.Request.Query["site"].ToString();
            if (!any && siteId != "")
            {
                // ?site= : the pages of one site, for the people of the locations that site serves.
                if (!_unifi.UseSite(siteId))
                {
                    context.Result = _unifi.GetSites().Count == 0
                        ? new ObjectResult(new { error = "The network is still being read. Try again in a minute." }) { StatusCode = StatusCodes.Status503ServiceUnavailable }
                        : new NotFoundObjectResult(new { error = "This site is not on the network." });
                    return;
                }
                var network = context.HttpContext.RequestServices.GetRequiredService<INetworkDashboardService>();
                if (!UnifiScope.AllowsSite(await network.GetSiteLocationsAsync(false), siteId, user))
                {
                    context.Result = new ObjectResult(new { error = "The network belongs to another location." }) { StatusCode = StatusCodes.Status403Forbidden };
                    return;
                }
                await next();
                return;
            }
            if (user.IsLocationBoundRole()
                && !user.IsNetworkEngineer()
                && !any
                && !await UnifiScope.AllowsAsync(_unifi, user))
            {
                context.Result = new ObjectResult(new { error = "The network belongs to another location." }) { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }
            await next();
        }
    }

    public static class UnifiScope
    {
        /// <summary>True when the user may see this site (super admin, network engineer, a site of every location, or a shared location).</summary>
        public static bool AllowsSite(WorkNest.Application.DTOs.Dashboard.UnifiSiteLocationsDto sites, string siteId, System.Security.Claims.ClaimsPrincipal user)
        {
            var site = sites.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (site == null) return false;
            if (!user.IsLocationBoundRole() || user.IsNetworkEngineer() || site.EveryLocation) return true;
            return user.GetLocationIds().Any(site.LocationIds.Contains);
        }

        /// <summary>True when the user may see the UniFi network (super admin, no location saved, or a shared location).</summary>
        public static async Task<bool> AllowsAsync(IUnifiService unifi, System.Security.Claims.ClaimsPrincipal user)
        {
            if (!user.IsLocationBoundRole() || user.IsNetworkEngineer()) return true;
            var networkLocations = await unifi.GetLocationIdsAsync();
            if (networkLocations.Count == 0) return true;
            return user.GetLocationIds().Any(networkLocations.Contains);
        }
    }
}
