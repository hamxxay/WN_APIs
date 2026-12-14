using System.Globalization;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;

namespace WorkNest.Application.Services.BookingEnds
{
    /// <summary>The rules of ending one room of a multi-room booking, pure and static.</summary>
    public static class BookingRoomEndRules
    {
        public const string SingleRoom = "This booking has one room. Use End booking.";
        public const string LastRoom = "This is the booking's last room. Use End booking to end it.";
        public const string NotARoom = "This room is not part of the booking.";
        public const string AlreadyEnded = "This room has already ended.";
        public const string NotSetUp = "Ending one room is not set up yet (scripts MRQ_51–MRQ_57).";

        private static bool IsEnded(BookingRoomDto r) => string.Equals(r.RoomStatus, "Ended", StringComparison.OrdinalIgnoreCase);

        public static string? Validate(BookingRoomEndTarget b, int bookingDetailId, DateTime endDate, DateTime today)
        {
            if (!BookingEndRules.IsActive(b.StatusId)) return "This booking is not active.";
            if (string.Equals(b.BookingKind, "DayPass", StringComparison.OrdinalIgnoreCase)) return "A day pass ends by itself.";
            if (b.Rooms.Count < 2) return SingleRoom;
            var room = b.Rooms.FirstOrDefault(r => r.BookingDetailId == bookingDetailId);
            if (room == null) return NotARoom;
            if (IsEnded(room)) return AlreadyEnded;
            if (!b.Rooms.Any(r => r.BookingDetailId != bookingDetailId && !IsEnded(r))) return LastRoom;
            if (endDate.Date < today.Date) return "The end date can't be in the past.";
            if (b.StartOn is DateTime start && endDate.Date < start.Date)
                return $"The end date can't be before the booking starts ({start.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}).";
            if (b.EndOn is DateTime end && endDate.Date >= end.Date)
                return $"The end date must be before the booking's end ({end.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}). To end every room, use End booking.";
            return null;
        }

        public static decimal SuggestDeposit(decimal roomMonthlyRent, int depositMonths, decimal depositFree)
            => Math.Min(Math.Round(roomMonthlyRent * depositMonths, 2), Math.Max(depositFree, 0m));

        public static string? ValidateDeposit(DepositChoice c, decimal depositFree, SdaInvoiceOption? invoice, IReadOnlyCollection<int> removedInvoiceIds)
        {
            var action = c.Action ?? "";
            bool keep = action.Equals("Keep", StringComparison.OrdinalIgnoreCase);
            bool adjust = action.Equals("Adjust", StringComparison.OrdinalIgnoreCase);
            bool refund = action.Equals("Refund", StringComparison.OrdinalIgnoreCase);
            if (!keep && !adjust && !refund) return "Choose what happens to the room's deposit: keep, adjust or refund.";
            if (c.Amount < 0m) return "The deposit amount can't be negative.";
            if (keep) return null;
            if (c.Amount <= 0m) return "Enter the deposit amount.";
            if (c.Amount > depositFree) return $"The deposit free to use is PKR {depositFree.ToString("N2", CultureInfo.InvariantCulture)}.";
            if (adjust)
            {
                if (invoice == null) return "Choose the unpaid invoice to adjust against.";
                if (removedInvoiceIds.Contains(invoice.InvoiceId)) return "This invoice is re-billed by the room end. Choose another invoice.";
                if (c.Amount > invoice.NetAmount) return $"The amount is more than the invoice balance of PKR {invoice.NetAmount.ToString("N2", CultureInfo.InvariantCulture)}.";
                if (invoice.IsWht && c.Amount != invoice.NetAmount) return $"A WHT invoice can only be paid in full from the deposit (PKR {invoice.NetAmount.ToString("N2", CultureInfo.InvariantCulture)}).";
            }
            return null;
        }

        public static RoomEndInvoicePlan PlanInvoices(IEnumerable<RoomEndInvoice> invoices, DateTime endDate)
        {
            var del = new List<RoomEndInvoice>(); var cancel = new List<RoomEndInvoice>(); var attention = new List<RoomEndInvoice>();
            var end = endDate.Date;
            foreach (var i in invoices.Where(x => x.StatusId is not (5 or 40 or 86) && x.PeriodEnd.Date > end).OrderBy(x => x.PeriodStart).ThenBy(x => x.Id))
            {
                if (i.SecurityDepositAmount > 0m || i.PaidTotal != 0m) attention.Add(i);
                else if (string.Equals(i.ApprovalStatus, "PendingApproval", StringComparison.Ordinal)) del.Add(i);
                else cancel.Add(i);
            }
            return new RoomEndInvoicePlan(del, cancel, attention);
        }

        public static ScheduleCut CutRoomSchedule(IReadOnlyList<BookingScheduleRow> roomRows, DateTime endDate, IReadOnlyCollection<int> removedInvoiceIds)
        {
            var end = endDate.Date;
            var delete = roomRows.Where(r => r.InvoiceId == null && r.PeriodStart.Date > end).Select(r => r.RowNo).OrderBy(n => n).ToList();
            BookingScheduleRow? cut = null;
            var holder = roomRows.FirstOrDefault(r => r.PeriodStart.Date <= end && end < r.PeriodEnd.Date);
            if (holder != null && (holder.InvoiceId == null || removedInvoiceIds.Contains(holder.InvoiceId.Value)))
                cut = BookingEndRules.CutRow(holder, end);
            return new ScheduleCut(delete, cut);
        }
    }
}
