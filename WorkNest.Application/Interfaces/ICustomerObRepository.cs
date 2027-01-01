using WorkNest.Application.DTOs.Customer;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Customer Opening Balance data: dbo.CustomersVendorsOB and dbo.CustomerInvoice, written by the accounts system's own
    /// procedures; WN_Customers.CustomerVendorId is from script CUS_05. Each write is one transaction. Broken rules are
    /// <see cref="OpeningBalanceRuleException"/>, an unknown entry is <see cref="OpeningBalanceNotFoundException"/>, a missing
    /// database object is <see cref="CustomerObNotInstalledException"/>.
    /// </summary>
    public interface ICustomerObRepository
    {
        /// <summary>The customer, or null when there is none.</summary>
        Task<CustomerObCustomer?> GetCustomerAsync(int customerId, CancellationToken ct = default);

        /// <summary>Active locations with a company and a branch, with the receivable account for this customer.</summary>
        Task<List<CustomerObLocation>> GetLocationsAsync(int customerId, CancellationToken ct = default);

        Task<(List<CustomerObOption> TransTypes, List<CustomerObOption> Provinces)> GetListsAsync(CancellationToken ct = default);

        Task<List<CustomerObEntryDto>> GetEntriesAsync(int customerVendorId, CancellationToken ct = default);

        /// <summary>Adds the entry (a bill also gets its customer invoice). Makes the customer's accounting record first when there is none.</summary>
        Task<int> InsertAsync(CustomerObCustomer customer, CustomerObLocation location, CustomerObEntry entry, int userId, string? email, CancellationToken ct = default);

        /// <summary>Replaces the entry, as the accounts system does: it gets a new id, and a bill a new customer invoice.</summary>
        Task<int> UpdateAsync(int customerVendorId, int entryId, CustomerObEntry entry, int userId, string? email, CancellationToken ct = default);

        /// <summary>Deletes the entry and marks its customer invoice deleted (status 40).</summary>
        Task DeleteAsync(int customerVendorId, int entryId, int userId, string? email, CancellationToken ct = default);
    }

    public interface ICustomerObService
    {
        Task<CustomerObView> GetAsync(int customerId, CancellationToken ct = default);
        Task<CustomerObView> AddAsync(int customerId, CustomerObRequest? request, int? userId, string? email, CancellationToken ct = default);
        Task<CustomerObView> UpdateAsync(int customerId, int entryId, CustomerObRequest? request, int? userId, string? email, CancellationToken ct = default);
        Task<CustomerObView> DeleteAsync(int customerId, int entryId, int? userId, string? email, CancellationToken ct = default);
    }

    /// <summary>A table, column or procedure is missing: the API answers 503 with <see cref="UserMessage"/>.</summary>
    public sealed class CustomerObNotInstalledException : Exception
    {
        public const string UserMessage = "Run CUS_05 (customer vendor id) on the database first.";
        public CustomerObNotInstalledException(Exception? inner = null) : base(UserMessage, inner) { }
    }
}
