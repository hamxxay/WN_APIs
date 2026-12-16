using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using WorkNest.Application.Interfaces;

/// <summary>Helpers for the Phase 5 scenarios: API calls, SQL reads, checks, and making test customers and bookings the real way.</summary>
public sealed partial class Phase5
{
    readonly string _cs;
    TestApi _api;
    HttpClient _http;
    public int Pass, Fail;
    /// <summary>CMB_71: PassOnAsync stops after the billing job (tests 16 and 17) and fills <see cref="Ids"/>.</summary>
    public bool StopAfterJob;
    public readonly Dictionary<string, object> Ids = new();
    public readonly List<(string Test, string What, bool Ok, string Expected, string Actual)> Results = new();
    string _test = "";
    public long MaxInvoiceBefore;

    public Phase5(string cs, TestApi api)
    {
        _cs = cs;
        _api = api;
        _http = api.Staff();
    }
    public void Use(TestApi api) { _api = api; _http = api.Staff(); }
    /// <summary>Act as another staff user (CMB_71 persist: super admin user 2, so records kept in SAC400 show a real staff creator).</summary>
    public void ActAs(int userId) { _http = _api.Staff("super_admin", userId); }

    public void Test(string id, string title)
    {
        _test = id;
        Console.WriteLine();
        Console.WriteLine($"==== {id}: {title}");
    }
    public bool Check(string what, object? expected, object? actual)
    {
        string e = Convert.ToString(expected, System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        string a = Convert.ToString(actual, System.Globalization.CultureInfo.InvariantCulture) ?? "null";
        bool ok = e == a;
        if (ok) Pass++; else Fail++;
        Results.Add((_test, what, ok, e, a));
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {_test} {what}: expected [{e}], got [{a}]");
        return ok;
    }
    void Note(string s) => Console.WriteLine("      " + s);

    // ---- API --------------------------------------------------------------------------------------------------------------------
    async Task<(int Status, JsonElement Body, string Text)> Call(HttpMethod m, string url, object? body = null, bool quiet = false)
    {
        var req = new HttpRequestMessage(m, url);
        if (body != null) req.Content = JsonContent.Create(body);
        var res = await _http.SendAsync(req);
        string text = await res.Content.ReadAsStringAsync();
        JsonElement el = default;
        try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch { }
        if (!quiet) Note($"{m} {url} -> {(int)res.StatusCode} {Msg(el, text)}");
        return ((int)res.StatusCode, el, text);
    }
    static string Msg(JsonElement el, string text)
    {
        if (el.ValueKind == JsonValueKind.Object)
            foreach (var k in new[] { "message", "Message", "error" })
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString()!;
        return text.Length > 200 ? text[..200] : text;
    }
    static JsonElement Data(JsonElement el) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty("data", out var d) ? d : el;
    static string P(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object) return "missing";
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value.ValueKind == JsonValueKind.Array ? string.Join(",", p.Value.EnumerateArray().Select(x => x.ToString())) : p.Value.ToString();
        return "missing";
    }

