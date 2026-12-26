using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Announcement;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Tells a sales executive's sales manager (WN_Users.ManagerId) that something waits for their approval: an in-app alert
    /// (the app and the CMS bell) and an e-mail with a link to the CMS page. Best effort: it never fails the request that called it.
    /// </summary>
    public interface IManagerAlerts
    {
        /// <param name="executiveUserId">The sales executive who asked.</param>
        /// <param name="title">Short headline ("Rent schedule change needs your approval").</param>
        /// <param name="body">One or two sentences; the executive's name is not added for you.</param>
        /// <param name="cmsPath">The CMS page to open, e.g. "/admin/rent-schedule-changes".</param>
        Task NotifyManagerAsync(int executiveUserId, string title, string body, string cmsPath);

        /// <summary>The user's display name, or null.</summary>
        Task<string?> NameOfAsync(int userId);
    }

    public sealed class ManagerAlerts : IManagerAlerts
    {
        private readonly IDbRepository _db;
        private readonly IAnnouncementService _announcements;
        private readonly IEmailService _email;
        private readonly IConfiguration? _config;

        public ManagerAlerts(IDbRepository db, IAnnouncementService announcements, IEmailService email, IConfiguration? config = null)
        {
            _db = db;
            _announcements = announcements;
            _email = email;
            _config = config;
        }

        public async Task NotifyManagerAsync(int executiveUserId, string title, string body, string cmsPath)
        {
            try
            {
                var map = await _db.GetUserManagerMapAsync(new[] { executiveUserId });
                if (map == null || !map.TryGetValue(executiveUserId, out var mgr) || mgr.ManagerId is not > 0) return;
                int managerId = mgr.ManagerId.Value;

                try
                {
                    await _announcements.CreateAnnouncementAsync(new CreateAnnouncementRequest
                    {
                        Title = title, Body = body, Type = "Alert", TargetScope = "CustomList", CustomUserIds = new List<int> { managerId }
                    }, executiveUserId);
                }
                catch (Exception) { /* the in-app alert is best effort */ }

                var manager = await _db.GetUserByIdAsync(managerId);
                var to = manager != null && manager.TryGetValue("Email", out var em) ? em?.ToString() : null;
                if (string.IsNullOrWhiteSpace(to)) return;
                string link = ApprovalEmail.BaseUrl(_config?["Approvals:CmsBaseUrl"]) + cmsPath;
                string html = $"<div style='font-family:Arial,sans-serif;max-width:600px'><h2>{E(title)}</h2><p>{E(body)}</p>" +
                              $"<p><a href='{E(link)}'>Open in WorkNest</a></p></div>";
                await _email.SendTypedEmailAsync(EmailTypes.ManagerApproval, to, $"[WorkNest] {title}", html, "WorkNest");
            }
            catch (Exception) { /* notifications never fail the request */ }
        }

        public async Task<string?> NameOfAsync(int userId)
        {
            try
            {
                var u = await _db.GetUserByIdAsync(userId);
                if (u == null) return null;
                foreach (var key in new[] { "Name", "FullName" })
                    if (u.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v?.ToString())) return v!.ToString();
                return null;
            }
            catch (Exception) { return null; }
        }

        private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    }
}
