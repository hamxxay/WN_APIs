using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.DTOs.Booking
{
    /// <summary>What the end rules need to know about a booking (WN_Bookings).</summary>
    public class BookingEndTarget
    {
        public int BookingId { get; set; }
        public byte StatusId { get; set; }
        public string? BookingKind { get; set; }
        /// <summary>Null for an open-ended booking.</summary>
        public DateTime? EndOn { get; set; }
        public DateTime? StartOn { get; set; }
        public string CustomerCode { get; set; } = "";
    }

    /// <summary>One invoice of the booking, as the end rules classify it.</summary>
    public record BookingEndInvoice(int Id, string Number, DateTime PeriodStart, DateTime PeriodEnd, decimal GrandTotal, decimal PaidTotal, string? ApprovalStatus, int StatusId);

    /// <summary>What happens to the booking's invoices when it ends. <paramref name="Rebill"/> is the unpaid invoice of the end month (also listed in Delete or Cancel).</summary>
    public record InvoiceEndPlan(IReadOnlyList<BookingEndInvoice> Delete, IReadOnlyList<BookingEndInvoice> Cancel, IReadOnlyList<BookingEndInvoice> Attention, BookingEndInvoice? Rebill);

    /// <summary>The schedule rows to delete and the row (already cut) that holds the end date.</summary>
    public record ScheduleCut(IReadOnlyList<int> DeleteRowNos, BookingScheduleRow? CutRow);

    /// <summary>A row of dbo.WN_BookingEnds.</summary>
    public record BookingEndRecord(int Id, int BookingId, DateTime EndDate, string State, DateTime RequestedOn, int? RequestedByUserId);

    /// <summary>GET api/booking/{id}/end/preview: what ending on <paramref name="EndDate"/> would do. <paramref name="Error"/> is set when it can't end then.</summary>
    /// <param name="DeleteCompletely">True: the people are deleted from every machine; false: they lose this booking's room only (the customer has another active booking).</param>
    /// <param name="People">Enrolled people of the booking.</param>
    /// <remarks>PeopleKept: of People, those on another active booking (any customer's), who lose this booking's room only even when DeleteCompletely.</remarks>
    public record BookingEndPreview(string? Error, DateTime EndDate, InvoiceEndPlan Invoices, ScheduleCut Schedule, bool DeleteCompletely, int People, int PeopleKept = 0);

    /// <summary>POST api/booking/{id}/end: State 'Done' (ended today) or 'Scheduled' (a later date).</summary>
    public record BookingEndResult(int EndId, string State, InvoiceEndPlan Invoices, string? RebilledInvoiceNumber, IReadOnlyList<string> InvoiceErrors, BookingEndDoorResult? Doors);

    /// <summary>What the end did to the invoices (WN_BookingEnds.InvoiceResultJson). The re-bill invoice id lets a cancel undo it.</summary>
    public record BookingEndInvoiceResult(IReadOnlyList<int> Deleted, IReadOnlyList<int> Cancelled, IReadOnlyList<int> Attention,
        int? RebilledInvoiceId, string? RebilledInvoiceNumber, IReadOnlyList<int> DeletedRowNos, IReadOnlyList<string> Errors);

    /// <summary>A refusal of End booking; <see cref="NotFound"/> answers 404 (no such booking, or no scheduled end to cancel).</summary>
    public sealed class BookingEndException : Exception
    {
        public bool NotFound { get; }
        public BookingEndException(string message, bool notFound = false) : base(message) => NotFound = notFound;
    }

    /// <summary>Body of POST api/booking/{id}/end: { endDate: "yyyy-MM-dd", reason }.</summary>
    public class BookingEndRequest
    {
        public DateTime? EndDate { get; set; }
        public string? Reason { get; set; }
    }
}
