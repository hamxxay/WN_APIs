using System.Globalization;
using WorkNest.Application.Interfaces;
using WorkNest.Application.InvoiceContent;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Application.Services.CombinedInvoices;
using WorkNest.Infrastructure.ExternalServices.Pdf;

namespace WorkNest.API.Services
{
    /// <summary>The draft PDFs' data, one per combined invoice the customer will have in the month; when none, why.</summary>
    public sealed record CombinedInvoiceDraftResult(DateTime Month, IReadOnlyList<StatementInvoicePdfDto> Invoices, string? Error = null);

    public interface ICombinedInvoiceDraft
    {
        Task<CombinedInvoiceDraftResult> BuildAsync(string customerCode, int? locationId, DateTime? month, CancellationToken ct = default);
    }

    /// <summary>
    /// What a customer's combined invoice for a month will look like. Reads only: nothing is inserted, numbered, posted or sent.
    /// The amounts are built as <see cref="CombinedInvoiceBuilder"/> builds them (same schedule figures, shares, one-time discount and
    /// withholding-tax gross-up, same exclusions). Left out: the invoice number and dates, the 1Bill number, and the sales tax invoice pages.
    /// </summary>
    public sealed class CombinedInvoiceDraft : ICombinedInvoiceDraft
    {
        public const string Label = "PREVIEW - not issued";

        private readonly ICombinedInvoicePreviewer _previewer;
        private readonly IBookingScheduleService _schedule;
        private readonly ICombinedInvoiceDraftReader _reader;
        private readonly IInvoiceContentRepository _content;
        private readonly IBusinessClock _clock;

        public CombinedInvoiceDraft(ICombinedInvoicePreviewer previewer, IBookingScheduleService schedule, ICombinedInvoiceDraftReader reader,
            IInvoiceContentRepository content, IBusinessClock clock)
        {
            _previewer = previewer;
            _schedule = schedule;
            _reader = reader;
            _content = content;
            _clock = clock;
        }

        private static string MonthName(DateTime d) => CombinedInvoiceRules.MonthName(d);
        private static decimal Round2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

        public async Task<CombinedInvoiceDraftResult> BuildAsync(string customerCode, int? locationId, DateTime? month, CancellationToken ct = default)
        {
            var today = _clock.Today.Date;
            var m = month is { } x ? new DateTime(x.Year, x.Month, 1) : new DateTime(today.Year, today.Month, 1).AddMonths(1);
            var customer = Find(await _previewer.PreviewAsync(m, ct), customerCode, locationId);
            // No month asked for and the combining starts later: that month.
            if (month == null && customer is { Status: PreviewStatus.Later, CombinedFrom: { } from })
            {
                m = from;
                customer = Find(await _previewer.PreviewAsync(m, ct), customerCode, locationId);
            }
            if (customer == null) return Fail(m, "This customer does not have two or more running bookings at this location.");
            if (customer.Invoices.Count == 0) return Fail(m, $"No bookings of this customer are combined in {MonthName(m)}.");

            var invoices = new List<StatementInvoicePdfDto>();
            var problems = new List<string>();
            foreach (var group in customer.Invoices)
            {
                var (dto, why) = await BuildOneAsync(customer, group, m, ct);
                if (dto != null) invoices.Add(dto); else problems.Add(why!);
            }
            return new CombinedInvoiceDraftResult(m, invoices, invoices.Count == 0 ? string.Join(" ", problems) : null);
        }

        private static CombinedInvoiceDraftResult Fail(DateTime m, string why) => new(m, Array.Empty<StatementInvoicePdfDto>(), why);

        private static PreviewCustomer? Find(CombinedInvoicePreviewResult p, string code, int? locationId) =>
            p.Customers.FirstOrDefault(c => string.Equals(c.CustomerCode, code?.Trim(), StringComparison.OrdinalIgnoreCase)
                && (locationId == null || c.LocationId == locationId));

