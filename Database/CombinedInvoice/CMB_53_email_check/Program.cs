using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.InvoiceContent;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 3.3 check on SAC400: the invoice e-mail names every booking's space. NO E-MAIL IS SENT: the e-mail and 1Bill services are
// fakes that record the call (the 1Bill fake never calls EzPay).
//   O. Ordinary invoice 599, the send path (InvoiceController.SendInvoiceEmailCoreAsync): the space name is the one the e-mail
//      procedure gives, as before; the PDF is attached.
//   A. The April combined invoice of 592 + 598, the send path: "Office 345 (#592), Office 343 (#598)", the PDF attached.
//   B. The same invoice through the e-mail retry loop (InvoiceDeliveryRetryService, its real queue code): one queue row is added for
//      it with an address at example.invalid, so even another running service could not reach a person. The same space label, the
//      PDF attached (before 3.2's fix the retry PDF always failed), and the row ends Sent.
// It refuses to run if the delivery queue has any Pending row, because the retry loop claims every due row.
// Customer names and addresses are never printed. Everything made is removed; the finally block restores the switch, 592's March
// row and the content stamp of 599.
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
var clock = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;
const string TestAddress = "cmb53-retry-test@example.invalid";

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}
async Task<object?> Scalar(string sql, params (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c);
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}
async Task<int> Exec(string sql, params (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c);
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    return await cmd.ExecuteNonQueryAsync();
}
string Str(object? o) => o?.ToString() ?? "null";
async Task<string> EmailProcSpace(int id)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("dbo.WN_GetInvoiceEmailData", c) { CommandType = System.Data.CommandType.StoredProcedure };
    cmd.Parameters.AddWithValue("@InvoiceId", id);
    await using var r = await cmd.ExecuteReaderAsync();
    return await r.ReadAsync() && r["SpaceName"] is string s ? s : "WorkNest Workspace";
}

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods", "WN_InvoiceDeliveryQueue" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string queueSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_InvoiceDeliveryQueue";
string inv599Sql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Invoices WHERE Id = 599";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql)), queueBefore = Str(await Scalar(queueSql)), inv599Before = Str(await Scalar(inv599Sql));
object? stamp599 = await Scalar("SELECT InvoiceContentVersionId FROM dbo.WN_Invoices WHERE Id = 599");
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
int pendingBefore = Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_InvoiceDeliveryQueue WHERE Status = 'Pending'"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, pending queue rows={pendingBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || pendingBefore != 0)
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

// ---- fakes: nothing leaves this machine ------------------------------------------------------------------------------------------
var mails = new List<Dictionary<string, object?>>();
var email = Recorder<IEmailService>.Create(mails);
var oneBill = Recorder<IOneBillService>.Create(new List<Dictionary<string, object?>>());

