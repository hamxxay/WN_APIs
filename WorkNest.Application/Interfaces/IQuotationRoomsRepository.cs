using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Interfaces
{
    /// <summary>Rooms of a multi-room quotation (script MRQ_01): dbo.WN_QuotationRooms, dbo.WN_QuotationRoomSchedule, WN_Quotations.DiscountMode.</summary>
    public interface IQuotationRoomsRepository
    {
        /// <summary>True when both tables and the DiscountMode column exist.</summary>
        Task<bool> IsSetUpAsync(CancellationToken ct = default);

        /// <summary>One transaction: writes DiscountMode, inserts the rooms, then each room's schedule rows.</summary>
        Task SaveAsync(int quotationId, string discountMode, IReadOnlyList<QuotationRoomWrite> rooms, CancellationToken ct = default);

        /// <summary>The rooms in SortOrder with SpaceName / SpaceCode; <c>Schedule</c> is left null.</summary>
        Task<IReadOnlyList<QuotationRoomDto>> GetAsync(int quotationId, CancellationToken ct = default);

        /// <summary>Stored schedule rows keyed by QuotationRoomId.</summary>
        Task<IReadOnlyDictionary<int, IReadOnlyList<StoredScheduleRow>>> GetRowsAsync(int quotationId, CancellationToken ct = default);

        /// <summary>Null = a single-room quotation.</summary>
        Task<string?> GetDiscountModeAsync(int quotationId, CancellationToken ct = default);

        /// <summary>One transaction: replaces each room's discount fields, deposit and schedule rows, matched by SpaceId.</summary>
        Task ReplaceRoomsAsync(int quotationId, IReadOnlyList<QuotationRoomWrite> rooms, CancellationToken ct = default);
    }
}