        private async Task<(StatementInvoicePdfDto? Dto, string? Why)> BuildOneAsync(PreviewCustomer customer, IReadOnlyList<int> group, DateTime m,
            CancellationToken ct)
        {
            var leftOut = new List<string>();
            var picked = new List<(int Id, ScheduleInvoiceSource Src, IReadOnlyList<DraftOneTimeDiscount> Discounts)>();
            foreach (int id in group.OrderBy(i => i))
            {
                ScheduleInvoiceSource? src;
                try { src = await _schedule.GetMonthSourceAsync(id, m, ct); }
                catch (BookingScheduleRuleException e) { leftOut.Add($"Booking #{id}: {e.Message}"); continue; }
                if (src == null) { leftOut.Add($"Booking #{id} has no unbilled rent for {MonthName(m)}."); continue; }
                var f = src.Figures;
                if (f.Deposit != 0m) { leftOut.Add($"Booking #{id}'s month carries a security deposit, so it is billed on its own."); continue; }
                if (await _reader.IsPeriodInvoicedAsync(id, f.PeriodStart, f.PeriodEnd, ct)) { leftOut.Add($"Booking #{id} already has an invoice for {MonthName(m)}."); continue; }
                var discounts = await _reader.GetOneTimeDiscountsAsync(id, f.PeriodStart, f.PeriodEnd, ct);
                if (discounts.Count > 1) { leftOut.Add($"Booking #{id} has {discounts.Count} one-time discounts waiting, so it is billed on its own."); continue; }
                if (picked.Count > 0 && src.Booking.TaxPercent != picked[0].Src.Booking.TaxPercent)
                {
                    leftOut.Add($"Booking #{id} charges sales tax at {src.Booking.TaxPercent:0.##}%, not {picked[0].Src.Booking.TaxPercent:0.##}%.");
                    continue;
                }
                picked.Add((id, src, discounts));
            }
            if (picked.Count < 2) return (null, $"Fewer than two bookings can go on one invoice for {MonthName(m)}. " + string.Join(" ", leftOut));

            var ids = picked.Select(p => p.Id).ToList();
            var dto = await _reader.GetHeaderAsync(ids, ct);
            if (dto == null) return (null, "None of these bookings has an earlier invoice to take the customer's details from.");

            var shares = new List<CombinedShare>();
            var lines = new List<StatementInvoiceLineItemDto>();
            var discountLines = new List<(int BookingId, DraftOneTimeDiscount Discount, decimal Amount)>();
            foreach (var (p, i) in picked.Select((p, i) => (p, i)))
            {
                var share = CombinedInvoiceShares.FromFigures(p.Id, i + 1, p.Src.Figures);
                if (p.Discounts.Count == 1)
                {
                    decimal amount = OneTimeDiscountAmount(p.Discounts[0], share);
                    if (amount > 0m)
                    {
                        share = CombinedInvoiceShares.ApplyOneTimeDiscount(share, amount);
                        discountLines.Add((p.Id, p.Discounts[0], amount));
                    }
                }
                shares.Add(share);
            }

            var sum = CombinedInvoiceShares.Sum(shares);
            var wht = await _reader.GetWhtRateAsync(ids[0], ct);
            bool isWht = wht is > 0m and < 100m;
            decimal divisor = isWht ? 1m - wht!.Value / 100m : 1m;
            decimal Gross(decimal v) => isWht ? Round2(v / divisor) : v;   // as WN_InsertInvoiceLine grosses up a rent line
            decimal total = sum.GrandTotal;
            if (isWht)
            {
                total = Round2((sum.RoomRentExclTax + sum.ServiceCharge) / divisor) + sum.Tax;
                shares = CombinedInvoiceShares.GrossUpForWithholdingTax(shares, wht!.Value, total).ToList();
            }

            foreach (var p in picked)
                foreach (var line in RentScheduleInvoiceShape.JobLines(p.Src, p.Src.Booking.SpaceName))
                {
                    decimal unit = line.ChargeTypeId == 1 ? Gross(line.UnitPrice) : line.UnitPrice;
                    decimal off = line.ChargeTypeId == 1 ? Gross(line.DiscountAmount) : line.DiscountAmount;
                    lines.Add(Line(p.Id, line.Description, line.Quantity, unit, line.Quantity * unit - off, p.Src.Figures));
                }
            foreach (var (bookingId, d, amount) in discountLines)
                lines.Add(Line(bookingId, OneTimeDiscountText(d), 1m, -Gross(amount), -Gross(amount), picked.First(p => p.Id == bookingId).Src.Figures));

            DateTime start = shares.Min(s => s.PeriodStart), end = shares.Max(s => s.PeriodEnd);
            dto.DraftLabel = Label;
            dto.DraftNotes = leftOut.Select(t => "Not on this invoice: " + t).ToList();
            dto.InvoiceNumber = "Draft";
            dto.InvoiceTypeId = isWht ? 6 : 2;
            dto.IsWhtInvoice = isWht;
            dto.BillingPeriodStart = start;
            dto.BillingPeriodEnd = end;
            dto.SubTotal = sum.Rent;
            dto.DiscountTotal = sum.Discount;
            dto.TaxTotal = sum.Tax;
            dto.CurrentInvoiceTotal = total;
            dto.SecurityDepositAmount = 0m;
            dto.AppliedTaxPercentage = sum.Tax > 0m ? picked[0].Src.Booking.TaxPercent : 0m;
            dto.AppliedChargePercentage = sum.Tax > 0m ? dto.AppliedChargePercentage : 0m;
            dto.SupportChargeAmount = sum.Tax > 0m ? sum.ServiceCharge : 0m;
            dto.LineItems = lines;
            var names = customer.Bookings.ToDictionary(b => b.BookingId, b => b.SpaceName ?? "");
            dto.Sections = picked.Select((p, i) => new StatementInvoiceSectionDto
            {
                BookingId = p.Id, SpaceName = names.GetValueOrDefault(p.Id, ""), PeriodStart = shares[i].PeriodStart, PeriodEnd = shares[i].PeriodEnd,
                OfferDiscountAmount = shares[i].OfferDiscount, OfferName = shares[i].OfferDiscount > 0m ? p.Src.Booking.Offer?.OfferName : null
            }).ToList();
            await AddContentAsync(dto, ct);
            return (dto, null);
        }

