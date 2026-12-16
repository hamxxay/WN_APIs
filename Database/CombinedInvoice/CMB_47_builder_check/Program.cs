using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

// Phase 2.5 check on SAC400: CombinedInvoiceBuilder end to end on real bookings 592 and 598 (customer WN00003, location 1).
// SAC400 has no pair that combines today (592's next rent is March 2027, 598's April 2027), so the test:
//   - lines them up by pointing 592's March row at 598's March invoice (599) for the test;
//   - switches CombineInvoices on for the test;
//   - bills April for real (committed), checks every table, runs again;
//   - then removes the test invoice and every trace of it, and puts the row, the switch and the customer option back.
// The finally block always restores. At the end it checks that every touched table is back to its state before the test.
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
const int A = 592, B = 598, AlignInvoice = 599;

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}
void Expect(string what, bool condition, string detail)
{
    if (condition) pass++; else fail++;
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {what}: {detail}");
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
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, schedule checksum={scheduleBefore}");
Console.WriteLine("        max ids: " + string.Join(", ", maxBefore.Select(kv => $"{kv.Key}={kv.Value}")) + $", audit={auditBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects (switch false, WN00003 not kept separate, 592 row 2 not invoiced).");
    return 2;
}

int? invoiceId = null; string? number = null; int? otdId = null, otdId2 = null; bool aligned = false;
try
{
    // 1. Switch off: not combined, nothing written.
    var r = await builder.TryBillAsync(B, today);
    Check("1 switch off -> not combined", "NotCombined|" + CombinedInvoiceRules.SwitchedOff, $"{r.Outcome}|{r.Message}");

    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");

    // 2. Switch on, but the months differ (real SAC400 state).
    r = await builder.TryBillAsync(B, today);
    Check("2 months differ -> not combined", "NotCombined", r.Outcome);
    Expect("2 reason names the months", r.Message?.Contains("Booking #592's next rent is for March 2027, not April 2027.") == true, r.Message ?? "");

    // Line them up: 592's March row points at 598's March invoice for the test, so both bill April next.
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;

    // 3. The customer keeps invoices separate.
    await Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 1 WHERE Code = N'WN00003'");
    r = await builder.TryBillAsync(B, today);
    Check("3 kept separate -> not combined", "NotCombined|" + CombinedInvoiceRules.KeptSeparate, $"{r.Outcome}|{r.Message}");
    await Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'");

    // 4. The caller asks for another month.
    r = await builder.TryBillAsync(B, today, CombinedBillMode.NextMonth, new DateTime(2027, 5, 1));
    Check("4 asked for May -> not combined", "NotCombined|Booking #598's next rent is for April 2027, not May 2027.", $"{r.Outcome}|{r.Message}");
    bool threw = false;
    try { await builder.TryBillAsync(B, today, CombinedBillMode.ExactPeriod, null); } catch (ArgumentException) { threw = true; }
    Expect("4b exact period without a month refused", threw, "ArgumentException");

    // 5. Two one-time discounts waiting on 598 for April keep 598 out (since step 4.6 one is applied to its share: CMB_68).
    otdId = Convert.ToInt32(await Scalar(@"INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, TargetMonth, DiscountType, DiscountValue, Reason, Status, CreatedBy)
        OUTPUT INSERTED.Id VALUES (598, 'Month', '2027-04-01', 'Fixed', 1000, N'CMB 2.5 test (removed after the test)', 'Pending', 17)"));
    otdId2 = Convert.ToInt32(await Scalar(@"INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, DiscountType, DiscountValue, Reason, Status, CreatedBy)
        OUTPUT INSERTED.Id VALUES (598, 'Invoice', 'Fixed', 500, N'CMB 2.5 test (removed after the test)', 'Pending', 17)"));
    r = await builder.TryBillAsync(B, today);
    Check("5 598 has two one-time discounts -> not combined", "NotCombined|Booking #598 has 2 one-time discounts waiting for this month, so it is billed on its own.", $"{r.Outcome}|{r.Message}");
    r = await builder.TryBillAsync(A, today);
    Check("5b from 592: the other is out -> not combined", "NotCombined", r.Outcome);
    Expect("5b 598 left out for the discounts", r.LeftOut.Any(x => x.BookingId == B && x.Reason.Contains("one-time discounts")), string.Join(" / ", r.LeftOut.Select(x => $"{x.BookingId}: {x.Reason}")));
    await Exec("DELETE FROM dbo.WN_OneTimeDiscounts WHERE Id IN (@i, @j) AND Status = 'Pending'", ("@i", otdId.Value), ("@j", otdId2.Value));
    otdId = null; otdId2 = null;

    // 6. Locks held by another path: skipped, nothing written.
    await using (var hold = await RentScheduleLock.AcquireResourceAsync(cs, CombinedInvoiceBuilder.GroupLockResource("WN00003", 1), 1000))
    {
        r = await builder.TryBillAsync(B, today);
        Check("6 customer lock held -> skipped", "Skipped", r.Outcome);
    }
    await using (var hold = await RentScheduleLock.AcquireAsync(cs, B, 1000))
    {
        r = await builder.TryBillAsync(A, today);
        Check("6b booking 598's lock held -> skipped", "Skipped|Booking #598 is being invoiced right now - try again in a moment.", $"{r.Outcome}|{r.Message}");
    }
    Check("6c nothing written so far", maxBefore["WN_Invoices"], Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_Invoices")));

    // 7. Bill: started from 598 (not the header booking) for April.
    r = await builder.TryBillAsync(B, today, CombinedBillMode.NextMonth, april);
    invoiceId = r.InvoiceId; number = r.InvoiceNumber;
    Check("7 billed", "Billed", r.Outcome + (r.Message == null ? "" : " " + r.Message));
    if (invoiceId == null) throw new InvalidOperationException("No invoice: stopping.");
    Check("7 bookings billed", "592,598", string.Join(",", r.BookingIds));
    Check("7 number", "INV-REC-C592-20270401", number);
    Check("7 total / period", "1190000|2027-04-01|2027-04-30", $"{r.Total:0.##}|{r.PeriodStart:yyyy-MM-dd}|{r.PeriodEnd:yyyy-MM-dd}");

    var p = ("@i", (object)invoiceId.Value);
    Check("7 header", "592|2|PendingApproval|1190000.00|1190000.00|0.00|1122000.00|68000.00|0.00|0.00|2958|609|1978|2402|2027-04-01|2027-04-30|2026-12-31|1|1",
        await Scalar(@"SELECT CONCAT(BookingId, '|', InvoiceTypeId, '|', ApprovalStatus, '|', CAST(GrandTotal AS DECIMAL(18,2)), '|', CAST(SubTotal AS DECIMAL(18,2)), '|',
            CAST(DiscountTotal AS DECIMAL(18,2)), '|', CAST(RoomRentExclTax AS DECIMAL(18,2)), '|', CAST(ServiceCharges AS DECIMAL(18,2)), '|',
            CAST(TaxOnServiceCharges AS DECIMAL(18,2)), '|', CAST(ISNULL(SecurityDepositAmount, 0) AS DECIMAL(18,2)), '|', AccountReceivableId, '|', RentAccountId, '|',
            ServicesIncomeId, '|', SalesTaxId, '|', CONVERT(CHAR(10), BillingPeriodStart, 23), '|', CONVERT(CHAR(10), BillingPeriodEnd, 23), '|', CONVERT(CHAR(10), DueOn, 23), '|',
            AdvanceRentMonths, '|', BillingPeriodMonths) FROM dbo.WN_Invoices WHERE Id = @i", p));
    Check("7 voucher on the invoice", r.VoucherId, await Scalar("SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i", p));
    Check("7 shares", "592|1|2027-04-01|2027-04-30|315000.00|0.00|0.00|18000.00|297000.00|0.00|0.00|315000.00|609|1978|2402 ; 598|2|2027-04-01|2027-04-30|875000.00|0.00|0.00|50000.00|825000.00|0.00|0.00|875000.00|609|1978|2402",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', SortOrder, '|', CONVERT(CHAR(10), PeriodStart, 23), '|', CONVERT(CHAR(10), PeriodEnd, 23), '|', Rent, '|', Discount, '|',
            OfferDiscount, '|', ServiceCharge, '|', RoomRentExclTax, '|', Tax, '|', TransferCredit, '|', Total, '|', RentAccountId, '|', ServicesIncomeId, '|', SalesTaxId), ' ; ')
            WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", p));
    Check("7 lines (booking|charge type|price|sort)", "592|1|315000.00|1|Rent for Apr 1, 2027 to Apr 30, 2027 ; 598|1|875000.00|2|Rent for Apr 1, 2027 to Apr 30, 2027",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', ChargeTypeId, '|', CAST(UnitPrice AS DECIMAL(18,2)), '|', SortOrder, '|', Description), ' ; ')
            WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i", p));
    Check("7 schedule rows marked", "592:3 ; 598:5",
        await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', RowNo), ' ; ') WITHIN GROUP (ORDER BY BookingId, RowNo) FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", p));
    // One line per booking per head (16 Dec 2026): the expected lines are built from the invoice's shares, in the procedure's order.
    Check("7 voucher lines (one per booking per head)",
        await Scalar(@"SELECT CONCAT('2958 Dr ', CAST(i.GrandTotal AS DECIMAL(18,0)),
            (SELECT STRING_AGG(CONCAT(' | ', RentAccountId, ' Cr ', CAST(RoomRentExclTax AS DECIMAL(18,0))), '') WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND RoomRentExclTax > 0),
            (SELECT STRING_AGG(CONCAT(' | ', ServicesIncomeId, ' Cr ', CAST(ServiceCharge AS DECIMAL(18,0))), '') WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND ServiceCharge > 0))
            FROM dbo.WN_Invoices i WHERE i.Id = @i", p),
        await Scalar(@"SELECT STRING_AGG(CONCAT(AccountId, CASE WHEN Debit > 0 THEN ' Dr ' ELSE ' Cr ' END, CAST(Debit + Credit AS DECIMAL(18,0))), ' | ') WITHIN GROUP (ORDER BY Id)
            FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", p));
    Check("7 voucher: type, total, status, ref", $"1|1190000.00|1|{number}|{invoiceId}",
        await Scalar("SELECT CONCAT(TypeId, '|', CAST(TotalAmount AS DECIMAL(18,2)), '|', Status, '|', RefNo, '|', RefId) FROM dbo.Vouchers WHERE Id = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", p));
    Check("7 debits = credits", "0.00",
        await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", p));
    Check("7 customer ledger: one debit", "1|1190000.00|2958",
        await Scalar("SELECT CONCAT(COUNT(*), '|', CAST(SUM(Debit) AS DECIMAL(18,2)), '|', MAX(AccountId)) FROM dbo.CustomerLedger WHERE RefId = @i AND RefNo = @n", p, ("@n", number!)));
    Check("7 ledger texts in the WN_Invoices_Insert format; the 4 credits name their booking", "5|4",
        await Scalar(@"SELECT CONCAT(COUNT(*), '|', SUM(CASE WHEN l.Credit > 0 AND l.Description LIKE '% - Booking #5__ % - ' + i.InvoiceNumber + ' - %' THEN 1 ELSE 0 END))
            FROM dbo.Ledgers l JOIN dbo.WN_Invoices i ON i.VoucherId = l.VoucherId WHERE i.Id = @i
            AND l.Description LIKE '% - ' + i.InvoiceNumber + ' - % - WN00003'", p));
    Check("7 no sales tax invoice (tax 0)", 0, await Scalar("SELECT COUNT(*) FROM dbo.WN_CustomerSTInvoice WHERE CustomerInvoiceId = @i", p));
    Check("7 no deposit record, no one-time discount", "0|0",
        await Scalar("SELECT CONCAT((SELECT COUNT(*) FROM dbo.WN_SecurityDeposits WHERE RefId = @i), '|', (SELECT COUNT(*) FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @i))", p));
    Check("7 view: one row per booking", "592|2027-04-01|315000.00|1|592 ; 598|2027-04-01|875000.00|1|592",
        await Scalar(@"SELECT STRING_AGG(CONCAT(BookingId, '|', CONVERT(CHAR(10), BillingPeriodStart, 23), '|', CAST(ShareTotal AS DECIMAL(18,2)), '|', CAST(IsCombined AS INT), '|', HeaderBookingId), ' ; ')
            WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_vw_InvoiceBookings WHERE Id = @i", p));
    var shares = await repo.GetSharesAsync(invoiceId.Value);
    Check("7 repository reads the shares", "2|1190000", $"{shares.Count}|{shares.Sum(s => s.Total):0.##}");
    Check("7 repository: combined", true, await repo.IsCombinedAsync(invoiceId.Value));
    foreach (int b in new[] { A, B })
        Check($"7 period check sees April as invoiced for {b}", 1, await Scalar("EXEC dbo.WN_Invoice_CheckExistingBillingPeriod @BookingId = @b, @BillingPeriodStart = '2027-04-01', @BillingPeriodEnd = '2027-04-30'", ("@b", b)));
    foreach (int b in new[] { A, B })
    {
        var (has, next) = await schedule.GetNextInvoiceSourceAsync(b);
        Check($"7 next month to bill for {b}", "True|2027-05-01", $"{has}|{next?.Figures.PeriodStart:yyyy-MM-dd}");
    }

    // 8. Running again for April makes nothing (from either booking, either mode).
    r = await builder.TryBillAsync(B, today, CombinedBillMode.NextMonth, april);
    Check("8 again from 598 for April -> nothing", "NotCombined|Booking #598's next rent is for May 2027, not April 2027.", $"{r.Outcome}|{r.Message}");
    r = await builder.TryBillAsync(A, today, CombinedBillMode.ExactPeriod, april);
    Check("8b again from 592, exact April -> nothing", "NotCombined|Booking #592's next rent is for May 2027, not April 2027.", $"{r.Outcome}|{r.Message}");
    Check("8c still one combined invoice, nothing else made", $"1|{maxBefore["WN_Invoices"] + 1}",
        $"{await Scalar("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE InvoiceNumber LIKE 'INV-REC-C592-%'")}|{await Scalar("SELECT COUNT(*) + @m FROM dbo.WN_Invoices WHERE Id > @m", ("@m", maxBefore["WN_Invoices"]))}");
}
catch (Exception e)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + e);
}
finally
{
    // Each step on its own, so one failing never stops the others; the checks after the clean-up come last.
    async Task Step(string what, Func<Task> f)
    {
        try { await f(); }
        catch (Exception e) { fail++; Console.WriteLine($"FAIL  clean-up step '{what}': {e.Message}"); }
    }
    // Remove the test invoice and every trace of it, in one transaction.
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
            UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i;      -- explicit: FK_WN_InvoiceLines_Invoice is disabled on SAC400, so it does not cascade
            DELETE FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_Invoices WHERE Id = @i;
            COMMIT;", ("@i", invoiceId.Value), ("@m", maxBefore["WN_Invoices"]));
            Console.WriteLine($"Removed test invoice {invoiceId} ({number}).");
        });
    if (otdId != null) await Step("one-time discount", () => Exec("DELETE FROM dbo.WN_OneTimeDiscounts WHERE Id = @i AND Status = 'Pending'", ("@i", otdId.Value)));
    if (otdId2 != null) await Step("one-time discount 2", () => Exec("DELETE FROM dbo.WN_OneTimeDiscounts WHERE Id = @i AND Status = 'Pending'", ("@i", otdId2.Value)));
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

// ---- back to the state before the test ----------------------------------------------------------------------------------------------
Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598 unchanged", scheduleBefore, Str(await Scalar(scheduleSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"Audit rows written meanwhile (kept, a true record of the test): {await Scalar("SELECT COUNT(*) FROM dbo.WN_AuditLog WHERE AuditId > @m", ("@m", auditBefore))}; " +
                  $"by entity: {await Scalar("SELECT STRING_AGG(CONCAT(EntityName, ' ', Operation, ' x', n), ', ') FROM (SELECT EntityName, Operation, COUNT(*) n FROM dbo.WN_AuditLog WHERE AuditId > @m GROUP BY EntityName, Operation) x", ("@m", auditBefore))}");

Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

