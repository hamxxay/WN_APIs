using System;
using System.Collections.Generic;

namespace WorkNest.Application.DTOs.Transfer
{
    public class BookingRoomOption
    {
        public int BookingDetailId { get; set; }
        public int SpaceId { get; set; }
        public string? SpaceName { get; set; }
    }

    /// <summary>Facts row of WN_BookingRoom_TransferPreview (MRQ_71, result set 1). The rules live in RoomTransferRules.</summary>
    public class RoomTransferFacts
    {
        public int BookingId { get; set; }
        public int BookingDetailId { get; set; }
        public int BookingStatusId { get; set; }
        public int LocationId { get; set; }
        public string? LocationName { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerEmail { get; set; }
        public int OldSpaceId { get; set; }
        public string? OldSpaceName { get; set; }
        public string? OldSpaceCode { get; set; }
        public DateTime RoomStart { get; set; }
        public DateTime ContractEnd { get; set; }
        public string? RoomStatus { get; set; }
        public DateTime? RoomEndDate { get; set; }
        public int Seats { get; set; }
        public decimal MonthlyRent { get; set; }
        public string? RoomDiscountType { get; set; }
        public decimal? RoomDiscountAmount { get; set; }
        public decimal RoomDeposit { get; set; }
        public int SecurityDepositMonths { get; set; }
        public string? DiscountMode { get; set; }
        public decimal? DiscountPercent { get; set; }
        public int NewSpaceId { get; set; }
        public int NewLocationId { get; set; }
        public string? NewSpaceName { get; set; }
        public string? NewSpaceCode { get; set; }
        public int NewCapacity { get; set; }
        public bool NewIsActive { get; set; }
        public decimal ListPerSeatPrice { get; set; }
        public decimal TargetDiscountCap { get; set; }
        public bool TargetTaken { get; set; }
        public int BlockingInvoiceCount { get; set; }
        public IReadOnlyList<int> ActiveRoomSpaceIds { get; set; } = Array.Empty<int>();
        public List<BookingRoomOption> Rooms { get; set; } = new();
    }

    /// <summary>The parameters of WN_BookingRoom_Transfer (MRQ_72).</summary>
    public class RoomTransferExecuteArgs
    {
        public int BookingId { get; set; }
        public int BookingDetailId { get; set; }
        public int NewSpaceId { get; set; }
        public DateTime EffectiveDate { get; set; }
        public decimal TransferFee { get; set; }
        public string? Notes { get; set; }
        public int? UpdatedById { get; set; }
        public string? UserEmail { get; set; }
        public decimal PerSeatPrice { get; set; }
        public decimal NewDeposit { get; set; }
        public decimal SettleRent { get; set; }
        public decimal SettleServiceCharge { get; set; }
        public decimal SettleTax { get; set; }
        public decimal CreditAmount { get; set; }
        public string ScheduleJson { get; set; } = "";
        public int? TransferRequestId { get; set; }
    }
}
