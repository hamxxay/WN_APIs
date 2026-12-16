// CMB_73 booking check: DbRepository.InsertBookingAsync after the audit fixes 7 and 8, on SAC400, then SAC400 put back exactly.
//   1. a booking with a discount is saved with the discount, and its pending payment record (WN_Payments) is written again;
//   2. the same space and dates again: refused as before (BookingId empty, no error), nothing saved;
//   3. a failure in the step after the booking (a CHECK constraint made to refuse the discount): the booking is rolled back too.
// SAC400 ONLY. COMMITS while it runs: it copies every application table first (CMB_70's DbSnapshot, schema cmb70bak), restores
// and verifies at the end. Refuses to start when another session uses SAC400 or cmb70bak exists ("restore" puts SAC400 back).
// Usage: dotnet run -- E:\WN_APIs\WorkNest.API\appsettings.Development.json [run|restore]
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.Infrastructure.Repositories;

var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{ Console.WriteLine("Refusing to run: SAC400 only."); return 2; }
string mode = args.Length > 1 ? args[1] : "run";
var snap = new DbSnapshot(cs, s => Console.WriteLine(s));
const string Ck = "CK_cmb73_force_failure";

async Task<object?> Scalar(string sql, params (string, object)[] p)
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c);
    foreach (var (n, v) in p) cmd.Parameters.AddWithValue(n, v);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}
Task DropCk() => Scalar($"IF OBJECT_ID(N'dbo.{Ck}') IS NOT NULL ALTER TABLE dbo.WN_Bookings DROP CONSTRAINT {Ck};");

if (mode == "restore")
{
    await DropCk();
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    Console.WriteLine(d.Count == 0 ? "PASS SAC400 identical" : "FAIL " + string.Join("; ", d));
    await snap.DropAsync();
    return d.Count == 0 ? 0 : 1;
}

if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: a run stopped half way. Run 'restore' first."); return 2; }
if (Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID")) > 0)
{ Console.WriteLine("Refusing to run: another program is using SAC400."); return 2; }

IEnumerable<string> CsNames() => Directory.EnumerateFiles("E:/WN_APIs", "*.cs", SearchOption.AllDirectories)
    .Where(f => f.Contains("WorkNest.API") || f.Contains("WorkNest.Application") || f.Contains("WorkNest.Infrastructure"))
    .Where(f => !f.Contains("\\bin\\") && !f.Contains("\\obj\\") && !f.Contains("/bin/") && !f.Contains("/obj/"))
    .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"dbo\.([A-Za-z_][A-Za-z0-9_]*)").Select(m => m.Groups[1].Value)).Distinct();

int pass = 0, fail = 0;
void Check(string name, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}: expected {expected}, got {actual}");
}

// Test data (SAC400, 16 Dec 2026): user 17's space 109 with pricing 152, on dates nobody has booked.
const int UserId = 17, SpaceId = 109, PricingId = 152;
var y1 = (new DateTime(2031, 1, 1), new DateTime(2031, 12, 31));
var y2 = (new DateTime(2032, 1, 1), new DateTime(2032, 12, 31));

