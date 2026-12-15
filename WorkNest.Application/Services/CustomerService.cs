using WorkNest.Application.Helpers;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.Application.Services
{
    public class CustomerService : ICustomerService
    {
        /// <summary>Shown by the customer detail page (in the affected sections) until CD_01 has run.</summary>
        public const string OverviewDbUpdateMessage = "Database update needed: run the script CD_01_customer_detail_TEST";

        /// <summary>Rows per list on the customer detail page (bookings, receipts, payments, agreements, deposits, timeline).</summary>
        private const int OverviewRows = 100;

        private readonly IDbRepository _db;
        private readonly IOrderStatusService _orderStatus;
        private readonly IBusinessClock _clock;
        private readonly ICustomerLoginService? _logins;

        public CustomerService(IDbRepository db, IOrderStatusService orderStatus, IBusinessClock clock, ICustomerLoginService? logins = null)
        {
            _logins = logins;
            _db = db;
            _orderStatus = orderStatus;
            _clock = clock;
        }

        public async Task<ApiResponse> GetAllCustomersAsync(int page, int limit, string search)
        {
            var result = await _db.GetAllCustomersAsync(page, limit, search);
            return ApiResponse.Ok(result);
        }

        public async Task<ApiResponse> SearchCustomersAsync(string query)
        {
            var result = await _db.SearchCustomersAsync(query);
            return ApiResponse.Ok(result);
        }

        public async Task<ApiResponse> GetCustomerByIdAsync(string id)
        {
            var result = await _db.GetCustomerByGuidAsync(id);
            if (result is null) return ApiResponse.Fail("Customer not found.");
            return ApiResponse.Ok(result);
        }

        public async Task<CustomerOverviewResult> GetCustomerOverviewAsync(int id)
        {
            if (id <= 0) return new CustomerOverviewResult(404, ApiResponse.Fail("Customer not found."));

            // Same invoice status sets as the CEO dashboard: open = Unpaid / Partial / Challan Expire; void = Cancelled + legacy 5.
            var st = await _orderStatus.GetInvoiceStatusesAsync();
            var open = st.Unpaid.Concat(st.Partial).Concat(st.Overdue).Distinct().ToList();
            var paid = st.Paid.ToList();
            var voided = st.Cancelled.Append(5).Distinct().ToList();

            var sets = await _db.GetCustomerOverviewAsync(id, _clock.Now, open, paid, voided, OverviewRows);
            if (sets is null) return new CustomerOverviewResult(503, ApiResponse.Fail(OverviewDbUpdateMessage));

            List<IDictionary<string, object?>> Set(int i) => i < sets.Count ? sets[i] : new List<IDictionary<string, object?>>();
            var summary = Set(0).FirstOrDefault();
            if (summary is null) return new CustomerOverviewResult(404, ApiResponse.Fail("Customer not found."));

            return new CustomerOverviewResult(200, ApiResponse.Ok(new
            {
                summary,
                bookings = Set(1),
                receipts = Set(2),
                payments = Set(3),
                agreements = Set(4),
                deposits = Set(5),
                timeline = Set(6)
            }));
        }

        private static string? ResolveCompany(string? customerType, string? company)
        {
            if (!string.IsNullOrWhiteSpace(company))
            {
                if (string.Equals(customerType, "Individual", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(company.Trim(), "Individual", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                return company.Trim();
            }

            if (string.Equals(customerType, "Company", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(customerType, "Business", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(customerType, "AOP", StringComparison.OrdinalIgnoreCase))
            {
                return "Company";
            }

            return null;
        }

        private static bool IsCompanyCustomer(string? customerType) =>
            string.Equals(customerType, "Company", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(customerType, "Business", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(customerType, "AOP", StringComparison.OrdinalIgnoreCase);

        private static string? ValidateCompanyNtn(CustomerRequest request)
        {
            if (!IsCompanyCustomer(request.CustomerType)) return null;

            if (string.IsNullOrWhiteSpace(request.Company))
                return "Company / Business Name is required for company customers.";

            // NTN is optional for company customers; only its length is checked when given.
            var cleanNtn = (request.Ntn ?? string.Empty).Trim();
            if (cleanNtn.Length > 50)
                return "NTN cannot exceed 50 characters.";

            return null;
        }

        public async Task<ApiResponse> CreateCustomerAsync(CustomerRequest request, string? createdBy)
        {
            var ntnErr = ValidateCompanyNtn(request);
            if (ntnErr is not null)
                return ApiResponse.Fail(ntnErr);

            var isCompany = IsCompanyCustomer(request.CustomerType);
            if (!isCompany)
            {
                var cnicErr = Cnic.Validate(request.CnicOrPassport);
                if (cnicErr is not null)
                    return ApiResponse.Fail(cnicErr);
            }

            var phoneErr = Phone.Validate(request.PhoneNumber);
            if (phoneErr is not null)
                return ApiResponse.Fail(phoneErr);

            var existing = await _db.GetCustomerByEmailAsync(request.Email);
            if (existing is not null && existing.TryGetValue("Id", out var eid) && eid is not null)
                return ApiResponse.Fail("A customer with this email already exists.");

            // Same person under another email (phone, CNIC, NTN, name or company match): refuse until staff confirm.
            var duplicateCheckSkipped = false;
            if (!request.IgnorePossibleDuplicates)
            {
                var matches = await _db.FindPossibleDuplicateCustomersAsync(new CustomerDuplicateQuery(
                    request.PhoneNumber, isCompany ? null : request.CnicOrPassport, request.Ntn,
                    request.FirstName, request.LastName, ResolveCompany(request.CustomerType, request.Company)));
                if (matches is null)
                    duplicateCheckSkipped = true;
                else if (matches.Count > 0)
                    return PossibleDuplicatesResponse(matches);
            }

            var (userId, _) = await _db.SyncUserAsync(request.Email,
                PersonName.Join(request.FirstName, request.LastName),
                request.PhoneNumber);

            string? companyValue = ResolveCompany(request.CustomerType, request.Company);

            IDictionary<string, object?> result;
            try
            {
                result = await _db.CreateCustomerAsync(
                    request.FirstName, request.LastName, request.Email,
                    request.PhoneNumber, request.CnicOrPassport, request.Address,
                    request.CityId, request.Notes, createdBy, userId, companyValue,
                    request.CustomerTypeId, request.CountryId, request.IdentificationDocumentTypeId,
                    request.Ntn, request.SecpRegistrationNo);
            }
            catch (Exception ex) when (ex.Message.Contains("UQ_WN_Customers") || ex.Message.Contains("duplicate key"))
            {
                return ApiResponse.Fail("A customer with this email already exists.");
            }

            if (!result.TryGetValue("Id", out var custIdObj) || custIdObj is null)
                return ApiResponse.Fail("Customer could not be created. The stored procedure returned no result.");

            // Every new customer gets a temporary password (shown once to staff, e-mailed to the customer). The customer
            // exists either way: if this step fails, data.login is null and the message says so.
            object? login = null;
            var message = "Customer created successfully.";
            if (_logins is not null && int.TryParse(custIdObj.ToString(), out var newCustomerId))
            {
                var (issued, error) = await _logins.TryIssueAsync(newCustomerId);
                if (issued is not null)
                    login = new { email = issued.Email, tempPassword = issued.TempPassword, emailed = issued.Emailed };
                else
                    message = $"Customer created successfully, but the login could not be created: {error}";
            }
            result["login"] = login;
            if (duplicateCheckSkipped) message += " " + DuplicateCheckDbUpdateMessage;
            return ApiResponse.Ok(result, message);
        }

        /// <summary>Added to the create message while CUS_04 has not run: the customer is created, unchecked.</summary>
        public const string DuplicateCheckDbUpdateMessage =
            "(Not checked for duplicates: run the database script CUS_04_customer_duplicate_check.)";

        /// <summary>"Customer WN00076 (Zain Raza Shah, Triflux PVT LTD): same phone" for the refusal message.</summary>
        public static string DescribeMatch(IDictionary<string, object?> m)
        {
            string? S(string key) => m.TryGetValue(key, out var v) && v is not null && v is not DBNull && !string.IsNullOrWhiteSpace(v.ToString())
                ? v.ToString()!.Trim() : null;
            var who = string.Join(", ", new[] { S("FullName"), S("Company"), S("Email") }.Where(x => x is not null));
            var on = (S("MatchedOn") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x switch { "cnic" => "CNIC", "ntn" => "NTN", _ => x });
            var inactive = m.TryGetValue("IsActive", out var a) && a is bool b && !b ? " (inactive)" : "";
            return $"{S("Code") ?? "Customer"}{inactive} ({who}): same {string.Join(", ", on)}";
        }

        private static ApiResponse PossibleDuplicatesResponse(IReadOnlyList<IDictionary<string, object?>> matches)
        {
            var first = DescribeMatch(matches[0]);
            var more = matches.Count > 1 ? $" and {matches.Count - 1} more" : "";
            return new ApiResponse
            {
                IsSuccessful = false,
                Message = $"This customer may already exist: {first}{more}. Use the existing customer, or confirm that this is a different person.",
                Data = new PossibleDuplicateCustomers { PossibleDuplicates = matches },
            };
        }

        public const string OnlySuperAdminMessage = "Only a super admin or a sales executive can change a customer's details.";

        /// <summary>The customer's "keep invoices separate" option as read (false when missing: before CMB_01, or an old read).</summary>
        public static bool CurrentKeepInvoicesSeparate(IDictionary<string, object?> customer) =>
            customer.TryGetValue("KeepInvoicesSeparate", out var v) && v is not null
            && (v is bool b ? b : v is int i ? i != 0 : bool.TryParse(v.ToString(), out var p) && p);

        public const string SyncDbUpdateMessage = "Database update needed: run the script CUS_03_customer_details_sync";

        /// <summary>
        /// Customers edit form (super admin, sales executive): saves the customer and carries the change to the login, every booking,
        /// unsent emails and inquiries (WN_Customers_SyncDetails). Agreements and issued invoices keep the old details.
        /// Other staff (the booking form) may only fill in fields the customer has empty; changing a value is refused.
        /// A blank first name or email means "not sent", never "clear it". Customer Code and GUID never change.
        /// </summary>
        public async Task<ApiResponse> UpdateCustomerAsync(string id, CustomerRequest request, bool canChangeDetails = false)
        {
            var current = await _db.GetCustomerByGuidAsync(id);
            if (current is null)
                return ApiResponse.Fail("Customer not found.");

            static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            string? Cur(string key) => current.TryGetValue(key, out var v) ? Clean(v?.ToString()) : null;
            static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

            int? curCityId = current.TryGetValue("CityId", out var cc) && cc is not null && int.TryParse(cc.ToString(), out var cci) ? cci : null;
            bool? curActive = current.TryGetValue("IsActive", out var ca) && ca is not null && bool.TryParse(ca.ToString(), out var cab) ? cab : null;
            bool curKeepSeparate = CurrentKeepInvoicesSeparate(current);   // combined invoices (CMB 2.8)

            request.FirstName = Clean(request.FirstName) ?? string.Empty;
            request.Email = Clean(request.Email) ?? string.Empty;

            if (!canChangeDetails)
            {
                // Booking form: fill in what is missing, nothing else.
                var changesExisting =
                       (Clean(request.FirstName) is { } fn && Cur("FirstName") is { } cfn && !Same(fn, cfn))
                    || (Clean(request.LastName) is { } ln && Cur("LastName") is { } cln && !Same(ln, cln))
                    || (Clean(request.Email) is { } em && Cur("Email") is { } cem && !Same(em, cem))
                    || (Clean(request.PhoneNumber) is { } ph && Cur("PhoneNumber") is { } cph && !Same(ph, cph))
                    || (Clean(request.CnicOrPassport) is { } cn && Cur("CnicOrPassport") is { } ccn && !Same(cn, ccn))
                    || (Clean(request.Address) is { } ad && Cur("Address") is { } cad && !Same(ad, cad))
                    || (Clean(request.Company) is { } co && Cur("Company") is { } cco && !Same(co, cco))
                    || (Clean(request.Ntn) is { } nt && Cur("NTN") is { } cnt && !Same(nt, cnt))
                    || (Clean(request.SecpRegistrationNo) is { } se && Cur("SecpRegistrationNo") is { } cse && !Same(se, cse))
                    || (Clean(request.Notes) is { } no && Cur("Notes") is { } cno && !Same(no, cno))
                    || (request.CityId is { } ci && curCityId is { } cci2 && ci != cci2)
                    || (request.IsActive is { } ia && curActive is { } cia && ia != cia)
                    || (request.KeepInvoicesSeparate is { } ks && ks != curKeepSeparate);
                if (changesExisting)
                    return ApiResponse.Fail(OnlySuperAdminMessage);

                request = new CustomerRequest
                {
                    FirstName = Cur("FirstName") is null ? request.FirstName : string.Empty,
                    LastName = Cur("LastName") is null ? Clean(request.LastName) : null,
                    Email = Cur("Email") is null ? request.Email : string.Empty,
                    PhoneNumber = Cur("PhoneNumber") is null ? Clean(request.PhoneNumber) : null,
                    CnicOrPassport = Cur("CnicOrPassport") is null ? Clean(request.CnicOrPassport) : null,
                    Address = Cur("Address") is null ? Clean(request.Address) : null,
                    Company = Cur("Company") is null ? Clean(request.Company) : null,
                    Ntn = Cur("NTN") is null ? Clean(request.Ntn) : null,
                    SecpRegistrationNo = Cur("SecpRegistrationNo") is null ? Clean(request.SecpRegistrationNo) : null,
                    Notes = Cur("Notes") is null ? Clean(request.Notes) : null,
                    CityId = curCityId is null ? request.CityId : null,
                    CustomerType = request.CustomerType,
                };
            }

            var ntnErr = ValidateCompanyNtn(request);
            if (ntnErr is not null)
                return ApiResponse.Fail(ntnErr);

            var isCompany = IsCompanyCustomer(request.CustomerType);
            if (!isCompany)
            {
                var cnicErr = Cnic.Validate(request.CnicOrPassport);
                if (cnicErr is not null)
                    return ApiResponse.Fail(cnicErr);
            }

            var phoneErr = Phone.Validate(request.PhoneNumber);
            if (phoneErr is not null)
                return ApiResponse.Fail(phoneErr);

            string? companyValue = ResolveCompany(request.CustomerType, request.Company);

            var newFirstName = Clean(request.FirstName);
            var newEmail = Clean(request.Email);
            var oldEmail = Cur("Email");
            var emailChanged = newEmail is not null && !Same(newEmail, oldEmail);
            var customerId = current.TryGetValue("Id", out var cid) && cid is not null && int.TryParse(cid.ToString(), out var cidv) ? cidv : 0;

            if (emailChanged && customerId > 0)
            {
                bool inUse;
                try { inUse = await _db.CustomerEmailInUseAsync(customerId, newEmail!); }
                catch (Exception) { return ApiResponse.Fail(SyncDbUpdateMessage); }
                if (inUse)
                    return ApiResponse.Fail($"The email {newEmail} is already used by another customer or user.");
            }

            // Combined invoices (CMB 2.8): sent only when it changes, so the form saving the current value works before CMB_44.
            bool? keepSeparate = request.KeepInvoicesSeparate is { } k && k != curKeepSeparate ? k : null;
            IDictionary<string, object?>? updated;
            try
            {
                updated = await _db.UpdateCustomerAsync(id, newFirstName, request.LastName, newEmail,
                    request.PhoneNumber, request.CnicOrPassport, request.Address,
                    request.CityId, request.Notes, request.IsActive, companyValue,
                    request.Ntn, request.SecpRegistrationNo, keepSeparate);
            }
            catch (WorkNest.Application.Services.CombinedInvoices.CustomerOptionMissingException ex)
            {
                return ApiResponse.Fail(ex.Message);
            }
            if (updated is null)
                return ApiResponse.Fail("Customer not found or update failed.");

            // Keep linked user account in sync so email/phone upsert lookups (SyncUserAsync)
            // do not miss the existing user record and create a duplicate user account.
            if (updated.TryGetValue("UserId", out var uidObj) && uidObj != null && int.TryParse(uidObj.ToString(), out var userId) && userId > 0)
            {
                var fullName = newFirstName is null ? null : PersonName.Join(newFirstName, request.LastName);
                await _db.UpdateUserAsync(userId, fullName, request.PhoneNumber, null, request.CityId, request.Address, request.CnicOrPassport, null, null, null, newEmail);
            }

            // Every booking, unsent email and inquiry of this customer follows the change.
            if (customerId > 0)
            {
                try
                {
                    var bookings = await _db.SyncCustomerDetailsAsync(customerId, emailChanged ? oldEmail : null);
                    if (canChangeDetails)
                        return ApiResponse.Ok(updated, bookings > 0
                            ? $"Customer updated. Details updated on {bookings} booking record{(bookings == 1 ? "" : "s")}."
                            : "Customer updated successfully.");
                }
                catch (Exception)
                {
                    return ApiResponse.Ok(updated, $"Customer updated, but their bookings still show the old details. {SyncDbUpdateMessage}, then save again.");
                }
            }
            return ApiResponse.Ok(updated, "Customer updated successfully.");
        }

        public async Task<ApiResponse> DeleteCustomerAsync(string id)
        {
            await _db.DeleteCustomerAsync(id);
            return ApiResponse.Ok("Customer deleted.");
        }
    }
}
