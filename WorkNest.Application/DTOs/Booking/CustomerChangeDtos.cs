namespace WorkNest.Application.DTOs.Booking
{
    /// <summary>The two ways a booking changes customer (BCC_01).</summary>
    public static class CustomerChangeModes
    {
        /// <summary>The same booking, with everything on it, moves to the other customer (wrong customer, rename, takeover).</summary>
        public const string Edit = "Edit";
        /// <summary>The space is handed over on the next billing-period start: the old booking ends, a new one starts for the new customer.</summary>
        public const string NewCustomer = "NewCustomer";

        public static string? Normalize(string? mode) =>
            string.Equals(mode?.Trim(), Edit, StringComparison.OrdinalIgnoreCase) ? Edit
            : string.Equals(mode?.Trim(), NewCustomer, StringComparison.OrdinalIgnoreCase) ? NewCustomer
            : null;
    }

    /// <summary>POST api/booking-customer-changes.</summary>
    public class CustomerChangeSubmitRequest
    {
        public int BookingId { get; set; }
        public int NewCustomerId { get; set; }
        /// <summary>Edit | NewCustomer.</summary>
        public string Mode { get; set; } = "";
        public string? Reason { get; set; }
    }

    /// <summary>POST api/booking-customer-changes/{id}/decline.</summary>
    public class CustomerChangeDecisionRequest
    {
        public string? Note { get; set; }
    }

    /// <summary>One invoice the change moves (and what the old customer still owes on it in the customer ledger).</summary>
    public class CustomerChangeInvoice
    {
        public int InvoiceId { get; set; }
        public string? InvoiceNumber { get; set; }
        public DateTime? PeriodStart { get; set; }
        public DateTime? PeriodEnd { get; set; }
        public decimal GrandTotal { get; set; }
        public decimal PaidTotal { get; set; }
        public decimal Balance { get; set; }
        /// <summary>Moved by the journal voucher (0 = not posted to the ledger, or nothing owed).</summary>
        public decimal LedgerAmount { get; set; }
        public bool Cancelled { get; set; }
    }

    /// <summary>What a customer change would do (dbo.WN_BookingCustomerChange_Run, preview). <see cref="Error"/> set = it cannot be done.</summary>
    public class CustomerChangePreview
    {
        public string? Error { get; set; }
        public int BookingId { get; set; }
        public string? SpaceName { get; set; }
        public int? LocationId { get; set; }
        public string Mode { get; set; } = "";
        /// <summary>NewCustomer: the handover date (the day after the last invoiced period). Null for Edit.</summary>
        public DateTime? EffectiveDate { get; set; }
        public DateTime? BookingStartOn { get; set; }
        public DateTime? BookingEndOn { get; set; }
        public int? OldCustomerId { get; set; }
        public string? OldCustomerCode { get; set; }
        public string? OldCustomerName { get; set; }
        public string? OldCustomerEmail { get; set; }
        public int NewCustomerId { get; set; }
        public string? NewCustomerCode { get; set; }
        public string? NewCustomerName { get; set; }
        public string? NewCustomerEmail { get; set; }
        public int InvoicesMoved { get; set; }
        public decimal BalanceMoved { get; set; }
        public decimal LedgerMoved { get; set; }
        public decimal DepositMoved { get; set; }
        public decimal TransferCreditMoved { get; set; }
        public int EmployeeCount { get; set; }
        public int AgreementCount { get; set; }
        public bool NewCustomerHasLedgerAccount { get; set; }
        /// <summary>Set by the API: this caller's change waits for the sales manager.</summary>
        public bool RequiresApproval { get; set; }
        public List<CustomerChangeInvoice> Invoices { get; set; } = new();
    }

    /// <summary>The change applied.</summary>
    public class CustomerChangeApplied
    {
        public int ChangeId { get; set; }
        public int BookingId { get; set; }
        public int? NewBookingId { get; set; }
        public int? VoucherId { get; set; }
        public string? VoucherCode { get; set; }
        public DateTime? EffectiveDate { get; set; }
        public int InvoicesMoved { get; set; }
        public decimal LedgerMoved { get; set; }
        public decimal DepositMoved { get; set; }
        public int EmployeesMoved { get; set; }
        /// <summary>Door-access people moved to the new booking (NewCustomer).</summary>
        public int DoorAccessMoved { get; set; }
        /// <summary>Set when the change was saved but the door access could not be moved (the change itself stands).</summary>
        public string? DoorAccessWarning { get; set; }
    }

    /// <summary>POST api/booking-customer-changes: applied now, or a request waiting for the sales manager.</summary>
    public class CustomerChangeSubmitResult
    {
        /// <summary>Applied | Pending.</summary>
        public string Status { get; set; } = "";
        public int ChangeId { get; set; }
        public CustomerChangeApplied? Applied { get; set; }
    }

    /// <summary>A row of dbo.WN_BookingCustomerChanges (request or history).</summary>
    public class CustomerChangeRecord
    {
        public int Id { get; set; }
        public int BookingId { get; set; }
        public int? NewBookingId { get; set; }
        public string Mode { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime? EffectiveDate { get; set; }
        public string? Reason { get; set; }
        public int? LocationId { get; set; }
        public string? LocationName { get; set; }
        public string? SpaceName { get; set; }
        public int? OldCustomerId { get; set; }
        public string? OldCustomerCode { get; set; }
        public string? OldCustomerName { get; set; }
        public int NewCustomerId { get; set; }
        public string? NewCustomerCode { get; set; }
        public string? NewCustomerName { get; set; }
        public int? RequestedById { get; set; }
        public string? RequestedByName { get; set; }
        public DateTime RequestedAt { get; set; }
        public int? DecidedById { get; set; }
        public string? DecidedByName { get; set; }
        public DateTime? DecidedAt { get; set; }
        public string? DecisionNote { get; set; }
        public DateTime? AppliedAt { get; set; }
        public int? VoucherId { get; set; }
        public string? VoucherCode { get; set; }
        public int? InvoicesMoved { get; set; }
        public decimal? BalanceMoved { get; set; }
        public decimal? DepositMoved { get; set; }
        public int? EmployeesMoved { get; set; }
    }

    /// <summary>A customer to pick as the new customer.</summary>
    public class CustomerChangeCustomerOption
    {
        public int Id { get; set; }
        public string? Code { get; set; }
        public string? FullName { get; set; }
        public string? Company { get; set; }
        public string? Email { get; set; }
        public string? PhoneNumber { get; set; }
        public int? UserId { get; set; }
        public bool IsActive { get; set; }
    }

    /// <summary>A rule of the customer change refused the request (the procedure's own message; nothing was saved).</summary>
    public sealed class CustomerChangeRuleException : Exception
    {
        public CustomerChangeRuleException(string message) : base(message) { }
    }

    /// <summary>BCC_01 has not been run on this database.</summary>
    public sealed class CustomerChangeNotInstalledException : Exception
    {
        public const string DbUpdateMessage = "Database update needed: run the script BCC_01_booking_customer_change.";
        public CustomerChangeNotInstalledException(Exception inner) : base(DbUpdateMessage, inner) { }
    }
}
