using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using WorkNest.Application.Interfaces;

// CMB_71: the staff site in a real browser against SAC400. See README.txt.
//   serve <appsettings> <work folder>: copies SAC400, makes the Phase 5 test data (switch on, billing job), serves the API on
//       http://localhost:5200 (fakes for e-mail, doors, EzPay; no background jobs), writes <work>/session.json (a token signed by
//       the API for super admin user 2, and the test ids), then waits for <work>/stop. Then restores SAC400 and verifies it.
//   restore <appsettings>: put SAC400 back after a stopped run.
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{ Console.WriteLine("Refusing to run: SAC400 only."); return 2; }
string mode = args.Length > 1 ? args[1] : "serve";
var snap = new DbSnapshot(cs, s => Console.WriteLine(s));

// persist <appsettings> <email> <partner booking> <space> <start> <end> <billing months> <capacity>: one combined invoice KEPT in SAC400
// (no copy, no restore), made through the API with the same fakes and no background jobs; the switch is put back as it was.
if (mode == "persist")
{
    if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: run 'restore' first."); return 2; }
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        int others = Convert.ToInt32(await new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID", c).ExecuteScalarAsync());
        // Nothing is copied or restored here, so another program may be running; it is only reported.
        if (others > 0) Console.WriteLine($"Note: {others} other session(s) on SAC400 (another WorkNest.API?). The switch is on only for the generate step.");
    }
    using var papi = new TestApi(cs);
    var pp = new Phase5(cs, papi);
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        // super admin user 2's e-mail: in memory only (the actor some services look up by e-mail); never printed
        TestAuth.StaffEmail = Convert.ToString(await new SqlCommand("SELECT Email FROM dbo.WN_Users WHERE Id = 2 AND RoleId = 1", c).ExecuteScalarAsync()) ?? TestAuth.StaffEmail;
    }
    pp.ActAs(2);
    try
    {
        await pp.PersistCombinedAsync(args[2], int.Parse(args[3]), int.Parse(args[4]), DateTime.Parse(args[5]), DateTime.Parse(args[6]), int.Parse(args[7]), int.Parse(args[8]));
    }
    catch (Exception ex) { Console.WriteLine("FAIL  unexpected error: " + ex.Message); pp.Fail++; }
    Console.WriteLine("ids: " + JsonSerializer.Serialize(pp.Ids));
    Console.WriteLine(pp.Fail == 0 ? $"ALL PASS {pp.Pass}/{pp.Pass}" : $"FAILED {pp.Fail} of {pp.Pass + pp.Fail}");
    return pp.Fail == 0 ? 0 : 1;
}
// persistflow <appsettings> <customer id> <partner booking> <space> <start> <end> <billing months> <combined month>: the whole staff path,
// quotation to ledgers, KEPT in SAC400 (see QuotationFlow.cs); fakes, no background jobs, acting as super admin 2.
if (mode == "persistflow")
{
    if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: run 'restore' first."); return 2; }
    using var fapi = new TestApi(cs);
    var fp = new Phase5(cs, fapi);
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        TestAuth.StaffEmail = Convert.ToString(await new SqlCommand("SELECT Email FROM dbo.WN_Users WHERE Id = 2 AND RoleId = 1", c).ExecuteScalarAsync()) ?? TestAuth.StaffEmail;
    }
    fp.ActAs(2);
    try
    {
        await fp.PersistQuotationFlowAsync(int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), DateTime.Parse(args[5]), DateTime.Parse(args[6]), int.Parse(args[7]), DateTime.Parse(args[8]), args.Length > 9 ? int.Parse(args[9]) : null);
    }
    catch (Exception ex) { Console.WriteLine("FAIL  unexpected error: " + ex.Message); fp.Fail++; }
    Console.WriteLine("ids: " + JsonSerializer.Serialize(fp.Ids));
    Console.WriteLine(fp.Fail == 0 ? $"ALL PASS {fp.Pass}/{fp.Pass}" : $"FAILED {fp.Fail} of {fp.Pass + fp.Fail}");
    return fp.Fail == 0 ? 0 : 1;
}
// peek <appsettings> <api path>: READ-ONLY. Calls a list endpoint in this process (new code, fakes) and prints only Id, InvoiceNumber,
// SpaceName and BookingNumbers of each row (no customer data). Writes nothing, so it may run next to another WorkNest.API.
if (mode == "peek")
{
    using var kapi = new TestApi(cs);
    var http = kapi.Staff();
    var resp = await http.GetAsync(args[2]);
    var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    Console.WriteLine($"GET {args[2]} -> {(int)resp.StatusCode}");
    if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        foreach (var row in data.EnumerateArray())
        {
            string F(string name) => row.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value.ToString();
            Console.WriteLine($"  {F("Id")} | {F("InvoiceNumber")} | space: {F("SpaceName")} | bookings: {F("BookingNumbers")}");
        }
    return 0;
}
if (mode == "restore")
{
    if (!await snap.ExistsAsync()) { Console.WriteLine("nothing to restore"); return 0; }
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    Console.WriteLine(d.Count == 0 ? "PASS  SAC400 identical" : "FAIL  " + string.Join("\n  ", d));
    if (d.Count == 0) await snap.DropAsync();
    return d.Count == 0 ? 0 : 1;
}
// resume <appsettings> <work folder>: a serve whose process was stopped without restoring (to run newer API code on the same data): keeps
// the existing copy (cmb70bak) and the test data, serves again, and restores from that copy at the end. Needs the earlier session.json.
bool resume = mode == "resume";
if ((mode != "serve" && !resume) || args.Length < 3) { Console.WriteLine("usage: serve|resume <appsettings> <work folder> | restore <appsettings>"); return 2; }
string work = args[2];
Directory.CreateDirectory(work);
string stopFile = Path.Combine(work, "stop"), sessionFile = Path.Combine(work, "session.json");
File.Delete(stopFile);
JsonElement? earlierIds = null;
if (resume)
{
    if (!await snap.ExistsAsync() || !File.Exists(sessionFile)) { Console.WriteLine("Nothing to resume: no copy (cmb70bak) or no session.json."); return 2; }
    earlierIds = JsonDocument.Parse(File.ReadAllText(sessionFile)).RootElement.GetProperty("ids").Clone();
}
else
{
File.Delete(sessionFile);
if (await snap.ExistsAsync()) { Console.WriteLine("cmb70bak exists: a run stopped half way. Run 'restore' (or 'resume') first."); return 2; }
await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    int others = Convert.ToInt32(await new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID", c).ExecuteScalarAsync());
    string sw = Convert.ToString(await new SqlCommand("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'", c).ExecuteScalarAsync()) ?? "";
    Console.WriteLine($"Before: other sessions on SAC400 = {others}, switch = {sw}");
    if (others > 0 || sw != "false") { Console.WriteLine("Refusing to run: another program is using SAC400, or the switch is not off."); return 2; }
}
IEnumerable<string> CsNames() => Directory.EnumerateFiles("E:/WN_APIs", "*.cs", SearchOption.AllDirectories)
    .Where(f => f.Contains("WorkNest.API") || f.Contains("WorkNest.Application") || f.Contains("WorkNest.Infrastructure"))
    .Where(f => !f.Contains("\\bin\\") && !f.Contains("\\obj\\") && !f.Contains("/bin/") && !f.Contains("/obj/"))
    .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"dbo\.([A-Za-z_][A-Za-z0-9_]*)").Select(m => m.Groups[1].Value)).Distinct();
