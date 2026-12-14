using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.DTOs.Booking
{
    /// <summary>What the end-room rules need: the booking header and its rooms (empty for a single-room booking).</summary>
    public class BookingRoomEndTarget
    {
        public int BookingId { get; set; }
        public byte StatusId { get; set; }
        public string? BookingKind { get; set; }
        public DateTime? StartOn { get; set; }
        public DateTime? EndOn { get; set; }
        public int SecurityDepositMonths { get; set; }
        public List<BookingRoomDto> Rooms { get; set; } = new();
    }

    public record RoomEndInvoice(int Id, string Number, DateTime PeriodStart, DateTime PeriodEnd, decimal GrandTotal, decimal PaidTotal, string? ApprovalStatus, int StatusId, decimal SecurityDepositAmount, DateTime? CreatedOn = null);

    /// <summary>What happens to the booking's invoices when one room ends. Rebill = Delete + Cancel in period order.</summary>
    public record RoomEndInvoicePlan(IReadOnlyList<RoomEndInvoice> Delete, IReadOnlyList<RoomEndInvoice> Cancel, IReadOnlyList<RoomEndInvoice> Attention)
    {
        public IReadOnlyList<RoomEndInvoice> Rebill => Delete.Concat(Cancel).OrderBy(i => i.PeriodStart).ThenBy(i => i.Id).ToList();
    }

    public record SdaInvoiceOption(int InvoiceId, string Number, decimal NetAmount, bool IsWht);

    public record DepositChoice(string Action, decimal Amount, int? InvoiceId);

    public class BookingRoomEndRequest
    {
        public DateTime? EndDate { get; set; }
        public string? Reason { get; set; }
        public string? DepositAction { get; set; }
        public decimal? DepositAmount { get; set; }
        public int? DepositInvoiceId { get; set; }
    }

    public record BookingRoomEndRecord(int Id, int BookingId, int BookingDetailId, DateTime EndDate, string State, DateTime RequestedOn, string DepositAction, decimal DepositAmount, int? DepositAdjustmentId);

    public record BookingRoomEndPreview(string? Error, int BookingDetailId, DateTime EndDate, RoomEndInvoicePlan Invoices, ScheduleCut Schedule, decimal SuggestedDeposit, decimal DepositFree, IReadOnlyList<SdaInvoiceOption> AdjustableInvoices, int People);

    public record BookingRoomEndResult(int EndId, string State, RoomEndInvoicePlan Invoices, IReadOnlyList<string> RebilledInvoiceNumbers, IReadOnlyList<string> InvoiceErrors, int? DepositRequestId, BookingEndDoorResult? Doors);

    public record BookingRoomEndInvoiceResult(IReadOnlyList<int> Deleted, IReadOnlyList<int> Cancelled, IReadOnlyList<int> RebilledInvoiceIds, IReadOnlyList<int> DeletedRowNos, IReadOnlyList<string> Errors);

    public record BookingRoomEndContext(IReadOnlyList<BookingRoomDto> Rooms, int SecurityDepositMonths, IReadOnlyList<BookingRoomEndRecord> Ends);
}
