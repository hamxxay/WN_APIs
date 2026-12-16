using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 2.6 check on SAC400: the Billing Automation job's run (RecurringBillingRun) with combined invoices, on a chosen due list:
// 592 and 598 (WN00003, rent schedules, lined up to bill April 2027 next, as in CMB_47) and 554 (WN00003, no rent schedule:
// dbo.WN_Invoice_CreateRecurring bills its January 2027). Three runs, each followed by removing every invoice it made:
//   A. switch off              -> three separate invoices, exactly as before;
//   B. switch on, 592 598 554  -> one combined invoice (592 + 598), 598 left alone as already billed, 554 on its own: two invoices;
//   C. switch on, 598 592 554  -> the same, started from 598.
// The finally block always restores the switch, 592's March row and the customer option, and checks nothing is left.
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
var log = lf.CreateLogger("BillingRun");
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var clock = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;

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
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (554, 592, 598)";
string depositsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_SecurityDeposits WHERE BookingId IN (554, 592, 598)";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql)), depositsBefore = Str(await Scalar(depositsSql));
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}");
Console.WriteLine("        max ids: " + string.Join(", ", maxBefore.Select(kv => $"{kv.Key}={kv.Value}")) + $", audit={auditBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

// The due rows: 554 as WN_Billing_GetDueBookings gives it today; 592 and 598 as it would give them before their April.
DueBooking Due554 = new();
await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    await using var cmd = new SqlCommand("dbo.WN_Billing_GetDueBookings", c) { CommandType = System.Data.CommandType.StoredProcedure };
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        if (r.GetInt32(r.GetOrdinal("BookingId")) == 554)
            Due554 = new DueBooking
            {
                BookingId = 554, ContractStart = r.GetDateTime(r.GetOrdinal("ContractStart")), ContractEnd = r.GetDateTime(r.GetOrdinal("ContractEnd")),
                MonthlyRent = r.GetDecimal(r.GetOrdinal("MonthlyRent")), BillingPeriodMonths = r.GetInt32(r.GetOrdinal("BillingPeriodMonths")),
                SecurityDepositCharged = r.GetBoolean(r.GetOrdinal("SecurityDepositCharged")),
                CurrentPeriodStart = r.IsDBNull(r.GetOrdinal("CurrentPeriodStart")) ? null : r.GetDateTime(r.GetOrdinal("CurrentPeriodStart")),
                CurrentPeriodEnd = r.IsDBNull(r.GetOrdinal("CurrentPeriodEnd")) ? null : r.GetDateTime(r.GetOrdinal("CurrentPeriodEnd")),
                NextBillingDate = r.IsDBNull(r.GetOrdinal("NextBillingDate")) ? null : r.GetDateTime(r.GetOrdinal("NextBillingDate"))
            };
}
Check("554 is in today's due list, next 2027-01-01", "554|2027-01-01", $"{Due554.BookingId}|{Due554.NextBillingDate:yyyy-MM-dd}");
DueBooking Sched(int id, DateTime start, DateTime end) => new()
{
    BookingId = id, ContractStart = start, ContractEnd = end, BillingPeriodMonths = 3, SecurityDepositCharged = true,
    CurrentPeriodStart = new DateTime(2027, 3, 1), CurrentPeriodEnd = new DateTime(2027, 3, 31), NextBillingDate = new DateTime(2027, 4, 1)
};
var due592 = Sched(592, new DateTime(2026, 11, 24), new DateTime(2027, 11, 20));
var due598 = Sched(598, new DateTime(2026, 12, 14), new DateTime(2027, 12, 14));

