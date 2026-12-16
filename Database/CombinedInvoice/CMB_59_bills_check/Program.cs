using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 3.6 check on SAC400: the customer's bills (api/invoice/my) and the door notice (booking/my) with a combined invoice.
//   B. Before: the customer of 592 / 598's bills and bookings (hashed; they name the customer, never printed).
//   C. The April combined invoice of 592 + 598 (as in CMB_49): ONE bill, both spaces with their booking numbers, both booking ids,
//      the whole invoice's total and balance (unpaid, then half paid); every other bill unchanged.
//   D. Door notice, with a suspension of 598 on the combined invoice FAKED in the repository (no row is written: a real one could
//      make a running suspension job block the door machines): the bill shows it though the invoice names 592, and 598's notice
//      names both bookings. Without the fake, nothing is suspended by it.
//   E. Everything removed: the bills and bookings are exactly as before.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var today = new DateTime(2026, 12, 15);
var Inv = CultureInfo.InvariantCulture;

async Task<object?> ScalarAsync(string sql, params (string, object?)[] ps)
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
string Str(object? o) => o == null ? "null" : o is decimal d ? d.ToString("0.00", Inv) : Convert.ToString(o, Inv) ?? "null";
string Hash(object o) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(o))));

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    string e = Str(expected), a = Str(actual);
    bool ok = e == a;
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{e}], got [{a}]");
}

