using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

// Phase 4.5 check on SAC400: a security deposit adjustment on a combined invoice is capped at the booking's share (CMB_65).
// EVERYTHING IS ROLLED BACK: each case runs on one connection inside one transaction that is always rolled back. A refusal under
// XACT_ABORT ends the transaction on the server, so a refusal is always the last step of its case.
// Test data (SAC400, 15 December 2026), set up inside each case only:
//   - booking 598's deposit: invoice 598 (deposit 1,750,000) marked paid, so 598 has 1,750,000 free;
//   - booking 592's deposit: invoice 589 given a 300,000 deposit and marked paid, so 592 has 300,000 free;
//   - invoice 599 (INV-REC-598-20270301, 875,000 = rent 825,000 + service 50,000) approved; in the C cases it is made combined:
//     share rows 598 = 600,000 (SortOrder 1) and 592 = 275,000 (SortOrder 2).
// Cases:
//   N1 ordinary invoice: listed with its whole net; today's request asks for the whole net; approving it pays the invoice in full
//      with a top-up invoice, as before; the rebuilt index still refuses a second open request on it.
//   N2 ordinary invoice: another booking (592) is told "The invoice does not belong to this booking."
//   C1 combined: 598 and 592 each see it with their own share; booking 597 (not on it) does not see it.
//   C2 combined: 598's request asks for 600,000, approving it makes the invoice Partial with a part receipt; 592's request then pays
//      the last 275,000 and the invoice is Paid.
//   C2b combined: after its request is approved, 598 cannot ask again while the invoice is Partial (one request per booking).
//   C3 combined: both ask, then a cash payment of 100,000 lands: approving 598's request is refused, naming the new figure.
//   C4 combined: a room-end adjust of 300,000 for 592 is refused (its share is 275,000).
//   C5 combined: a room-end adjust of 200,000 for 592 is made and approved: Partial.
//   C6 combined: 592's free deposit (100,000) is less than its share: refused, naming the share.
//   C7 combined WHT (type 6): not listed, and today's request is refused with the WHT message.
//   C8 combined: booking 597 is told "The invoice does not belong to this booking."
//   C9 combined: nothing left for 598 (592 asked for 275,000, 600,000 paid in cash): refused, and 599 is not listed for 598.
//   C10 WN_SDA_CombinedShare with WHT 1,000.01: the shares' nets add up to the invoice net exactly.
//   C11 a refund request and a rejection work as before on a combined invoice's bookings.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test runs on SAC400 only.");
    return 2;
}

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}
string D(object? o) => o is null or DBNull ? "null" : Convert.ToDecimal(o).ToString("0.00");

async Task<object?> ScalarOn(SqlConnection c, SqlTransaction? tx, string sql)
{
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}

// ---- state before -------------------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_FeeReceipts",
                    "WN_SecurityDeposits", "WN_SecurityDepositAdjustments", "WN_SecurityDepositMovements", "WN_CustomerSTInvoice", "CustomersVendors" };
const string FixedSql = "SELECT CONCAT((SELECT CHECKSUM_AGG(CHECKSUM(Id, StatusId, PaidTotal, ApprovalStatus, SecurityDepositAmount, InvoiceTypeId, WHTAmount)) FROM dbo.WN_Invoices WHERE Id IN (589, 598, 599)), '|', " +
                        "(SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_SecurityDeposits WHERE BookingId IN (592, 598)), '|', (SELECT COUNT(*) FROM dbo.WN_AccessCards))";
