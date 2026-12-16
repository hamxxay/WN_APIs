using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

// Phase 4.6 check on SAC400: one-time discounts on a combined invoice (CMB_67 + CombinedInvoiceBuilder step 5.0 / 5.5b).
// Real bookings 592 and 598 (WN00003, location 1), lined up for April 2027 as in CMB_47 (592's March row points at invoice 599 for the test).
// Test discounts (removed after the test):
//   598  'Invoice' #3, 10 %           -> 598's 3rd invoice counted through the view: 10 % of its share's room rent 825,000 = 82,500;
//   592  'Month' April 2027, PKR 5,000 -> 5,000;
//   592  'Invoice' #99, PKR 1,000      -> not this invoice: stays Pending, and does not keep 592 out (only matching discounts count).
// April is billed for real (committed) and every table is checked: each discount comes off its own booking's share only, the header is the
// sum, each booking gets its own discount line, the voucher credits rent per share, the discounts are Applied to the invoice with an
// audit row each, and WN_UpdateInvoiceBreakdown did not take them off twice.
// Then the test invoice, the test discounts, the row, the switch and the customer option are put back; the end checks every table.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Information));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var today = new DateTime(2026, 12, 15);
var april = new DateTime(2027, 4, 1);
const int B = 598, AlignInvoice = 599;
const string Reason = "CMB 4.6 test (removed after the test)";

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}
async Task<object?> Scalar(string sql, params (string, object)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c);
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}
async Task<int> Exec(string sql, params (string, object)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c);
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
    return await cmd.ExecuteNonQueryAsync();
}
string Str(object? o) => o?.ToString() ?? "null";

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
long auditBefore = Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string scheduleBefore = Str(await Scalar(scheduleSql));
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string otdBefore = Str(await Scalar("SELECT COUNT(*) FROM dbo.WN_OneTimeDiscounts WHERE BookingId IN (592, 598)"));
string objects = Str(await Scalar("SELECT COUNT(*) FROM sys.objects WHERE name IN (N'WN_CombinedInvoice_PendingOneTimeDiscounts', N'WN_CombinedInvoice_ClaimOneTimeDiscount', N'WN_CombinedInvoice_FinishOneTimeDiscount')"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, discounts on 592/598={otdBefore}, CMB_67 objects={objects}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || otdBefore != "0" || objects != "3")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects (switch false, WN00003 not kept separate, 592 row 2 not invoiced, no discount on 592/598, CMB_67 installed).");
    return 2;
}

