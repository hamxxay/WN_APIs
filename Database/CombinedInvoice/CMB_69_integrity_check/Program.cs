using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

// Phase 4.7 check on SAC400: the combined-invoice checks 16 - 19 in Database/Diagnostics_Invoice_Integrity.txt.
// The "16-19 summary" query is read from that file as it stands and run on one connection inside one transaction that is always rolled back.
// Invoice 599 (booking 598, March 2027, PKR 875,000; voucher 457: Cr 609 825,000, Cr 1978 50,000) is made a combined invoice for 598 and 592
// with shares that match it (598: rent 560,000 + service 40,000; 592: rent 265,000 + service 10,000; rent account 609, service account 1978).
// Then all four checks must find nothing; each case breaks one thing (inside a save point) and only its own check may count it.
// Nothing is committed: the end compares the share table, invoice 599 and voucher 457 with how they were before.
// Usage: dotnet run -- <path to appsettings.Development.json> <path to Diagnostics_Invoice_Integrity.txt>
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: this test runs on SAC400 only.");
    return 2;
}

// ---- the summary block, cut from the file ------------------------------------------------------------------------------------------
var lines = File.ReadAllLines(args[1]);
int from = Array.FindIndex(lines, l => l.StartsWith("-- 16-19 summary"));
int to = from < 0 ? -1 : Array.FindIndex(lines, from, l => l.TrimEnd().EndsWith("<> 0;"));
if (from < 0 || to < 0) { Console.WriteLine("FAIL  the 16-19 summary block was not found in the file"); return 1; }
string summary = string.Join("\n", lines[from..(to + 1)]);
Console.WriteLine($"Summary block: lines {from + 1} - {to + 1} of the file");

int pass = 0, fail = 0;
void Check(string what, object? expected, object? actual)
{
    bool ok = Equals(expected?.ToString(), actual?.ToString());
    if (ok) pass++; else fail++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}: expected [{expected ?? "null"}], got [{actual ?? "null"}]");
}

await using var c = new SqlConnection(cs);
await c.OpenAsync();
SqlTransaction tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.ReadCommitted);
async Task<object?> Scalar(string sql)
{
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
    var r = await cmd.ExecuteScalarAsync();
    return r is DBNull ? null : r;
}
async Task Exec(string sql)
{
    await using var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; " + sql, c, tx);
    await cmd.ExecuteNonQueryAsync();
}
async Task<string> Counts()
{
    await using var cmd = new SqlCommand(summary, c, tx);
    await using var r = await cmd.ExecuteReaderAsync();
    var n = new List<string>();
    while (await r.ReadAsync()) n.Add($"{r.GetString(0)[..2]}={r.GetInt32(1)}");
    return string.Join(" ", n);
}
async Task Case(string name, string breakSql, string expected)
{
    await Exec("SAVE TRANSACTION brk;");
    await Exec(breakSql);
    Check(name, expected, await Counts());
    await Exec("ROLLBACK TRANSACTION brk;");
}
string stateSql = "SELECT CONCAT((SELECT COUNT(*) FROM dbo.WN_InvoiceBookings), '|', (SELECT CHECKSUM(*) FROM dbo.WN_Invoices WHERE Id = 599), '|', " +
                  "(SELECT COUNT(*) FROM dbo.Ledgers WHERE VoucherId = 457), '|', (SELECT SUM(Credit) FROM dbo.Ledgers WHERE VoucherId = 457))";