var maxBefore = new Dictionary<string, long>();
string fixedBefore;
long auditBefore;
await using (var c0 = new SqlConnection(cs))
{
    await c0.OpenAsync();
    foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await ScalarOn(c0, null, $"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
    auditBefore = Convert.ToInt64(await ScalarOn(c0, null, "SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog"));
    fixedBefore = (string)(await ScalarOn(c0, null, FixedSql))!;
    // guards: the data this test was written for
    Check("guard: 599 is pending approval, unpaid, 875,000, not combined", "PendingApproval|61|875000.00|0.00|0",
        await ScalarOn(c0, null, "SELECT CONCAT(ApprovalStatus, '|', StatusId, '|', CAST(GrandTotal AS DECIMAL(18,2)), '|', CAST(PaidTotal AS DECIMAL(18,2)), '|', (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = 599)) FROM dbo.WN_Invoices WHERE Id = 599"));
    Check("guard: no deposit request yet on 592 / 597 / 598", "0",
        await ScalarOn(c0, null, "SELECT COUNT(*) FROM dbo.WN_SecurityDepositAdjustments WHERE BookingId IN (592, 597, 598)"));
    Check("guard: CMB_65's index: one open request per invoice and booking", "InvoiceId, BookingId",
        await ScalarOn(c0, null, "SELECT STUFF((SELECT N', ' + c.name FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE i.object_id = OBJECT_ID(N'dbo.WN_SecurityDepositAdjustments') AND i.name = N'UX_WN_SDA_OpenPerInvoice' ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 2, N'')"));
    Check("guard: CMB_65 is installed", "4",
        await ScalarOn(c0, null, "SELECT COUNT(*) FROM sys.objects WHERE name IN (N'WN_SDA_CombinedShare', N'WN_SDA_Context', N'WN_SDA_Request_Create', N'WN_SDA_Request_Decide') AND OBJECT_DEFINITION(object_id) LIKE N'%CMB_65%'"));
    if (fail > 0) { Console.WriteLine("Stopped: SAC400 is not in the state this test was written for."); return 1; }
}

// ---- one case = one rolled-back transaction ------------------------------------------------------------------------------------------
async Task Case(string name, bool combined, Func<Ctx, Task> body)
{
    Console.WriteLine($"---- {name}");
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    var tx = c.BeginTransaction();
    var x = new Ctx(c, tx);
    try
    {
        await x.Exec("UPDATE dbo.WN_Invoices SET PaidTotal = GrandTotal, StatusId = 62 WHERE Id = 598; " +
                     "UPDATE dbo.WN_Invoices SET SecurityDepositAmount = 300000, PaidTotal = GrandTotal, StatusId = 62 WHERE Id = 589; " +
                     "UPDATE dbo.WN_Invoices SET ApprovalStatus = 'Approved' WHERE Id = 599;");
        if (combined)
            await x.Exec("INSERT INTO dbo.WN_InvoiceBookings (InvoiceId, BookingId, SortOrder, PeriodStart, PeriodEnd, Rent, Discount, OfferDiscount, ServiceCharge, RoomRentExclTax, Tax, TransferCredit, Total) " +
                         "VALUES (599, 598, 1, '2027-03-01', '2027-03-31', 560000, 0, 0, 40000, 560000, 0, 0, 600000), " +
                         "       (599, 592, 2, '2027-03-01', '2027-03-31', 265000, 0, 0, 10000, 265000, 0, 0, 275000);");
        await body(x);
    }
    catch (Exception ex)
    {
        fail++;
        Console.WriteLine($"FAIL  {name}: unexpected {ex.GetType().Name}: {ex.Message}");
    }
    finally
    {
        try { tx.Rollback(); } catch { /* already rolled back by a refusal */ }
    }
}

// ---- cases ---------------------------------------------------------------------------------------------------------------------------
const string Inv = "INV-REC-598-20270301";

await Case("N1 ordinary invoice: as before", false, async x =>
{
    var row = await x.ContextRow(598, 599);
    Check("N1 598 sees 599 with its whole net", "875000.00|False|875000.00|True|null|False",
        $"{D(row?["NetAmount"])}|{row?["IsCombined"]}|{D(row?["InvoiceNetAmount"])}|{row?["Covered"]}|{row?["CombinedBookings"] ?? "null"}|{row?["HasOpenRequest"]}");
    int id = await x.Create(598, 599, null, null);
    Check("N1 today's request asks for the whole net", "875000.00", D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {id}")));
    await x.Decide(id, true);
    Check("N1 599 paid in full", "62|875000.00", await x.Scalar("SELECT CONCAT(StatusId, '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = 599"));
    Check("N1 receipt: whole invoice, month 1, nothing after", "875000.00|825000.00|1|0.00",
        await x.Scalar($"SELECT CONCAT(CAST(TotalAmount AS DECIMAL(18,2)), '|', CAST(RoomRentExclTax AS DECIMAL(18,2)), '|', ISNULL(CAST(MonthNo AS VARCHAR(5)), 'null'), '|', CAST(BalanceAfter AS DECIMAL(18,2))) FROM dbo.WN_FeeReceipts WHERE Id = (SELECT FeeReceiptId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {id})"));
    Check("N1 top-up invoice for 598 of 875,000", "598|875000.00",
        await x.Scalar($"SELECT CONCAT(i.BookingId, '|', CAST(i.GrandTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices i WHERE i.Id = (SELECT TopUpInvoiceId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {id})"));
    Check("N1 movement note as before", $"-875000.00|Invoice {Inv} paid from the security deposit",
        await x.Scalar($"SELECT CONCAT(CAST(Amount AS DECIMAL(18,2)), '|', Notes) FROM dbo.WN_SecurityDepositMovements WHERE AdjustmentId = {id}"));
    Check("N1 voucher balanced", "875000.00|875000.00", await x.VoucherSums(id));
    string dup;
    try
    {
        await x.Exec("INSERT INTO dbo.WN_SecurityDepositAdjustments (BookingId, InvoiceId, InvoiceNumber, Amount, TopUpDueOn, LocationId, Remarks, RequestedById) " +
                     "VALUES (598, 599, N'" + Inv + "', 1, '2026-12-31', 1, N'CMB_66 test', 2);");
        dup = "inserted";
    }
    catch (SqlException ex) { dup = ex.Number is 2601 or 2627 ? "refused by UX_WN_SDA_OpenPerInvoice" : $"{ex.Number}: {ex.Message}"; }
    Check("N1 the index still allows one open request per ordinary invoice", "refused by UX_WN_SDA_OpenPerInvoice", dup);
});

await Case("N2 ordinary invoice: another booking", false, async x =>
{
    Check("N2 592 on 598's own invoice 599", "The invoice does not belong to this booking.", await x.CreateError(592, 599, null, null));
});

await Case("C1 combined: each booking sees its share", true, async x =>
{
    var r598 = await x.ContextRow(598, 599);
    Check("C1 598: its share 600,000 of 875,000", "600000.00|True|875000.00|True|#598, #592|False",
        $"{D(r598?["NetAmount"])}|{r598?["IsCombined"]}|{D(r598?["InvoiceNetAmount"])}|{r598?["Covered"]}|{r598?["CombinedBookings"] ?? "null"}|{r598?["HasOpenRequest"]}");
    var r592 = await x.ContextRow(592, 599);
    Check("C1 592 (not the header) sees it: its share 275,000, covered by 300,000", "275000.00|True|True",
        $"{D(r592?["NetAmount"])}|{r592?["IsCombined"]}|{r592?["Covered"]}");
    Check("C1 597 (not on it) does not see it", "absent", (await x.ContextRow(597, 599)) is null ? "absent" : "listed");
});

await Case("C2 combined: two bookings pay their shares", true, async x =>
{
    int a = await x.Create(598, 599, null, null);
    Check("C2 598's request asks for its share", "600000.00", D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a}")));
    var r592 = await x.ContextRow(592, 599);
    Check("C2 592 still sees its 275,000 while 598's request is pending", "275000.00|False", $"{D(r592?["NetAmount"])}|{r592?["HasOpenRequest"]}");
    await x.Decide(a, true);
    Check("C2 599 Partial, 600,000 paid", "12|600000.00", await x.Scalar("SELECT CONCAT(StatusId, '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = 599"));
    Check("C2 part receipt: 600,000 = rent 565,714.29 + service 34,285.71, no month, 275,000 left", "600000.00|565714.29|34285.71|null|275000.00",
        await x.Scalar($"SELECT CONCAT(CAST(TotalAmount AS DECIMAL(18,2)), '|', CAST(RoomRentExclTax AS DECIMAL(18,2)), '|', CAST(ServiceCharges AS DECIMAL(18,2)), '|', ISNULL(CAST(MonthNo AS VARCHAR(5)), 'null'), '|', CAST(BalanceAfter AS DECIMAL(18,2))) FROM dbo.WN_FeeReceipts WHERE Id = (SELECT FeeReceiptId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a})"));
    Check("C2 top-up invoice for 598 alone, 600,000, not combined", "598|600000.00|0",
        await x.Scalar($"SELECT CONCAT(i.BookingId, '|', CAST(i.GrandTotal AS DECIMAL(18,2)), '|', (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings z WHERE z.InvoiceId = i.Id)) FROM dbo.WN_Invoices i WHERE i.Id = (SELECT TopUpInvoiceId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a})"));
    Check("C2 movement names the booking's share", $"-600000.00|Invoice {Inv} paid from the security deposit (booking #598's share)",
        await x.Scalar($"SELECT CONCAT(CAST(Amount AS DECIMAL(18,2)), '|', Notes) FROM dbo.WN_SecurityDepositMovements WHERE AdjustmentId = {a}"));
    Check("C2 voucher balanced", "600000.00|600000.00", await x.VoucherSums(a));
    var r598 = await x.ContextRow(598, 599);
    Check("C2 598 now: listed with its open request, nothing more to pay", "0.00|True", $"{D(r598?["NetAmount"])}|{r598?["HasOpenRequest"]}");
    r592 = await x.ContextRow(592, 599);
    Check("C2 592 now: its 275,000, no open request", "275000.00|False", $"{D(r592?["NetAmount"])}|{r592?["HasOpenRequest"]}");
    int b = await x.Create(592, 599, null, null);
    Check("C2 592's request asks for 275,000", "275000.00", D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {b}")));
    await x.Decide(b, true);
    Check("C2 599 Paid, 875,000", "62|875000.00", await x.Scalar("SELECT CONCAT(StatusId, '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = 599"));
    Check("C2 second receipt: the last 275,000, nothing left", "275000.00|null|0.00",
        await x.Scalar($"SELECT CONCAT(CAST(TotalAmount AS DECIMAL(18,2)), '|', ISNULL(CAST(MonthNo AS VARCHAR(5)), 'null'), '|', CAST(BalanceAfter AS DECIMAL(18,2))) FROM dbo.WN_FeeReceipts WHERE Id = (SELECT FeeReceiptId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {b})"));
    Check("C2 voucher balanced", "275000.00|275000.00", await x.VoucherSums(b));
    Check("C2 deposit free: 598 1,150,000, 592 25,000", "1150000.00|25000.00",
        await x.Scalar("SELECT CONCAT(CAST(dbo.WN_SDA_Available(598) AS DECIMAL(18,2)), '|', CAST(dbo.WN_SDA_Available(592) AS DECIMAL(18,2)))"));
});

await Case("C2b combined: one request per booking", true, async x =>
{
    int a = await x.Create(598, 599, null, null);
    await x.Decide(a, true);
    Check("C2b 598 cannot ask again while 599 is Partial", "There is already a security deposit adjustment for this invoice.", await x.CreateError(598, 599, null, null));
});

await Case("C3 combined: a cash payment between request and approval", true, async x =>
{
    int a = await x.Create(598, 599, null, null);
    int b = await x.Create(592, 599, null, null);
    Check("C3 both asked: 600,000 and 275,000", "600000.00|275000.00",
        $"{D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a}"))}|{D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {b}"))}");
    await x.Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 100000, StatusId = 12 WHERE Id = 599;");
    Check("C3 approving 598's request is refused, naming what it can pay now",
        $"The invoice balance changed since the request was made: invoice {Inv} is one invoice for bookings #598, #592 and booking #598's deposit can now pay PKR 500,000.00 of it. Reject this request and raise a new one.",
        await x.DecideError(a));
});

await Case("C4 combined: room-end adjust above the share", true, async x =>
{
    Check("C4 300,000 for 592 refused", $"The amount is more than booking #592's share of invoice {Inv} (PKR 275,000.00): it is one invoice for bookings #598, #592.",
        await x.CreateError(592, 599, "RoomEndAdjust", 300000m));
});

await Case("C5 combined: room-end adjust within the share", true, async x =>
{
    int a = await x.Create(592, 599, "RoomEndAdjust", 200000m);
    await x.Decide(a, true);
    Check("C5 599 Partial, 200,000 paid", "12|200000.00", await x.Scalar("SELECT CONCAT(StatusId, '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = 599"));
    Check("C5 no top-up invoice, voucher balanced", "null|200000.00|200000.00",
        $"{await x.Scalar($"SELECT TopUpInvoiceId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a}") ?? "null"}|{await x.VoucherSums(a)}");
    var r592 = await x.ContextRow(592, 599);
    var r598 = await x.ContextRow(598, 599);
    Check("C5 592 has its open request; 598 still sees its 600,000", "True|600000.00", $"{r592?["HasOpenRequest"]}|{D(r598?["NetAmount"])}");
});

