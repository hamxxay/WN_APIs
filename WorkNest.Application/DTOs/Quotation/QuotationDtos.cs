using System;
using System.Collections.Generic;
using WorkNest.Application.DTOs.Booking;

namespace WorkNest.Application.DTOs.Quotation
{
    public class OfferingTypeDto
    {
        public int Id { get; set; }
        public string Description { get; set; } = string.Empty;
        public decimal DiscountCap { get; set; }
        public bool Status { get; set; } = true;
        public int? LocationId { get; set; }
    }

    public class QuotationRequest
    {
        public int CustomerId { get; set; }
        public int SpaceId { get; set; }
        public DateTime StartDateTime { get; set; }
        public DateTime EndDateTime { get; set; }
        public decimal? PerSeatBasePrice { get; set; }
        public int? Capacity { get; set; }
        public decimal? MonthlyBasePrice { get; set; }
        public decimal? MaxDiscountPercent { get; set; }
        public string DiscountType { get; set; } = "Percentage";
        public decimal DiscountPercentage { get; set; } = 0;
        public decimal DiscountValue { get; set; } = 0;
        /// <summary>No longer used: the deposit is worked out from SecurityDepositMonths (kept so older clients still bind).</summary>
        public decimal? SecurityDepositOverride { get; set; }
        public int? BillingPeriodMonths { get; set; }
        /// <summary>Security Deposit (Months): 0, 1, 2 or 3 (anything else is rejected). Null = the space kind's default
        /// (private office 2). Shared spaces and meeting rooms are always 0.</summary>
        public int? SecurityDepositMonths { get; set; }
        public int? OfferingTypeId { get; set; }
        public string? OfferingType { get; set; } = "1";
        public decimal? PerSeatSupportRate { get; set; }
        public int? FloorId { get; set; }
        // WHT is no longer chosen on the quotation: it is chosen on the Initial Invoice Preview (send-initial-invoice).
        public string? Remarks { get; set; }
        public DateTime ValidUntil { get; set; }
        /// <summary>Reason for the discount (QAPR_01): required, 5..1000 characters, when a manual discount is entered.</summary>
        public string? DiscountReason { get; set; }
        /// <summary>The rent schedule the user filled / edited (script CQ_01). Null = the server's default table built from the fields above.</summary>
        public List<ScheduleInputRow>? Schedule { get; set; }
        /// <summary>Two or more rooms = a multi-room quotation (script MRQ_01); null or one room = a single-room quotation (SpaceId above).</summary>
        public List<QuotationRoomInput>? Rooms { get; set; }
        /// <summary>Multi-room only: "PerRoom" (each room's own discount) or "Total" (one discount on the total, stored as a %).</summary>
        public string? DiscountMode { get; set; }
    }

