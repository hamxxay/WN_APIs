namespace WorkNest.Application.DTOs.Payment
{
    public class PaymentStatusUpdateRequest
    {
        public byte StatusId { get; set; }
    }

    public class PaymentDto
    {
        public int? Id { get; set; }
        public string? PublicId { get; set; }
        public string? UserEmail { get; set; }
        public decimal Amount { get; set; }
        public string? PaymentMethod { get; set; }
        public string? PaymentStatus { get; set; }
        public string? Notes { get; set; }
        public string? CreatedOn { get; set; }
        public int? BookingId { get; set; }
        public string? SpaceNumber { get; set; }
        public DateTime? ContractStartDate { get; set; }
        public DateTime? ContractEndDate { get; set; }
        public string? BillingPeriod { get; set; }
        public int BillingPeriodMonths { get; set; }
        public decimal MonthlyRent { get; set; }
        public decimal CurrentCycleAmount { get; set; }
        public decimal TotalContractAmount { get; set; }
        public decimal TotalPaidAmount { get; set; }
        public decimal BalanceLeft { get; set; }
        public DateTime? NextBillDueDate { get; set; }
        public decimal SecurityDeposit { get; set; }
        public WorkNest.Application.DTOs.Booking.ContractDetailsDto? Contract { get; set; }
    }
}
