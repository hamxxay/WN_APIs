using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Common.Responses;
using WorkNest.Infrastructure.Repositories;

// Phase 2.8 check on SAC400: the switch and the customer option, changed through the API code, and the builder respecting both.
//   1. api/admin/billing-settings (BillingSettingsController, real repository and builder): read, turn on (audited), read again,
//      turn on again ("already on").
//   2. The customer option through CustomerService (real DbRepository; WN_Customers_Update with CMB_44): read, turn on, the booking
//      form refused, turn off. Nothing else on the customer or its user (17) changes, timestamps aside.
//   3. The builder (592 and 598 lined up for April 2027, as in CMB_47-49):
//        switch on, WN00003 keeps invoices separate -> not combined, nothing made;
//        switch on, option off                       -> the combined invoice (then removed);
//        switch off (through the API)                -> not combined, nothing made.
// The finally block always restores the switch, the option and 592's March row, and removes any invoice made.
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
var today = new DateTime(2026, 12, 15);
const int AlignInvoice = 599;
const string CustomerGuid = "DA7E2DF3-D9B9-4BBD-AD50-E6BD350F9D50";   // WN00003 (customer 3, user 17)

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
// A row without its timestamps and the option, as a short hash, to show nothing else changed.
async Task<string> RowWithout(string table, int id, params string[] drop)
{
    var j = Str(await Scalar($"SELECT * FROM dbo.{table} WHERE Id = @id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES", ("@id", id)));
    var o = JsonNode.Parse(j)!.AsObject();
    foreach (var k in drop) o.Remove(k);
    // Compared by hash only: the row holds personal details, which must never appear in the output.
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(o.ToJsonString())))[..16];
}
string[] stamps = { "UpdatedAt", "UpdatedOn", "ModifiedAt", "ModifiedOn", "LastModified", "KeepInvoicesSeparate" };

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
long auditBefore = Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql));
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Id = 3"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string customerBefore = await RowWithout("WN_Customers", 3, stamps), userBefore = await RowWithout("WN_Users", 17, stamps);
string otherSettingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(SettingKey, SettingValue, Description, UpdatedOn)) FROM dbo.WN_BillingSettings WHERE SettingKey <> N'CombineInvoices'";
string otherSettingsBefore = Str(await Scalar(otherSettingsSql));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, audit={auditBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null"
    || Str(await Scalar("SELECT Code FROM dbo.WN_Customers WHERE IdGUID = @g", ("@g", Guid.Parse(CustomerGuid)))) != "WN00003")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

BillingSettingsController Settings() => new(new BillingSettingsRepository(cfg), builder, lf.CreateLogger<BillingSettingsController>())
{
    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
};
(int Status, ApiResponse Body, JsonElement Data) Answer(IActionResult r)
{
    var o = (ObjectResult)r;
    var body = (ApiResponse)o.Value!;
    var data = JsonSerializer.SerializeToElement(body.Data);
    Console.WriteLine($"      answer {o.StatusCode ?? 200}: {body.Message} {data}");
    return (o.StatusCode ?? 200, body, data);
}
string P(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ToString() : "missing";
var customers = new CustomerService(new DbRepository(cfg), null!, null!);
string Keep(ApiResponse r) => r.Data is IDictionary<string, object?> d && d.TryGetValue("KeepInvoicesSeparate", out var v) ? Str(v) : "missing";

var made = new List<int>();
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(InvoiceNumber, '/', CAST(GrandTotal AS DECIMAL(18,0))), ' ; ') WITHIN GROUP (ORDER BY Id)
    FROM dbo.WN_Invoices WHERE Id > @m", ("@m", maxBefore["WN_Invoices"])));
async Task RemoveMade(bool check = true)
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
    Console.WriteLine($"      removed invoices {string.Join(", ", made)}");
    made.Clear();
    if (check) Check("      nothing left after the clean-up", "null", await NewInvoices());
}

