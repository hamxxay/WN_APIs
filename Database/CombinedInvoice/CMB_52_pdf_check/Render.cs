using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkNest.API.Controllers;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.InvoiceContent;
using WorkNest.Infrastructure.ExternalServices.OneBill;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.Repositories;

// Shared by CMB_52 (built against the current code) and render_old (built against the code before step 3.2), so both make the PDF
// the same way: the real PDF builders, called as the API calls them. Only what the PDF path touches is real; the rest is null.
public static class PdfRender
{
    /// <summary>InvoiceController.BuildStatementInvoicePdfDtoAsync: the download, e-mail and approval path.</summary>
    public static async Task<StatementInvoicePdfDto?> ControllerDtoAsync(string cs, IConfiguration cfg, int invoiceId)
    {
        var ctl = new InvoiceController(null!, null!, new DbRepository(cfg), null!, cfg, null!, new FixedClock(new DateTime(2026, 12, 15)),
            new OneBillService(null!, cfg, NullLogger<OneBillService>.Instance), new InvoiceContentResolver(new InvoiceContentRepository(cfg)));
        var services = new ServiceCollection();
        services.AddLogging();
        ctl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() } };
        var m = typeof(InvoiceController).GetMethod("BuildStatementInvoicePdfDtoAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BuildStatementInvoicePdfDtoAsync not found");
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        return await (Task<StatementInvoicePdfDto?>)m.Invoke(ctl, new object[] { invoiceId, conn })!;
    }

    /// <summary>InvoiceDeliveryRetryService.BuildPdfDtoAsync: the e-mail retry path. The service is made without its constructor
    /// (it is a hosted service); only its logger is set, the one thing the PDF builder uses.</summary>
    public static async Task<StatementInvoicePdfDto?> RetryDtoAsync(string cs, IConfiguration cfg, int invoiceId)
    {
        var svc = (InvoiceDeliveryRetryService)RuntimeHelpers.GetUninitializedObject(typeof(InvoiceDeliveryRetryService));
        typeof(InvoiceDeliveryRetryService).GetField("_logger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(svc, NullLogger<InvoiceDeliveryRetryService>.Instance);
        var m = typeof(InvoiceDeliveryRetryService).GetMethod("BuildPdfDtoAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("BuildPdfDtoAsync not found");
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var resolver = new InvoiceContentResolver(new InvoiceContentRepository(cfg));
        return await (Task<StatementInvoicePdfDto?>)m.Invoke(svc, new object?[] { invoiceId, conn, resolver })!;
    }

    /// <summary>A copy to look at: the customer's name, address and tax number are replaced, and the sales-tax pages (which name the
    /// customer too) are left out. Everything else, the table and the totals, is as rendered.</summary>
    public static StatementInvoicePdfDto Masked(StatementInvoicePdfDto d)
    {
        d.AccountName = "Customer (hidden)";
        d.AttnName = "(hidden)";
        d.BillingAddress = "(hidden)";
        d.SntnNtnNic = "(hidden)";
        d.SalesTaxInvoice = null;
        return d;
    }

    /// <summary>The PDF's text, laid out as on the page (pdftotext -layout). Never printed: it names the customer.</summary>
    public static string Text(string pdfPath, string pdftotext = "pdftotext")
    {
        var psi = new ProcessStartInfo(pdftotext) { RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("-layout");
        psi.ArgumentList.Add(pdfPath);
        psi.ArgumentList.Add("-");
        using var p = Process.Start(psi)!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"pdftotext failed ({p.ExitCode})");
        return text.Replace("\r\n", "\n");
    }
}

sealed class FixedClock(DateTime today) : IBusinessClock
{
    public DateTime Today => today.Date;
    public DateTime Now => today.Date.AddHours(9);
    public TimeZoneInfo TimeZone => TimeZoneInfo.Utc;
    public DateTime FromUtc(DateTime utc) => utc;
}
