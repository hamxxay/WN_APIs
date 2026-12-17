// CMB_75: the super admin preview (api/admin/combined-invoices/preview) on SAC400. READ ONLY: it writes nothing.
// Prints booking numbers, location ids, statuses and reasons; customer codes are hashed and names are never printed.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this check runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var today = args.Length > 1 ? DateTime.Parse(args[1]) : DateTime.Today;
var clock = new FixedClock(today);
var previewer = new CombinedInvoicePreviewer(repo, schedule, clock);

int pass = 0, fail = 0;
void Check(string what, bool ok, string detail = "")
{
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}{(detail == "" ? "" : ": " + detail)}");
}
static string H(string? s) => s == null ? "null" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Trim().ToUpperInvariant())))[..8];

Console.WriteLine($"Today {today:yyyy-MM-dd}");
var sw = Stopwatch.StartNew();
var rows = await repo.GetPreviewRowsAsync(today);
Console.WriteLine($"Preview rows: {rows.Count} running bookings of customers with 2 or more, read in {sw.ElapsedMilliseconds} ms");

// 1. The shared query: each preview row's inputs equal what GetCandidatesAsync (billing and the booking page) reads for that booking.
int same = 0, differ = 0;
foreach (var r in rows)
{
    var own = (await repo.GetCandidatesAsync(r.Candidate.BookingId, today)).FirstOrDefault(c => c.BookingId == r.Candidate.BookingId);
    if (own == r.Candidate) same++; else { differ++; Console.WriteLine($"  differs: booking {r.Candidate.BookingId}"); }
}
Check("preview rows = GetCandidatesAsync rows", differ == 0, $"{same} same, {differ} different");

// 2. Every running monthly booking of a customer with two or more is in the preview (count straight from the table).
await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    await using var cmd = new SqlCommand(@"SELECT COUNT(*) FROM dbo.WN_Bookings b
        WHERE ISNULL(b.IsDeleted,0)=0 AND b.BookingStatusId IN (1,2,5,33) AND ISNULL(b.BookingKind,N'')<>N'DayPass'
          AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) > @T) AND NULLIF(LTRIM(RTRIM(b.CustomerCode)),N'') IS NOT NULL
          AND b.CustomerCode IN (SELECT CustomerCode FROM dbo.WN_Bookings
                                 WHERE ISNULL(IsDeleted,0)=0 AND BookingStatusId IN (1,2,5,33) AND ISNULL(BookingKind,N'')<>N'DayPass'
                                   AND (EndOn IS NULL OR CAST(EndOn AS DATE) > @T) GROUP BY CustomerCode HAVING COUNT(*) >= 2)", c);
    cmd.Parameters.AddWithValue("@T", today.Date);
    int expected = Convert.ToInt32(await cmd.ExecuteScalarAsync());
    Check("row count matches a direct count", expected == rows.Count, $"expected {expected}, got {rows.Count}");
}

// 3. The preview for the next three months, and the controller's answer for the default month.
var thisMonth = new DateTime(today.Year, today.Month, 1);
for (int i = 1; i <= 3; i++)
{
    var p = await previewer.PreviewAsync(thisMonth.AddMonths(i));
    Console.WriteLine();
    Console.WriteLine($"== {CombinedInvoiceRules.MonthName(p.Month)}: switch {(p.SwitchOn ? "on" : "off")}, set up {p.SetUp}, {p.Customers.Count} customer/location groups");
    foreach (var cu in p.Customers)
    {
        Console.WriteLine($"  [{cu.Status}] customer {H(cu.CustomerCode)} location {cu.LocationId}" +
            (cu.Invoices.Count > 0 ? "  invoices: " + string.Join(" | ", cu.Invoices.Select(x => string.Join("+", x.Select(id => "#" + id)))) : "") +
            (cu.CombinedFrom is { } f ? $"  from {f:yyyy-MM}" : "") + (cu.KeepsSeparate ? "  (keeps separate)" : ""));
        foreach (var b in cu.Bookings)
            Console.WriteLine($"      #{b.BookingId} next {b.NextMonth:yyyy-MM} {b.Status}{(b.Reason == null ? "" : " - " + b.Reason)}");
    }
    // Consistency: a combined booking is on exactly one invoice; every invoice has 2+ bookings of one group; reasons on the rest.
    bool ok = p.Customers.All(cu =>
        cu.Invoices.All(x => x.Count >= 2) &&
        cu.Invoices.SelectMany(x => x).Count() == cu.Invoices.SelectMany(x => x).Distinct().Count() &&
        cu.Bookings.Where(b => b.Status == PreviewStatus.Combined).Select(b => b.BookingId).OrderBy(x => x)
            .SequenceEqual(cu.Invoices.SelectMany(x => x).OrderBy(x => x)) &&
        cu.Bookings.Where(b => b.Status != PreviewStatus.Combined).All(b => !string.IsNullOrWhiteSpace(b.Reason)));
    Check($"{p.Month:yyyy-MM}: invoices, statuses and reasons agree", ok);
}

var controller = new CombinedInvoicePreviewController(previewer, clock);
var res = await controller.Preview(null) as OkObjectResult;
Check("controller answers 200 for the default month", res != null);
var bad = await controller.Preview("2020-01") as BadRequestObjectResult;
Check("controller refuses a past month", bad != null);

Console.WriteLine();
Console.WriteLine(fail == 0 ? $"ALL PASS {pass}/{pass}" : $"FAILED {fail} of {pass + fail}");
return fail == 0 ? 0 : 1;

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
