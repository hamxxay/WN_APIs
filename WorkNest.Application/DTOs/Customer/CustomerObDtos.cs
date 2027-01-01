namespace WorkNest.Application.DTOs.Customer
{
    /// <summary>
    /// Customer Opening Balance form (CMS customer page, "+ OB", super admin only): the accounts system's own opening balance,
    /// stored in dbo.CustomersVendorsOB by its own procedures. Not the "Opening balance" tab, which posts to the ledger
    /// (<see cref="OpeningEntryTypes"/>).
    /// </summary>
    public static class CustomerObTypes
    {
        public const string Advance = "Advance";
        public const string Bill = "Bill";
    }

    /// <summary>The form. Date is yyyy-MM-dd; Amount is always positive; ProvinceId only for trans type Services.</summary>
    public sealed class CustomerObRequest
    {
        public string? Date { get; set; }
        public string? Type { get; set; }
        public int? TransTypeId { get; set; }
        public int? ProvinceId { get; set; }
        public string? ReferenceNo { get; set; }
        public decimal? Amount { get; set; }
        /// <summary>The branch of the form. Not used when an entry is changed: it keeps its own branch and account.</summary>
        public int? LocationId { get; set; }
    }

    /// <summary>A checked form. Amount is signed as it is stored: an advance is minus, a bill plus.</summary>
    public sealed record CustomerObEntry(DateTime Date, string Type, int TransTypeId, int? ProvinceId, string ReferenceNo, decimal Amount);

    public sealed class CustomerObOption
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>A location the entry can be booked to. MinDate = the day before the company's period starts (also the form's first date).</summary>
    public sealed class CustomerObLocation
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int CompanyId { get; set; }
        public int BranchId { get; set; }
        public DateTime? MinDate { get; set; }
        /// <summary>Receivable account: the one the customer's latest booking here is invoiced on, else the location's own. Null = not set up.</summary>
        public int? AccountId { get; set; }
        public bool HasBooking { get; set; }
    }

    /// <summary>The customer with their accounting record (dbo.CustomersVendors; null until the first invoice or opening balance).</summary>
    public sealed class CustomerObCustomer
    {
        public int Id { get; set; }
        public string? Code { get; set; }
        public string Name { get; set; } = "";
        public int? CustomerVendorId { get; set; }
        public int? DefaultLocationId { get; set; }
    }

    public sealed class CustomerObEntryDto
    {
        public int Id { get; set; }
        public DateTime? Date { get; set; }
        public string? ReferenceNo { get; set; }
        /// <summary>As stored: an advance is minus.</summary>
        public decimal Amount { get; set; }
        public string? Type { get; set; }
        public int? TransTypeId { get; set; }
        public string? TransType { get; set; }
        public int? ProvinceId { get; set; }
        public string? Province { get; set; }
        public string? Branch { get; set; }
        public int? CompanyId { get; set; }
        public DateTime? MinDate { get; set; }
        /// <summary>Why it cannot be changed or deleted any more; null = it can.</summary>
        public string? LockedReason { get; set; }
    }

    public sealed class CustomerObView
    {
        public int CustomerId { get; set; }
        public string? CustomerCode { get; set; }
        public string CustomerName { get; set; } = "";
        public decimal OpeningBalance { get; set; }
        /// <summary>A customer has one advance; the form then offers Bill only.</summary>
        public bool HasAdvance { get; set; }
        /// <summary>Why nothing can be added; null = the form is open.</summary>
        public string? BlockedReason { get; set; }
        public int? DefaultLocationId { get; set; }
        public List<CustomerObLocation> Locations { get; set; } = new();
        public List<CustomerObOption> TransTypes { get; set; } = new();
        public List<CustomerObOption> Provinces { get; set; } = new();
        public List<CustomerObEntryDto> Entries { get; set; } = new();
    }
}