    // ---- SQL --------------------------------------------------------------------------------------------------------------------
    async Task<object?> Scalar(string sql, params (string, object?)[] ps)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c) { CommandTimeout = 300 };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        var r = await cmd.ExecuteScalarAsync();
        return r is DBNull ? null : r;
    }
    async Task<string> S(string sql, params (string, object?)[] ps) { var v = await Scalar(sql, ps); return v == null ? "null" : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!; }
    async Task<int> I(string sql, params (string, object?)[] ps) => Convert.ToInt32(await Scalar(sql, ps) ?? 0);
    async Task<int> Exec(string sql, params (string, object?)[] ps)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c) { CommandTimeout = 300 };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync();
    }

    // ---- test data, the real way ------------------------------------------------------------------------------------------------
    public async Task<(int Id, string Code)> NewCustomer(string tag)
    {
        var (st, body, _) = await Call(HttpMethod.Post, "api/customer", new
        {
            FirstName = "CMB70", LastName = "Test " + tag, CustomerType = "Company", Company = "CMB70 Test Company " + tag,
            Email = $"cmb70-{tag.ToLowerInvariant()}@example.invalid", PhoneNumber = "0300000007" + (tag.Length > 0 ? (tag[0] % 10).ToString() : "0"),
            CityId = 1, IgnorePossibleDuplicates = true
        });
        if (st >= 300) throw new InvalidOperationException("customer not made");
        int id = Data(body).GetProperty("id").GetInt32();
        return (id, await S("SELECT Code FROM dbo.WN_Customers WHERE Id = @i", ("@i", id)));
    }

    /// <summary>Quotation (staff form) -> signed -> converted (the call the agreement signing makes) -> first invoice sent and approved.</summary>
    public async Task<(int Booking, int FirstInvoice)> NewBooking(int customerId, int spaceId, DateTime start, DateTime end, int bpm, int? whtId = null,
        bool approveFirst = true, object[]? rooms = null)
    {
        object q = rooms == null
            ? new { CustomerId = customerId, SpaceId = spaceId, StartDateTime = start, EndDateTime = end, BillingPeriodMonths = bpm, SecurityDepositMonths = 1, ValidUntil = new DateTime(2026, 12, 31), OfferingTypeId = 1 }
            : new { CustomerId = customerId, SpaceId = spaceId, StartDateTime = start, EndDateTime = end, BillingPeriodMonths = bpm, SecurityDepositMonths = 1, ValidUntil = new DateTime(2026, 12, 31), OfferingTypeId = 1, Rooms = rooms, DiscountMode = "PerRoom" };
        var (st, body, text) = await Call(HttpMethod.Post, "api/quotation", q, quiet: true);
        if (st >= 300) throw new InvalidOperationException($"quotation refused: {Msg(body, text)}");
        int qId = Data(body).GetProperty("id").GetInt32();
        int bookingId;
        using (var scope = _api.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IDbRepository>();
            var qs = scope.ServiceProvider.GetRequiredService<IQuotationService>();
            await db.UpdateQuotationStatusAsync(qId, "Signed");
            var conv = await qs.ConvertQuotationToBookingAsync(qId, 17);
            bookingId = Convert.ToInt32(conv["BookingId"]);
        }
        string url = $"api/booking/{bookingId}/send-initial-invoice" + (whtId is int w ? $"?invoiceType=wht&whTaxId={w}" : "");
        var (st2, body2, text2) = await Call(HttpMethod.Post, url, quiet: true);
        if (st2 >= 300) throw new InvalidOperationException($"first invoice refused: {Msg(body2, text2)}");
        int inv = body2.GetProperty("invoiceId").GetInt32();
        if (approveFirst)
        {
            await Call(HttpMethod.Post, $"api/invoice/{inv}/view", quiet: true);
            var (st3, b3, t3) = await Call(HttpMethod.Post, $"api/invoice/{inv}/approve", quiet: true);
            if (st3 >= 300) throw new InvalidOperationException($"first invoice approval refused: {Msg(b3, t3)}");
        }
        string rows = await S(@"SELECT CONCAT(MIN(CASE WHEN InvoiceId IS NOT NULL THEN CONVERT(CHAR(10), PeriodStart, 23) END), '..', MAX(CASE WHEN InvoiceId IS NOT NULL THEN CONVERT(CHAR(10), PeriodEnd, 23) END),
            ' next ', MIN(CASE WHEN InvoiceId IS NULL THEN CONVERT(CHAR(10), PeriodStart, 23) END)) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", bookingId));
        Note($"booking {bookingId}: space {spaceId}, bpm {bpm}{(whtId != null ? $", WHT {whtId}" : "")}{(rooms != null ? $", {rooms.Length} rooms" : "")}; first invoice {inv} covers {rows}");
        return (bookingId, inv);
    }

    async Task SetSwitch(bool on)
    {
        var (st, _, _) = await Call(HttpMethod.Put, "api/admin/billing-settings/combine-invoices", new { Enabled = on });
        Check($"switch {(on ? "on" : "off")} through the API", 200, st);
    }

    /// <summary>The billing job's own run (BillingAutomationService.ProcessRecurringBillingAsync), as the hosted service calls it.</summary>
    async Task RunBillingJob()
    {
        var svc = ActivatorUtilities.CreateInstance<WorkNest.API.Services.BillingAutomationService>(_api.Services);
        var m = typeof(WorkNest.API.Services.BillingAutomationService).GetMethod("ProcessRecurringBillingAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)m.Invoke(svc, new object[] { CancellationToken.None })!;
    }

    /// <summary>New invoices since <paramref name="after"/>: "number/header/total/shares(bookings)/approval".</summary>
    async Task<string> NewInvoices(long after, string? onlyBookings = null) => await S($@"
        SELECT STRING_AGG(x.T, ' ; ') WITHIN GROUP (ORDER BY x.Id) FROM (
        SELECT i.Id, CONCAT(i.InvoiceNumber, '/', i.BookingId, '/', CAST(i.GrandTotal AS DECIMAL(18,2)), '/',
               ISNULL((SELECT STRING_AGG(CAST(ib.BookingId AS VARCHAR(10)), '+') WITHIN GROUP (ORDER BY ib.BookingId) FROM dbo.WN_InvoiceBookings ib WHERE ib.InvoiceId = i.Id), '-'),
               '/', i.ApprovalStatus) AS T
        FROM dbo.WN_Invoices i WHERE i.Id > @a {(onlyBookings == null ? "" : $"AND (i.BookingId IN ({onlyBookings}) OR EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings ib WHERE ib.InvoiceId = i.Id AND ib.BookingId IN ({onlyBookings})))")}) x",
        ("@a", after));
    async Task<long> MaxInvoice() => Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_Invoices"));
}

public sealed partial class Phase5
{
    /// <summary>Test 21's temporary CHECK constraint on WN_InvoiceBookings (DbSnapshot.RestoreAsync also drops it).</summary>
    public const string FailConstraint = "CK_cmb70_force_failure";
    async Task DropFailConstraint() => await Exec($"IF OBJECT_ID(N'dbo.{FailConstraint}', N'C') IS NOT NULL ALTER TABLE dbo.WN_InvoiceBookings DROP CONSTRAINT {FailConstraint};");
    public async Task SetSwitchSql(bool on) => await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", on ? "true" : "false"));
}