await Case("C6 combined: the free deposit is less than the share", true, async x =>
{
    await x.Exec("UPDATE dbo.WN_Invoices SET SecurityDepositAmount = 100000 WHERE Id = 589;");
    var r592 = await x.ContextRow(592, 599);
    Check("C6 592 sees 275,000, not covered", "275000.00|False", $"{D(r592?["NetAmount"])}|{r592?["Covered"]}");
    Check("C6 today's request refused, naming the share",
        $"The deposit available is PKR 100,000.00, less than booking #592's share of invoice {Inv}, PKR 275,000.00. Collect the rest with a normal cash receipt.",
        await x.CreateError(592, 599, null, null));
});

await Case("C7 combined WHT invoice", true, async x =>
{
    await x.Exec("UPDATE dbo.WN_Invoices SET InvoiceTypeId = 6 WHERE Id = 599;");
    Check("C7 598 does not see it", "absent", (await x.ContextRow(598, 599)) is null ? "absent" : "listed");
    Check("C7 today's request refused",
        $"Invoice {Inv} is one invoice for bookings #598, #592 with withholding tax, so it can only be paid in full: booking #598's deposit can pay only its share of PKR 600,000.00. Collect it with a normal cash receipt.",
        await x.CreateError(598, 599, null, null));
});

