using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Admin lists with the LST_01 filters. Business dates come from the business clock; UTC audit columns (payments'
    /// PaidOn / CreatedOn, customers' CreatedAt, see <see cref="DbDateTimeKinds"/>) get UTC bounds so the filter matches
    /// the dates the screens show.
    /// </summary>
    public class ListFilterService : IListFilterService
    {
        private readonly IListFilterRepository _repo;
        private readonly IQuotationService _quotations;
        private readonly IBusinessClock _clock;

        public ListFilterService(IListFilterRepository repo, IQuotationService quotations, IBusinessClock clock)
        {
            _repo = repo;
            _quotations = quotations;
            _clock = clock;
        }

        private ListDateRange Dates(ListFilter f, string column) =>
            ListFilterRules.DateRange(f.From, f.To, DbDateTimeKinds.IsUtcColumn(column), _clock.TimeZone);

        public async Task<(IEnumerable<object> Items, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId, ListFilter filter)
        {
            var (rows, total) = await _repo.GetBookingsAsync(page, limit, search, locationId,
                ListFilterRules.BookingStatusIds(filter.Status), Dates(filter, "StartOn"));
            return (rows.Cast<object>(), total);
        }

        public async Task<(IEnumerable<QuotationResponse> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId, ListFilter filter)
        {
            var (rows, total) = await _repo.GetQuotationsAsync(page, limit, search, locationId,
                ListFilterRules.TextStatus(filter.Status), Dates(filter, "QuotationDate"));
            // Each quotation in full, as GET api/quotation returns it (same as QuotationService.GetQuotationsAsync).
            var list = new List<QuotationResponse>();
            foreach (var r in rows)
            {
                if (!r.TryGetValue("Id", out var id) || id == null) continue;
                var q = await _quotations.GetQuotationByIdAsync(Convert.ToInt32(id));
                if (q != null) list.Add(q);
            }
            return (list, total);
        }

        /// <summary>Rows read per call of the old invoices procedure when LST_01 is missing.</summary>
        public const int InvoiceFallbackChunk = 1000;
        /// <summary>At most this many invoices are read and filtered in the API; more = the database update is needed.</summary>
        public const int InvoiceFallbackMaxRows = 20000;

        public async Task<(IEnumerable<IDictionary<string, object?>> Items, int Total)> GetInvoicesAsync(int page, int limit, string? search, int? typeId, int? locationId, ListFilter filter)
        {
            var status = ListFilterRules.TextStatus(filter.Status);
            // Rent period: the billing period start is a Pakistan date (not a UTC column), compared as the dashboards do.
            var issueDate = filter.ByRentPeriod
                ? ListFilterRules.DateRange(filter.From, filter.To, false, _clock.TimeZone)
                : Dates(filter, "IssuedOn");
            string dateColumn = filter.ByRentPeriod ? "BillingPeriodStart" : "IssuedOn";
            var today = _clock.Today;
            if (filter.ByRentPeriod && !await _repo.InvoiceListKnowsDateBasisAsync())
            {
                // Before LST_03 the procedure filters by issue date only: filter by rent period here with the same rule.
                var all = await ReadAllInvoicesUnfilteredAsync(search, typeId, locationId)
                          ?? throw new ListFilterException("Too many invoices to filter by rent period: run the database update LST_03_invoices_rent_period.");
                return ListFilterRules.PageInvoices(all, string.Equals(status, ListFilterRules.Outstanding, StringComparison.OrdinalIgnoreCase) ? ListFilterRules.Outstanding : status,
                    issueDate, today, page, limit, dateColumn);
            }
            if (string.Equals(status, ListFilterRules.Outstanding, StringComparison.OrdinalIgnoreCase))
            {
                status = ListFilterRules.Outstanding;
                // Before LST_02 the procedure would match no invoice for "Outstanding": filter here with the same rules.
                if (!await _repo.InvoiceListKnowsOutstandingAsync())
                {
                    var owed = await ReadAllInvoicesUnfilteredAsync(search, typeId, locationId)
                               ?? throw new ListFilterException("Too many invoices to show Outstanding: run the database update LST_02_invoices_outstanding.");
                    return ListFilterRules.PageInvoices(owed, status, issueDate, today, page, limit, dateColumn);
                }
            }
            try
            {
                var (rows, total) = await _repo.GetInvoicesAsync(page, limit, search, typeId, locationId, status, today, issueDate, filter.ByRentPeriod);
                return (rows, total);
            }
            catch (ListFiltersDatabaseUpdateMissingException)
            {
                // dbo.WN_GetInvoicesListFiltered is not on this database yet (LST_01 not run): the Invoices page opens on
                // the current month, so it must not fail. Read the old list (same search / type / location, newest first)
                // and apply the status and issue dates here with the procedure's rules.
                var all = await ReadAllInvoicesUnfilteredAsync(search, typeId, locationId);
                if (all == null) throw;
                return ListFilterRules.PageInvoices(all, status, issueDate, today, page, limit, dateColumn);
            }
        }

        /// <summary>Every invoice of the old list for this search / type / location; null when there are too many to filter here.</summary>
        private async Task<List<IDictionary<string, object?>>?> ReadAllInvoicesUnfilteredAsync(string? search, int? typeId, int? locationId)
        {
            var all = new List<IDictionary<string, object?>>();
            for (int page = 1; ; page++)
            {
                var (rows, total) = await _repo.GetInvoicesUnfilteredAsync(page, InvoiceFallbackChunk, search, typeId, locationId);
                if (total > InvoiceFallbackMaxRows) return null;
                all.AddRange(rows);
                if (rows.Count < InvoiceFallbackChunk || all.Count >= total || all.Count >= InvoiceFallbackMaxRows) return all;
            }
        }

        public async Task<(IEnumerable<object> Items, int Total)> GetPaymentsAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds, ListFilter filter)
        {
            var receipts = await _repo.PaymentListKnowsReceiptsAsync();
            var (rows, total) = await _repo.GetPaymentsAsync(page, limit, search, ListFilterRules.LocationCsv(locationIds),
                ListFilterRules.PaymentStatusId(filter.Status), Dates(filter, "PaidOn"), filter.Method, receipts);
            return (rows.Cast<object>(), total);
        }

        /// <summary>The payment methods, then "Receipt" (Finance → Receipts) once PAY_04 is installed.</summary>
        public async Task<List<ListStatusOption>> GetPaymentMethodOptionsAsync()
        {
            var options = await _repo.GetPaymentMethodOptionsAsync();
            if (options.Count > 0 && await _repo.PaymentListKnowsReceiptsAsync())
                options.Add(new ListStatusOption { Value = ListFilterRules.ReceiptMethodCode, Label = "Receipt (Finance)" });
            return options;
        }

        public Task<bool> PaymentListKnowsReceiptsAsync() => _repo.PaymentListKnowsReceiptsAsync();

        public Task<List<ListStatusOption>> GetPaymentMethodFormOptionsAsync() => _repo.GetPaymentMethodFormOptionsAsync();

        public async Task<(IEnumerable<object> Items, int Total)> GetCustomersAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds, ListFilter filter)
        {
            var (rows, total) = await _repo.GetCustomersAsync(page, limit, search, ListFilterRules.LocationCsv(locationIds),
                ListFilterRules.CustomerIsActive(filter.Status), Dates(filter, "CreatedAt"));
            return (rows.Cast<object>(), total);
        }

        public Task<int> CountAllCustomersAsync(string? search) => _repo.CountAllCustomersAsync(search);

        public async Task<IReadOnlyList<ActiveBookingCustomer>> GetCustomersWithActiveBookingsAsync(IReadOnlyCollection<int>? locationIds) =>
            await _repo.GetCustomersWithActiveBookingsAsync(ListFilterRules.LocationCsv(locationIds), _clock.Today);

        public async Task<IReadOnlyList<ListStatusOption>> GetStatusOptionsAsync(string list)
        {
            var options = await _repo.GetStatusOptionsAsync(list, _clock.Today);
            // Invoices: "Outstanding" (Unpaid, Partial or Overdue) first, the dashboards' Outstanding card opens it.
            return list == ListFilterRules.Invoices ? ListFilterRules.WithOutstanding(options) : options;
        }
    }
}
