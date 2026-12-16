using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.DTOs.SpaceConfig;
using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.DTOs.Dashboard;

namespace WorkNest.Application.Interfaces
{
    public interface IDbRepository
    {
        // --- Sales Tax Invoice ---
        Task<CustomerSTInvoiceDto?> GetCustomerSTInvoiceByPublicIdAsync(Guid publicId);
        Task<Guid?> GetSTInvoicePublicIdByInvoiceIdAsync(int invoiceId);
        // --- User ---
        Task<(int? Id, string? PublicId)> SyncUserAsync(string email, string? name, string? phone, string? passwordHash = null, int? roleId = null, int? companyId = null);
        Task<(int? Id, string? PublicId)> GetUserIdByEmailAsync(string email);
        Task<IDictionary<string, object?>?> GetUserByEmailAsync(string email);
        Task<IDictionary<string, object?>?> GetUserByIdAsync(int id);
        Task<IDictionary<string, object?>?> GetUserByPublicIdAsync(Guid publicId);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetUsersAsync(int page, int limit, string? search, int? locationId = null);
        Task<Dictionary<int, (int? ManagerId, string? ManagerName)>> GetUserManagerMapAsync(IEnumerable<int> userIds);
        Task<List<WorkNest.Application.DTOs.User.EligibleManagerDto>> GetEligibleManagersAsync(IReadOnlyCollection<int> locationIds);
        Task<IEnumerable<IDictionary<string, object?>>> GetUserHistoryAsync(int userId);
        /// <summary>Payments of the user's bookings (on the booking or one of its invoices), newest first.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetUserPaymentHistoryAsync(int userId);
        Task<(int? Id, string? PublicId)> CreateUserAsync(string email, string? passwordHash, string? name, string? phone, int? roleId, int? companyId, int? cityId, string? address, string? cnic, string? avatarUrl, string? notes, int? createdById, int? locationId = null, int? managerId = null, IReadOnlyCollection<int>? locationIds = null);
        Task UpdateUserAsync(int id, string? name, string? phone, int? companyId, int? cityId, string? address, string? cnic, string? avatarUrl, string? notes, int? locationId = null, string? email = null,
            int? managerId = null, bool managerIdSpecified = false, IReadOnlyCollection<int>? locationIds = null, bool locationIdsSpecified = false, bool locationIdSpecified = false);
        /// <summary>Sets the user's WorkNest password (dbo.WN_Users_SetPassword, PW_01): rows changed, or null when that procedure is not on the database yet.</summary>
        Task<int?> SetUserPasswordAsync(int id, string password);
        Task DeleteUserAsync(int id);
        Task SetUserStatusAsync(int id, bool isActive);
        Task SetUserRoleAsync(int id, int roleId);
        Task SetUserRoleAndLocationAsync(int id, int roleId, int? locationId, int? managerId = null, bool managerIdSpecified = false,
            IReadOnlyCollection<int>? locationIds = null, bool locationIdsSpecified = false, bool locationIdSpecified = true);
        Task<(int? Id, bool IsActive)?> CheckUserEmailStatusAsync(string email);
        /// <summary>
        /// The WN_Users row with this email whether it is active or not (an active one first): Id, IsActive and the stored
        /// password, for the sign-in checks (WN_Users_GetByEmail only returns active rows). Null when there is none.
        /// </summary>
        Task<WorkNest.Application.DTOs.Auth.UserSignInStatus?> GetUserSignInStatusAsync(string email);

        // --- Space ---
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetSpacesAsync(int page, int limit, string? search);
        Task<IDictionary<string, object?>?> GetSpaceSummaryAsync(int id);
        /// <summary>includeOccupied (QA_03): every active, priced space with OccupiedNow; false = spaces free right now (as before).</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesAsync(string? shiftType = "24_7", bool includeOccupied = false);
        Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesByTypeAsync(int spaceTypeId, DateTime startOn, DateTime endOn, string? shiftType = "24_7");
        Task<IEnumerable<IDictionary<string, object?>>> GetAvailabilityCountsAsync(string? shiftType = "24_7");
        Task<(int? Id, string? PublicId)> InsertSpaceAsync(string name, int locationId, int spaceTypeId, string? code, string? description, int? floorId, string? imageUrl, int capacity, int? createdById, decimal? price = null, byte? billingPeriodId = null);
        Task UpdateSpaceAsync(int id, string? name, int? locationId, int? spaceTypeId, string? code, string? description, int? floorId, string? imageUrl, int? capacity, int? updatedById, decimal? price = null, byte? billingPeriodId = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetBillingPeriodsAsync();
        Task DeleteSpaceAsync(int id);

        // --- Booking ---
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId = null);
        Task<IDictionary<string, object?>?> GetBookingByPublicIdAsync(Guid publicId, string? userEmail = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetMyBookingsAsync(string userEmail);
        Task<IEnumerable<IDictionary<string, object?>>> GetRecentBookingsAsync(int top = 10);
        Task<IEnumerable<IDictionary<string, object?>>> GetBookingCalendarAsync(int spaceId, int year, int month);
        Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesForBookingAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int? capacity = null, string? shiftType = "24_7");
        Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesForReassignmentAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int excludeBookingId, string? shiftType = "24_7");
        Task<IEnumerable<IDictionary<string, object?>>> GetSmartAvailableSpacesAsync(string categoryCode, DateTime startOn, DateTime endOn, int? capacity = null, string? shiftType = "24_7", int? locationId = null);
        Task<IDictionary<string, object?>> InsertBookingAsync(int userId, int spaceId, int pricingId, DateTime startOn, DateTime endOn, string? notes, int? createdById, string? userEmail, string? customerEmail = null, string? customerFirstName = null, string? customerLastName = null, string? customerPhone = null, string? customerCnic = null, string? customerAddress = null, int? customerCityId = null, string? customerNotes = null, decimal discountPercentage = 0, string discountType = "Percentage", decimal discountValue = 0, decimal? securityDepositOverride = null, int? floorId = null, int? billingPeriodMonths = null, int? securityDepositMonths = null, int? advanceRentMonths = null, string? shiftType = "24_7", int? capacity = null, decimal? perSeatBasePrice = null, bool sendWhtInvoice = false, decimal? whtRate = null, OfferDto? offer = null, int offerSeats = 1);
        Task<IDictionary<string, object?>> InsertSmartBookingAsync(string userEmail, string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? notes, int? createdById, string? customerEmail = null, string? customerFirstName = null, string? customerLastName = null, string? customerPhone = null, string? customerCnic = null, string? customerAddress = null, int? customerCityId = null, string? customerNotes = null, string? shiftType = "24_7", int? locationId = null);
        Task UpdateBookingAsync(int id, DateTime? startOn, DateTime? endOn, string? notes, int? updatedById);
        /// <summary>
        /// Sets a booking's Security Deposit (Months) and recomputes its stored deposit (dbo.WN_Bookings_UpdateSecurityDeposit,
        /// SD_01). Returns SecurityDepositMonths / SecurityDepositRequired, or ErrorMessage when refused; an empty result
        /// while the procedure is not installed yet (the months are then ignored, as before).
        /// </summary>
        Task<IDictionary<string, object?>> UpdateBookingSecurityDepositAsync(int id, int securityDepositMonths, int? updatedById);
        Task UpdateBookingStatusAsync(int id, byte statusId, int? updatedById);
        /// <summary>The booking statuses of dbo.WN_BookingStatuses (Id, Code), the only ones a booking may have.</summary>
        Task<IReadOnlyList<(int Id, string Code)>> GetBookingStatusesDbAsync();
        /// <summary>Signed agreement: agreement SignedDate, booking date and challan dates follow the agreement's date.</summary>
        Task ApplyAgreementSignedDateDbAsync(int agreementId, int? bookingId, DateTime signedDate);
        /// <summary>One booking in the same shape as a bookings-list row (WN_vw_BookingSummary).</summary>
        Task<IDictionary<string, object?>?> GetBookingSummaryRowDbAsync(int bookingId);
        /// <summary>True when the invoice / booking belongs to the user with this email (customer self-service checks).</summary>
        Task<bool> IsInvoiceOwnedByDbAsync(int invoiceId, string email);
        Task<bool> IsBookingOwnedByDbAsync(int bookingId, string email);
        /// <summary>
        /// The signed-in customer's invoices (GET api/invoice/my): every WN_Invoices row whose user (the invoice's, else
        /// its booking's) has this email — the same owner rule as IsInvoiceOwnedByDbAsync, so each one's PDF opens.
        /// </summary>
        Task<List<IDictionary<string, object?>>> GetMyInvoicesDbAsync(string email);
        /// <summary>
        /// Open door-access suspensions in force on <paramref name="today"/> (WN_HIK_BookingAccessSuspensions: not
        /// resolved, no temporary access running) for these bookings. Empty when the table is not installed.
        /// </summary>
        Task<IDictionary<int, BookingAccessSuspensionInfo>> GetOpenAccessSuspensionsDbAsync(IEnumerable<int> bookingIds, DateTime today);
        /// <summary>Of these invoices, the combined ones and their bookings in order (step 3.6); empty before CMB_01 / CMB_45.</summary>
        Task<IDictionary<int, IReadOnlyList<CombinedInvoiceBooking>>> GetCombinedInvoiceBookingsDbAsync(IEnumerable<int> invoiceIds);
        /// <summary>For a customer's own cancel: the booking's status id and whether any payment is recorded on it. Null when it is not this user's booking.</summary>
        Task<(int StatusId, bool HasPayment)?> GetBookingCancelCheckDbAsync(int bookingId, string email);
        /// <summary>Amount recorded as paid per booking (same rule as the cancel check). Key = booking id.</summary>
        Task<IDictionary<int, decimal>> GetBookingPaidAmountsDbAsync(IEnumerable<int> bookingIds);
        /// <summary>Agreements of one customer (via the quotation's CustomerId), newest first.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetCustomerAgreementsDbAsync(int customerId);
        /// <summary>Set WN_Agreements.Status (and optionally the proposed SignedDate) on an agreement with no booking yet.</summary>
        Task SetAgreementStatusDbAsync(int agreementId, string status, DateTime? signedDate = null);
        /// <summary>
        /// Email Sending was off: the agreement e-mail waits in Pending emails as <paramref name="outboxId"/>. Sets the agreement
        /// to EmailHeld ("Email switched off") and remembers that e-mail, so WN_EmailOutbox_Finish sets it back to AgreementSent
        /// once the e-mail goes out
        /// (AGR_05), or to EmailDiscarded ("Email discarded") when it is discarded (AGR_06). Before AGR_04 only the status is set.
        /// </summary>
        Task MarkAgreementEmailHeldDbAsync(int agreementId, int outboxId);
        /// <summary>Pending bookings whose first (non-cancelled) invoice is Paid.</summary>
        Task<List<int>> GetPendingBookingsWithPaidFirstInvoiceDbAsync(IEnumerable<int> pendingStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds);
        Task CancelBookingAsync(int id, string? userEmail, string? cancelReason, int? updatedById);
        Task ReassignBookingAsync(int id, int newSpaceId, int newPricingId, string? userEmail, int? updatedById);

