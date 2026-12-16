using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WorkNest.Application.Interfaces
{
    /// <summary>One row of dbo.WN_BillingSettings.</summary>
    public sealed record BillingSetting(string Key, string? Value, string? Description, DateTime? UpdatedOn);

    /// <summary>
    /// dbo.WN_BillingSettings (the billing job's settings and the combined-invoice switch, Tasks/combined_invoice_build_plan.md 2.8).
    /// </summary>
    public interface IBillingSettingsRepository
    {
        /// <summary>Every setting, by key.</summary>
        Task<IReadOnlyList<BillingSetting>> GetAllAsync(CancellationToken ct = default);

        /// <summary>
        /// Changes an existing setting and writes a WN_AuditLog row (old and new value, who). The row is never created here:
        /// Found is false when the key is missing, and nothing is changed.
        /// </summary>
        Task<(bool Found, string? OldValue)> SetAsync(string key, string value, int? userId, string? userEmail, CancellationToken ct = default);
    }
}