var made = new List<int>();   // every invoice a run made, removed after each scenario
async Task<IReadOnlyList<RecurringBillingItem>> Run(string name, ICombinedInvoiceBuilder? combined, params DueBooking[] due)
{
    Console.WriteLine($"---- run {name}: {string.Join(", ", due.Select(d => d.BookingId))}");
    var run = new RecurringBillingRun(cs, log, schedule, clock, combined);
    await using var conn = new SqlConnection(cs);
    await conn.OpenAsync();
    await using (var set = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;", conn)) await set.ExecuteNonQueryAsync();
    var items = await run.BillAsync(conn, due, CancellationToken.None);
    foreach (var i in items)
    {
        Console.WriteLine($"      {i.BookingId}: {i.Outcome} {i.InvoiceId} {i.Detail} {(i.CombinedWith.Count > 0 ? "with " + string.Join(",", i.CombinedWith) : "")}");
        if (i.InvoiceId is int id && !made.Contains(id)) made.Add(id);
    }
    return items;
}
string Summary(IReadOnlyList<RecurringBillingItem> items) => string.Join(" ; ", items.Select(i => $"{i.BookingId}:{i.Outcome}"));
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
async Task RemoveMade(bool check = true)
{
    foreach (int id in made)
        await Exec(@"SET XACT_ABORT ON; BEGIN TRAN;
            DECLARE @no NVARCHAR(50) = (SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i AND Id > @m AND BookingId IN (554, 592, 598));
            IF @no IS NULL THROW 50001, 'Not a test invoice', 1;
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
            DELETE FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i;      -- explicit: FK_WN_InvoiceLines_Invoice is disabled on SAC400
            DELETE FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i;
            DELETE FROM dbo.WN_Invoices WHERE Id = @i;
            COMMIT;", ("@i", id), ("@m", maxBefore["WN_Invoices"]));
    Console.WriteLine($"      removed invoices {string.Join(", ", made)}");
    made.Clear();
    if (check) Check("      nothing left after the clean-up", "null", await NewInvoices());
}

bool aligned = false;
try
{
    Check("align 592's March row (592 and 598 both bill April next)", 1,
        await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;

    // A. Switch off: exactly as before, three invoices.
    var a = await Run("A (switch off)", builder, due592, due598, Due554);
    Check("A outcomes", "592:Billed ; 598:Billed ; 554:Billed", Summary(a));
    var newA = await NewInvoices();
    Check("A three separate invoices, no shares", true,
        newA.Contains("INV-REC-592-20270401/592/315000/0") && newA.Contains("INV-REC-598-20270401/598/875000/0") && newA.Split(" ; ").Length == 3 && newA.Split(" ; ")[2].Contains("/554/") && newA.Split(" ; ")[2].EndsWith("/0"));
    Console.WriteLine($"      {newA}");
    await RemoveMade();

    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");

    // B. Switch on: one combined invoice and 554 on its own.
    var bRun = await Run("B (switch on)", builder, due592, due598, Due554);
    Check("B outcomes", "592:BilledCombined ; 598:OnCombinedInvoice ; 554:Billed", Summary(bRun));
    Check("B 592's invoice covers 592 and 598", "592,598", string.Join(",", bRun[0].CombinedWith));
    var newB = await NewInvoices();
    Console.WriteLine($"      {newB}");
    Check("B exactly two invoices", 2, newB.Split(" ; ").Length);
    Check("B the combined one", "INV-REC-C592-20270401/592/1190000/2", newB.Split(" ; ")[0]);
    Check("B 554 on its own (no shares)", true, newB.Split(" ; ")[1].Contains("/554/") && newB.Split(" ; ")[1].EndsWith("/0"));
    Check("B 592 and 598 April rows on the combined invoice", "592:3 ; 598:5",
        await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', RowNo), ' ; ') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", ("@i", bRun[0].InvoiceId!.Value)));
    Check("B no May row billed", 0, await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingSchedule s JOIN dbo.WN_Invoices i ON i.Id = s.InvoiceId WHERE s.BookingId IN (592, 598) AND s.PeriodStart >= '2027-05-01'"));
    Check("B the combined voucher balances", "0.00", await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", bRun[0].InvoiceId!.Value)));
    await RemoveMade();

    // C. Switch on, started from 598.
    var cRun = await Run("C (switch on, 598 first)", builder, due598, due592, Due554);
    Check("C outcomes", "598:BilledCombined ; 592:OnCombinedInvoice ; 554:Billed", Summary(cRun));
    var newC = await NewInvoices();
    Console.WriteLine($"      {newC}");
    Check("C exactly two invoices, the combined one headed by 592", true, newC.Split(" ; ").Length == 2 && newC.Split(" ; ")[0] == "INV-REC-C592-20270401/592/1190000/2");
    await RemoveMade();

    // D. No builder registered (the job before 2.6, or a host without it): as before.
    var dRun = await Run("D (no builder, switch on)", null, due592, due598);
    Check("D outcomes", "592:Billed ; 598:Billed", Summary(dRun));
    await RemoveMade();
}
catch (Exception e)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + e);
}
finally
{
    // Each step on its own, so one failing never stops the others; the checks come after.
    async Task Step(string what, Func<Task> f)
    {
        try { await f(); }
        catch (Exception e) { fail++; Console.WriteLine($"FAIL  clean-up step '{what}': {e.Message}"); }
    }
    if (made.Count > 0) await Step("remove the invoices made", () => RemoveMade(check: false));
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 554, 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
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