string before = (string)(await Scalar(stateSql))!;
Console.WriteLine($"Before: {before}");
try
{
    Check("no combined invoice on SAC400: nothing found", "16=0 17=0 18=0 19=0", await Counts());

    await Exec(@"INSERT dbo.WN_InvoiceBookings (InvoiceId, BookingId, SortOrder, PeriodStart, PeriodEnd, Rent, Discount, OfferDiscount, ServiceCharge,
                     RoomRentExclTax, Tax, TransferCredit, Total, RentAccountId, ServicesIncomeId, SalesTaxId, CreatedOn)
                 VALUES (599, 598, 1, '2027-03-01', '2027-03-31', 560000, 0, 0, 40000, 560000, 0, 0, 600000, 609, 1978, NULL, SYSDATETIME()),
                        (599, 592, 2, '2027-03-01', '2027-03-31', 265000, 0, 0, 10000, 265000, 0, 0, 275000, 609, 1978, NULL, SYSDATETIME());");
    Check("the view gives 599 one combined row per booking", "592:1,598:1",
          await Scalar("SELECT STRING_AGG(CONCAT(BookingId, ':', CAST(IsCombined AS INT)), ',') WITHIN GROUP (ORDER BY BookingId) FROM dbo.WN_vw_InvoiceBookings WHERE Id = 599"));
    Check("599 combined, shares match header and voucher: nothing found", "16=0 17=0 18=0 19=0", await Counts());

    await Case("16: a share's total 1 rupee off the header",
               "UPDATE dbo.WN_InvoiceBookings SET Total = Total + 1 WHERE InvoiceId = 599 AND BookingId = 592;", "16=1 17=0 18=0 19=0");
    await Case("16: rent moved between head and shares' sum (header room rent changed)",
               "UPDATE dbo.WN_Invoices SET RoomRentExclTax = RoomRentExclTax - 0.01 WHERE Id = 599;", "16=1 17=0 18=0 19=0");
    await Case("16: under a paisa is not a difference",
               "UPDATE dbo.WN_InvoiceBookings SET Total = Total + 0.004 WHERE InvoiceId = 599 AND BookingId = 592;", "16=0 17=0 18=0 19=0");
    await Case("17: a share's service on the wrong account",
               "UPDATE dbo.WN_InvoiceBookings SET ServicesIncomeId = 609 WHERE InvoiceId = 599 AND BookingId = 592;", "16=0 17=1 18=0 19=0");
    await Case("17: rent split between shares differently (same totals) is fine",
               "UPDATE dbo.WN_InvoiceBookings SET RoomRentExclTax = RoomRentExclTax + CASE BookingId WHEN 598 THEN -5000 ELSE 5000 END, " +
               "Rent = Rent + CASE BookingId WHEN 598 THEN -5000 ELSE 5000 END, Total = Total + CASE BookingId WHEN 598 THEN -5000 ELSE 5000 END WHERE InvoiceId = 599;",
               "16=0 17=0 18=0 19=0");
    await Case("17: a voucher credit changed",
               "UPDATE dbo.Ledgers SET Credit = Credit - 100 WHERE VoucherId = 457 AND AccountId = 1978;", "16=0 17=1 18=0 19=0");
    await Case("18: 598's months on 599 overlap invoice 598 (both invoices counted)",
               "UPDATE dbo.WN_InvoiceBookings SET PeriodStart = '2027-02-01' WHERE InvoiceId = 599 AND BookingId = 598;", "16=0 17=0 18=2 19=0");
    await Case("18: 592's own months do not touch 598's invoices",
               "UPDATE dbo.WN_InvoiceBookings SET PeriodStart = '2027-02-01' WHERE InvoiceId = 599 AND BookingId = 592;", "16=0 17=0 18=0 19=0");
    await Case("19: a combined invoice with a deposit",
               "UPDATE dbo.WN_Invoices SET SecurityDepositAmount = 1000 WHERE Id = 599;", "16=0 17=0 18=0 19=1");
    await Case("a deleted (status 5) combined invoice is left out, even broken",
               "UPDATE dbo.WN_InvoiceBookings SET Total = Total + 1, ServicesIncomeId = 609, PeriodStart = '2027-02-01' WHERE InvoiceId = 599; " +
               "UPDATE dbo.WN_Invoices SET StatusId = 5, SecurityDepositAmount = 1000 WHERE Id = 599;", "16=0 17=0 18=0 19=0");
    await Case("a cancelled (86) combined invoice: 16, 17, 19 still look, 18 does not",
               "UPDATE dbo.WN_InvoiceBookings SET Total = Total + 1, ServicesIncomeId = 609, PeriodStart = '2027-02-01' WHERE InvoiceId = 599 AND BookingId = 598; " +
               "UPDATE dbo.WN_Invoices SET StatusId = 86, SecurityDepositAmount = 1000 WHERE Id = 599;", "16=1 17=1 18=0 19=1");
}
catch (Exception ex)
{
    fail++;
    Console.WriteLine($"FAIL  unexpected error: {ex.Message}");
}
finally
{
    await tx.RollbackAsync();
}
tx = null!;
await using (var cmd = new SqlCommand(stateSql, c))
{
    string after = (string)(await cmd.ExecuteScalarAsync())!;
    Check("after the rollback: share table, invoice 599 and voucher 457 as before", before, after);
}
Console.WriteLine(fail == 0 ? $"ALL PASS {pass}/{pass}" : $"FAILED {fail} of {pass + fail}");
return fail == 0 ? 0 : 1;