    public class QuotationResponse
    {
        public int Id { get; set; }
        public string? Guid { get; set; }
        public int? OfferingTypeId { get; set; }
        public string? OfferingType { get; set; } = "1";
        public string? OfferingTypeDescription { get; set; }
        public decimal? OfferingTypeDiscountCap { get; set; }
        public string? QuotationNumber { get; set; }
        public DateTime QuotationDate { get; set; }
        public DateTime ValidUntil { get; set; }
        public int CustomerId { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerCompany { get; set; }
        public string? CustomerEmail { get; set; }
        public string? CustomerAddress { get; set; }
        public int SpaceId { get; set; }
        public string? SpaceName { get; set; }
        public string? SpaceCode { get; set; }
        public string? LocationName { get; set; }
        public string? LocationAddress { get; set; }
        public string? CityName { get; set; }
        public string? SpaceTypeName { get; set; }

        public string SpaceType { get; set; } = string.Empty;
        public string BillingType { get; set; } = string.Empty;
        public List<ChallanFieldDto> Fields { get; set; } = new();

        public DateTime StartDateTime { get; set; }
        public DateTime EndDateTime { get; set; }
        public decimal? PerSeatBasePrice { get; set; }
        public int? Capacity { get; set; }
        public decimal? MonthlyBasePrice { get; set; }
        public decimal? MaxDiscountPercent { get; set; }
        public decimal SubtotalAmount { get; set; }
        public string DiscountType { get; set; } = "Percentage";
        public decimal DiscountPercentage { get; set; }
        public decimal DiscountValue { get; set; }
        public decimal DiscountAmount { get; set; }
        public decimal SecurityDeposit { get; set; }
        public decimal TotalAmount { get; set; }
        public byte? SupportChargesId { get; set; }
        public decimal? PerSeatSupportRate { get; set; } = 2000.00m;
        public decimal AppliedChargePercentage { get; set; } = 10.00m;
        public decimal AppliedTaxPercentage { get; set; } = 0.00m;
        public decimal SupportChargeAmount { get; set; }
        public decimal TaxAmount { get; set; }
        public decimal TaxAmountOnAdvanceRent { get; set; }
        public decimal TaxAmountOnContract { get; set; }
        /// <summary>As stored: the WN_WHTaxRate Id when WHT is ticked (new quotations), otherwise a percentage.</summary>
        public decimal WithholdingTaxRate { get; set; } = 15.00m;
        /// <summary>WithholdingTaxRate as a percentage (resolved through WN_WHTaxRate), for display and the PDF.</summary>
        public decimal WhtRatePercent { get; set; } = 15.00m;
        public bool SendWhtInvoice { get; set; }
        public decimal WhtAmount { get; set; }
        public decimal TotalPayable { get; set; }
        public string? Remarks { get; set; }
        public string? Status { get; set; }
        public int Version { get; set; }
        public bool IsActive { get; set; }

        public int BillingPeriodMonths { get; set; } = 3;
        /// <summary>The stored Security Deposit (Months), 0-3 (0 = no deposit); not a default.</summary>
        public int SecurityDepositMonths { get; set; }
        public string? BillingPeriod { get; set; }
        public string? BillingPeriodLabel { get; set; }
        public decimal MonthlyRent { get; set; }
        public decimal CurrentCycleAmount { get; set; }
        public decimal TotalContractAmount { get; set; }
        public ContractDetailsDto? Contract { get; set; }

        // Offer snapshot (WN_Offers, script OFFER_01_offers); all null when the quotation has no offer. Amounts are for ONE full month.
        // DiscountAmount above stays the first-cycle TOTAL (manual + offer); the quotation's own manual discount fields are unchanged.
        public int? OfferId { get; set; }
        public string? OfferName { get; set; }
        public string? OfferDiscountType { get; set; }
        public decimal? OfferDiscountValue { get; set; }
        public string? OfferApplyTo { get; set; }
        public bool? OfferApplyToDeposit { get; set; }
        public decimal? OfferDiscountAmount { get; set; }
        public decimal? ManualDiscountAmount { get; set; }
        public decimal? FinalMonthlyRent { get; set; }
        public decimal? FinalSecurityDeposit { get; set; }
        /// <summary>The offer's / manual discount's part of the first billing cycle's DiscountAmount (null without an offer): what the quotation PDF prints.</summary>
        public decimal? OfferFirstCycleDiscount { get; set; }
        public decimal? ManualFirstCycleDiscount { get; set; }

        // Discount approval (QAPR_01); all null before the script has run. Staff only (cleared for customers).
        public string? DiscountReason { get; set; }
        /// <summary>PendingManager | Approved | SentBack; null = never needed approval.</summary>
        public string? ApprovalStatus { get; set; }
        public string? ApprovalNote { get; set; }
        public string? ApprovalManagerName { get; set; }
        public DateTime? ApprovalSubmittedAt { get; set; }

        /// <summary>The month-by-month rent schedule (script CQ_01); null = an old quotation (or the script has not run).</summary>
        public RentScheduleDto? Schedule { get; set; }
        /// <summary>Multi-room quotation (script MRQ_01): "PerRoom" or "Total"; null = a single-room quotation.</summary>
        public string? DiscountMode { get; set; }
        /// <summary>Multi-room quotation: its rooms in order; null = a single-room quotation.</summary>
        public List<QuotationRoomDto>? Rooms { get; set; }

        public bool CanRespond { get; set; }
        /// <summary>Waiting for the customer's answer (Sent / Active) but its last valid day (ValidUntil, Pakistan date) has passed.</summary>
        public bool IsExpired { get; set; }
        public string? CustomerNote { get; set; }
        public DateTime? ResponseDate { get; set; }
        public List<QuotationActivityDto> Activities { get; set; } = new List<QuotationActivityDto>();

        public List<QuotationDetailDto> Details { get; set; } = new List<QuotationDetailDto>();
    }

    public class QuotationDetailDto
    {
        public string FeeType { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal Amount { get; set; }
    }

    public class SendQuotationEmailRequest
    {
        public string? Email { get; set; }
        public string? PdfBase64 { get; set; }
        public string? QuotationLink { get; set; }
    }

    public class AcceptQuotationRequest
    {
        public string? Note { get; set; }
    }

    public class DeclineQuotationRequest
    {
        public string Note { get; set; } = string.Empty;
    }

    public class QuotationActivityDto
    {
        public int Id { get; set; }
        public int QuotationId { get; set; }
        public int Version { get; set; }
        public string ActivityType { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string? CustomerNote { get; set; }
        public DateTime CreatedDate { get; set; }
    }

    public class QuotationResponseItemDto
    {
        public int Id { get; set; }
        public int QuotationId { get; set; }
        public int Version { get; set; }
        public string ResponseType { get; set; } = string.Empty;
        public string? Note { get; set; }
        public int? RespondedByUserId { get; set; }
        public int? RespondedByCustomerId { get; set; }
        public DateTime RespondedDate { get; set; }
        public string? QuotationNumber { get; set; }
        public string? QuotationStatus { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerEmail { get; set; }
        public string? CustomerPhone { get; set; }
        public string? SpaceName { get; set; }
    }
}
