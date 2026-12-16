using System.Data;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using WorkNest.API.Services;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.BookingEnds;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

// Phase 4.3 check on SAC400: transfer and customer-change refusals name a combined invoice (CMB_61, CMB_28).
// 592 and 598 (WN00003) bill April 2027 next, as in CMB_47 to CMB_60. Every procedure is called for real; each refuses before it writes.
//   N  switch off, 592's own April invoice approved and unpaid -> the note is empty and every refusal reads exactly as before;
//   C  switch on, the April combined invoice approved and unpaid -> the transfer preview, the space transfer, the customer's transfer
//      request, accepting and finalising a request (a test request inside a rolled-back transaction) and the customer change all
//      refuse, and the transfer refusals name the invoice and both bookings;
//   P  the combined invoice paid in full -> the note is empty and the preview no longer refuses for unpaid invoices.
// The room-transfer procedures need a multi-room booking (none on SAC400): the note in their text is checked, and the C# rule by a unit test.
// Everything is put back after each case; the finally block always restores the switch, the schedule rows and the bookings.
// Usage: dotnet run -- <path to appsettings.Development.json>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test writes and removes data, and runs on SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
using var lf = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; }).SetMinimumLevel(LogLevel.Warning));
var repo = new CombinedInvoiceRepository(cfg);
var schedule = new BookingScheduleService(new RentScheduleBookingRepository(cfg), new RentScheduleGate(cfg), new BookingRoomsRepository(cfg), new MultiRoomInvoiceRepository(cfg));
var builder = new CombinedInvoiceBuilder(cs, repo, schedule, lf.CreateLogger("CombinedInvoiceBuilder"));
var dec15 = new FixedClock(new DateTime(2026, 12, 15));
const int AlignInvoice = 599;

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
async Task<DataTable> Table(string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c);
    var t = new DataTable();
    t.Load(await cmd.ExecuteReaderAsync());
    return t;
}
string Str(object? o) => o?.ToString() ?? "null";

// ---- state before the test --------------------------------------------------------------------------------------------------------
string[] tables = { "WN_Invoices", "WN_InvoiceLines", "WN_InvoiceBookings", "Vouchers", "Ledgers", "CustomerLedger", "WN_CustomerSTInvoice",
                    "WN_SecurityDeposits", "CustomersVendors", "WN_OneTimeDiscounts", "WN_InvoicePrepaidPeriods", "WN_BookingEnds", "WN_InvoiceDeliveryQueue", "WN_TransferRequests", "WN_SpaceTransferRequests", "WN_BookingTransfers" };
