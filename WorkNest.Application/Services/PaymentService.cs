using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;

namespace WorkNest.Application.Services
{
    public class PaymentService : IPaymentService
    {
        private readonly IDbRepository _db;

        public PaymentService(IDbRepository db)
        {
            _db = db;
        }

        public async Task<(IEnumerable<object> Items, int Total)> GetPaymentsAsync(int page, int limit, string? search)
        {
            var (rows, total) = await _db.GetPaymentsAsync(page, limit, search);
            return (rows.Cast<object>(), total);
        }

        public async Task<IEnumerable<object>> GetMyPaymentsAsync(string userEmail) =>
            (await _db.GetMyPaymentsAsync(userEmail)).Cast<object>();

        public async Task<ApiResponse> GetPaymentSummaryAsync(int id)
        {
            var payment = await _db.GetPaymentSummaryAsync(id);
            if (payment is null) return ApiResponse.Fail("Payment not found");
            return ApiResponse.Ok(payment);
        }

        public async Task<ApiResponse> UpdatePaymentStatusAsync(int id, byte statusId, int? actorId)
        {
            await _db.UpdatePaymentStatusAsync(id, statusId, actorId);
            return ApiResponse.Ok("Payment status updated.");
        }

        public async Task<ApiResponse> DeletePaymentAsync(int id)
        {
            await _db.DeletePaymentAsync(id);
            return ApiResponse.Ok("Payment deleted.");
        }
    }
}
