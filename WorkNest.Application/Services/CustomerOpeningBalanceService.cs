using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Customer opening balance (super admin, CMS customer page): the statement, posting a batch of rows and reversing one.
    /// The rules are <see cref="OpeningBalanceRules"/>; the database procedures (COB_02 / COB_03) post and reverse each row in
    /// one transaction and check the same rules again.
    /// </summary>
    public sealed class CustomerOpeningBalanceService : ICustomerOpeningBalanceService
    {
        private readonly ICustomerOpeningBalanceRepository _repo;
        private readonly IBusinessClock _clock;

        public CustomerOpeningBalanceService(ICustomerOpeningBalanceRepository repo, IBusinessClock clock)
        {
            _repo = repo;
            _clock = clock;
        }

        private async Task EnsureInstalledAsync(CancellationToken ct)
        {
            if (!await _repo.IsInstalledAsync(ct)) throw new OpeningBalanceNotInstalledException();
        }

        private async Task<OpeningCustomerInfo> CustomerAsync(int customerId, CancellationToken ct) =>
            customerId > 0 && await _repo.GetCustomerAsync(customerId, ct) is { } c ? c : throw new OpeningBalanceNotFoundException("Customer not found.");

        public async Task<OpeningBalanceView> GetAsync(int customerId, CancellationToken ct = default)
        {
            await EnsureInstalledAsync(ct);
            var customer = await CustomerAsync(customerId, ct);
            var view = OpeningBalanceRules.Statement(await _repo.GetEntriesAsync(customerId, ct));
            view.CustomerId = customer.CustomerId;
            view.CustomerCode = customer.Code;
            view.HasUserAccount = customer.UserId is > 0;
            view.Locations = await _repo.GetLocationsAsync(ct);
            view.DefaultLocationId = customer.DefaultLocationId is { } d && view.Locations.Any(l => l.Id == d) ? d : null;
            return view;
        }

        public async Task<OpeningPostResult> PostAsync(int customerId, OpeningPostRequest? request, int? userId, string? email, CancellationToken ct = default)
        {
            await EnsureInstalledAsync(ct);
            var customer = await CustomerAsync(customerId, ct);
            if (customer.UserId is not > 0)
                throw new OpeningBalanceRuleException("This customer has no user account, so no invoice can be made for them. Create their login first.");
            if (userId is not > 0) throw new OpeningBalanceRuleException("Your user account could not be found. Sign in again.");

            var locations = (await _repo.GetLocationsAsync(ct)).Select(l => l.Id).ToHashSet();
            var (rows, errors) = OpeningBalanceRules.Validate(request, _clock.Today, locations);
            if (errors.Any(e => e.Index < 0)) throw new OpeningBalanceRuleException(errors.First(e => e.Index < 0).Message);
            var count = request!.Rows!.Count;

            var ordered = OpeningBalanceRules.Order(rows);
            if (errors.Count == 0)
            {
                var (planErrors, _) = OpeningBalanceRules.Plan(await _repo.GetOpenInvoicesAsync(customerId, ct), ordered);
                errors.AddRange(planErrors);
            }
            if (errors.Count > 0)
            {
                var byIndex = errors.ToDictionary(e => e.Index, e => e.Message);
                return new OpeningPostResult
                {
                    Message = "Nothing was posted. Fix the rows marked and save again.",
                    Results = Enumerable.Range(0, count).Select(i => byIndex.TryGetValue(i, out var m)
                        ? new OpeningRowResult { Index = i, Status = "invalid", Message = m }
                        : new OpeningRowResult { Index = i, Status = "skipped", Message = "Not posted: another row needs fixing." }).ToList()
                };
            }

            var results = new Dictionary<int, OpeningRowResult>();
            string? failure = null;
            foreach (var row in ordered)
            {
                if (failure != null)
                {
                    results[row.Index] = new OpeningRowResult { Index = row.Index, Status = "skipped", Message = "Not posted: an earlier row failed." };
                    continue;
                }
                try
                {
                    var posted = await _repo.PostAsync(customerId, row, userId.Value, email, ct);
                    results[row.Index] = new OpeningRowResult
                    {
                        Index = row.Index, Status = "posted", Message = "Posted.", EntryId = posted.EntryId,
                        Reference = posted.InvoiceNumber ?? posted.ReceiptCodes
                    };
                }
                catch (Exception ex) when (ex is OpeningBalanceRuleException or OpeningBalanceNotFoundException)
                {
                    failure = $"Row {row.Index + 1}: {ex.Message}";
                    results[row.Index] = new OpeningRowResult { Index = row.Index, Status = "failed", Message = ex.Message };
                }
            }

            var result = new OpeningPostResult { Results = results.Values.OrderBy(r => r.Index).ToList() };
            result.Message = failure == null
                ? (result.Posted == 1 ? "1 row posted." : $"{result.Posted} rows posted.")
                : result.Posted == 0 ? $"Nothing was posted. {failure}" : $"{result.Posted} of {count} rows posted. {failure}";
            return result;
        }

        public async Task<OpeningReverseResult> ReverseAsync(int customerId, int entryId, int? userId, string? email, CancellationToken ct = default)
        {
            await EnsureInstalledAsync(ct);
            await CustomerAsync(customerId, ct);
            if (userId is not > 0) throw new OpeningBalanceRuleException("Your user account could not be found. Sign in again.");
            var entry = (await _repo.GetEntriesAsync(customerId, ct)).FirstOrDefault(e => e.Id == entryId)
                ?? throw new OpeningBalanceNotFoundException("This opening balance row was not found for this customer.");
            if (OpeningBalanceRules.ReverseBlock(entry) is { } block) throw new OpeningBalanceRuleException(block);
            return await _repo.ReverseAsync(customerId, entryId, userId.Value, email, ct);
        }
    }
}
