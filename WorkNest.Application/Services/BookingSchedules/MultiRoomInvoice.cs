using System.Globalization;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Services.BookingEnds;

namespace WorkNest.Application.Services.BookingSchedules
{
    /// <summary>One invoice line of a multi-room invoice: a room's rent, or the "Discount on total" line.</summary>
    public sealed class MultiRoomInvoiceLine
    {
        /// <summary>The room (WN_BookingDetails.Id) of a rent line; null on the Total-discount line.</summary>
        public int? BookingDetailId { get; set; }
        public string Description { get; set; } = "";
        public decimal Quantity { get; set; } = 1m;
        public decimal UnitPrice { get; set; }
        public decimal DiscountAmount { get; set; }
        public byte ChargeTypeId { get; set; } = 1;
    }

    /// <summary>The lines of one multi-room invoice.</summary>
    public sealed class MultiRoomInvoice
    {
        public List<MultiRoomInvoiceLine> RoomLines { get; set; } = new();
        public MultiRoomInvoiceLine? TotalDiscountLine { get; set; }
        /// <summary>The names of the rooms that have a line, joined by ", ".</summary>
        public string RoomsLabel { get; set; } = "";
        /// <summary>The transfer-credit line (TRF_02 balance taken by this invoice); null when no credit is taken.</summary>
        public MultiRoomInvoiceLine? CreditLine { get; set; }
        /// <summary>Room lines, then the discount line and the transfer-credit line when there are.</summary>
        public IEnumerable<MultiRoomInvoiceLine> AllLines
        {
            get
            {
                IEnumerable<MultiRoomInvoiceLine> all = RoomLines;
                if (TotalDiscountLine != null) all = all.Append(TotalDiscountLine);
                if (CreditLine != null) all = all.Append(CreditLine);
                return all;
            }
        }
    }

    /// <summary>The invoice of a multi-room booking (spec 2026-12-14, 3.3 / 3.4), pure and static: a rent line per active room, a prorated line for a room that ended, and the optional "Discount on total" line.</summary>
    public static class MultiRoomInvoiceMath
    {
        public const string PerRoom = "PerRoom";
        public const string Total = "Total";
        public const string NoScheduleMessage = "This booking has several rooms but no rent schedule, so it can't be invoiced. Restore its rent schedule first.";
        public const string NotSetUpMessage = "Invoices for bookings with several rooms are not set up yet (database scripts MRQ_41 and MRQ_42). Ask your administrator to run them.";

        public static string RoomLineText(string room, DateTime start, DateTime end, bool ended)
        {
            var c = CultureInfo.InvariantCulture;
            return $"{room}: rent for {start.ToString("MMM d, yyyy", c)} to {end.ToString("MMM d, yyyy", c)}" + (ended ? " (room ended)" : "");
        }

        public static string TotalDiscountText(decimal? percent) =>
            percent.HasValue ? string.Create(CultureInfo.InvariantCulture, $"Discount on total ({percent.Value:0.##}%)") : "Discount on total";

        public const string CreditLineText = "Transfer credit (room transfer)";

        /// <summary>The line that carries the transfer credit an invoice takes, so the lines add up to the header discount.</summary>
        public static MultiRoomInvoiceLine CreditLine(decimal credit) => new()
        {
            Description = CreditLineText, Quantity = 1m, UnitPrice = 0m, DiscountAmount = credit, ChargeTypeId = 1, BookingDetailId = null
        };

        private static string RoomName(BookingRoomDto r) => r.SpaceName ?? r.SpaceCode ?? "Room";

