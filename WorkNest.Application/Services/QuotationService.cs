using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    public class QuotationService : IQuotationService
    {
        private readonly IDbRepository _db;
        private readonly IEmailService _email;
        private readonly IPdfService _pdf;

        private readonly IBusinessClock _clock;
        private readonly IOffersRepository? _offers;
        private readonly IQuotationApprovalRepository? _approvals;
        private readonly IRentScheduleRepository? _schedules;
        private readonly IQuotationRoomsRepository? _rooms;
        private readonly IBookingRoomsRepository? _bookingRooms;

        public QuotationService(IDbRepository db, IEmailService email, IPdfService pdf, IBusinessClock clock, IOffersRepository? offers = null,
            IQuotationApprovalRepository? approvals = null, IRentScheduleRepository? schedules = null, IQuotationRoomsRepository? rooms = null,
            IBookingRoomsRepository? bookingRooms = null)
        {
            _bookingRooms = bookingRooms;
            _rooms = rooms;
            _schedules = schedules;
            _approvals = approvals;
            _offers = offers;
            _clock = clock;
            _db = db;
            _email = email;
            _pdf = pdf;
        }

        /// <summary>True once QAPR_01 has run (never throws: a problem reading it means "not set up", the old behaviour).</summary>
        private async Task<bool> ApprovalSetUpAsync()
        {
            if (_approvals == null) return false;
            try { return await _approvals.IsSetUpAsync(); } catch (Exception) { return false; }
        }

        /// <summary>True once CQ_01 has run (never throws: a problem reading it means "not set up", the old behaviour).</summary>
        private async Task<bool> ScheduleSetUpAsync()
        {
            if (_schedules == null) return false;
            try { return await _schedules.IsSetUpAsync(); } catch (Exception) { return false; }
        }

        public Task<bool> IsRentScheduleSetUpAsync() => ScheduleSetUpAsync();

        /// <summary>True once OFFER_02 has run (never throws: a problem reading it means "not yet": offers are then not applied to table quotations).</summary>
        private async Task<bool> OfferColumnReadyAsync()
        {
            if (_schedules == null) return false;
            try { return await _schedules.HasOfferColumnAsync(); } catch (Exception) { return false; }
        }

        /// <summary>
        /// The offer a table quotation is worked out with (OFFER_02), never anything the client sent: the offer running NOW for the space's location, or,
        /// for a new version, the source's snapshot while the space and base price are unchanged (rule 9b; never a new running offer). Null = no offer
        /// (meeting room, no running offer, OFFER_02 not run yet).
        /// </summary>
        private async Task<OfferDto?> ResolveTableOfferAsync(QuotationRequest request, Pricing pr, VersionTarget? version)
        {
            if (pr.Space.Category == "MeetingRoom" || _offers == null || !await OfferColumnReadyAsync()) return null;
            if (version != null)
            {
                var src = version.SourceOffer;
                bool samePlace = request.SpaceId == version.SourceSpaceId
                    && (version.SourcePerSeat == null || Math.Abs(pr.PerSeatBasePrice - version.SourcePerSeat.Value) <= 0.005m);
                if (src == null || !src.HasOffer || !samePlace) return null;
                return new OfferDto
                {
                    OfferId = src.OfferId!.Value, Name = src.OfferName ?? "", DiscountType = src.OfferDiscountType ?? "PERCENT",
                    DiscountValue = src.OfferDiscountValue ?? 0m, ApplyTo = src.OfferApplyTo ?? "FIRST_PERIOD", ApplyToDeposit = src.OfferApplyToDeposit ?? false
                };
            }
            return await _offers.GetRunningAsync(pr.SpaceLocationId, _clock.Now);
        }

        /// <summary>The offer (as stored on a quotation: type, value, apply-to) as the table maths wants it, for the quotation's own start and billing period.</summary>
        private static RentSchedule.ScheduleOffer? StoredTableOffer(QuotationResponse q) =>
            q.OfferId is > 0 && (q.OfferDiscountValue ?? 0m) > 0m
                ? RentSchedule.ScheduleOffer.From(q.OfferDiscountType, q.OfferDiscountValue ?? 0m, q.OfferApplyTo, q.StartDateTime, q.BillingPeriodMonths > 0 ? q.BillingPeriodMonths : 3)
                : null;

        /// <summary>The snapshot columns of a table quotation: the offer's figures are the table's TOTALS (the rent differs from month to month, so there is no single "final monthly rent").</summary>
        private static OfferSnapshot TableSnapshot(OfferDto offer, ScheduleTotalsDto t) => new()
        {
            OfferId = offer.OfferId, OfferName = offer.Name, OfferDiscountType = offer.DiscountType, OfferDiscountValue = offer.DiscountValue,
            OfferApplyTo = offer.ApplyTo, OfferApplyToDeposit = offer.ApplyToDeposit,
            OfferDiscountAmount = t.OfferDiscount, ManualDiscountAmount = t.DiscountAmount,
            FinalMonthlyRent = null, FinalSecurityDeposit = t.SecurityDeposit
        };

        private async Task<string?> UserNameAsync(int? userId)
        {
            if (userId is not > 0) return null;
            try
            {
                var u = await _db.GetUserByIdAsync(userId.Value);
                return u != null && u.TryGetValue("Name", out var n) ? n?.ToString() : null;
            }
            catch (Exception) { return null; }
        }

        private static DateTime? ParseDateSafely(object? value)
        {
            if (value == null) return null;
            if (value is DateTime dt) return dt;
            if (value is DateOnly dOnly) return dOnly.ToDateTime(TimeOnly.MinValue);
            if (DateTime.TryParse(value.ToString(), out var parsed)) return parsed;
            return null;
        }

        private async Task<(decimal Hourly, decimal Daily, decimal Monthly, decimal SecurityDeposit, string Category, string SpaceName, string SpaceCode, int Capacity, decimal MaxDiscountPercent, string SpaceTypeName)> ResolveSpaceDetailsAsync(int spaceId)
        {
            var (rows, _) = await _db.GetSpacesAsync(1, 10000, null);
            var spaceRow = rows.FirstOrDefault(r => Convert.ToInt32(r["Id"]) == spaceId);
            if (spaceRow == null) throw new InvalidOperationException("Space not found.");

            string spaceName = spaceRow["Name"]?.ToString() ?? "";
            string spaceCode = spaceRow["Code"]?.ToString() ?? "";
            int capacity = spaceRow.ContainsKey("Capacity") && spaceRow["Capacity"] != null ? Convert.ToInt32(spaceRow["Capacity"]) : 1;
            decimal maxDiscountPercent = spaceRow.ContainsKey("MaxDiscountPercent") && spaceRow["MaxDiscountPercent"] != null ? Convert.ToDecimal(spaceRow["MaxDiscountPercent"]) : 20.00m;
            string category = spaceRow["SpaceTypeName"]?.ToString() ?? "";

            // PRC_02: the price is the space's WN_SpaceConfig row (location + space type), as WN_Bookings_Insert charges it:
            // PricePerMonth per seat (private office, shared space), PricePerHour (meeting room). 0 / missing = no price (no
            // fallback to WN_SpacePricing or fixed amounts); CreateQuotationAsync then asks for a price.
            var cfg = await _db.GetSpaceConfigPriceAsync(spaceId);
            decimal secDeposit = SpaceConfigPricing.Money(cfg, "SecurityDeposit");
            decimal hourly = SpaceConfigPricing.Money(cfg, "PricePerHour");
            decimal daily = SpaceConfigPricing.Money(cfg, "PricePerDay");
            decimal monthly = SpaceConfigPricing.Money(cfg, "PricePerMonth");

            if (category.Contains("Private") || category.Contains("private"))
            {
                category = "PrivateOffice";
                if (secDeposit == 0) secDeposit = monthly * capacity;
            }
            else if (category.Contains("Shared") || category.Contains("shared") || category.Contains("Coworking") || category.Contains("coworking"))
            {
                category = "SharedSpace";
            }
            else if (category.Contains("Meeting") || category.Contains("meeting") || category.Contains("Conference") || category.Contains("conference"))
            {
                category = "MeetingRoom";
            }

            return (hourly, daily, monthly, secDeposit, category, spaceName, spaceCode, capacity, maxDiscountPercent, spaceRow["SpaceTypeName"]?.ToString() ?? "");
        }

        public Task<QuotationResponse> CreateQuotationAsync(QuotationRequest request, int? createdById)
            => CreateCoreAsync(request, createdById, null);

        /// <summary>A new version of an existing quotation built from the staff form (same number, next version, Draft).</summary>
        private sealed record VersionTarget(int SourceId, string QuotationNumber, int Version, int SourceSpaceId, decimal? SourcePerSeat,
            OfferSnapshot? SourceOffer, string? FromDiscount);

        private sealed record Pricing(
            (decimal Hourly, decimal Daily, decimal Monthly, decimal SecurityDeposit, string Category, string SpaceName, string SpaceCode, int Capacity, decimal MaxDiscountPercent, string SpaceTypeName) Space,
            decimal PerSeatBasePrice, int Capacity, decimal MonthlyBasePrice, string DiscountType, decimal DiscountValue, int? SpaceLocationId,
            decimal MaxDiscountCap, string OfferingTypeDbValue, decimal DiscountPercentage, int SecurityDepositMonths, decimal SecurityDeposit);

        /// <summary>The space, price, capped discount and deposit a quotation form works out to (shared by the quotation and the rent schedule preview).</summary>
        private async Task<Pricing> ResolvePricingAsync(QuotationRequest request)
        {
            var spaceDetails = await ResolveSpaceDetailsAsync(request.SpaceId);

            // No price in the space configuration: a quotation needs one (a base price entered by staff for offices / shared spaces).
            bool noConfigPrice = spaceDetails.Category == "MeetingRoom"
                ? spaceDetails.Hourly <= 0 && spaceDetails.Daily <= 0
                : spaceDetails.Monthly <= 0;
            if (noConfigPrice && !(request.PerSeatBasePrice.HasValue && request.PerSeatBasePrice.Value > 0 && spaceDetails.Category != "MeetingRoom"))
                throw new ArgumentException($"No price is set for {spaceDetails.SpaceName} in the space configuration, so it cannot be quoted. Set its price first.");

            // Base price validation: can only be increased, NOT decreased below standard space rate
            if (request.PerSeatBasePrice.HasValue && request.PerSeatBasePrice.Value > 0)
            {
                if (request.PerSeatBasePrice.Value < spaceDetails.Monthly)
                {
                    throw new ArgumentException($"Base price for {spaceDetails.SpaceName} is locked and can only be increased. Minimum allowed base price is PKR {spaceDetails.Monthly:N0}.");
                }
            }

            // PerSeatBasePrice, Capacity, MonthlyBasePrice calculations
            decimal perSeatBasePrice = request.PerSeatBasePrice.HasValue && request.PerSeatBasePrice.Value > 0
                ? request.PerSeatBasePrice.Value
                : spaceDetails.Monthly;
            int capacity = spaceDetails.Capacity;
            decimal monthlyBasePrice = perSeatBasePrice * capacity;

            // Validate discount
            var discountType = string.IsNullOrWhiteSpace(request.DiscountType) ? "Percentage" : request.DiscountType;
            var discountValue = request.DiscountValue > 0 ? request.DiscountValue : request.DiscountPercentage;

            // Offering type cap from dbo.WN_OfferingType: the row of this id at the space's location, else the same id at any
            // location (Q8). No row = no cap: a manual discount cannot be checked and is refused. Nothing is hardcoded.
            int? spaceLocationId = await _db.GetSpaceLocationIdAsync(request.SpaceId);
            var offeringTypes = (await _db.GetOfferingTypesAsync()).ToList();
            var matchedOt = OfferingTypeLookup.Find(offeringTypes, request.OfferingTypeId, request.OfferingType, spaceLocationId);
            decimal? offeringCap = OfferingTypeLookup.CapOf(matchedOt);
            if (offeringCap == null && discountValue > 0)
                throw new ArgumentException(OfferingTypeLookup.NotSetUpMessage);

            int resolvedOfferingTypeId = matchedOt != null ? Convert.ToInt32(matchedOt["Id"])
                : (request.OfferingTypeId is > 0 ? request.OfferingTypeId.Value : (int.TryParse(request.OfferingType, out var reqOtId) && reqOtId > 0 ? reqOtId : 1));
            decimal baseCap = offeringCap ?? 0m;
            bool isMeetingRoom = spaceDetails.Category == "MeetingRoom";
            var limits = QuotationDiscountCap.Compute(baseCap, isMeetingRoom, offeringCap != null ? spaceDetails.Monthly : 0m, perSeatBasePrice, capacity, monthlyBasePrice);
            decimal maxDiscountCap = limits.MaxPercent;
            string offeringTypeDbValue = resolvedOfferingTypeId.ToString();

            // Q10: the cap checks the MANUAL discount only (an offer is never passed in here).
            if (discountType == "Percentage" || discountType == "Percent")
            {
                if (discountValue > maxDiscountCap)
                    discountValue = maxDiscountCap;
            }
            else if (discountType == "Fixed" || discountType == "Amount")
            {
                if (discountValue > limits.MaxFixed)
                    discountValue = limits.MaxFixed;
            }

            // For backward compat: if DiscountType is Percentage, keep discountPercentage
            decimal discountPercentage = (discountType == "Percentage" || discountType == "Percent") ? discountValue : 0;

            // Security deposit: months for the space kind (private 0-3, default 2; shared / meeting room 0) and the amount
            // = months x monthly rent x (1 - the rent's discount; a fixed amount as its share of one month's rent).
            // SecurityDepositOverride is no longer used (kept on the request so older clients still bind).
            var depositKind = SecurityDepositRules.KindOf(spaceDetails.Category, spaceDetails.SpaceTypeName);
            int securityDepositMonths = SecurityDepositRules.ResolveMonths(depositKind, request.SecurityDepositMonths);
            decimal securityDeposit = SecurityDepositRules.Amount(securityDepositMonths, monthlyBasePrice,
                SecurityDepositRules.DiscountFraction(discountType, discountValue, monthlyBasePrice));

            return new Pricing(spaceDetails, perSeatBasePrice, capacity, monthlyBasePrice, discountType, discountValue, spaceLocationId,
                maxDiscountCap, offeringTypeDbValue, discountPercentage, securityDepositMonths, securityDeposit);
        }

        /// <summary>The month-by-month table for a form: the user's rows (validated) or the default table built from the form's discount and deposit.</summary>
        private async Task<RentScheduleDto> BuildScheduleAsync(QuotationRequest request, Pricing pr, IReadOnlyList<ScheduleInputRow>? rows, OfferDto? offer = null)
        {
            var periods = RentSchedule.BuildPeriods(request.StartDateTime, request.EndDateTime);
            var (taxPct, taxApplicable) = await _db.GetSupportTaxRateAsync(null, request.SpaceId);
            var inputs = new RentSchedule.Inputs(pr.PerSeatBasePrice, pr.Capacity, RentSchedule.DefaultSupportRate, taxApplicable ? taxPct : 0m);

            // OFFER_02: the offer takes room rent only, per row (the first invoice's rows for FIRST_PERIOD, every row for WHOLE_TERM); with "apply to
            // deposit" the table's deposit is reduced exactly as for a quotation without a table (OfferPricing.Deposit). The deposits in the rows are FINAL.
            RentSchedule.ScheduleOffer? tableOffer = null;
            decimal deposit = pr.SecurityDeposit;
            if (offer != null)
            {
                int bpm = request.BillingPeriodMonths is > 0 ? request.BillingPeriodMonths.Value : 3;
                tableOffer = RentSchedule.ScheduleOffer.From(offer.DiscountType, offer.DiscountValue, offer.ApplyTo, request.StartDateTime, bpm);
                deposit = OfferPricing.Deposit(pr.SecurityDeposit, pr.SecurityDepositMonths, offer.DiscountType, offer.DiscountValue, offer.ApplyToDeposit);
            }

            var input = rows == null
                ? RentSchedule.DefaultRows(periods, pr.DiscountType, pr.DiscountValue, deposit)
                : RentSchedule.ValidateRows(periods, rows, request.SecurityDepositOverride ?? deposit);   // clients send the override when the user changes the total
            var computed = RentSchedule.Compute(periods, inputs, input, deposit, tableOffer);
            ApplyDiscountCap(computed, pr.MaxDiscountCap);   // the cap checks the MANUAL discount only (Totals.DiscountAmount)
            return computed;
        }

        /// <summary>
        /// The whole-contract discount cap: total rent at the base price x cap % = the most the table may take off in total
        /// (e.g. 15% cap, 2,100,000 rent for the year: at most 315,000 off, spread over the months any way).
        /// </summary>
        public static void ApplyDiscountCap(RentScheduleDto schedule, decimal capPercent)
        {
            decimal cap = Math.Max(0m, capPercent);
            decimal max = Math.Round(schedule.Totals.MonthlyRent * cap / 100m, 2);
            schedule.MaxDiscountPercent = cap;
            schedule.MaxDiscountAmount = max;
            schedule.OverDiscountCap = schedule.Totals.DiscountAmount > max + 0.01m;
        }

        /// <summary>The cap % of a saved quotation with a table: its offering type's cap, widened for a raised base price as on create. Null = no cap.</summary>
        private async Task<decimal?> StoredCapPercentAsync(QuotationResponse q)
        {
            if (q.Schedule == null || q.MaxDiscountPercent is not decimal offeringCap || offeringCap <= 0m) return null;
            decimal standardPerSeat = 0m;
            try { standardPerSeat = (await ResolveSpaceDetailsAsync(q.SpaceId)).Monthly; } catch (Exception) { /* no space row: the plain cap */ }
            return QuotationDiscountCap.Compute(offeringCap, false, standardPerSeat, q.Schedule.PerSeatPrice, q.Schedule.Seats,
                q.Schedule.PerSeatPrice * q.Schedule.Seats).MaxPercent;
        }

        public static string DiscountCapMessage(RentScheduleDto schedule) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "The table's discounts come to PKR {0:N0}, more than the {1:0.##}% cap for this space (at most PKR {2:N0} over the whole contract). Lower the discounts.",
                schedule.Totals.DiscountAmount, schedule.MaxDiscountPercent ?? 0m, schedule.MaxDiscountAmount ?? 0m);

        public async Task<RentScheduleDto> PreviewScheduleAsync(SchedulePreviewRequest request)
        {
            if (!await ScheduleSetUpAsync()) throw new RentScheduleNotSetUpException();
            if (request.Rooms is { Count: >= 2 }) return (await PreviewMultiRoomAsync(request)).Combined;   // 2+ rooms: the combined table
            SecurityDepositRules.EnsureValidMonths(request.SecurityDepositMonths);
            var pr = await ResolvePricingAsync(request);
            if (pr.Space.Category == "MeetingRoom") throw new ArgumentException("A meeting room has no rent schedule.");
            return await BuildScheduleAsync(request, pr, request.Rows, await ResolveTableOfferAsync(request, pr, await PreviewVersionAsync(request)));
        }

        /// <summary>A preview made for a new version of a quotation follows the version rule (rule 9b), so it shows what saving will give. Null = a new quotation.</summary>
        private async Task<VersionTarget?> PreviewVersionAsync(SchedulePreviewRequest request)
        {
            if (request.SourceQuotationId is not > 0) return null;
            var source = await _db.GetQuotationByIdAsync(request.SourceQuotationId.Value);
            if (source == null) return null;
            OfferSnapshot? srcOffer = null;
            if (_offers != null)
            {
                try { if ((await _offers.GetSnapshotsAsync(OfferEntity.Quotation, new[] { request.SourceQuotationId.Value })).TryGetValue(request.SourceQuotationId.Value, out var s)) srcOffer = s; }
                catch (Exception) { srcOffer = null; }
            }
            decimal? srcPerSeat = source.TryGetValue("PerSeatBasePrice", out var ps) && ps != null && ps is not DBNull ? Convert.ToDecimal(ps) : null;
            return new VersionTarget(request.SourceQuotationId.Value, source["QuotationNumber"]?.ToString() ?? "", 0, Convert.ToInt32(source["SpaceId"]), srcPerSeat, srcOffer, null);
        }

        public async Task<MultiRoomPreviewDto> PreviewMultiRoomAsync(SchedulePreviewRequest request)
        {
            if (!await ScheduleSetUpAsync()) throw new RentScheduleNotSetUpException();
            // The same pricing as saving (steps 1-7 of the multi-room create); nothing is written. Total mode: the combined table's rows come as Rows.
            var build = await BuildMultiRoomAsync(request, request.Rows ?? request.Schedule, await PreviewVersionAsync(request), preview: true);
            CapCombined(build.Combined, build.Total, build.Schedules, build.Prs.Select(p => p.MaxDiscountCap).ToList());
            return new MultiRoomPreviewDto { Combined = build.Combined, Rooms = Enumerable.Range(0, build.Schedules.Count).Select(build.Room).ToList() };
        }

        /// <summary>The stored table of a quotation onto the response, and the table's totals onto the header figures (null schedule = an old quotation).</summary>
        private async Task ApplyScheduleAsync(QuotationResponse dto)
        {
            if (!await ScheduleSetUpAsync()) return;
            try
            {
                var rows = await _schedules!.GetQuotationRowsAsync(dto.Id);
                if (rows.Count == 0) return;
                var inputs = new RentSchedule.Inputs(dto.PerSeatBasePrice ?? 0m, dto.Capacity is > 0 ? dto.Capacity.Value : 1,
                    RentSchedule.DefaultSupportRate, dto.AppliedTaxPercentage);
                var first = RentSchedule.FromStored(rows, inputs, 0m);
                var sched = RentSchedule.FromStored(rows, inputs, first.Totals.SecurityDeposit);
                var t = sched.Totals;
                dto.Schedule = sched;
                try { if (await StoredCapPercentAsync(dto) is decimal capPct) ApplyDiscountCap(sched, capPct); }
                catch (Exception) { /* display only: the edit checks the cap again */ }
                dto.SubtotalAmount = t.MonthlyRent;
                dto.TotalContractAmount = t.MonthlyRent;
                dto.DiscountType = RentSchedule.Amount;
                dto.DiscountPercentage = 0m;
                dto.DiscountValue = t.DiscountAmount;
                dto.DiscountAmount = t.DiscountAmount;
                dto.SecurityDeposit = t.SecurityDeposit;
                dto.SupportChargeAmount = sched.Rows.Sum(r => r.ServiceCharge);
                dto.TaxAmount = t.Tax;
                dto.TaxAmountOnContract = t.Tax;
                dto.TaxAmountOnAdvanceRent = sched.Rows[0].Tax;
                dto.TotalAmount = t.Total;
                dto.TotalPayable = t.Total;
                if (dto.OfferId is > 0 && t.OfferDiscount > 0m)
                {
                    // OFFER_02: the table carries the offer per month; the figures shown are the table's totals (there is no single final monthly rent)
                    dto.OfferDiscountAmount = t.OfferDiscount; dto.ManualDiscountAmount = t.DiscountAmount; dto.FinalMonthlyRent = null;
                    dto.FinalSecurityDeposit = t.SecurityDeposit;
                    var firstEnd = BookingSchedules.BookingScheduleMath.FirstInvoicePeriod(dto.StartDateTime, dto.BillingPeriodMonths > 0 ? dto.BillingPeriodMonths : 3).End.Date;
                    var firstRows = sched.Rows.Where(r => r.PeriodEnd.ToDateTime(TimeOnly.MinValue) <= firstEnd).ToList();
                    dto.OfferFirstCycleDiscount = firstRows.Sum(r => r.OfferDiscount ?? 0m);
                    dto.ManualFirstCycleDiscount = firstRows.Sum(r => r.DiscountAmount);
                }
                else
                {
                    // no offer on any month: nothing of an offer is shown
                    dto.OfferId = null; dto.OfferName = null; dto.OfferDiscountType = null; dto.OfferDiscountValue = null; dto.OfferApplyTo = null;
                    dto.OfferApplyToDeposit = null; dto.OfferDiscountAmount = null; dto.ManualDiscountAmount = null; dto.FinalMonthlyRent = null;
                    dto.FinalSecurityDeposit = null; dto.OfferFirstCycleDiscount = null; dto.ManualFirstCycleDiscount = null;
                }
            }
            catch (Exception) { /* display data here: a read problem shows the quotation without its table */ }
        }

        /// <summary>
        /// A multi-room quotation (script MRQ_01): its discount mode, its rooms each with its own table (as stored) and the combined table worked
        /// out from them. A single-room quotation (no DiscountMode) gets neither. Never fails the read.
        /// </summary>
        private async Task ApplyRoomsAsync(QuotationResponse dto)
        {
            try { await LoadRoomsAsync(dto); }
            catch (Exception) { /* display data here: a read problem shows the quotation without its rooms */ }
        }

        /// <summary>
        /// For an edit or the cap check: the rooms read again WITHOUT swallowing a read problem, so a multi-room quotation whose rooms could not be read
        /// is never edited as a single room (that would rewrite the combined table from the first room's price).
        /// </summary>
        private async Task EnsureRoomsReadAsync(QuotationResponse q)
        {
            if (_rooms == null || IsMultiRoom(q)) return;
            try { await LoadRoomsAsync(q); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException("The rooms of this quotation could not be read, so nothing was changed. Please try again.");
            }
            if (!string.IsNullOrWhiteSpace(q.DiscountMode) && !IsMultiRoom(q))
                throw new InvalidOperationException("The rooms of this quotation could not be read, so nothing was changed. Please try again.");
        }

        /// <summary>The rooms onto the response (see <see cref="ApplyRoomsAsync"/>); throws on a read problem.</summary>
        private async Task LoadRoomsAsync(QuotationResponse dto)
        {
            // Before MRQ_01 (or after it is rolled back) every quotation is single-room: nothing of the rooms tables is read.
            if (_rooms == null || !await RoomsSetUpAsync()) return;
            {
                string? stored = await _rooms.GetDiscountModeAsync(dto.Id);
                if (string.IsNullOrWhiteSpace(stored)) return;
                string mode = MultiRoomQuotation.NormalizeMode(stored);
                var rooms = (await _rooms.GetAsync(dto.Id)).ToList();
                var rows = await _rooms.GetRowsAsync(dto.Id);
                var tables = new List<RentScheduleDto>();
                foreach (var room in rooms)
                {
                    if (!rows.TryGetValue(room.Id, out var roomRows) || roomRows.Count == 0) continue;   // a room without rows is left without a table
                    var inputs = new RentSchedule.Inputs(room.PerSeatPrice, room.Seats, RentSchedule.DefaultSupportRate, dto.AppliedTaxPercentage);
                    room.Schedule = RentSchedule.FromStored(roomRows, inputs, room.SecurityDeposit);
                    ApplyDiscountCap(room.Schedule, room.MaxDiscountPercent);
                    tables.Add(room.Schedule);
                }
                dto.DiscountMode = mode;
                dto.Rooms = rooms;
                if (tables.Count == 0 || tables.Count != rooms.Count) return;   // keep the stored combined table
                var combined = MultiRoomQuotation.Combine(tables, mode);
                CapCombined(combined, mode == MultiRoomQuotation.Total, tables, rooms.Select(r => r.MaxDiscountPercent).ToList());
                dto.Schedule = combined;
            }
        }

        public async Task EnsureScheduleWithinCapAsync(int quotationId)
        {
            if (!await ScheduleSetUpAsync()) return;
            var q = await GetQuotationByIdAsync(quotationId);
            if (q != null) await EnsureRoomsReadAsync(q);
            // a multi-room quotation: each room against its own cap
            if (q?.Rooms?.FirstOrDefault(r => r.Schedule is { OverDiscountCap: true }) is { } overRoom)
                throw new QuotationApprovalRuleException($"{RoomName(overRoom)}: {DiscountCapMessage(overRoom.Schedule!)}");
            if (q?.Schedule is { OverDiscountCap: true } sched)
                throw new QuotationApprovalRuleException(DiscountCapMessage(sched));
        }

        public async Task<(bool Changed, string Summary)> ApplyScheduleEditAsync(int quotationId, IReadOnlyList<ScheduleInputRow> rows, int? byUserId, int? roomSpaceId = null)
        {
            if (!await ScheduleSetUpAsync()) throw new RentScheduleNotSetUpException();
            var q = await GetQuotationByIdAsync(quotationId) ?? throw new QuotationApprovalNotFoundException();
            if (q.Schedule == null) throw new QuotationApprovalRuleException("This quotation has no rent schedule.");
            if (RentSchedule.IsLockedStatus(q.Status)) throw new QuotationApprovalRuleException(RentSchedule.LockedMessage);
            await EnsureRoomsReadAsync(q);
            if (IsMultiRoom(q)) return await ApplyMultiRoomScheduleEditAsync(q, rows, roomSpaceId);

            var stored = await _schedules!.GetQuotationRowsAsync(quotationId);
            var periods = RentSchedule.PeriodsOf(stored);
            List<ScheduleInputRow> valid;
            try { valid = RentSchedule.ValidateRows(periods, rows); }
            catch (ArgumentException ex) { throw new QuotationApprovalRuleException(ex.Message); }

            string summary = RentSchedule.DescribeChanges(RentSchedule.InputsOf(q.Schedule), valid);
            if (summary.Length == 0) return (false, string.Empty);

            var inputs = new RentSchedule.Inputs(q.Schedule.PerSeatPrice, q.Schedule.Seats, q.Schedule.SupportRate, q.Schedule.TaxPercent);
            // OFFER_02: the offer column is worked out again from the stored snapshot (never typed by anyone); the cap below still checks the manual part only.
            var computed = RentSchedule.Compute(periods, inputs, valid, q.Schedule.DefaultSecurityDeposit, StoredTableOffer(q));
            // The sales manager is held to the same whole-contract cap as the executive.
            if (await StoredCapPercentAsync(q) is decimal capPct)
            {
                ApplyDiscountCap(computed, capPct);
                if (computed.OverDiscountCap) throw new QuotationApprovalRuleException(DiscountCapMessage(computed));
            }
            var t = computed.Totals;
            OfferSnapshot? refreshed = null;
            if (q.OfferId is > 0)
                refreshed = new OfferSnapshot
                {
                    OfferId = q.OfferId, OfferName = q.OfferName, OfferDiscountType = q.OfferDiscountType, OfferDiscountValue = q.OfferDiscountValue,
                    OfferApplyTo = q.OfferApplyTo, OfferApplyToDeposit = q.OfferApplyToDeposit,
                    OfferDiscountAmount = t.OfferDiscount, ManualDiscountAmount = t.DiscountAmount, FinalMonthlyRent = null, FinalSecurityDeposit = t.SecurityDeposit
                };
            await _schedules.ReplaceQuotationRowsAsync(quotationId, RentSchedule.ToStored(computed),
                new QuotationScheduleHeader(t.MonthlyRent, t.DiscountAmount, t.SecurityDeposit, t.Total, refreshed));
            return (true, summary);
        }

        // ---- multi-room quotation: the manager's edits (script MRQ_01) ----

        private static bool IsMultiRoom(QuotationResponse q) => !string.IsNullOrWhiteSpace(q.DiscountMode) && q.Rooms is { Count: >= 2 };

        private static string RoomName(QuotationRoomDto room) =>
            !string.IsNullOrWhiteSpace(room.SpaceName) ? room.SpaceName! : (!string.IsNullOrWhiteSpace(room.SpaceCode) ? room.SpaceCode! : $"Space {room.SpaceId}");

        /// <summary>The periods of a table as stored (an edit is validated against the quoted months).</summary>
        private static List<RentSchedule.Period> PeriodsOf(RentScheduleDto schedule) =>
            schedule.Rows.OrderBy(r => r.RowNo).Select(r => new RentSchedule.Period(r.RowNo, r.PeriodStart.ToDateTime(TimeOnly.MinValue),
                r.PeriodEnd.ToDateTime(TimeOnly.MinValue), r.MonthFraction, r.IsShort, r.Label)).ToList();

        private static void EnsureRoomTables(QuotationResponse q)
        {
            if (q.Rooms!.Any(r => r.Schedule == null)) throw new QuotationApprovalRuleException("This quotation's rooms have no rent schedule.");
        }

        private static QuotationRoomDto RoomOf(QuotationResponse q, int? roomSpaceId)
        {
            if (roomSpaceId is not > 0) throw new QuotationApprovalRuleException("Choose the room to change.");
            return q.Rooms!.FirstOrDefault(r => r.SpaceId == roomSpaceId.Value) ?? throw new QuotationApprovalRuleException("That room is not part of this quotation.");
        }

        /// <summary>One room's new input rows (and its discount fields: <see cref="Room"/>), worked out by <see cref="SaveMultiRoomEditAsync"/>.</summary>
        private sealed record RoomEdit(QuotationRoomDto Room, IReadOnlyList<ScheduleInputRow> Rows, decimal DefaultDeposit);

        /// <summary>
        /// Rebuilds the edited rooms' tables from their stored price, seats, tax and the stored offer (as a single-room table edit does), checks each
        /// against its own cap, then saves the rooms and the row-by-row sum; the header gets the combined table's totals (header = table).
        /// </summary>
        private async Task SaveMultiRoomEditAsync(QuotationResponse q, IReadOnlyList<RoomEdit> edits)
        {
            var offer = StoredTableOffer(q);
            var tables = new List<RentScheduleDto>();
            var writes = new List<QuotationRoomWrite>();
            foreach (var room in q.Rooms!)
            {
                var edit = edits.FirstOrDefault(e => e.Room.SpaceId == room.SpaceId);
                if (edit == null) { tables.Add(room.Schedule!); continue; }
                var inputs = new RentSchedule.Inputs(room.PerSeatPrice, room.Seats, room.Schedule!.SupportRate, room.Schedule.TaxPercent);
                var computed = RentSchedule.Compute(PeriodsOf(room.Schedule), inputs, edit.Rows, edit.DefaultDeposit, offer);
                ApplyDiscountCap(computed, room.MaxDiscountPercent);
                if (computed.OverDiscountCap) throw new QuotationApprovalRuleException($"{RoomName(room)}: {DiscountCapMessage(computed)}");
                tables.Add(computed);
                writes.Add(RoomWrite(edit.Room, computed));
            }
            var combined = MultiRoomQuotation.Combine(tables, q.DiscountMode!);
            var t = combined.Totals;
            OfferSnapshot? refreshed = null;
            if (q.OfferId is > 0)
                refreshed = new OfferSnapshot
                {
                    OfferId = q.OfferId, OfferName = q.OfferName, OfferDiscountType = q.OfferDiscountType, OfferDiscountValue = q.OfferDiscountValue,
                    OfferApplyTo = q.OfferApplyTo, OfferApplyToDeposit = q.OfferApplyToDeposit,
                    OfferDiscountAmount = t.OfferDiscount, ManualDiscountAmount = t.DiscountAmount, FinalMonthlyRent = null, FinalSecurityDeposit = t.SecurityDeposit
                };
            await _rooms!.ReplaceRoomsAsync(q.Id, writes);
            try
            {
                await _schedules!.ReplaceQuotationRowsAsync(q.Id, RentSchedule.ToStored(combined),
                    new QuotationScheduleHeader(t.MonthlyRent, t.DiscountAmount, t.SecurityDeposit, t.Total, refreshed));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // never leave new rooms under the old header and combined table: the edited rooms are written back as they were
                var originals = q.Rooms!.Where(r => writes.Any(w => w.SpaceId == r.SpaceId)).Select(r => RoomWrite(r, r.Schedule!)).ToList();
                try { await _rooms.ReplaceRoomsAsync(q.Id, originals); } catch (Exception) { /* the first error is the one reported */ }
                throw;
            }
        }

        /// <summary>
        /// Total mode: <paramref name="rows"/> are the combined table's, each month a % applied to every room; each room keeps its own deposit.
        /// PerRoom mode: <paramref name="rows"/> are the room <paramref name="roomSpaceId"/>'s, validated like a single-room table. Either way each
        /// room is held to its own whole-contract cap (as on create and for a single-room table); there is no cap per month.
        /// </summary>
        private async Task<(bool Changed, string Summary)> ApplyMultiRoomScheduleEditAsync(QuotationResponse q, IReadOnlyList<ScheduleInputRow> rows, int? roomSpaceId)
        {
            EnsureRoomTables(q);
            if (q.DiscountMode == MultiRoomQuotation.Total)
            {
                if (rows != null && rows.Any(r => !IsPercentType(r.DiscountType))) throw new QuotationApprovalRuleException(TotalRowsPercentMessage);
                var periods = PeriodsOf(q.Schedule!);
                List<ScheduleInputRow> valid;
                try { valid = RentSchedule.ValidateRows(periods, rows); }
                catch (ArgumentException ex) { throw new QuotationApprovalRuleException(ex.Message); }
                // the deposits stay each room's own: only the months' discounts change (the summary says so)
                var before = RentSchedule.InputsOf(q.Schedule!);
                var asApplied = valid.Select(r => new ScheduleInputRow
                    { RowNo = r.RowNo, DiscountType = r.DiscountType, DiscountValue = r.DiscountValue, SecurityDeposit = before.FirstOrDefault(b => b.RowNo == r.RowNo)?.SecurityDeposit }).ToList();
                string summary = RentSchedule.DescribeChanges(before, asApplied);
                if (summary.Length == 0) return (false, string.Empty);
                await SaveMultiRoomEditAsync(q, q.Rooms!.Select(room =>
                    new RoomEdit(room, MultiRoomQuotation.RoomRowsFromTotal(asApplied, room.SecurityDeposit)!, room.Schedule!.DefaultSecurityDeposit)).ToList());
                return (true, summary);
            }

            var target = RoomOf(q, roomSpaceId);
            string name = RoomName(target);
            List<ScheduleInputRow> roomRows;
            try { roomRows = RentSchedule.ValidateRows(PeriodsOf(target.Schedule!), rows); }
            catch (ArgumentException ex) { throw new QuotationApprovalRuleException($"{name}: {ex.Message}"); }
            string roomSummary = RentSchedule.DescribeChanges(RentSchedule.InputsOf(target.Schedule!), roomRows);
            if (roomSummary.Length == 0) return (false, string.Empty);
            await SaveMultiRoomEditAsync(q, new[] { new RoomEdit(target, roomRows, target.Schedule!.DefaultSecurityDeposit) });
            return (true, $"{name}: {roomSummary}");
        }

        /// <summary>
        /// A room's table rebuilt from a new discount (the form's discount on every month, as on create) and its deposit following the discount:
        /// deposit months x monthly price x (1 - discount), then the stored offer's deposit rule. A room quoted without a deposit keeps none.
        /// </summary>
        private static RoomEdit DiscountEditOf(QuotationResponse q, QuotationRoomDto room, string type, decimal value)
        {
            int months = room.SecurityDeposit > 0m ? q.SecurityDepositMonths : 0;
            decimal deposit = SecurityDepositRules.Amount(months, room.MonthlyPrice, SecurityDepositRules.DiscountFraction(type, value, room.MonthlyPrice));
            if (q.OfferId is > 0)
                deposit = OfferPricing.Deposit(deposit, months, q.OfferDiscountType, q.OfferDiscountValue ?? 0m, q.OfferApplyToDeposit ?? false);
            var edited = new QuotationRoomDto
            {
                Id = room.Id, SortOrder = room.SortOrder, SpaceId = room.SpaceId, SpaceName = room.SpaceName, SpaceCode = room.SpaceCode, OfferingTypeId = room.OfferingTypeId,
                Seats = room.Seats, PerSeatPrice = room.PerSeatPrice, MonthlyPrice = room.MonthlyPrice, MaxDiscountPercent = room.MaxDiscountPercent,
                DiscountType = type, DiscountValue = value, SecurityDeposit = deposit, Schedule = room.Schedule
            };
            return new RoomEdit(edited, RentSchedule.DefaultRows(PeriodsOf(room.Schedule!), type, value, deposit), deposit);
        }

        private static string RoomLabel(string name, string type, decimal value)
        {
            string label = $"{name}: {QuotationApprovalRules.DiscountLabel(type, value)}";
            return label.Length <= 100 ? label : label[..100];   // the history column is NVARCHAR(100)
        }

        /// <summary>
        /// Total mode: the % on the total (an amount = its share of the monthly total), at most the lowest room cap, on every month of every room.
        /// PerRoom mode: the discount of the room <paramref name="roomSpaceId"/>. The Total % is read from the rooms, never from the header.
        /// </summary>
        private async Task<(string From, string To, bool Changed)> ApplyMultiRoomDiscountEditAsync(QuotationResponse q, string discountType, decimal discountValue, int? roomSpaceId)
        {
            EnsureRoomTables(q);
            if (RentSchedule.IsLockedStatus(q.Status)) throw new QuotationApprovalRuleException(RentSchedule.LockedMessage);
            if (discountValue < 0m) throw new QuotationApprovalRuleException("The discount cannot be negative.");
            string type = QuotationApprovalRules.NormalizeType(discountType);
            var rooms = q.Rooms!;
            if (q.DiscountMode == MultiRoomQuotation.Total)
            {
                decimal current = rooms[0].DiscountValue ?? 0m;
                decimal pct = MultiRoomQuotation.TotalPercent(type, discountValue, rooms.Sum(r => r.MonthlyPrice));
                string fromTotal = QuotationApprovalRules.DiscountLabel(RentSchedule.Percentage, current);
                string toTotal = QuotationApprovalRules.DiscountLabel(RentSchedule.Percentage, pct);
                if (pct == current) return (fromTotal, toTotal, false);
                if (MultiRoomQuotation.CheckTotalCap(pct, rooms.Select(r => r.MaxDiscountPercent).ToList()) is string capError)
                    throw new QuotationApprovalRuleException(capError);
                await SaveMultiRoomEditAsync(q, rooms.Select(r => DiscountEditOf(q, r, RentSchedule.Percentage, pct)).ToList());
                return (fromTotal, toTotal, true);
            }

            var room = RoomOf(q, roomSpaceId);
            string name = RoomName(room);
            string curType = QuotationApprovalRules.NormalizeType(room.DiscountType);
            decimal curValue = room.DiscountValue ?? 0m;
            string from = RoomLabel(name, curType, curValue), to = RoomLabel(name, type, discountValue);
            if (type == curType && discountValue == curValue) return (from, to, false);
            if (type == RentSchedule.Percentage && discountValue > room.MaxDiscountPercent)
                throw new QuotationApprovalRuleException($"{name}: the discount can be at most {room.MaxDiscountPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}% for this room.");
            await SaveMultiRoomEditAsync(q, new[] { DiscountEditOf(q, room, type, discountValue) });
            return (from, to, true);
        }

        private async Task<QuotationResponse> CreateCoreAsync(QuotationRequest request, int? createdById, VersionTarget? version)
        {
            // Two or more rooms: the multi-room path (script MRQ_01). A single-room request never reaches it.
            if (request.Rooms is { Count: >= 2 }) return await CreateMultiRoomAsync(request, createdById, version);

            // Security Deposit (Months): 0, 1, 2 or 3 only (400 from the controller); checked before anything is read.
            SecurityDepositRules.EnsureValidMonths(request.SecurityDepositMonths);

            // Reason for the discount (QAPR_01): required with a manual discount > 0 (an automatic Offer is not a discount here).
            // Before the script has run nothing is asked or stored (old behaviour).
            bool approvalSetUp = await ApprovalSetUpAsync();
            string? discountReason = approvalSetUp ? QuotationApprovalRules.ValidateReason(QuotationApprovalRules.ManualValueOf(request), request.DiscountReason) : null;

            var pr = await ResolvePricingAsync(request);
            var spaceDetails = pr.Space;
            decimal perSeatBasePrice = pr.PerSeatBasePrice;
            int capacity = pr.Capacity;
            decimal monthlyBasePrice = pr.MonthlyBasePrice;
            var discountType = pr.DiscountType;
            var discountValue = pr.DiscountValue;
            int? spaceLocationId = pr.SpaceLocationId;
            decimal maxDiscountCap = pr.MaxDiscountCap;
            string offeringTypeDbValue = pr.OfferingTypeDbValue;
            decimal discountPercentage = pr.DiscountPercentage;
            int securityDepositMonths = pr.SecurityDepositMonths;
            decimal securityDeposit = pr.SecurityDeposit;

            // Rent schedule (CQ_01): a private office / shared space quotation gets the month-by-month table (the user's rows, or the
            // default one built from the form). It replaces the single manual discount; a running offer applies to its rows (OFFER_02). Meeting rooms and servers without the script: as before.
            RentScheduleDto? schedule = null;
            OfferDto? tableOffer = null;
            if (spaceDetails.Category != "MeetingRoom" && await ScheduleSetUpAsync())
            {
                tableOffer = await ResolveTableOfferAsync(request, pr, version);   // OFFER_02: null before the script has run
                schedule = await BuildScheduleAsync(request, pr, request.Schedule, tableOffer);
                if (schedule.OverDiscountCap) throw new ArgumentException(DiscountCapMessage(schedule));
                // a discount anywhere in the table needs the reason too (same rules as the form's discount)
                if (approvalSetUp && schedule.Totals.DiscountAmount > 0m && QuotationApprovalRules.ManualValueOf(request) <= 0m)
                    discountReason = QuotationApprovalRules.ValidateReason(1m, request.DiscountReason);
            }

            decimal subtotal = 0;
            var details = new List<QuotationDetailDto>();

            // Offers: the offer running NOW (IBusinessClock, Pakistan time) for the space's location, never anything the client sent. It
            // discounts room rent only (monthly rent less the service charge) on top of the manual discount; with "apply to deposit" the
            // deposit (with the manual mirror above) is reduced too. Staff quotations for private offices / shared spaces only. The
            // snapshot columns are written by InsertQuotationAsync; the deposit stored and printed is the FINAL deposit.
            OfferSnapshot? offerSnapshot = null;
            if (version != null && schedule == null)
            {
                // A new version keeps the offer of the version it was made from, and only while the space and the base price are
                // unchanged (rule 9b); it never picks up an offer running today.
                var src = version.SourceOffer;
                bool samePlace = request.SpaceId == version.SourceSpaceId
                    && (version.SourcePerSeat == null || Math.Abs(perSeatBasePrice - version.SourcePerSeat.Value) <= 0.005m);
                if (src != null && src.HasOffer && samePlace && spaceDetails.Category != "MeetingRoom")
                {
                    var b = OfferPricing.Breakdown(src.OfferDiscountType, src.OfferDiscountValue ?? 0m, src.OfferApplyToDeposit ?? false, monthlyBasePrice, capacity,
                        OfferPricing.DefaultPerSeatSupportRate, discountType, discountValue, securityDepositMonths, securityDeposit);
                    offerSnapshot = OfferPricing.ToSnapshot(new OfferDto
                    {
                        OfferId = src.OfferId!.Value, Name = src.OfferName ?? "", DiscountType = src.OfferDiscountType ?? "PERCENT",
                        DiscountValue = src.OfferDiscountValue ?? 0m, ApplyTo = src.OfferApplyTo ?? "FIRST_PERIOD", ApplyToDeposit = src.OfferApplyToDeposit ?? false
                    }, b);
                    securityDeposit = b.FinalSecurityDeposit;
                }
            }
            else if (schedule != null)
            {
                // OFFER_02: a table quotation carries the offer per row (already in the table); the snapshot columns hold the table's totals. An offer
                // that took nothing off (no room rent) is not recorded.
                if (tableOffer != null && schedule.Totals.OfferDiscount > 0m) offerSnapshot = TableSnapshot(tableOffer, schedule.Totals);
            }
            else if (spaceDetails.Category != "MeetingRoom" && _offers != null)
            {
                var running = await _offers.GetRunningAsync(spaceLocationId, _clock.Now);
                if (running != null)
                {
                    var b = OfferPricing.Breakdown(running.DiscountType, running.DiscountValue, running.ApplyToDeposit, monthlyBasePrice, capacity,
                        OfferPricing.DefaultPerSeatSupportRate, discountType, discountValue, securityDepositMonths, securityDeposit);
                    offerSnapshot = OfferPricing.ToSnapshot(running, b);
                    securityDeposit = b.FinalSecurityDeposit;
                }
            }

            string spaceTypeName = !string.IsNullOrWhiteSpace(spaceDetails.SpaceTypeName)
                ? spaceDetails.SpaceTypeName.Trim()
                : (spaceDetails.Category == "PrivateOffice" ? "Private Office" : (spaceDetails.Category == "MeetingRoom" ? "Meeting Room" : "Shared Space"));

            if (spaceTypeName.EndsWith(" Rent", StringComparison.OrdinalIgnoreCase))
            {
                spaceTypeName = spaceTypeName.Substring(0, spaceTypeName.Length - 5).Trim();
            }

            string lineItemDescription = spaceTypeName.Contains("facility", StringComparison.OrdinalIgnoreCase)
                ? $"{spaceTypeName} (including support service charges)"
                : $"{spaceTypeName} facility (including support service charges)";

            if (spaceDetails.Category == "MeetingRoom")
            {
                var diff = request.EndDateTime - request.StartDateTime;
                double totalHours = Math.Ceiling(diff.TotalHours);
                if (totalHours <= 0) totalHours = 1;

                bool isDaily = spaceDetails.Daily > 0 && (totalHours >= 24 || spaceDetails.Hourly == 0);

                if (isDaily)
                {
                    int days = (int)Math.Max(1, Math.Ceiling(totalHours / 24.0));
                    decimal amount = spaceDetails.Daily * days;
                    subtotal = amount;

                    details.Add(new QuotationDetailDto
                    {
                        FeeType = "RoomRent",
                        Description = lineItemDescription,
                        Quantity = days,
                        UnitPrice = spaceDetails.Daily,
                        Amount = amount
                    });
                }
                else
                {
                    decimal rate = spaceDetails.Hourly > 0 ? spaceDetails.Hourly : (spaceDetails.Daily > 0 ? spaceDetails.Daily : 1000m);
                    decimal amount = rate * (decimal)totalHours;
                    subtotal = amount;

                    details.Add(new QuotationDetailDto
                    {
                        FeeType = "RoomRent",
                        Description = lineItemDescription,
                        Quantity = (decimal)totalHours,
                        UnitPrice = rate,
                        Amount = amount
                    });
                }
            }
            else if (spaceDetails.Category == "PrivateOffice")
            {
                // Calculate months
                int months = ((request.EndDateTime.Year - request.StartDateTime.Year) * 12) + request.EndDateTime.Month - request.StartDateTime.Month;
                if (months <= 0) months = 1;

                decimal monthlyRentOfRoom = monthlyBasePrice;
                decimal rentAmount = monthlyRentOfRoom * months;
                subtotal = rentAmount;

                details.Add(new QuotationDetailDto
                {
                    FeeType = "RoomRent",
                    Description = lineItemDescription,
                    Quantity = months,
                    UnitPrice = monthlyRentOfRoom,
                    Amount = rentAmount
                });

                // Security deposit line only when there is one (0 months = no deposit line).
                if (securityDeposit > 0 && securityDepositMonths > 0)
                {
                    details.Add(new QuotationDetailDto
                    {
                        FeeType = "SecurityDeposit",
                        Description = SecurityDepositRules.QuotationLineDescription(securityDepositMonths),
                        Quantity = securityDepositMonths,
                        UnitPrice = Math.Round(securityDeposit / securityDepositMonths, 2, MidpointRounding.AwayFromZero),
                        Amount = securityDeposit
                    });
                }
            }
            else // SharedSpace
            {
                int months = ((request.EndDateTime.Year - request.StartDateTime.Year) * 12) + request.EndDateTime.Month - request.StartDateTime.Month;
                if (months <= 0) months = 1;

                decimal rentAmount = monthlyBasePrice * months;
                subtotal = rentAmount;

                details.Add(new QuotationDetailDto
                {
                    FeeType = "RoomRent",
                    Description = lineItemDescription,
                    Quantity = months,
                    UnitPrice = monthlyBasePrice,
                    Amount = rentAmount
                });

                // Shared spaces take a security deposit too (owner's decision, 18 Oct 2026): a line only when there is one.
                if (securityDeposit > 0 && securityDepositMonths > 0)
                {
                    details.Add(new QuotationDetailDto
                    {
                        FeeType = "SecurityDeposit",
                        Description = SecurityDepositRules.QuotationLineDescription(securityDepositMonths),
                        Quantity = securityDepositMonths,
                        UnitPrice = Math.Round(securityDeposit / securityDepositMonths, 2, MidpointRounding.AwayFromZero),
                        Amount = securityDeposit
                    });
                }
            }

            // The table's totals are what the header stores (lists / dashboards): the discount becomes one Amount (the table's total).
            string storedDiscountType = discountType;
            decimal storedDiscountValue = discountValue;
            decimal storedDiscountPercentage = discountPercentage;
            if (schedule != null)
            {
                var t = schedule.Totals;
                subtotal = t.MonthlyRent;
                securityDeposit = t.SecurityDeposit;
                storedDiscountType = RentSchedule.Amount;
                storedDiscountValue = t.DiscountAmount;
                storedDiscountPercentage = 0m;
                details.Clear();
                details.Add(new QuotationDetailDto
                {
                    FeeType = "RoomRent",
                    Description = lineItemDescription,
                    Quantity = schedule.Rows.Count,
                    UnitPrice = Math.Round(t.MonthlyRent / schedule.Rows.Count, 2, MidpointRounding.AwayFromZero),
                    Amount = t.MonthlyRent
                });
                if (t.SecurityDeposit > 0m)
                    details.Add(new QuotationDetailDto
                    {
                        FeeType = "SecurityDeposit",
                        Description = securityDepositMonths > 0 ? SecurityDepositRules.QuotationLineDescription(securityDepositMonths) : "Security Deposit (Refundable)",
                        Quantity = securityDepositMonths > 0 ? securityDepositMonths : 1,
                        UnitPrice = Math.Round(t.SecurityDeposit / (securityDepositMonths > 0 ? securityDepositMonths : 1), 2, MidpointRounding.AwayFromZero),
                        Amount = t.SecurityDeposit
                    });
            }

            // Generate unique Quotation Number (e.g. WN-QT-YYYYMMDD-XXXXXX)
            string todayStr = _clock.Today.ToString("yyyyMMdd");
            string randomStr = Guid.NewGuid().ToString().Substring(0, 6).ToUpper();
            string quotationNumber = version?.QuotationNumber ?? $"WN-QT-{todayStr}-{randomStr}";

            // Calculate discount and total amounts against office rent subtotal
            decimal discountAmount = (discountType == "Amount" || discountType == "Fixed")
                ? Math.Min(discountValue, subtotal)
                : Math.Round(subtotal * (discountValue / 100m), 2);
            decimal totalAmount = Math.Max(0, subtotal - discountAmount);

            // Insert quotation into DB
            int billingPeriodMonths = request.BillingPeriodMonths.HasValue && request.BillingPeriodMonths.Value > 0
                ? request.BillingPeriodMonths.Value
                : (spaceDetails.Category == "MeetingRoom" ? 1 : 3);

            var result = await _db.InsertQuotationAsync(
                quotationNumber,
                request.ValidUntil,
                request.CustomerId,
                request.SpaceId,
                request.StartDateTime,
                request.EndDateTime,
                subtotal,
                storedDiscountPercentage,
                request.Remarks,
                createdById,
                storedDiscountType,
                storedDiscountValue,
                null,   // SecurityDepositOverride is ignored: the amount below is worked out from the months
                request.FloorId,
                billingPeriodMonths,
                perSeatBasePrice,
                capacity,
                monthlyBasePrice,
                maxDiscountCap,
                securityDepositMonths,
                securityDeposit,
                offeringTypeDbValue,
                null,   // WHT is chosen on the Initial Invoice Preview, not the quotation:
                null,   // WN_Quotations.WHTaxId / SendWhtInvoice are no longer written
                offerSnapshot
            );

            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                throw new InvalidOperationException(err.ToString());

            int quotationId = Convert.ToInt32(result["Id"]);

            // Insert quotation details
            await _db.InsertQuotationDetailsAsync(quotationId, details, createdById);
            if (schedule != null)
            {
                try { await _schedules!.ReplaceQuotationRowsAsync(quotationId, RentSchedule.ToStored(schedule), null); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // never leave a quotation with table-style totals and no rows
                    try { await _schedules!.VoidQuotationAsync(quotationId); } catch (Exception) { }
                    throw new InvalidOperationException("The rent schedule could not be saved, so the quotation was not created. Please try again.");
                }
            }

            if (version != null)
            {
                await _db.MarkQuotationAsNewVersionAsync(quotationId, version.Version);
                await _db.AddQuotationActivityAsync(quotationId, version.Version, "VersionCreated",
                    $"Version {version.Version} created.", createdById);
            }

            // Approval: the reason and the first history line. Never fails the quotation that is already saved.
            if (approvalSetUp && _approvals != null)
            {
                try
                {
                    if (discountValue > 0m || discountReason != null) await _approvals.SetDiscountReasonAsync(quotationId, discountReason);
                    await _approvals.AddHistoryAsync(new QuotationHistoryWrite
                    {
                        QuotationId = quotationId,
                        ByUserId = createdById,
                        ByName = await UserNameAsync(createdById),
                        Action = version != null ? QuotationApprovalRules.ActionEdited : QuotationApprovalRules.ActionCreated,
                        FromDiscount = version?.FromDiscount,
                        ToDiscount = discountValue > 0m ? QuotationApprovalRules.DiscountLabel(discountType, discountValue) : null,
                        Note = discountValue > 0m ? discountReason : null
                    });
                }
                catch (Exception) { /* the quotation is saved; the history line is best effort */ }
            }

            var response = await GetQuotationByIdAsync(quotationId);
            return response ?? throw new InvalidOperationException("Failed to retrieve generated quotation.");
        }

        /// <summary>True once MRQ_01 has run (never throws: a problem reading it means "not set up").</summary>
        private async Task<bool> RoomsSetUpAsync()
        {
            if (_rooms == null) return false;
            try { return await _rooms.IsSetUpAsync(); } catch (Exception) { return false; }
        }

        /// <summary>One room of a multi-room request as a single-room request: the shared fields of the form, this room's space, price and discount.</summary>
        private static QuotationRequest RoomRequest(QuotationRequest request, QuotationRoomInput room, string discountType, decimal discountValue) => new()
        {
            CustomerId = request.CustomerId, SpaceId = room.SpaceId, StartDateTime = request.StartDateTime, EndDateTime = request.EndDateTime,
            PerSeatBasePrice = room.PerSeatBasePrice, DiscountType = discountType, DiscountPercentage = 0m, DiscountValue = discountValue,
            SecurityDepositOverride = null, BillingPeriodMonths = request.BillingPeriodMonths, SecurityDepositMonths = request.SecurityDepositMonths,
            OfferingTypeId = room.OfferingTypeId, OfferingType = room.OfferingType, PerSeatSupportRate = request.PerSeatSupportRate, FloorId = request.FloorId,
            Remarks = request.Remarks, ValidUntil = request.ValidUntil, DiscountReason = request.DiscountReason, Schedule = null, Rooms = null, DiscountMode = null
        };

        /// <summary>
        /// The offer of a multi-room quotation, the same for every room (all rooms are at one location). A new quotation: the offer running now. A new
        /// version: the source's snapshot, kept only while the rooms and their base prices are the source's (rule 9b for several rooms).
        /// </summary>
        private async Task<OfferDto?> ResolveMultiRoomOfferAsync(IReadOnlyList<QuotationRequest> reqs, IReadOnlyList<Pricing> prs, VersionTarget? version)
        {
            if (version == null) return await ResolveTableOfferAsync(reqs[0], prs[0], null);
            if (version.SourceOffer is not { HasOffer: true }) return null;
            IReadOnlyList<QuotationRoomDto> source;
            try { source = await _rooms!.GetAsync(version.SourceId); }
            catch (Exception) { return null; }
            bool same = source.Count == prs.Count && reqs.Zip(prs).All(p => source.Any(r => r.SpaceId == p.First.SpaceId && Math.Abs(r.PerSeatPrice - p.Second.PerSeatBasePrice) <= 0.005m));
            if (!same) return null;
            return await ResolveTableOfferAsync(reqs[0], prs[0], version with { SourceSpaceId = reqs[0].SpaceId, SourcePerSeat = null });
        }

        /// <summary>A multi-room form priced: each room's request, pricing and table, the % on the total (Total mode), the offer and the combined table.</summary>
        private sealed record MultiRoomBuild(string Mode, bool Total, List<QuotationRequest> Reqs, List<Pricing> Prs, decimal Pct, OfferDto? Offer,
            List<RentScheduleDto> Schedules, RentScheduleDto Combined)
        {
            /// <summary>Room i as stored in WN_QuotationRooms (and as the preview returns it), with its table.</summary>
            public QuotationRoomDto Room(int i) => new()
            {
                SortOrder = i + 1,
                SpaceId = Reqs[i].SpaceId,
                SpaceName = Prs[i].Space.SpaceName,
                SpaceCode = Prs[i].Space.SpaceCode,
                OfferingTypeId = int.TryParse(Prs[i].OfferingTypeDbValue, out var ot) ? ot : null,
                Seats = Prs[i].Capacity,
                PerSeatPrice = Prs[i].PerSeatBasePrice,
                MonthlyPrice = Prs[i].MonthlyBasePrice,
                MaxDiscountPercent = Prs[i].MaxDiscountCap,
                DiscountType = Total ? RentSchedule.Percentage : RentSchedule.NormalizeType(Prs[i].DiscountType),
                DiscountValue = Total ? Pct : Prs[i].DiscountValue,
                SecurityDeposit = Schedules[i].Totals.SecurityDeposit,
                Schedule = Schedules[i]
            };
        }

        /// <summary>
        /// Prices a multi-room form (shared by saving and the preview; nothing is written). Each room is priced and tabled exactly as a single room
        /// (the same offer on each). <paramref name="totalRows"/> = the combined table's rows in Total mode. <paramref name="preview"/>: a room over its
        /// cap is flagged (OverDiscountCap) instead of refused, as the single-room preview does.
        /// </summary>
        private async Task<MultiRoomBuild> BuildMultiRoomAsync(QuotationRequest request, IReadOnlyList<ScheduleInputRow>? totalRows, VersionTarget? version, bool preview)
        {
            string mode = MultiRoomQuotation.NormalizeMode(request.DiscountMode);
            bool total = mode == MultiRoomQuotation.Total;
            var rooms = request.Rooms!;
            if (MultiRoomQuotation.ValidateRooms(rooms) is string roomsError) throw new ArgumentException(roomsError);
            // Total mode: the combined table's months are a % for every room (an amount would come off each room).
            if (total && totalRows != null && totalRows.Any(r => !IsPercentType(r.DiscountType)))
                throw new ArgumentException(TotalRowsPercentMessage);
            if (!await RoomsSetUpAsync() || !await ScheduleSetUpAsync())
                throw new InvalidOperationException("Multi-room quotations are not set up yet (script MRQ_01).");
            SecurityDepositRules.EnsureValidMonths(request.SecurityDepositMonths);

            // Each room priced as a single room (Total mode: no discount yet, the % is worked out from the rooms' monthly total below).
            var reqs = new List<QuotationRequest>();
            var prs = new List<Pricing>();
            foreach (var room in rooms)
            {
                var roomReq = total ? RoomRequest(request, room, RentSchedule.Percentage, 0m) : RoomRequest(request, room, room.DiscountType, room.DiscountValue);
                var pr = await ResolvePricingAsync(roomReq);
                if (pr.Space.Category == "MeetingRoom") throw new ArgumentException("A meeting room can't be part of a multi-room quotation.");
                if (prs.Count > 0 && pr.SpaceLocationId != prs[0].SpaceLocationId) throw new ArgumentException("All rooms must be at the same location.");
                if (!total) roomReq.Schedule = room.Schedule;
                reqs.Add(roomReq);
                prs.Add(pr);
            }

            // Total mode: one % for every room (an amount is its share of the monthly total), at most the lowest room cap.
            decimal pct = 0m;
            if (total)
            {
                string totalType = RentSchedule.NormalizeType(string.IsNullOrWhiteSpace(request.DiscountType) ? RentSchedule.Percentage : request.DiscountType);
                pct = MultiRoomQuotation.TotalPercent(totalType, QuotationApprovalRules.ManualValueOf(request), prs.Sum(p => p.MonthlyBasePrice));
                if (MultiRoomQuotation.CheckTotalCap(pct, prs.Select(p => p.MaxDiscountCap).ToList()) is string capError) throw new ArgumentException(capError);
                if (pct > 0m)
                    for (int i = 0; i < reqs.Count; i++)
                    {
                        reqs[i].DiscountValue = pct;
                        prs[i] = await ResolvePricingAsync(reqs[i]);   // the deposit follows the discount, as for a single room
                    }
            }

            // The offer applies to every room exactly as to a single room; each room's table is checked against its own cap.
            var offer = await ResolveMultiRoomOfferAsync(reqs, prs, version);
            var schedules = new List<RentScheduleDto>();
            for (int i = 0; i < reqs.Count; i++)
            {
                var roomReq = reqs[i];
                var pr = prs[i];
                if (total)
                {
                    decimal roomDeposit = offer != null
                        ? OfferPricing.Deposit(pr.SecurityDeposit, pr.SecurityDepositMonths, offer.DiscountType, offer.DiscountValue, offer.ApplyToDeposit)
                        : pr.SecurityDeposit;
                    roomReq.Schedule = MultiRoomQuotation.RoomRowsFromTotal(totalRows, roomDeposit);
                }
                RentScheduleDto sched;
                try { sched = await BuildScheduleAsync(roomReq, pr, roomReq.Schedule, offer); }
                catch (ArgumentException ex) when (!total) { throw new ArgumentException($"{pr.Space.SpaceName}: {ex.Message}"); }
                if (sched.OverDiscountCap && !preview) throw new ArgumentException($"{pr.Space.SpaceName}: {DiscountCapMessage(sched)}");
                schedules.Add(sched);
            }
            var combined = MultiRoomQuotation.Combine(schedules, mode);
            return new MultiRoomBuild(mode, total, reqs, prs, pct, offer, schedules, combined);
        }

        private const string TotalRowsPercentMessage = "On a multi-room quotation with a discount on the total, enter each month's discount as a %.";

        private static bool IsPercentType(string? type) =>
            string.Equals(type?.Trim(), RentSchedule.Percentage, StringComparison.OrdinalIgnoreCase) || string.Equals(type?.Trim(), "Percent", StringComparison.OrdinalIgnoreCase);

        private static QuotationRoomWrite RoomWrite(QuotationRoomDto room, RentScheduleDto schedule) => new()
        {
            SortOrder = room.SortOrder, SpaceId = room.SpaceId, OfferingTypeId = room.OfferingTypeId, Seats = room.Seats, PerSeatPrice = room.PerSeatPrice,
            MonthlyPrice = room.MonthlyPrice, MaxDiscountPercent = room.MaxDiscountPercent, DiscountType = room.DiscountType, DiscountValue = room.DiscountValue,
            SecurityDeposit = schedule.Totals.SecurityDeposit, Rows = RentSchedule.ToStored(schedule)
        };

        /// <summary>
        /// The cap marks of a combined table: Total mode, the lowest room cap over the whole contract (every room has the same % each month); always
        /// OverDiscountCap when any room's own table is over its cap.
        /// </summary>
        private static void CapCombined(RentScheduleDto combined, bool total, IReadOnlyList<RentScheduleDto> rooms, IReadOnlyList<decimal> caps)
        {
            if (total && caps.Count > 0) ApplyDiscountCap(combined, caps.Min());
            combined.OverDiscountCap = combined.OverDiscountCap || rooms.Any(r => r.OverDiscountCap);
        }

        /// <summary>
        /// A quotation for several rooms (script MRQ_01). Each room is priced and tabled exactly as a single room (the same offer on each); the header
        /// holds the totals, WN_QuotationSchedule the row-by-row sum, and WN_QuotationRooms / WN_QuotationRoomSchedule each room and its table.
        /// </summary>
        private async Task<QuotationResponse> CreateMultiRoomAsync(QuotationRequest request, int? createdById, VersionTarget? version)
        {
            var build = await BuildMultiRoomAsync(request, request.Schedule, version, preview: false);
            var (mode, total, reqs, prs, pct, offer, schedules, combined) = (build.Mode, build.Total, build.Reqs, build.Prs, build.Pct, build.Offer, build.Schedules, build.Combined);
            var rooms = request.Rooms!;
            var t = combined.Totals;
            OfferSnapshot? offerSnapshot = offer != null && t.OfferDiscount > 0m ? TableSnapshot(offer, t) : null;

            // Reason for the discount (QAPR_01): any room's discount, any discount in a table, or the discount on the total.
            bool approvalSetUp = await ApprovalSetUpAsync();
            bool discounted = t.DiscountAmount > 0m || pct > 0m || (!total && rooms.Any(r => r.DiscountValue > 0m));
            string? discountReason = approvalSetUp ? QuotationApprovalRules.ValidateReason(discounted ? 1m : 0m, request.DiscountReason) : null;

            // Header: the first room's space and per-seat price, the rooms' totals; the discount is the table's total (PerRoom) or the % (Total).
            string storedDiscountType = total ? RentSchedule.Percentage : RentSchedule.Amount;
            decimal storedDiscountValue = total ? pct : t.DiscountAmount;
            int depositMonths = prs.Max(p => p.SecurityDepositMonths);
            int billingPeriodMonths = request.BillingPeriodMonths is > 0 ? request.BillingPeriodMonths.Value : 3;
            string quotationNumber = version?.QuotationNumber ?? $"WN-QT-{_clock.Today:yyyyMMdd}-{Guid.NewGuid().ToString().Substring(0, 6).ToUpper()}";

            var details = new List<QuotationDetailDto>();
            for (int i = 0; i < schedules.Count; i++)
            {
                var st = schedules[i].Totals;
                details.Add(new QuotationDetailDto
                {
                    FeeType = "RoomRent",
                    Description = $"Room rent – {prs[i].Space.SpaceName}",
                    Quantity = schedules[i].Rows.Count,
                    UnitPrice = Math.Round(st.MonthlyRent / schedules[i].Rows.Count, 2, MidpointRounding.AwayFromZero),
                    Amount = st.MonthlyRent
                });
            }
            if (t.SecurityDeposit > 0m)
                details.Add(new QuotationDetailDto
                {
                    FeeType = "SecurityDeposit",
                    Description = depositMonths > 0 ? SecurityDepositRules.QuotationLineDescription(depositMonths) : "Security Deposit (Refundable)",
                    Quantity = depositMonths > 0 ? depositMonths : 1,
                    UnitPrice = Math.Round(t.SecurityDeposit / (depositMonths > 0 ? depositMonths : 1), 2, MidpointRounding.AwayFromZero),
                    Amount = t.SecurityDeposit
                });

            var result = await _db.InsertQuotationAsync(
                quotationNumber,
                request.ValidUntil,
                request.CustomerId,
                reqs[0].SpaceId,
                request.StartDateTime,
                request.EndDateTime,
                t.MonthlyRent,
                total ? pct : 0m,
                request.Remarks,
                createdById,
                storedDiscountType,
                storedDiscountValue,
                null,
                request.FloorId,
                billingPeriodMonths,
                prs[0].PerSeatBasePrice,
                prs.Sum(p => p.Capacity),
                prs.Sum(p => p.MonthlyBasePrice),
                prs.Min(p => p.MaxDiscountCap),
                depositMonths,
                t.SecurityDeposit,
                prs[0].OfferingTypeDbValue,
                null,
                null,
                offerSnapshot);

            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                throw new InvalidOperationException(err.ToString());
            int quotationId = Convert.ToInt32(result["Id"]);

            await _db.InsertQuotationDetailsAsync(quotationId, details, createdById);
            var writes = schedules.Select((sched, i) => RoomWrite(build.Room(i), sched)).ToList();
            try
            {
                // The header's amounts are the table's totals (a month edit in Total mode makes them differ from the % x the contract), as after a table edit.
                await _schedules!.ReplaceQuotationRowsAsync(quotationId, RentSchedule.ToStored(combined),
                    new QuotationScheduleHeader(t.MonthlyRent, t.DiscountAmount, t.SecurityDeposit, t.Total, offerSnapshot));
                await _rooms!.SaveAsync(quotationId, mode, writes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // never leave a quotation header without its rooms or rows
                try { await _schedules!.VoidQuotationAsync(quotationId); } catch (Exception) { }
                throw new InvalidOperationException("The rent schedule could not be saved, so the quotation was not created. Please try again.");
            }

            if (version != null)
            {
                await _db.MarkQuotationAsNewVersionAsync(quotationId, version.Version);
                await _db.AddQuotationActivityAsync(quotationId, version.Version, "VersionCreated", $"Version {version.Version} created.", createdById);
            }

            if (approvalSetUp && _approvals != null)
            {
                try
                {
                    if (storedDiscountValue > 0m || discountReason != null) await _approvals.SetDiscountReasonAsync(quotationId, discountReason);
                    await _approvals.AddHistoryAsync(new QuotationHistoryWrite
                    {
                        QuotationId = quotationId,
                        ByUserId = createdById,
                        ByName = await UserNameAsync(createdById),
                        Action = version != null ? QuotationApprovalRules.ActionEdited : QuotationApprovalRules.ActionCreated,
                        FromDiscount = version?.FromDiscount,
                        ToDiscount = storedDiscountValue > 0m ? QuotationApprovalRules.DiscountLabel(storedDiscountType, storedDiscountValue) : null,
                        Note = storedDiscountValue > 0m ? discountReason : null
                    });
                }
                catch (Exception) { /* the quotation is saved; the history line is best effort */ }
            }

            var response = await GetQuotationByIdAsync(quotationId);
            return response ?? throw new InvalidOperationException("Failed to retrieve generated quotation.");
        }

        /// <summary>The quotation's offer snapshot columns (when the offers script has run and the quotation has an offer) onto the response. Never fails the read.</summary>
        private async Task ApplyOfferSnapshotAsync(QuotationResponse dto)
        {
            if (_offers == null) return;
            try
            {
                if (!(await _offers.GetSnapshotsAsync(OfferEntity.Quotation, new[] { dto.Id })).TryGetValue(dto.Id, out var s) || !s.HasOffer) return;
                dto.OfferId = s.OfferId; dto.OfferName = s.OfferName; dto.OfferDiscountType = s.OfferDiscountType; dto.OfferDiscountValue = s.OfferDiscountValue;
                dto.OfferApplyTo = s.OfferApplyTo; dto.OfferApplyToDeposit = s.OfferApplyToDeposit; dto.OfferDiscountAmount = s.OfferDiscountAmount;
                dto.ManualDiscountAmount = s.ManualDiscountAmount; dto.FinalMonthlyRent = s.FinalMonthlyRent; dto.FinalSecurityDeposit = s.FinalSecurityDeposit;
            }
            catch (Exception) { /* offers are display data here: a read problem means "no offer shown" */ }
        }

        /// <summary>The discount reason and approval state (script QAPR_01) onto the response. Never fails the read; nothing before the script.</summary>
        private async Task ApplyApprovalInfoAsync(QuotationResponse dto)
        {
            if (!await ApprovalSetUpAsync()) return;
            try
            {
                var info = await _approvals!.GetInfoAsync(dto.Id);
                if (info == null) return;
                dto.DiscountReason = info.DiscountReason;
                dto.ApprovalStatus = info.ApprovalStatus;
                dto.ApprovalNote = info.Note;
                dto.ApprovalManagerName = info.ManagerName;
                dto.ApprovalSubmittedAt = info.SubmittedAt;
            }
            catch (Exception) { /* display data here */ }
        }

        public async Task<QuotationResponse?> GetQuotationByIdAsync(int id)
        {
            var header = await _db.GetQuotationByIdAsync(id);
            if (header == null) return null;

            var detailsRows = await _db.GetQuotationDetailsAsync(id);

            var dto = new QuotationResponse
            {
                Id = Convert.ToInt32(header["Id"]),
                Guid = header["Guid"]?.ToString(),
                OfferingTypeId = header.TryGetValue("OfferingTypeId", out var otid) && otid is not null ? Convert.ToInt32(otid) : (header.TryGetValue("OfferingType", out var otv) && int.TryParse(otv?.ToString(), out var pOtId) ? pOtId : 1),
                OfferingType = header.TryGetValue("OfferingType", out var otStr) && otStr is not null ? otStr.ToString() : "1",
                OfferingTypeDescription = header.TryGetValue("OfferingTypeDescription", out var otd) && otd is not null ? otd.ToString() : (header.TryGetValue("OfferingType", out var otStr2) ? otStr2?.ToString() : "24/7"),
                OfferingTypeDiscountCap = header.TryGetValue("OfferingTypeDiscountCap", out var otdc) && otdc is not null ? Convert.ToDecimal(otdc) : 10.00m,
                QuotationNumber = header["QuotationNumber"]?.ToString() ?? "",
                QuotationDate = Convert.ToDateTime(header["QuotationDate"]),
                ValidUntil = Convert.ToDateTime(header["ValidUntil"]),
                CustomerId = Convert.ToInt32(header["CustomerId"]),
                CustomerName = header["CustomerName"]?.ToString(),
                CustomerCompany = header.TryGetValue("CustomerCompany", out var cc) && cc is not null ? cc.ToString() : null,
                CustomerEmail = header["CustomerEmail"]?.ToString(),
                CustomerAddress = header.TryGetValue("CustomerAddress", out var ca) && ca is not null ? ca.ToString() : null,
                SpaceId = Convert.ToInt32(header["SpaceId"]),
                SpaceName = header["SpaceName"]?.ToString(),
                SpaceCode = header["SpaceCode"]?.ToString(),
                LocationName = header["LocationName"]?.ToString(),
                LocationAddress = header.TryGetValue("LocationAddress", out var la) && la is not null ? la.ToString() : null,
                CityName = header.TryGetValue("CityName", out var cn) && cn is not null ? cn.ToString() : null,
                SpaceTypeName = header["SpaceTypeName"]?.ToString(),
                StartDateTime = Convert.ToDateTime(header["StartDateTime"]),
                EndDateTime = Convert.ToDateTime(header["EndDateTime"]),
                SubtotalAmount = Convert.ToDecimal(header["SubtotalAmount"]),
                PerSeatBasePrice = header.TryGetValue("PerSeatBasePrice", out var psbp) && psbp is not null ? Convert.ToDecimal(psbp) : null,
                Capacity = header.TryGetValue("Capacity", out var cap) && cap is not null ? Convert.ToInt32(cap) : null,
                MonthlyBasePrice = header.TryGetValue("MonthlyBasePrice", out var mbp) && mbp is not null ? Convert.ToDecimal(mbp) : null,
                MaxDiscountPercent = header.TryGetValue("OfferingTypeDiscountCap", out var otdc2) && otdc2 is not null && Convert.ToDecimal(otdc2) > 0 ? Convert.ToDecimal(otdc2) : (header.TryGetValue("MaxDiscountPercent", out var mdp) && mdp is not null ? Convert.ToDecimal(mdp) : 10.00m),
                DiscountType = header.TryGetValue("DiscountType", out var dt) && dt is not null ? dt.ToString()! : "Percentage",
                DiscountPercentage = Convert.ToDecimal(header["DiscountPercentage"]),
                DiscountValue = header.TryGetValue("DiscountType", out var dt2) && dt2?.ToString() == "Amount"
                    ? Convert.ToDecimal(header["DiscountAmount"])
                    : Convert.ToDecimal(header["DiscountPercentage"]),
                DiscountAmount = Convert.ToDecimal(header["DiscountAmount"]),
                SecurityDeposit = header.TryGetValue("SecurityDeposit", out var sd) && sd is not null ? Convert.ToDecimal(sd) : 0,
                TotalAmount = Convert.ToDecimal(header["TotalAmount"]),
                SupportChargesId = header.TryGetValue("SupportChargesId", out var scid) && scid is not null ? Convert.ToByte(scid) : (byte)4,
                AppliedChargePercentage = header.TryGetValue("AppliedChargePercentage", out var acp) && acp is not null ? Convert.ToDecimal(acp) : 10.00m,
                AppliedTaxPercentage = header.TryGetValue("AppliedTaxPercentage", out var atp) && atp is not null ? Convert.ToDecimal(atp) : 0.00m,
                SupportChargeAmount = header.TryGetValue("SupportChargeAmount", out var sca) && sca is not null && Convert.ToDecimal(sca) > 0 
                    ? Convert.ToDecimal(sca) 
                    : ((header.TryGetValue("Capacity", out var cVal) && cVal is not null ? Convert.ToInt32(cVal) : 1) * (header.TryGetValue("BillingPeriodMonths", out var bpmVal) && bpmVal is not null ? Convert.ToInt32(bpmVal) : 3) * 2000.00m),
                TaxAmount = header.TryGetValue("TaxAmount", out var ta) && ta is not null
                    ? Convert.ToDecimal(ta) 
                    : (header.TryGetValue("AppliedTaxPercentage", out var atpZero) && Convert.ToDecimal(atpZero) == 0m
                        ? 0m
                        : Math.Round((header.TryGetValue("SupportChargeAmount", out var sca2) && sca2 is not null && Convert.ToDecimal(sca2) > 0 
                            ? Convert.ToDecimal(sca2) 
                            : ((header.TryGetValue("Capacity", out var cVal2) && cVal2 is not null ? Convert.ToInt32(cVal2) : 1) * (header.TryGetValue("BillingPeriodMonths", out var bpmVal2) && bpmVal2 is not null ? Convert.ToInt32(bpmVal2) : 3) * 2000.00m)) * (header.TryGetValue("AppliedTaxPercentage", out var atpRate) && atpRate is not null ? Convert.ToDecimal(atpRate) / 100m : 0.16m), 2)),
                // the WN_WHTaxRate Id (or an old percentage), under WHTaxId, WHTRate_ID, or the old column name
                WithholdingTaxRate = (header.TryGetValue("WHTaxId", out var wtrTaxId) && wtrTaxId is not null && wtrTaxId is not DBNull ? wtrTaxId
                                      : header.TryGetValue("WHTRate_ID", out var wtrNew) && wtrNew is not null && wtrNew is not DBNull ? wtrNew
                                      : header.TryGetValue("WithholdingTaxRate", out var wtr) && wtr is not null && wtr is not DBNull ? wtr : null) is { } wtrVal
                                     && Convert.ToDecimal(wtrVal) > 0 ? Convert.ToDecimal(wtrVal) : 15.00m,
                Remarks = header["Remarks"]?.ToString(),
                Status = header["Status"]?.ToString(),
                Version = Convert.ToInt32(header["Version"]),
                IsActive = Convert.ToBoolean(header["IsActive"]),
                BillingPeriodMonths = header.TryGetValue("BillingPeriodMonths", out var bpm) && bpm is not null ? Convert.ToInt32(bpm) : 3,
                SecurityDepositMonths = header.TryGetValue("SecurityDepositMonths", out var sdm) && sdm is not null && sdm != DBNull.Value ? Convert.ToInt32(sdm) : 0,
                BillingPeriod = header.TryGetValue("BillingPeriod", out var bp) && bp is not null ? bp.ToString() : "3 Months (Quarterly)",
                BillingPeriodLabel = header.TryGetValue("BillingPeriodLabel", out var bpl) && bpl is not null ? bpl.ToString() : "3 Months (Quarterly)",
                MonthlyRent = header.TryGetValue("MonthlyRent", out var mr) && mr is not null ? Convert.ToDecimal(mr) : 0,
                CurrentCycleAmount = header.TryGetValue("CurrentCycleAmount", out var cca) && cca is not null ? Convert.ToDecimal(cca) : 0,
                TotalContractAmount = header.TryGetValue("TotalContractAmount", out var tca) && tca is not null ? Convert.ToDecimal(tca) : Convert.ToDecimal(header["TotalAmount"])
            };

            foreach (var row in detailsRows)
            {
                string feeType = row["FeeType"]?.ToString() ?? "";
                string description = row["Description"]?.ToString() ?? "";

                bool isSecurityDeposit = string.Equals(feeType, "SecurityDeposit", StringComparison.OrdinalIgnoreCase) ||
                                         description.Contains("Security Deposit", StringComparison.OrdinalIgnoreCase);

                if (!isSecurityDeposit && !description.Contains("(including support service charges)", StringComparison.OrdinalIgnoreCase))
                {
                    string baseName = !string.IsNullOrWhiteSpace(dto.SpaceTypeName)
                        ? dto.SpaceTypeName.Trim()
                        : (!string.IsNullOrWhiteSpace(description) ? description.Trim() : "Space");

                    if (baseName.EndsWith(" Rent", StringComparison.OrdinalIgnoreCase))
                    {
                        baseName = baseName.Substring(0, baseName.Length - 5).Trim();
                    }

                    description = baseName.Contains("facility", StringComparison.OrdinalIgnoreCase)
                        ? $"{baseName} (including support service charges)"
                        : $"{baseName} facility (including support service charges)";
                }

                dto.Details.Add(new QuotationDetailDto
                {
                    FeeType = feeType,
                    Description = description,
                    Quantity = Convert.ToDecimal(row["Quantity"]),
                    UnitPrice = Convert.ToDecimal(row["UnitPrice"]),
                    Amount = Convert.ToDecimal(row["Amount"])
                });
            }

            dto.SendWhtInvoice = header.TryGetValue("SendWhtInvoice", out var swi) && swi is not null && swi != DBNull.Value
                ? Convert.ToBoolean(swi)
                : await _db.GetQuotationSendWhtInvoiceAsync(dto.Id);
            dto.WhtRatePercent = dto.SendWhtInvoice ? await _db.ResolveWhtRatePercentAsync(dto.WithholdingTaxRate) : 0m;

            await ApplyOfferSnapshotAsync(dto);
            await ApplyApprovalInfoAsync(dto);
            ChallanCalculationService.ApplyToQuotation(dto);
            await ApplyScheduleAsync(dto);
            await ApplyRoomsAsync(dto);

            // Sent and still valid (ValidUntil is the last valid day, a Pakistan date): an expired quotation can no longer
            // be accepted or declined; IsExpired tells the customer why.
            dto.CanRespond = QuotationValidity.CanRespond(dto.Status, dto.ValidUntil, _clock.Today);
            dto.IsExpired = QuotationValidity.IsExpired(dto.Status, dto.ValidUntil, _clock.Today);

            int qMonths = 1;
            if (dto.EndDateTime > dto.StartDateTime)
            {
                int m = ((dto.EndDateTime.Year - dto.StartDateTime.Year) * 12) + dto.EndDateTime.Month - dto.StartDateTime.Month;
                if (m <= 0)
                {
                    var days = (dto.EndDateTime - dto.StartDateTime).TotalDays;
                    m = Math.Max(1, (int)Math.Round(days / 30.0));
                }
                qMonths = Math.Max(1, m);
            }
            else if (dto.BillingPeriodMonths > 0)
            {
                qMonths = dto.BillingPeriodMonths;
            }

            dto.Contract = new WorkNest.Application.DTOs.Booking.ContractDetailsDto
            {
                SpaceNumber = dto.SpaceCode ?? dto.SpaceName,
                BillingPeriod = dto.BillingPeriod,
                ContractStartDate = dto.StartDateTime,
                ContractEndDate = dto.EndDateTime,
                NumberOfMonths = qMonths,
                MonthlyRent = dto.MonthlyRent > 0 ? dto.MonthlyRent : (qMonths > 0 ? dto.SubtotalAmount / qMonths : dto.SubtotalAmount),
                CurrentCycleAmount = dto.CurrentCycleAmount,
                TotalContractAmount = dto.TotalContractAmount,
                SecurityDeposit = dto.SecurityDeposit,
                BalanceLeft = Math.Max(0, dto.TotalContractAmount - dto.CurrentCycleAmount),
                NextBillDueDate = dto.StartDateTime,
                AppliedTaxPercentage = dto.AppliedTaxPercentage,
                TaxAmount = dto.TaxAmountOnAdvanceRent,
                TaxAmountOnAdvanceRent = dto.TaxAmountOnAdvanceRent,
                TaxAmountOnContract = dto.TaxAmountOnContract
            };

            try
            {
                var actRows = await _db.GetQuotationActivitiesAsync(id, 20);
                foreach (var a in actRows)
                {
                    dto.Activities.Add(new QuotationActivityDto
                    {
                        Id = Convert.ToInt32(a["Id"]),
                        QuotationId = Convert.ToInt32(a["QuotationId"]),
                        Version = Convert.ToInt32(a["Version"]),
                        ActivityType = a["ActivityType"]?.ToString() ?? "",
                        Message = a["Message"]?.ToString() ?? "",
                        CustomerNote = a["CustomerNote"]?.ToString(),
                        CreatedDate = Convert.ToDateTime(a["CreatedDate"])
                    });
                }
                var lastResp = dto.Activities.FirstOrDefault(a => a.ActivityType == "Accepted" || a.ActivityType == "Declined");
                if (lastResp != null)
                {
                    dto.CustomerNote = lastResp.CustomerNote;
                    dto.ResponseDate = lastResp.CreatedDate;
                }
            }
            catch { }

            return dto;
        }

        public async Task<(IEnumerable<QuotationResponse> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId = null)
        {
            var (rows, total) = await _db.GetQuotationsAsync(page, limit, search, locationId);
            var list = new List<QuotationResponse>();

            foreach (var r in rows)
            {
                int id = Convert.ToInt32(r["Id"]);
                var fullQuotation = await GetQuotationByIdAsync(id);
                if (fullQuotation != null)
                {
                    list.Add(fullQuotation);
                }
            }

            return (list, total);
        }

        public async Task<IEnumerable<QuotationResponse>> GetQuotationHistoryAsync(int customerId, int spaceId)
        {
            // Get all quotations and filter by customerId and spaceId
            var (rows, _) = await _db.GetQuotationsAsync(1, 10000, null);
            var filteredRows = rows.Where(r => 
                Convert.ToInt32(r["CustomerId"]) == customerId &&
                Convert.ToInt32(r["SpaceId"]) == spaceId
            ).ToList();
            var filteredRowsCollection = (IEnumerable<IDictionary<string, object?>>)filteredRows;
            var list = new List<QuotationResponse>();

            foreach (var r in filteredRowsCollection)
            {
                list.Add(new QuotationResponse
                {
                    Id = Convert.ToInt32(r["Id"]),
                    Guid = r["Guid"]?.ToString(),
                    QuotationNumber = r["QuotationNumber"]?.ToString() ?? "",
                    QuotationDate = Convert.ToDateTime(r["QuotationDate"]),
                    ValidUntil = Convert.ToDateTime(r["ValidUntil"]),
                    CustomerId = Convert.ToInt32(r["CustomerId"]),
                    SpaceId = Convert.ToInt32(r["SpaceId"]),
                    StartDateTime = Convert.ToDateTime(r["StartDateTime"]),
                    EndDateTime = Convert.ToDateTime(r["EndDateTime"]),
                    SubtotalAmount = Convert.ToDecimal(r["SubtotalAmount"]),
                    DiscountPercentage = Convert.ToDecimal(r["DiscountPercentage"]),
                    DiscountAmount = Convert.ToDecimal(r["DiscountAmount"]),
                    TotalAmount = Convert.ToDecimal(r["TotalAmount"]),
                    Remarks = r["Remarks"]?.ToString(),
                    Status = r["Status"]?.ToString(),
                    Version = Convert.ToInt32(r["Version"]),
                    IsActive = Convert.ToBoolean(r["IsActive"]),
                    BillingPeriodMonths = r.TryGetValue("BillingPeriodMonths", out var bpm) && bpm is not null ? Convert.ToInt32(bpm) : 3,
                    // Stored deposit months / amount (no default months).
                    SecurityDepositMonths = r.TryGetValue("SecurityDepositMonths", out var sdm) && sdm is not null && sdm is not DBNull ? Convert.ToInt32(sdm) : 0,
                    SecurityDeposit = r.TryGetValue("SecurityDeposit", out var sdv) && sdv is not null && sdv is not DBNull ? Convert.ToDecimal(sdv) : 0m,
                    BillingPeriod = r.TryGetValue("BillingPeriod", out var bp) && bp is not null ? bp.ToString() : "3 Months (Quarterly)",
                    BillingPeriodLabel = r.TryGetValue("BillingPeriodLabel", out var bpl) && bpl is not null ? bpl.ToString() : "3 Months (Quarterly)"
                });
            }

            return list;
        }

        public async Task<IEnumerable<QuotationResponse>> GetQuotationsByCustomerAsync(int customerId) =>
            (await GetQuotationsByCustomerPageAsync(customerId, null, null)).Items;

        /// <summary>
        /// False for a quotation the customer has not been sent yet: Draft = a new version waiting for staff to send it
        /// (POST quotation/{id}/versions/{v}/send moves it to Sent). Every other status was sent or is past that stage;
        /// a first quotation is saved as "Active" and the CMS emails it straight away ("Save &amp; email"), which records
        /// no status change, so Active stays visible.
        /// </summary>
        private static bool WasSentToCustomer(IDictionary<string, object?> row) =>
            !string.Equals(row.TryGetValue("Status", out var s) ? s?.ToString()?.Trim() : null, "Draft", StringComparison.OrdinalIgnoreCase)
            // waiting for the sales manager (or sent back to the executive): not sent to the customer (QAPR_01 column; absent before the script)
            && !QuotationApprovalRules.IsHeldBack(row.TryGetValue("ApprovalStatus", out var a) ? a?.ToString() : null);

        /// <summary>
        /// A customer's quotations, newest first. <paramref name="limit"/> null or &lt; 1 = all of them (the old behaviour);
        /// otherwise one page (only that page's quotations are read in full). Total = count before paging.
        /// <paramref name="sentToCustomerOnly"/>: only quotations that were sent to the customer (the customer's own list).
        /// </summary>
        public async Task<(IEnumerable<QuotationResponse> Items, int Total)> GetQuotationsByCustomerPageAsync(
            int customerId, int? page, int? limit, bool sentToCustomerOnly = false)
        {
            IEnumerable<IDictionary<string, object?>> rows = await _db.GetQuotationsByCustomerAsync(customerId);
            if (sentToCustomerOnly) rows = rows.Where(WasSentToCustomer);
            var all = rows.ToList();
            int total = all.Count;
            if (limit is > 0)
                all = all.Skip((Math.Max(page ?? 1, 1) - 1) * limit.Value).Take(limit.Value).ToList();

            var list = new List<QuotationResponse>();

            foreach (var r in all)
            {
                int id = r.TryGetValue("Id", out var idVal) && idVal is not null ? Convert.ToInt32(idVal) : 0;
                if (id > 0)
                {
                    var fullQuotation = await GetQuotationByIdAsync(id);
                    if (fullQuotation != null)
                    {
                        list.Add(fullQuotation);
                    }
                }
            }

            return (list, total);
        }

        public async Task SendQuotationEmailAsync(int quotationId, string? overrideEmail)
        {
            var q = await GetQuotationByIdAsync(quotationId)
                ?? throw new InvalidOperationException("Quotation not found.");

            var targetEmail = overrideEmail ?? q.CustomerEmail
                ?? throw new InvalidOperationException("Recipient email address is required.");

            var pdf = _pdf.GenerateQuotationPdf(q);
            await _email.SendQuotationEmailAsync(targetEmail, q.CustomerName ?? "Valued Customer", q.QuotationNumber ?? $"QTN-{quotationId}", pdf);
        }

        public async Task EnsureMultiRoomBookableAsync(int quotationId)
        {
            if (!await IsStoredMultiRoomAsync(quotationId)) return;   // single room: the booking-rooms repository is never read
            if (!await BookingRoomsSetUpAsync()) throw new MultiRoomNotAvailableException(MultiRoomBooking.NotSetUpMessage);
        }

        /// <summary>True once MRQ_03 to MRQ_14 have run (never throws: a problem reading it means "not set up", so nothing is converted to a first-room-only booking).</summary>
        private async Task<bool> BookingRoomsSetUpAsync()
        {
            if (_bookingRooms == null) return false;
            try { return await _bookingRooms.IsSetUpAsync(); } catch (Exception) { return false; }
        }

        public async Task<string?> GetRoomsLabelAsync(int quotationId)
        {
            if (!await IsStoredMultiRoomAsync(quotationId)) return null;
            var rooms = (await _rooms!.GetAsync(quotationId)).OrderBy(r => r.SortOrder).ToList();
            return rooms.Count == 0 ? null : string.Join(", ", rooms.Select(r => r.SpaceName ?? r.SpaceCode ?? $"Space {r.SpaceId}"));
        }

        /// <summary>True when the quotation was saved with several rooms (DiscountMode set); false before MRQ_01 without reading the rooms tables.</summary>
        private async Task<bool> IsStoredMultiRoomAsync(int quotationId) =>
            _rooms != null && await RoomsSetUpAsync() && !string.IsNullOrWhiteSpace(await _rooms.GetDiscountModeAsync(quotationId));

        public async Task<IDictionary<string, object?>> ConvertQuotationToBookingAsync(int quotationId, int? createdById)
        {
            await EnsureMultiRoomBookableAsync(quotationId);   // a multi-room quotation converts only once MRQ_03 to MRQ_14 have run
            var result = await _db.ConvertQuotationToBookingAsync(quotationId, createdById);
            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                throw new InvalidOperationException(err.ToString());

            if (result.TryGetValue("BookingId", out var bid) && bid is not null)
            {
                try
                {
                    int bookingId = Convert.ToInt32(bid);
                    await _db.GenerateBookingMeetingRoomEntitlementsIfPrivateAsync(bookingId);
                }
                catch
                {
                    // Continue even if entitlement generation encounters non-critical error
                }
            }

            return result;
        }

        public async Task<QuotationResponse> AcceptQuotationAsync(int quotationId, int version, int customerId, string? note, int? userId, string? enteredByStaff = null)
        {
            await EnsureNotExpiredAsync(quotationId);
            await _db.AcceptQuotationAsync(quotationId, version, customerId, note, userId, enteredByStaff);
            var res = await GetQuotationByIdAsync(quotationId);
            return res ?? throw new InvalidOperationException("Failed to load accepted quotation.");
        }

        public async Task<QuotationResponse> DeclineQuotationAsync(int quotationId, int version, int customerId, string note, int? userId, string? enteredByStaff = null)
        {
            if (string.IsNullOrWhiteSpace(note))
                throw new ArgumentException("Decline reason note is mandatory.");

            await EnsureNotExpiredAsync(quotationId);
            await _db.DeclineQuotationAsync(quotationId, version, customerId, note, userId, enteredByStaff);
            var res = await GetQuotationByIdAsync(quotationId);
            return res ?? throw new InvalidOperationException("Failed to load declined quotation.");
        }

        /// <summary>
        /// Refuses to accept or decline a quotation whose last valid day (ValidUntil, Pakistan date) has passed; the
        /// controllers answer 400 with this message.
        /// </summary>
        private async Task EnsureNotExpiredAsync(int quotationId)
        {
            var header = await _db.GetQuotationByIdAsync(quotationId);
            if (header is null || !header.TryGetValue("ValidUntil", out var vu) || vu is null || vu is DBNull) return;
            var validUntil = Convert.ToDateTime(vu);
            if (QuotationValidity.IsPast(validUntil, _clock.Today))
                throw new InvalidOperationException(QuotationValidity.ExpiredMessage(validUntil));
        }

        public async Task<QuotationResponse> CreateNewVersionAsync(int quotationId, int? createdById, QuotationRequest? request)
        {
            if (request != null && (request.SpaceId > 0 || request.Rooms is { Count: >= 2 }))
            {
                // Built from the staff form: the edited office, price, discount and reason are what the new version holds.
                var source = await _db.GetQuotationByIdAsync(quotationId) ?? throw new InvalidOperationException("Source quotation not found.");
                request.CustomerId = Convert.ToInt32(source["CustomerId"]);   // a version stays with the quotation's customer
                OfferSnapshot? srcOffer = null;
                if (_offers != null)
                {
                    try { if ((await _offers.GetSnapshotsAsync(OfferEntity.Quotation, new[] { quotationId })).TryGetValue(quotationId, out var s)) srcOffer = s; }
                    catch (Exception) { srcOffer = null; }
                }
                decimal? srcPerSeat = source.TryGetValue("PerSeatBasePrice", out var ps) && ps != null && ps is not DBNull ? Convert.ToDecimal(ps) : null;
                var (srcType, srcValue) = QuotationApprovalRules.ManualDiscountOf(source);
                string? from = srcValue > 0m ? QuotationApprovalRules.DiscountLabel(srcType, srcValue) : null;
                int next = await _db.GetNextQuotationVersionAsync(quotationId);
                return await CreateCoreAsync(request, createdById, new VersionTarget(quotationId, source["QuotationNumber"]?.ToString() ?? "",
                    next, Convert.ToInt32(source["SpaceId"]), srcPerSeat, srcOffer, from));
            }

            // R15a: the copy below copies the combined table only (not the rooms or the discount mode), so a multi-room quotation is versioned from the form.
            if (await IsStoredMultiRoomAsync(quotationId))
                throw new InvalidOperationException("Make the new version from the form: this quotation has several rooms.");
            var resDict = await _db.CreateQuotationNewVersionAsync(quotationId, createdById);
            int newQuotationId = Convert.ToInt32(resDict["NewQuotationId"]);
            if (await ScheduleSetUpAsync())
                await _schedules!.CopyQuotationRowsAsync(quotationId, newQuotationId);   // the new version starts with the source's table
            var res = await GetQuotationByIdAsync(newQuotationId);
            return res ?? throw new InvalidOperationException("Failed to load newly created quotation version.");
        }

        public async Task<IEnumerable<QuotationResponse>> GetVersionsAsync(int quotationId)
        {
            var rows = await _db.GetQuotationVersionsAsync(quotationId);
            var list = new List<QuotationResponse>();
            foreach (var r in rows)
            {
                int qid = Convert.ToInt32(r["Id"]);
                var qRes = await GetQuotationByIdAsync(qid);
                if (qRes != null) list.Add(qRes);
            }
            return list;
        }

        public async Task<IEnumerable<QuotationActivityDto>> GetActivitiesAsync(int? quotationId, int limit, IReadOnlyCollection<int>? locationIds = null)
        {
            var rows = await _db.GetQuotationActivitiesAsync(quotationId, limit, locationIds);
            var list = new List<QuotationActivityDto>();
            foreach (var a in rows)
            {
                list.Add(new QuotationActivityDto
                {
                    Id = Convert.ToInt32(a["Id"]),
                    QuotationId = Convert.ToInt32(a["QuotationId"]),
                    Version = Convert.ToInt32(a["Version"]),
                    ActivityType = a["ActivityType"]?.ToString() ?? "",
                    Message = a["Message"]?.ToString() ?? "",
                    CustomerNote = a["CustomerNote"]?.ToString(),
                    CreatedDate = Convert.ToDateTime(a["CreatedDate"])
                });
            }
            return list;
        }

        public async Task<(IEnumerable<QuotationResponseItemDto> Rows, int Total)> GetQuotationResponsesAsync(int page, int limit, string? search, IReadOnlyCollection<int>? locationIds = null)
        {
            var (rows, total) = await _db.GetQuotationResponsesAsync(page, limit, search, locationIds);
            var list = new List<QuotationResponseItemDto>();
            foreach (var r in rows)
            {
                list.Add(new QuotationResponseItemDto
                {
                    Id = Convert.ToInt32(r["Id"]),
                    QuotationId = Convert.ToInt32(r["QuotationId"]),
                    Version = r.ContainsKey("Version") && r["Version"] != null && r["Version"] != DBNull.Value ? Convert.ToInt32(r["Version"]) : 1,
                    ResponseType = r["ResponseType"]?.ToString() ?? "",
                    Note = r["Note"]?.ToString(),
                    RespondedByUserId = r.ContainsKey("RespondedByUserId") && r["RespondedByUserId"] != null && r["RespondedByUserId"] != DBNull.Value ? Convert.ToInt32(r["RespondedByUserId"]) : null,
                    RespondedByCustomerId = r.ContainsKey("RespondedByCustomerId") && r["RespondedByCustomerId"] != null && r["RespondedByCustomerId"] != DBNull.Value ? Convert.ToInt32(r["RespondedByCustomerId"]) : null,
                    RespondedDate = Convert.ToDateTime(r["RespondedDate"]),
                    QuotationNumber = r["QuotationNumber"]?.ToString(),
                    QuotationStatus = r["QuotationStatus"]?.ToString(),
                    CustomerName = r["CustomerName"]?.ToString(),
                    CustomerEmail = r["CustomerEmail"]?.ToString(),
                    CustomerPhone = r["CustomerPhone"]?.ToString(),
                    SpaceName = r["SpaceName"]?.ToString()
                });
            }
            return (list, total);
        }

        // ---- manager approval: discount edit and cap (same cap logic as create) ----

        private async Task<QuotationDiscountCap.Limits?> CapLimitsAsync(QuotationResponse q)
        {
            int? spaceLocationId = await _db.GetSpaceLocationIdAsync(q.SpaceId);
            var offeringTypes = (await _db.GetOfferingTypesAsync()).ToList();
            var cap = OfferingTypeLookup.CapOf(OfferingTypeLookup.Find(offeringTypes, q.OfferingTypeId, q.OfferingType, spaceLocationId));
            if (cap == null) return null;
            var cfg = await _db.GetSpaceConfigPriceAsync(q.SpaceId);
            decimal standardMonthly = SpaceConfigPricing.Money(cfg, "PricePerMonth");
            string kind = q.SpaceTypeName ?? "";
            bool meeting = kind.Contains("meeting", StringComparison.OrdinalIgnoreCase) || kind.Contains("conference", StringComparison.OrdinalIgnoreCase);
            int capacity = q.Capacity is > 0 ? q.Capacity.Value : 1;
            decimal perSeat = q.PerSeatBasePrice is > 0 ? q.PerSeatBasePrice.Value : standardMonthly;
            decimal monthlyBase = q.MonthlyBasePrice is > 0 ? q.MonthlyBasePrice.Value : perSeat * capacity;
            return QuotationDiscountCap.Compute(cap.Value, meeting, standardMonthly, perSeat, capacity, monthlyBase);
        }

        public async Task<decimal?> GetDiscountCapPercentAsync(int quotationId)
        {
            var q = await GetQuotationByIdAsync(quotationId);
            if (q == null) return null;
            await EnsureRoomsReadAsync(q);
            // A multi-room quotation: the lowest room cap (each room's cap is already whole-contract). Never worked out from the header or the first room.
            if (IsMultiRoom(q)) return q.Rooms!.Min(r => r.MaxDiscountPercent);
            return (await CapLimitsAsync(q))?.MaxPercent;
        }

        public async Task<(string From, string To, bool Changed)> ApplyDiscountEditAsync(int quotationId, string discountType, decimal discountValue, int? byUserId, int? roomSpaceId = null)
        {
            if (_approvals == null || !await ApprovalSetUpAsync()) throw new QuotationApprovalNotSetUpException();
            var q = await GetQuotationByIdAsync(quotationId) ?? throw new QuotationApprovalNotFoundException();
            await EnsureRoomsReadAsync(q);
            if (IsMultiRoom(q)) return await ApplyMultiRoomDiscountEditAsync(q, discountType, discountValue, roomSpaceId);
            var header = await _db.GetQuotationByIdAsync(quotationId) ?? throw new QuotationApprovalNotFoundException();
            var (curType, curValue) = QuotationApprovalRules.ManualDiscountOf(header);
            string type = QuotationApprovalRules.NormalizeType(discountType);
            string from = QuotationApprovalRules.DiscountLabel(curType, curValue);
            string to = QuotationApprovalRules.DiscountLabel(type, discountValue);
            if (discountValue < 0m) throw new QuotationApprovalRuleException("The discount cannot be negative.");
            if (type == curType && discountValue == curValue) return (from, to, false);

            var limits = await CapLimitsAsync(q) ?? throw new QuotationApprovalRuleException(OfferingTypeLookup.NotSetUpMessage);
            if (type == "Percentage" && discountValue > limits.MaxPercent)
                throw new QuotationApprovalRuleException($"The discount can be at most {limits.MaxPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}% for this offering type.");
            if (type == "Amount" && discountValue > limits.MaxFixed)
                throw new QuotationApprovalRuleException($"The discount can be at most PKR {limits.MaxFixed.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} for this offering type.");

            int capacity = q.Capacity is > 0 ? q.Capacity.Value : 1;
            decimal monthlyBase = q.MonthlyBasePrice is > 0 ? q.MonthlyBasePrice.Value : (q.PerSeatBasePrice ?? 0m) * capacity;
            decimal subtotal = q.SubtotalAmount;
            decimal discountAmount = type == "Amount" ? Math.Min(discountValue, subtotal) : Math.Round(subtotal * (discountValue / 100m), 2);
            decimal total = Math.Max(0m, subtotal - discountAmount);
            decimal pct = type == "Amount" ? 0m : discountValue;
            decimal deposit = SecurityDepositRules.Amount(q.SecurityDepositMonths, monthlyBase,
                SecurityDepositRules.DiscountFraction(type, discountValue, monthlyBase));

            // The offer snapshot is kept: the offer itself stays as it was, only the manual part and the final figures are worked out again.
            OfferSnapshot? snapshot = null;
            if (q.OfferId is > 0)
            {
                var b = OfferPricing.Breakdown(q.OfferDiscountType, q.OfferDiscountValue ?? 0m, q.OfferApplyToDeposit ?? false, monthlyBase, capacity,
                    OfferPricing.DefaultPerSeatSupportRate, type, discountValue, q.SecurityDepositMonths, deposit);
                snapshot = new OfferSnapshot
                {
                    OfferId = q.OfferId, OfferName = q.OfferName, OfferDiscountType = q.OfferDiscountType, OfferDiscountValue = q.OfferDiscountValue,
                    OfferApplyTo = q.OfferApplyTo, OfferApplyToDeposit = q.OfferApplyToDeposit,
                    OfferDiscountAmount = b.OfferDiscountAmount, ManualDiscountAmount = b.ManualDiscountAmount,
                    FinalMonthlyRent = b.FinalMonthlyRent, FinalSecurityDeposit = b.FinalSecurityDeposit
                };
                deposit = b.FinalSecurityDeposit;
            }

            await _approvals.UpdateDiscountAsync(new QuotationDiscountUpdate(quotationId, type, pct, discountAmount, total, deposit, byUserId, snapshot));
            return (from, to, true);
        }

        public async Task SendQuotationAsync(int quotationId, int? userId)
        {
            await _db.SendQuotationStatusAsync(quotationId, "Sent", userId);
        }

        public async Task<IEnumerable<OfferingTypeDto>> GetOfferingTypesAsync(bool? activeOnly = null, int? locationId = null)
        {
            var rows = await _db.GetOfferingTypesAsync(activeOnly, locationId);
            return rows.Select(r => new OfferingTypeDto
            {
                Id = Convert.ToInt32(r["Id"]),
                Description = r["Description"]?.ToString() ?? "",
                DiscountCap = Convert.ToDecimal(r["DiscountCap"]),
                Status = r.ContainsKey("Status") && r["Status"] != null && r["Status"] != DBNull.Value
                    ? Convert.ToBoolean(r["Status"])
                    : true,
                LocationId = r.ContainsKey("LocationId") && r["LocationId"] != null && r["LocationId"] != DBNull.Value
                    ? Convert.ToInt32(r["LocationId"])
                    : null
            }).ToList();
        }
    }
}
