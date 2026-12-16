using WorkNest.Common.Responses;

namespace WorkNest.Application.DTOs.Customer
{
    /// <summary>GET api/customer/{id}/overview: the HTTP status (200 / 404 / 503) and the ApiResponse body.</summary>
    public sealed record CustomerOverviewResult(int StatusCode, ApiResponse Response);

    public class CustomerRequest
    {
        public string FirstName { get; set; } = string.Empty;
        public string? LastName { get; set; }
        public string? CustomerType { get; set; } // "Individual" or "Company" / "Business"
        public string? Company { get; set; }
        public string Email { get; set; } = string.Empty;
        public string? PhoneNumber { get; set; }
        public string? CnicOrPassport { get; set; }
        public string? Address { get; set; }
        public int? CityId { get; set; }
        public string? Notes { get; set; }
        public bool? IsActive { get; set; }
        public string? Ntn { get; set; }
        public string? SecpRegistrationNo { get; set; }
        public string? CustomerTypeId { get; set; }
        public int? CountryId { get; set; }
        public string? IdentificationDocumentTypeId { get; set; }
        /// <summary>
        /// Update only (combined invoices, CMB 2.8): true = this customer's monthly invoices are never combined, one per booking.
        /// Null = unchanged. Only staff who may change customer details can change it; it is sent to the database only when it changes.
        /// </summary>
        public bool? KeepInvoicesSeparate { get; set; }
        /// <summary>
        /// Create only: staff saw the possible duplicates (CUS_04) and confirm this is a different person. False (the default)
        /// = a create that matches an existing customer on phone, CNIC, NTN, name or company is refused with the matches.
        /// </summary>
        public bool IgnorePossibleDuplicates { get; set; }
    }

    /// <summary>What a new customer is compared on (dbo.WN_Customers_FindPossibleDuplicates, CUS_04).</summary>
    public sealed record CustomerDuplicateQuery(
        string? Phone, string? Cnic, string? Ntn, string? FirstName, string? LastName, string? Company, int? ExcludeCustomerId = null);

    /// <summary>
    /// POST api/customer refused because the customer probably exists already: data of the failed response.
    /// Each match has the columns of a customer search row (Id, IdGUID, Code, FullName, Company, Email, PhoneNumber, ...)
    /// plus UserId and MatchedOn ("phone,name": what is the same).
    /// </summary>
    public sealed class PossibleDuplicateCustomers
    {
        public IReadOnlyList<IDictionary<string, object?>> PossibleDuplicates { get; init; } = Array.Empty<IDictionary<string, object?>>();
    }
}