await Case("C8 combined: a booking not on it", true, async x =>
{
    Check("C8 597 refused", "The invoice does not belong to this booking.", await x.CreateError(597, 599, null, null));
});

await Case("C9 combined: nothing left for 598", true, async x =>
{
    int b = await x.Create(592, 599, null, null);
    await x.Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 600000, StatusId = 12 WHERE Id = 599;");
    Check("C9 599 not listed for 598", "absent", (await x.ContextRow(598, 599)) is null ? "absent" : "listed");
    Check("C9 598's request refused",
        $"Invoice {Inv} is one invoice for bookings #598, #592: nothing is left on it for booking #598's deposit to pay. The rest is paid or already asked for by another booking.",
        await x.CreateError(598, 599, null, null));
});

await Case("C10 combined: WHT split adds up", true, async x =>
{
    await x.Exec("UPDATE dbo.WN_Invoices SET WHTAmount = 1000.01 WHERE Id = 599;");
    var s598 = D(await x.Scalar("SELECT ShareNet FROM dbo.WN_SDA_CombinedShare(599, 598, NULL)"));
    var s592 = D(await x.Scalar("SELECT ShareNet FROM dbo.WN_SDA_CombinedShare(599, 592, NULL)"));
    Check("C10 shares' nets: 599,314.28 + 274,685.71 = 873,999.99", "599314.28|274685.71|873999.99",
        $"{s598}|{s592}|{(decimal.Parse(s598) + decimal.Parse(s592)):0.00}");
    Check("C10 an ordinary invoice has no row", "0", await x.Scalar("SELECT COUNT(*) FROM dbo.WN_SDA_CombinedShare(598, 598, NULL)"));
});