string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods", "WN_HIK_BookingAccessSuspensions" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await ScalarAsync($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string scheduleBefore = Str(await ScalarAsync(scheduleSql));
string switchBefore = Str(await ScalarAsync("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await ScalarAsync("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await ScalarAsync("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string sameUser = Str(await ScalarAsync("SELECT COUNT(DISTINCT UserId) FROM dbo.WN_Bookings WHERE Id IN (592, 598)"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, users of 592/598={sameUser}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || sameUser != "1")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}
// The customer's e-mail: used to call the service as the customer does, never printed.
string email = (string)(await ScalarAsync("SELECT u.Email FROM dbo.WN_Bookings b JOIN dbo.WN_Users u ON u.Id = b.UserId WHERE b.Id = 592"))!;

var clock = new FixedClock(today);
var proxy = DbProxy.Create(new DbRepository(cfg));
var svc = new BookingService((IDbRepository)proxy, null!, null!, new OrderStatusService(new DbRepository(cfg)), clock);
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Warning));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
const int AlignInvoice = 599;

var made = new List<int>();
async Task RemoveMade()
{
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
    if (made.Count > 0) Console.WriteLine($"      removed invoices {string.Join(", ", made)}");
    made.Clear();
}

// B. Before.
var bills0 = await svc.GetMyBillsAsync(email);
var bookings0 = (await svc.GetMyBookingsAsync(email)).ToList();
string billsHash0 = Hash(bills0), itemsHash0 = Hash(bills0.Items), bookingsHash0 = Hash(bookings0);
Console.WriteLine($"Before: {bills0.Items.Count} bills, {bookings0.Count} bookings");
Check("B no bill is combined yet", 0, bills0.Items.Count(b => b.IsCombined));

bool aligned = false;
try
{
    Console.WriteLine("---- make the April combined invoice of 592 + 598");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var made1 = await new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    if (made1.InvoiceId is int mid) made.Add(mid);
    int inv = made.Single();
    string invNo = Str(await ScalarAsync("SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv)));
    Check("combined invoice made", "INV-REC-C592-20270401", invNo);
    // The customer sees invoices once approved (the C# list reads every status; approval does not change the row).
    await Exec("UPDATE dbo.WN_Invoices SET ApprovalStatus = 'Approved' WHERE Id = @i", ("@i", inv));

    Console.WriteLine("---- C: one bill for both bookings");
    var bills1 = await svc.GetMyBillsAsync(email);
    var mine = bills1.Items.Where(b => b.InvoiceId == inv).ToList();
    Check("C the invoice is ONE bill", 1, mine.Count);
    var bill = mine.FirstOrDefault();
    Check("C it is combined", "True", bill?.IsCombined);
    Check("C both bookings", "592,598", bill?.BookingIds == null ? "none" : string.Join(",", bill.BookingIds));
    Check("C both spaces with their numbers", "Office 345 (#592), Office 343 (#598)", bill?.SpaceName);
    Check("C the whole invoice's total", "1190000.00", bill?.Total);
    Check("C the whole invoice's balance", "1190000.00", bill?.Balance);
    Check("C the due total grows by the invoice once", Str(bills0.Summary.DueTotal + 1190000m), bills1.Summary.DueTotal);
    Check("C every other bill unchanged", itemsHash0, Hash(bills1.Items.Where(b => b.InvoiceId != inv).ToList()));
    Check("C no new challan bill for 598", bills0.Items.Count(b => b.Kind == "challan"), bills1.Items.Count(b => b.Kind == "challan"));
    await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 595000, StatusId = 12 WHERE Id = @i", ("@i", inv));
    var half = (await svc.GetMyBillsAsync(email)).Items.FirstOrDefault(b => b.InvoiceId == inv);
    Check("C half paid: paid and balance", "595000.00|595000.00", half == null ? "none" : $"{Str(half.Paid)}|{Str(half.Balance)}");
    await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 0, StatusId = 61 WHERE Id = @i", ("@i", inv));

    Console.WriteLine("---- D: door notice (suspension of 598 on the combined invoice, faked in the repository)");
    var unsuspended = (await svc.GetMyBillsAsync(email)).Items.First(b => b.InvoiceId == inv);
    Check("D without a suspension the bill is not suspended", "False", unsuspended.AccessSuspended);
    ((DbProxy)(object)proxy).Fake = new BookingAccessSuspensionInfo { BookingId = 598, InvoiceId = inv, InvoiceNumber = invNo, InvoiceDueOn = new DateTime(2026, 12, 31), SuspendedAt = today };
    var suspendedBill = (await svc.GetMyBillsAsync(email)).Items.First(b => b.InvoiceId == inv);
    Check("D the bill shows the suspension though the invoice names 592", "True", suspendedBill.AccessSuspended);
    var rows = (await svc.GetMyBookingsAsync(email)).Cast<IDictionary<string, object?>>().ToList();
    var r598 = rows.FirstOrDefault(r => Str(r["BookingId"]) == "598");
    string reason = Str(r598?["AccessSuspendedReason"]);
    Check("D 598's notice names both bookings", "yes", reason.Contains($"invoice {invNo}, which covers Office 345 (#592), Office 343 (#598), is unpaid") ? "yes" : "no");
    Check("D 598's notice points at the combined invoice", inv, r598?["AccessSuspendedInvoiceId"]);
    ((DbProxy)(object)proxy).Fake = null;

    await RemoveMade();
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
    ((DbProxy)(object)proxy).Fake = null;
    await Step("remove what was made", RemoveMade);
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("---- E: after the clean-up");
Check("E switch", switchBefore, Str(await ScalarAsync("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("E schedule rows of 592 and 598", scheduleBefore, Str(await ScalarAsync(scheduleSql)));
foreach (var t in tables)
    Check($"E no new row left in {t}", 0, Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Check("E the bills are exactly as before", billsHash0, Hash(await svc.GetMyBillsAsync(email)));
Check("E the bookings are exactly as before", bookingsHash0, Hash((await svc.GetMyBookingsAsync(email)).ToList()));
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

/// <summary>The real repository, except that a suspension can be added to GetOpenAccessSuspensionsDbAsync (nothing is written).</summary>
public class DbProxy : DispatchProxy
{
    public IDbRepository Real = null!;
    public BookingAccessSuspensionInfo? Fake;
    public static IDbRepository Create(IDbRepository real)
    {
        var p = Create<IDbRepository, DbProxy>();
        ((DbProxy)(object)p).Real = real;
        return p;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IDbRepository.GetOpenAccessSuspensionsDbAsync) && Fake != null)
            return WithFake((IEnumerable<int>)args![0]!, (DateTime)args[1]!);
        try { return method.Invoke(Real, args); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
    private async Task<IDictionary<int, BookingAccessSuspensionInfo>> WithFake(IEnumerable<int> ids, DateTime today)
    {
        var list = ids.ToList();
        var d = await Real.GetOpenAccessSuspensionsDbAsync(list, today);
        if (Fake != null && list.Contains(Fake.BookingId)) d[Fake.BookingId] = Fake;
        return d;
    }
}

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
