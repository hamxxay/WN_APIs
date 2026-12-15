using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 2.7 check on SAC400: the two manual buttons with combined invoices.
//   generate-recurring-invoice -> RecurringInvoicer.CreateAsync (also called here directly);
//   generate-next-invoice      -> InvoiceController.GenerateNextInvoiceCoreAsync.
// 592 and 598 (WN00003, rent schedules) are lined up to bill April 2027 next, as in CMB_47 and CMB_48.
//   A. switch off, the invoicer                    -> 592 alone, exactly as before;
//   B. switch on, the invoicer for 592, then 598     -> April combined, then the second press bills May combined;
//   C. switch on, generate-next-invoice 598, then 592 -> the same through the controller; the answer names the invoice and its bookings,
//                                                       and it waits in the PendingApproval queue (no e-mail);
//   D. generate-recurring-invoice with AutoApproveAndSend, the invoicer not registered (the controller's fallback) -> combined, NOT approved;
//   E. the invoicer with ExactPeriod (End booking's re-bill)  -> April combined (phase 4.1: a re-bill rebuilds the month for every booking on it);
//   F. 598's rent-schedule lock held elsewhere       -> the invoicer answers Busy and generate-next-invoice 409, nothing made;
//   G. generate-recurring-invoice with no builder at all -> 592 alone, as before.
// Every invoice made is removed after its scenario. The finally block always restores the switch, 592's March row and the customer option.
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
var clock = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;
RecurringInvoicer Invoicer(ICombinedInvoiceBuilder? combined) => new(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, combined);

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
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string depositsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_SecurityDeposits WHERE BookingId IN (592, 598)";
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

