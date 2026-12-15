using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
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
using WorkNest.Application.DTOs.Dashboard;
using WorkNest.Application.Interfaces;
using WorkNest.Application.InvoiceContent;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.ExternalServices.OneBill;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.Repositories;

// Phase 3.5 check on SAC400: each booking's share of a combined invoice (CMB_56 view, CMB_57 readers, the C# of step 3.5).
//   1. "snapshot <file>", BEFORE CMB_56 / CMB_57 are deployed: runs every reader CMB_57 changes (and the C# paid amounts) and saves a
//      hash per call. Only hashes and counts are saved: the rows name customers.
//   2. "check <file>", AFTER they are deployed:
//      R. Every call gives the same result as before (no combined invoice exists, so nothing may change), and the share view
//         returns exactly the invoice rows.
//      S. The April combined invoice of 592 + 598 (as in CMB_49), then: the invoiced rent per booking; half paid, an odd part paid
//         and fully paid split by share; a payment made on it split by share (C#); the CEO discounts give a row per booking and
//         count it once; the transfer preview's "did this booking get the offer" reads the booking's share; the invoice detail and
//         approval queue show the bookings and their offers; the PDF prints each offer in its section and not in the totals.
//   Everything is removed and restored; the finally block restores the switch, 592's March row and the bookings' offer columns.
// Usage: dotnet run -- <path to appsettings.Development.json> snapshot|check <snapshot file> [<folder for the masked PDF>]
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
string mode = args[1], snapFile = args[2];
string pdfDir = args.Length > 3 ? args[3] : Path.GetDirectoryName(Path.GetFullPath(snapFile))!;
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var today = new DateTime(2026, 12, 15);
var bizNow = today.AddHours(9);
var Inv = CultureInfo.InvariantCulture;