        /// <summary>Builds the room lines, the optional Total-discount line and the invoice figures from the combined rows the path picked and each room's own rows.</summary>
        public static (MultiRoomInvoice Invoice, ScheduleInvoiceFigures Figures) Build(
            IReadOnlyList<BookingScheduleRow> group, BookingRoomsInfo rooms,
            IReadOnlyDictionary<int, IReadOnlyList<BookingScheduleRow>> roomRows, decimal taxPercent)
        {
            var R2 = (Func<decimal, decimal>)BookingScheduleMath.Round2;
            var combined = group.OrderBy(r => r.RowNo).ToList();
            var lastEnd = combined.Max(c => c.PeriodEnd).Date;
            bool total = string.Equals(rooms.DiscountMode, Total, StringComparison.OrdinalIgnoreCase);
            var perRoomKept = new List<(BookingRoomDto Room, List<BookingScheduleRow> Rows)>();
            var keptByRowNo = new SortedDictionary<int, List<BookingScheduleRow>>();

            foreach (var room in rooms.Rooms)
            {
                var kept = new List<BookingScheduleRow>();
                roomRows.TryGetValue(room.BookingDetailId, out var own);
                foreach (var c in combined)
                {
                    var row = own?.FirstOrDefault(r => r.RowNo == c.RowNo);
                    if (row == null) continue;
                    var end = c.PeriodEnd.Date;
                    if (room.RoomEndDate is DateTime re && re.Date < end) end = re.Date;
                    if (row.PeriodStart.Date > end) continue;
                    if (row.PeriodEnd.Date > end) row = BookingEndRules.CutRow(row, end);
                    kept.Add(row);
                    if (!keptByRowNo.TryGetValue(c.RowNo, out var l)) keptByRowNo[c.RowNo] = l = new List<BookingScheduleRow>();
                    l.Add(row);
                }
                if (kept.Count > 0) perRoomKept.Add((room, kept));
            }
            if (perRoomKept.Count == 0) throw new InvalidOperationException("No room of this booking is active in this period.");

            var invoice = new MultiRoomInvoice();
            foreach (var (room, kept) in perRoomKept)
            {
                bool ended = room.RoomEndDate is DateTime re && re.Date < lastEnd;
                invoice.RoomLines.Add(new MultiRoomInvoiceLine
                {
                    BookingDetailId = room.BookingDetailId,
                    Description = RoomLineText(RoomName(room), kept.Min(r => r.PeriodStart), kept.Max(r => r.PeriodEnd), ended),
                    UnitPrice = R2(kept.Sum(r => r.MonthlyRent)),
                    DiscountAmount = R2(total ? kept.Sum(r => r.OfferDiscount ?? 0m) : kept.Sum(r => r.DiscountAmount + (r.OfferDiscount ?? 0m)))
                });
            }
            invoice.RoomsLabel = string.Join(", ", perRoomKept.Select(p => RoomName(p.Room)));

            if (total)
            {
                decimal sum = 0m; var pcts = new List<decimal>();
                foreach (var (_, list) in keptByRowNo)
                {
                    var first = list[0];
                    decimal pct = BookingScheduleMath.NormalizeDiscountType(first.DiscountType) == BookingScheduleMath.Percentage
                        ? first.DiscountValue : rooms.DiscountPercent ?? 0m;
                    pcts.Add(pct);
                    decimal d = R2(pct / 100m * list.Sum(r => r.MonthlyRent));
                    d = Math.Min(d, list.Sum(r => r.MonthlyRent - (r.OfferDiscount ?? 0m)));
                    sum += Math.Max(0m, d);
                }
                sum = R2(sum);
                if (sum > 0m)
                    invoice.TotalDiscountLine = new MultiRoomInvoiceLine
                    {
                        Description = TotalDiscountText(pcts.All(p => p == pcts[0]) ? pcts[0] : null),
                        Quantity = 1m, UnitPrice = 0m, DiscountAmount = sum, ChargeTypeId = 1, BookingDetailId = null
                    };
            }

            var all = keptByRowNo.Values.SelectMany(x => x).ToList();
            var f = BookingScheduleMath.Figures(group);
            f.Rent = R2(invoice.RoomLines.Sum(l => l.UnitPrice));
            f.Discount = R2(invoice.AllLines.Sum(l => l.DiscountAmount));
            f.OfferDiscount = R2(all.Sum(r => r.OfferDiscount ?? 0m));
            f.RentAfterDiscount = f.Rent - f.Discount;
            decimal service = R2(all.Sum(r => r.ServiceCharge));
            if (service > f.RentAfterDiscount) { service = f.RentAfterDiscount; f.Tax = R2(service * taxPercent / 100m); }
            else f.Tax = R2(all.Sum(r => r.Tax));
            f.ServiceCharge = service;
            f.Deposit = R2(all.Sum(r => r.SecurityDeposit ?? 0m));
            f.GrandTotal = f.RentAfterDiscount + f.Tax + f.Deposit;
            f.RoomRentExclTax = Math.Max(0m, f.RentAfterDiscount - f.ServiceCharge);
            f.TransferCredit = 0m; f.HasDifferenceRows = false;
            return (invoice, f);
        }
    }
}
