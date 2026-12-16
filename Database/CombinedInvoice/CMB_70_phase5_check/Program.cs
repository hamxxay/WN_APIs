using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{ Console.WriteLine("Refusing to run: SAC400 only."); return 2; }
string mode = args.Length > 1 ? args[1] : "run";
var snap = new DbSnapshot(cs, s => Console.WriteLine(s));
IEnumerable<string> CsNames() => Directory.EnumerateFiles("E:/WN_APIs", "*.cs", SearchOption.AllDirectories)
    .Where(f => f.Contains("WorkNest.API") || f.Contains("WorkNest.Application") || f.Contains("WorkNest.Infrastructure"))
    .Where(f => !f.Contains("\\bin\\") && !f.Contains("\\obj\\") && !f.Contains("/bin/") && !f.Contains("/obj/"))
    .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"dbo\.([A-Za-z_][A-Za-z0-9_]*)").Select(m => m.Groups[1].Value)).Distinct();

if (mode == "run" || mode == "setup")
{
    if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: a run stopped half way. Run 'restore' first."); return 2; }
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        int others = Convert.ToInt32(await new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID", c).ExecuteScalarAsync());
        string sw = Convert.ToString(await new SqlCommand("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'", c).ExecuteScalarAsync()) ?? "";
        Console.WriteLine($"Before: other sessions on SAC400 = {others}, switch = {sw}");
        if (others > 0 || sw != "false") { Console.WriteLine("Refusing to run: another program is using SAC400, or the switch is not off."); return 2; }
    }
    await snap.TakeAsync(CsNames());
    Phase5? p = null;
    try
    {
        void Report(TestApi api)
        {
            Console.WriteLine("fake calls: " + string.Join(", ", api.Calls.Select(x => x.Split(" | ")[0]).GroupBy(x => x).Select(g => $"{g.Key} x{g.Count()}")));
            Console.WriteLine("fake EzPay: " + string.Join(", ", api.EzPay));
            Console.WriteLine("refused http: " + (api.BlockedHttp.Count == 0 ? "none" : string.Join(", ", api.BlockedHttp)));
        }
        using (var api = new TestApi(cs))
        {
            p = new Phase5(cs, api);
            await p.PassOffAsync();
            Report(api);
        }
        if (mode == "run")
        {
            await snap.RestoreAsync();
            var d1 = await snap.VerifyAsync();
            p.Test("between passes", "SAC400 put back after pass 1");
            p.Check("SAC400 identical to the copy and the fingerprints", "", string.Join("; ", d1));
            await p.SetSwitchSql(false);
            using var api2 = new TestApi(cs);
            p.Use(api2);
            await p.PassOnAsync();
            Report(api2);
        }
    }
    catch (Exception ex) { Console.WriteLine("FAIL  unexpected error: " + ex); if (p != null) p.Fail++; }
    finally
    {
        await snap.RestoreAsync();
        var d = await snap.VerifyAsync();
        Console.WriteLine(d.Count == 0 ? "PASS  after the run: SAC400 identical to the copy (every app table) and the fingerprints (every other table); audit rows kept"
                                       : "FAIL  after the run: " + string.Join("\n  ", d));
        if (d.Count == 0) await snap.DropAsync(); else if (p != null) p.Fail++;
        if (p != null && d.Count == 0) p.Pass++;
    }
    if (p != null)
    {
        if (mode == "run") await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "results.json"), JsonSerializer.Serialize(p.Results.Select(r => new { r.Test, r.What, r.Ok, r.Expected, r.Actual })));
        Console.WriteLine(p.Fail == 0 ? $"ALL PASS {p.Pass}/{p.Pass}" : $"FAILED {p.Fail} of {p.Pass + p.Fail}");
        return p.Fail == 0 ? 0 : 1;
    }
    return 1;
}
if (mode == "selftest")
{
    if (await snap.ExistsAsync())
    {
        await snap.RestoreAsync();
        var d0 = await snap.VerifyAsync();
        if (d0.Count > 0) { Console.WriteLine("VERIFY (earlier copy): " + string.Join("\n  ", d0)); return 1; }
        await snap.DropAsync();
    }
    await snap.TakeAsync(CsNames());
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        // a changed row, a new row in a table with an identity, a deleted row put back later
        await new SqlCommand(@"SET QUOTED_IDENTIFIER ON;
            UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices';
            UPDATE dbo.WN_Invoices SET GrandTotal = GrandTotal + 1 WHERE Id = 599;
            DELETE FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = (SELECT MAX(RowNo) FROM dbo.WN_BookingSchedule WHERE BookingId = 592);
            INSERT INTO dbo.WN_OneTimeDiscounts (BookingId, AppliesTo, TargetInvoiceId, DiscountType, DiscountValue, Reason, Status, CreatedBy)
            SELECT 592, N'Invoice', 99, N'Fixed', 1, N'CMB_70 selftest', N'Pending', 17;", c).ExecuteNonQueryAsync();
    }
    Console.WriteLine("changed: " + string.Join(", ", await snap.ChangedAsync()));
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    Console.WriteLine(d.Count == 0 ? "VERIFY: identical" : "VERIFY: " + string.Join("\n  ", d));
    if (d.Count == 0) await snap.DropAsync();
    return d.Count == 0 ? 0 : 1;
}
if (mode == "probe")
{
    if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: run restore first."); return 2; }
    await snap.TakeAsync(CsNames());
    try
    {
        using var api = new TestApi(cs);
        var http = api.Staff();
        async Task<JsonElement> Call(HttpMethod m, string url, object? body = null)
        {
            var req = new HttpRequestMessage(m, url);
            if (body != null) req.Content = JsonContent.Create(body);
            var res = await http.SendAsync(req);
            string text = await res.Content.ReadAsStringAsync();
            Console.WriteLine($"  {m} {url} -> {(int)res.StatusCode} {text[..Math.Min(text.Length, 900)]}");
            try { return JsonDocument.Parse(text).RootElement.Clone(); } catch { return default; }
        }
        await Call(HttpMethod.Get, "api/admin/billing-settings");
        var cust = await Call(HttpMethod.Post, "api/customer", new
        {
            FirstName = "CMB70", LastName = "Test A", CustomerType = "Company", Company = "CMB70 Test Company A", Email = "cmb70-a@example.invalid",
            PhoneNumber = "03000000070", CityId = 1, IgnorePossibleDuplicates = true
        });
        int custId = cust.GetProperty("data").GetProperty("id").GetInt32();
        var q = await Call(HttpMethod.Post, "api/quotation", new
        {
            CustomerId = custId, SpaceId = 73, StartDateTime = new DateTime(2026, 12, 16), EndDateTime = new DateTime(2027, 12, 15),
            BillingPeriodMonths = 1, SecurityDepositMonths = 1, ValidUntil = new DateTime(2026, 12, 31), OfferingTypeId = 1
        });
        int qId = q.GetProperty("data").GetProperty("id").GetInt32();
        using (var scope = api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<WorkNest.Application.Interfaces.IDbRepository>();
            var qs = scope.ServiceProvider.GetRequiredService<WorkNest.Application.Interfaces.IQuotationService>();
            await db.UpdateQuotationStatusAsync(qId, "Signed");
            var conv = await qs.ConvertQuotationToBookingAsync(qId, 17);
            Console.WriteLine("  convert: " + string.Join(", ", conv.Select(kv => $"{kv.Key}={kv.Value}")));
            int bId = Convert.ToInt32(conv["BookingId"]);
            await Call(HttpMethod.Get, $"api/booking/{bId}/initial-invoice");
            await Call(HttpMethod.Post, $"api/booking/{bId}/send-initial-invoice");
            await Call(HttpMethod.Get, $"api/booking/{bId}/schedule");
            await using var c = new SqlConnection(cs);
            await c.OpenAsync();
            await using var r = await new SqlCommand($"SELECT Id, InvoiceNumber, InvoiceTypeId, StatusId, ApprovalStatus, GrandTotal, CAST(BillingPeriodStart AS DATE), CAST(BillingPeriodEnd AS DATE), SecurityDepositAmount FROM dbo.WN_Invoices WHERE BookingId = {bId}", c).ExecuteReaderAsync();
            while (await r.ReadAsync()) Console.WriteLine("  invoice: " + string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i))));
        }
        Console.WriteLine("fake calls: " + string.Join(", ", api.Calls.Distinct()) + " | refused http: " + string.Join(", ", api.BlockedHttp));
    }
    finally
    {
        await snap.RestoreAsync();
        var d = await snap.VerifyAsync();
        Console.WriteLine(d.Count == 0 ? "VERIFY: identical" : "VERIFY: " + string.Join("\n  ", d));
        if (d.Count == 0) await snap.DropAsync();
    }
    return 0;
}
if (mode == "restore")
{
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    Console.WriteLine(d.Count == 0 ? "VERIFY: identical" : "VERIFY: " + string.Join("\n  ", d));
    if (d.Count == 0) await snap.DropAsync();
    return d.Count == 0 ? 0 : 1;
}
return 0;
