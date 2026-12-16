using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WorkNest.API.Controllers;
using WorkNest.Application.Interfaces;
using WorkNest.Infrastructure.ExternalServices.Hikvision;

/// <summary>
/// The real WorkNest API, in this process, on SAC400 (WebApplicationFactory: the API's own Program.cs and registrations, its routes,
/// filters and controllers). Changed for the test, so nothing leaves this machine and nothing runs by itself:
///   - every background service (billing job, door sync, e-mail outbox, ...) is removed: the test calls their work itself;
///   - e-mail: a fake that records each call; the e-mail outbox rows stay in the database (put back by the snapshot);
///   - door machines (Hikvision ISAPI), UniFi, GWN and WhatsApp clients: fakes that record the call and answer nothing;
///   - every HttpClient made through IHttpClientFactory (EzPay / 1Bill, Firebase, ...) gets a handler that refuses every request;
///   - log-in: a test scheme that signs in as staff user 17 (role given per request, default super_admin, locations 1 and 2).
/// </summary>
public sealed class TestApi : WebApplicationFactory<InvoiceController>
{
    public readonly List<string> Calls = new();          // fake calls: "IEmailService.SendChallanEmailAsync", "IHikIsapiClient.X", ...
    public readonly List<string> BlockedHttp = new();    // refused outgoing requests
    public readonly List<string> EzPay = new();         // requests the fake EzPay answered: "login" / "add <ref> <amount>"
    readonly string _cs;
    readonly int? _port;
    /// <param name="kestrelPort">CMB_71 (browser check): also listen on http://localhost:{port} for a browser. A request with the X-Test-User header
    /// still uses the test sign-in; any other request uses the API's own JWT check (a token signed by its IJwtService).</param>
    public TestApi(string cs, int? kestrelPort = null)
    {
        _cs = cs;
        _port = kestrelPort;
        if (kestrelPort is int p) UseKestrel(o => o.ListenLocalhost(p));
        // the signed-in staff user's own e-mail, kept in memory only (some services find the actor by e-mail); never printed
        using (var sc = new Microsoft.Data.SqlClient.SqlConnection(cs)) { sc.Open(); using var q = new Microsoft.Data.SqlClient.SqlCommand("SELECT Email FROM dbo.WN_Users WHERE Id = 17", sc); TestAuth.StaffEmail = Convert.ToString(q.ExecuteScalar()) is { Length: > 0 } m ? m : TestAuth.StaffEmail; }
        Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_WORKNEST_API", "E:/WN_APIs/WorkNest.API");
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        b.UseEnvironment("Development");
        b.UseContentRoot("E:/WN_APIs/WorkNest.API");
        b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = _cs,
            ["HikSync:Enabled"] = "false",
            ["OneBill:Enabled"] = "true",
            ["OneBill:BaseUrl"] = "https://ezpay.invalid/",
            ["OneBill:Username"] = "cmb70",
            ["OneBill:Password"] = "cmb70",
            ["OneBill:NotifyApiKey"] = "cmb70-notify-key",
            ["Gwn:Enabled"] = "false",
        }));
        b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHostedService>();
            Replace<IEmailService>(s);
            Replace<IHikIsapiClient>(s);
            ReplaceByName(s, "IUnifiClient");
            ReplaceByName(s, "IGwnClient");
            ReplaceByName(s, "IWhatsAppClient");
            s.ConfigureAll<HttpClientFactoryOptions>(o => o.HttpMessageHandlerBuilderActions.Add(h => h.PrimaryHandler = h.Name == "OneBill" ? new FakeEzPay(EzPay) : new Refuse(BlockedHttp, allowGoogleKeys: _port != null)));
            string scheme = _port == null ? "Test" : "TestOrJwt";
            var auth = s.AddAuthentication(o => { o.DefaultScheme = scheme; o.DefaultAuthenticateScheme = scheme; o.DefaultChallengeScheme = scheme; o.DefaultForbidScheme = scheme; })
             .AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
            if (_port != null)
                auth.AddPolicyScheme("TestOrJwt", "Test header or the API's JWT", o => o.ForwardDefaultSelector = ctx => ctx.Request.Headers.ContainsKey("X-Test-User") ? "Test" : "Bearer");
            s.PostConfigure<AuthenticationOptions>(o => { o.DefaultScheme = scheme; o.DefaultAuthenticateScheme = scheme; o.DefaultChallengeScheme = scheme; o.DefaultForbidScheme = scheme; });
        });
    }

    void Replace<T>(IServiceCollection s) where T : class
    {
        s.RemoveAll<T>();
        s.AddSingleton<T>(_ => Fake<T>.Create(Calls));
    }
    void ReplaceByName(IServiceCollection s, string interfaceName)
    {
        var d = s.FirstOrDefault(x => x.ServiceType.Name == interfaceName);
        if (d == null) return;
        var t = d.ServiceType;
        foreach (var x in s.Where(x => x.ServiceType == t).ToList()) s.Remove(x);
        var create = typeof(Fake<>).MakeGenericType(t).GetMethod("Create")!;
        s.AddSingleton(t, _ => create.Invoke(null, new object[] { Calls })!);
    }

    /// <summary>EzPay, faked: log-in gives a token; "add invoice" answers status 1 with ids (as EzPay does), so the real One Bill code runs.</summary>
    sealed class FakeEzPay(List<string> log) : HttpMessageHandler
    {
        static long _id = 900000;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            string body = r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct);
            string answer;
            if (r.RequestUri!.AbsolutePath.Contains("login", StringComparison.OrdinalIgnoreCase))
            { lock (log) log.Add("login"); answer = "{\"status\":1,\"data\":{\"token\":\"cmb70-token\"}}"; }
            else
            {
                using var d = System.Text.Json.JsonDocument.Parse(body);
                string refNo = d.RootElement.TryGetProperty("concat_vendor_invoice_one_bill_ref", out var rf) ? rf.ToString() : "?";
                string amount = d.RootElement.TryGetProperty("amount", out var am) ? am.ToString() : "?";
                lock (log) log.Add($"add {refNo} {amount}");
                long id = Interlocked.Increment(ref _id);
                answer = "{\"status\":1,\"message\":\"Invoice created successfully!\",\"data\":{\"id\":" + id + ",\"tran_auth_id\":" + (id + 1) + "}}";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Refuses every outgoing request. With <paramref name="allowGoogleKeys"/> (browser mode, CMB_71) one kind is let through: a GET of
    /// Google's public signing keys (https://www.googleapis.com/service_accounts/v1/jwk/...), which the API needs to check a staff
    /// member's Firebase sign-in. Nothing is sent but the GET.</summary>
    sealed class Refuse(List<string> log, bool allowGoogleKeys = false) : HttpMessageHandler
    {
        static readonly HttpMessageInvoker Real = new(new SocketsHttpHandler());
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (allowGoogleKeys && r.Method == HttpMethod.Get && r.RequestUri is { Scheme: "https", Host: "www.googleapis.com" } u
                && u.AbsolutePath.StartsWith("/service_accounts/v1/jwk/", StringComparison.Ordinal))
                return Real.SendAsync(r, ct);
            lock (log) log.Add($"{r.Method} {r.RequestUri?.Host}{r.RequestUri?.AbsolutePath}");
            throw new HttpRequestException("CMB_70: outgoing requests are refused in this test.");
        }
    }

    /// <summary>A client signed in as staff (user 17 by default). Headers X-Test-User / X-Test-Role change who.</summary>
    public HttpClient Staff(string role = "super_admin", int userId = 17)
    {
        var c = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = _port is int kp ? new Uri($"http://localhost:{kp}") : new Uri("http://localhost") });
        c.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
        c.DefaultRequestHeaders.Add("X-Test-Role", role);
        return c;
    }
}

public sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e) : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
{
    public static string StaffEmail = "cmb70-staff@example.invalid";
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-User", out var u)) return Task.FromResult(AuthenticateResult.NoResult());
        string user = u.ToString(), role = Request.Headers.TryGetValue("X-Test-Role", out var r) ? r.ToString() : "super_admin";
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user), new("sub", user), new(ClaimTypes.Role, role), new("role", role),
            new(ClaimTypes.Email, StaffEmail), new("email", StaffEmail),
            new("location_ids", "1,2"),
        };
        var id = new ClaimsIdentity(claims, "Test", ClaimTypes.NameIdentifier, ClaimTypes.Role);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), "Test")));
    }
}

/// <summary>Records the call ("Interface.Method") and answers the default value: completed tasks, null, 0, false.</summary>
public class Fake<T> : DispatchProxy where T : class
{
    List<string> _calls = null!;
    public static T Create(List<string> calls)
    {
        var p = Create<T, Fake<T>>();
        ((Fake<T>)(object)p)._calls = calls;
        return p;
    }
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
        string extra = typeof(T) == typeof(IEmailService) && a != null ? " | " + string.Join(" | ", a.OfType<string>().Select(x => x.Replace(TestAuth.StaffEmail, "<staff>", StringComparison.OrdinalIgnoreCase)).Select(x => x.Length > 160 ? x[..160] : x)) : "";
        lock (_calls) _calls.Add($"{typeof(T).Name}.{m!.Name}{extra}");
        var rt = m.ReturnType;
        if (rt == typeof(Task)) return Task.CompletedTask;
        if (rt == typeof(ValueTask)) return ValueTask.CompletedTask;
        if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = rt.GetGenericArguments()[0];
            object? v = inner == typeof(bool) ? true : inner.IsValueType ? Activator.CreateInstance(inner) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, new[] { v });
        }
        if (rt == typeof(bool)) return true;
        return rt.IsValueType && rt != typeof(void) ? Activator.CreateInstance(rt) : null;
    }
}
