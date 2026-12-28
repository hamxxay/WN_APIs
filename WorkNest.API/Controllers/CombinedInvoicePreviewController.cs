using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Common.Responses;
using WorkNest.Infrastructure.ExternalServices.Pdf;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Combined invoices preview, super admin only: which customers get one invoice for their bookings in a month, and why the others do not.
    /// Reads only. It uses the same rules as billing and each booking's page, taking the system switch as on, so it can be checked before
    /// the switch is turned on.
    /// </summary>
    [ApiController]
    [Route("api/admin/combined-invoices")]
    [Authorize(Roles = ServiceSwitchController.SuperAdminRoles)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class CombinedInvoicePreviewController : ControllerBase
    {
        /// <summary>How far ahead a month can be asked for.</summary>
        public const int MaxMonthsAhead = 12;

        private readonly ICombinedInvoicePreviewer _previewer;
        private readonly IBusinessClock _clock;

        public CombinedInvoicePreviewController(ICombinedInvoicePreviewer previewer, IBusinessClock clock)
        {
            _previewer = previewer;
            _clock = clock;
        }

        /// <summary>
        /// GET preview?month=2027-01 (default: next month). Customers with two or more running bookings at one location, those combined in
        /// the month first, with each booking's status (combined, later, separate) and the reason.
        /// </summary>
        [HttpGet("preview")]
        public async Task<IActionResult> Preview([FromQuery] string? month, CancellationToken ct = default)
        {
            var today = _clock.Today.Date;
            var thisMonth = new DateTime(today.Year, today.Month, 1);
            var (m, error) = ParseMonth(month, thisMonth);
            if (m == null) return BadRequest(ApiResponse.Fail(error!));

            var p = await _previewer.PreviewAsync(m.Value, ct);
            static string Ym(DateTime? d) => d?.ToString("yyyy-MM", CultureInfo.InvariantCulture) ?? "";
            var customers = p.Customers.Select(c => new
            {
                customerCode = c.CustomerCode,
                customerName = c.CustomerName,
                company = c.CustomerCompany,
                locationId = c.LocationId,
                locationName = c.LocationName,
                keepsSeparate = c.KeepsSeparate,
                status = c.Status,
                combinedFrom = c.CombinedFrom == null ? null : Ym(c.CombinedFrom),
                invoices = c.Invoices,
                bookings = c.Bookings.Select(b => new
                {
                    bookingId = b.BookingId,
                    spaceName = b.SpaceName,
                    nextMonth = b.NextMonth == null ? null : Ym(b.NextMonth),
                    status = b.Status,
                    combinedWith = b.CombinedWith,
                    combinedFrom = b.CombinedFrom == null ? null : Ym(b.CombinedFrom),
                    reason = b.Reason
                }).ToList()
            }).ToList();

            return Ok(ApiResponse.Ok(new
            {
                month = Ym(p.Month),
                monthName = CombinedInvoiceRules.MonthName(p.Month),
                today = p.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                switchOn = p.SwitchOn,
                setUp = p.SetUp,
                counts = new
                {
                    customers = customers.Count,
                    combined = customers.Count(c => c.status == PreviewStatus.Combined),
                    later = customers.Count(c => c.status == PreviewStatus.Later),
                    separate = customers.Count(c => c.status == PreviewStatus.Separate),
                    combinedInvoices = p.Customers.Sum(c => c.Invoices.Count),
                    combinedBookings = p.Customers.Sum(c => c.Invoices.Sum(i => i.Count))
                },
                customers
            }));
        }

        /// <summary>
        /// GET preview/{customerCode}/pdf?locationId=4&amp;month=2027-02: a draft PDF of the customer's combined invoice for the month
        /// (default: the month the page shows the combining from). Reads only.
        /// </summary>
        [HttpGet("preview/{customerCode}/pdf")]
        public async Task<IActionResult> DraftPdf(string customerCode, [FromQuery] int? locationId, [FromQuery] string? month,
            [FromServices] ICombinedInvoiceDraft draft, CancellationToken ct = default)
        {
            var today = _clock.Today.Date;
            DateTime? wanted = null;
            if (!string.IsNullOrWhiteSpace(month))
            {
                var (m, error) = ParseMonth(month, new DateTime(today.Year, today.Month, 1));
                if (m == null) return BadRequest(ApiResponse.Fail(error!));
                wanted = m;
            }
            var result = await draft.BuildAsync(customerCode, locationId, wanted, ct);
            if (result.Invoices.Count == 0) return NotFound(ApiResponse.Fail(result.Error ?? "There is no combined invoice to preview."));
            var pages = result.Invoices.Select(StatementInvoicePdfGenerator.GeneratePdf).ToList();
            var pdf = pages.Count == 1 ? pages[0] : new PdfMergeService().MergePdfs(pages);
            return File(pdf, "application/pdf", $"Combined-invoice-preview-{customerCode}-{result.Month:yyyy-MM}.pdf");
        }

        /// <summary>"yyyy-MM" from this month to <see cref="MaxMonthsAhead"/> ahead; empty means next month.</summary>
        public static (DateTime? Month, string? Error) ParseMonth(string? value, DateTime thisMonth)
        {
            if (string.IsNullOrWhiteSpace(value)) return (thisMonth.AddMonths(1), null);
            if (!DateTime.TryParseExact(value.Trim(), "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m))
                return (null, "Send the month as yyyy-MM, for example 2027-01.");
            if (m < thisMonth || m > thisMonth.AddMonths(MaxMonthsAhead))
                return (null, $"Choose a month from {CombinedInvoiceRules.MonthName(thisMonth)} to {CombinedInvoiceRules.MonthName(thisMonth.AddMonths(MaxMonthsAhead))}.");
            return (m, null);
        }
    }
}