// ---- the controller, as ASP.NET would call it (services it does not touch on these paths are null) ----------------------------------
InvoiceController Controller(bool withBuilder, bool withInvoicer)
{
    var services = new ServiceCollection();
    services.AddSingleton<ILoggerFactory>(lf);
    services.AddLogging();
    services.AddSingleton<IBookingScheduleService>(schedule);
    if (withBuilder) services.AddSingleton<ICombinedInvoiceBuilder>(builder);
    if (withInvoicer) services.AddSingleton<IRecurringInvoicer>(Invoicer(withBuilder ? builder : null));
    var ctl = new InvoiceController(null!, null!, null!, null!, cfg, null!, clock, null!);
    ctl.ControllerContext = new ControllerContext
    {
        HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), User = new ClaimsPrincipal(new ClaimsIdentity()) }
    };
    return ctl;
}
(int status, JsonElement body) Answer(IActionResult r)
{
    var o = r as ObjectResult;
    int status = o?.StatusCode ?? (r as StatusCodeResult)?.StatusCode ?? -1;
    if (o != null && o.StatusCode == null) status = r is OkObjectResult ? 200 : r is ConflictObjectResult ? 409 : -1;
    var body = JsonSerializer.SerializeToElement(o?.Value);
    Console.WriteLine($"      answer {status}: {body}");
    return (status, body);
}
string P(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
    ? (v.ValueKind == JsonValueKind.Array ? string.Join(",", v.EnumerateArray().Select(x => x.ToString())) : v.ToString()) : "missing";

var made = new List<int>();   // every invoice made, removed after each scenario
void Made(int? id) { if (id is int i && !made.Contains(i)) made.Add(i); }
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares, '/', x.ApprovalStatus), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, i.ApprovalStatus, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
async Task<string> RowsOn(int invoiceId) => Str(await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', RowNo), ' ; ') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", ("@i", invoiceId)));
async Task<string> VoucherBalance(int invoiceId) => Str(await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", invoiceId)));
async Task RemoveMade(bool check = true)
{
    // Newest first (May before April), so each schedule row is freed by the invoice that took it.
    foreach (int id in made.OrderByDescending(x => x))
        await Exec(@"SET XACT_ABORT ON; BEGIN TRAN;
            DECLARE @no NVARCHAR(50) = (SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i AND Id > @m AND BookingId IN (592, 598));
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

    // A. Switch off: the invoicer bills 592 alone, exactly as before.
    Console.WriteLine("---- A: switch off, the invoicer for 592");
    var a = await Invoicer(builder).CreateAsync(new RecurringInvoiceRequest(592));
    Made(a.InvoiceId);
    Check("A created, from the schedule, not combined", "Created|True|null", $"{a.Status}|{a.FromSchedule}|{(a.CombinedBookingIds == null ? "null" : string.Join(",", a.CombinedBookingIds))}");
    Check("A 592 alone", "INV-REC-592-20270401/592/315000/0/PendingApproval", await NewInvoices());
    await RemoveMade();

    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");

    // B. Switch on: the invoicer for 592 bills April combined; pressing again (for 598) bills May combined.
    Console.WriteLine("---- B: switch on, the invoicer for 592, then again for 598");
    var b1 = await Invoicer(builder).CreateAsync(new RecurringInvoiceRequest(592));
    Made(b1.InvoiceId);
    Console.WriteLine($"      {b1.Status}: {b1.Message}");
    Check("B1 created, combined with 592 and 598", "Created|True|592,598|PendingApproval", $"{b1.Status}|{b1.FromSchedule}|{string.Join(",", b1.CombinedBookingIds ?? Array.Empty<int>())}|{b1.ApprovalStatus}");
    Check("B1 number and total", "INV-REC-C592-20270401|1190000.00|2027-04-01|2027-04-30", $"{b1.InvoiceNumber}|{b1.Total:0.00}|{b1.PeriodStart:yyyy-MM-dd}|{b1.PeriodEnd:yyyy-MM-dd}");
    Check("B1 message", "Combined invoice INV-REC-C592-20270401 for bookings #592 and #598 (1 Apr 2027 - 30 Apr 2027) was created and placed in the PendingApproval queue. It is sent once it is approved.", b1.Message);
    Check("B1 April rows on it", "592:3 ; 598:5", await RowsOn(b1.InvoiceId!.Value));
    Check("B1 voucher balances", "0.00", await VoucherBalance(b1.InvoiceId!.Value));
    var b2 = await Invoicer(builder).CreateAsync(new RecurringInvoiceRequest(598));
    Made(b2.InvoiceId);
    Console.WriteLine($"      {b2.Status}: {b2.Message}");
    Check("B2 the second press bills May, combined", "Created|INV-REC-C592-20270501|1190000.00|592,598", $"{b2.Status}|{b2.InvoiceNumber}|{b2.Total:0.00}|{string.Join(",", b2.CombinedBookingIds ?? Array.Empty<int>())}");
    Check("B2 May rows on it", "592:4 ; 598:6", await RowsOn(b2.InvoiceId!.Value));
    Check("B two combined invoices, both waiting for approval",
        "INV-REC-C592-20270401/592/1190000/2/PendingApproval ; INV-REC-C592-20270501/592/1190000/2/PendingApproval", await NewInvoices());
    await RemoveMade();

    // C. generate-next-invoice for 598, then again for 592.
    Console.WriteLine("---- C: switch on, generate-next-invoice for 598, then for 592");
    var (c1s, c1) = Answer(await Controller(withBuilder: true, withInvoicer: true).GenerateNextInvoiceForBooking(598));
    Made(int.TryParse(P(c1, "invoiceId"), out var c1id) ? c1id : null);
    Check("C1 200, combined, 592 and 598", "200|True|592,598", $"{c1s}|{P(c1, "isCombined")}|{P(c1, "combinedBookingIds")}");
    Check("C1 the invoice and month", "INV-REC-C592-20270401|1190000.00|2027-04-01T00:00:00|2027-04-30T00:00:00",
        $"{P(c1, "invoiceNumber")}|{P(c1, "grandTotal")}|{P(c1, "billingPeriodStart")}|{P(c1, "billingPeriodEnd")}");
    Check("C1 waits for approval, nothing e-mailed", "PendingApproval|False", $"{P(c1, "approvalStatus")}|{P(c1, "emailSent")}");
    Check("C1 the message names the invoice and its bookings", true, P(c1, "message").StartsWith("Combined invoice INV-REC-C592-20270401 for bookings #592 and #598 (1 Apr 2027 - 30 Apr 2027)"));
    var (c2s, c2) = Answer(await Controller(withBuilder: true, withInvoicer: true).GenerateNextInvoiceForBooking(592));
    Made(int.TryParse(P(c2, "invoiceId"), out var c2id) ? c2id : null);
    Check("C2 the second press bills May, combined", "200|INV-REC-C592-20270501|592,598", $"{c2s}|{P(c2, "invoiceNumber")}|{P(c2, "combinedBookingIds")}");
    Check("C both in the database, waiting for approval",
        "INV-REC-C592-20270401/592/1190000/2/PendingApproval ; INV-REC-C592-20270501/592/1190000/2/PendingApproval", await NewInvoices());
    await RemoveMade();

    // D. generate-recurring-invoice asking to approve and send, with the invoicer not registered: the controller's own invoicer combines,
    //    and a combined invoice is never approved or sent by the button.
    Console.WriteLine("---- D: generate-recurring-invoice, AutoApproveAndSend, the controller's fallback invoicer");
    var (ds, d) = Answer(await Controller(withBuilder: true, withInvoicer: false).GenerateRecurringInvoiceForBooking(592, new GenerateRecurringInvoiceRequest { AutoApproveAndSend = true }));
    Made(int.TryParse(P(d, "invoiceId"), out var did) ? did : null);
    Check("D 200, combined, not approved, not e-mailed", "200|True|592,598|PendingApproval|False",
        $"{ds}|{P(d, "isCombined")}|{P(d, "combinedBookingIds")}|{P(d, "approvalStatus")}|{P(d, "emailSent")}");
    Check("D in the database: still waiting for approval", "INV-REC-C592-20270401/592/1190000/2/PendingApproval", await NewInvoices());
    await RemoveMade();

    // E. ExactPeriod (End booking's re-bill): since phase 4.1 the month is billed for every booking that combines in it (CMB_60 tests the end itself).
    Console.WriteLine("---- E: switch on, the invoicer with ExactPeriod for 592's April");
    var e = await Invoicer(builder).CreateAsync(new RecurringInvoiceRequest(592, new DateTime(2027, 4, 1), new DateTime(2027, 4, 30), ExactPeriod: true));
    Made(e.InvoiceId);
    Check("E created, combined with 592 and 598", "Created|592,598", $"{e.Status}|{(e.CombinedBookingIds == null ? "null" : string.Join(",", e.CombinedBookingIds))}");
    Check("E one invoice for both", "INV-REC-C592-20270401/592/1190000/2/PendingApproval", await NewInvoices());
    await RemoveMade();

    // F. 598's rent-schedule lock held by another session: both buttons say busy, nothing is made.
    Console.WriteLine("---- F: 598's rent-schedule lock held elsewhere (each call waits the builder's lock timeout)");
    await using (var held = await RentScheduleLock.AcquireResourceAsync(cs, RentScheduleLock.ResourceFor(598), 5000))
    {
        Check("F the lock is held", true, held != null);
        var f1 = await Invoicer(builder).CreateAsync(new RecurringInvoiceRequest(592));
        Made(f1.InvoiceId);
        Console.WriteLine($"      {f1.Status}: {f1.Message}");
        Check("F1 the invoicer answers Busy", "Busy", f1.Status);
        var (f2s, f2) = Answer(await Controller(withBuilder: true, withInvoicer: true).GenerateNextInvoiceForBooking(592));
        Made(int.TryParse(P(f2, "invoiceId"), out var f2id) ? f2id : null);
        Check("F2 generate-next-invoice answers 409", 409, f2s);
        Check("F nothing made", "null", await NewInvoices());
    }
    if (made.Count > 0) await RemoveMade();

    // G. No builder registered at all (a host without it): generate-recurring-invoice bills 592 alone, as before.
    Console.WriteLine("---- G: switch on, generate-recurring-invoice with no builder registered");
    var (gs, g) = Answer(await Controller(withBuilder: false, withInvoicer: false).GenerateRecurringInvoiceForBooking(592, null));
    Made(int.TryParse(P(g, "invoiceId"), out var gid) ? gid : null);
    Check("G 200, not combined", "200|missing", $"{gs}|{P(g, "isCombined")}");
    Check("G 592 alone", "INV-REC-592-20270401/592/315000/0/PendingApproval", await NewInvoices());
    await RemoveMade();
}
catch (Exception ex)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + ex);
}
finally
{
    // Each step on its own, so one failing never stops the others; the checks come after.
    async Task Step(string what, Func<Task> f)
    {
        try { await f(); }
        catch (Exception ex) { fail++; Console.WriteLine($"FAIL  clean-up step '{what}': {ex.Message}"); }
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
