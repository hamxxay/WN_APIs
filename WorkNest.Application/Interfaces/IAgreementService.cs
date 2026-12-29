using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Agreement;

namespace WorkNest.Application.Interfaces
{
    public interface IAgreementService
    {
        Task<AgreementResponseDto> SendAgreementAsync(SendAgreementRequest request, int? userId);
        Task<(byte[] PdfBytes, AgreementResponseDto Agreement)> GenerateLeaseAgreementAsync(GenerateLeaseAgreementRequest request, int? userId);
        Task<byte[]> GetAgreementPdfAsync(int agreementId);
        /// <summary>An e-signed agreement as downloaded: the agreement with the signatures on page 1 plus the e-signature certificate. Null when the agreement was not e-signed (a scanned upload is served as uploaded).</summary>
        Task<byte[]?> GetESignedAgreementPdfAsync(int agreementId);
        /// <summary>E-mails on file for the quotation's customer (customer record + linked user account).</summary>
        Task<IReadOnlyCollection<string>> GetQuotationCustomerEmailsAsync(int quotationId);
        /// <summary>Paged agreements; <paramref name="locationIds"/> (location-bound staff) keeps those locations' agreements only (null = all).</summary>
        Task<(IEnumerable<AgreementResponseDto> Rows, int Total)> GetAgreementsListAsync(int page, int limit, string? search, string? status, IReadOnlyCollection<int>? locationIds = null);
        Task<ProviderSignatureDto> GetProviderSignatureAsync(int agreementId, int? actorId);
        Task<ProviderSignatureDto> SignForProviderAsync(int agreementId, int? actorId, byte[] signaturePng, string? ipAddress);
        Task<AgreementResponseDto> MarkAgreementSignedAsync(int agreementId, int? userId, string? note, DateTime? signedDate = null);
        /// <summary>
        /// Asked before a signed copy is stored or a status changes: a multi-room quotation can be signed only once the booking scripts (MRQ_03 to MRQ_14)
        /// have run, else <see cref="WorkNest.Application.Helpers.MultiRoomNotAvailableException"/> (400). See <see cref="IQuotationService.EnsureMultiRoomBookableAsync"/>.
        /// </summary>
        Task EnsureQuotationBookableAsync(int quotationId);
        /// <summary>Customer portal: the logged-in customer's agreements (empty when the user has no customer record).</summary>
        Task<IEnumerable<IDictionary<string, object?>>> GetMyAgreementsAsync(string email);
        /// <summary>Customer portal: true when the agreement belongs to the logged-in customer.</summary>
        Task<bool> IsOwnAgreementAsync(string email, int agreementId);
        /// <summary>A newer agreement was sent for the same quotation (only the latest one can be signed).</summary>
        Task<bool> HasNewerAgreementAsync(AgreementResponseDto agreement);
        /// <summary>Customer uploaded the signed copy: hold it for admin verification with the date they signed.</summary>
        Task MarkCustomerSignedUploadAsync(int agreementId, DateTime signedDate);
        Task<AgreementResponseDto?> GetAgreementByIdAsync(int agreementId);
        /// <summary>Makes a stored file the agreement's current signed copy and records it in the history (the old copy is kept).</summary>
        Task AddSignedCopyAsync(int agreementId, string path, DateTime uploadedAtUtc, SignedCopyInfo info);
        /// <summary>Signed-copy history, newest first; empty before script AUD_04.</summary>
        Task<IReadOnlyList<AgreementSignedCopyDto>> GetSignedCopiesAsync(int agreementId);
        Task<bool> DeleteAgreementAsync(int agreementId);
        Task<bool> DeleteSignedPdfAsync(int agreementId, int? actorId, string? reason);
        /// <summary>Customer e-signature: the agreement as downloaded + the signature certificate page; sets evidence.DocumentSha256.</summary>
        Task<byte[]> BuildESignedPdfAsync(AgreementESignatureEvidence evidence);
        /// <summary>
        /// Customer e-signature, after the signed PDF is stored: records the evidence and activity, then creates the booking
        /// like admin "mark signed". If that fails the agreement stays "SignedUploaded" for staff (Completed = false).
        /// </summary>
        Task<ESignAgreementResult> CompleteESignatureAsync(AgreementESignatureEvidence evidence, int? userId);
        /// <summary>Staff: the latest e-signature evidence of an agreement (null when it was not e-signed).</summary>
        Task<AgreementESignatureDto?> GetAgreementESignatureAsync(int agreementId);
    }
}
