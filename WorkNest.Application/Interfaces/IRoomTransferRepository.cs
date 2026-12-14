using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.DTOs.Transfer;

namespace WorkNest.Application.Interfaces
{
    /// <summary>Transfer of one room of a multi-room booking (scripts MRQ_71 to MRQ_74).</summary>
    public interface IRoomTransferRepository
    {
        /// <summary>True when both procedures, the MRQ_71 columns and the MRQ_74 function change are in place (a yes is kept, a no is re-checked after 60 s).</summary>
        Task<bool> IsSetUpAsync();

        /// <summary>Result set 1 of WN_BookingRoom_TransferPreview with the active rooms (set 2); null when the room is not a room of the booking.</summary>
        Task<RoomTransferFacts?> GetFactsAsync(int bookingId, int bookingDetailId, int newSpaceId, DateTime effectiveDate);

        /// <summary>The booking's rooms still active on <paramref name="asOf"/> (result set 2 of the preview).</summary>
        Task<IReadOnlyList<BookingRoomOption>> GetActiveRoomsAsync(int bookingId, DateTime asOf);

        /// <summary>The room's months (WN_BookingRoomSchedule) in RowNo order, RowNo as stored (= the booking month).
        /// Locked when the room row's invoice is live, or the booking month (WN_BookingSchedule) is invoiced or settled.</summary>
        Task<IReadOnlyList<BookingScheduleRow>> GetRoomScheduleRowsAsync(int bookingDetailId);

        /// <summary>Runs WN_BookingRoom_Transfer. A database refusal gives Success = false with its message.</summary>
        Task<RoomTransferExecuteResult> ExecuteAsync(RoomTransferExecuteArgs args);
    }
}
