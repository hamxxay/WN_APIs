using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkNest.Application.Services.CombinedInvoices;

namespace WorkNest.Application.Interfaces
{
    /// <summary>One booking's share of a combined invoice (a WN_InvoiceBookings row, script CMB_01), for the PDF and the booking pages.</summary>
    public sealed class InvoiceBookingShareDto
    {
        public int InvoiceId { get; set; }
        public int BookingId { get; set; }
        public int SortOrder { get; set; }
        /// <summary>The booking's space (WN_Bookings.SpaceId); a multi-room booking shows its first room here.</summary>
        public string? SpaceName { get; set; }
        public DateTime PeriodStart { get; set; }
        public DateTime PeriodEnd { get; set; }
        public decimal Rent { get; set; }
        public decimal Discount { get; set; }
        public decimal OfferDiscount { get; set; }
        public decimal ServiceCharge { get; set; }
        public decimal RoomRentExclTax { get; set; }
        public decimal Tax { get; set; }
        public decimal TransferCredit { get; set; }
        public decimal Total { get; set; }
        public int? RentAccountId { get; set; }
        public int? ServicesIncomeId { get; set; }
        public int? SalesTaxId { get; set; }
    }

    /// <summary>
    /// Combined invoices (Tasks/combined_invoice_build_plan.md 2.2): the inputs of <see cref="CombinedInvoiceRules"/> and the share rows.
    /// Every read checks the catalog first, so the API keeps working before the CMB scripts have run.
    /// </summary>
    public interface ICombinedInvoiceRepository
    {
        /// <summary>True when CMB_01 and CMB_02 have run: WN_InvoiceBookings, WN_vw_InvoiceBookings, WN_InvoiceLines.BookingId and
        /// WN_Customers.KeepInvoicesSeparate exist. A yes is kept, a no is checked again every minute.</summary>
        Task<bool> IsSetUpAsync(CancellationToken ct = default);

        /// <summary>The system switch: WN_BillingSettings CombineInvoices is 'true' (or '1'). False when the row is missing.</summary>
        Task<bool> IsSwitchOnAsync(CancellationToken ct = default);

        /// <summary>The switch and the customer's "keep invoices separate" option (false when the customer or the column is missing).</summary>
        Task<CombineSettings> GetSettingsAsync(string? customerCode, CancellationToken ct = default);

        /// <summary>
        /// The rules' inputs for <paramref name="bookingId"/>: that booking (always, whatever its state) and every running booking of
        /// its customer at any location (active status, not deleted, not a day pass, EndOn after <paramref name="today"/>), read in one query.
        /// Empty when the booking does not exist.
        /// </summary>
        Task<IReadOnlyList<CombineCandidate>> GetCandidatesAsync(int bookingId, DateTime today, CancellationToken ct = default);

        /// <summary>
        /// For the super admin preview: the rules' inputs for every running monthly booking (as <see cref="GetCandidatesAsync"/> reads them) of
        /// each customer with two or more, with the customer's name, location, space and "keep invoices separate" option. Read only. Works
        /// before the CMB scripts have run: the option then reads false and the receivable account is found as CMB_00 finds it.
        /// </summary>
        Task<IReadOnlyList<CombinePreviewRow>> GetPreviewRowsAsync(DateTime today, CancellationToken ct = default);

        /// <summary>The invoice's share rows in SortOrder; empty for an ordinary invoice or before CMB_01.</summary>
        Task<IReadOnlyList<InvoiceBookingShareDto>> GetSharesAsync(int invoiceId, CancellationToken ct = default);

        /// <summary>True when the invoice has share rows.</summary>
        Task<bool> IsCombinedAsync(int invoiceId, CancellationToken ct = default);
    }
}