var maxBefore = new Dictionary<string, long>();
foreach (var t in tables) maxBefore[t] = Convert.ToInt64(await Scalar($"SELECT ISNULL(MAX(Id), 0) FROM dbo.{t}"));
long auditBefore = Convert.ToInt64(await Scalar("SELECT ISNULL(MAX(AuditId), 0) FROM dbo.WN_AuditLog"));
string scheduleSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598)";
string bookingsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_Bookings WHERE Id IN (592, 598)";
string depositsSql = "SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.WN_SecurityDeposits WHERE BookingId IN (592, 598)";
string scheduleBefore = Str(await Scalar(scheduleSql)), bookingsBefore = Str(await Scalar(bookingsSql)), depositsBefore = Str(await Scalar(depositsSql));
var scheduleRows = await Table("SELECT * FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598) ORDER BY Id");
var bookingRows = await Table("SELECT Id, EndOn, BookingStatusId, UpdatedOn, UpdatedById FROM dbo.WN_Bookings WHERE Id IN (592, 598)");
string switchBefore = Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'"));
string keepBefore = Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'"));
string row2Before = Str(await Scalar("SELECT InvoiceId FROM dbo.WN_BookingSchedule WHERE BookingId = 592 AND RowNo = 2"));
string endsBefore = Str(await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingEnds WHERE BookingId IN (592, 598)"));
Console.WriteLine($"Before: switch={switchBefore}, keep separate={keepBefore}, 592 row 2 invoice={row2Before}, ends of 592/598={endsBefore}, schedule rows={scheduleRows.Rows.Count}");
Console.WriteLine("        max ids: " + string.Join(", ", maxBefore.Select(kv => $"{kv.Key}={kv.Value}")) + $", audit={auditBefore}");
if (switchBefore != "false" || keepBefore != "0" || row2Before != "null" || endsBefore != "0")
{
    Console.WriteLine("Refusing to run: SAC400 is not in the state this test expects.");
    return 2;
}

// ---- helpers ----------------------------------------------------------------------------------------------------------------------
async Task<string> NewInvoices() => Str(await Scalar(@"SELECT STRING_AGG(CONCAT(x.InvoiceNumber, '/', x.BookingId, '/', CAST(x.GrandTotal AS DECIMAL(18,0)), '/', x.Shares, '/', x.ApprovalStatus, '/', x.StatusId), ' ; ') WITHIN GROUP (ORDER BY x.Id)
    FROM (SELECT i.Id, i.InvoiceNumber, i.BookingId, i.GrandTotal, i.ApprovalStatus, i.StatusId, (SELECT COUNT(*) FROM dbo.WN_InvoiceBookings s WHERE s.InvoiceId = i.Id) AS Shares FROM dbo.WN_Invoices i WHERE i.Id > @m) x",
    ("@m", maxBefore["WN_Invoices"])));
async Task<int?> InvoiceId(string number) => await Scalar("SELECT Id FROM dbo.WN_Invoices WHERE InvoiceNumber = @n AND Id > @m", ("@n", number), ("@m", maxBefore["WN_Invoices"])) is object o ? Convert.ToInt32(o) : null;
async Task<string> Shares(int invoiceId) => Str(await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', CAST(Total AS DECIMAL(18,2))), ' ; ') WITHIN GROUP (ORDER BY SortOrder) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", invoiceId)));
async Task<string> Header(int invoiceId) => Str(await Scalar("SELECT CONCAT(StatusId, '|', ApprovalStatus, '|', CAST(GrandTotal AS DECIMAL(18,2)), '|', CONVERT(CHAR(10), DueOn, 23), '|', CAST(PaidTotal AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invoiceId)));
async Task<string> SharesAddUp(int invoiceId) => Str(await Scalar("SELECT CASE WHEN (SELECT SUM(Total) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i) = (SELECT GrandTotal FROM dbo.WN_Invoices WHERE Id = @i) THEN 'yes' ELSE 'no' END", ("@i", invoiceId)));
async Task<string> RowsOn(int invoiceId) => Str(await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', RowNo), ' ; ') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", ("@i", invoiceId)));
async Task<string> Row(int bookingId, int rowNo) => Str(await Scalar("SELECT CONCAT(CONVERT(CHAR(10), PeriodEnd, 23), '|', CAST(Total AS DECIMAL(18,2)), '|', ISNULL(CAST(InvoiceId AS NVARCHAR(20)), 'none')) FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND RowNo = @r", ("@b", bookingId), ("@r", rowNo)));
async Task<string> RowTotal(int bookingId, int rowNo) => Str(await Scalar("SELECT CAST(Total AS DECIMAL(18,2)) FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND RowNo = @r", ("@b", bookingId), ("@r", rowNo)));
async Task<int> RowCount(int bookingId) => Convert.ToInt32(await Scalar("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", bookingId)));
async Task<string> VoucherBalance(int invoiceId) => Str(await Scalar("SELECT CAST(SUM(Debit) - SUM(Credit) AS DECIMAL(18,2)) FROM dbo.Ledgers WHERE VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", invoiceId)));
async Task<string> EndOn(int bookingId) => Str(await Scalar("SELECT CONCAT(CONVERT(CHAR(10), EndOn, 23), '|', BookingStatusId) FROM dbo.WN_Bookings WHERE Id = @b", ("@b", bookingId)));
string Money(string a, string b) => (decimal.Parse(a) + decimal.Parse(b)).ToString("0.00");
int originalRows598 = scheduleRows.Select("BookingId = 598").Length;

async Task<int> BillApril(IBusinessClock clock, string what)
{
    var r = await builder.TryBillAsync(592, clock.Today, CombinedBillMode.NextMonth, null);
    Console.WriteLine($"      {what}: {r.Outcome} {r.InvoiceNumber} {r.Total:0.00} [{string.Join(",", r.BookingIds)}] {r.Message}");
    if (r.Outcome != CombinedBillOutcome.Billed || r.InvoiceId == null) throw new InvalidOperationException($"{what}: the April invoice was not made ({r.Outcome}: {r.Message}).");
    return r.InvoiceId.Value;
}
void Show(BookingEndResult r) =>
    Console.WriteLine($"      end {r.EndId}: state {r.State}, rebilled {r.RebilledInvoiceNumber ?? "none"}, delete [{string.Join(",", r.Invoices.Delete.Select(i => i.Id))}], " +
        $"cancel [{string.Join(",", r.Invoices.Cancel.Select(i => i.Id))}], attention [{string.Join(",", r.Invoices.Attention.Select(i => i.Id))}], errors [{string.Join(" | ", r.InvoiceErrors)}]");

// Puts back everything a scenario wrote: the invoices made (with their vouchers), the end records, the schedule rows and the bookings.
async Task Reset(bool align)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var tx = c.BeginTransaction();
    async Task Run(string sql, params (string, object)[] ps)
    {
        await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }
    await Run(@"DECLARE @inv TABLE (Id INT, No NVARCHAR(50));
        INSERT INTO @inv SELECT Id, InvoiceNumber FROM dbo.WN_Invoices WHERE Id > @m AND BookingId IN (592, 598);
        IF EXISTS (SELECT 1 FROM dbo.WN_Invoices WHERE Id > @m AND BookingId NOT IN (592, 598)) THROW 50001, 'An invoice of another booking was made meanwhile; stopping.', 1;
        DELETE FROM dbo.WN_BookingSchedule WHERE BookingId IN (592, 598);   -- first: its rows point at the invoices (FK_WN_BookingSchedule_Invoice); put back below
        DECLARE @v TABLE (Id INT);
        INSERT INTO @v SELECT i.VoucherId FROM dbo.WN_Invoices i JOIN @inv x ON x.Id = i.Id WHERE i.VoucherId IS NOT NULL
        UNION SELECT vo.Id FROM dbo.Vouchers vo JOIN @inv x ON vo.RefId = x.Id AND vo.RefNo = x.No;
        DELETE FROM dbo.Ledgers WHERE VoucherId IN (SELECT Id FROM @v);
        UPDATE dbo.WN_Invoices SET VoucherId = NULL WHERE Id IN (SELECT Id FROM @inv);
        DELETE FROM dbo.Vouchers WHERE Id IN (SELECT Id FROM @v);
        DELETE cl FROM dbo.CustomerLedger cl JOIN @inv x ON cl.RefId = x.Id AND cl.RefNo = x.No;
        DELETE FROM dbo.WN_CustomerSTInvoice WHERE CustomerInvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoicePrepaidPeriods WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoiceDeliveryQueue WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_InvoiceLines WHERE InvoiceId IN (SELECT Id FROM @inv);      -- explicit: FK_WN_InvoiceLines_Invoice is disabled on SAC400
        DELETE FROM dbo.WN_InvoiceBookings WHERE InvoiceId IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_Invoices WHERE Id IN (SELECT Id FROM @inv);
        DELETE FROM dbo.WN_BookingEnds WHERE Id > @e AND BookingId IN (592, 598);",
        ("@m", maxBefore["WN_Invoices"]), ("@e", maxBefore["WN_BookingEnds"]));
    using (var bulk = new SqlBulkCopy(c, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls, tx) { DestinationTableName = "dbo.WN_BookingSchedule" })
    {
        foreach (DataColumn col in scheduleRows.Columns) bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);
        await bulk.WriteToServerAsync(scheduleRows);
    }
    foreach (DataRow b in bookingRows.Rows)
        await Run("UPDATE dbo.WN_Bookings SET EndOn = @e, BookingStatusId = @s, UpdatedOn = @u, UpdatedById = @by WHERE Id = @id",
            ("@e", b["EndOn"]), ("@s", b["BookingStatusId"]), ("@u", b["UpdatedOn"]), ("@by", b["UpdatedById"]), ("@id", b["Id"]));
    if (align) await Run("UPDATE dbo.WN_BookingSchedule SET InvoiceId = @i WHERE BookingId = 592 AND RowNo = 2 AND InvoiceId IS NULL", ("@i", AlignInvoice));
    await tx.CommitAsync();
}
async Task CheckReset()
{
    Check("      reset: no invoice left", "null", await NewInvoices());
    Check("      reset: 592 and 598 as before (end dates, statuses)", bookingsBefore, Str(await Scalar(bookingsSql)));
    Check("      reset: 598's schedule rows back", originalRows598, await RowCount(598));
}


// ---- the refusals -------------------------------------------------------------------------------------------------------------------
const string Note = " Invoice INV-REC-C592-20270401 is one invoice for bookings #592, #598: it must be paid in full before any of them can be transferred.";
const string SpaceMsg = "Booking has issued, unpaid invoices. All unpaid invoices must be collected before transfer.";
const string RequestMsg = "Transfer blocked: booking has issued, unpaid invoices.";
const string PreviewMsg = "issued, unpaid invoice(s). All unpaid invoices must be collected before transfer.";
var may1 = new DateTime(2027, 5, 1);
async Task<string> NoteOf(int bookingId) => Str(await Scalar("SELECT dbo.WN_CombinedInvoiceBlockNote(@b)", ("@b", bookingId)));

// Runs a procedure inside a transaction that is always rolled back (a refusal that did not fire could otherwise write a transfer).
// Gives the first error message, or the named column of the first row that has it, or "no error".
async Task<string> Call(string proc, (string, object?)[] ps, string? column = null, string? setupSql = null)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    var tx = c.BeginTransaction();
    try
    {
        if (setupSql != null)
        {
            await using var s = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + setupSql, c, tx);
            var id = await s.ExecuteScalarAsync();
            ps = ps.Select(p => p.Item2 is string v && v == "{setup}" ? (p.Item1, (object?)Convert.ToInt32(id)) : p).ToArray();
        }
        await using var cmd = new SqlCommand(proc, c, tx) { CommandType = CommandType.StoredProcedure };
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync();
        string? found = null;
        do
        {
            if (column == null) continue;
            int ord = -1;
            for (int i = 0; i < r.FieldCount; i++) if (string.Equals(r.GetName(i), column, StringComparison.OrdinalIgnoreCase)) ord = i;
            if (ord >= 0 && await r.ReadAsync()) found = r.IsDBNull(ord) ? "null" : r.GetValue(ord).ToString();
        } while (found == null && await r.NextResultAsync());
        while (await r.NextResultAsync()) { }
        return found ?? "no error";
    }
    catch (SqlException ex) { return ex.Errors[0].Message; }
    finally
    {
        try { tx.Rollback(); } catch (InvalidOperationException) { /* the procedure rolled back already */ } catch (SqlException) { }
    }
}
async Task<string> Preview(int b) => await Call("dbo.WN_Booking_TransferPreview",
    new (string, object?)[] { ("@BookingId", b), ("@NewSpaceId", 85), ("@EffectiveDate", may1), ("@TransferFee", 0m), ("@PerSeatPrice", null) }, "ErrorMessage");
