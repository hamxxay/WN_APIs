using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.Repositories;

// Phase 3.2 check on SAC400: the PDF of a combined invoice.
//   O. Ordinary invoices (599: one recurring line; 86: three lines): no sections, one row per line, and the same PDF text as the code
//      before 3.2 made (render_old, run first, writes old_<id>.pdf into the output folder).
//   A. The April combined invoice of 592 + 598 (made as in CMB_49): the download path gives a section per booking in the invoice's
//      order, each line under its booking, subtotals 315,000 and 875,000, and one total 1,190,000.
//   B. The e-mail retry path (InvoiceDeliveryRetryService) gives exactly the same data.
//   C. 1Bill: at its own location (1, 1Bill off) no 1Bill line; moved to location 2 (1Bill on) the 1Bill line prints; with location 2
//      switched off it goes again. The sections and total are the same each time.
// The PDF text names the customer, so it is never printed: only what was checked. The copies to look at (eye_*.pdf) are masked;
// every unmasked PDF is deleted at the end. The finally block restores the switch, 592's March row, location 2's 1Bill switch and the
// content stamps of 86 and 599, and removes the invoice made.
// Usage: dotnet run -- <path to appsettings.Development.json> <output folder>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
string outDir = args[1];
Directory.CreateDirectory(outDir);
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Warning));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var clock = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;
int[] ordinary = { 599, 86 };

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
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    return await cmd.ExecuteNonQueryAsync();
}
string Str(object? o) => o?.ToString() ?? "null";
string Yes(bool b) => b ? "yes" : "no";

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string locationsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Locations";
string ordinarySql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Invoices WHERE Id IN (599, 86)";
string ordinaryLinesSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_InvoiceLines WHERE InvoiceId IN (599, 86)";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql)), locationsBefore = Str(await Scalar(locationsSql));
string ordinaryBefore = Str(await Scalar(ordinarySql)), ordinaryLinesBefore = Str(await Scalar(ordinaryLinesSql));
var stampBefore = new Dictionary<int, object?>();
foreach (var id in ordinary) stampBefore[id] = await Scalar("SELECT InvoiceContentVersionId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", id));
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string loc1Before = Str(await Scalar("SELECT CAST(OneBillEnabled AS INT) FROM dbo.WN_Locations WHERE Id = 1"));
string loc2Before = Str(await Scalar("SELECT CAST(OneBillEnabled AS INT) FROM dbo.WN_Locations WHERE Id = 2"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, 1Bill loc 1={loc1Before}, loc 2={loc2Before}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || loc1Before != "0" || loc2Before != "1")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}
if (!await Exists("WN_InvoiceBookings_GetByInvoice"))
{
    Console.WriteLine("Refusing to run: CMB_45 (dbo.WN_InvoiceBookings_GetByInvoice) is not on SAC400.");
    return 2;
}
async Task<bool> Exists(string proc) => Convert.ToInt32(await Scalar("SELECT CASE WHEN OBJECT_ID(@p, N'P') IS NOT NULL THEN 1 ELSE 0 END", ("@p", "dbo." + proc))) == 1;

var unmasked = new List<string>();   // deleted at the end: they name the customer
string Pdf(string name, StatementInvoicePdfDto dto)
{
    string path = Path.Combine(outDir, name + ".pdf");
    File.WriteAllBytes(path, StatementInvoicePdfGenerator.GeneratePdf(dto));
    if (!name.StartsWith("eye_")) unmasked.Add(path);
    return PdfRender.Text(path);
}
string Lines(StatementInvoicePdfDto d) => string.Join(" ; ", d.LineItems.Select(l => $"{l.BookingId?.ToString() ?? "-"}:{l.PriceExclVat:0.00}:{l.VatAmount:0.00}:{l.Description.Length}"));
string Sections(StatementInvoicePdfDto d) => string.Join(",", d.Sections.Select(s => $"{s.BookingId}:{s.SpaceName}:{s.PeriodStart:yyyy-MM-dd}..{s.PeriodEnd:yyyy-MM-dd}"));
string Kinds(StatementInvoicePdfDto d) => string.Join("", StatementInvoicePdfGenerator.TableRows(d).Select(r => r.Kind switch
    { InvoiceTableRowKind.SectionHeading => "H", InvoiceTableRowKind.SectionSubtotal => "S", _ => "L" }));
string Subtotals(StatementInvoicePdfDto d) => string.Join(",", StatementInvoicePdfGenerator.TableRows(d).Where(r => r.Kind == InvoiceTableRowKind.SectionSubtotal).Select(r => r.Amount.ToString("0.00")));

