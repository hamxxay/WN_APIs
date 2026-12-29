using System;

namespace WorkNest.Application.DTOs.Agreement
{
    /// <summary>Where a version of an agreement's signed copy came from (WN_AgreementSignedCopies.Source).</summary>
    public static class SignedCopySource
    {
        public const string StaffUpload = "StaffUpload";
        public const string CustomerUpload = "CustomerUpload";
        public const string ESign = "ESign";
        public const string Amendment = "Amendment";
    }

    /// <summary>Who stored a new signed copy and why.</summary>
    public sealed record SignedCopyInfo(string Source, int? UploadedById, string? UploadedByEmail, string? Reason = null);

    /// <summary>One version in the signed-copy history of an agreement.</summary>
    public class AgreementSignedCopyDto
    {
        public int Id { get; set; }
        public DateTime UploadedAt { get; set; }
        public string? UploadedByName { get; set; }
        public string? UploadedByEmail { get; set; }
        public string Source { get; set; } = "";
        public string? Reason { get; set; }
        public bool IsCurrent { get; set; }
        public DateTime? ReplacedAt { get; set; }
        /// <summary>Set when a super admin voided this copy; it stays on record.</summary>
        public DateTime? VoidedAt { get; set; }
        public string? VoidedByName { get; set; }
        public string? VoidReason { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string FilePath { get; set; } = "";
    }

    public class SendAgreementRequest
    {
        /// <summary>Server-set from the quotation's offer snapshot (never read from the body): one line printed on page 1, e.g. "Spring offer: 15% off room rent on the first invoice".</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? OfferNote { get; set; }

        /// <summary>Server-set from the quotation (never read from the body): its rent schedule, printed on page 1 instead of the "Recurring Fee Amount" row.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public WorkNest.Application.DTOs.Quotation.RentScheduleDto? Schedule { get; set; }

        /// <summary>Server-set from a multi-room quotation (never read from the body): the page-1 schedule of premises; null for a single room.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public WorkNest.Application.Helpers.AgreementPremises? Premises { get; set; }

        /// <summary>Server-set from the quotation (never read from the body): seats the support service charge is billed on (0 = no note).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public int SupportSeats { get; set; }

        /// <summary>Server-set from the quotation (never read from the body): support service charge per seat per month (PKR 2,000 by default).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public decimal PerSeatSupportRate { get; set; }

        /// <summary>Server-set (never read from the body): the customer's drawn e-signature (PNG), printed in the customer signature box once the agreement is e-signed.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[]? CustomerSignatureImage { get; set; }

        /// <summary>Server-set: when the customer e-signed (Pakistan time); the customer box shows this date instead of today's.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? CustomerSignedAt { get; set; }

        /// <summary>Server-set (AGR_02): the WorkNest signature (PNG), its signer and time, printed in the provider box on page 1.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public byte[]? ProviderSignatureImage { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string? ProviderSignerName { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? ProviderSignedAt { get; set; }

        public int QuotationId { get; set; }
        public string EntityType { get; set; } = "Individual"; // "Individual", "Company", "AOP"
        public string? FullName { get; set; }
        public string? Cnic { get; set; }
        public string? PhoneNumber { get; set; }
        public string? Address { get; set; }
        public string? CompanyName { get; set; }
        public string? Ntn { get; set; }
        public string? SecpRegistrationNo { get; set; }
        public int RefundDays { get; set; } = 30;
        public decimal FeeAmount { get; set; }
        public decimal SecurityDeposit { get; set; }
        public DateTime? ContractStartDate { get; set; }
        public DateTime? ContractEndDate { get; set; }
        public string? OperatingHours { get; set; } = "24/7";
        public string? BillingFrequency { get; set; }
        public string? OverrideEmail { get; set; }

        public string? CenterName { get; set; }
        public string? VendorLegalName { get; set; }
        public string? VendorAddress { get; set; }
        public string? VendorPhone { get; set; }
        public string? VendorNtn { get; set; }
    }

