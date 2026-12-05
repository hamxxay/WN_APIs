using System.Globalization;
using WorkNest.Application.DTOs.Customer;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// Customer opening balance rules (pure; dbo.WN_CustomerOpeningEntries_Post / _Reverse enforce the same in the database):
    /// row checks, posting order, receipts applied to unpaid opening invoices oldest first, over-payment refused (no credit),
    /// the statement with its running balance, and when a row may be reversed.
    /// </summary>
    public static class OpeningBalanceRules
    {
        public const int MaxRows = 100;
        public const int MaxDescription = 300;
        public const string ReverseReceiptFirst = "Reverse the receipt first.";
        private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");

        public static string Pkr(decimal v) => "PKR " + v.ToString("N0", En);

        private static string AsOf(DateTime d) => d.ToString("d MMM yyyy", En);

        /// <summary>Same wording as the procedure's refusal.</summary>
        public static string OverPaymentMessage(decimal amount, decimal owed, DateTime asOf) =>
            $"The receipt of {Pkr(amount)} is more than the {Pkr(owed)} still owed on this customer's opening invoices dated on or before {AsOf(asOf)}. Enter at most {Pkr(owed)}.";

        /// <summary>Same wording as the procedure's refusal.</summary>
        public static string NothingOwedMessage(DateTime asOf) =>
            $"Nothing is owed on this customer's opening invoices dated on or before {AsOf(asOf)}, so there is nothing to receive. Add the Service Fee or Security rows first.";

        // ── Checks ────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Every row of the form checked on its own. Errors carry the row's index; an error with index -1 is about the whole
        /// request (no rows, too many). The rows returned are the good ones, trimmed and with the type code.
        /// </summary>
        public static (List<OpeningRow> Rows, List<OpeningRowError> Errors) Validate(OpeningPostRequest? request, DateTime today, ISet<int> locationIds)
        {
            var rows = new List<OpeningRow>();
            var errors = new List<OpeningRowError>();
            var input = request?.Rows;
            if (input == null || input.Count == 0) { errors.Add(new(-1, "Add at least one row.")); return (rows, errors); }
            if (input.Count > MaxRows) { errors.Add(new(-1, $"At most {MaxRows} rows can be saved at once.")); return (rows, errors); }

            for (var i = 0; i < input.Count; i++)
            {
                var (row, error) = Check(i, input[i], today, locationIds);
                if (error != null) errors.Add(new(i, error));
                else rows.Add(row!);
            }
            return (rows, errors);
        }

        private static (OpeningRow? Row, string? Error) Check(int index, OpeningRowRequest? r, DateTime today, ISet<int> locationIds)
        {
            if (r == null) return (null, "This row is empty.");
            var dateText = r.Date?.Trim();
            if (string.IsNullOrEmpty(dateText)) return (null, "Enter the date.");
            if (dateText.Length > 10) dateText = dateText[..10];   // "2026-08-01T00:00:00" from a date picker
            if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return (null, "The date must look like 2026-08-31.");
            if (date.Date > today.Date) return (null, "The date cannot be in the future.");
            if (date.Year < 1900) return (null, "The date is too far in the past.");
            var type = OpeningEntryTypes.Normalize(r.Type);
            if (type == null) return (null, "Choose the type: Service Fee, Security or Receipt.");
            var description = r.Description?.Trim();
            if (string.IsNullOrEmpty(description)) return (null, "Enter a description.");
            if (description.Length > MaxDescription) return (null, $"The description can be at most {MaxDescription} characters.");
            if (r.Amount is not { } amount || amount <= 0) return (null, "The amount must be more than zero.");
            if (amount != Math.Round(amount, 2)) return (null, "The amount can have at most 2 decimals.");
            if (amount > 999_999_999_999m) return (null, "The amount is too large.");
            if (r.LocationId is not { } loc || !locationIds.Contains(loc)) return (null, "Choose the location.");
            int? cash = null;
            if (type == OpeningEntryTypes.Receipt)
            {
                if (r.CashAccountId is not { } c || c <= 0) return (null, "Choose the cash or bank account the receipt was paid into.");
                cash = c;
            }
            return (new OpeningRow(index, date.Date, description, type, amount, cash, loc), null);
        }

        // ── Order ─────────────────────────────────────────────────────────────────────────────────────────────

        private static int Rank(string type) => type switch
        {
            OpeningEntryTypes.ServiceFee => 0,
            OpeningEntryTypes.Security => 1,
            _ => 2
        };

        /// <summary>Posting order: by date; on one date Service Fee, then Security, then Receipt (a receipt can pay that day's charges); then form order.</summary>
        public static List<OpeningRow> Order(IEnumerable<OpeningRow> rows) =>
            rows.OrderBy(r => r.Date).ThenBy(r => Rank(r.Type)).ThenBy(r => r.Index).ToList();

        // ── Receipts ──────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A receipt applied to the unpaid opening invoices dated on or before it (asOf = the receipt's date), oldest first
        /// (date, then row id). More than what they owe is refused (no credit is made): the allocation is then empty and the
        /// error says how much is owed.
        /// </summary>
        public static (List<OpeningAllocation> Allocations, string? Error) Allocate(IReadOnlyList<OpenOpeningInvoice> open, decimal amount, DateTime asOf)
        {
            var unpaid = open.Where(o => o.Balance > 0 && o.Date.Date <= asOf.Date).OrderBy(o => o.Date).ThenBy(o => o.EntryId).ToList();
            var owed = unpaid.Sum(o => o.Balance);
            if (owed <= 0) return (new(), NothingOwedMessage(asOf));
            if (amount > owed) return (new(), OverPaymentMessage(amount, owed, asOf));
            var result = new List<OpeningAllocation>();
            var left = amount;
            foreach (var o in unpaid)
            {
                if (left <= 0) break;
                var take = Math.Min(left, o.Balance);
                result.Add(new(o.InvoiceId, o.InvoiceNumber, take));
                left -= take;
            }
            return (result, null);
        }

        /// <summary>
        /// The batch simulated in posting order on top of what is already owed: each charge adds an invoice, each receipt pays
        /// oldest first. Errors (over-payments) carry the row index. Owed = what is left after the batch.
        /// </summary>
        public static (List<OpeningRowError> Errors, decimal Owed) Plan(IReadOnlyList<OpenOpeningInvoice> existing, IEnumerable<OpeningRow> ordered)
        {
            var open = existing.Where(o => o.Balance > 0).ToList();
            var errors = new List<OpeningRowError>();
            var next = 1;
            var lastId = open.Count == 0 ? 0 : open.Max(o => o.EntryId);
            foreach (var row in ordered)
            {
                if (OpeningEntryTypes.IsCharge(row.Type))
                {
                    open.Add(new OpenOpeningInvoice(-next, $"row {row.Index + 1}", row.Date, lastId + next, row.Amount));
                    next++;
                    continue;
                }
                // Only what is dated on or before the receipt can be paid by it.
                var (alloc, error) = Allocate(open, row.Amount, row.Date);
                if (error != null) { errors.Add(new(row.Index, error)); continue; }
                foreach (var a in alloc)
                {
                    var i = open.FindIndex(o => o.InvoiceId == a.InvoiceId);
                    open[i] = open[i] with { Balance = open[i].Balance - a.Amount };
                }
                open.RemoveAll(o => o.Balance <= 0);
            }
            return (errors, open.Sum(o => o.Balance));
        }

        // ── Statement ─────────────────────────────────────────────────────────────────────────────────────────

        public static OpeningBalanceView Statement(IEnumerable<OpeningEntryRecord> records)
        {
            var view = new OpeningBalanceView();
            decimal running = 0;
            foreach (var r in records.OrderBy(r => r.EntryDate).ThenBy(r => Rank(r.EntryType)).ThenBy(r => r.Id))
            {
                var isCharge = OpeningEntryTypes.IsCharge(r.EntryType);
                var reversed = r.ReversedOn.HasValue;
                if (!reversed)
                {
                    if (isCharge) { running += r.Amount; view.TotalCharged += r.Amount; }
                    else { running -= r.Amount; view.TotalReceived += r.Amount; }
                    if (isCharge && !r.InvoiceCancelled) view.StillOwed += Math.Max(0, r.InvoiceGrandTotal - r.InvoicePaidTotal);
                }
                var block = ReverseBlock(r);
                view.Entries.Add(new OpeningEntryDto
                {
                    Id = r.Id,
                    Date = r.EntryDate.Date,
                    Description = r.Description,
                    Type = r.EntryType,
                    TypeLabel = OpeningEntryTypes.Label(r.EntryType),
                    Amount = r.Amount,
                    Charge = isCharge ? r.Amount : null,
                    Received = isCharge ? null : r.Amount,
                    Balance = running,
                    LocationId = r.LocationId,
                    LocationName = r.LocationName,
                    InvoiceId = r.InvoiceId,
                    InvoiceNumber = r.InvoiceNumber,
                    InvoiceStatus = r.InvoiceStatus,
                    InvoiceBalance = isCharge && r.InvoiceId.HasValue ? Math.Max(0, r.InvoiceGrandTotal - r.InvoicePaidTotal) : null,
                    ReceiptCodes = r.ReceiptCodes,
                    CashAccountId = r.CashAccountId,
                    CashAccountName = r.CashAccountName,
                    CreatedBy = r.CreatedBy,
                    CreatedOn = r.CreatedOn,
                    IsReversed = reversed,
                    ReversedOn = r.ReversedOn,
                    ReversedBy = r.ReversedBy,
                    ReversalVoucherId = r.ReversalVoucherId,
                    CanReverse = block == null,
                    ReverseBlockedReason = reversed ? null : block
                });
            }
            view.StatementBalance = running;
            return view;
        }

        // ── Reversal ──────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Why the row cannot be reversed, or null. A charge whose invoice has payments needs its receipt reversed first.</summary>
        public static string? ReverseBlock(OpeningEntryRecord r)
        {
            if (r.ReversedOn is { } on) return $"This row was already reversed on {on.ToString("d MMM yyyy", En)}.";
            if (OpeningEntryTypes.IsCharge(r.EntryType) && (r.InvoicePaidTotal > 0 || r.InvoiceHasActiveReceipts)) return ReverseReceiptFirst;
            return null;
        }
    }
}
