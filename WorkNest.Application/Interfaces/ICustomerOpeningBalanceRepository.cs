using WorkNest.Application.DTOs.Customer;

namespace WorkNest.Application.Interfaces
{
    /// <summary>
    /// Customer opening balance data: dbo.WN_CustomerOpeningEntries (COB_01), dbo.WN_CustomerOpeningEntries_Post (COB_02) and
    /// dbo.WN_CustomerOpeningEntries_Reverse (COB_03). Reads are inline SQL; posting and reversing run in those procedures (one
    /// transaction each). Procedure errors: 50000 = <see cref="OpeningBalanceRuleException"/>, 50404 = <see cref="OpeningBalanceNotFoundException"/>,
    /// missing objects = <see cref="OpeningBalanceNotInstalledException"/>.
    /// </summary>
    public interface ICustomerOpeningBalanceRepository
    {
        /// <summary>True once COB_01..COB_03 have run (the table and both procedures exist).</summary>
        Task<bool> IsInstalledAsync(CancellationToken ct = default);

        /// <summary>The customer (code, user account) and the location of their latest booking; null = no such customer.</summary>
        Task<OpeningCustomerInfo?> GetCustomerAsync(int customerId, CancellationToken ct = default);

        /// <summary>Locations that can carry postings (they have a company and a branch).</summary>
        Task<List<OpeningLocationDto>> GetLocationsAsync(CancellationToken ct = default);

        Task<List<OpeningEntryRecord>> GetEntriesAsync(int customerId, CancellationToken ct = default);

        /// <summary>The customer's opening invoices (rows not reversed, invoice not cancelled) with something still unpaid.</summary>
        Task<List<OpenOpeningInvoice>> GetOpenInvoicesAsync(int customerId, CancellationToken ct = default);

        Task<OpeningPostedEntry> PostAsync(int customerId, OpeningRow row, int userId, string? email, CancellationToken ct = default);

        Task<OpeningReverseResult> ReverseAsync(int customerId, int entryId, int userId, string? email, CancellationToken ct = default);
    }

    public interface ICustomerOpeningBalanceService
    {
        Task<OpeningBalanceView> GetAsync(int customerId, CancellationToken ct = default);

        /// <summary>Checks every row, then posts them one by one in date order; stops at the first row the database refuses.</summary>
        Task<OpeningPostResult> PostAsync(int customerId, OpeningPostRequest? request, int? userId, string? email, CancellationToken ct = default);

        Task<OpeningReverseResult> ReverseAsync(int customerId, int entryId, int? userId, string? email, CancellationToken ct = default);
    }

    /// <summary>The database scripts COB_01..COB_03 have not run: the API answers 503 with <see cref="UserMessage"/>.</summary>
    public sealed class OpeningBalanceNotInstalledException : Exception
    {
        public const string UserMessage = "Run COB_01…COB_03 on the database.";
        public OpeningBalanceNotInstalledException(Exception? inner = null) : base(UserMessage, inner) { }
    }

    /// <summary>A rule refused the request (HTTP 400); the message is for the user.</summary>
    public sealed class OpeningBalanceRuleException : Exception
    {
        public OpeningBalanceRuleException(string message) : base(message) { }
    }

    /// <summary>The customer or the row was not found (HTTP 404).</summary>
    public sealed class OpeningBalanceNotFoundException : Exception
    {
        public OpeningBalanceNotFoundException(string message) : base(message) { }
    }
}