var made = new List<int>();
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares, '/', x.ApprovalStatus), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, i.ApprovalStatus, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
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
    Console.WriteLine($"      removed invoices {string.Join(", ", made)}");
    made.Clear();
}

bool aligned = false, loc2Changed = false;
try
{
    // O. Ordinary invoices: exactly as before.
    Console.WriteLine("---- O: ordinary invoices");
    foreach (var id in ordinary)
    {
        var d = (await PdfRender.ControllerDtoAsync(cs, cfg, id))!;
        var r = (await PdfRender.RetryDtoAsync(cs, cfg, id))!;
        Check($"O {id} no sections, no line booking", "0|0", $"{d.Sections.Count}|{d.LineItems.Count(l => l.BookingId != null)}");
        Check($"O {id} one table row per line", new string('L', d.LineItems.Count), Kinds(d));
        Check($"O {id} retry path: no sections, same lines", $"0|{Lines(d)}", $"{r.Sections.Count}|{Lines(r)}");
        string text = Pdf($"new_{id}", d);
        Pdf($"eye_new_{id}", PdfRender.Masked((await PdfRender.ControllerDtoAsync(cs, cfg, id))!));
        Check($"O {id} PDF has no booking heading", "no", Yes(text.Contains("Booking #") || text.Contains("Subtotal for booking")));
        string oldPath = Path.Combine(outDir, $"old_{id}.pdf");
        if (File.Exists(oldPath))
        {
            unmasked.Add(oldPath);
            var a = PdfRender.Text(oldPath).Split('\n');
            var b = text.Split('\n');
            int differ = Math.Abs(a.Length - b.Length) + a.Zip(b).Count(p => p.First != p.Second);
            Check($"O {id} PDF text the same as the code before 3.2 (lines that differ)", 0, differ);
        }
        else { fail++; Console.WriteLine($"FAIL  O {id}: {oldPath} missing (run render_old first)"); }
    }

    // Make the April combined invoice, as in CMB_49 B1.
    Console.WriteLine("---- make the April combined invoice of 592 + 598");
    Check("align 592's March row", 1, await Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice)));
    aligned = true;
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var made1 = await new RecurringInvoicer(cfg, clock, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    if (made1.InvoiceId is int mid) made.Add(mid);
    Check("combined invoice made", "INV-REC-C592-20270401/592/1190000/2/PendingApproval", await NewInvoices());
    int inv = made.Single();
    string dbLines = Str(await Scalar("SELECT STRING_AGG(CAST(BookingId AS VARCHAR(10)), ',') WITHIN GROUP (ORDER BY SortOrder, Id) FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i", ("@i", inv)));
    string invLoc = Str(await Scalar("SELECT LocationId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv)));
    Console.WriteLine($"      invoice {inv}: lines by booking {dbLines}; LocationId {invLoc}");

    // A. The download / e-mail / approval path.
    Console.WriteLine("---- A: the download path");
    var A = (await PdfRender.ControllerDtoAsync(cs, cfg, inv))!;
    Check("A sections, in the invoice's order", "592:Office 345:2027-04-01..2027-04-30,598:Office 343:2027-04-01..2027-04-30", Sections(A));
    Check("A each line names its booking, as in the database", dbLines, string.Join(",", A.LineItems.Select(l => Str(l.BookingId))));
    Check("A table: heading, lines, subtotal per booking", "H" + new string('L', A.LineItems.Count(l => l.BookingId == 592)) + "S" + "H" + new string('L', A.LineItems.Count(l => l.BookingId == 598)) + "S", Kinds(A));
    Check("A subtotals", "315000.00,875000.00", Subtotals(A));
    Check("A one total", "1190000.00", A.CurrentInvoiceTotal.ToString("0.00"));
    Check("A the subtotals add up to the lines", A.LineItems.Sum(l => l.PriceExclVat).ToString("0.00"),
        StatementInvoicePdfGenerator.TableRows(A).Where(r => r.Kind == InvoiceTableRowKind.SectionSubtotal).Sum(r => r.Amount).ToString("0.00"));
    string ta = Pdf("comb_A", A);
    Pdf("eye_combined", PdfRender.Masked((await PdfRender.ControllerDtoAsync(cs, cfg, inv))!));
    int h592 = ta.IndexOf("Booking #592 - Office 345 (01 Apr 2027 to 30 Apr 2027)", StringComparison.Ordinal);
    int h598 = ta.IndexOf("Booking #598 - Office 343 (01 Apr 2027 to 30 Apr 2027)", StringComparison.Ordinal);
    Check("A PDF: both headings, 592 first", "yes", Yes(h592 >= 0 && h598 > h592));
    Check("A PDF: both subtotals", "yes", Yes(ta.Contains("Subtotal for booking #592") && ta.Contains("Subtotal for booking #598")));
    Check("A PDF: the subtotal amounts", "yes", Yes(ta.Contains("315,000.00") && ta.Contains("875,000.00")));
    Check("A PDF: the invoice number and the one total", "yes", Yes(ta.Contains("INV-REC-C592-20270401") && ta.Contains("1,190,000.00")));

    // B. The e-mail retry path: the same data.
    Console.WriteLine("---- B: the e-mail retry path");
    var B = (await PdfRender.RetryDtoAsync(cs, cfg, inv))!;
    Check("B same sections", Sections(A), Sections(B));
    Check("B same lines", Lines(A), Lines(B));
    Check("B same total", A.CurrentInvoiceTotal.ToString("0.00"), B.CurrentInvoiceTotal.ToString("0.00"));
    Check("B same table", Kinds(A) + "|" + Subtotals(A), Kinds(B) + "|" + Subtotals(B));
    string tb = Pdf("comb_B", B);
    Check("B PDF: both headings", "yes", Yes(tb.Contains("Booking #592 - Office 345") && tb.Contains("Booking #598 - Office 343")));

    // C. 1Bill follows the location's switch, as for any invoice.
    Console.WriteLine("---- C: 1Bill");
    const string OneBillLine = "Please use the 1Bill number to pay from any bank app";
    Check("C1 own location (1, 1Bill off): no 1Bill line", "no", Yes(ta.Contains("1Bill")));
    await Exec("UPDATE dbo.WN_Invoices SET LocationId = 2, InvoiceContentVersionId = NULL WHERE Id = @i", ("@i", inv));
    var C2 = (await PdfRender.ControllerDtoAsync(cs, cfg, inv))!;
    string t2 = Pdf("comb_C2", C2);
    Pdf("eye_combined_1bill", PdfRender.Masked((await PdfRender.ControllerDtoAsync(cs, cfg, inv))!));
    Check("C2 location 2 (1Bill on): the 1Bill line prints", "yes", Yes(t2.Contains(OneBillLine)));
    Check("C2 the same sections and total", Sections(A) + "|" + Subtotals(A) + "|1190000.00", Sections(C2) + "|" + Subtotals(C2) + "|" + C2.CurrentInvoiceTotal.ToString("0.00"));
    loc2Changed = true;
    await Exec("UPDATE dbo.WN_Locations SET OneBillEnabled = 0 WHERE Id = 2");
    var C3 = (await PdfRender.ControllerDtoAsync(cs, cfg, inv))!;
    string t3 = Pdf("comb_C3", C3);
    Check("C3 location 2 switched off: no 1Bill line", "no", Yes(t3.Contains(OneBillLine)));
    Check("C3 the same sections and total", Sections(A) + "|" + Subtotals(A) + "|1190000.00", Sections(C3) + "|" + Subtotals(C3) + "|" + C3.CurrentInvoiceTotal.ToString("0.00"));
    await Exec("UPDATE dbo.WN_Locations SET OneBillEnabled = 1 WHERE Id = 2");
    loc2Changed = false;

    await RemoveMade();
    Check("nothing left after the clean-up", "null", await NewInvoices());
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
    if (made.Count > 0) await Step("remove the invoice made", RemoveMade);
    if (aligned) await Step("592's March row", () => Exec("UPDATE dbo.WN_BookingSchedule SET InvoiceId = NULL WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId = @i", ("@i", AlignInvoice)));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
    if (loc2Changed) await Step("location 2's 1Bill switch", () => Exec("UPDATE dbo.WN_Locations SET OneBillEnabled = 1 WHERE Id = 2"));
    foreach (var id in ordinary)
        await Step($"content stamp of {id}", () => Exec("UPDATE dbo.WN_Invoices SET InvoiceContentVersionId = @v WHERE Id = @i AND ISNULL(InvoiceContentVersionId, -1) <> ISNULL(@v, -1)",
            ("@i", id), ("@v", stampBefore[id]!)));
    foreach (var f in unmasked) await Step("delete " + Path.GetFileName(f), () => { File.Delete(f); return Task.CompletedTask; });
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
Check("restore: locations (1Bill switches)", locationsBefore, Str(await Scalar(locationsSql)));
Check("restore: invoices 599 and 86", ordinaryBefore, Str(await Scalar(ordinarySql)));
Check("restore: their lines", ordinaryLinesBefore, Str(await Scalar(ordinaryLinesSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Check("no unmasked PDF left", 0, unmasked.Count(File.Exists));
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;