async Task<string> SpaceTransfer(int b) => await Call("dbo.WN_Booking_TransferSpace",
    new (string, object?)[] { ("@OldBookingId", b), ("@NewSpaceId", 85), ("@EffectiveDate", may1), ("@TransferFee", 0m), ("@Notes", "CMB_62"), ("@UpdatedById", 2),
        ("@UserEmail", "cmb62@test.invalid"), ("@PerSeatPrice", null), ("@NewDeposit", null), ("@SettleRent", null), ("@SettleServiceCharge", null), ("@SettleTax", null),
        ("@CreditAmount", null), ("@NextBillingDate", null), ("@ScheduleJson", null), ("@TransferRequestId", null) });
async Task<string> RequestCreate(int b) => await Call("dbo.WN_TransferRequest_Create",
    new (string, object?)[] { ("@BookingId", b), ("@ToLocationId", 2), ("@RequestedCapacity", 1), ("@EffectiveDate", may1), ("@Notes", "CMB_62"), ("@TransferFee", 0m),
        ("@CreatedById", 2), ("@CreatedByEmail", "cmb62@test.invalid") });
string RequestRow(int b) => $@"INSERT INTO dbo.WN_TransferRequests (OldBookingId, FromLocationId, FromCompanyId, ToLocationId, ToCompanyId, RequestedCapacity, EffectiveDate,
        Notes, TransferFee, Status, CreatedById, CreatedByEmail, ExpiresAt, TargetSpaceId)
    VALUES ({b}, 1, 486, 2, 487, 1, '2027-05-01', N'CMB_62 test request (rolled back)', 0, N'pending', 2, N'cmb62@test.invalid', DATEADD(DAY, 7, SYSUTCDATETIME()), 226);
    SELECT CAST(SCOPE_IDENTITY() AS INT);";