bool aligned = false;
try
{
    // 1. The switch through the API.
    Console.WriteLine("---- 1: api/admin/billing-settings");
    var (g1s, _, g1) = Answer(await Settings().Get());
    Check("1a read: off, found, scripts ready", "200|False|True|True", $"{g1s}|{P(g1, "combineInvoices")}|{P(g1, "combineInvoicesFound")}|{P(g1, "combineInvoicesReady")}");
    Check("1a read: every setting listed", 5, g1.GetProperty("settings").GetArrayLength());
    var (p1s, p1b, p1) = Answer(await Settings().SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
    Check("1b turn on", "200|True|False", $"{p1s}|{P(p1, "combineInvoices")}|{P(p1, "wasOn")}");
    Check("1b the message", true, p1b.Message.StartsWith("Combined invoices are on."));
    Check("1b saved", "true", Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
    Check("1b audited (old -> new)", "CombineInvoices|U|{\"SettingKey\":\"CombineInvoices\",\"SettingValue\":\"false\"}|{\"SettingKey\":\"CombineInvoices\",\"SettingValue\":\"true\"}|-1|WorkNest.API",
        Str(await Scalar("SELECT TOP 1 CONCAT(RecordId, '|', Operation, '|', OldValues, '|', NewValues, '|', ChangedByUserId, '|', SourceApp) FROM dbo.WN_AuditLog WHERE AuditId > @a AND EntityName = N'WN_BillingSettings' ORDER BY AuditId DESC", ("@a", auditBefore))));
    var (_, _, g2) = Answer(await Settings().Get());
    Check("1c read again: on", "True", P(g2, "combineInvoices"));
    var (_, p2b, _) = Answer(await Settings().SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = true }));
    Check("1d turn on again", "Combined invoices were already on.", p2b.Message);
    Check("1 the other settings untouched", otherSettingsBefore, Str(await Scalar(otherSettingsSql)));

    // 2. The customer option through CustomerService.
    Console.WriteLine("---- 2: the customer option");
    var r0 = await customers.GetCustomerByIdAsync(CustomerGuid);
    Check("2a read: off", "True|False", $"{r0.IsSuccessful}|{Keep(r0)}");
    var u1 = await customers.UpdateCustomerAsync(CustomerGuid, new CustomerRequest { KeepInvoicesSeparate = true }, canChangeDetails: true);
    Console.WriteLine($"      {u1.IsSuccessful}: {u1.Message}");
    Check("2b turn on: saved, the result row has it", "True|True", $"{u1.IsSuccessful}|{Keep(u1)}");
    Check("2b in the table", "1", Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Id = 3")));
    var r1 = await customers.GetCustomerByIdAsync(CustomerGuid);
    Check("2b read: on", "True", Keep(r1));
    Check("2b audited by the customer trigger", true, Convert.ToInt32(await Scalar(
        "SELECT COUNT(*) FROM dbo.WN_AuditLog WHERE AuditId > @a AND EntityName = N'WN_Customers' AND RecordId = N'3' AND Operation = 'U' AND NewValues LIKE N'%\"KeepInvoicesSeparate\":true%'", ("@a", auditBefore))) >= 1);
    var u2 = await customers.UpdateCustomerAsync(CustomerGuid, new CustomerRequest { KeepInvoicesSeparate = false });
    Check("2c the booking form cannot turn it off", $"False|{CustomerService.OnlySuperAdminMessage}", $"{u2.IsSuccessful}|{u2.Message}");
    Check("2c still on", "1", Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Id = 3")));

    // 3. The builder respects both. 592 and 598 bill April next.
    Check("align 592's March row", 1,
        await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    Console.WriteLine("---- 3: the builder");
    var b1 = await builder.TryBillAsync(592, today);
    Console.WriteLine($"      {b1.Outcome}: {b1.Message}");
    Check("3a switch on, kept separate: not combined, the reason", $"NotCombined|{CombinedInvoiceRules.KeptSeparate}", $"{b1.Outcome}|{b1.Message}");
    Check("3a nothing made", "null", await NewInvoices());

    var u3 = await customers.UpdateCustomerAsync(CustomerGuid, new CustomerRequest { KeepInvoicesSeparate = false }, canChangeDetails: true);
    Check("2d turn off (staff)", "True|False", $"{u3.IsSuccessful}|{Keep(u3)}");
    Check("2d in the table", "0", Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Id = 3")));
    var b2 = await builder.TryBillAsync(592, today);
    if (b2.InvoiceId is int id2) made.Add(id2);
    Console.WriteLine($"      {b2.Outcome}: {b2.Message}");
    Check("3b switch on, option off: combined", "Billed|INV-REC-C592-20270401|1190000.00|592,598", $"{b2.Outcome}|{b2.InvoiceNumber}|{b2.Total:0.00}|{string.Join(",", b2.BookingIds)}");
    await RemoveMade();

    var (p3s, p3b, p3) = Answer(await Settings().SetCombineInvoices(new BillingSettingsController.CombineInvoicesRequest { Enabled = false }));
    Check("3c turn off through the API", "200|False|True", $"{p3s}|{P(p3, "combineInvoices")}|{P(p3, "wasOn")}");
    var b3 = await builder.TryBillAsync(592, today);
    Console.WriteLine($"      {b3.Outcome}: {b3.Message}");
    Check("3c switch off: not combined, the reason", $"NotCombined|{CombinedInvoiceRules.SwitchedOff}", $"{b3.Outcome}|{b3.Message}");
    Check("3c nothing made", "null", await NewInvoices());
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
    if (made.Count > 0) await Step("remove the invoices made", () => RemoveMade(check: false));
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Id = 3 AND KeepInvoicesSeparate <> 0"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices' AND SettingValue <> @v", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Id = 3")));
Check("restore: customer 3 otherwise unchanged (timestamps aside)", customerBefore, await RowWithout("WN_Customers", 3, stamps));
Check("restore: user 17 unchanged (timestamps aside)", userBefore, await RowWithout("WN_Users", 17, stamps));
Check("restore: the other billing settings", otherSettingsBefore, Str(await Scalar(otherSettingsSql)));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"Audit rows written meanwhile (kept): {await Scalar("SELECT STRING_AGG(CONCAT(EntityName, ' ', Operation, ' x', n), ', ') FROM (SELECT EntityName, Operation, COUNT(*) n FROM dbo.WN_AuditLog WHERE AuditId > @m GROUP BY EntityName, Operation) x", ("@m", auditBefore))}");
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;