await Case("C11 combined: refund and reject as before", true, async x =>
{
    int r = await x.Create(598, null, "Refund", 1000m);
    Check("C11 refund request: no invoice, 1,000", "null|1000.00|Pending",
        await x.Scalar($"SELECT CONCAT(ISNULL(CAST(InvoiceId AS VARCHAR(10)), 'null'), '|', CAST(Amount AS DECIMAL(18,2)), '|', Status) FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {r}"));
    int a = await x.Create(598, 599, null, null);
    Check("C11 598's share after the refund request: still 600,000", "600000.00", D(await x.Scalar($"SELECT Amount FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a}")));
    await x.Decide(a, false);
    var r598 = await x.ContextRow(598, 599);
    Check("C11 rejected: 598 can ask for its 600,000 again", "Rejected|600000.00|False",
        $"{await x.Scalar($"SELECT Status FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {a}")}|{D(r598?["NetAmount"])}|{r598?["HasOpenRequest"]}");
});

// The access cards of a combined invoice (592 and 598 have none on SAC400): the same statement as CMB_32, checked in the text.
await using (var c1 = new SqlConnection(cs))
{
    await c1.OpenAsync();
    Check("text: a full payment of a combined invoice renews every booking's cards to its own months", "1",
        await ScalarOn(c1, null, "SELECT CASE WHEN OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_SDA_Request_Decide')) LIKE N'%JOIN dbo.WN_InvoiceBookings ib ON ib.InvoiceId = @InvoiceId AND ib.BookingId = ac.BookingId%' THEN 1 ELSE 0 END"));

    // ---- nothing kept ---------------------------------------------------------------------------------------------------------------
    foreach (var t in tables)
        Check($"after: no new row in {t}", maxBefore[t], Convert.ToInt64(await ScalarOn(c1, null, $"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}")));
    Check("after: no new audit row", auditBefore, Convert.ToInt64(await ScalarOn(c1, null, "SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog")));
    Check("after: invoices 589 / 598 / 599, deposits and access cards as before", fixedBefore, await ScalarOn(c1, null, FixedSql));
}

