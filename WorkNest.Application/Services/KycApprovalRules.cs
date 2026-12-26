using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Common.Constants;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Who may verify or reject a KYC document. A document a sales executive uploaded waits (Under Review) for that executive's
    /// sales manager (WN_Users.ManagerId). Admins and super admins may decide any document, so documents uploaded by an admin or by
    /// an executive with no manager never get stuck.
    /// </summary>
    public static class KycApprovalRules
    {
        public const string NotYourExecutive =
            "Only the sales manager of the sales executive who uploaded this document, or an admin, can verify or reject it.";

        /// <summary>The list's KYC Status values, in the order the filter shows them.</summary>
        public static readonly IReadOnlyList<string> Statuses = new[] { "Not Uploaded", "Under Review", "Action Required", "Verified" };

        /// <summary>True when a caller with this role and id may decide a document whose uploader's manager is uploaderManagerId.</summary>
        public static bool CanDecide(string? callerRole, int? callerUserId, int? uploaderManagerId) =>
            Roles.IsAdminRole(callerRole ?? "")
            || (Roles.IsSalesManager(callerRole) && callerUserId is > 0 && uploaderManagerId == callerUserId);

        /// <summary>The KYC Status filter value as the list writes it (case ignored), or null for "all" / an unknown value.</summary>
        public static string? NormaliseStatus(string? status) =>
            string.IsNullOrWhiteSpace(status) ? null
            : Statuses.FirstOrDefault(s => string.Equals(s, status.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
