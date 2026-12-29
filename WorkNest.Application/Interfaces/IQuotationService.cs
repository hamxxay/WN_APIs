using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Interfaces
{
    public interface IQuotationService
    {
        Task<QuotationResponse> CreateQuotationAsync(QuotationRequest request, int? createdById);
        Task<QuotationResponse?> GetQuotationByIdAsync(int id);
        Task<(IEnumerable<QuotationResponse> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId = null);
        Task<IEnumerable<QuotationResponse>> GetQuotationHistoryAsync(int customerId, int spaceId);
        Task<IEnumerable<QuotationResponse>> GetQuotationsByCustomerAsync(int customerId);
        /// <summary>A customer's quotations; limit null / &lt; 1 = all. sentToCustomerOnly: only those sent to the customer. Total = before paging.</summary>
        Task<(IEnumerable<QuotationResponse> Items, int Total)> GetQuotationsByCustomerPageAsync(int customerId, int? page, int? limit, bool sentToCustomerOnly = false);
        Task<IDictionary<string, object?>> ConvertQuotationToBookingAsync(int quotationId, int? createdById);
        /// <summary>
        /// A multi-room quotation (DiscountMode set) is signed and converted to one booking only once the booking scripts (MRQ_03 to MRQ_14) have run:
        /// until then throws <see cref="WorkNest.Application.Helpers.MultiRoomNotAvailableException"/> (400) with
        /// <see cref="WorkNest.Application.Helpers.MultiRoomBooking.NotSetUpMessage"/>. A single-room quotation (or before MRQ_01) passes without reading the booking rooms.
        /// </summary>
        Task EnsureMultiRoomBookableAsync(int quotationId);
        /// <summary>The room names of a stored multi-room quotation in sort order ("Room 101, Room 204"); null for a single-room quotation or before MRQ_01.</summary>
        Task<string?> GetRoomsLabelAsync(int quotationId);
        Task SendQuotationEmailAsync(int quotationId, string? overrideEmail);
        Task<QuotationResponse> AcceptQuotationAsync(int quotationId, int version, int customerId, string? note, int? userId, string? enteredByStaff = null);
        Task<QuotationResponse> DeclineQuotationAsync(int quotationId, int version, int customerId, string note, int? userId, string? enteredByStaff = null);
        /// <summary>request null = a copy of the source version; with the staff form = the new version is built from the form.</summary>
        Task<QuotationResponse> CreateNewVersionAsync(int quotationId, int? createdById, QuotationRequest? request = null);
        Task<IEnumerable<QuotationResponse>> GetVersionsAsync(int quotationId);
        /// <param name="locationIds">Only quotations of these locations (location-bound staff); null = all.</param>
        Task<IEnumerable<QuotationActivityDto>> GetActivitiesAsync(int? quotationId, int limit, IReadOnlyCollection<int>? locationIds = null);
        /// <param name="locationIds">Only quotations of these locations (location-bound staff); null = all.</param>
        Task<(IEnumerable<QuotationResponseItemDto> Rows, int Total)> GetQuotationResponsesAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds = null);
        Task SendQuotationAsync(int quotationId, int? userId);
        /// <summary>The highest manual discount percentage the offering type allows for this quotation (same cap logic as create); null = no cap row.</summary>
        Task<decimal?> GetDiscountCapPercentAsync(int quotationId);
        /// <summary>
        /// The sales manager's edit before approving: type + value within the cap, amounts and deposit recomputed, offer snapshot kept.
        /// Returns the discount before / after as history labels. <see cref="WorkNest.Application.Interfaces.QuotationApprovalRuleException"/> (400) when over the cap.
        /// </summary>
        /// <remarks>A multi-room quotation: Total mode changes the % on the total (an amount = its share of the monthly total); PerRoom mode changes the room <paramref name="roomSpaceId"/> (required).</remarks>
        Task<(string From, string To, bool Changed)> ApplyDiscountEditAsync(int quotationId, string discountType, decimal discountValue, int? byUserId, int? roomSpaceId = null);
        /// <summary>True once the script CQ_01 has run.</summary>
        Task<bool> IsRentScheduleSetUpAsync();
        /// <summary>The table for the staff form (default rows, or the user's rows validated). <see cref="RentScheduleNotSetUpException"/> before the script; ArgumentException (400) for bad input.</summary>
        Task<WorkNest.Application.DTOs.Quotation.RentScheduleDto> PreviewScheduleAsync(WorkNest.Application.DTOs.Quotation.SchedulePreviewRequest request);
        /// <summary>A multi-room form (2+ rooms): the combined table and each room's table, priced exactly as saving would; nothing is saved.</summary>
        Task<WorkNest.Application.DTOs.Quotation.MultiRoomPreviewDto> PreviewMultiRoomAsync(WorkNest.Application.DTOs.Quotation.SchedulePreviewRequest request);
        /// <summary>The sales manager's edit of the table before approving: validated against the quoted months, refused once the quotation was sent. Returns the plain-English list of changes (empty = none).</summary>
        /// <summary>Throws (rule error) when the quotation's saved rent schedule is over its whole-contract discount cap.</summary>
        Task EnsureScheduleWithinCapAsync(int quotationId);
        /// <remarks>A multi-room quotation: Total mode takes the combined table's rows (a % per month, for every room); PerRoom mode takes the rows of the room <paramref name="roomSpaceId"/> (required).</remarks>
        Task<(bool Changed, string Summary)> ApplyScheduleEditAsync(int quotationId, IReadOnlyList<WorkNest.Application.DTOs.Quotation.ScheduleInputRow> rows, int? byUserId, int? roomSpaceId = null);
        Task<IEnumerable<OfferingTypeDto>> GetOfferingTypesAsync(bool? activeOnly = null, int? locationId = null);
    }
}