async Task<object?> ScalarAsync(string sql, params (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c) { CommandTimeout = 120 };
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}
async Task<int> Exec(string sql, params (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c) { CommandTimeout = 120 };
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    return await cmd.ExecuteNonQueryAsync();
}
async Task<List<List<Dictionary<string, object?>>>> RunOn(SqlConnection c, string procOrSql, bool isProc, (string, object?)[] ps)
{
    await using var cmd = new SqlCommand(procOrSql, c) { CommandType = isProc ? System.Data.CommandType.StoredProcedure : System.Data.CommandType.Text, CommandTimeout = 120 };
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    var sets = new List<List<Dictionary<string, object?>>>();
    await using var r = await cmd.ExecuteReaderAsync();
    do
    {
        var rows = new List<Dictionary<string, object?>>();
        while (await r.ReadAsync())
        {
            var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(d);
        }
        sets.Add(rows);
    } while (await r.NextResultAsync());
    return sets;
}
async Task<List<List<Dictionary<string, object?>>>> Run(string proc, params (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    return await RunOn(c, "dbo." + proc, true, ps);
}
void Append(StringBuilder sb, List<List<Dictionary<string, object?>>> sets)
{
    foreach (var rows in sets)
    {
        foreach (var row in rows)
        {
            foreach (var kv in row) sb.Append(kv.Key).Append('=').Append(Convert.ToString(kv.Value, Inv)).Append('\u001f');
            sb.Append('\u001e');
        }
        sb.Append('\u001d');
    }
}
string HashText(StringBuilder sb) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
string Str(object? o) => o == null ? "null" : o is decimal d ? d.ToString("0.00", Inv) : Convert.ToString(o, Inv) ?? "null";

// ------------------------------------------------------------------ the calls compared before and after
var st = await new OrderStatusService(new DbRepository(cfg)).GetInvoiceStatusesAsync();
string Csv(IEnumerable<int> ids) => string.Join(",", ids.Distinct().OrderBy(x => x));
string open = Csv(st.Unpaid.Concat(st.Partial).Concat(st.Overdue)), paidIds = Csv(st.Paid), voidIds = Csv(st.Cancelled.Append(5));

async Task<Dictionary<string, (string Hash, int Count)>> TakeAsync(List<int> bookingIds, List<int> customerIds, List<int> previewIds)
{
    var res = new Dictionary<string, (string, int)>();
    async Task One(string key, Func<SqlConnection, StringBuilder, Task<int>> f)
    {
        var sw = Stopwatch.StartNew();
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        var sb = new StringBuilder();
        int n = await f(c, sb);
        res[key] = (HashText(sb), n);
        Console.WriteLine($"      {key}: {n} rows, {sw.ElapsedMilliseconds} ms");
    }
    async Task<int> Proc(SqlConnection c, StringBuilder sb, string proc, params (string, object?)[] ps)
    {
        var sets = await RunOn(c, "dbo." + proc, true, ps);
        Append(sb, sets);
        return sets.Sum(s => s.Count);
    }
    await One("BookingSummary view, every booking", async (c, sb) =>
    {
        var sets = await RunOn(c, "SELECT * FROM dbo.WN_vw_BookingSummary ORDER BY BookingId", false, Array.Empty<(string, object?)>());
        Append(sb, sets);
        return sets[0].Count;
    });
    await One("WN_GetBookingBillingSummary, every booking", async (c, sb) =>
    {
        int n = 0;
        foreach (var b in bookingIds) n += await Proc(c, sb, "WN_GetBookingBillingSummary", ("@BookingId", b));
        return n;
    });
    await One("WN_Bookings_GetList all", (c, sb) => Proc(c, sb, "WN_Bookings_GetList", ("@Page", 1), ("@Limit", 1000), ("@Search", null), ("@LocationId", null)));
    await One("WN_Bookings_GetList loc1 '59'", (c, sb) => Proc(c, sb, "WN_Bookings_GetList", ("@Page", 1), ("@Limit", 1000), ("@Search", "59"), ("@LocationId", 1)));
    await One("WN_Bookings_GetListFiltered all", (c, sb) => Proc(c, sb, "WN_Bookings_GetListFiltered", ("@Page", 1), ("@Limit", 1000), ("@Search", null), ("@LocationId", null), ("@StatusIds", null), ("@DateFrom", null), ("@DateTo", null)));
    await One("WN_Bookings_GetListFiltered loc1 active", (c, sb) => Proc(c, sb, "WN_Bookings_GetListFiltered", ("@Page", 1), ("@Limit", 1000), ("@Search", null), ("@LocationId", 1), ("@StatusIds", "2,33"), ("@DateFrom", null), ("@DateTo", null)));
    await One("WN_Customers_GetOverview, every customer", async (c, sb) =>
    {
        int n = 0;
        foreach (var id in customerIds)
            n += await Proc(c, sb, "WN_Customers_GetOverview", ("@CustomerId", id), ("@BizNow", bizNow), ("@OpenStatusIds", open), ("@PaidStatusIds", paidIds), ("@VoidStatusIds", voidIds), ("@Top", 50));
        return n;
    });
    foreach (var (label, months, loc, from, to) in new (string, int, int?, DateTime?, DateTime?)[]
             { ("month", 1, null, null, null), ("quarter", 3, null, null, null), ("year", 12, null, null, null), ("year loc1", 12, 1, null, null),
               ("2026", 12, null, new DateTime(2026, 1, 1), new DateTime(2026, 12, 31)), ("2027 H1", 6, null, new DateTime(2027, 1, 1), new DateTime(2027, 6, 30)) })
        await One($"WN_Ceo_Discounts {label}", (c, sb) => Proc(c, sb, "WN_Ceo_Discounts", ("@LocationId", loc), ("@PMonths", months), ("@BizNow", bizNow), ("@From", from), ("@To", to), ("@VoidStatusIds", voidIds)));
    await One("WN_Booking_TransferPreview", async (c, sb) =>
    {
        int n = 0;
        foreach (var b in previewIds)
            foreach (var eff in new[] { new DateTime(2026, 12, 20), new DateTime(2027, 4, 15) })
                n += await Proc(c, sb, "WN_Booking_TransferPreview", ("@BookingId", b), ("@NewSpaceId", b == 592 ? 113 : 115), ("@EffectiveDate", eff), ("@TransferFee", 0m));
        return n;
    });
    await One("C# DbRepository.GetBookingPaidAmountsDbAsync, every booking", async (c, sb) =>
    {
        var paid = await new DbRepository(cfg).GetBookingPaidAmountsDbAsync(bookingIds);
        foreach (var kv in paid.OrderBy(k => k.Key)) sb.Append(kv.Key).Append('=').Append(kv.Value.ToString("0.00", Inv)).Append(';');
        return paid.Count;
    });
    return res;
}

bool viewThere = await ScalarAsync("SELECT OBJECT_ID(N'dbo.WN_vw_BookingInvoiceShares', N'V')") != null;
bool cmb57There = Convert.ToInt32(await ScalarAsync("SELECT CASE WHEN CHARINDEX(N'CMB_57', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_vw_BookingSummary'))) > 0 THEN 1 ELSE 0 END")) == 1;

if (mode == "snapshot")
{
    if (viewThere || cmb57There)
    {
        Console.WriteLine("Refusing: CMB_56 / CMB_57 is already deployed; the snapshot must be taken before them.");
        return 2;
    }
    var bookingIds = new List<int>();
    foreach (var r in (await RunOn(new SqlConnection(cs).Also(c => c.Open()), "SELECT Id FROM dbo.WN_Bookings ORDER BY Id", false, Array.Empty<(string, object?)>()))[0]) bookingIds.Add(Convert.ToInt32(r["Id"]));
    var customerIds = new List<int>();
    foreach (var r in (await RunOn(new SqlConnection(cs).Also(c => c.Open()), "SELECT Id FROM dbo.WN_Customers ORDER BY Id", false, Array.Empty<(string, object?)>()))[0]) customerIds.Add(Convert.ToInt32(r["Id"]));
    var previewIds = new List<int> { 592, 598 };
    foreach (var r in (await RunOn(new SqlConnection(cs).Also(c => c.Open()), "SELECT TOP 8 Id FROM dbo.WN_Bookings WHERE OfferId IS NOT NULL AND Id NOT IN (592, 598) ORDER BY Id DESC", false, Array.Empty<(string, object?)>()))[0]) previewIds.Add(Convert.ToInt32(r["Id"]));
    Console.WriteLine($"snapshot: {bookingIds.Count} bookings, {customerIds.Count} customers, {previewIds.Count} transfer previews");
    var taken = await TakeAsync(bookingIds, customerIds, previewIds);
    File.WriteAllText(snapFile, JsonSerializer.Serialize(new
    {
        bookingIds, customerIds, previewIds,
        calls = taken.ToDictionary(kv => kv.Key, kv => new { hash = kv.Value.Hash, count = kv.Value.Count })
    }));
    Console.WriteLine($"saved {snapFile}");
    return 0;
}

if (mode == "overview")
{
    // Is WN_Customers_GetOverview the same from one call to the next? Prints the customer ids (never their data) whose result differs.
    var ids = JsonDocument.Parse(File.ReadAllText(snapFile)).RootElement.GetProperty("customerIds").EnumerateArray().Select(x => x.GetInt32()).ToList();
    var first = new Dictionary<int, string>();
    string want = JsonDocument.Parse(File.ReadAllText(snapFile)).RootElement.GetProperty("calls").GetProperty("WN_Customers_GetOverview, every customer").GetProperty("hash").GetString()!;
    for (int round = 1; round <= 6; round++)
    {
        var differ = new List<int>();
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        if (round % 2 == 0)
        {
            // A fresh plan, as right after a deploy: only this procedure's plans are dropped.
            await using var rc = new SqlCommand("EXEC sp_recompile N'dbo.WN_Customers_GetOverview';", c);
            await rc.ExecuteNonQueryAsync();
            Console.WriteLine("  (recompiled)");
        }
        var all = new StringBuilder();
        var sorted = new List<string>();
        foreach (var id in ids)
        {
            var sets = await RunOn(c, "dbo.WN_Customers_GetOverview", true, new (string, object?)[] { ("@CustomerId", id), ("@BizNow", bizNow), ("@OpenStatusIds", open), ("@PaidStatusIds", paidIds), ("@VoidStatusIds", voidIds), ("@Top", 50) });
            var sb = new StringBuilder();
            Append(sb, sets);
            Append(all, sets);
            for (int s = 0; s < sets.Count; s++)
                foreach (var row in sets[s]) sorted.Add($"{id}:{s}:" + string.Join("\u001f", row.Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, Inv))));
            var h = HashText(sb);
            if (round == 1) first[id] = h;
            else if (first[id] != h)
            {
                var hs = new List<string>();
                for (int s = 0; s < sets.Count; s++) { var one = new StringBuilder(); Append(one, new() { sets[s] }); hs.Add(HashText(one)[..6]); }
                differ.Add(id);
                Console.WriteLine($"round {round}: customer {id} differs; result-set hashes {string.Join(",", hs)}");
            }
        }
        sorted.Sort(StringComparer.Ordinal);
        Console.WriteLine($"round {round}: {differ.Count} customers differ from round 1; same as the snapshot: {HashText(all) == want}; order-free hash {HashText(new StringBuilder(string.Join("\u001e", sorted)))[..12]}");
    }
    return 0;
}