async Task<string> RequestAccept(int b) => await Call("dbo.WN_TransferRequest_AcceptWithSpace",
    new (string, object?)[] { ("@RequestId", "{setup}"), ("@SpaceId", 226), ("@ActorId", 2), ("@ActorEmail", "cmb62@test.invalid") }, setupSql: RequestRow(b));
async Task<string> RequestFinalize(int b) => await Call("dbo.WN_TransferRequest_FinalizeInternal",
    new (string, object?)[] { ("@RequestId", "{setup}"), ("@MatchedCVId", null), ("@ActorId", 2), ("@ActorEmail", "cmb62@test.invalid") }, setupSql: RequestRow(b));
async Task<string> CustomerChange(int b, string mode) => await Call("dbo.WN_BookingCustomerChange_Run",
    new (string, object?)[] { ("@BookingId", b), ("@NewCustomerId", 4), ("@Mode", mode), ("@Reason", "CMB_62"), ("@ActorId", 2), ("@ActorEmail", "cmb62@test.invalid"),
        ("@PreviewOnly", true), ("@RequestId", null), ("@ExpectedEffectiveDate", null) }, "Error");
async Task<int> ApproveNew() => await Exec("UPDATE dbo.WN_Invoices SET ApprovalStatus = N'Approved' WHERE Id > @m", ("@m", maxBefore["WN_Invoices"]));

