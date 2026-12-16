using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Infrastructure.ExternalServices.Pdf;

// CMB_52, first part: the PDFs of ordinary invoices made by the code BEFORE step 3.2 (built against an export of commit c66a379).
// CMB_52 then makes the same PDFs with the current code and compares their text. Reads only: the one thing a first render can
// write (the content version stamped on an invoice) is put back as it was.
// Usage: dotnet run -p:OldTree=<export folder> -- <path to appsettings.Development.json> <output folder> <invoice id> [<invoice id> ...]
var json = JsonDocument.Parse(File.ReadAllText(args[0]));
string cs = json.RootElement.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString()!;
if (!string.Equals(new SqlConnectionStringBuilder(cs).InitialCatalog, "SAC400", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("Refusing to run: SAC400 only.");
    return 2;
}
var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = cs }).Build();
string outDir = args[1];
Directory.CreateDirectory(outDir);
foreach (var id in args.Skip(2).Select(int.Parse))
{
    object? stamp;
    await using (var c = new SqlConnection(cs))
    {
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT InvoiceContentVersionId FROM dbo.WN_Invoices WHERE Id = @i", c);
        cmd.Parameters.AddWithValue("@i", id);
        stamp = await cmd.ExecuteScalarAsync();
    }
    try
    {
        var dto = await PdfRender.ControllerDtoAsync(cs, cfg, id) ?? throw new InvalidOperationException($"no PDF data for {id}");
        File.WriteAllBytes(Path.Combine(outDir, $"old_{id}.pdf"), StatementInvoicePdfGenerator.GeneratePdf(dto));
        var eye = await PdfRender.ControllerDtoAsync(cs, cfg, id) ?? throw new InvalidOperationException($"no PDF data for {id}");
        File.WriteAllBytes(Path.Combine(outDir, $"eye_old_{id}.pdf"), StatementInvoicePdfGenerator.GeneratePdf(PdfRender.Masked(eye)));
        Console.WriteLine($"old code: invoice {id}, {dto.LineItems.Count} lines, total {dto.CurrentInvoiceTotal:0.00}");
    }
    finally
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("UPDATE dbo.WN_Invoices SET InvoiceContentVersionId = @v WHERE Id = @i AND ISNULL(InvoiceContentVersionId, -1) <> ISNULL(@v, -1)", c);
        cmd.Parameters.AddWithValue("@i", id);
        cmd.Parameters.AddWithValue("@v", stamp ?? DBNull.Value);
        if (await cmd.ExecuteNonQueryAsync() > 0) Console.WriteLine($"      invoice {id}: content stamp put back");
    }
}
return 0;