// ------------------------------------------------------------------ check
if (!viewThere || !cmb57There)
{
    Console.WriteLine("Refusing: CMB_56 and CMB_57 must be deployed first.");
    return 2;
}
var snapshot = JsonDocument.Parse(File.ReadAllText(snapFile)).RootElement;
List<int> Ints(string name) => snapshot.GetProperty(name).EnumerateArray().Select(x => x.GetInt32()).ToList();
var snapBookings = Ints("bookingIds"); var snapCustomers = Ints("customerIds"); var snapPreviews = Ints("previewIds");

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    string e = Str(expected), a = Str(actual);
    bool ok = e == a;
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{e}], got [{a}]");
}

string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods", "WN_Payments" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await ScalarAsync($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string scheduleBefore = Str(await ScalarAsync(scheduleSql)), bookingsBefore = Str(await ScalarAsync(bookingsSql));
string switchBefore = Str(await ScalarAsync("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await ScalarAsync("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await ScalarAsync("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string offersBefore = Str(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_Bookings WHERE Id IN (592, 598) AND OfferId IS NULL AND OfferName IS NULL AND OfferApplyTo IS NULL AND FinalMonthlyRent IS NULL"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, bookings without an offer={offersBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || offersBefore != "2")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Warning));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var clock = new FixedClock(today);
const int AlignInvoice = 599;

var made = new List<int>();
async Task RemoveMade()
{
    await Exec("DELETE FROM dbo.WN_Payments WHERE Id > @m AND Notes = N'CMB_58 test payment'", ("@m", maxBefore["WN_Payments"]));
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

async Task<Dictionary<string, object?>> Billing(int b) => (await Run("WN_GetBookingBillingSummary", ("@BookingId", b)))[0].Single();
async Task<decimal> SummaryPaid(int b) => Convert.ToDecimal(await ScalarAsync("SELECT TotalPaidAmount FROM dbo.WN_vw_BookingSummary WHERE BookingId = @b", ("@b", b)));
async Task<IDictionary<int, decimal>> CsPaid() => await new DbRepository(cfg).GetBookingPaidAmountsDbAsync(new[] { 592, 598 });
string ShareSql(string col) => $"SELECT {col} FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i AND BookingId = @b";

InvoiceController Controller()
{
    var ctl = new InvoiceController(null!, null!, new DbRepository(cfg), null!, cfg, null!, clock,
        new OneBillService(null!, cfg, NullLogger<OneBillService>.Instance), new InvoiceContentResolver(new InvoiceContentRepository(cfg)));
    var services = new ServiceCollection();
    services.AddLogging();
    var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "super_admin") }, "cmb58"));
    ctl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider(), User = user } };
    return ctl;
}
object? DataOf(IActionResult r) => r is OkObjectResult ok ? ok.Value!.GetType().GetProperty("data")!.GetValue(ok.Value) : null;

