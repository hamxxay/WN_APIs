using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.Interfaces
{
    /// <summary>What <see cref="IBookingRoomEndRepository.ApplyRoomStopAsync"/> writes in its one transaction.</summary>
    public sealed record RoomStopWrite(int BookingId, int BookingDetailId, DateTime EndDate, string? Reason, DepositChoice Deposit, ScheduleCut Cut, string SnapshotJson, int? UserId);

    /// <summary>
    /// Data access of "End room" on a multi-room booking (scripts MRQ_51 to MRQ_57: dbo.WN_BookingRoomEnds and the deposit kinds), plain SQL
    /// like BookingEndRepository. Every change to a WN_BookingRoomSchedule row changes the WN_BookingSchedule row with the same RowNo by the
    /// same amounts, in the same transaction (the combined row stays the sum of the room rows).
    /// </summary>
    public interface IBookingRoomEndRepository
    {
        /// <summary>True when WN_BookingRoomEnds and WN_SecurityDepositAdjustments.Kind exist. A yes is kept; a no is re-checked every minute.</summary>
        Task<bool> IsSetUpAsync(CancellationToken ct = default);

        /// <summary>The booking header (Rooms left empty); null when the booking does not exist.</summary>
        Task<BookingRoomEndTarget?> GetTargetAsync(int bookingId, CancellationToken ct = default);

        Task<IReadOnlyList<RoomEndInvoice>> GetInvoicesAsync(int bookingId, CancellationToken ct = default);

        /// <summary>The room's WN_BookingRoomSchedule rows, mapped as IRentScheduleBookingRepository.GetRowsAsync maps WN_BookingSchedule (InvoiceId = a live invoice only).</summary>
        Task<IReadOnlyList<BookingScheduleRow>> GetRoomRowsAsync(int bookingId, int bookingDetailId, CancellationToken ct = default);

        /// <summary>WN_SDA_Context: DepositFree, and the unpaid invoices that have no open deposit request.</summary>
        Task<(decimal Free, IReadOnlyList<SdaInvoiceOption> Invoices)> GetDepositAsync(int bookingId, CancellationToken ct = default);

        /// <summary>
        /// One transaction: the WN_BookingRoomEnds row (Scheduled), the detail Ended with RoomEndDate, the room's schedule rows deleted / cut
        /// (combined rows kept in step) and, for Adjust / Refund, the deposit request (WN_SDA_Request_Create). Any refusal rolls everything back
        /// and throws <see cref="BookingEndException"/>.
        /// </summary>
        Task<(int EndId, int? DepositRequestId)> ApplyRoomStopAsync(RoomStopWrite w, CancellationToken ct = default);

        /// <summary>Deletes the room's rows whose invoice is no longer live (combined rows kept in step), in one transaction. Returns the rows deleted.</summary>
        Task<int> DeleteRoomRowsAsync(int bookingId, int bookingDetailId, IReadOnlyCollection<int> rowNos, CancellationToken ct = default);

        Task SaveInvoiceResultAsync(int endId, string json, CancellationToken ct = default);
        Task<string?> GetInvoiceResultAsync(int endId, CancellationToken ct = default);

        Task<BookingRoomEndRecord?> GetEndAsync(int endId, CancellationToken ct = default);
        Task<IReadOnlyList<BookingRoomEndRecord>> GetEndsAsync(int bookingId, CancellationToken ct = default);

        /// <summary>Scheduled ends with EndDate before today, or EndDate today when they were requested today (as BookingEndRepository).</summary>
        Task<IReadOnlyList<BookingRoomEndRecord>> GetDueEndsAsync(DateTime today, CancellationToken ct = default);

        /// <summary>State Done, DoneOn and DoorResultJson; only while the end is Scheduled.</summary>
        Task MarkDoneAsync(int endId, string doorResultJson, CancellationToken ct = default);

        /// <summary>State Cancelled with the reason in DoorResultJson; only while Scheduled. False when it was no longer Scheduled.</summary>
        Task<bool> SupersedeAsync(int endId, string resultJson, CancellationToken ct = default);

        /// <summary>The room's name when another booking holds it in the period cancelling this end would give back; null when it is free.</summary>
        Task<string?> GetTakenRoomAsync(int endId, CancellationToken ct = default);

        /// <summary>
        /// One transaction: the detail back to Active (RoomEndDate NULL), the snapshot rows that are now missing or un-invoiced restored (combined rows
        /// adjusted by the difference), then State Cancelled. Throws <see cref="BookingEndException"/> (AlreadyCarriedOut) when no longer Scheduled,
        /// or when another booking took the room meanwhile.
        /// </summary>
        Task UndoRoomStopAsync(int endId, int? userId, CancellationToken ct = default);

        /// <summary>WN_SecurityDepositAdjustments.Status of the request; null when not found.</summary>
        Task<string?> GetDepositRequestStatusAsync(int adjustmentId, CancellationToken ct = default);

        /// <summary>Ends every assignment of the detail on the end date (as SoftRemoveAttendantFromBookingDbAsync, keyed to the end date) and revokes access.</summary>
        Task EndRoomAssignmentsAsync(int bookingDetailId, DateTime endDate, CancellationToken ct = default);

        /// <summary>A Done end exists for the detail.</summary>
        Task<bool> IsRoomEndedAsync(int bookingDetailId, CancellationToken ct = default);
    }
}
