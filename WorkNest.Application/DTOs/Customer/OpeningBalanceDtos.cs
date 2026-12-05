namespace WorkNest.Application.DTOs.Customer
{
    /// <summary>
    /// Customer opening balance (CMS customer page, "Opening balance" tab, super admin only): past transactions from before
    /// WorkNest, each posted to the ledger. Database: Database/Customers/COB_01..COB_03 (dbo.WN_CustomerOpeningEntries).
    /// </summary>
    public static class OpeningEntryTypes
    {
        public const string ServiceFee = "ServiceFee";
        public const string Security = "Security";
        public const string Receipt = "Receipt";

        public static bool IsCharge(string? type) => type == ServiceFee || type == Security;

        /// <summary>"ServiceFee" / "Service Fee" / "service_fee" etc. to the stored code; null when not a type.</summary>
        public static string? Normalize(string? type)
        {
            var t = new string((type ?? "").Where(char.IsLetter).ToArray()).ToLowerInvariant();
            return t switch
            {
                "servicefee" => ServiceFee,
                "security" or "securitydeposit" => Security,
                "receipt" => Receipt,
                _ => null
            };
        }

        public static string Label(string? type) => type switch
        {
            ServiceFee => "Service Fee",
            Security => "Security",
            Receipt => "Receipt",
            _ => type ?? ""
        };
    }

    // ── Requests ───────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>One row of the "Add rows" form. Date is yyyy-MM-dd; CashAccountId is required for a Receipt.</summary>
    public sealed class OpeningRowRequest
    {
        public string? Date { get; set; }
        public string? Description { get; set; }
        public string? Type { get; set; }
        public decimal? Amount { get; set; }
        public int? CashAccountId { get; set; }
        public int? LocationId { get; set; }
    }

    public sealed class OpeningPostRequest
    {
        public List<OpeningRowRequest>? Rows { get; set; }
    }

    // ── Rules input / output ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>A checked row. Index = its position in the request (0-based), so results map back to the form.</summary>
    public sealed record OpeningRow(int Index, DateTime Date, string Description, string Type, decimal Amount, int? CashAccountId, int LocationId);

    public sealed record OpeningRowError(int Index, string Message);

    /// <summary>An unpaid opening invoice of the customer (oldest first = Date, then EntryId).</summary>
    public sealed record OpenOpeningInvoice(int InvoiceId, string InvoiceNumber, DateTime Date, int EntryId, decimal Balance);

    public sealed record OpeningAllocation(int InvoiceId, string InvoiceNumber, decimal Amount);

    // ── Repository records ────────────────────────────────────────────────────────────────────────────────────

    public sealed record OpeningCustomerInfo(int CustomerId, string? Code, int? UserId, int? DefaultLocationId);

    /// <summary>A stored row with what it posted (invoice / receipts) and who made or reversed it.</summary>
    public sealed class OpeningEntryRecord
    {
        public int Id { get; set; }
        public DateTime EntryDate { get; set; }
        public string Description { get; set; } = "";
        public string EntryType { get; set; } = "";
        public decimal Amount { get; set; }
        public int LocationId { get; set; }
        public string? LocationName { get; set; }
        public int? InvoiceId { get; set; }
        public string? InvoiceNumber { get; set; }
        public string? InvoiceStatus { get; set; }
        public decimal InvoiceGrandTotal { get; set; }
        public decimal InvoicePaidTotal { get; set; }
        public bool InvoiceCancelled { get; set; }
        /// <summary>Active fee receipts on the invoice (any receipt, not only opening ones).</summary>
        public bool InvoiceHasActiveReceipts { get; set; }
        public string? ReceiptCodes { get; set; }
        public int? CashAccountId { get; set; }
        public string? CashAccountName { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime? CreatedOn { get; set; }
        public DateTime? ReversedOn { get; set; }
        public string? ReversedBy { get; set; }
        public int? ReversalVoucherId { get; set; }
    }

    public sealed record OpeningPostedEntry(int EntryId, string? InvoiceNumber, string? ReceiptCodes);

    public sealed record OpeningReverseResult(int EntryId, string Message, DateTime? ReversedOn, int? ReversalVoucherId);

    // ── Responses ─────────────────────────────────────────────────────────────────────────────────────────────

    public sealed class OpeningLocationDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int? CompanyId { get; set; }
    }

    /// <summary>A statement row. Charge / Received split the amount; Balance runs in the customer's view (positive = owes).</summary>
    public sealed class OpeningEntryDto
    {
        public int Id { get; set; }
        public DateTime Date { get; set; }
        public string Description { get; set; } = "";
        public string Type { get; set; } = "";
        public string TypeLabel { get; set; } = "";
        public decimal Amount { get; set; }
        public decimal? Charge { get; set; }
        public decimal? Received { get; set; }
        public decimal Balance { get; set; }
        public int LocationId { get; set; }
        public string? LocationName { get; set; }
        public int? InvoiceId { get; set; }
        public string? InvoiceNumber { get; set; }
        public string? InvoiceStatus { get; set; }
        /// <summary>Still unpaid on this row's invoice (charges only).</summary>
        public decimal? InvoiceBalance { get; set; }
        public string? ReceiptCodes { get; set; }
        public int? CashAccountId { get; set; }
        public string? CashAccountName { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime? CreatedOn { get; set; }
        public bool IsReversed { get; set; }
        public DateTime? ReversedOn { get; set; }
        public string? ReversedBy { get; set; }
        public int? ReversalVoucherId { get; set; }
        public bool CanReverse { get; set; }
        /// <summary>Why Reverse is not possible ("Reverse the receipt first."), null when it is.</summary>
        public string? ReverseBlockedReason { get; set; }
    }

    public sealed class OpeningBalanceView
    {
        public int CustomerId { get; set; }
        public string? CustomerCode { get; set; }
        /// <summary>False: the customer has no user account, so invoices cannot be made (the form is disabled).</summary>
        public bool HasUserAccount { get; set; }
        public int? DefaultLocationId { get; set; }
        public List<OpeningLocationDto> Locations { get; set; } = new();
        public List<OpeningEntryDto> Entries { get; set; } = new();
        public decimal TotalCharged { get; set; }
        public decimal TotalReceived { get; set; }
        /// <summary>Charged less received over the rows not reversed (the last running balance).</summary>
        public decimal StatementBalance { get; set; }
        /// <summary>What is still unpaid on the opening invoices (also counts receipts made later on the Receipts page).</summary>
        public decimal StillOwed { get; set; }
    }

    /// <summary>The outcome of one form row. Status: "posted", "failed" (this row's error), "invalid" (checks), "skipped" (an earlier row failed).</summary>
    public sealed class OpeningRowResult
    {
        public int Index { get; set; }
        public string Status { get; set; } = "";
        public string Message { get; set; } = "";
        public int? EntryId { get; set; }
        public string? Reference { get; set; }
    }

    public sealed class OpeningPostResult
    {
        public List<OpeningRowResult> Results { get; set; } = new();
        public int Posted => Results.Count(r => r.Status == "posted");
        public bool AllPosted => Results.Count > 0 && Results.All(r => r.Status == "posted");
        public string Message { get; set; } = "";
    }
}
