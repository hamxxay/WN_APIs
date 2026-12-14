using System;
using System.Collections.Generic;

namespace WorkNest.Application.DTOs.Booking
{
    /// <summary>One room of a multi-room booking (one WN_BookingDetails row with a SpaceId).</summary>
    public class BookingRoomDto
    {
        public int BookingDetailId { get; set; }
        public int SpaceId { get; set; }
        public string? SpaceName { get; set; }
        public string? SpaceCode { get; set; }
        public int Seats { get; set; }
        public decimal MonthlyRent { get; set; }
        public string? DiscountType { get; set; }
        public decimal? DiscountValue { get; set; }
        /// <summary>"Active" or "Ended".</summary>
        public string RoomStatus { get; set; } = "Active";
        /// <summary>The last day the room is held (inclusive); null while it runs to the booking's end.</summary>
        public DateTime? RoomEndDate { get; set; }
    }

    /// <summary>The rooms of a multi-room booking with its discount mode ("PerRoom" or "Total").</summary>
    public class BookingRoomsInfo
    {
        public string DiscountMode { get; set; } = "";
        public decimal? DiscountPercent { get; set; }
        public IReadOnlyList<BookingRoomDto> Rooms { get; set; } = Array.Empty<BookingRoomDto>();
    }
}
