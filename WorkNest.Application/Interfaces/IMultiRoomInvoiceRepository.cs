using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.Interfaces
{
    /// <summary>One rent line of a multi-room invoice (or its "Discount on total" line), as GET api/invoice/{id} returns it.</summary>
    public sealed class InvoiceRoomLineDto
    {
        /// <summary>The room (WN_BookingDetails.Id); null on the "Discount on total" line.</summary>
        public int? BookingDetailId { get; set; }
        public string? SpaceName { get; set; }
        public string Description { get; set; } = "";
        public decimal Rent { get; set; }
        public decimal Discount { get; set; }
        public decimal Net { get; set; }
    }

    /// <summary>Invoices of multi-room bookings (scripts MRQ_41 and MRQ_42): each room's own rent rows and the room of each invoice line.</summary>
    public interface IMultiRoomInvoiceRepository
    {
        /// <summary>True when WN_InvoiceLines.BookingDetailId exists and WN_InsertInvoiceLine takes @BookingDetailId. A yes is kept, a no is re-checked every minute.</summary>
        Task<bool> IsSetUpAsync(CancellationToken ct = default);

        /// <summary>The booking's WN_BookingRoomSchedule rows, keyed by BookingDetailId and ordered by RowNo (Locked / IsShort set like the combined rows).</summary>
        Task<IReadOnlyDictionary<int, IReadOnlyList<BookingScheduleRow>>> GetRoomRowsAsync(int bookingId, CancellationToken ct = default);

        /// <summary>Stores the invoice on every room row with one of the RowNos that is not already on a live invoice.</summary>
        Task MarkRoomRowsInvoicedAsync(int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default);
    }
}
