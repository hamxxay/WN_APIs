using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// The new LST_01 list procedures (script LST_01_list_filters): the admin lists with a status, a date range and
    /// (payments, customers) locations. Rows have the same columns as the old list procedures. Every method throws
    /// <see cref="WorkNest.Application.Helpers.ListFiltersDatabaseUpdateMissingException"/> before LST_01 has run.
    /// Date ranges are as the column holds them: Start included, End excluded.
    /// </summary>
    public interface IListFilterRepository
    {
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId, string? statusIds, ListDateRange startDate);
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId, string? status, ListDateRange quotationDate);
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetInvoicesAsync(int page, int limit, string? search, int? typeId, int? locationId, string? status, DateTime today, ListDateRange issueDate, bool byRentPeriod = false);
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetPaymentsAsync(int page, int limit, string? search, string? locationIds, int? statusId, ListDateRange paymentDateUtc, string? methodCode = null, bool includeReceipts = false);
        /// <summary>PAY_03: the Payments Method filter's choices (value = WN_PaymentMethods.Code); empty before PAY_03.</summary>
        Task<List<ListStatusOption>> GetPaymentMethodOptionsAsync();
        /// <summary>The methods a person can pick on a form (Record Payment, Finance → Receipts): active WN_PaymentMethods rows, not 1Bill.</summary>
        Task<List<ListStatusOption>> GetPaymentMethodFormOptionsAsync();
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetCustomersAsync(int page, int limit, string? search, string? locationIds, bool? isActive, ListDateRange createdUtc);
        Task<List<ListStatusOption>> GetStatusOptionsAsync(string list, DateTime today);

        /// <summary>
        /// One page of the invoices list from the old procedure dbo.WN_GetInvoicesList (no status / dates; newest first),
        /// read only when dbo.WN_GetInvoicesListFiltered is not on the database yet (the filters are then applied in the API).
        /// </summary>
        Task<(List<IDictionary<string, object?>> Rows, int Total)> GetInvoicesUnfilteredAsync(int page, int limit, string? search, int? typeId, int? locationId);

        /// <summary>LST_02 has run: dbo.WN_GetInvoicesListFiltered accepts the status "Outstanding".</summary>
        Task<bool> InvoiceListKnowsOutstandingAsync();
        /// <summary>LST_03 is installed: dbo.WN_GetInvoicesListFiltered takes @DateBasis ('period' = filter by rent period).</summary>
        Task<bool> InvoiceListKnowsDateBasisAsync();
        /// <summary>True once PAY_04 is installed: the filtered Payments list can also return the receipts of Finance → Receipts.</summary>
        Task<bool> PaymentListKnowsReceiptsAsync();
        /// <summary>Number of customers the unfiltered list (dbo.WN_Customers_GetList) pages through, with the same search.</summary>
        Task<int> CountAllCustomersAsync(string? search);
        /// <summary>
        /// Customers with at least one active booking (status 1, 2, 5 or 33, not deleted, ending today or later), at the
        /// given locations (comma-separated WN_Locations ids; null = every location). Company / name order.
        /// </summary>
        Task<List<ActiveBookingCustomer>> GetCustomersWithActiveBookingsAsync(string? locationIds, DateTime today);
    }

    /// <summary>
    /// Admin lists with the LST_01 filters (used only when a new filter is chosen; otherwise the controllers keep their
    /// old path). Throws <see cref="WorkNest.Application.Helpers.ListFilterException"/> for a wrong filter value.
    /// </summary>
    public interface IListFilterService
    {
        Task<(IEnumerable<object> Items, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId, ListFilter filter);
        Task<(IEnumerable<QuotationResponse> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId, ListFilter filter);
        Task<(IEnumerable<IDictionary<string, object?>> Items, int Total)> GetInvoicesAsync(int page, int limit, string? search, int? typeId, int? locationId, ListFilter filter);
        /// <summary><paramref name="locationIds"/>: null = every location.</summary>
        Task<(IEnumerable<object> Items, int Total)> GetPaymentsAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds, ListFilter filter);
        Task<List<ListStatusOption>> GetPaymentMethodOptionsAsync();
        /// <summary>Choices of the Record Payment and Finance → Receipts method dropdowns (WN_PaymentMethods).</summary>
        Task<List<ListStatusOption>> GetPaymentMethodFormOptionsAsync();
        /// <summary>True once PAY_04 is installed (receipts are listed with the payments).</summary>
        Task<bool> PaymentListKnowsReceiptsAsync();
        /// <summary><paramref name="locationIds"/>: null = every customer.</summary>
        Task<(IEnumerable<object> Items, int Total)> GetCustomersAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds, ListFilter filter);
        /// <summary>Total of the unfiltered customers list (its pager needs it; dbo.WN_Customers_GetList returns no count).</summary>
        Task<int> CountAllCustomersAsync(string? search);
        /// <summary>Customers with an active booking at <paramref name="locationIds"/> (null = every location), today in Pakistan time.</summary>
        Task<IReadOnlyList<ActiveBookingCustomer>> GetCustomersWithActiveBookingsAsync(IReadOnlyCollection<int>? locationIds);
        /// <summary>The Status filter choices of a list (bookings, quotations, invoices, payments, customers).</summary>
        Task<IReadOnlyList<ListStatusOption>> GetStatusOptionsAsync(string list);
    }
}
