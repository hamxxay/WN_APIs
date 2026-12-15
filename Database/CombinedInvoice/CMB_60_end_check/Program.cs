using System.Data;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingEnds;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 4.1 check on SAC400: ending a booking that is on a combined invoice (Tasks/combined_invoice_plan.md, "When one booking ends").
// 592 and 598 (WN00003, rent schedules) are lined up to bill April 2027 next, as in CMB_47 to CMB_49. The real BookingEndService runs, with the
// real repositories, invoicer and builder. Door removal is faked (no door machine is touched).
//   S1 invoice made, not approved   -> deleted and rebuilt as one invoice: 592 unchanged, 598 cut to 20 April; cancelling the end removes the
//                                      rebuilt invoice and restores 598; the month is then billed again as one invoice;
//   S2 invoice approved, unpaid     -> cancelled and replaced with a new number (ending 592, the invoice's first booking), waiting for approval;
//   S3 invoice part paid            -> left as it is and flagged for staff; nothing rebuilt;
//   S4 end before the invoice is made -> the next invoice has both bookings, 598 cut to its end date;
//   S5 the rebuild cannot run (592 locked elsewhere) -> the error is in the end's result, and the next bill still bills the month as one invoice;
//   S6 end dated today (business date 20 April 2027) -> rebuilt with 598's days up to today; the end is carried out (faked doors);
//   S7 switch off                   -> the end re-bills 592 alone, exactly as before.
// After each scenario everything it wrote is put back; the finally block always restores the switch, the schedule rows and the bookings.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Warning));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var dec15 = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;
var doorCalls = new List<string>();
var hik = DoorFake.Create(doorCalls);
BookingEndService EndService(IBusinessClock clock, bool combined = true) => new(new BookingEndRepository(cfg), hik, new RentScheduleBookingRepository(cfg),
    new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, combined ? builder : null), null!, clock, lf.CreateLogger<BookingEndService>());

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
async Task<DataTable> Table(string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c);
    var t = new DataTable();
    t.Load(await cmd.ExecuteReaderAsync());
    return t;
}
string Str(object? o) => o?.ToString() ?? "null";

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods", "WN_BookingEnds", "WN_InvoiceDeliveryQueue" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
long auditBefore = Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string depositsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_SecurityDeposits WHERE BookingId IN (592, 598)";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql)), depositsBefore = Str(await Scalar(depositsSql));
var scheduleRows = await Table("SELECT * FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598) ORDER BY Id");
var bookingRows = await Table("SELECT Id, EndOn, BookingStatusId, UpdatedOn, UpdatedById FROM dbo.WN_Bookings WHERE Id IN (592, 598)");
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string endsBefore = Str(await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingEnds WHERE BookingId IN (592, 598)"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, ends of 592/598={endsBefore}, schedule rows={scheduleRows.Rows.Count}");
Console.WriteLine("        max ids: " + string.Join(", ", maxBefore.Select(kv => $"{kv.Key}={kv.Value}")) + $", audit={auditBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || endsBefore != "0")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

// ---- helpers ----------------------------------------------------------------------------------------------------------------------
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares, '/', x.ApprovalStatus, '/', x.StatusId), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, i.ApprovalStatus, i.StatusId, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
async Task<int?> InvoiceId(string number) => await Scalar("SELECT Id FROM dbo.WN_Invoices WHERE InvoiceNumber = @n AND Id > @m", ("@n", number), ("@m", maxBefore["WN_Invoices"])) is object o ? Convert.ToInt32(o) : null;
async Task<string> Shares(int invoiceId) => Str(await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', CAST(Total AS DECIMAL(18,2))), ' ; ') WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", invoiceId)));
async Task<string> Header(int invoiceId) => Str(await Scalar("SELECT CONCAT(StatusId, '|', ApprovalStatus, '|', CAST(GrandTotal AS DECIMAL(18,2)), '|', CONVERT(CHAR(10), DueOn, 23), '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invoiceId)));
async Task<string> SharesAddUp(int invoiceId) => Str(await Scalar("SELECT CASE WHEN (SELECT SUM(Total) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i) = (SELECT GrandTotal FROM dbo.WN_Invoices WHERE Id = @i) THEN 'yes' ELSE 'no' END", ("@i", invoiceId)));
async Task<string> RowsOn(int invoiceId) => Str(await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', RowNo), ' ; ') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", ("@i", invoiceId)));
async Task<string> Row(int bookingId, int rowNo) => Str(await Scalar("SELECT CONCAT(CONVERT(CHAR(10), PeriodEnd, 23), '|', CAST(Total AS DECIMAL(18,2)), '|', ISNULL(CAST(InvoiceId AS NVARCHAR(20)), 'none')) FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND RowNo = @r", ("@b", bookingId), ("@r", rowNo)));
async Task<string> RowTotal(int bookingId, int rowNo) => Str(await Scalar("SELECT CAST(Total AS DECIMAL(18,2)) FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND RowNo = @r", ("@b", bookingId), ("@r", rowNo)));
async Task<int> RowCount(int bookingId) => Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", bookingId)));
async Task<string> VoucherBalance(int invoiceId) => Str(await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", invoiceId)));
async Task<string> EndOn(int bookingId) => Str(await Scalar("SELECT CONCAT(CONVERT(CHAR(10), EndOn, 23), '|', BookingStatusId) FROM dbo.WN_Bookings WHERE Id = @b", ("@b", bookingId)));
string Money(string a, string b) => (decimal.Parse(a) + decimal.Parse(b)).ToString("0.00");
int originalRows598 = scheduleRows.Select("BookingId = 598").Length;

async Task<int> BillApril(IBusinessClock clock, string what)
{
    var r = await builder.TryBillAsync(592, clock.Today, CombinedBillMode.NextMonth, null);
    Console.WriteLine($"      {what}: {r.Outcome} {r.InvoiceNumber} {r.Total:0.00} [{string.Join(",", r.BookingIds)}] {r.Message}");
    if (r.Outcome != CombinedBillOutcome.Billed || r.InvoiceId == null) throw new InvalidOperationException($"{what}: the April invoice was not made ({r.Outcome}: {r.Message}).");
    return r.InvoiceId.Value;
}
void Show(BookingEndResult r) =>
    Console.WriteLine($"      end {r.EndId}: state {r.State}, rebilled {r.RebilledInvoiceNumber ?? "none"}, delete [{string.Join(",", r.Invoices.Delete.Select(i => i.Id))}], " +
        $"cancel [{string.Join(",", r.Invoices.Cancel.Select(i => i.Id))}], attention [{string.Join(",", r.Invoices.Attention.Select(i => i.Id))}], errors [{string.Join(" | ", r.InvoiceErrors)}]");

// Puts back everything a scenario wrote: the invoices made (with their vouchers), the end records, the schedule rows and the bookings.
async Task Reset(bool align)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var tx = c.BeginTransaction();
    async Task Run(string sql, params (string, object)[] ps)
    {
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }
    await Run(@"DECLARE @inv TABLE (Id INT, No NVARCHAR(50));
        INSERT INTO @inv SELECT Id, InvoiceNumber FROM dbo.WN_Invoices WHERE Id > @m AND BookingId IN (592, 598);
        IF EXISTS (SELECT 1 FROM dbo.WN_Invoices WHERE Id > @m AND BookingId NOT IN (592, 598)) THROW 50001, 'An invoice of another booking was made meanwhile; stopping.', 1;
        DELETE FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598);   -- first: its rows point at the invoices (FK_WN_BookingSchedule_Invoice); put back below
        DECLARE @v TABLE (Id INT);
        INSERT INTO @v SELECT i.VoucherId FROM dbo.WN_Invoices i JOIN @inv x ON x.Id = i.Id WHERE i.VoucherId IS NOT NULL
        UNION SELECT vo.Id FROM dbo.Vouchers vo JOIN @inv x ON vo.RefId = x.Id AND vo.RefNo = x.No;
        DELETE FROM dbo.Ledgers WHERE VoucherId IN (SELECT Id FROM @v);
        UPDATE dbo.WN_Invoices SET VoucherId = NULL WHERE Id IN (SELECT Id FROM @inv);
        DELETE FROM dbo.Vouchers WHERE Id IN (SELECT Id FROM @v);
        DELETE cl FROM dbo.CustomerLedger cl JOIN @inv x ON cl.RefId = x.Id AND cl.RefNo = x.No;
        DELETE FROM dbo.WN_CustomerSTInvoice WHERE CustomerInvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoicePrepaidPeriods WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoiceDeliveryQueue WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoiceLines WHERE InvoiceId IN (SELECT Id FROM @inv);      -- explicit: FK_WN_InvoiceLines_Invoice is disabled on SAC400
        DELETE FROM dbo.WN_InvoiceBookings WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_Invoices WHERE Id IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_BookingEnds WHERE Id > @e AND BookingId IN (592, 598);",
        ("@m", maxBefore["WN_Invoices"]), ("@e", maxBefore["WN_BookingEnds"]));
    using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls, tx) { DestinationTableName = "dbo.WN_BookingSchedule" })
    {
        foreach (DataColumn col in scheduleRows.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
        await bulk.WriteToServerAsync(scheduleRows);
    }
    foreach (DataRow b in bookingRows.Rows)
        await Run("UPDATE dbo.WN_Bookings SET EndOn = @e, BookingStatusId = @s, UpdatedOn = @u, UpdatedById = @by WHERE Id = @id",
            ("@e", b["EndOn"]), ("@s", b["BookingStatusId"]), ("@u", b["UpdatedOn"]), ("@by", b["UpdatedById"]), ("@id", b["Id"]));
    if (align) await Run("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice));
    await tx.CommitAsync();
    doorCalls.Clear();
}
async Task CheckReset()
{
    Check("      reset: no invoice left", "null", await NewInvoices());
    Check("      reset: 592 and 598 as before (end dates, statuses)", bookingsBefore, Str(await Scalar(bookingsSql)));
    Check("      reset: 598's schedule rows back", originalRows598, await RowCount(598));
}

bool started = false;
try
{
    started = true;
    await Reset(align: true);
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");

    // S1. Made, not approved: deleted and rebuilt the same day. Then the end is cancelled, and the month is billed again as one invoice.
    Console.WriteLine("---- S1: April combined invoice waiting for approval; 598 ends on 20 April 2027");
    int x1 = await BillApril(dec15, "S1 April");
    Check("S1 the April invoice: both bookings in full", "592:315000.00 ; 598:875000.00", await Shares(x1));
    var r1 = await EndService(dec15).EndAsync(598, new DateTime(2027, 4, 20), "CMB_60 S1", null, null);
    Show(r1);
    Check("S1 no errors", "", string.Join(" | ", r1.InvoiceErrors));
    Check("S1 the April invoice is deleted (it was waiting for approval)", $"{x1}|", $"{string.Join(",", r1.Invoices.Delete.Select(i => i.Id))}|{string.Join(",", r1.Invoices.Cancel.Select(i => i.Id))}");
    Check("S1 the old invoice: deleted, rejected", "40|Rejected", string.Join("|", (await Header(x1)).Split('|').Take(2)));
    Check("S1 rebuilt with a new number", "INV-REC-C592-20270401-R2", r1.RebilledInvoiceNumber);
    int n1 = (await InvoiceId("INV-REC-C592-20270401-R2"))!.Value;
    string cut598 = await RowTotal(598, 5);
    Check("S1 598's April row is cut to 20 April and is on the new invoice", $"2027-04-20|{cut598}|{n1}", await Row(598, 5));
    Check("S1 598's later months are removed", 5, await RowCount(598));
    Check("S1 the new invoice: 592 unchanged, 598 cut", $"592:315000.00 ; 598:{cut598}", await Shares(n1));
    Check("S1 the new invoice: waiting for approval, due end of this month, total = the shares", $"61|PendingApproval|{Money("315000", cut598)}|2026-12-31|0.00",
        await Header(n1));
    Check("S1 shares add up to the header", "yes", await SharesAddUp(n1));
    Check("S1 the April rows on the new invoice", "592:3 ; 598:5", await RowsOn(n1));
    Check("S1 its voucher balances", "0.00", await VoucherBalance(n1));
    Check("S1 598 ends on 20 April, still active until then", "2027-04-20|5", await EndOn(598));
    Check("S1 no door change before the end date", 0, doorCalls.Count);

    await EndService(dec15).CancelAsync(598, null);
    Check("S1 cancel: the rebuilt invoice is deleted", "40|Rejected", string.Join("|", (await Header(n1)).Split('|').Take(2)));
    Check("S1 cancel: 598's end date is back", "2027-12-14|5", await EndOn(598));
    Check("S1 cancel: 598's rows are back, April in full and unbilled", $"{originalRows598}|2027-04-30|875000.00|none", $"{await RowCount(598)}|{await Row(598, 5)}");
    int a1 = await BillApril(dec15, "S1 April billed again");
    Check("S1 billed again as one invoice, both in full", "592:315000.00 ; 598:875000.00", await Shares(a1));
    Check("S1 its number", "INV-REC-C592-20270401-R3", Str(await Scalar("SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i", ("@i", a1))));
    await Reset(align: true);
    await CheckReset();

    // S2. Approved and unpaid: cancelled and replaced with a new number; the ending booking is the invoice's first booking.
    Console.WriteLine("---- S2: April combined invoice approved, nothing paid; 592 ends on 10 April 2027");
    int x2 = await BillApril(dec15, "S2 April");
    await Exec("UPDATE dbo.WN_Invoices SET ApprovalStatus = N'Approved' WHERE Id = @i", ("@i", x2));
    var r2 = await EndService(dec15).EndAsync(592, new DateTime(2027, 4, 10), "CMB_60 S2", null, null);
    Show(r2);
    Check("S2 no errors", "", string.Join(" | ", r2.InvoiceErrors));
    Check("S2 the April invoice is cancelled (it was approved)", $"|{x2}", $"{string.Join(",", r2.Invoices.Delete.Select(i => i.Id))}|{string.Join(",", r2.Invoices.Cancel.Select(i => i.Id))}");
    Check("S2 the old invoice: cancelled", "40|Approved", string.Join("|", (await Header(x2)).Split('|').Take(2)));
    Check("S2 replaced with a new number", "INV-REC-C592-20270401-R2", r2.RebilledInvoiceNumber);
    int n2 = (await InvoiceId("INV-REC-C592-20270401-R2"))!.Value;
    string cut592 = await RowTotal(592, 3);
    Check("S2 592's April row is cut to 10 April and is on the new invoice", $"2027-04-10|{cut592}|{n2}", await Row(592, 3));
    Check("S2 the new invoice: 592 cut, 598 unchanged", $"592:{cut592} ; 598:875000.00", await Shares(n2));
    Check("S2 the new invoice goes through approval again, with a new due date", $"61|PendingApproval|{Money(cut592, "875000")}|2026-12-31|0.00", await Header(n2));
    Check("S2 shares add up to the header", "yes", await SharesAddUp(n2));
    Check("S2 its voucher balances", "0.00", await VoucherBalance(n2));
    await Reset(align: true);
    await CheckReset();

    // S3. Part paid: left as it is, flagged for staff.
    Console.WriteLine("---- S3: April combined invoice part paid; 598 ends on 20 April 2027");
    int x3 = await BillApril(dec15, "S3 April");
    await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 100000 WHERE Id = @i", ("@i", x3));
    string before3 = await Header(x3);
    var r3 = await EndService(dec15).EndAsync(598, new DateTime(2027, 4, 20), "CMB_60 S3", null, null);
    Show(r3);
    Check("S3 flagged for staff, nothing deleted, cancelled or rebuilt", $"||{x3}|none", $"{string.Join(",", r3.Invoices.Delete.Select(i => i.Id))}|{string.Join(",", r3.Invoices.Cancel.Select(i => i.Id))}|{string.Join(",", r3.Invoices.Attention.Select(i => i.Id))}|{r3.RebilledInvoiceNumber ?? "none"}");
    Check("S3 the invoice is unchanged", before3, await Header(x3));
    Check("S3 598's April row stays on it, in full (the amount stays due on the old invoice)", $"2027-04-30|875000.00|{x3}", await Row(598, 5));
    Check("S3 no other invoice made", 1, (await NewInvoices()).Split(" ; ").Length);
    await Reset(align: true);
    await CheckReset();

    // S4. The end comes before the invoice is made: the next invoice has both, 598 cut to its end date.
    Console.WriteLine("---- S4: 598 ends on 20 April 2027 before April is billed");
    var r4 = await EndService(dec15).EndAsync(598, new DateTime(2027, 4, 20), "CMB_60 S4", null, null);
    Show(r4);
    Check("S4 no invoice touched", "|||none", $"{string.Join(",", r4.Invoices.Delete.Select(i => i.Id))}|{string.Join(",", r4.Invoices.Cancel.Select(i => i.Id))}|{string.Join(",", r4.Invoices.Attention.Select(i => i.Id))}|{r4.RebilledInvoiceNumber ?? "none"}");
    int a4 = await BillApril(dec15, "S4 April");
    string cut4 = await RowTotal(598, 5);
    Check("S4 598's April row is cut", "2027-04-20", (await Row(598, 5)).Split('|')[0]);
    Check("S4 the April invoice: 592 in full, 598's days up to its end", $"592:315000.00 ; 598:{cut4}", await Shares(a4));
    Check("S4 shares add up to the header", "yes", await SharesAddUp(a4));
    await Reset(align: true);
    await CheckReset();

    // S5. The rebuild cannot run (592's rent schedule locked elsewhere): the error is reported, and the month is not lost.
    Console.WriteLine("---- S5: April combined invoice waiting for approval; 592 locked elsewhere while 598 ends (waits the builder's lock timeout)");
    int x5 = await BillApril(dec15, "S5 April");
    BookingEndResult r5;
    await using (var held = await RentScheduleLock.AcquireResourceAsync(cs, RentScheduleLock.ResourceFor(592), 5000))
    {
        Check("S5 the lock is held", true, held != null);
        r5 = await EndService(dec15).EndAsync(598, new DateTime(2027, 4, 20), "CMB_60 S5", null, null);
    }
    Show(r5);
    Check("S5 the old invoice is deleted, nothing rebuilt", $"{x5}|none", $"{string.Join(",", r5.Invoices.Delete.Select(i => i.Id))}|{r5.RebilledInvoiceNumber ?? "none"}");
    Check("S5 the error is in the end's result", true, r5.InvoiceErrors.Count == 1 && r5.InvoiceErrors[0].StartsWith("Could not re-bill invoice INV-REC-C592-20270401 up to 20 Apr 2027"));
    Check("S5 the error is saved with the end", true, Str(await Scalar("SELECT InvoiceResultJson FROM dbo.WN_BookingEnds WHERE Id = @e", ("@e", r5.EndId))).Contains("Could not re-bill"));
    Check("S5 both April rows are on no live invoice (unbilled)", 0, Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingSchedule s JOIN dbo.WN_Invoices i ON i.Id = s.InvoiceId WHERE ((s.BookingId = 592 AND s.RowNo = 3) OR (s.BookingId = 598 AND s.RowNo = 5)) AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)")));
    int a5 = await BillApril(dec15, "S5 the next bill");
    string cut5 = await RowTotal(598, 5);
    Check("S5 the next bill bills April as one invoice, 598 cut", $"592:315000.00 ; 598:{cut5}", await Shares(a5));
    Check("S5 598's April row was cut", "2027-04-20", (await Row(598, 5)).Split('|')[0]);
    await Reset(align: true);
    await CheckReset();

    // S6. End dated today: 598 still has April's days up to today, so it is on the rebuilt invoice; the end is carried out (doors faked).
    Console.WriteLine("---- S6: business date 20 April 2027; April combined invoice waiting for approval; 598 ends today");
    var apr20 = new FixedClock(new DateTime(2027, 4, 20));
    int x6 = await BillApril(apr20, "S6 April");
    var r6 = await EndService(apr20).EndAsync(598, new DateTime(2027, 4, 20), "CMB_60 S6", null, null);
    Show(r6);
    Check("S6 no errors", "", string.Join(" | ", r6.InvoiceErrors));
    Check("S6 rebuilt with a new number", "INV-REC-C592-20270401-R2", r6.RebilledInvoiceNumber);
    int n6 = (await InvoiceId("INV-REC-C592-20270401-R2"))!.Value;
    string cut6 = await RowTotal(598, 5);
    Check("S6 the new invoice: 592 in full, 598 up to today", $"592:315000.00 ; 598:{cut6}", await Shares(n6));
    Check("S6 the new invoice: waiting for approval, due end of April", $"61|PendingApproval|{Money("315000", cut6)}|2027-04-30|0.00", await Header(n6));
    Check("S6 598's April row is cut to today and is on it", $"2027-04-20|{cut6}|{n6}", await Row(598, 5));
    Check("S6 the end is carried out: Done, 598 Ended", "Done|2027-04-20|88", $"{r6.State}|{await EndOn(598)}");
    Check("S6 doors: 598's people removed from this room only (the customer keeps 592)", "598:keep", string.Join(",", doorCalls));
    Check("S6 the old invoice is deleted", "40|Rejected", string.Join("|", (await Header(x6)).Split('|').Take(2)));
    await Reset(align: true);
    await CheckReset();

    // S7. Switch off: the end re-bills 592 alone, exactly as before.
    Console.WriteLine("---- S7: switch off; 592's April invoice on its own; 592 ends on 10 April 2027");
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'false' WHERE SettingKey = N'CombineInvoices'");
    var single = await new RecurringInvoicer(cfg, dec15, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    Check("S7 592's April invoice on its own", "Created|INV-REC-592-20270401|315000.00|null", $"{single.Status}|{single.InvoiceNumber}|{single.Total:0.00}|{(single.CombinedBookingIds == null ? "null" : "combined")}");
    var r7 = await EndService(dec15).EndAsync(592, new DateTime(2027, 4, 10), "CMB_60 S7", null, null);
    Show(r7);
    Check("S7 no errors", "", string.Join(" | ", r7.InvoiceErrors));
    var n7 = r7.RebilledInvoiceNumber == null ? null : await InvoiceId(r7.RebilledInvoiceNumber);
    Check("S7 rebilled on its own, no shares, only 592's row on it", "592|0|592:3", n7 == null ? "none" :
        $"{await Scalar("SELECT BookingId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", n7.Value))}|{await Scalar("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", n7.Value))}|{await RowsOn(n7.Value)}");
    Check("S7 its total is 592's cut April", await RowTotal(592, 3), n7 == null ? "none" : (await Header(n7.Value)).Split('|')[2]);
    await Reset(align: true);
    await CheckReset();
}
catch (Exception ex)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + ex);
}
finally
{
    async Task Step(string what, Func<Task> f)
    {
        try { await f(); }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL  clean-up step '{what}': {ex.Message}"); }
    }
    if (started) await Step("invoices, ends, schedule rows and bookings", () => Reset(align: false));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
Check("restore: their security deposit records", depositsBefore, Str(await Scalar(depositsSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"Audit rows written meanwhile (kept): {await Scalar("SELECT STRING_AGG(CONCAT(EntityName, ' ', Operation, ' x', n), ', ') FROM (SELECT EntityName, Operation, COUNT(*) n FROM dbo.WN_AuditLog WHERE AuditId > @m GROUP BY EntityName, Operation) x", ("@m", auditBefore))}");
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}

/// <summary>Door removal, faked: records the call and touches no door machine. Any other door call fails the test.</summary>
public class DoorFake : DispatchProxy
{
    private List<string> _calls = null!;
    public static IHikEnrollmentService Create(List<string> calls)
    {
        var p = Create<IHikEnrollmentService, DoorFake>();
        ((DoorFake)(object)p)._calls = calls;
        return p;
    }
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        if (m?.Name == nameof(IHikEnrollmentService.RemoveBookingPeopleAsync))
        {
            _calls.Add($"{a![0]}:{((bool)a[1]! ? "delete" : "keep")}");
            return Task.FromResult(new BookingEndDoorResult(0, 0, 0, new List<string>(), new List<string>()));
        }
        throw new InvalidOperationException($"CMB_60: door call {m?.Name} is not expected.");
    }
}
