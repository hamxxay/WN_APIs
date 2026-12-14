using System.Collections.Generic;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.DTOs.Quotation
{
    /// <summary>One room of a multi-room quotation request: the room, its price and its own discount (used in PerRoom mode).</summary>
    public class QuotationRoomInput
    {
        public int SpaceId { get; set; }
        public int? OfferingTypeId { get; set; }
        public string? OfferingType { get; set; }
        public decimal? PerSeatBasePrice { get; set; }
        /// <summary>"Percentage" or "Amount".</summary>
        public string DiscountType { get; set; } = "Percentage";
        public decimal DiscountValue { get; set; }
        /// <summary>Optional edited month-by-month table of this room (PerRoom mode).</summary>
        public List<ScheduleInputRow>? Schedule { get; set; }
    }

    /// <summary>One room of a stored multi-room quotation (script MRQ_01: dbo.WN_QuotationRooms).</summary>
    public class QuotationRoomDto
    {
        public int Id { get; set; }
        public int SortOrder { get; set; }
        public int SpaceId { get; set; }
        public string? SpaceName { get; set; }
        public string? SpaceCode { get; set; }
        public int? OfferingTypeId { get; set; }
        public int Seats { get; set; }
        public decimal PerSeatPrice { get; set; }
        public decimal MonthlyPrice { get; set; }
        public decimal MaxDiscountPercent { get; set; }
        public string? DiscountType { get; set; }
        public decimal? DiscountValue { get; set; }
        public decimal SecurityDeposit { get; set; }
        /// <summary>Filled by the service from the stored rows; the repository leaves it null.</summary>
        public RentScheduleDto? Schedule { get; set; }
    }

    /// <summary>What the repository writes for one room: its stored fields and its schedule rows.</summary>
    public class QuotationRoomWrite
    {
        public int SortOrder { get; set; }
        public int SpaceId { get; set; }
        public int? OfferingTypeId { get; set; }
        public int Seats { get; set; }
        public decimal PerSeatPrice { get; set; }
        public decimal MonthlyPrice { get; set; }
        public decimal MaxDiscountPercent { get; set; }
        public string? DiscountType { get; set; }
        public decimal? DiscountValue { get; set; }
        public decimal SecurityDeposit { get; set; }
        public IReadOnlyList<StoredScheduleRow> Rows { get; set; } = new List<StoredScheduleRow>();
    }

    /// <summary>POST api/quotation/schedule-preview-rooms: the combined table (row-by-row sum) and each room with its own table. Nothing is saved.</summary>
    public sealed class MultiRoomPreviewDto
    {
        public RentScheduleDto Combined { get; set; } = new();
        public List<QuotationRoomDto> Rooms { get; set; } = new();
    }
}