InvoiceController Controller()
{
    var ctl = new InvoiceController(null!, null!, new DbRepository(cfg), null!, cfg, email, clock, oneBill,
        new InvoiceContentResolver(new InvoiceContentRepository(cfg)));
    var services = new ServiceCollection();
    services.AddLogging();
    ctl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() } };
    return ctl;
}
async Task<(bool ok, string message)> Send(int id)
{
    var m = typeof(InvoiceController).GetMethod("SendInvoiceEmailCoreAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    await using var conn = new SqlConnection(cs);
    await conn.OpenAsync();
    var t = (Task<(bool, string)>)m.Invoke(Controller(), new object[] { id, conn })!;
    return await t;
}
async Task RetryLoop()
{
    var svc = (InvoiceDeliveryRetryService)RuntimeHelpers.GetUninitializedObject(typeof(InvoiceDeliveryRetryService));
    var services = new ServiceCollection();
    services.AddSingleton(email);
    services.AddSingleton(oneBill);
    services.AddSingleton<IBusinessClock>(clock);
    services.AddScoped<IInvoiceContentResolver>(_ => new InvoiceContentResolver(new InvoiceContentRepository(cfg)));
    void Set(string field, object value) => typeof(InvoiceDeliveryRetryService).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(svc, value);
    Set("_logger", lf.CreateLogger<InvoiceDeliveryRetryService>());
    Set("_connectionString", cs);
    Set("_serviceProvider", services.BuildServiceProvider());
    var m = typeof(InvoiceDeliveryRetryService).GetMethod("ProcessPendingDeliveryQueueAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
    await (Task)m.Invoke(svc, new object[] { CancellationToken.None })!;
}
string Pdf(Dictionary<string, object?> call) => call["pdfBytes"] is byte[] b && b.Length > 4 && Encoding.ASCII.GetString(b, 0, 4) == "%PDF" ? "attached" : "missing";

var made = new List<int>();
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
async Task RemoveMade()
{
    await Exec("DELETE FROM dbo.WN_InvoiceDeliveryQueue WHERE Id > @m", ("@m", maxBefore["WN_InvoiceDeliveryQueue"]));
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
    Console.WriteLine($"      removed invoices {string.Join(", ", made)} and the queue rows added");
    made.Clear();
}

bool aligned = false;
try
{
    // O. An ordinary invoice: the space name as before.
    Console.WriteLine("---- O: ordinary invoice 599, the send path");
    string space599 = await EmailProcSpace(599);
    var o = await Send(599);
    Check("O sent (to the fake)", "True|1", $"{o.ok}|{mails.Count}");
    Check("O space name as the e-mail procedure gives it", space599, Str(mails.LastOrDefault()?["spaceName"]));
    Check("O PDF", "attached", mails.Count > 0 ? Pdf(mails[^1]) : "no call");
    mails.Clear();

    // Make the April combined invoice, as in CMB_49 B1.
    Console.WriteLine("---- make the April combined invoice of 592 + 598");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var made1 = await new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    if (made1.InvoiceId is int mid) made.Add(mid);
    Check("combined invoice made", "INV-REC-C592-20270401/592/1190000/2", await NewInvoices());
    int inv = made.Single();
    Console.WriteLine($"      the e-mail procedure alone would say: {await EmailProcSpace(inv)}");

    // A. The send path (approval, manual send, auto-send).
    Console.WriteLine("---- A: the send path");
    var a = await Send(inv);
    Check("A sent (to the fake)", "True|1", $"{a.ok}|{mails.Count}");
    Check("A names both spaces with their bookings", "Office 345 (#592), Office 343 (#598)", Str(mails.LastOrDefault()?["spaceName"]));
    Check("A invoice number and total", "INV-REC-C592-20270401|1190000.00", $"{mails.LastOrDefault()?["challanNumber"]}|{Convert.ToDecimal(mails.LastOrDefault()?["totalPayable"] ?? 0m):0.00}");
    Check("A PDF", "attached", mails.Count > 0 ? Pdf(mails[^1]) : "no call");
    Check("A nothing queued", 0, Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_InvoiceDeliveryQueue WHERE Id > @m", ("@m", maxBefore["WN_InvoiceDeliveryQueue"]))));
    mails.Clear();

    // B. The retry loop, on one queue row for this invoice.
    Console.WriteLine("---- B: the e-mail retry loop");
    await Exec("UPDATE dbo.WN_Invoices SET ApprovalStatus = 'Approved' WHERE Id = @i", ("@i", inv));   // the loop skips PendingApproval
    await Exec("INSERT INTO dbo.WN_InvoiceDeliveryQueue (InvoiceId, BookingId, TargetEmail, Attempts, Status) VALUES (@i, 592, @e, 0, 'Pending')", ("@i", inv), ("@e", TestAddress));
    await RetryLoop();
    Check("B one e-mail, to the test address only", $"1|{TestAddress}", $"{mails.Count}|{Str(mails.LastOrDefault()?["toEmail"])}");
    Check("B names both spaces with their bookings", "Office 345 (#592), Office 343 (#598)", Str(mails.LastOrDefault()?["spaceName"]));
    Check("B PDF", "attached", mails.Count > 0 ? Pdf(mails[^1]) : "no call");
    Check("B the queue row ends Sent", "Sent|1", Str(await Scalar("SELECT CONCAT(Status, '|', Attempts) FROM dbo.WN_InvoiceDeliveryQueue WHERE Id > @m AND InvoiceId = @i", ("@m", maxBefore["WN_InvoiceDeliveryQueue"]), ("@i", inv))));
    mails.Clear();

    await RemoveMade();
    Check("nothing left after the clean-up", "null", await NewInvoices());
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
    await Step("remove what was made", RemoveMade);
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
    await Step("content stamp of 599", () => Exec("UPDATE dbo.WN_Invoices SET InvoiceContentVersionId = @v WHERE Id = 599 AND ISNULL(InvoiceContentVersionId, -1) <> ISNULL(@v, -1)", ("@v", stamp599)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
Check("restore: the delivery queue", queueBefore, Str(await Scalar(queueSql)));
Check("restore: invoice 599", inv599Before, Str(await Scalar(inv599Sql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

/// <summary>A fake of any service interface: records each call's arguments by name and returns a finished task with the default value.</summary>
public class Recorder<T> : DispatchProxy where T : class
{
    private List<Dictionary<string, object?>> _calls = new();
    public static T Create(List<Dictionary<string, object?>> calls)
    {
        var p = Create<T, Recorder<T>>();
        ((Recorder<T>)(object)p)._calls = calls;
        return p;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var call = new Dictionary<string, object?> { ["_method"] = method!.Name };
        var ps = method.GetParameters();
        for (int i = 0; i < ps.Length; i++) call[ps[i].Name!] = args?[i];
        if (method.Name == "SendChallanEmailAsync") _calls.Add(call);
        var rt = method.ReturnType;
        if (rt == typeof(Task)) return Task.CompletedTask;
        if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = rt.GetGenericArguments()[0];
            var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { value });
        }
        return rt.IsValueType && rt != typeof(void) ? Activator.CreateInstance(rt) : null;
    }
}

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
