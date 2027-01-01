using System.Globalization;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    /// <summary>
    /// Customer Opening Balance form (the accounts system's Customers/CustVendOB.aspx, for customers): an advance or bills from
    /// before the company's period started. Nothing is posted here: the accounts system's ledger and reports read
    /// dbo.CustomersVendorsOB themselves.
    /// </summary>
    public sealed class CustomerObService : ICustomerObService
    {
        /// <summary>Trans type "Services": the only one that asks for the province.</summary>
        public const int ServicesTransTypeId = 3;
        public const int MaxReference = 50;
        public const string PostedEntriesMessage =
            "This customer already has opening balance entries posted to the ledger. Reverse them in the Opening balance tab first, otherwise the amount would count twice.";

        private readonly ICustomerObRepository _repo;
        private readonly ICustomerOpeningBalanceRepository _posted;
        private readonly IBusinessClock _clock;

        public CustomerObService(ICustomerObRepository repo, ICustomerOpeningBalanceRepository posted, IBusinessClock clock)
        {
            _repo = repo;
            _posted = posted;
            _clock = clock;
        }

        private async Task<CustomerObCustomer> CustomerAsync(int customerId, CancellationToken ct) =>
            customerId > 0 && await _repo.GetCustomerAsync(customerId, ct) is { } c ? c : throw new OpeningBalanceNotFoundException("Customer not found.");

        private static int RequireUser(int? userId) =>
            userId is > 0 ? userId.Value : throw new OpeningBalanceRuleException("Your user account could not be found. Sign in again.");

        public async Task<CustomerObView> GetAsync(int customerId, CancellationToken ct = default)
        {
            var customer = await CustomerAsync(customerId, ct);
            var locations = await _repo.GetLocationsAsync(customerId, ct);
            var (transTypes, provinces) = await _repo.GetListsAsync(ct);
            var entries = customer.CustomerVendorId is { } cv ? await _repo.GetEntriesAsync(cv, ct) : new List<CustomerObEntryDto>();
            var posted = await _posted.IsInstalledAsync(ct)
                         && (await _posted.GetEntriesAsync(customerId, ct)).Any(e => e.ReversedOn == null);
            var booked = locations.Where(l => l.HasBooking).ToList();
            return new CustomerObView
            {
                CustomerId = customer.Id,
                CustomerCode = customer.Code,
                CustomerName = customer.Name,
                OpeningBalance = entries.Sum(e => e.Amount),
                HasAdvance = entries.Any(e => e.Type == CustomerObTypes.Advance),
                BlockedReason = posted ? PostedEntriesMessage : null,
                DefaultLocationId = booked.Count == 1 ? booked[0].Id
                    : locations.Any(l => l.Id == customer.DefaultLocationId) ? customer.DefaultLocationId : null,
                Locations = locations,
                TransTypes = transTypes,
                Provinces = provinces,
                Entries = entries
            };
        }

        public async Task<CustomerObView> AddAsync(int customerId, CustomerObRequest? request, int? userId, string? email, CancellationToken ct = default)
        {
            var user = RequireUser(userId);
            var view = await GetAsync(customerId, ct);
            if (view.BlockedReason != null) throw new OpeningBalanceRuleException(view.BlockedReason);

            var location = view.Locations.FirstOrDefault(l => l.Id == (request?.LocationId ?? view.DefaultLocationId))
                           ?? throw new OpeningBalanceRuleException("Choose the branch.");
            var entry = Check(request, view, location.MinDate, _clock.Today);
            if (entry.Type == CustomerObTypes.Advance && view.HasAdvance)
                throw new OpeningBalanceRuleException("This customer already has an advance. Change that entry instead.");
            if (location.AccountId is null)
                throw new OpeningBalanceRuleException($"No receivable account is set up for {location.Name}. Set it up for this location first.");

            await _repo.InsertAsync(await CustomerAsync(customerId, ct), location, entry, user, email, ct);
            return await GetAsync(customerId, ct);
        }

        public async Task<CustomerObView> UpdateAsync(int customerId, int entryId, CustomerObRequest? request, int? userId, string? email, CancellationToken ct = default)
        {
            var user = RequireUser(userId);
            var customer = await CustomerAsync(customerId, ct);
            var view = await GetAsync(customerId, ct);
            var old = Existing(view, entryId);
            var entry = Check(request, view, old.MinDate, _clock.Today);
            if (entry.Type != old.Type) throw new OpeningBalanceRuleException("The type of a saved entry cannot be changed. Delete it and add a new one.");
            await _repo.UpdateAsync(customer.CustomerVendorId!.Value, entryId, entry, user, email, ct);
            return await GetAsync(customerId, ct);
        }

        public async Task<CustomerObView> DeleteAsync(int customerId, int entryId, int? userId, string? email, CancellationToken ct = default)
        {
            var user = RequireUser(userId);
            var customer = await CustomerAsync(customerId, ct);
            Existing(await GetAsync(customerId, ct), entryId);
            await _repo.DeleteAsync(customer.CustomerVendorId!.Value, entryId, user, email, ct);
            return await GetAsync(customerId, ct);
        }

        /// <summary>The customer's entry, when it may still be changed. The repository checks the lock again inside its transaction.</summary>
        private static CustomerObEntryDto Existing(CustomerObView view, int entryId)
        {
            var e = view.Entries.FirstOrDefault(x => x.Id == entryId)
                    ?? throw new OpeningBalanceNotFoundException("This opening balance entry was not found for this customer. Refresh the page.");
            return e.LockedReason == null ? e : throw new OpeningBalanceRuleException(e.LockedReason);
        }

        /// <summary>The form's rules, in the order of its fields. Throws the first one broken.</summary>
        public static CustomerObEntry Check(CustomerObRequest? r, CustomerObView lists, DateTime? minDate, DateTime today)
        {
            static OpeningBalanceRuleException Bad(string m) => new(m);
            if (r == null) throw Bad("Fill in the form.");

            var text = r.Date?.Trim() ?? "";
            if (text.Length > 10) text = text[..10];   // "2026-06-30T00:00:00"
            if (text == "") throw Bad("Enter the date.");
            if (!DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw Bad("The date must look like 2026-06-30.");
            if (date > today.Date) throw Bad("The date cannot be in the future.");
            if (minDate is { } min && date < min.Date)
                throw Bad($"The date cannot be before {min.ToString("d MMM yyyy", CultureInfo.GetCultureInfo("en-US"))}.");

            var type = r.Type?.Trim().ToLowerInvariant() switch
            {
                "advance" => CustomerObTypes.Advance,
                "bill" => CustomerObTypes.Bill,
                _ => throw Bad("Choose the type: Advance or Bill.")
            };
            if (r.TransTypeId is not { } transType || lists.TransTypes.All(t => t.Id != transType)) throw Bad("Choose the trans type.");
            int? province = null;
            if (transType == ServicesTransTypeId)
            {
                if (r.ProvinceId is not { } p || lists.Provinces.All(x => x.Id != p)) throw Bad("Choose the location (province) for Services.");
                province = p;
            }

            var reference = r.ReferenceNo?.Trim();
            if (string.IsNullOrEmpty(reference)) throw Bad("Enter the reference number.");
            if (reference.Length > MaxReference) throw Bad($"The reference number can be at most {MaxReference} characters.");
            if (r.Amount is not { } amount || amount <= 0) throw Bad("The amount must be more than zero.");
            if (amount != Math.Round(amount, 2)) throw Bad("The amount can have at most 2 decimals.");
            if (amount > 999_999_999_999m) throw Bad("The amount is too large.");
            return new CustomerObEntry(date.Date, type, transType, province, reference, type == CustomerObTypes.Advance ? -amount : amount);
        }
    }
}