        private static StatementInvoiceLineItemDto Line(int bookingId, string description, decimal qty, decimal unit, decimal amount, ScheduleInvoiceFigures f) =>
            new() { BookingId = bookingId, Description = description, Quantity = qty, UnitPrice = unit, PriceExclVat = amount, FromDate = f.PeriodStart, ToDate = f.PeriodEnd };

        /// <summary>As dbo.WN_CombinedInvoice_ClaimOneTimeDiscount (CMB_67) works the amount out, without claiming it.</summary>
        public static decimal OneTimeDiscountAmount(DraftOneTimeDiscount d, CombinedShare share)
        {
            if (share.RoomRentExclTax <= 0m) return 0m;
            bool percent = d.DiscountType == "Percentage";
            decimal basis;
            if (d.AppliesTo == "Invoice") basis = Round2(share.RoomRentExclTax + share.Discount);
            else
            {
                var target = d.TargetMonth!.Value.Date;
                var targetEnd = new DateTime(target.Year, target.Month, DateTime.DaysInMonth(target.Year, target.Month));
                decimal part = 1m;
                if (d.BookingStartOn is { } s && s.Year == target.Year && s.Month == target.Month && s.Day > 1)
                    part = (30 - Math.Min(s.Day, 30)) / 30m;
                else if (!(share.PeriodStart <= target && share.PeriodEnd >= targetEnd))
                {
                    var from = share.PeriodStart > target ? share.PeriodStart : target;
                    var to = share.PeriodEnd < targetEnd ? share.PeriodEnd : targetEnd;
                    if (to >= from) part = ((to - from).Days + 1) / 30m;
                }
                basis = Round2(d.BookingMonthlyRent * Math.Round(part, 6));
            }
            decimal amount = percent ? Round2(basis * (d.DiscountValue / 100m)) : Round2(d.DiscountValue);
            return Math.Max(0m, Math.Min(amount, Round2(share.RoomRentExclTax)));
        }

        private static string OneTimeDiscountText(DraftOneTimeDiscount d)
        {
            var inv = CultureInfo.InvariantCulture;
            string value = d.DiscountType == "Percentage" ? d.DiscountValue.ToString("0.00", inv) + "%" : "PKR " + d.DiscountValue.ToString("N0", inv);
            string scope = d.AppliesTo == "Month" && d.TargetMonth is { } t ? " - " + t.ToString("MMM yyyy", inv) : " - Single Invoice";
            return $"One-Time Discount ({value}{scope}): {d.Reason}";
        }

        /// <summary>The location's published invoice wording and address. Not the invoice resolver: that stamps the version on an invoice.</summary>
        private async Task AddContentAsync(StatementInvoicePdfDto dto, CancellationToken ct)
        {
            int location = dto.LocationId is > 0 ? dto.LocationId.Value : InvoiceContentDefaults.FallbackLocationId;
            try
            {
                var row = await _content.GetPublishedAsync(location, ct)
                    ?? await _content.GetPublishedAsync(InvoiceContentDefaults.FallbackLocationId, ct);
                dto.Content = row != null ? InvoiceContentFields.FromJson(row.ContentJson) : InvoiceContentResolver.BuiltIn(dto.LocationId).Fields;
                var oneBill = await _content.GetOneBillSwitchAsync(location, ct);
                if (oneBill.Available && !oneBill.Enabled) dto.Content = dto.Content.WithOneBillSwitch(false);
            }
            catch (InvoiceContentMissingException) { dto.Content = null; }   // built-in wording
            dto.VendorAddress = InvoiceVendorAddress.Choose(await InvoiceVendorAddress.LookupAsync(_content, dto.LocationId, ct), dto.VendorAddress);
        }
    }
}