await snap.TakeAsync(CsNames());
}
int rc = 1;
try
{
    using var api = new TestApi(cs, 5200);
    api.StartServer();
    Phase5? p = null;
    if (!resume)
    {
        p = new Phase5(cs, api) { StopAfterJob = true };
        await p.PassOnAsync();
        Console.WriteLine(p.Fail == 0 ? $"setup ALL PASS {p.Pass}/{p.Pass}" : $"setup FAILED {p.Fail} of {p.Pass + p.Fail}");
        if (args.Length > 3 && args[3] == "createbooking")
        {
            await p.CreateBookingScenarioAsync();
            Console.WriteLine(p.Fail == 0 ? $"createbooking ALL PASS {p.Pass}/{p.Pass}" : $"createbooking FAILED {p.Fail} of {p.Pass + p.Fail}");
        }
    }
    else Console.WriteLine("resumed on the existing copy and test data");

    // A token as a real sign-in of super admin user 2 makes it (AuthService.SessionDataAsync): the user's public id, e-mail and role,
    // signed by the API's own IJwtService. Kept only in the work folder (deleted at the end); never printed.
    string publicId, email;
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        await using var r = await new SqlCommand("SELECT CAST(IdGUID AS NVARCHAR(50)), Email FROM dbo.WN_Users WHERE Id = 2 AND RoleId = 1 AND IsActive = 1", c).ExecuteReaderAsync();
        if (!await r.ReadAsync()) throw new InvalidOperationException("Super admin user 2 not found.");
        publicId = r.GetString(0); email = r.GetString(1);
    }
    string token;
    using (var scope = api.Services.CreateScope())
        token = scope.ServiceProvider.GetRequiredService<IJwtService>().GenerateToken(publicId, email, "super_admin");
    var user = new { email, userId = publicId, roles = new[] { "super_admin" }, displayName = "Browser test", locationId = (int?)null, locationIds = Array.Empty<int>() };
    await File.WriteAllTextAsync(sessionFile, JsonSerializer.Serialize(new { token, user, ids = (object?)p?.Ids ?? earlierIds }));
    Console.WriteLine("READY http://localhost:5200 (session.json written; create the stop file to finish)");
    var until = DateTime.Now.AddHours(8);
    while (!File.Exists(stopFile) && DateTime.Now < until) await Task.Delay(1000);
    Console.WriteLine(File.Exists(stopFile) ? "stop file found" : "time limit reached");
    Console.WriteLine("fake calls: " + string.Join(", ", api.Calls.Select(x => x.Split(" | ")[0]).GroupBy(x => x).Select(g => $"{g.Key} x{g.Count()}")));
    Console.WriteLine("refused http: " + (api.BlockedHttp.Count == 0 ? "none" : string.Join(", ", api.BlockedHttp)));
    rc = p == null || p.Fail == 0 ? 0 : 1;
}
catch (Exception ex) { Console.WriteLine("FAIL  unexpected error: " + ex); }
finally
{
    File.Delete(sessionFile);
    await snap.RestoreAsync();
    var d = await snap.VerifyAsync();
    Console.WriteLine(d.Count == 0 ? "PASS  after the run: SAC400 identical to the copy (every app table) and the fingerprints (every other table); audit rows kept"
                                   : "FAIL  after the run: " + string.Join("\n  ", d));
    if (d.Count == 0) await snap.DropAsync(); else rc = 1;
}
return rc;