    public class AgreementResponseDto
    {
        public int Id { get; set; }
        public string? Guid { get; set; }
        public int QuotationId { get; set; }
        public string? QuotationNumber { get; set; }
        public int? BookingId { get; set; }
        public int CustomerId { get; set; }
        public string EntityType { get; set; } = "Individual";
        public string Status { get; set; } = "AgreementSent";
        public DateTime SentDate { get; set; }
        public DateTime? SignedDate { get; set; }
        public int RefundDays { get; set; } = 30;
        public decimal FeeAmount { get; set; }
        public decimal SecurityDeposit { get; set; }
        public string? OperatingHours { get; set; }
        public string? DocumentUrl { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerCnic { get; set; }
        public string? CustomerPhone { get; set; }
        public string? CustomerAddress { get; set; }
        public string? CompanyName { get; set; }
        public string? Ntn { get; set; }
        public string? SecpRegistrationNo { get; set; }
        public int? TemplateVersionId { get; set; }
        public string? TemplateName { get; set; }
        public string? SignedPdfPath { get; set; }
        public DateTime? SignedPdfUploadedAt { get; set; }
        public DateTime CreatedOn { get; set; }
        /// <summary>Signature reminders emailed since the agreement was sent (admin list only).</summary>
        public int ReminderCount { get; set; }
        /// <summary>When the last signature reminder was emailed (UTC, admin list only).</summary>
        public DateTime? LastReminderAt { get; set; }
        /// <summary>Signer name when the customer signed electronically (admin list only; null = not e-signed or unknown).</summary>
        public string? ESignedBy { get; set; }
        /// <summary>When the customer signed electronically, Pakistan time (admin list only).</summary>
        public DateTime? ESignedAt { get; set; }

        /// <summary>AGR_02: who signed for WorkNest and when (null when not signed / not set up).</summary>
        public string? ProviderSignedBy { get; set; }
        public DateTime? ProviderSignedAt { get; set; }
        /// <summary>AGR_02 is installed: the agreement needs a WorkNest signature (admin list only).</summary>
        public bool ProviderSignatureRequired { get; set; }
    }

    public class MarkAgreementSignedRequest
    {
        public int AgreementId { get; set; }
        public int QuotationId { get; set; }
        public string? Note { get; set; }
    }

    /// <summary>Customer portal: sign an agreement electronically (POST api/agreement/my/{id}/esign).</summary>
    public class ESignAgreementRequest
    {
        public string? SignerName { get; set; }
        /// <summary>The drawn or typed signature as "data:image/png;base64,...".</summary>
        public string? SignatureImage { get; set; }
        /// <summary>The customer ticked "I have read the agreement and agree to sign it electronically".</summary>
        public bool Consent { get; set; }
    }

    /// <summary>What is printed on the "Electronic signature certificate" page and stored in WN_AgreementESignatures.</summary>
    public class AgreementESignatureEvidence
    {
        public int AgreementId { get; set; }
        public string? QuotationNumber { get; set; }
        public string? CustomerName { get; set; }
        public string SignerName { get; set; } = "";
        public string? SignerEmail { get; set; }
        /// <summary>Pakistan time (IBusinessClock).</summary>
        public DateTime SignedAt { get; set; }
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }
        /// <summary>SHA-256 (hex, lower case) of the agreement PDF as presented for signing.</summary>
        public string DocumentSha256 { get; set; } = "";
        public byte[] SignatureImage { get; set; } = Array.Empty<byte>();
    }

    /// <summary>Staff view of an e-signature (GET api/agreement/{id}/esignature).</summary>
    public class AgreementESignatureDto
    {
        public int AgreementId { get; set; }
        public string? SignerName { get; set; }
        public string? SignerEmail { get; set; }
        public DateTime SignedAt { get; set; }
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }
        public string? DocumentSha256 { get; set; }
        /// <summary>"data:image/png;base64,..." of the signature.</summary>
        public string? SignatureImage { get; set; }
    }

    /// <summary>Result of an e-signature: Completed = the booking was created in the same request.</summary>
    /// <summary>AGR_02: the WorkNest (provider) signature of an agreement (GET agreement/{id}/provider-signature, POST .../provider-sign).</summary>
    public class ProviderSignatureDto
    {
        public int AgreementId { get; set; }
        /// <summary>False until AGR_02 has run on the database: no WorkNest signature is asked then.</summary>
        public bool Required { get; set; }
        public bool Signed { get; set; }
        public string? SignerName { get; set; }
        public DateTime? SignedAt { get; set; }
        /// <summary>data:image/png;base64,...</summary>
        public string? SignatureImage { get; set; }
        /// <summary>The signed-in user may sign now (not signed yet, and they sent the agreement, or no sender is recorded).</summary>
        public bool CanSign { get; set; }
        public string? SentByName { get; set; }
        public bool BookingCreated { get; set; }
        public int? BookingId { get; set; }
        public string? AgreementStatus { get; set; }
        /// <summary>Set when the customer had signed but the booking could still not be created (staff finish it with "Mark signed").</summary>
        public string? Note { get; set; }
    }

    public class ProviderSignRequest
    {
        /// <summary>The drawn signature: "data:image/png;base64,..." (or bare base64).</summary>
        public string? SignatureImage { get; set; }
    }

    /// <summary>AGR_02: the booking cannot be created before WorkNest has signed the agreement (HTTP 409, code PROVIDER_SIGNATURE_REQUIRED).</summary>
    public class ProviderSignatureRequiredException : InvalidOperationException
    {
        public const string Code = "PROVIDER_SIGNATURE_REQUIRED";
        public ProviderSignatureRequiredException(string message) : base(message) { }
    }

    public class ProviderAlreadySignedException : InvalidOperationException
    {
        public ProviderAlreadySignedException(string message) : base(message) { }
    }

    public class ESignAgreementResult
    {
        public int AgreementId { get; set; }
        public bool Completed { get; set; }
        public int? BookingId { get; set; }
        public string Status { get; set; } = "";
    }
}
