using System.Globalization;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Helpers;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Application.Services.BookingEnds
{
    /// <summary>The rules of ending a booking on a chosen date (spec 2026-12-05), pure and static: validation, what happens to each invoice, and how the rent schedule is cut.</summary>
    public static class BookingEndRules
    {
        /// <summary>The same set as WN_Billing_GetDueBookings.</summary>
        private static readonly byte[] ActiveStatuses = { 1, 2, 5, 33 };
        private const string PendingApproval = "PendingApproval";

        /// <summary>Active statuses (1, 2, 5, 33): the ones an end applies to.</summary>
        public static bool IsActive(byte statusId) => ActiveStatuses.Contains(statusId);

        /// <summary>Null when the booking can end on <paramref name="endDate"/>, otherwise the message to show.</summary>
        public static string? Validate(BookingEndTarget b, DateTime endDate, DateTime today)
        {
            if (!ActiveStatuses.Contains(b.StatusId)) return "This booking is not active.";
            if (string.Equals(b.BookingKind, "DayPass", StringComparison.OrdinalIgnoreCase)) return "A day pass ends by itself.";
            if (endDate.Date < today.Date) return "The end date can't be in the past.";
            if (b.StartOn is DateTime start && endDate.Date < start.Date)
                return $"The end date can't be before the booking starts ({start.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}).";
            if (b.EndOn is DateTime current && endDate.Date >= current.Date)   // an open-ended booking (EndOn NULL) can end on any date
                return $"The end date must be before the booking's current end ({current.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}).";
            return null;
        }

        /// <summary>The automatic end on a notice exit date: the booking is active, not a day pass, and the date is not before it starts.
        /// Unlike End Booking the date may be in the past and may equal the booking's current end.</summary>
        public static string? ValidateAfterNotice(BookingEndTarget b, DateTime endDate)
        {
            if (!ActiveStatuses.Contains(b.StatusId)) return "This booking is not active.";
            if (string.Equals(b.BookingKind, "DayPass", StringComparison.OrdinalIgnoreCase)) return "A day pass ends by itself.";
            if (b.StartOn is DateTime start && endDate.Date < start.Date)
                return $"The end date can't be before the booking starts ({start.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}).";
            if (b.EndOn is DateTime current && endDate.Date > current.Date)
                return $"The end date can't be after the booking's current end ({current.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}).";
            return null;
        }

        /// <summary>A notice that ends its booking now: issued (or settled already) and its exit date, the last day, has passed.</summary>
        public static bool NoticeEnds(string? status, DateTime? exitDate, DateTime today) =>
            exitDate is DateTime exit && exit.Date < today.Date
            && (string.Equals(status, "Issued", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Completed", StringComparison.OrdinalIgnoreCase));

        private static bool Counts(BookingEndInvoice i) => i.StatusId is not (5 or 40 or 86);

        /// <summary>Which invoices to delete (pending approval), cancel (approved, unpaid), leave for a person (paid / part-paid) and which one to re-bill up to the end date.</summary>
        public static InvoiceEndPlan PlanInvoices(IEnumerable<BookingEndInvoice> invoices, DateTime endDate)
        {
            var del = new List<BookingEndInvoice>(); var cancel = new List<BookingEndInvoice>(); var attention = new List<BookingEndInvoice>();
            BookingEndInvoice? rebill = null;
            var end = endDate.Date;
            foreach (var i in invoices.Where(Counts).OrderBy(x => x.PeriodStart).ThenBy(x => x.Id))
            {
                bool pending = string.Equals(i.ApprovalStatus, PendingApproval, StringComparison.Ordinal);
                if (i.PeriodStart.Date > end)
                {
                    if (pending) del.Add(i);
                    else if (i.PaidTotal == 0m) cancel.Add(i);
                    else attention.Add(i);
                }
                else if (i.PeriodStart.Date <= end && end < i.PeriodEnd.Date)
                {
                    if (i.PaidTotal != 0m) { attention.Add(i); continue; }
                    rebill ??= i;
                    if (pending) del.Add(i); else cancel.Add(i);
                }
            }
            return new InvoiceEndPlan(del, cancel, attention, rebill);
        }

        /// <summary>Un-invoiced rows after the end date go; the row holding the end date is cut to it (pro rata) when it is un-invoiced or its invoice is the one being re-billed. Other invoiced rows never change.</summary>
        public static ScheduleCut CutSchedule(IReadOnlyList<BookingScheduleRow> rows, DateTime endDate, int? rebillInvoiceId)
        {
            var end = endDate.Date;
            var delete = rows.Where(r => r.InvoiceId == null && r.PeriodStart.Date > end).Select(r => r.RowNo).OrderBy(n => n).ToList();
            BookingScheduleRow? cutRow = null;
            var holder = rows.FirstOrDefault(r => r.PeriodStart.Date <= end && end < r.PeriodEnd.Date);
            if (holder != null && (holder.InvoiceId == null || (rebillInvoiceId != null && holder.InvoiceId == rebillInvoiceId)))
                cutRow = CutRow(holder, end);
            return new ScheduleCut(delete, cutRow);
        }

        /// <summary>The row cut to <paramref name="end"/> (pro rata); also used by the multi-room invoice builder.</summary>
        public static BookingScheduleRow CutRow(BookingScheduleRow row, DateTime end)
        {
            decimal months = BillingPeriods.MonthsBetween(row.PeriodStart, end);
            decimal f = row.MonthFraction > 0m ? months / row.MonthFraction : 1m;
            decimal Scale(decimal v) => RentSchedule.R2(v * f);
            decimal rentAfter = Scale(row.RentAfterDiscount), tax = Scale(row.Tax);
            return new BookingScheduleRow
            {
                RowNo = row.RowNo, DiscountType = row.DiscountType,
                DiscountValue = string.Equals(row.DiscountType, BookingScheduleMath.Amount, StringComparison.OrdinalIgnoreCase) ? Scale(row.DiscountValue) : row.DiscountValue,
                SecurityDeposit = row.SecurityDeposit,
                PeriodStart = row.PeriodStart, PeriodEnd = end, MonthFraction = months, IsShort = months < 1m,
                Label = BookingScheduleMath.Label(row.PeriodStart, end),
                MonthlyRent = Scale(row.MonthlyRent), ServiceCharge = Scale(row.ServiceCharge), RoomRent = Scale(row.RoomRent),
                DiscountAmount = Scale(row.DiscountAmount), OfferDiscount = row.OfferDiscount.HasValue ? Scale(row.OfferDiscount.Value) : null,
                RentAfterDiscount = rentAfter, Tax = tax, Total = rentAfter + tax + (row.SecurityDeposit ?? 0m),
                InvoiceId = row.InvoiceId, InvoiceNumber = row.InvoiceNumber, Locked = row.Locked,
                PaidRent = row.PaidRent, PaidServiceCharge = row.PaidServiceCharge, PaidTax = row.PaidTax,
                TransferSettled = row.TransferSettled, TransferCredit = row.TransferCredit
            };
        }
    }
}