bool aligned = false, offersSet = false;
var unmasked = new List<string>();
try
{
    // R. Nothing changes while no combined invoice exists.
    Console.WriteLine("---- R: every reader gives what it gave before CMB_56 / CMB_57");
    Check("R no combined invoice on SAC400 now", 0, Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings")));
    var now = await TakeAsync(snapBookings, snapCustomers, snapPreviews);
    foreach (var kv in now)
    {
        var before = snapshot.GetProperty("calls").GetProperty(kv.Key);
        Check($"R {kv.Key}: same result ({before.GetProperty("count").GetInt32()} -> {kv.Value.Count} rows)", before.GetProperty("hash").GetString(), kv.Value.Hash);
    }
    const string cols = "Id, BookingId, UserId, StatusId, InvoiceTypeId, SubTotal, DiscountTotal, TaxTotal, GrandTotal, PaidTotal, WHTAmount, SecurityDepositAmount, BillingPeriodStart, BillingPeriodEnd, DueOn, OfferId";
    Check("R share view rows = invoice rows", Str(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_Invoices")), Str(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_vw_BookingInvoiceShares")));
    Check("R share view EXCEPT invoices", 0, Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM (SELECT {cols} FROM dbo.WN_vw_BookingInvoiceShares EXCEPT SELECT {cols} FROM dbo.WN_Invoices) x")));
    Check("R invoices EXCEPT share view", 0, Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM (SELECT {cols} FROM dbo.WN_Invoices EXCEPT SELECT {cols} FROM dbo.WN_vw_BookingInvoiceShares) x")));
    Check("R share view: ratio 1, not combined, HasOffer = OfferId given, on every row", 0, Convert.ToInt32(await ScalarAsync(
        "SELECT COUNT(*) FROM dbo.WN_vw_BookingInvoiceShares s JOIN dbo.WN_Invoices i ON i.Id = s.Id WHERE s.ShareRatio <> 1 OR s.IsCombined <> 0 OR s.HasOffer <> CASE WHEN i.OfferId IS NOT NULL THEN 1 ELSE 0 END")));
    Check("R the transfer procedure carries the CMB_57 line", 1, Convert.ToInt32(await ScalarAsync("SELECT CASE WHEN CHARINDEX(N'CMB_57', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Booking_TransferSpace'))) > 0 THEN 1 ELSE 0 END")));

    // Before the combined invoice: the figures the deltas are measured from.
    var bill0 = new Dictionary<int, Dictionary<string, object?>> { [592] = await Billing(592), [598] = await Billing(598) };
    var sum0 = new Dictionary<int, decimal> { [592] = await SummaryPaid(592), [598] = await SummaryPaid(598) };
    var cs0 = await CsPaid();
    Console.WriteLine($"      before: C# paid 592={cs0[592]:0.00}, 598={cs0[598]:0.00}");

    Console.WriteLine("---- make the April combined invoice of 592 + 598");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var made1 = await new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    if (made1.InvoiceId is int mid) made.Add(mid);
    int inv = made.Single();
    Check("combined invoice made", "INV-REC-C592-20270401|2|1190000.00", Str(await ScalarAsync("SELECT CONCAT(InvoiceNumber, '|', (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i), '|', CAST(GrandTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv))));
    Check("its type is a rent type (1, 2 or 6)", 1, Convert.ToInt32(await ScalarAsync("SELECT CASE WHEN InvoiceTypeId IN (1, 2, 6) THEN 1 ELSE 0 END FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv))));

    Console.WriteLine("---- S1: the share view");
    Check("S1 two rows, both combined", "2|2", Str(await ScalarAsync("SELECT CONCAT(COUNT(*), '|', SUM(CAST(IsCombined AS INT))) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", ("@i", inv))));
    Check("S1 592's share", "315000.00", await ScalarAsync(ShareSql("CAST(GrandTotal AS DECIMAL(18,2))"), ("@i", inv), ("@b", 592)));
    Check("S1 598's share", "875000.00", await ScalarAsync(ShareSql("CAST(GrandTotal AS DECIMAL(18,2))"), ("@i", inv), ("@b", 598)));
    Check("S1 the ratios add up to 1", "1.00", await ScalarAsync("SELECT CAST(SUM(ShareRatio) AS DECIMAL(18,2)) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", ("@i", inv)));
    Check("S1 the header is still one invoice of 1,190,000", "1190000.00", await ScalarAsync("SELECT CAST(MAX(InvoiceGrandTotal) AS DECIMAL(18,2)) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", ("@i", inv)));
    Check("S1 no deposit on a share", "0.00", await ScalarAsync("SELECT CAST(SUM(SecurityDepositAmount) AS DECIMAL(18,2)) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", ("@i", inv)));

    Console.WriteLine("---- S2: rent invoiced per booking (WN_GetBookingBillingSummary)");
    var bill1 = new Dictionary<int, Dictionary<string, object?>> { [592] = await Billing(592), [598] = await Billing(598) };
    decimal D(object? o) => o == null ? 0m : Convert.ToDecimal(o, Inv);
    Check("S2 592 rent invoiced +315,000", "315000.00", D(bill1[592]["RentInvoiced"]) - D(bill0[592]["RentInvoiced"]));
    Check("S2 598 rent invoiced +875,000 (before CMB_57 it got nothing: the header names 592)", "875000.00", D(bill1[598]["RentInvoiced"]) - D(bill0[598]["RentInvoiced"]));
    Check("S2 592 deposit invoiced unchanged", Str(D(bill0[592]["SecurityDepositInvoiced"])), Str(D(bill1[592]["SecurityDepositInvoiced"])));

    async Task Paid(string label, decimal paidTotal, int? status, decimal e592, decimal e598)
    {
        await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = @p, StatusId = ISNULL(@s, StatusId) WHERE Id = @i", ("@p", paidTotal), ("@s", status), ("@i", inv));
        Check($"{label}: 592's share of the paid", Str(e592), await ScalarAsync(ShareSql("CAST(PaidTotal AS DECIMAL(18,2))"), ("@i", inv), ("@b", 592)));
        Check($"{label}: 598's share of the paid", Str(e598), await ScalarAsync(ShareSql("CAST(PaidTotal AS DECIMAL(18,2))"), ("@i", inv), ("@b", 598)));
        Check($"{label}: the shares add up to the paid total", Str(paidTotal), await ScalarAsync("SELECT CAST(SUM(PaidTotal) AS DECIMAL(18,2)) FROM dbo.WN_vw_BookingInvoiceShares WHERE Id = @i", ("@i", inv)));
        Check($"{label}: 592 left to pay on its share", Str(315000m - e592), await ScalarAsync(ShareSql("CAST(GrandTotal - ISNULL(WHTAmount, 0) - PaidTotal AS DECIMAL(18,2))"), ("@i", inv), ("@b", 592)));
        Check($"{label}: 592 booking summary paid", Str(sum0[592] + e592), await SummaryPaid(592));
        Check($"{label}: 598 booking summary paid", Str(sum0[598] + e598), await SummaryPaid(598));
        var b = new Dictionary<int, Dictionary<string, object?>> { [592] = await Billing(592), [598] = await Billing(598) };
        Check($"{label}: 592 billing summary rent paid", Str(D(bill0[592]["RentPaid"]) + e592), D(b[592]["RentPaid"]));
        Check($"{label}: 598 billing summary rent paid", Str(D(bill0[598]["RentPaid"]) + e598), D(b[598]["RentPaid"]));
        var c = await CsPaid();
        Check($"{label}: 592 C# paid (cancel check, transfer)", Str(Math.Max(cs0[592], e592)), c[592]);
        Check($"{label}: 598 C# paid", Str(Math.Max(cs0[598], e598)), c[598]);
    }
    Console.WriteLine("---- S3: paid split by share (the owner's decision of 15 Dec 2026)");
    await Paid("S3 nothing paid", 0m, null, 0m, 0m);
    await Paid("S3 half paid", 595000m, st.PartialId, 157500m, 437500m);
    await Paid("S3 100,000 paid", 100000m, st.PartialId, 26470.59m, 73529.41m);
    await Paid("S3 fully paid", 1190000m, st.PaidId, 315000m, 875000m);
    var listRows = (await Run("WN_Bookings_GetListFiltered", ("@Page", 1), ("@Limit", 1000), ("@Search", null), ("@LocationId", 1), ("@StatusIds", null), ("@DateFrom", null), ("@DateTo", null)))[0];
    object? ListPaid(int b) { var r = listRows.FirstOrDefault(x => Str(x.GetValueOrDefault("BookingId") ?? x.GetValueOrDefault("Id")) == b.ToString(Inv)); return r == null ? "not listed" : r.GetValueOrDefault("TotalPaidAmount") ?? "no column"; }
    Check("S3 fully paid: the bookings list shows 592's paid", Str(sum0[592] + 315000m), ListPaid(592));
    Check("S3 fully paid: the bookings list shows 598's paid", Str(sum0[598] + 875000m), ListPaid(598));

    Console.WriteLine("---- S4: a payment made on the combined invoice (C# paid amounts)");
    await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = 0, StatusId = @s WHERE Id = @i", ("@s", st.UnpaidId), ("@i", inv));
    await Exec("INSERT INTO dbo.WN_Payments (Amount, InvoiceId, StatusId, PaidOn, Notes, BookingIdInt) VALUES (100000, @i, 2, '2027-04-05', N'CMB_58 test payment', 592)", ("@i", inv));
    var cp = await CsPaid();
    Check("S4 592 gets its share of the payment, not all of it", Str(Math.Max(cs0[592], 26470.59m)), cp[592]);
    Check("S4 598 gets its share of the payment, not nothing", Str(Math.Max(cs0[598], 73529.41m)), cp[598]);
    await Exec("UPDATE dbo.WN_Payments SET StatusId = 1 WHERE Id > @m AND Notes = N'CMB_58 test payment'", ("@m", maxBefore["WN_Payments"]));
    cp = await CsPaid();
    Check("S4 an unconfirmed payment counts for neither", $"{Str(cs0[592])}|{Str(cs0[598])}", $"{Str(cp[592])}|{Str(cp[598])}");
    await Exec("DELETE FROM dbo.WN_Payments WHERE Id > @m AND Notes = N'CMB_58 test payment'", ("@m", maxBefore["WN_Payments"]));

    Console.WriteLine("---- S5: CEO discounts");
    await Exec("UPDATE dbo.WN_InvoiceBookings SET Discount = CASE BookingId WHEN 592 THEN 3000 ELSE 2000 END WHERE InvoiceId = @i", ("@i", inv));
    await Exec("UPDATE dbo.WN_Invoices SET DiscountTotal = 5000 WHERE Id = @i", ("@i", inv));
    var ceo = (await Run("WN_Ceo_Discounts", ("@LocationId", null), ("@PMonths", 1), ("@BizNow", new DateTime(2027, 5, 15, 9, 0, 0)), ("@From", new DateTime(2027, 4, 1)), ("@To", new DateTime(2027, 4, 30)), ("@VoidStatusIds", voidIds)))[1];
    var mine = ceo.Where(r => Convert.ToInt32(r["InvoiceId"]) == inv).OrderBy(r => Convert.ToInt32(r["BookingId"])).ToList();
    Check("S5 one row per booking", "592:3000.00|598:2000.00", string.Join("|", mine.Select(r => $"{r["BookingId"]}:{Str(Convert.ToDecimal(r["DiscountTotal"]))}")));
    Check("S5 each row under its own room", 2, mine.Select(r => Str(r["Room"])).Distinct().Count());
    int distinct = ceo.Select(r => Convert.ToInt32(r["InvoiceId"])).Distinct().Count();
    decimal discountSum = ceo.Sum(r => Convert.ToDecimal(r["DiscountTotal"]));
    var svc = new CeoDiscountsService(new CeoDiscountsRepository(cfg), new OrderStatusService(new DbRepository(cfg)), new FixedClock(new DateTime(2027, 5, 15)));
    var dash = (CeoDiscountsDto?)(await svc.GetDiscountsAsync("custom", null, "2027-04-01", "2027-04-30")).Data;
    Check("S5 the dashboard counts the combined invoice once", distinct, dash?.Summary?.InvoicesDiscounted);
    Check("S5 the dashboard's invoice discount adds both shares", Str(discountSum), dash?.Summary?.InvoiceDiscount);
    var rec = (CeoDiscountRecordsDto<CeoDiscountInvoiceDto>?)(await svc.GetRecordsAsync("invoices", new CeoDiscountRecordsQuery { Period = "custom", From = "2027-04-01", To = "2027-04-30" })).Data;
    Check("S5 the invoice records count it once", distinct, rec?.Total);
    Check("S5 the invoice records list both shares", 2, rec?.Rows.Count(r => r.InvoiceId == inv));

    Console.WriteLine("---- S6: offers (598's share has one; the invoice record names the offer, as CombinedOffer writes it)");
    await Exec("UPDATE dbo.WN_InvoiceBookings SET OfferDiscount = CASE BookingId WHEN 598 THEN 50000 ELSE 0 END WHERE InvoiceId = @i", ("@i", inv));
    await Exec("UPDATE dbo.WN_Invoices SET OfferId = 1, OfferName = N'CMB58 header offer', OfferDiscountAmount = 50000 WHERE Id = @i", ("@i", inv));
    offersSet = true;
    await Exec("UPDATE dbo.WN_Bookings SET OfferId = 1, OfferName = N'CMB58 test offer', OfferApplyTo = N'FIRST_PERIOD', FinalMonthlyRent = CASE Id WHEN 592 THEN 300000 ELSE 800000 END WHERE Id IN (592, 598)");
    Check("S6 share view: 592 did not get the offer", 0, Convert.ToInt32(await ScalarAsync(ShareSql("CAST(HasOffer AS INT)"), ("@i", inv), ("@b", 592))));
    Check("S6 share view: 598 got the offer", 1, Convert.ToInt32(await ScalarAsync(ShareSql("CAST(HasOffer AS INT)"), ("@i", inv), ("@b", 598))));
    async Task<object?> OldRate(int b) => (await Run("WN_Booking_TransferPreview", ("@BookingId", b), ("@NewSpaceId", b == 592 ? 113 : 115), ("@EffectiveDate", new DateTime(2027, 4, 15)), ("@TransferFee", 0m)))[3].Single()["OldMonthlyRate"];
    Check("S6 transfer preview 598: settled on its offer rent", "800000.00", await OldRate(598));
    Check("S6 transfer preview 592: on its rent (before CMB_57 the header's offer made it 300,000)", "315000.00", await OldRate(592));

    // The invoice detail (GET api/invoice/{id}).
    var detail = DataOf(await Controller().GetDetails(inv)) as Dictionary<string, object?>;
    var bookings = detail?.GetValueOrDefault("bookings") as IReadOnlyList<InvoiceBookingDetail>;
    Check("S6 detail lists the bookings", "592,598", bookings == null ? "none" : string.Join(",", bookings.Select(b => b.BookingId)));
    Check("S6 detail: 598's share and offer", "875000.00|50000.00|CMB58 test offer",
        bookings?.FirstOrDefault(b => b.BookingId == 598) is { } b598 ? $"{Str(b598.Total)}|{Str(b598.OfferDiscount)}|{b598.OfferName}" : "none");
    Check("S6 detail: 592 has no offer", "0.00|null", bookings?.FirstOrDefault(b => b.BookingId == 592) is { } b592 ? $"{Str(b592.OfferDiscount)}|{Str(b592.OfferName)}" : "none");
    Check("S6 detail: the invoice's own offer record is kept", "CMB58 header offer", detail?.GetValueOrDefault("OfferName"));
    var ordinary = DataOf(await Controller().GetDetails(AlignInvoice)) as Dictionary<string, object?>;
    Check("S6 detail of an ordinary invoice has no bookings key", "no", ordinary == null ? "not read" : ordinary.ContainsKey("bookings") ? "yes" : "no");

    // The PDF: each offer in its section, none in the totals.
    async Task<string> PdfText(string name)
    {
        var dto = (await PdfRender.ControllerDtoAsync(cs, cfg, inv))!;
        var path = Path.Combine(pdfDir, name + ".pdf");
        File.WriteAllBytes(path, StatementInvoicePdfGenerator.GeneratePdf(PdfRender.Masked(dto)));
        return PdfRender.Text(path);
    }
    int Count(string text, string what) { int n = 0, at = 0; while ((at = text.IndexOf(what, at, StringComparison.Ordinal)) >= 0) { n++; at += what.Length; } return n; }
    var t1 = await PdfText("eye_cmb58_offer");
    Check("S6 PDF: 598's section prints its offer once", 1, Count(t1, "Offer applied: CMB58 test offer (already deducted from the rent above)"));
    Check("S6 PDF: the amount is shown", 1, Count(t1, "- 50,000.00"));
    Check("S6 PDF: the totals block does not print the invoice's offer again", 0, Count(t1, "CMB58 header offer"));
    Check("S6 PDF: a section per booking", 2, Count(t1, "Subtotal for booking #"));
    Check("S6 PDF: invoice total", 1, Math.Min(1, Count(t1, "1,190,000.00")));

    // No offer record on the invoice (the bookings carry different offers): the detail and the queue add the shares up.
    await Exec("UPDATE dbo.WN_Invoices SET OfferId = NULL, OfferName = NULL, OfferDiscountAmount = NULL WHERE Id = @i", ("@i", inv));
    detail = DataOf(await Controller().GetDetails(inv)) as Dictionary<string, object?>;
    Check("S6 detail with no offer record: the shares' offer", "CMB58 test offer|50000.00", $"{Str(detail?.GetValueOrDefault("OfferName"))}|{Str(detail?.GetValueOrDefault("OfferDiscountAmount"))}");
    Check("S6 detail with no offer record: OfferId stays empty", "null", detail?.GetValueOrDefault("OfferId"));
    var queue = DataOf(await Controller().GetApprovalQueue(null)) as List<Dictionary<string, object?>>;
    var qrow = queue?.FirstOrDefault(r => Convert.ToInt32(r["Id"]) == inv);
    Check("S6 approval queue lists it with the shares' offer", "592, 598|CMB58 test offer|50000.00",
        qrow == null ? "not listed" : $"{Str(qrow["BookingNumbers"])}|{Str(qrow["OfferName"])}|{Str(qrow["OfferDiscountAmount"])}");
    var others = queue?.Where(r => Convert.ToInt32(r["Id"]) != inv && r["OfferId"] == null && r["OfferDiscountAmount"] != null).Count();
    Check("S6 approval queue: no other row got an offer it has no record of", 0, others);
    await Exec("UPDATE dbo.WN_InvoiceBookings SET OfferDiscount = CASE BookingId WHEN 592 THEN 10000 ELSE 50000 END WHERE InvoiceId = @i", ("@i", inv));
    var t2 = await PdfText("eye_cmb58_two_offers");
    Check("S6 PDF with two offers: one line per section", 2, Count(t2, "Offer applied: CMB58 test offer (already deducted from the rent above)"));
    var dto2 = (await PdfRender.ControllerDtoAsync(cs, cfg, inv))!;
    Check("S6 PDF dto: no offer in the totals (no record)", "0.00", dto2.OfferDiscountAmount);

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
    await Step("remove what was made", RemoveMade);
    if (offersSet) await Step("bookings' offer columns", () => Exec("UPDATE dbo.WN_Bookings SET OfferId = NULL, OfferName = NULL, OfferApplyTo = NULL, FinalMonthlyRent = NULL WHERE Id IN (592, 598)"));
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await ScalarAsync("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await ScalarAsync("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await ScalarAsync(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await ScalarAsync(bookingsSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await ScalarAsync($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
var after = await TakeAsync(snapBookings, snapCustomers, snapPreviews);
foreach (var kv in after)
    Check($"restore: {kv.Key} as in the snapshot", snapshot.GetProperty("calls").GetProperty(kv.Key).GetProperty("hash").GetString(), kv.Value.Hash);
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

static class Ext
{
    public static T Also<T>(this T t, Action<T> a) { a(t); return t; }
}
