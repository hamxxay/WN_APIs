using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.Repositories;

// Phase 2.2 check on SAC400: CombinedInvoiceRepository against an independent query (CMB_00's #Running), the rules on real
// inputs, and shares / keep-separate inside a rolled-back transaction (the repository reads with NOLOCK, so it sees them).
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
var repo = new CombinedInvoiceRepository(cfg);
var today = new DateTime(2026, 12, 15);
int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected, actual);
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected {expected ?? "null"}, got {actual ?? "null"}");
}

Check("IsSetUp", true, await repo.IsSetUpAsync());
Check("IsSwitchOn", false, await repo.IsSwitchOnAsync());
Check("Settings WN00003", new CombineSettings(false, false), await repo.GetSettingsAsync("WN00003"));
Check("Settings unknown customer", new CombineSettings(false, false), await repo.GetSettingsAsync("NOPE"));
Check("Settings null customer", new CombineSettings(false, false), await repo.GetSettingsAsync(null));

// Independent reading: CMB_00's #Running query, as written in Database/CombinedInvoice/CMB_00_check.txt.
var expected = new Dictionary<int, CombineCandidate>();
await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    var cmd = new SqlCommand(@"
DECLARE @Today DATE = '2026-12-15';
SELECT b.Id, b.CustomerCode, s.LocationId, b.BookingStatusId, b.EndOn, b.BookingKind,
  CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule bs WHERE bs.BookingId = b.Id) THEN 1 ELSE 0 END HasSchedule,
  CASE WHEN lastInv.InvoiceNumber IS NOT NULL THEN 1 ELSE 0 END FirstInv,
  nextRow.PeriodStart, nextRow.PeriodEnd, ISNULL(NULLIF(b.BillingPeriodMonths, 0), 3) Cyc, CAST(ISNULL(b.SendWHTInvoice, 0) AS INT) Sw, b.WHTaxId,
  COALESCE(NULLIF(st.AccountReceivableId, 0), NULLIF(s.AccountReceivableId, 0), NULLIF(b.AccountReceivableId, 0), map.AccountReceivableId) Rec
FROM dbo.WN_Bookings b JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId LEFT JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId
OUTER APPLY (SELECT MAX(NULLIF(m.AccountReceivableId, 0)) AS AccountReceivableId FROM dbo.WN_ChargeTypeAccountMapping m
  WHERE m.LocationId = s.LocationId AND m.ChargeTypeId = 1 AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today)) map
OUTER APPLY (SELECT TOP 1 i.InvoiceNumber FROM dbo.WN_Invoices i WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
  AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) ORDER BY i.BillingPeriodEnd DESC, i.Id DESC) lastInv
OUTER APPLY (SELECT TOP 1 bs.PeriodStart, bs.PeriodEnd FROM dbo.WN_BookingSchedule bs LEFT JOIN dbo.WN_Invoices si ON si.Id = bs.InvoiceId
  WHERE bs.BookingId = b.Id AND (bs.InvoiceId IS NULL OR ISNULL(si.StatusId, 0) IN (5, 40, 86)) ORDER BY bs.RowNo) nextRow
WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33) AND ISNULL(b.BookingKind, N'') <> N'DayPass'
  AND CAST(b.EndOn AS DATE) > @Today AND ISNULL(b.CustomerCode, N'') <> N''", c);
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        int id = r.GetInt32(0);
        expected[id] = new CombineCandidate
        {
            BookingId = id, CustomerCode = r.IsDBNull(1) ? null : r.GetString(1), LocationId = r.GetInt32(2), StatusId = r.GetByte(3),
            EndOn = r.IsDBNull(4) ? null : r.GetDateTime(4), BookingKind = r.IsDBNull(5) ? null : r.GetString(5),
            HasRentSchedule = r.GetInt32(6) == 1, FirstInvoiceMade = r.GetInt32(7) == 1,
            NextPeriodStart = r.IsDBNull(8) ? null : r.GetDateTime(8), NextPeriodEnd = r.IsDBNull(9) ? null : r.GetDateTime(9),
            BillingCycleMonths = r.GetInt32(10), SendsWhtInvoice = r.GetInt32(11) == 1, WhtTaxId = r.IsDBNull(12) ? null : r.GetInt32(12),
            ReceivableAccountId = r.IsDBNull(13) ? null : r.GetInt32(13)
        };
    }
}
Console.WriteLine($"Independent query: {expected.Count} running bookings");

// Every running booking as the anchor: the repository's set must be exactly its customer's running bookings, field for field.
int fieldDiffs = 0, setDiffs = 0;
foreach (var id in expected.Keys.OrderBy(x => x))
{
    var got = await repo.GetCandidatesAsync(id, today);
    var want = expected.Values.Where(e => e.CustomerCode == expected[id].CustomerCode).OrderBy(e => e.BookingId).ToList();
    if (!got.Select(g => g.BookingId).SequenceEqual(want.Select(w => w.BookingId))) { setDiffs++; Console.WriteLine($"  set differs for {id}"); }
    foreach (var g in got)
        if (expected.TryGetValue(g.BookingId, out var w) && g != w) { fieldDiffs++; Console.WriteLine($"  fields differ: {g}\n             vs {w}"); }
}
Check("Customer sets equal (every running booking as anchor)", 0, setDiffs);
Check("Fields equal", 0, fieldDiffs);