Console.WriteLine();
Console.WriteLine(fail == 0 ? $"ALL PASS {pass}/{pass}" : $"FAILED {fail} of {pass + fail}");
return fail == 0 ? 0 : 1;

sealed class Ctx(SqlConnection c, SqlTransaction tx)
{
    public async Task Exec(string sql)
    {
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<object?> Scalar(string sql)
    {
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
        var r = await cmd.ExecuteScalarAsync();
        return r is DBNull ? null : r;
    }

    /// <summary>Result set [1] of WN_SDA_Context for the booking, the row of the invoice (null when not listed).</summary>
    public async Task<Dictionary<string, object?>?> ContextRow(int bookingId, int invoiceId)
    {
        await using var cmd = new SqlCommand("dbo.WN_SDA_Context", c, tx) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
        cmd.Parameters.Add("@AllowedLocationIds", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        await using var r = await cmd.ExecuteReaderAsync();
        Dictionary<string, object?>? found = null;
        if (await r.NextResultAsync())
            while (await r.ReadAsync())
            {
                if (Convert.ToInt32(r["InvoiceId"]) != invoiceId) continue;
                found = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < r.FieldCount; i++) found[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            }
        while (await r.NextResultAsync()) { }
        return found;
    }

    SqlCommand CreateCmd(int bookingId, int? invoiceId, string? kind, decimal? amount)
    {
        var cmd = new SqlCommand("dbo.WN_SDA_Request_Create", c, tx) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
        cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = (object?)invoiceId ?? DBNull.Value;
        cmd.Parameters.Add("@TopUpDueOn", SqlDbType.Date).Value = kind is null ? new DateTime(2026, 12, 31) : DBNull.Value;
        cmd.Parameters.Add("@Remarks", SqlDbType.NVarChar, 500).Value = "CMB_66 test";
        cmd.Parameters.Add("@RequestedById", SqlDbType.Int).Value = 2;
        cmd.Parameters.Add("@AllowedLocationIds", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        cmd.Parameters.Add("@Kind", SqlDbType.NVarChar, 20).Value = (object?)kind ?? DBNull.Value;
        var p = cmd.Parameters.Add("@Amount", SqlDbType.Decimal);
        p.Precision = 18; p.Scale = 2; p.Value = (object?)amount ?? DBNull.Value;
        cmd.Parameters.Add("@BookingRoomEndId", SqlDbType.Int).Value = DBNull.Value;
        return cmd;
    }

    public async Task<int> Create(int bookingId, int? invoiceId, string? kind, decimal? amount)
    {
        await using (var cmd = CreateCmd(bookingId, invoiceId, kind, amount)) await cmd.ExecuteNonQueryAsync();
        return Convert.ToInt32(await Scalar($"SELECT MAX(Id) FROM dbo.WN_SecurityDepositAdjustments WHERE BookingId = {bookingId}"));
    }

    /// <summary>The refusal message. The transaction is over after it.</summary>
    public async Task<string> CreateError(int bookingId, int? invoiceId, string? kind, decimal? amount)
    {
        try
        {
            await using var cmd = CreateCmd(bookingId, invoiceId, kind, amount);
            await cmd.ExecuteNonQueryAsync();
            return "no error";
        }
        catch (SqlException ex) { return ex.Number == 50000 && ex.Class == 16 ? ex.Message : $"{ex.Number}: {ex.Message}"; }
    }

    SqlCommand DecideCmd(int id, bool approve)
    {
        var cmd = new SqlCommand("dbo.WN_SDA_Request_Decide", c, tx) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
        cmd.Parameters.Add("@Approve", SqlDbType.Bit).Value = approve;
        cmd.Parameters.Add("@DecidedById", SqlDbType.Int).Value = 2;
        cmd.Parameters.Add("@Note", SqlDbType.NVarChar, 500).Value = "CMB_66 test";
        cmd.Parameters.Add("@AllowedLocationIds", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        return cmd;
    }

    public async Task Decide(int id, bool approve)
    {
        await using var cmd = DecideCmd(id, approve);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<string> DecideError(int id)
    {
        try
        {
            await using var cmd = DecideCmd(id, true);
            await cmd.ExecuteNonQueryAsync();
            return "no error";
        }
        catch (SqlException ex) { return ex.Number == 50000 && ex.Class == 16 ? ex.Message : $"{ex.Number}: {ex.Message}"; }
    }

    /// <summary>"debits|credits" of the request's voucher.</summary>
    public async Task<string> VoucherSums(int id) =>
        (string)(await Scalar($"SELECT CONCAT(CAST(SUM(l.Debit) AS DECIMAL(18,2)), '|', CAST(SUM(l.Credit) AS DECIMAL(18,2))) FROM dbo.Ledgers l WHERE l.VoucherId = (SELECT VoucherId FROM dbo.WN_SecurityDepositAdjustments WHERE Id = {id})"))!;
}