await snap.TakeAsync(CsNames());
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
var db = new DbRepository(cfg, logger: lf.CreateLogger<DbRepository>());
try
{
    int before = Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_Bookings"));
    Task<IDictionary<string, object?>> Book((DateTime, DateTime) d, decimal discount) =>
        db.InsertBookingAsync(UserId, SpaceId, PricingId, d.Item1, d.Item2, "CMB_73 check", UserId, null,
            discountType: "Amount", discountValue: discount, billingPeriodMonths: 1, securityDepositMonths: 1, advanceRentMonths: 1);

    // 1
    var r1 = await Book(y1, 1000m);
    var id = r1.TryGetValue("BookingId", out var b) && b is not null and not DBNull ? Convert.ToInt32(b) : 0;
    Check("1 booking saved", true, id > 0);
    Check("1 discount saved on the booking", 1000.00m, await Scalar("SELECT CAST(DiscountAmount AS DECIMAL(18,2)) FROM dbo.WN_Bookings WHERE Id = @i", ("@i", id)));
    Check("1 pending payment record written", "1|1|1|1",
        await Scalar(@"SELECT CONCAT(COUNT(*), '|', MIN(StatusId), '|', MIN(PaymentMethodId), '|',
                         MIN(CASE WHEN p.Amount = CAST(b.TotalAmount AS DECIMAL(18,2)) AND p.UserIdInt = b.UserId AND ISNULL(p.InvoiceId, 0) = ISNULL(li.Id, 0)
                                  AND p.TransactionRef IS NOT NULL AND p.ExpiresOn IS NOT NULL THEN 1 ELSE 0 END))
                       FROM dbo.WN_Payments p JOIN dbo.WN_Bookings b ON b.Id = p.BookingIdInt
                       OUTER APPLY (SELECT MAX(i.Id) AS Id FROM dbo.WN_Invoices i WHERE i.BookingId = b.Id) li
                       WHERE p.BookingIdInt = @i", ("@i", id)));

    Console.WriteLine("      payment row: " + await Scalar(@"SELECT TOP 1 CONCAT('amount=', CASE WHEN p.Amount = CAST(b.TotalAmount AS DECIMAL(18,2)) THEN 'booking total' ELSE 'other' END,
                         ' user=', CASE WHEN p.UserIdInt = b.UserId THEN 'ok' ELSE 'other' END, ' invoice=', CASE WHEN p.InvoiceId IS NULL THEN 'none' ELSE 'set' END,
                         ' ref=', CASE WHEN p.TransactionRef IS NULL THEN 'none' ELSE 'set' END, ' expires=', CASE WHEN p.ExpiresOn IS NULL THEN 'none' ELSE 'set' END,
                         ' invoicesOfBooking=', (SELECT COUNT(*) FROM dbo.WN_Invoices i WHERE i.BookingId = b.Id))
                       FROM dbo.WN_Payments p JOIN dbo.WN_Bookings b ON b.Id = p.BookingIdInt WHERE p.BookingIdInt = @i", ("@i", id)));
    // 2
    var r2 = await Book(y1, 1000m);
    Check("2 same space and dates: refused, no error", "", r2.TryGetValue("BookingId", out var b2) ? b2?.ToString() ?? "" : "(no BookingId column)");
    Check("2 nothing saved", before + 1, Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_Bookings")));

    // 3
    await Scalar($"ALTER TABLE dbo.WN_Bookings WITH NOCHECK ADD CONSTRAINT {Ck} CHECK (ISNULL(DiscountAmount, 0) <> 777.77);");
    string err = "(no error)";
    try { await Book(y2, 777.77m); } catch (SqlException ex) { err = ex.Message.Contains(Ck) ? "check constraint" : ex.Message; }
    finally { await DropCk(); }
    Check("3 second step failed", "check constraint", err);
    Check("3 booking rolled back with it", before + 1, Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_Bookings")));
    Check("3 no booking on those dates", 0, Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_Bookings WHERE SpaceId = @s AND StartOn >= '2032-01-01'", ("@s", SpaceId))));
    // Nothing held open: the space can be booked for those dates now.
    var r4 = await Book(y2, 500m);
    Check("3 the space is free again for those dates", true, r4.TryGetValue("BookingId", out var b4) && b4 is not null and not DBNull);
}
catch (Exception ex) { fail++; Console.WriteLine("FAIL  unexpected error: " + ex); }
finally
{
    SqlConnection.ClearAllPools();
    await DropCk();
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    if (d.Count == 0) { pass++; Console.WriteLine("PASS  after the run: SAC400 identical"); } else { fail++; Console.WriteLine("FAIL  after the run: " + string.Join("; ", d)); }
    await snap.DropAsync();
}
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILED")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;