// Step 2.3: with CMB_40 installed the receivable comes from dbo.WN_Invoice_ResolveAccounts; it must be the function's answer.
int resolverDiffs = 0;
await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    foreach (var id in expected.Keys.OrderBy(x => x))
    {
        var cand = (await repo.GetCandidatesAsync(id, today)).Single(x => x.BookingId == id);
        var q = new SqlCommand("SELECT AccountReceivableId FROM dbo.WN_Invoice_ResolveAccounts(@b, @d)", c);
        q.Parameters.Add("@b", SqlDbType.Int).Value = id;
        q.Parameters.Add("@d", SqlDbType.Date).Value = today;
        var v = await q.ExecuteScalarAsync();
        int? f = v is null or DBNull ? null : Convert.ToInt32(v);
        if (f != cand.ReceivableAccountId) { resolverDiffs++; Console.WriteLine($"  receivable differs for {id}: repo {cand.ReceivableAccountId}, function {f}"); }
    }
}
Check("Receivable equals WN_Invoice_ResolveAccounts (all running bookings)", 0, resolverDiffs);

// A booking that is not running is still returned as the anchor; one without a customer code comes back alone.
var b597 = await repo.GetCandidatesAsync(597, today);
Check("597 (no customer code, ended 6 Dec) comes back alone", "597", string.Join(",", b597.Select(x => x.BookingId)));
Check("Missing booking gives nothing", 0, (await repo.GetCandidatesAsync(-1, today)).Count);

// The rules on real inputs, switch on: nothing combines today (CMB_00 and the 2.1 SAC400 test agree).
var on = new CombineSettings(true, false);
int combined = 0;
foreach (var id in expected.Keys)
    if (CombinedInvoiceRules.Decide(id, await repo.GetCandidatesAsync(id, today), on, today).IsCombined) combined++;
Check("Real inputs, switch on: bookings that would combine", 0, combined);
var d592 = CombinedInvoiceRules.Decide(592, await repo.GetCandidatesAsync(592, today), on, today);
Check("592 vs 598 reason", "Booking #598's next rent is for April 2027, not March 2027.", d592.LeftOut.Single(x => x.BookingId == 598).Reason);
Check("592 vs 569 reason", "Booking #569 is at a different location.", d592.LeftOut.Single(x => x.BookingId == 569).Reason);

// Shares and keep-separate, in a transaction that is rolled back.
await using (var t = new SqlConnection(cs))
{
    await t.OpenAsync();
    await using var tx = (SqlTransaction)await t.BeginTransactionAsync();
    var ins = new SqlCommand(@"
INSERT INTO dbo.WN_InvoiceBookings (InvoiceId, BookingId, SortOrder, PeriodStart, PeriodEnd, Rent, Discount, ServiceCharge, RoomRentExclTax, Tax, Total)
VALUES (578, 547, 2, '2026-12-01', '2026-12-20', 60000, 0, 12000, 48000, 1920, 61920),
       (578, 546, 1, '2026-12-01', '2026-12-31', 100000, 0, 20000, 80000, 3200, 103200);
UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 1 WHERE Code = N'WN00003';", t, tx);
    await ins.ExecuteNonQueryAsync();
    var shares = await repo.GetSharesAsync(578);
    Check("Shares of 578 in SortOrder", "546,547", string.Join(",", shares.Select(s => s.BookingId)));
    Check("Share 547 period and total", "2026-12-01|2026-12-20|61920", shares.Count == 2 ? $"{shares[1].PeriodStart:yyyy-MM-dd}|{shares[1].PeriodEnd:yyyy-MM-dd}|{shares[1].Total:0.##}" : "");
    Check("Share 546 space name", "Office 314", shares.FirstOrDefault()?.SpaceName);
    Check("IsCombined 578", true, await repo.IsCombinedAsync(578));
    Check("IsCombined 579", false, await repo.IsCombinedAsync(579));
    Check("Settings WN00003 with keep-separate ticked", new CombineSettings(false, true), await repo.GetSettingsAsync("WN00003"));
    Check("Settings WN00018 unaffected", new CombineSettings(false, false), await repo.GetSettingsAsync("WN00018"));
    await tx.RollbackAsync();
}
Check("After rollback: 578 not combined", false, await repo.IsCombinedAsync(578));
Check("After rollback: WN00003 not kept separate", new CombineSettings(false, false), await repo.GetSettingsAsync("WN00003"));
Check("Shares of an ordinary invoice", 0, (await repo.GetSharesAsync(579)).Count);

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;
