using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

// Phase 3.1 check on SAC400: the forecast staff see when a booking is made and on the booking page, on real bookings.
//   592 and 598 (WN00003, both invoiced, next months March and April 2027): combined with each other from April 2027.
//   595 (WN00018, no first invoice yet): its monthly bills start the month after its first-invoice period.
//   The switch off and the customer option on give their reasons; the booking details (staff) carry the same answer.
// It writes nothing but the switch, WN00003's option and, for a moment, 592's March row (as in CMB_47-50), each restored in the
// finally block; it checks no other row changed.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test changes the switch for a moment, and runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var clock = new FixedClock(new DateTime(2026, 12, 15));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var forecaster = new CombinedInvoiceForecaster(repo, schedule, clock);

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
async Task Exec(string sql, params (string, object)[] ps)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c);
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
    await cmd.ExecuteNonQueryAsync();
}
string Str(object? o) => o?.ToString() ?? "null";
async Task<CombineForecast> Forecast(int id)
{
    var f = await forecaster.ForecastAsync(id) ?? throw new InvalidOperationException($"No forecast for {id}.");
    Console.WriteLine($"      #{id}: {f.Message}");
    foreach (var x in f.LeftOut) Console.WriteLine($"         left out #{x.BookingId}: {x.Reason}");
    return f;
}
string Has(CombineForecast f, int id) => f.With.FirstOrDefault(w => w.BookingId == id) is { } p ? $"{id} from {p.From:yyyy-MM}" : $"{id} not on it";

// Everything an invoice or a booking touches: nothing may change (the forecast only reads).
string sumSql = @"SELECT CONCAT((SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings), '|', (SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule), '|',
    (SELECT MAX(Id) FROM dbo.WN_Invoices), '|', (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings), '|', (SELECT MAX(Id) FROM dbo.Vouchers))";
string before = Str(await Scalar(sumSql));
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
Console.WriteLine($"Before: switch={switchBefore}, WN00003 keeps separate={keepBefore}");
if (switchBefore != "false" || keepBefore != "0")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

bool aligned = false;
try
{
    Console.WriteLine("---- switch off");
    Check("592 with the switch off", CombinedInvoiceRules.SwitchedOff, (await Forecast(592)).Message);

    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    Console.WriteLine("---- switch on");
    var f592 = await Forecast(592);
    Check("592: combined with 598 from April 2027 (592 next March, 598 next April)", "598 from 2027-04", Has(f592, 598));
    var f598 = await Forecast(598);
    Check("598: combined with 592 from April 2027", "592 from 2027-04", Has(f598, 592));
    Check("598's message names 592 and April 2027", true, f598.Message.Contains("#592") && f598.Message.Contains("April 2027"));

    // Today the bill rules give 598 alone: 592 bills March first. Once 592's March is billed (lined up as in CMB_47-50: its March row
    // pointed at invoice 599 for a moment), the bill rules for April must give what the forecast said for April.
    var today598 = CombinedInvoiceRules.Decide(598, await repo.GetCandidatesAsync(598, clock.Today), await repo.GetSettingsAsync("WN00003"), clock.Today);
    Check("598 today: billed alone (592 is still a month behind)", "598", string.Join(",", today598.BookingIds));
    await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = 599 WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL");
    aligned = true;
    var decided = CombinedInvoiceRules.Decide(598, await repo.GetCandidatesAsync(598, clock.Today), await repo.GetSettingsAsync("WN00003"), clock.Today);
    var forecastApril = f598.With.Where(w => w.From == new DateTime(2027, 4, 1)).Select(w => w.BookingId).Append(598).OrderBy(i => i);
    Check("598 April, once 592's March is billed: the bill rules give what the forecast said", string.Join(",", forecastApril), string.Join(",", decided.BookingIds));
    Check("592 then: combined with 598 from April 2027, as before", "598 from 2027-04", Has(await Forecast(592), 598));
    await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = 599");
    aligned = false;

    // 595: before its first invoice.
    var first = await schedule.GetFirstPeriodAsync(595);
    var end595 = (DateTime?)await Scalar("SELECT EndOn FROM dbo.WN_Bookings WHERE Id = 595");
    var after595 = CombinedInvoiceForecaster.MonthAfterFirstInvoice(first, end595);
    Console.WriteLine($"      595's first-invoice period: {first?.Figures.PeriodStart:yyyy-MM-dd} - {first?.Figures.PeriodEnd:yyyy-MM-dd}; monthly bills from {after595:yyyy-MM}");
    Check("595's first-invoice period ends on its last day before the next month", true, after595 != null && first!.Figures.PeriodEnd.AddDays(1).Month == after595.Value.Month);
    var f595 = await Forecast(595);
    Check("595 is judged from that month (combined from it or later, or a reason)", true,
        f595.WillCombine ? f595.CombinedFrom >= after595 : !string.IsNullOrWhiteSpace(f595.NotCombinedReason));

    // The booking page (staff): the same answer.
    var bookings = new BookingService(new DbRepository(cfg), null!, null!, null!, clock, schedules: schedule, combined: forecaster);
    var details = await bookings.GetBookingDetailsAsync("592", null);
    var d = details.Data as BookingDetailsResponseDto;
    Console.WriteLine($"      details 592: {d?.CombinedInvoiceMessage}");
    Check("booking details 592 (staff): the same answer", $"{string.Join(",", f592.CombinedWith)}|{f592.CombinedFrom:yyyy-MM}|{f592.Message}",
        $"{string.Join(",", d?.CombinedWith ?? new List<int>())}|{d?.CombinedFrom:yyyy-MM}|{d?.CombinedInvoiceMessage}");
    var dj = JsonSerializer.Serialize(d, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    Check("details JSON carries combinedWith, combinedFrom and combinedInvoiceMessage, not notCombinedReason", "True|True|True|False",
        $"{dj.Contains("\"combinedWith\"")}|{dj.Contains("\"combinedFrom\"")}|{dj.Contains("\"combinedInvoiceMessage\"")}|{dj.Contains("\"notCombinedReason\"")}");

    await Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 1 WHERE Code = N'WN00003'");
    Console.WriteLine("---- WN00003 keeps invoices separate");
    Check("592 with the option on", CombinedInvoiceRules.KeptSeparate, (await Forecast(592)).Message);
    var d2 = (await bookings.GetBookingDetailsAsync("592", null)).Data as BookingDetailsResponseDto;
    Check("details 592: the reason, no combinedWith", $"{CombinedInvoiceRules.KeptSeparate}|null", $"{d2?.NotCombinedReason}|{(d2?.CombinedWith == null ? "null" : "set")}");
}
catch (Exception ex)
{
    fail++;
    Console.WriteLine("FAIL  exception: " + ex);
}
finally
{
    if (aligned)
        try { await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = 599"); }
        catch (Exception ex) { fail++; Console.WriteLine("FAIL  clean-up 592 row: " + ex.Message); }
    try { await Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003' AND KeepInvoicesSeparate <> 0"); }
    catch (Exception ex) { fail++; Console.WriteLine("FAIL  clean-up option: " + ex.Message); }
    try { await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices' AND SettingValue <> @v", ("@v", switchBefore)); }
    catch (Exception ex) { fail++; Console.WriteLine("FAIL  clean-up switch: " + ex.Message); }
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: option", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("nothing else changed: bookings, schedules, invoices, shares, vouchers", before, Str(await Scalar(sumSql)));
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
