using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 3.4 check on SAC400: the invoice lists (CMB_54).
//   1. "snapshot <file>", BEFORE CMB_54 is deployed: runs the five list procedures with a set of arguments and saves, per call, a
//      hash of every row (all columns) and the invoice ids. Only hashes and ids are saved: the rows name customers.
//   2. "check <file>", AFTER CMB_54 is deployed:
//      R. The same calls give the same rows: identical hash with BookingNumbers left out, for every call whose search is not a
//         booking number; a booking-number search keeps every row it had (it may find more).
//      V. BookingNumbers on every row of the lists is the invoice's booking (no combined invoice exists yet), or null without one.
//      C. The April combined invoice of 592 + 598 (made as in CMB_49): in each list, "592", "598" and "#598" find it, with
//         BookingNumbers "592, 598", and "597" does not; the approval queue lists it with "592, 598"; once approved it is in the
//         fee-receipt list, also through the C# path (DbRepository + FeeReceiptService), whose DTO carries BookingNumbers.
//   Everything is removed and restored; the finally block restores the switch and 592's March row.
// Usage: dotnet run -- <path to appsettings.Development.json> snapshot|check <snapshot file>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
string mode = args[1], snapFile = args[2];
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var today = new DateTime(2026, 12, 15);

// The calls compared before and after. "Booking" marks a search that is a booking number: it may find more after CMB_54.
var calls = new List<(string Key, string Proc, (string, object?)[] Ps, bool Booking)>
{
    ("GetList all p1", "WN_Invoices_GetList", new (string, object?)[] { ("@Page", 1), ("@Limit", 200), ("@Search", null) }, false),
    ("GetList all p2", "WN_Invoices_GetList", new (string, object?)[] { ("@Page", 2), ("@Limit", 50), ("@Search", null) }, false),
    ("GetList INV-REC", "WN_Invoices_GetList", new (string, object?)[] { ("@Page", 1), ("@Limit", 200), ("@Search", "INV-REC") }, false),
    ("GetList 592", "WN_Invoices_GetList", new (string, object?)[] { ("@Page", 1), ("@Limit", 200), ("@Search", "592") }, true),
    ("Filtered all", "WN_GetInvoicesListFiltered", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@Today", today) }, false),
    ("Filtered loc1 outstanding", "WN_GetInvoicesListFiltered", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@LocationId", 1), ("@Status", "Outstanding"), ("@Today", today) }, false),
    ("Filtered INV-2026", "WN_GetInvoicesListFiltered", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@Search", "INV-2026"), ("@Today", today) }, false),
    ("Filtered 598", "WN_GetInvoicesListFiltered", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@Search", "598"), ("@Today", today) }, true),
    ("List all", "WN_GetInvoicesList", new (string, object?)[] { ("@Page", 1), ("@Limit", 500) }, false),
    ("List loc1 INV", "WN_GetInvoicesList", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@Search", "INV"), ("@LocationId", 1) }, false),
    ("List 592", "WN_GetInvoicesList", new (string, object?)[] { ("@Page", 1), ("@Limit", 500), ("@Search", "592") }, true),
    ("Queue all", "WN_Invoices_GetApprovalQueue", new (string, object?)[] { ("@LocationId", null) }, false),
    ("Queue loc1", "WN_Invoices_GetApprovalQueue", new (string, object?)[] { ("@LocationId", 1) }, false),
    ("Unpaid all", "WN_FeeReceipts_GetUnpaidInvoices", new (string, object?)[] { ("@Top", 500) }, false),
    ("Unpaid loc1", "WN_FeeReceipts_GetUnpaidInvoices", new (string, object?)[] { ("@Top", 500), ("@LocationId", 1) }, false),
    ("Unpaid INV", "WN_FeeReceipts_GetUnpaidInvoices", new (string, object?)[] { ("@Top", 500), ("@Search", "INV") }, false),
    ("Unpaid 598", "WN_FeeReceipts_GetUnpaidInvoices", new (string, object?)[] { ("@Top", 500), ("@Search", "598") }, true),
};

async Task<List<Dictionary<string, object?>>> Run(string proc, (string, object?)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("dbo." + proc, c) { CommandType = System.Data.CommandType.StoredProcedure, CommandTimeout = 120 };
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    var rows = new List<Dictionary<string, object?>>();
    await using var r = await cmd.ExecuteReaderAsync();
    do
    {
        while (await r.ReadAsync())
        {
            var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(d);
        }
    } while (await r.NextResultAsync());
    return rows;
}
string Hash(List<Dictionary<string, object?>> rows)
{
    var sb = new StringBuilder();
    foreach (var row in rows)
    {
        foreach (var kv in row.Where(kv => !string.Equals(kv.Key, "BookingNumbers", StringComparison.OrdinalIgnoreCase)))
            sb.Append(kv.Key).Append('=').Append(Convert.ToString(kv.Value, CultureInfo.InvariantCulture)).Append('\u001f');
        sb.Append('\u001e');
    }
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
}
int? Id(Dictionary<string, object?> row) => row.TryGetValue("Id", out var v) && v is int i ? i : row.TryGetValue("InvoiceId", out var w) && w is int j ? j : null;
List<int> Ids(List<Dictionary<string, object?>> rows) => rows.Select(Id).Where(x => x.HasValue).Select(x => x!.Value).ToList();

if (mode == "snapshot")
{
    if (Convert.ToInt32(await ScalarAsync("SELECT CASE WHEN CHARINDEX(N'CMB_54', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_GetInvoicesListFiltered'))) > 0 THEN 1 ELSE 0 END")) == 1)
    {
        Console.WriteLine("Refusing: CMB_54 is already deployed; the snapshot must be taken before it.");
        return 2;
    }
    var snap = new Dictionary<string, object>();
    foreach (var c in calls)
    {
        var sw = Stopwatch.StartNew();
        var rows = await Run(c.Proc, c.Ps);
        snap[c.Key] = new { hash = Hash(rows), count = rows.Count, ids = Ids(rows), ms = sw.ElapsedMilliseconds };
        Console.WriteLine($"snapshot {c.Key}: {rows.Count} rows, {sw.ElapsedMilliseconds} ms");
    }
    File.WriteAllText(snapFile, JsonSerializer.Serialize(snap));
    Console.WriteLine($"saved {snapFile}");
    return 0;
}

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
string Str(object? o) => o?.ToString() ?? "null";

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}

foreach (var p in new[] { "WN_Invoices_GetList", "WN_GetInvoicesListFiltered", "WN_GetInvoicesList", "WN_Invoices_GetApprovalQueue", "WN_FeeReceipts_GetUnpaidInvoices" })
    if (Convert.ToInt32(await ScalarAsync("SELECT CASE WHEN CHARINDEX(N'CMB_54', OBJECT_DEFINITION(OBJECT_ID(@p))) > 0 THEN 1 ELSE 0 END", ("@p", "dbo." + p))) != 1)
    {
        Console.WriteLine($"Refusing: CMB_54 is not deployed ({p}).");
        return 2;
    }
var snapshot = JsonDocument.Parse(File.ReadAllText(snapFile)).RootElement;

string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await ScalarAsync($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string scheduleBefore = Str(await ScalarAsync(scheduleSql)), bookingsBefore = Str(await ScalarAsync(bookingsSql));
string switchBefore = Str(await ScalarAsync("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await ScalarAsync("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await ScalarAsync("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null")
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

bool aligned = false;
try
{
    // R. Same rows as before CMB_54.
    Console.WriteLine("---- R: the same rows as before CMB_54");
    foreach (var c in calls)
    {
        var sw = Stopwatch.StartNew();
        var rows = await Run(c.Proc, c.Ps);
        long ms = sw.ElapsedMilliseconds;
        var before = snapshot.GetProperty(c.Key);
        var beforeIds = before.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()).ToList();
        if (!c.Booking)
            Check($"R {c.Key}: same rows, same columns ({rows.Count} rows; {before.GetProperty("ms").GetInt64()} -> {ms} ms)", before.GetProperty("hash").GetString(), Hash(rows));
        else
        {
            var extra = Ids(rows).Except(beforeIds).ToList();
            Check($"R {c.Key}: every row it had is still there ({beforeIds.Count} -> {rows.Count}; {before.GetProperty("ms").GetInt64()} -> {ms} ms)", 0, beforeIds.Except(Ids(rows)).Count());
            Console.WriteLine($"      found more: {(extra.Count == 0 ? "none" : string.Join(",", extra))}");
            Check($"R {c.Key}: every row found more bills that booking", 0, await NotOfBooking(extra, int.Parse((string)c.Ps.First(p => p.Item1 == "@Search").Item2!)));
        }
        Check($"R {c.Key}: has the BookingNumbers column", "yes", rows.Count == 0 || rows[0].ContainsKey("BookingNumbers") ? "yes" : "no");
    }
    async Task<int> NotOfBooking(List<int> ids, int booking)
    {
        int bad = 0;
        foreach (var id in ids)
            if (Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_vw_InvoiceBookings WHERE Id = @i AND BookingId = @b", ("@i", id), ("@b", booking))) == 0) bad++;
        return bad;
    }

    // V. BookingNumbers before any combined invoice: the invoice's own booking.
    Console.WriteLine("---- V: BookingNumbers is the invoice's booking");
    Check("V no combined invoice on SAC400 now", 0, Convert.ToInt32(await ScalarAsync("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings")));
    foreach (var c in calls.Where(c => !c.Booking))
    {
        var rows = await Run(c.Proc, c.Ps);
        int wrong = rows.Count(r => Str(r["BookingNumbers"]) != Str(r["BookingId"]));
        Check($"V {c.Key}: BookingNumbers = BookingId on all {rows.Count} rows", 0, wrong);
    }

    // C. A combined invoice.
    Console.WriteLine("---- make the April combined invoice of 592 + 598");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var made1 = await new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    if (made1.InvoiceId is int mid) made.Add(mid);
    int inv = made.Single();
    Check("combined invoice made", "INV-REC-C592-20270401|2", Str(await ScalarAsync("SELECT CONCAT(InvoiceNumber, '|', (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i)) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv))));

    Console.WriteLine("---- C: each list finds it by either booking");
    async Task<string> Find(string proc, params (string, object?)[] ps)
    {
        var rows = await Run(proc, ps);
        var row = rows.FirstOrDefault(r => Id(r) == inv);
        return row == null ? "not found" : Str(row["BookingNumbers"]);
    }
    foreach (var s in new[] { "592", "598", "#598", " 598 " })
    {
        Check($"C GetList '{s}'", "592, 598", await Find("WN_Invoices_GetList", ("@Page", 1), ("@Limit", 200), ("@Search", s)));
        Check($"C Filtered '{s}'", "592, 598", await Find("WN_GetInvoicesListFiltered", ("@Page", 1), ("@Limit", 200), ("@Search", s), ("@Today", today)));
        Check($"C List '{s}'", "592, 598", await Find("WN_GetInvoicesList", ("@Page", 1), ("@Limit", 200), ("@Search", s)));
    }
    foreach (var s in new[] { "597", "0598", "5980" })
    {
        Check($"C GetList '{s}' does not find it", "not found", await Find("WN_Invoices_GetList", ("@Page", 1), ("@Limit", 200), ("@Search", s)));
        Check($"C Filtered '{s}' does not find it", "not found", await Find("WN_GetInvoicesListFiltered", ("@Page", 1), ("@Limit", 200), ("@Search", s), ("@Today", today)));
        Check($"C List '{s}' does not find it", "not found", await Find("WN_GetInvoicesList", ("@Page", 1), ("@Limit", 200), ("@Search", s)));
    }
    Check("C Filtered, no search, location 1", "592, 598", await Find("WN_GetInvoicesListFiltered", ("@Page", 1), ("@Limit", 500), ("@LocationId", 1), ("@Today", today)));
    var (pageRows, _) = await new ListFilterRepository(cfg).GetInvoicesAsync(1, 50, "598", null, null, null, today, new ListDateRange(null, null));
    Check("C the Invoices page's C# path (ListFilterRepository), '598'", "592, 598",
        Str(pageRows.FirstOrDefault(r => Convert.ToInt32(r["Id"]) == inv)?["BookingNumbers"] ?? "not found"));
    Check("C approval queue, all locations", "592, 598", await Find("WN_Invoices_GetApprovalQueue", ("@LocationId", null)));
    Check("C approval queue, location 1", "592, 598", await Find("WN_Invoices_GetApprovalQueue", ("@LocationId", 1)));
    Check("C fee receipts: not offered while pending approval", "not found", await Find("WN_FeeReceipts_GetUnpaidInvoices", ("@Top", 500), ("@Search", "598")));
    await Exec("UPDATE dbo.WN_Invoices SET ApprovalStatus = 'Approved' WHERE Id = @i", ("@i", inv));
    foreach (var s in new[] { "592", "598", "#592" })
        Check($"C fee receipts '{s}', once approved", "592, 598", await Find("WN_FeeReceipts_GetUnpaidInvoices", ("@Top", 500), ("@Search", s)));
    Check("C fee receipts '597' does not find it", "not found", await Find("WN_FeeReceipts_GetUnpaidInvoices", ("@Top", 500), ("@Search", "597")));
    var feeRows = await new DbRepository(cfg).GetFeeReceiptUnpaidInvoicesDbAsync("598", null, null, 200);
    var dto = feeRows.Select(r => FeeReceiptService.MapToUnpaidInvoiceDto(r)).FirstOrDefault(d => d.InvoiceId == inv);
    Check("C fee receipts C# path: the DTO carries BookingNumbers", "592, 598", dto?.BookingNumbers ?? "not found");
    var ordinaryDto = (await new DbRepository(cfg).GetFeeReceiptUnpaidInvoicesDbAsync(null, null, null, 200)).Select(r => FeeReceiptService.MapToUnpaidInvoiceDto(r)).FirstOrDefault(d => d.InvoiceId != inv && d.BookingId != null);
    Check("C fee receipts C# path: an ordinary invoice's DTO carries its booking", Str(ordinaryDto?.BookingId), ordinaryDto?.BookingNumbers ?? "none");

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
foreach (var c in calls.Where(c => !c.Booking))
    Check($"restore: {c.Key} as in the snapshot", snapshot.GetProperty(c.Key).GetProperty("hash").GetString(), Hash(await Run(c.Proc, c.Ps)));
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
