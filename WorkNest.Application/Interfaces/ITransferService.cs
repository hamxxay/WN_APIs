using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Transfer;
using WorkNest.Common.Responses;

namespace WorkNest.Application.Interfaces
{
    public interface ITransferService
    {
        // Phase 1
        Task<ApiResponse> GetActiveBookingsAsync(int? locationId, string? search, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> GetHistoryAsync(string? search, DateTime? from, DateTime? to, int page, int pageSize, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> GetPreviewAsync(TransferPreviewRequest request, string? userEmail, IReadOnlyCollection<int>? allowedLocationIds, bool salesExecutiveOnly = false);
        Task<ApiResponse> PlanAsync(TransferPlanRequest request, WorkNest.Application.Services.Transfers.TransferCaller caller);
        Task<ApiResponse> ExecuteAsync(TransferPlanRequest request, WorkNest.Application.Services.Transfers.TransferCaller caller, string? userEmail);
        Task<ApiResponse> ListRequestsAsync(WorkNest.Application.Services.Transfers.TransferCaller caller, bool pendingOnly);
        Task<ApiResponse> GetRequestAsync(WorkNest.Application.Services.Transfers.TransferCaller caller, int id);
        Task<ApiResponse> RecalculateRequestAsync(WorkNest.Application.Services.Transfers.TransferCaller caller, int id, TransferDecisionRequest? decision);
        Task<ApiResponse> ApproveRequestAsync(WorkNest.Application.Services.Transfers.TransferCaller caller, int id, TransferDecisionRequest? decision, string? userEmail);
        Task<ApiResponse> SendBackRequestAsync(WorkNest.Application.Services.Transfers.TransferCaller caller, int id, string? note);
        Task<ApiResponse> GetAvailableTargetSpacesAsync(int bookingId, DateTime effectiveDate, IReadOnlyCollection<int>? allowedLocationIds, int? bookingDetailId = null);

        /// <summary>The rooms of a multi-room booking still active on <paramref name="asOf"/> (the room picker); empty for a single-room booking or before MRQ_71–74.</summary>
        Task<ApiResponse> GetRoomsAsync(int bookingId, DateTime? asOf, IReadOnlyCollection<int>? allowedLocationIds);
        Task<byte[]> GenerateAddendumPdfAsync(int oldBookingId, int newBookingId, int newSpaceId, DateTime effectiveDate, string note);

        // Phase 2
        Task<ApiResponse> CreateBranchTransferRequestAsync(BranchTransferCreateRequestDto request, string? userEmail, int? actorId, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> CancelBranchTransferRequestAsync(int requestId, BranchTransferCancelRequestDto request, string? userEmail, int? actorId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> DeclineBranchTransferRequestAsync(int requestId, BranchTransferDeclineRequestDto request, string? userEmail, int? actorId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> ListSendingRequestsAsync(int? companyId, int? locationId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> GetIncomingAvailableSpacesAsync(int requestId, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> ListIncomingRequestsAsync(int? companyId, int? locationId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> GetMatchResolutionAsync(int requestId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> AcceptWithSpaceAsync(int requestId, BranchTransferAcceptWithSpaceRequestDto request, string? userEmail, int? actorId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> ResolveMatchAsync(int requestId, BranchTransferResolveMatchRequestDto request, string? userEmail, int? actorId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> ListPendingPaymentsAsync(int? companyId, int? locationId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
        Task<ApiResponse> ConfirmPendingPaymentAsync(int paymentId, PendingPaymentConfirmRequestDto request, string? userEmail, int? actorId, string? userRole, IReadOnlyCollection<int>? allowedLocationIds);
    }
}