bool started = false;
try
{
    started = true;
    Check("CMB_61 is on the database", "1", Str(await Scalar("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_CombinedInvoiceBlockNote', N'FN') IS NOT NULL THEN 1 ELSE 0 END")));
    foreach (var p in new[] { "WN_BookingRoom_TransferPreview", "WN_BookingRoom_Transfer" })
        Check($"{p} adds the note (multi-room, not callable here)", 1, Convert.ToInt32(await Scalar("SELECT CASE WHEN OBJECT_DEFINITION(OBJECT_ID(@p)) LIKE N'%dbo.WN_CombinedInvoiceBlockNote(@BookingId)%' THEN 1 ELSE 0 END", ("@p", "dbo." + p))));
    await Reset(align: true);

    // N. No combined invoice: every refusal reads exactly as before.
    Console.WriteLine("---- N: switch off; 592's own April invoice approved, unpaid");
    var single = await new RecurringInvoicer(cfg, dec15, lf.CreateLogger<RecurringInvoicer>(), schedule, builder).CreateAsync(new RecurringInvoiceRequest(592));
    Check("N 592's April invoice on its own", "Created|INV-REC-592-20270401", $"{single.Status}|{single.InvoiceNumber}");
    Check("N approved", 1, await ApproveNew());
    Check("N note for 592: empty", "", await NoteOf(592));
    string pn = await Preview(592);
    Console.WriteLine($"      preview: {pn}");
    Check("N preview refuses, as before, with no note", "True|False", $"{pn.Contains(PreviewMsg)}|{pn.Contains("one invoice for bookings")}");
    Check("N space transfer: as before", SpaceMsg, await SpaceTransfer(592));
    Check("N customer's transfer request: as before", RequestMsg, await RequestCreate(592));
    Check("N accepting a request: as before", RequestMsg, await RequestAccept(592));
    Check("N finalising a request: as before", RequestMsg, await RequestFinalize(592));
    await Reset(align: true);
    await CheckReset();

    // C. The April combined invoice, approved and unpaid.
    Console.WriteLine("---- C: switch on; the April combined invoice of 592 and 598 approved, unpaid");
    await Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = N'true' WHERE SettingKey = N'CombineInvoices'");
    var cb = await builder.TryBillAsync(592, dec15.Today, CombinedBillMode.NextMonth, null);
    Check("C the April combined invoice", "Billed|INV-REC-C592-20270401|592,598", $"{cb.Outcome}|{cb.InvoiceNumber}|{string.Join(",", cb.BookingIds)}");
    Check("C approved", 1, await ApproveNew());
    Check("C note for 598", Note, await NoteOf(598));
    Check("C note for 592 (the invoice's first booking)", Note, await NoteOf(592));
    string pc = await Preview(598);
    Console.WriteLine($"      preview: {pc}");
    Check("C preview names the combined invoice", true, pc.Contains(PreviewMsg + Note));
    Check("C space transfer names it", SpaceMsg + Note, await SpaceTransfer(598));
    Check("C customer's transfer request names it", RequestMsg + Note, await RequestCreate(598));
    Check("C accepting a request names it", RequestMsg + Note, await RequestAccept(598));
    Check("C finalising a request names it", RequestMsg + Note, await RequestFinalize(598));
    Check("C customer change (edit) is refused, naming the invoice", "This booking is on combined invoice INV-REC-C592-20270401 with the customer's other bookings, so its customer cannot be changed.",
        await CustomerChange(598, "Edit"));
    Check("C customer change (hand over) is refused, naming the invoice", "This booking is on combined invoice INV-REC-C592-20270401, which is not fully paid. Collect it before handing the booking over.",
        await CustomerChange(598, "NewCustomer"));

    // P. Paid in full: no note, and no unpaid refusal for it.
    Console.WriteLine("---- P: the combined invoice paid in full");
    await Exec("UPDATE dbo.WN_Invoices SET PaidTotal = GrandTotal WHERE Id = @i", ("@i", cb.InvoiceId!.Value));
    Check("P note for 598: empty", "", await NoteOf(598));
    string pp = await Preview(598);
    Console.WriteLine($"      preview: {pp}");
    Check("P preview does not name it", false, pp.Contains("one invoice for bookings"));
    await Reset(align: true);
    await CheckReset();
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
    if (started) await Step("invoices, ends, schedule rows and bookings", () => Reset(align: false));
    await Step("customer option", () => Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 0 WHERE Code = N'WN00003'"));
    await Step("switch", () => Exec("UPDATE dbo.WN_BillingSettings SET SettingValue = @v WHERE SettingKey = N'CombineInvoices'", ("@v", switchBefore)));
}

Console.WriteLine("After the clean-up:");
Check("restore: switch", switchBefore, Str(await Scalar("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'")));
Check("restore: keep separate", keepBefore, Str(await Scalar("SELECT CAST(KeepInvoicesSeparate AS INT) FROM dbo.WN_Customers WHERE Code = N'WN00003'")));
Check("restore: schedule rows of 592 and 598", scheduleBefore, Str(await Scalar(scheduleSql)));
Check("restore: bookings 592, 598", bookingsBefore, Str(await Scalar(bookingsSql)));
Check("restore: their security deposit records", depositsBefore, Str(await Scalar(depositsSql)));
foreach (var t in tables)
    Check($"restore: no new row left in {t}", 0, Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM dbo.{t} WHERE Id > @m", ("@m", maxBefore[t]))));
Console.WriteLine($"Audit rows written meanwhile (kept): {await Scalar("SELECT STRING_AGG(CONCAT(EntityName, ' ', Operation, ' x', n), ', ') FROM (SELECT EntityName, Operation, COUNT(*) n FROM dbo.WN_AuditLog WHERE AuditId > @m GROUP BY EntityName, Operation) x", ("@m", auditBefore))}");
Console.WriteLine($"{(fail == 0 ? "ALL PASS" : "FAILURES")} {pass}/{pass + fail}");
return fail == 0 ? 0 : 1;

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}