        // --- Quotation ---
        Task<IDictionary<string, object?>> InsertQuotationAsync(
            string quotationNumber,
            DateTime validUntil,
            int? customerId,
            int? spaceId,
            DateTime startDateTime,
            DateTime endDateTime,
            decimal subtotalAmount,
            decimal discountPercentage,
            string? remarks = null,
            int? createdById = null,
            string discountType = "Percentage",
            decimal discountValue = 0,
            decimal? securityDepositOverride = null,
            int? floorId = null,
            int? billingPeriodMonths = null,
            decimal? perSeatBasePrice = null,
            int? capacity = null,
            decimal? monthlyBasePrice = null,
            decimal? maxDiscountPercent = null,
            int? securityDepositMonths = null,
            decimal? securityDeposit = null,
            string? offeringType = null,
            decimal? withholdingTaxRate = null,
            bool? sendWhtInvoice = null,
            OfferSnapshot? offerSnapshot = null
        );
        Task<IEnumerable<IDictionary<string, object?>>> GetOfferingTypesAsync(bool? activeOnly = null, int? locationId = null);
        Task<IDictionary<string, object?>?> GetQuotationByIdAsync(
            int quotationId,
            string? userEmail = null
        );

        Task<IEnumerable<IDictionary<string, object?>>> GetQuotationDetailsAsync(
            int quotationId
        );

        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetQuotationResponsesAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds = null);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetQuotationsAsync(
            int page,
            int limit,
            string? search,
            int? locationId = null
        );

        Task<IEnumerable<IDictionary<string, object?>>> GetQuotationHistoryAsync(
            int quotationId,
            string? userEmail = null
        );
        Task<IEnumerable<IDictionary<string, object?>>> GetQuotationsByCustomerAsync(int customerId);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerQuotationsAsync(int customerId, int page, int limit, string? status);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerInvoicesDbAsync(int customerId, int userId, int page, int limit, int? statusId, int? bookingId = null);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerAttendantsPaginatedDbAsync(int customerId, int page, int limit);
        Task<bool> CheckBookingOwnershipAsync(int bookingId, int customerId, int userId);
        Task<IDictionary<string, object?>> ConvertQuotationToBookingAsync(
            int quotationId,
            int? createdById
        );
        Task<IDictionary<string, object?>> AcceptQuotationAsync(int quotationId, int version, int customerId, string? note, int? userId);
        Task<IDictionary<string, object?>> DeclineQuotationAsync(int quotationId, int version, int customerId, string note, int? userId);
        Task<IDictionary<string, object?>> CreateQuotationNewVersionAsync(int quotationId, int? createdById);
        /// <summary>The next version number of the quotation number the given quotation belongs to.</summary>
        Task<int> GetNextQuotationVersionAsync(int quotationId);
        /// <summary>A quotation just inserted from the staff form becomes version N of its number, as a Draft.</summary>
        Task MarkQuotationAsNewVersionAsync(int quotationId, int version);
        Task<IEnumerable<IDictionary<string, object?>>> GetQuotationVersionsAsync(int quotationId);
        Task<IEnumerable<IDictionary<string, object?>>> GetQuotationActivitiesAsync(int? quotationId, int limit, IReadOnlyCollection<int>? locationIds = null);
        Task SendQuotationStatusAsync(int quotationId, string status, int? userId);
        // --- Payment ---
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetPaymentsAsync(int page, int limit, string? search);
        Task<IDictionary<string, object?>?> GetPaymentSummaryAsync(int id);
        Task<IEnumerable<IDictionary<string, object?>>> GetMyPaymentsAsync(string userEmail);
        /// <summary>
        /// The booking's newest invoice still to pay (approved or needing no approval, not deleted / cancelled, net due after
        /// WHT and payments above 0), for its One Bill number; null when there is none.
        /// </summary>
        Task<(int InvoiceId, string? InvoiceNumber, decimal AmountDue, DateTime? DueOn)?> GetBookingOpenInvoiceDbAsync(int bookingId);
        Task UpdatePaymentStatusAsync(int id, byte statusId, int? updatedById);
        Task DeletePaymentAsync(int id);

        // --- Membership ---
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetMembershipsAsync(int page, int limit, string? search);
        Task<IDictionary<string, object?>?> GetMembershipSummaryAsync(int id);
        Task<IDictionary<string, object?>> InsertMembershipAsync(int userId, int planId, DateTime startOn, DateTime? endOn, bool autoRenew, string? notes, int? createdById);
        Task UpdateMembershipStatusAsync(int id, byte statusId, int? updatedById);
        Task DeleteMembershipAsync(int id);

        // --- PricingPlan ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllPricingPlansAsync();
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetPricingPlansAsync(int page, int limit);
        Task<IDictionary<string, object?>?> GetPricingPlanSummaryAsync(int id);
        Task<(int? Id, string? PublicId)> InsertPricingPlanAsync(string name, string? description, byte billingPeriodId, decimal price, int? includesHours, string currencyCode, int? createdById);
        Task UpdatePricingPlanAsync(int id, string? name, string? description, byte? billingPeriodId, decimal? price, int? includesHours, string? currencyCode);
        Task DeletePricingPlanAsync(int id);

        // --- PlanFeature ---
        Task<IEnumerable<IDictionary<string, object?>>> GetPlanFeaturesByPlanIdAsync(int planId);
        Task<(int? Id, string? PublicId)> InsertPlanFeatureAsync(int planId, string featureName, string? featureValue, short sortOrder);
        Task UpdatePlanFeatureAsync(int id, string? featureName, string? featureValue, short? sortOrder);
        Task DeletePlanFeatureAsync(int id);

        // --- Location ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllLocationsAsync();
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetLocationsAsync(int page, int limit, string? search);
        Task<(int? Id, string? PublicId)> InsertLocationAsync(int branchId, string name, string? address, int cityId, string? openingTime, string? closingTime, decimal? latitude, decimal? longitude, int? createdById);
        Task UpdateLocationAsync(int id, string? name, string? address, int? cityId, string? openingTime, string? closingTime, decimal? latitude, decimal? longitude);
        Task DeleteLocationAsync(int id);

        // --- Branch ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllBranchesAsync();
        Task<IEnumerable<IDictionary<string, object?>>> GetAllCompaniesAsync();
        Task<IEnumerable<IDictionary<string, object?>>> GetAllCitiesAsync();

        // --- Floor ---
        Task<IEnumerable<IDictionary<string, object?>>> GetFloorsAsync(int? locationId);
        Task<int?> InsertFloorAsync(int locationId, string name, short floorNumber, int? createdById);

        // --- Space ---
        // Space types per location (P1_02..P1_04): locationId null = every location (lists) / location 1 (insert) / the
        // type's own location (update). Before those scripts the procedures have no @LocationId: the calls work as before
        // (rows without LocationId). A procedure rule (THROW 50000) throws SpaceTypeRuleException with its message.
        Task<IEnumerable<IDictionary<string, object?>>> GetAllSpaceTypesAsync(int? locationId = null);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetSpaceTypesAsync(int page, int limit, int? locationId = null);
        Task<(int? Id, string? PublicId, int? LocationId)> InsertSpaceTypeAsync(string name, string? description, byte? categoryId, short? capacity, bool hourlyAllowed, int? accountReceivableId, int? rentAccountId, int? servicesIncomeId, int? salesTaxId, int? securityReceivedId, int? createdById, int? locationId = null);
        Task UpdateSpaceTypeAsync(int id, string? name, string? description, byte? categoryId, short? capacity, bool? hourlyAllowed, int? accountReceivableId, int? rentAccountId, int? servicesIncomeId, int? salesTaxId, int? securityReceivedId, int? updatedById, int? locationId = null);
        Task DeleteSpaceTypeAsync(int id);
        /// <summary>dbo.WN_SpaceCategories (Id, Code, Label), by Label.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetSpaceCategoriesAsync();

        // --- Space ---
        Task<IEnumerable<IDictionary<string, object?>>> GetSpaceConfigAsync();
        Task<IEnumerable<IDictionary<string, object?>>> GetSpaceConfigV2Async(int? companyId, int? branchId, int? locationId);
        Task<int> InsertSpaceConfigV2Async(SpaceConfigV2Request req, string? createdBy);
        Task UpdateSpaceConfigV2Async(int id, SpaceConfigV2Request req, string? updatedBy);
        Task DeleteSpaceConfigV2Async(int id);
        Task<decimal> GetSecurityDepositAsync(string category);
        Task UpdateSpaceConfigAsync(string category, string? updatedBy, int? totalSpaces, string? defaultCapacities, string? openingTime, string? closingTime, decimal? securityDeposit, decimal? price = null, byte? billingPeriodId = null);
        Task<IDictionary<string, object?>> GenerateSpaceInventoryAsync(int locationId, int spaceTypeId, string codePrefix, int minCode, int totalSpaces);
        Task<IEnumerable<IDictionary<string, object?>>> GetSpaceStatusForConfigAsync(int configId);
        Task<(List<string> Deleted, List<string> Blocked)> DeleteSpacesFromConfigAsync(int configId, string? spaceGuids);
        Task<IDictionary<string, object?>?> GetActivePricingForSpaceAsync(int spaceId);
        /// <summary>The space's WN_SpaceConfig row (PricePerHour / PricePerDay / PricePerMonth / SecurityDeposit): its location + space type, else a space type of the same category at that location (PRC_02). Null when none.</summary>
        Task<IDictionary<string, object?>?> GetSpaceConfigPriceAsync(int spaceId);

        // --- Amenity ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllAmenitiesAsync();
        Task<int?> InsertAmenityAsync(string name, string? icon);

        // --- Gallery ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllGalleryImagesAsync(int? locationId);
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetGalleryImagesAsync(int page, int limit, int? locationId);
        Task<(int? Id, string? PublicId)> InsertGalleryImageAsync(int? locationId, int? spaceId, string? title, string? description, string imageUrl, int sortOrder, int? createdById);
        Task UpdateGalleryImageAsync(int id, string? title, string? description, string? imageUrl, int? sortOrder);
        Task DeleteGalleryImageAsync(int id);

        // --- Contact ---
        /// <summary>
        /// Tour inquiries, newest first. Every row has LocationId / LocationName (null = no branch, or BR_01 not run yet).
        /// <paramref name="branch"/>: the branch filter (null / none = every inquiry). Before BR_01 the staff member's own
        /// scope is ignored (everyone sees every inquiry, as before); an asked-for branch filter throws
        /// <see cref="InvalidOperationException"/> (plain-language message), as the Type filter does before CT_01.
        /// </summary>
        /// <paramref name="category"/> (INQ_01): "tour" | "general"; null = every inquiry. Every row has InquiryCategory.
        /// Before INQ_01 (no dbo.WN_Contacts_GetListByCategory) the old list is used for null / "tour" (every inquiry is a
        /// tour inquiry there); "general" returns no rows.
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetContactsAsync(int page, int limit, string? search, string? inquiryType = null,
            WorkNest.Application.Helpers.BranchFilter? branch = null, string? category = null);
        /// <summary>Newest inquiries (with LocationId / LocationName); <paramref name="branch"/> / <paramref name="category"/> as in <see cref="GetContactsAsync"/>.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetRecentContactsAsync(int top, WorkNest.Application.Helpers.BranchFilter? branch = null,
            string? category = null);
        /// <summary><paramref name="locationId"/>: the branch (BR_01); saved without it on a database without BR_01.</summary>
        Task<(int? Id, string? PublicId)> InsertContactAsync(string contactType, int? userId, string name, string email, string? phone, string? message,
            string? inquiryType = null, string? referenceName = null, int? locationId = null);
        /// <summary>
        /// Sets an inquiry's branch (null = none). <paramref name="scopeLocationIds"/> (CSV): location-bound staff's
        /// locations, only inquiries without a branch or of those are changed; null = any. Rows changed (0 = not found /
        /// not theirs), or null when the database update BR_01 has not been run.
        /// </summary>
        Task<int?> UpdateContactLocationAsync(Guid publicId, int? locationId, int? updatedById, string? scopeLocationIds);
        /// <summary>Rows changed (0 = not found), or null when the database update CT_01 has not been run.</summary>
        Task<int?> UpdateContactInquiryTypeAsync(Guid publicId, string inquiryType, string? referenceName, int? updatedById);
        /// <summary>
        /// Sets an inquiry's status. <paramref name="source"/> "contact" / "booktour" (WorkNest.Application.Helpers.InquiryRows):
        /// only that table's row (QA_05); null = the WN_Contacts row with this Id, else the WN_BookTour one (as before).
        /// False (nothing changed) when a source was given but the database does not have QA_05 yet.
        /// </summary>
        Task<bool> UpdateContactStatusAsync(int id, byte statusId, int? updatedById, string? source = null);
        /// <summary>As <see cref="UpdateContactStatusAsync"/>: false (nothing deleted) when a source was given before QA_05.</summary>
        Task<bool> DeleteContactAsync(int id, string? source = null);
        /// <summary>Adds a feedback row to dbo.WN_ContactFeedback (false if the table has not been created yet).</summary>
        Task<bool> InsertContactFeedbackAsync(int contactId, string outcome, string? reason, DateTime? followUpOn, int? quotationId, int? createdById);
        /// <summary>Newest feedback row per inquiry for the given inquiries (empty if the table does not exist).</summary>
        Task<Dictionary<int, IDictionary<string, object?>>> GetLatestContactFeedbackAsync(IEnumerable<int> contactIds);
        /// <summary>Inquiries whose newest feedback is "future prospect" with a follow-up date on or before today.</summary>
        /// <paramref name="locationIds"/>: location-bound staff's locations (their inquiries + those without a branch); null = all.
        /// <summary><paramref name="category"/>: only that inquiry category ("tour" / "general", INQ_01); null = all.</summary>
        Task<List<(int ContactId, DateTime FollowUpOn)>> GetDueContactFollowUpsAsync(DateTime today, IReadOnlyCollection<int>? locationIds = null,
            string? category = null);

        // --- Dashboard ---
        Task<IEnumerable<IEnumerable<IDictionary<string, object?>>>> GetDashboardSummaryAsync();
        /// <summary>Bookings made between two days (inclusive), as the CEO dashboard counts them; null before DASH_NB_01.</summary>
        Task<int?> GetDashboardNewBookingsDbAsync(IReadOnlyCollection<int>? locationIds, DateTime from, DateTime to);

        Task<List<List<IDictionary<string, object?>>>> GetDashboardOverviewDbAsync(IReadOnlyCollection<int>? locationIds, int endingSoonDays,
            IEnumerable<int> openInvoiceStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds, string period = "month", DateTime? businessNow = null,
            DateTime? customFrom = null, DateTime? customTo = null);
        /// <summary>
        /// The spaces behind the overview's Occupancy KPI, same rule (read-only): [0] TotalSpaces (active spaces),
        /// [1] one row per active space with a live booking covering <paramref name="businessNow"/>, sorted by location, then room.
        /// </summary>
        /// <param name="locationIds">Locations to list; null = all locations.</param>
        Task<List<List<IDictionary<string, object?>>>> GetDashboardOccupiedSpacesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow);
        /// <summary>
        /// Security-deposit money received (read-only), see <see cref="WorkNest.Application.DTOs.Dashboard.DashboardSecurityCollectedDto"/>:
        /// [0] one row per receipt / payment with deposit money received in [from, toExclusive) (InPeriod = 1) or in [prevFrom, prevToExclusive)
        /// (InPeriod = 0), newest first; the service totals them. toExclusive null = no end. Location as the overview's invoices
        /// (invoice's own location, else its booking's space); null = all locations.
        /// </summary>
        Task<List<List<IDictionary<string, object?>>>> GetDashboardSecurityCollectedDbAsync(IReadOnlyCollection<int>? locationIds, DateTime from,
            DateTime? toExclusive, DateTime prevFrom, DateTime prevToExclusive);
        /// <summary>Admin sidebar "needs action" counts (one row of scalar counts; null = not available).</summary>
        /// <paramref name="locationIds"/>: location-bound staff's locations (every one they are assigned to) for the items that
        /// have a location (via the space); null = all locations.
        /// <paramref name="branchLocationIds"/>: tour inquiries of these locations + those without a branch (location-bound staff); null = all.
        Task<List<(string Key, string ItemKey)>> GetNavBadgeItemsDbAsync(IReadOnlyCollection<int>? locationIds, IEnumerable<int> openInvoiceStatusIds, DateTime businessToday, DateTime businessNow,
            IReadOnlyCollection<int>? branchLocationIds = null);
        Task<Dictionary<string, HashSet<string>>> GetNavBadgeReadsDbAsync(string userEmail);
        /// <summary>False when the WN_NAV_BadgeReads table has not been created yet.</summary>
        Task<bool> SaveNavBadgeReadsDbAsync(string userEmail, IDictionary<string, List<string>> itemsByRoute);
        Task<(CustomerBalanceSummaryDto Summary, List<CustomerBalanceItemDto> Customers)> GetCustomerBalancesDbAsync(
            int? locationId, string? allowedLocationIds, string? search, bool onlyWithBalance, int top);

        // --- AccountCOA ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllAccountsCoaAsync();
        Task<IDictionary<string, object?>?> GetAccountCoaByIdAsync(int accountId);

        // --- AmountFields ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllAmountFieldsAsync();
        Task UpdateAmountFieldAccountAsync(int id, int? accountId);
        /// <summary>Rows of dbo.WN_WHTaxRate (WN_WHTaxRate_GetList).</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetWhtRateOptionsAsync(bool includeInactive = false);
        /// <summary>WHT value stored on a booking / quotation -> percentage: the WHRate of the WN_WHTaxRate row with that Id,
        /// or the value itself when no row has that Id (older records stored the percentage).</summary>
        Task<decimal> ResolveWhtRatePercentAsync(decimal? value);
        /// <summary>True when <paramref name="value"/> is the Id of an active WN_WHTaxRate row (what new bookings / quotations store).</summary>
        Task<bool> IsActiveWhtTaxRateIdAsync(decimal? value);

        // --- Customer ---
        Task<IEnumerable<IDictionary<string, object?>>> GetAllCustomersAsync(int page, int limit, string? search);
        Task<IEnumerable<IDictionary<string, object?>>> SearchCustomersAsync(string query);
        Task<IDictionary<string, object?>?> GetCustomerByGuidAsync(string guid);
        /// <summary>
        /// Everything around one customer for the CMS customer detail page (dbo.WN_Customers_GetOverview, script
        /// CD_01_customer_detail): [0] summary (no row = no such customer), [1] bookings, [2] fee receipts, [3] payments,
        /// [4] agreements, [5] security deposits, [6] activity timeline. Null when the procedure does not exist yet
        /// (SQL error 2812: CD_01 not run).
        /// </summary>
        Task<List<List<IDictionary<string, object?>>>?> GetCustomerOverviewAsync(int customerId, DateTime bizNow,
            IEnumerable<int> openStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds, int top);
        Task<IDictionary<string, object?>?> GetCustomerByUserIdAsync(int userId);
        Task<IDictionary<string, object?>?> GetCustomerByEmailAsync(string email);
        /// <summary>
        /// Existing customers that are probably the same person (dbo.WN_Customers_FindPossibleDuplicates, CUS_04): same phone,
        /// CNIC, NTN, name or company. Empty = none. Null when the procedure does not exist yet (SQL error 2812: CUS_04 not run).
        /// </summary>
        Task<IReadOnlyList<IDictionary<string, object?>>?> FindPossibleDuplicateCustomersAsync(WorkNest.Application.DTOs.Customer.CustomerDuplicateQuery query);
        Task<IDictionary<string, object?>> CreateCustomerAsync(string firstName, string? lastName, string email, string? phone, string? cnic, string? address, int? cityId, string? notes, string? createdBy, int? userId = null, string? company = null, string? CustomerTypeId = null, int? CountryId = null, string? IdentificationDocumentTypeId = null, string? ntn = null, string? secp = null);
        /// <param name="keepInvoicesSeparate">Combined invoices (CMB_44): null = unchanged. A value needs CMB_44, else <see cref="WorkNest.Application.Services.CombinedInvoices.CustomerOptionMissingException"/> before anything is saved.</param>
        Task<IDictionary<string, object?>?> UpdateCustomerAsync(string guid, string? firstName, string? lastName, string? email, string? phone, string? cnic, string? address, int? cityId, string? notes, bool? isActive, string? company = null, string? ntn = null, string? secp = null, bool? keepInvoicesSeparate = null);
        /// <summary>dbo.WN_Customers_SyncDetails (CUS_03): copies the customer's details to the login, every booking,
        /// unsent emails and inquiries. Returns how many booking rows were updated.</summary>
        Task<int> SyncCustomerDetailsAsync(int customerId, string? oldEmail);
        /// <summary>dbo.WN_Customers_EmailInUse (CUS_03): true when another customer or login has this email.</summary>
        Task<bool> CustomerEmailInUseAsync(int customerId, string email);
        Task DeleteCustomerAsync(string guid);

        // --- Booking ---
        Task<(IDictionary<string, object?>? Header, IEnumerable<IDictionary<string, object?>> Lines)> GetBookingDetailsAsync(string bookingIdentifier, string? userEmail);
        Task<(IDictionary<string, object?>? ChallanHeader, IEnumerable<IDictionary<string, object?>> Lines)> GetChallanWithDetailsAsync(int bookingId);
        /// <summary>GetChallanWithDetailsAsync for several bookings in one round trip (same procedure). Key = booking id.</summary>
        Task<IDictionary<int, (IDictionary<string, object?>? ChallanHeader, IEnumerable<IDictionary<string, object?>> Lines)>> GetChallansWithDetailsAsync(IEnumerable<int> bookingIds);
        // --- AccessCard ---
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAccessCardsAsync(int page, int limit, string? search, int? bookingId, int? customerId, int? spaceId, int? status);
        Task<IDictionary<string, object?>?> GetAccessCardByIdAsync(string id);
        Task<IDictionary<string, object?>> CreateAccessCardAsync(int locationId, int customerId, int bookingId, int spaceId, string? cardNumber, DateTime startDate, DateTime endDate, int status, int? createdById);
        Task UpdateAccessCardAsync(string id, int? locationId, int? customerId, int? bookingId, int? spaceId, string? cardNumber, DateTime? startDate, DateTime? endDate, int? status, int? updatedById);
        Task DeleteAccessCardAsync(string id);
        Task GenerateAccessCardsForBookingDbAsync(int bookingId, int? createdById = null);
        Task InsertQuotationDetailsAsync(int quotationId, IEnumerable<QuotationDetailDto> details, int? createdById);
        Task GenerateBookingMeetingRoomEntitlementsIfPrivateAsync(int bookingId);

        // --- Free meeting-room hours (dbo.WN_MeetingRooms_*, script MR_01_meeting_rooms) ---
        // Each throws MeetingRoomsNotInstalledException while the procedures (or a table they use) are missing.
        /// <summary>The month allowance of the user on <paramref name="date"/>; null = none (creates the month row when missing).</summary>
        Task<IDictionary<string, object?>?> GetMeetingRoomEntitlementDbAsync(int userId, DateTime date);
        /// <summary>Rooms the user may book with free hours on <paramref name="date"/>, and their taken times that day.</summary>
        Task<(List<IDictionary<string, object?>> Rooms, List<IDictionary<string, object?>> Busy)> GetMeetingRoomsForFreeHoursDbAsync(int userId, DateTime date);
        /// <summary>BookingId, BookingPublicId, ChallanNumber, ChallanValidUntil, ErrorMessage (null = booked).</summary>
        Task<IDictionary<string, object?>> BookFreeMeetingRoomDbAsync(int userId, int spaceId, DateTime startOn, int durationHours, string? notes);
        /// <summary>BookingId, Cancelled, NotFound, ErrorMessage.</summary>
        Task<IDictionary<string, object?>> CancelFreeMeetingRoomDbAsync(int bookingId, int userId, string? cancelReason);
        Task<List<IDictionary<string, object?>>> GetMyFreeMeetingRoomsDbAsync(int userId);

        // --- Attendants & Access Control ---
        Task<(int PersonId, Guid PersonGuid)> AddAttendantSpAsync(string name, string email, string phone, string idType, string idNumber, int customerId);
        Task UpdatePersonAsync(int personId, string name, string email, string phone);
        Task<IEnumerable<IDictionary<string, object?>>> GetCustomerAttendantsDbAsync(int customerId);
        Task<IEnumerable<IDictionary<string, object?>>> GetBookingAttendantsDbAsync(int bookingDetailId);
        Task<List<int>> GetUserLocationIdsAsync(int userId);
        /// <summary>
        /// Active roles (Id, RoleName, DisplayName) ordered by Id, from dbo.WN_Roles_GetList (script SM_01); null when
        /// that procedure is not on the database yet.
        /// </summary>
        Task<List<IDictionary<string, object?>>?> GetRolesAsync();
        Task<bool> GetQuotationSendWhtInvoiceAsync(int quotationId);
        /// <summary>The booking's WHT choice: SendWhtInvoice and the WN_WHTaxRate Id (null when not a WHT booking).</summary>
        Task<(bool SendWht, decimal? WhTaxId)> GetBookingWhtAsync(int bookingId);
        /// <summary>Saves the WHT choice made on the Initial Invoice Preview on the booking: a WN_WHTaxRate Id sets
        /// SendWhtInvoice = 1 + that Id; null (standard invoice) sets SendWhtInvoice = 0 and clears the Id.</summary>
        Task SetBookingWhtAsync(int bookingId, decimal? whTaxId);
        Task<Dictionary<int, List<(int Id, string Name)>>> GetUserLocationsMapAsync(IEnumerable<int> userIds);
        Task<bool> SetUserLocationsAsync(int userId, IReadOnlyCollection<int> locationIds, int? actorId);
        Task<int?> GetSpaceLocationIdAsync(int spaceId);
        Task<IEnumerable<IDictionary<string, object?>>> GetActiveAttendantAssignmentCandidatesDbAsync(string email, string idNumber, string phoneKey, string name);
        Task<IDictionary<string, object?>> AssignAttendantToBookingSpAsync(int bookingDetailId, int personId, int customerId, DateTime assignedFrom, bool allowOverCapacity = true);
        Task SoftRemoveAttendantFromBookingDbAsync(int bookingDetailId, int personId);
        Task<int> ToggleAccessStatusSpAsync(int bookingDetailId, int customerId, int? personId, bool isEnabled);
        Task<IEnumerable<IDictionary<string, object?>>> GetAccessStatusExportDbAsync();
        Task<(decimal TaxPercentage, bool TaxApplicable)> GetSupportTaxRateAsync(int? locationId = null, int? spaceId = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetCustomerActiveSpacesDbAsync(int customerId);
        Task<IDictionary<string, object?>?> GetBookingDetailSummaryDbAsync(int bookingDetailId);
        Task<IDictionary<string, object?>> CreateSurchargeInvoiceSpAsync(int bookingDetailId, int personId, int customerId, decimal surchargeAmount, int excessSeatCount);

        // --- Agreements & Lease Templates ---
        Task<int> InsertAgreementDbAsync(int quotationId, int customerId, string entityType, int refundDays, decimal feeAmount, decimal securityDeposit, string? opHours, string? custName, string? custCnic, string? custPhone, string? custAddress, string? compName, string? ntn, string? secp, int? userId, int? templateVersionId = null);
        Task<IDictionary<string, object?>?> GetAgreementByIdDbAsync(int agreementId);
        Task<IDictionary<string, object?>?> GetQuotationLocationAndCompanyDetailsDbAsync(int quotationId);
        /// <summary>
        /// WN_Agreements_GetList. <paramref name="locationIds"/>: only agreements of these locations (plus any without a location);
        /// null = every agreement. Before QA_06 (no @LocationIds yet) the rows are filtered here instead.
        /// </summary>
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAgreementsListDbAsync(int page, int limit, string? search, string? status, IReadOnlyCollection<int>? locationIds = null);
        Task MarkAgreementSignedDbAsync(int agreementId, int? userId);
        Task SetAgreementBookingIdAsync(int agreementId, int bookingId);
        Task UpdateAgreementSignedPdfDbAsync(int agreementId, string signedPdfPath, DateTime uploadedAt);
        Task ClearAgreementSignedPdfDbAsync(int agreementId);
        Task<bool> DeleteAgreementDbAsync(int agreementId);
        Task UpdateCustomerAgreementDetailsDbAsync(int customerId, string? fullName, string? phone, string? cnic, string? address, string? company, string? ntn, string? secp);
        Task UpdateQuotationStatusAsync(int quotationId, string status);
        Task AddQuotationActivityAsync(int quotationId, int version, string activityType, string message, int? userId = null, string? customerNote = null);
        /// <summary>
        /// Agreements still waiting for the customer's signature (Status AgreementSent / EmailFailed / EmailHeld / EmailDiscarded, no booking, no signed copy;
        /// newest agreement per quotation only) with customer email, space name and the count / last date of
        /// 'AgreementReminder' activities logged for the quotation since the agreement was sent.
        /// Pass <paramref name="agreementId"/> to re-check a single agreement.
        /// </summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetAgreementsAwaitingSignatureDbAsync(int? agreementId = null);
        /// <summary>Reminder count and last reminder date (WN_QuotationActivities 'AgreementReminder' since SentDate) per agreement id.</summary>
        Task<IDictionary<int, (int Count, DateTime? LastReminderAt)>> GetAgreementReminderStatsDbAsync(IEnumerable<int> agreementIds);
        /// <summary>
        /// WN_AgreementESignatures (created by Database/Agreements/WN_AgreementESignatures.txt): evidence of a portal e-signature.
        /// Returns false when the table isn't created yet (SQL error 208); the certificate page in the signed PDF is the primary evidence.
        /// </summary>
        Task<bool> InsertAgreementESignatureDbAsync(WorkNest.Application.DTOs.Agreement.AgreementESignatureEvidence evidence);
        /// <summary>Latest e-signature of an agreement; null when there is none or the table isn't created yet.</summary>
        Task<IDictionary<string, object?>?> GetAgreementESignatureDbAsync(int agreementId);

        /// <summary>AGR_02: Installed = false when WN_AgreementProviderSignatures does not exist yet; Row = the WorkNest signature (null when not signed).</summary>
        Task<(bool Installed, IDictionary<string, object?>? Row)> GetAgreementProviderSignatureDbAsync(int agreementId);
        /// <summary>AGR_02: false when the agreement already has a WorkNest signature (unique per agreement); throws when the table is missing.</summary>
        Task<bool> InsertAgreementProviderSignatureDbAsync(int agreementId, int? userId, string? signerName, DateTime signedAt, string? ipAddress, byte[] image);
        /// <summary>AGR_02: WorkNest signer and time per agreement (empty when the table is missing).</summary>
        Task<IDictionary<int, (string? SignerName, DateTime SignedAt)>> GetAgreementProviderSignatureStatsDbAsync(IEnumerable<int> agreementIds);
        /// <summary>Latest e-signature (signer name, signed at) per agreement id; empty when the table isn't created yet.</summary>
        Task<IDictionary<int, (string? SignerName, DateTime SignedAt)>> GetAgreementESignatureStatsDbAsync(IEnumerable<int> agreementIds);
        /// <summary>
        /// Tries to take a SQL Server session app lock (sp_getapplock, no wait). Returns a handle that releases the lock
        /// when disposed, or null when another session already holds it.
        /// </summary>
        Task<IAsyncDisposable?> TryAcquireAppLockDbAsync(string resource);
        Task<IDictionary<string, object?>?> GetActiveLeaseTemplateByNameDbAsync(string name);
        Task<IDictionary<string, object?>> PublishLeaseTemplateDbAsync(string name, string contentHtml, int? createdBy);

        // --- Announcements & Alerts ---
        Task<WorkNest.Application.DTOs.Announcement.AnnouncementDetailDto?> CreateAnnouncementAsync(string title, string body, string type, string targetScope, int? locationId, int? spaceId, IEnumerable<int>? customUserIds, DateTime? scheduledAt, int createdById);
        Task<(IEnumerable<WorkNest.Application.DTOs.Announcement.AnnouncementSummaryDto> Rows, int Total)> GetAnnouncementsAsync(int page = 1, int limit = 20, string? search = null);
        Task<WorkNest.Application.DTOs.Announcement.AnnouncementDetailDto?> GetAnnouncementByIdAsync(Guid id);
        Task<(IEnumerable<WorkNest.Application.DTOs.Announcement.UserAnnouncementDto> Rows, int Total)> GetUserAnnouncementsAsync(int userId, int page = 1, int limit = 20);
        Task<bool> MarkAnnouncementReadAsync(Guid announcementId, int userId);
        Task<IEnumerable<WorkNest.Application.DTOs.Announcement.PendingDeliveryItemDto>> GetPendingAnnouncementDeliveriesAsync(int batchSize = 200);
        Task UpdateAnnouncementDeliveryStatusAsync(long recipientId, string status, int retryCount);
        Task CheckAndUpdateAnnouncementTerminalStatusAsync(Guid announcementId);
        Task RegisterDeviceTokenAsync(int userId, string token, string platform);

        // --- Hikvision Devices & Cache Snapshots ---
        /// <summary>Machines; <paramref name="locationIds"/> limits them to those locations (plus unassigned ones), null = all.</summary>
        Task<IEnumerable<WorkNest.Application.DTOs.HikDevice.HikDeviceDto>> GetHikDevicesAsync(string? location = null, IReadOnlyCollection<int>? locationIds = null);
        /// <summary>Sets the WorkNest location of a machine (null = unassigned). False when the machine or the column doesn't exist.</summary>
        Task<bool> SetHikDeviceLocationDbAsync(int deviceId, int? locationId);
        Task<IEnumerable<(int DeviceId, string? RosterJson)>> GetHikDeviceSnapshotsAsync(string? location = null);
        Task<Dictionary<string, string>> GetHikCnicMapAsync();
        Task<IEnumerable<IDictionary<string, object?>>> GetHikBookedRoomsDbAsync();
        Task<Dictionary<string, string>> GetHikStaffTagMapDbAsync();
        Task<string?> GetHikDeviceSnapshotByIdAsync(int deviceId);
        Task<int> GetNextHikEmployeeNoAsync();

        // --- Hikvision Attendant Enrollment ---
        Task<WorkNest.Application.DTOs.HikDevice.HikAttendantContext?> GetHikAttendantContextDbAsync(int bookingDetailId, int personId);
        Task<IEnumerable<WorkNest.Application.DTOs.HikDevice.HikAttendantContext>> GetHikAttendantContextsDbAsync(int? bookingDetailId, int? personId);
        Task<string> GetOrCreateHikEmployeeNoDbAsync(int personId, int floor = 0);
        Task<string> ReallocateHikEmployeeNoDbAsync(int personId, int floor);
        Task<HashSet<int>> GetHikPendingOpDeviceIdsForEmployeeDbAsync(string employeeNo);
        Task<IEnumerable<WorkNest.Application.DTOs.HikDevice.HikDeviceConnection>> GetHikDeviceConnectionsDbAsync(IEnumerable<int> deviceIds);
        /// <summary>One line in WN_HIK_SyncLog for a door event (e.g. an app unlock); skipped when the table is missing.</summary>
        Task InsertHikDoorLogDbAsync(int deviceId, string action, bool ok, string detail);
        /// <summary>WN_MobileAccessVerifications: the app's Access Request was completed (insert or refresh). False when the table is missing.</summary>
        // Over-capacity requests (WN_AttendantCapacityRequests). Before the table exists: create returns -1, lists are empty.
        /// <summary>New pending request id; 0 if this person already has a pending request for the room; -1 if the table is missing.</summary>
        Task<int> CreateCapacityRequestDbAsync(int bookingDetailId, int personId, int customerId, string requestedByEmail, DateTime atUtc);
        Task<List<IDictionary<string, object?>>> GetCapacityRequestsDbAsync(string? status, int? bookingDetailId, IReadOnlyCollection<int>? locationIds);
        Task<IDictionary<string, object?>?> GetCapacityRequestDbAsync(int id);
        /// <summary>Moves a Pending request to Approved / Rejected / Cancelled; false if it was no longer pending.</summary>
        /// <summary>Puts an Approved request back to Pending (used when the assignment after approval failed).</summary>
        Task ReopenCapacityRequestDbAsync(int id);
        Task<bool> DecideCapacityRequestDbAsync(int id, string status, string decidedByEmail, string? note, DateTime atUtc);

        Task<bool> UpsertMobileAccessVerificationDbAsync(int personId, int? bookingDetailId, string accountEmail, DateTime verifiedAtUtc, DateTime expiresAtUtc);
        /// <summary>Records an app unlock for the person's verification (no-op when the table is missing).</summary>
        Task TouchMobileAccessUnlockDbAsync(int personId, string accountEmail, DateTime atUtc);
        /// <summary>Latest app verification per person (empty when the table is missing).</summary>
        Task<Dictionary<int, WorkNest.Application.DTOs.Attendant.MobileAccessVerificationDto>> GetMobileAccessVerificationsDbAsync(IEnumerable<int> personIds);
        Task<IEnumerable<int>> GetHikEntranceDeviceIdsDbAsync();

        // --- dbo.OrderStatus (status lookup by description) ---
        Task<IReadOnlyDictionary<int, string>> GetOrderStatusesDbAsync();

        /// <summary>Extends a booking's contract end date (dbo.WN_Bookings_Extend); the procedure's validation message is returned as the error.</summary>
        Task<(bool Ok, string? Error)> ExtendBookingDbAsync(int bookingId, DateTime newEndDate, string updatedBy, string? remarks);

        // --- Challan Validity Extension (existing WN_Challan_* procedures) ---
        Task<IDictionary<string, object?>?> SearchChallanDbAsync(string query);
        Task<(bool Ok, string? Error)> ExtendChallanValidityDbAsync(int bookingId, DateTime newExpiryDate, string updatedBy, string? remarks);

        // --- Hikvision challan-based access suspension (WN_HIK_AccessSuspension_* SPs) ---
        Task<IEnumerable<WorkNest.Application.DTOs.HikDevice.HikAccessSuspensionChange>> RunHikAccessSuspensionDbAsync(DateTime? today = null);
        Task SetHikAccessSuspensionAppliedDbAsync(int suspensionId, bool machinesBlocked);
        Task<IDictionary<string, object?>?> GetHikAccessSuspensionByBookingDetailDbAsync(int bookingDetailId);
        /// <summary>Door access card; <paramref name="locationIds"/> limits the suspended bookings to those locations (null = all).</summary>
        Task<List<List<IDictionary<string, object?>>>> GetHikAccessOverviewDbAsync(IReadOnlyCollection<int>? locationIds = null);
        Task<(int? SuspensionId, int? BookingId)> ExtendHikAccessSuspensionDbAsync(int bookingDetailId, DateTime overrideUntil, string reason, int? createdById, string? createdByEmail);
        Task<IEnumerable<int>> GetBookingDetailIdsForBookingDbAsync(int bookingId);
        Task<List<List<IDictionary<string, object?>>>> GetBookingChallansByBookingDetailDbAsync(int bookingDetailId);
        Task<string?> GetHikPendingOpPayloadDbAsync(int deviceId, string op, string employeeNo);
        Task QueueHikPendingOpDbAsync(int deviceId, string op, string employeeNo, string payloadJson);
        /// <summary>
        /// Deletes the person's WN_HIK_FpVault, WN_HIK_FaceVault, WN_HIK_Users, WN_HIK_AccessGrants and WN_HIK_PersonMap rows (by employee_no), in one
        /// transaction. Used once the person is gone (or queued to go) from every machine.
        /// </summary>
        Task DeleteHikPersonRecordsDbAsync(string employeeNo);
        /// <summary>
        /// Of <paramref name="personIds"/>, the people still on another active booking (any customer's; status 1/2/5/33, not deleted, ending today
        /// or later, a live attendant row): they must keep their machine records.
        /// </summary>
        Task<HashSet<int>> GetPeopleOnOtherActiveBookingsDbAsync(int bookingId, IReadOnlyCollection<int> personIds);

        // --- Hikvision Staff (janitors, office boys, ... - tagged machine users without a booking) ---
        Task<IEnumerable<IDictionary<string, object?>>> GetHikStaffDbAsync(string? employeeNo = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetHikTagsDbAsync();
        Task<int> AddHikTagDbAsync(string name);
        Task<string> CreateHikStaffDbAsync(string name, string cnic, int? tagId, int floor = 0);
        Task DeleteHikStaffDbAsync(string employeeNo);
        Task<IEnumerable<(int DeviceId, string? UsersJson)>> GetHikDevCacheSnapshotsDbAsync();
        Task<IEnumerable<int>> GetHikPendingOpDeviceIdsDbAsync(string employeeNo);

        // --- Hikvision Access Dashboard / Activity Log / Analytics (read-only) ---
        Task<IDictionary<string, object?>> GetHikAccessStatsDbAsync(IReadOnlyCollection<int>? locationIds = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetHikAccessEventsDbAsync(DateTime? from, DateTime? to, int? deviceId, string? employeeNo, string? name, int limit, IReadOnlyCollection<int>? locationIds = null);
        Task<IEnumerable<IDictionary<string, object?>>> GetHikSyncActivityDbAsync(int limit);
        Task<IEnumerable<IDictionary<string, object?>>> GetHikExpiringDbAsync(int days, IReadOnlyCollection<int>? locationIds = null);
        Task<List<List<IDictionary<string, object?>>>> GetHikAccessAnalyticsDbAsync(DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null);
        Task<List<List<IDictionary<string, object?>>>> GetHikUserAnalyticsDbAsync(string? employeeNo, string? name, DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null);
        Task SaveHikUserCnicDbAsync(string employeeNo, string name, string? cnic);
        Task SaveHikFingerprintTemplateDbAsync(string employeeNo, string name, int fingerNo, string template);

        // --- UniFi dashboard (WN_UNIFI_History / WN_UNIFI_ClientAliases) ---
        Task<IEnumerable<(DateTime SampledAt, int Wifi, int Wired, int Guest, int Online, int Offline, string? SitesJson)>> GetUnifiHistoryDbAsync(int days);
        Task<bool> InsertUnifiHistoryDbAsync(DateTime sampledAt, int wifi, int wired, int guest, int online, int offline, string? sitesJson, int minGapSeconds);
        Task<int> DeleteUnifiHistoryOlderThanDbAsync(int days);
        Task<Dictionary<string, string>> GetUnifiClientAliasesDbAsync();
        Task UpsertUnifiClientAliasDbAsync(string mac, string alias, string? updatedByEmail);
        Task DeleteUnifiClientAliasDbAsync(string mac);
        /// <summary>WN_UNIFI_MacFilterLog (created by WN_UNIFI_MacFilterLog.txt). SQL error 208 = table not created yet.</summary>
        Task InsertUnifiMacFilterLogDbAsync(string wlanId, string ssid, string? mac, string action, string? policy, string? reason, string? byEmail, int? byUserId, string? previousList);
        Task<List<IDictionary<string, object?>>> GetUnifiMacFilterLogDbAsync(string? wlanId, string? mac, int top);
        /// <summary>WN_UNIFI_SsidDevices: name / room of the MACs on each SSID's list. Empty when the table isn't created yet.</summary>
        Task<List<(string WlanId, string Mac, string? Name, string? RoomNo)>> GetUnifiSsidDevicesDbAsync();
        Task UpsertUnifiSsidDeviceDbAsync(string wlanId, string mac, string? name, string? roomNo, string? updatedBy);
        Task DeleteUnifiSsidDeviceDbAsync(string wlanId, string mac);
        /// <summary>WN_UNIFI_Settings (key / value). Null when missing or the table isn't created yet.</summary>
        Task<string?> GetUnifiSettingDbAsync(string key);
        Task SetUnifiSettingDbAsync(string key, string? value, string? updatedBy);
        /// <summary>
        /// dbo.WN_UNIFI_SiteLocations_GetAll (script NET_01_unifi_site_locations): the locations each UniFi site serves.
        /// Throws <see cref="UnifiSiteLocationsMissingException"/> before NET_01 has run (SQL error 208 / 2812).
        /// </summary>
        Task<IReadOnlyList<(string SiteId, int LocationId)>> GetUnifiSiteLocationsDbAsync();
        /// <summary>
        /// dbo.WN_UNIFI_SiteLocations_Set: the site serves exactly these locations (empty = none of its own: the network-wide
        /// setting applies). Unknown location ids are skipped. Throws <see cref="UnifiSiteLocationsMissingException"/> before NET_01.
        /// </summary>
        Task SetUnifiSiteLocationsDbAsync(string siteId, string? siteName, IReadOnlyCollection<int> locationIds, string? updatedBy);

        // --- KYC Portal ---
        Task<IEnumerable<WorkNest.Domain.Entities.KYCDocumentType>> GetActiveKycDocumentTypesDbAsync(string? category = null);
        Task<IEnumerable<WorkNest.Domain.Entities.CustomerKYCDocument>> GetCustomerKycDocumentsDbAsync(int customerId, bool includeInactive = false);
        Task<int> InsertOrReplaceCustomerKycDocumentDbAsync(int customerId, string folderName, int documentTypeId, byte slotNo, string? holderName, string storedPath, string originalFileName, string fileHash, DateTime? expiryDate, int uploadedBy);
        Task SetCustomerKycDocumentStatusDbAsync(int documentId, byte status, string? remarks, int verifiedBy);
        Task<WorkNest.Domain.Entities.CustomerKYCDocument?> GetCustomerKycDocumentByIdDbAsync(int documentId);
        Task<(IEnumerable<WorkNest.Application.DTOs.Kyc.KycCustomerListItemViewModel> Rows, int Total)> GetCustomersKycListDbAsync(int page, int limit, string? search, int? locationId = null);
        Task<IDictionary<string, object?>?> GetCustomerByIdOrGuidDbAsync(string idOrGuid);
        Task<bool> CustomerBelongsToLocationDbAsync(int customerId, int locationId);

        // --- Invoice Calculation SP ---
        Task<WorkNest.Application.Services.InvoiceCalculationResult> CalculateInvoiceAmountsDbAsync(WorkNest.Application.Services.InvoiceCalculationRequest request);

        // --- Fee Receipts ---
        Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptUnpaidInvoicesDbAsync(string? search, int? locationId, string? allowedLocationIds, int top);
        Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptAccountsDbAsync(int? companyId);
        /// <summary>amount: the amount received (FR_01 part payments); null = the invoice's whole balance (works before FR_01 too).</summary>
        /// <summary>
        /// The invoice's type and what is left to pay on it (net of WHT, never below 0, 2 decimals), by its public id;
        /// null when there is no such invoice. Used to keep custom invoices (InvoiceTypeId 7) to full payments.
        /// </summary>
        Task<(int InvoiceTypeId, decimal Balance)?> GetFeeReceiptInvoiceBalanceDbAsync(Guid invoiceIdGuid);
        Task<IDictionary<string, object?>?> InsertFeeReceiptDbAsync(Guid invoiceIdGuid, int cashInHandAccountId, string paymentType, DateTime receiptDate, string? remarks, string depositorName, string depositorCnic, int createdById, string? allowedLocationIds, decimal? amount = null, int? chargeTypeId = null, string? otherDescription = null);
        /// <summary>FR_05: dbo.WN_FeeReceipts_GetChargeTypes, the "Receipt For" options.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptChargeTypesDbAsync();
        /// <summary>FR_05: dbo.WN_FeeReceipts_GetInvoiceHeads. Throws FeeReceiptRuleException (state 2 not found, 3 other location).</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptInvoiceHeadsDbAsync(Guid invoiceIdGuid, string? allowedLocationIds);
        /// <summary>Voids the receipt and the later monthly receipts of its invoice (RC_02); VoidedCount is null before RC_02.</summary>
        Task<(bool IsSuccessful, string Message, int? ReceiptId, bool InvoiceRestored, bool AccessCardsNeedReview, int? VoidedCount)> VoidFeeReceiptDbAsync(int? receiptId, Guid? receiptGuid, string voidReason, int updatedById, string? allowedLocationIds);

        // Super admin moves an invoice from Approved back to Pending Approval (INV_REVERT_01). Both throw
        // InvoiceApprovalRevertDatabaseMissingException when the approval columns / dbo.WN_Invoices_RevertApproval are missing.

        /// <summary>The invoice's revert rules state (read before the procedure); null when there is no such invoice.</summary>
        Task<WorkNest.Application.DTOs.InvoiceApproval.InvoiceRevertState?> GetInvoiceRevertStateDbAsync(int invoiceId);
        /// <summary>
        /// dbo.WN_Invoices_RevertApproval: checks the rules again with the invoice locked, sets PendingApproval, cancels the
        /// invoice's pending e-mail retries and writes the audit row. A broken rule throws InvoiceApprovalRevertException.
        /// </summary>
        Task<WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertResult?> RevertInvoiceApprovalDbAsync(int invoiceId, int userId, string? userEmail, string reason);
        /// <summary>
        /// Super admin updates the issue date of an invoice and syncs Voucher and CustomerLedger dates.
        /// </summary>
        Task<WorkNest.Application.DTOs.Invoice.UpdateInvoiceIssueDateResult?> UpdateInvoiceIssueDateDbAsync(int invoiceId, DateTime newIssueDate, string reason, int updatedBy, string? updatedByEmail);
        Task<(IEnumerable<IDictionary<string, object?>> Items, int Total)> GetFeeReceiptsListDbAsync(int page, int limit, string? search, int? locationId, byte? status, string? allowedLocationIds);
        Task<IDictionary<string, object?>?> GetFeeReceiptByIdDbAsync(int? id, Guid? guid, string? allowedLocationIds);
        /// <summary>
        /// Creates the monthly receipts (months 2..N of a multi-month invoice) that are due by <paramref name="today"/> and not
        /// created yet, each with its voucher (dbo.WN_FeeReceipts_CreateDueMonthly, script RC_02). One row per receipt created:
        /// ReceiptId, Code, InvoiceNumber, MonthNo, MonthCount, BillingMonth, Amount. Safe to call again.
        /// The result is a <see cref="MonthlyFeeReceiptRun"/>: its <see cref="MonthlyFeeReceiptRun.Failed"/> holds the
        /// procedure's second result set (RC_04: the months that could not be created, InvoiceNumber, MonthNo, Error).
        /// </summary>
        Task<IEnumerable<IDictionary<string, object?>>> CreateDueMonthlyFeeReceiptsDbAsync(DateTime today);

        // Overview chart drill-down (stored procedures dbo.WN_Dash_Overview*, script DASH_02_main_dashboard_drilldown), on the
        // overview's rules: [0] totals of every match, [1] the first <paramref name="top"/> rows. Null = the procedure is not on
        // the database yet (DASH_02 not run). locationIds: null = all locations.

        /// <summary>Invoices of one month (<paramref name="monthStart"/>), aging bucket or customer (issued from / to).</summary>
        Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailInvoicesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            IEnumerable<int> openInvoiceStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds,
            DateTime? monthStart, string? bucket, string? customer, DateTime? from, DateTime? to, int top);
        /// <summary>Bookings made in a month (list "new") or live bookings ending in it from now on (list "ending").</summary>
        /// <paramref name="from"/> / <paramref name="to"/> (list "new", BK_12): only bookings made on those business days (both
        /// included, CreatedOn shifted to UTC as the overview's chart). Sent only when given: before BK_12 the procedure
        /// does not take them and the call throws <see cref="DashboardDatabaseUpdateMissingException"/>.
        Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailBookingsDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            string list, DateTime monthStart, int top, DateTime? from = null, DateTime? to = null);
        /// <summary>Active spaces of a space type with their state now (list "type"), or the spaces in use in a month (list "occupied").</summary>
        Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailSpacesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            string list, string? spaceType, DateTime? monthStart, int top);

        // --- Location scope of access cards / attendants / agreements (SEC_LOC_01) ---
        /// <summary>Access card list (same columns as WN_AccessCards_GetList) limited to cards of these locations.</summary>
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAccessCardsInLocationsAsync(int page, int limit, string? search,
            int? bookingId, int? customerId, int? spaceId, int? status, IReadOnlyCollection<int> locationIds);
        /// <summary>True when the customer is the booking's customer (customer code, user or user email, as WN_AccessCards_PopulateAllBookings).</summary>
        Task<bool> IsCustomerOfBookingAsync(int bookingId, int customerId);
        /// <summary>True when the space is the booking's space (or one of its booked spaces by code).</summary>
        Task<bool> IsSpaceOfBookingAsync(int bookingId, int spaceId);
        /// <summary>True when the customer is the customer of the booking behind this booking detail.</summary>
        Task<bool> IsCustomerOfBookingDetailAsync(int bookingDetailId, int customerId);
        /// <summary>True when the person is an active attendant of the customer (WN_CustomerAttendants).</summary>
        Task<bool> IsActiveCustomerAttendantAsync(int customerId, int personId);
        /// <summary>True when the person (any person when null) is assigned to the booking detail for this customer
        /// (WN_BookingAttendants); activeOnly = the assignment has not ended.</summary>
        Task<bool> HasBookingAttendantAsync(int bookingDetailId, int customerId, int? personId, bool activeOnly);
        /// <summary>Whether the person exists, the locations of the bookings they are assigned to, and the customers they are linked to.</summary>
        Task<(bool Exists, List<int> BookingLocationIds, List<int> CustomerIds)> GetPersonScopeAsync(int personId);
        /// <summary>Ids of the booking details whose booking's space is in one of these locations.</summary>
        Task<HashSet<int>> GetBookingDetailIdsInLocationsAsync(IReadOnlyCollection<int> locationIds);
        /// <summary>E-mails on file for the quotation's customer (WN_Customers.Email and the linked user's e-mail).</summary>
        Task<List<string>> GetQuotationCustomerEmailsAsync(int quotationId);

        // --- SEC_LOC_02: location-scoped lists. locationIds = CSV (LocationScopeLists.Csv), null = every location.
        // A missing SEC_LOC_02 procedure (SQL error 2812) falls back to the old procedure when locationIds is null and
        // throws LocationScopeUpdateMissingException otherwise (never unscoped rows for a location-bound caller).

        /// <summary>dbo.WN_Challan_SearchScoped: WN_Challan_Search limited to bookings whose space is in the locations.</summary>
        Task<IDictionary<string, object?>?> SearchChallanScopedDbAsync(string query, string? locationIds);
        /// <summary>dbo.WN_Bookings_GetRecentScoped: WN_Bookings_GetRecent limited to bookings whose space is in the locations.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetRecentBookingsScopedAsync(int top, string? locationIds);
        /// <summary>dbo.WN_Customers_SearchScoped: WN_Customers_Search limited to the locations' customers + customers with no location yet.</summary>
        Task<IEnumerable<IDictionary<string, object?>>> SearchCustomersScopedAsync(string query, string? locationIds);
        /// <summary>dbo.WN_Memberships_GetListScoped: WN_Memberships_GetList limited to members of the locations.</summary>
        Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetMembershipsScopedAsync(int page, int limit, string? search, string? locationIds);
    }

    /// <summary>
    /// Rows of dbo.WN_FeeReceipts_CreateDueMonthly: the receipts created (the list itself) and, from its second result set,
    /// the months that failed (InvoiceNumber, MonthNo, Error); empty before RC_04.
    /// </summary>
    public class MonthlyFeeReceiptRun : List<IDictionary<string, object?>>
    {
        public MonthlyFeeReceiptRun() { }
        public MonthlyFeeReceiptRun(IEnumerable<IDictionary<string, object?>> created, IEnumerable<IDictionary<string, object?>>? failed = null)
            : base(created) { Failed = (failed ?? Enumerable.Empty<IDictionary<string, object?>>()).ToList(); }

        public List<IDictionary<string, object?>> Failed { get; init; } = new();
    }

    /// <summary>A dashboard procedure does not take a parameter yet: the named script has not run on this database.</summary>
    public class DashboardDatabaseUpdateMissingException : Exception
    {
        public DashboardDatabaseUpdateMissingException(string message, Exception? inner = null) : base(message, inner) { }
    }
}
