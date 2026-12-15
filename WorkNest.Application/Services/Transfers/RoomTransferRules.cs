using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.DTOs.Transfer;
using WorkNest.Application.Services.BookingEnds;
using WorkNest.Application.Services.BookingSchedules;

namespace WorkNest.Application.Services.Transfers
{
    /// <summary>Transfer of one room of a multi-room booking: the room-only checks and the plan input (pure, static).</summary>
    public static class RoomTransferRules
    {
        public const string MonthlyNotAllowed = "A room of a multi-room booking settles months already invoiced at once: choose \"Settle now\".";

        private static decimal R2(decimal v) => BookingScheduleMath.Round2(v);

        /// <param name="effective">The effective date the plan uses (the service passes EffectiveDate ?? the business clock's today).</param>
        public static List<string> Check(RoomTransferFacts f, TransferPlanRequest req, DateTime? effective = null)
        {
            var errors = new List<string>();
            var eff = (effective ?? req.EffectiveDate ?? DateTime.Today).Date;
            if (f.RoomStatus != "Active" || f.RoomEndDate != null) errors.Add("This room has already ended or been transferred.");
            if (f.ActiveRoomSpaceIds.Contains(req.NewSpaceId)) errors.Add($"{f.NewSpaceName} is already a room of this booking.");
            else if (f.RoomSpaceIdsEver.Contains(req.NewSpaceId)) errors.Add($"{f.NewSpaceName} was already a room of this booking.");
            if (f.TargetTaken) errors.Add("The target space is not available for the remaining term.");
            if (!f.NewIsActive) errors.Add("Target space not found or is inactive.");
            if (f.NewLocationId != f.LocationId) errors.Add($"The new space must be at the same location ({f.LocationName}).");
            if (eff <= f.RoomStart.Date || eff > f.ContractEnd.Date)
                errors.Add($"The effective date must be after the room's start ({f.RoomStart:yyyy-MM-dd}) and on or before the booking's end ({f.ContractEnd:yyyy-MM-dd}).");
            if (f.BlockingInvoiceCount > 0) errors.Add($"Transfer blocked: {f.BlockingInvoiceCount} unpaid invoice(s) exist on this booking.{f.CombinedInvoiceNote}");
            if ((req.PrepaidMode ?? "atonce").Trim().ToLowerInvariant() == "monthly") errors.Add(MonthlyNotAllowed);
            var pct = RoomDiscountPercent(f);
            if (pct > f.TargetDiscountCap) errors.Add($"The discount ({pct:0.##}%) is above the {f.TargetDiscountCap:0.##}% cap of the new space.");
            return errors;
        }

        /// <summary>The room's discount as a percent of its rent (what the new space's cap is compared with).</summary>
        public static decimal RoomDiscountPercent(RoomTransferFacts f)
        {
            if (string.Equals(f.DiscountMode, "Total", StringComparison.OrdinalIgnoreCase)) return f.DiscountPercent ?? 0m;
            var amount = f.RoomDiscountAmount ?? 0m;
            if (string.Equals(f.RoomDiscountType, "Percentage", StringComparison.OrdinalIgnoreCase)) return amount;
            return f.MonthlyRent == 0m ? 0m : R2(amount / f.MonthlyRent * 100m);
        }

        public static TransferPlanInput BuildInput(RoomTransferFacts f, IReadOnlyList<BookingScheduleRow> roomRows, decimal taxPercent, decimal supportRate, DateTime effective)
        {
            int oldSeats = Math.Max(1, f.Seats);
            return new TransferPlanInput
            {
                BookingId = f.BookingId, NewSpaceId = f.NewSpaceId, NewSpaceName = f.NewSpaceName,
                EffectiveDate = effective, ContractEnd = f.ContractEnd, OldRows = roomRows,
                OldSeats = oldSeats, OldPerSeatPrice = R2(f.MonthlyRent / oldSeats), OldDeposit = f.RoomDeposit,
                NewSeats = Math.Max(1, f.NewCapacity), ListPerSeatPrice = f.ListPerSeatPrice,
                SecurityDepositMonths = f.SecurityDepositMonths, TaxPercent = taxPercent, SupportRate = supportRate,
                DiscountCapPercent = f.TargetDiscountCap
            };
        }

        /// <summary>The old room's month that holds the day before <paramref name="effective"/>, cut to that day (the end-booking cut),
        /// as the @OldRoomCutJson object of WN_BookingRoom_Transfer. Null when no un-invoiced month straddles the effective date.</summary>
        public static string? OldRoomCutJson(IReadOnlyList<BookingScheduleRow> roomRows, DateTime effective)
        {
            var end = effective.Date.AddDays(-1);
            var holder = roomRows.FirstOrDefault(r => !r.Locked && r.PeriodStart.Date <= end && end < r.PeriodEnd.Date);
            if (holder == null) return null;
            var c = BookingEndRules.CutRow(holder, end);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                rowNo = c.RowNo, periodEnd = c.PeriodEnd.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                monthFraction = c.MonthFraction, monthlyRent = c.MonthlyRent, serviceCharge = c.ServiceCharge, roomRent = c.RoomRent,
                discountValue = c.DiscountValue, discountAmount = c.DiscountAmount, offerDiscount = c.OfferDiscount,
                rentAfterDiscount = c.RentAfterDiscount, tax = c.Tax, total = c.Total
            });
        }

        public static RoomTransferExecuteArgs ToArgs(TransferPlanResult r, TransferPlanRequest req, RoomTransferFacts f, DateTime effective, int? actorId, string? email, int? requestId) => new()
        {
            BookingId = f.BookingId, BookingDetailId = f.BookingDetailId, NewSpaceId = req.NewSpaceId, EffectiveDate = effective.Date,
            TransferFee = req.TransferFee, Notes = req.Note, UpdatedById = actorId, UserEmail = email,
            PerSeatPrice = r.Plan.PerSeatPrice, NewDeposit = r.Plan.NewDeposit,
            SettleRent = r.SettleRent, SettleServiceCharge = r.SettleServiceCharge, SettleTax = r.SettleTax, CreditAmount = r.CreditAmount,
            ScheduleJson = TransferPlanCalculator.ToScheduleJson(r.Rows), TransferRequestId = requestId
        };
    }
}