int? invoiceId = null; string? number = null; bool aligned = false;
try
{
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;

    int otd598 = Convert.ToInt32(await Scalar(@"INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, TargetInvoiceId, DiscountType, DiscountValue, Reason, Status, CreatedBy)
        OUTPUT INSERTED.Id VALUES (598, 'Invoice', 3, 'Percentage', 10, @r, 'Pending', 17)", ("@r", Reason)));
    int otd592 = Convert.ToInt32(await Scalar(@"INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, TargetMonth, DiscountType, DiscountValue, Reason, Status, CreatedBy)
        OUTPUT INSERTED.Id VALUES (592, 'Month', '2027-04-01', 'Fixed', 5000, @r, 'Pending', 17)", ("@r", Reason)));
    int otdOther = Convert.ToInt32(await Scalar(@"INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, TargetInvoiceId, DiscountType, DiscountValue, Reason, Status, CreatedBy)
        OUTPUT INSERTED.Id VALUES (592, 'Invoice', 99, 'Fixed', 1000, @r, 'Pending', 17)", ("@r", Reason)));

    // What the builder will see: one matching discount each (592's #99 does not match).
    Check("matching discounts: 592 / 598", "1|1",
        $"{await Scalar("SELECT COUNT(*) FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(592, '2027-04-01', '2027-04-30')")}|{await Scalar("SELECT COUNT(*) FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(598, '2027-04-01', '2027-04-30')")}");
    Check("598's next invoice is its #3 (counted through the view)", 3,
        await Scalar("SELECT CurrentInvoiceSeq FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(598, '2027-04-01', '2027-04-30')"));

    var r = await builder.TryBillAsync(B, today, CombinedBillMode.NextMonth, april);
    invoiceId = r.InvoiceId; number = r.InvoiceNumber;
    Check("billed, both bookings", "Billed|592,598", $"{r.Outcome}{(r.Message == null ? "" : " " + r.Message)}|{string.Join(",", r.BookingIds)}");
    if (invoiceId == null) throw new InvalidOperationException("No invoice: stopping.");
    Check("total: 1,190,000 - 5,000 - 82,500", "1102500", $"{r.Total:0.##}");
    var p = ("@i", (object)invoiceId.Value);

    Check("header: grand | subtotal | discount | room rent | service | tax",
        "1102500.00|1190000.00|87500.00|1034500.00|68000.00|0.00",
        await Scalar(@"SELECT CONCAT(CAST(GrandTotal AS DECIMAL(18,2)), '|', CAST(SubTotal AS DECIMAL(18,2)), '|', CAST(DiscountTotal AS DECIMAL(18,2)), '|',
            CAST(RoomRentExclTax AS DECIMAL(18,2)), '|', CAST(ServiceCharges AS DECIMAL(18,2)), '|', CAST(TaxOnServiceCharges AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = @i", p));
    Check("shares: each discount on its own booking (booking|rent|discount|room rent|service|total)",
        "592|315000.00|5000.00|292000.00|18000.00|310000.00 ; 598|875000.00|82500.00|742500.00|50000.00|792500.00",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', Rent, '|', Discount, '|', RoomRentExclTax, '|', ServiceCharge, '|', Total), ' ; ')
            WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", p));
    Check("lines (booking|charge|price|sort|account|text)",
        $"592|1|315000.00|1||Rent for Apr 1, 2027 to Apr 30, 2027 ; 598|1|875000.00|2||Rent for Apr 1, 2027 to Apr 30, 2027 ; " +
        $"592|1|-5000.00|3|609|One-Time Discount (PKR 5,000 - Apr 2027): {Reason} ; 598|1|-82500.00|4|609|One-Time Discount (10.00% - Single Invoice): {Reason}",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', ChargeTypeId, '|', CAST(UnitPrice AS DECIMAL(18,2)), '|', SortOrder, '|', AccountId, '|', Description), ' ; ')
            WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i", p));
    Check("lines per booking add up to its share (rent lines incl. service)", "592:310000.00 ; 598:792500.00",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, ':', s), ' ; ') WITHIN GROUP (ORDER BY BookingId)
            FROM (SELECT BookingId, CAST(SUM(UnitPrice * Quantity) AS DECIMAL(18,2)) s FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i GROUP BY BookingId) x", p));
    Check("voucher: AR debit, rent and service credits per share", "2958 Dr 1102500 | 609 Cr 1034500 | 1978 Cr 68000",
        await Scalar(@"SELECT STRING_AGG(CONCAT(AccountId, CASE WHEN Debit > 0 THEN ' Dr ' ELSE ' Cr ' END, CAST(SUM_ AS DECIMAL(18,0))), ' | ') WITHIN GROUP (ORDER BY ord)
            FROM (SELECT AccountId, Debit, MIN(Id) ord, SUM(Debit + Credit) SUM_ FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)
                  GROUP BY AccountId, Debit) x", p));
    Check("voucher: debits = credits", "0.00",
        await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", p));
    Check("customer ledger: one debit of the total", "1|1102500.00",
        await Scalar("SELECT CONCAT(COUNT(*), '|', CAST(SUM(Debit) AS DECIMAL(18,2))) FROM dbo.CustomerLedger WHERE RefId = @i AND RefNo = @n", p, ("@n", number!)));
    Check("discounts: Applied to this invoice with their amounts; #99 still Pending",
        $"{otd598}|Applied|{invoiceId}|82500.00 ; {otd592}|Applied|{invoiceId}|5000.00 ; {otdOther}|Pending|null|null",
        await Scalar(@"SELECT STRING_AGG(CONCAT(Id, '|', Status, '|', ISNULL(CAST(AppliedInvoiceId AS VARCHAR(10)), 'null'), '|', ISNULL(CAST(AppliedDiscountAmount AS VARCHAR(20)), 'null')), ' ; ')
            WITHIN GROUP (ORDER BY CASE Id WHEN @a THEN 1 WHEN @b THEN 2 ELSE 3 END) FROM dbo.WN_OneTimeDiscounts WHERE Id IN (@a, @b, @c)",
            ("@a", otd598), ("@b", otd592), ("@c", otdOther)));
    Check("audit: one 'Apply' row per applied discount, naming the invoice", $"2|{number}",
        await Scalar(@"SELECT CONCAT(COUNT(*), '|', MAX(JSON_VALUE(NewValues, '$.AppliedInvoiceNumber'))) FROM dbo.WN_AuditLog
            WHERE AuditId > @m AND EntityName = N'WN_OneTimeDiscounts' AND JSON_VALUE(NewValues, '$.Action') = 'Apply' AND JSON_VALUE(NewValues, '$.AppliedInvoiceId') = @i",
            ("@m", auditBefore), p));
    Check("each booking's share view (booking|total)", "592|310000.00 ; 598|792500.00",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', CAST(GrandTotal AS DECIMAL(18,2))), ' ; ') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", p));
    Check("the 'my bills' sum of the invoice's discounts", "87500.00",
        await Scalar("SELECT CAST(SUM(AppliedDiscountAmount) AS DECIMAL(18,2)) FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @i AND Status = 'Applied'", p));
}
catch (Exception e)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + e);
}
finally
{
    async Task Step(string what, Func<Task> f)
    {
        try { await f(); }
        catch (Exception e) { fail++; Console.WriteLine($"FAIL  clean-up step '{what}': {e.Message}"); }
    }
    if (invoiceId != null)
        await Step("remove the test invoice", async () =>
        {
            await Exec(@"SET XACT_ABORT ON; BEGIN TRAN;
            DECLARE @no NVARCHAR(50) = (SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i AND InvoiceNumber LIKE N'INV-REC-C592-%' AND Id > @m);
            IF @no IS NULL THROW 50001, 'Not the test invoice', 1;
            DECLARE @v TABLE (Id INT);
            INSERT INTO @v SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i AND VoucherId IS NOT NULL
            UNION SELECT Id FROM dbo.Vouchers WHERE RefId = @i AND RefNo = @no;
            DELETE FROM dbo.Ledgers WHERE VoucherId IN (SELECT Id FROM @v);
            UPDATE dbo.WN_Invoices SET VoucherId = NULL WHERE Id = @i;
            DELETE FROM dbo.Vouchers WHERE Id IN (SELECT Id FROM @v);
            DELETE FROM dbo.CustomerLedger WHERE RefId = @i AND RefNo = @no;
            DELETE FROM dbo.WN_CustomerSTInvoice WHERE CustomerInvoiceId = @i;
            DELETE FROM dbo.WN_InvoicePrepaidPeriods WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @i AND Id > @mo AND Reason = @r;   -- FK_WN_OneTimeDiscounts_AppliedInvoice: before the invoice
            IF EXISTS (SELECT 1 FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @i) THROW 50002, 'A discount that is not a test discount points at the invoice', 1;
            UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE InvoiceId = @i;
            UPDATE dbo.WN_BookingRoomSchedule SET InvoiceId = NULL WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i;      -- explicit: FK_WN_InvoiceLines_Invoice is disabled on SAC400
            DELETE FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_Invoices WHERE Id = @i;
            COMMIT;", ("@i", invoiceId.Value), ("@m", maxBefore["WN_Invoices"]), ("@mo", maxBefore["WN_OneTimeDiscounts"]), ("@r", Reason));
            Console.WriteLine($"Removed test invoice {invoiceId} ({number}).");
        });
    await Step("test discounts", () => Exec("DELETE FROM dbo.WN_OneTimeDiscounts WHERE Id > @m AND BookingId IN (592, 598) AND Reason = @r",
        ("@m", maxBefore["WN_OneTimeDiscounts"]), ("@r", Reason)));
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598 unchanged", scheduleBefore, Str(await Scalar(scheduleSql)));
// CHECKSUM_AGG is XOR-based: the same change on two rows cancels out, so the rows are also checked one by one.
Check("restore: no schedule row of 592 / 598 on a test invoice, 592's row 2 not invoiced", "0|null",
    $"{await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598) AND InvoiceId > @m", ("@m", maxBefore["WN_Invoices"]))}|{Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"))}");
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"Audit rows written meanwhile (kept, a true record of the test): {await Scalar("SELECT COUNT(*) FROM dbo.WN_AuditLog WHERE AuditId > @m", ("@m", auditBefore))}; " +
                  $"by entity: {await Scalar("SELECT STRING_AGG(CONCAT(EntityName, ' ', Operation, ' x', n), ', ') FROM (SELECT EntityName, Operation, COUNT(*) n FROM dbo.WN_AuditLog WHERE AuditId > @m GROUP BY EntityName, Operation) x", ("@m", auditBefore))}");

Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;
