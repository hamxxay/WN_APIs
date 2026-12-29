using System.Transactions;
using IsolationLevel = System.Transactions.IsolationLevel;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.Helpers;
using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.Interfaces;
using WorkNest.Common.Responses;
using WorkNest.Domain.Enums;

namespace WorkNest.Application.Services
{
    public class BookingService : IBookingService
    {
        private readonly IDbRepository _db;
        private readonly IEmailService _email;
        private readonly IPdfService _pdf;
        private readonly IOrderStatusService _orderStatus;
        private readonly IBusinessClock _clock;
        private readonly IOffersRepository? _offers;
        private readonly IBookingEndRepository? _ends;   // End booking: scheduledEndDate on the details ("Ending on" badge)
        private readonly IBookingRoomsRepository? _rooms;   // several-room bookings (MRQ_03 to MRQ_14); null = every booking is single-room
        private readonly IBookingScheduleService? _schedules;   // a several-room booking's first billing period (the confirmation's figures)
        private readonly WorkNest.Application.Services.CombinedInvoices.ICombinedInvoiceForecaster? _combined;   // combined invoices (CMB 3.1)
        public BookingService(IDbRepository db, IEmailService email, IPdfService pdf, IOrderStatusService orderStatus, IBusinessClock clock, IOffersRepository? offers = null,
            IBookingEndRepository? ends = null, IBookingRoomsRepository? rooms = null, IBookingScheduleService? schedules = null,
            WorkNest.Application.Services.CombinedInvoices.ICombinedInvoiceForecaster? combined = null) { _combined = combined; _schedules = schedules; _db = db; _email = email; _pdf = pdf; _orderStatus = orderStatus; _clock = clock; _offers = offers; _ends = ends; _rooms = rooms; }

        /// <summary>The offer snapshot of these bookings (empty when there is none, the script has not run, or offers are not wired).</summary>
        private async Task<IReadOnlyDictionary<int, OfferSnapshot>> OfferSnapshotsOfAsync(IEnumerable<int> bookingIds)
        {
            if (_offers == null) return new Dictionary<int, OfferSnapshot>();
            try { return await _offers.GetSnapshotsAsync(OfferEntity.Booking, bookingIds); }
            catch (Exception) { return new Dictionary<int, OfferSnapshot>(); }
        }

        /// <summary>Adds the 10 offer snapshot keys (PascalCase here, camelCase in the JSON) to a booking row; null when the booking has no offer.</summary>
        public static void PutOffer(IDictionary<string, object?> row, OfferSnapshot? s)
        {
            row["OfferId"] = s?.OfferId; row["OfferName"] = s?.OfferName; row["OfferDiscountType"] = s?.OfferDiscountType;
            row["OfferDiscountValue"] = s?.OfferDiscountValue; row["OfferApplyTo"] = s?.OfferApplyTo; row["OfferApplyToDeposit"] = s?.OfferApplyToDeposit;
            row["OfferDiscountAmount"] = s?.OfferDiscountAmount; row["ManualDiscountAmount"] = s?.ManualDiscountAmount;
            row["FinalMonthlyRent"] = s?.FinalMonthlyRent; row["FinalSecurityDeposit"] = s?.FinalSecurityDeposit;
        }

        // Booking statuses (WN_BookingStatuses): 5 Pending, 33 Confirmed. 1 is an older "pending" value still
        // written on new bookings (it has no WN_BookingStatuses row), so it counts as pending too.
        private static readonly int[] PendingBookingStatusIds = { 1, (int)BookingStatus.Pending };

        public async Task<List<int>> ConfirmPaidBookingsAsync()
        {
            var st = await _orderStatus.GetInvoiceStatusesAsync(); // Paid = legacy 2 + OrderStatus 'Paid'
            var voids = st.Cancelled.Append(5); // legacy void + OrderStatus 'Cancelled'
            var ids = await _db.GetPendingBookingsWithPaidFirstInvoiceDbAsync(PendingBookingStatusIds, st.Paid, voids);
            foreach (var id in ids)
                await _db.UpdateBookingStatusAsync(id, (byte)BookingStatus.Confirmed, null);
            return ids;
        }

        public async Task<(IEnumerable<object> Items, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId = null)
        {
            var (rows, total) = await _db.GetBookingsAsync(page, limit, search, locationId);
            var list = rows.ToList();
            if (_offers != null)
            {
                int Id(IDictionary<string, object?> r) => (r.TryGetValue("BookingId", out var v) || r.TryGetValue("Id", out v)) && v is not null && v is not DBNull ? Convert.ToInt32(v) : 0;
                var snaps = await OfferSnapshotsOfAsync(list.Select(Id));
                foreach (var r in list) PutOffer(r, snaps.TryGetValue(Id(r), out var sn) ? sn : null);
            }
            await BookingRoomsDisplay.PutAsync(_rooms, list);   // several-room bookings: Rooms on their rows (stage 6)
            return (list.Cast<object>(), total);
        }

        public async Task PutInitialPayableAsync(IEnumerable<object> rows)
        {
            // The list procedure puts the first invoice's total there once there is one: that amount stands.
            var list = rows.OfType<IDictionary<string, object?>>().Where(r => !(r.TryGetValue("InitialPayable", out var v) && v is not null and not DBNull))
                .Select(r => (Row: r, Id: RowInt(r, "BookingId") ?? RowInt(r, "Id") ?? 0)).Where(x => x.Id > 0).ToList();
            if (list.Count == 0) return;
            try
            {
                var ids = list.Select(x => x.Id).Distinct().ToList();
                var challans = await _db.GetChallansWithDetailsAsync(ids);
                var offerSnaps = await OfferSnapshotsOfAsync(ids);
                var roomsOf = await RoomsOfAsync(ids);
                var termsOf = await TermsOfAsync(ids);
                foreach (var (row, id) in list)
                {
                    if (termsOf != null && termsOf.TryGetValue(id, out var terms)) row["AppliedTaxPercentage"] = terms.TaxPercent;
                    if (!challans.TryGetValue(id, out var ch) || ch.ChallanHeader is null) continue;
                    try { row["InitialPayable"] = (await BuildChallanAsync(ch.ChallanHeader, ch.Lines, offerSnaps, roomsOf, termsOf)).TotalPayable; }
                    catch (Exception ex) { Console.WriteLine($"[BookingAmounts] amount of booking {id} could not be worked out: {ex.Message}"); }
                }
            }
            catch (Exception ex) { Console.WriteLine($"[BookingAmounts] amounts of {list.Count} booking(s) could not be read: {ex.Message}"); }   // the list must still open
        }

        public async Task<IEnumerable<object>> GetMyBookingsAsync(string userEmail) =>
            (await GetMyBookingRowsAsync(userEmail, withRooms: true)).Rows.Cast<object>();

        /// <summary>The rooms of these several-room bookings; none (every booking single-room) when they can't be read (rooms must never break the list).</summary>
        private async Task<IReadOnlyDictionary<int, BookingRoomsInfo>?> RoomsOfAsync(IReadOnlyCollection<int> bookingIds)
        {
            if (_rooms == null || bookingIds.Count == 0) return null;
            try { return await _rooms.GetRoomsOfBookingsAsync(bookingIds); }
            catch (Exception ex) { Console.WriteLine($"[BookingRooms] rooms of {bookingIds.Count} booking(s) could not be read: {ex.Message}"); return null; }
        }

        /// <summary>The rooms of one several-room booking; null (single-room) when they can't be read (rooms must never break the details).</summary>
        private async Task<BookingRoomsInfo?> RoomsOfAsync(int bookingId)
        {
            if (_rooms == null) return null;
            try { return await _rooms.GetRoomsAsync(bookingId); }
            catch (Exception ex) { Console.WriteLine($"[BookingRooms] rooms of booking {bookingId} could not be read: {ex.Message}"); return null; }
        }

        /// <summary>The first billing period of a booking, as its first invoice bills it; null when it can't be read (the figures are then worked out from the booking).</summary>
        private async Task<ScheduleInvoiceSource?> FirstPeriodOfAsync(int bookingId)
        {
            if (_schedules == null) return null;
            try { return await _schedules.GetFirstPeriodAsync(bookingId); }
            catch (Exception ex) { Console.WriteLine($"[BookingAmounts] first billing period of booking {bookingId} could not be read: {ex.Message}"); return null; }
        }

        /// <summary>The tax rate and discount the booking's invoices use, so the confirmation asks for the same amount; 16% (the old figure) and no discount when they can't be read.</summary>
        private async Task<BookingBillingTerms> TermsOfAsync(int bookingId, IReadOnlyDictionary<int, BookingBillingTerms>? known = null) =>
            (known ?? await TermsOfAsync(new[] { bookingId }))?.GetValueOrDefault(bookingId) ?? new BookingBillingTerms(16.00m, 0m, 0m);

        /// <summary>The same for several bookings in one read; null when they can't be read.</summary>
        private async Task<IReadOnlyDictionary<int, BookingBillingTerms>?> TermsOfAsync(IReadOnlyCollection<int> bookingIds)
        {
            if (_schedules == null) return null;
            try { return await _schedules.GetBillingTermsAsync(bookingIds); }
            catch (Exception ex) { Console.WriteLine($"[BookingAmounts] tax rates of {bookingIds.Count} booking(s) could not be read: {ex.Message}"); return null; }
        }

        /// <summary>Open door-access suspensions of these bookings; none when they can't be read (a notice must never break the list).</summary>
        private async Task<IDictionary<int, BookingAccessSuspensionInfo>> SuspensionsOfAsync(IEnumerable<int> bookingIds)
        {
            try { return await _db.GetOpenAccessSuspensionsDbAsync(bookingIds, _clock.Today); }
            catch (Exception) { return new Dictionary<int, BookingAccessSuspensionInfo>(); }
        }

        /// <summary>The combined invoices among these and their bookings (step 3.6); empty if it cannot be read, so the page still shows.</summary>
        private async Task<IDictionary<int, IReadOnlyList<CombinedInvoiceBooking>>> CombinedOfAsync(IEnumerable<int?> invoiceIds)
        {
            try { return await _db.GetCombinedInvoiceBookingsDbAsync(invoiceIds.Where(i => i.HasValue).Select(i => i!.Value)) ?? new Dictionary<int, IReadOnlyList<CombinedInvoiceBooking>>(); }
            catch (Exception) { return new Dictionary<int, IReadOnlyList<CombinedInvoiceBooking>>(); }
        }

        /// <summary>
        /// GET booking/my rows with TotalPayable / TotalPaidAmount and the door-access notice: AccessSuspended,
        /// AccessSuspendedReason (plain text for the customer), AccessSuspendedInvoiceId / AccessSuspendedInvoiceNumber
        /// (the unpaid invoice to open). Rejected / cancelled bookings never carry the notice.
        /// </summary>
        private async Task<(List<IDictionary<string, object?>> Rows, IDictionary<int, BookingAccessSuspensionInfo> Suspensions)> GetMyBookingRowsAsync(string userEmail, bool withRooms)
        {
            var rows = (await _db.GetMyBookingsAsync(userEmail)).ToList();

            // TotalPayable = the amount on the booking's challan, exactly as GET booking/{id}/challan returns it
            // (same procedure, same calculation), read for all the bookings in one round trip. Null when there is no challan.
            var ids = rows.Select(r => r.TryGetValue("BookingId", out var v) && v is not null ? Convert.ToInt32(v) : 0).ToList();
            var challans = await _db.GetChallansWithDetailsAsync(ids);
            // TotalPaidAmount: what is recorded as paid on the booking (0 = nothing; the customer cancel is refused when > 0).
            var paid = await _db.GetBookingPaidAmountsDbAsync(ids);
            var offerSnaps = _offers == null ? null : await OfferSnapshotsOfAsync(ids);   // the challans below show the booking's offer
            // Several-room bookings: one query for all the rows (their challans need the rooms too).
            var roomsOf = await RoomsOfAsync(ids);
            var termsOf = await TermsOfAsync(ids);
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i]["TotalPaidAmount"] = paid.TryGetValue(ids[i], out var paidAmount) ? paidAmount : 0m;
                decimal? totalPayable = null;
                if (challans.TryGetValue(ids[i], out var ch) && ch.ChallanHeader is not null)
                {
                    try { totalPayable = (await BuildChallanAsync(ch.ChallanHeader, ch.Lines, offerSnaps, roomsOf, termsOf)).TotalPayable; }
                    catch (Exception) { totalPayable = null; } // one odd challan must not break the whole list
                }
                rows[i]["TotalPayable"] = totalPayable;
            }

            var suspensions = await SuspensionsOfAsync(ids);
            var combinedSuspensions = await CombinedOfAsync(suspensions.Values.Select(s => s.InvoiceId));
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                // A single-room row gets no key; My Bills does not show rooms.
                if (withRooms && roomsOf != null && roomsOf.TryGetValue(ids[i], out var roomInfo))
                {
                    MultiRoomBooking.PutRooms(row, roomInfo);
                    if (roomInfo.Rooms.Count > 0) row["SpaceName"] = MultiRoomBooking.RoomsLabel(roomInfo);   // the customer website and app print this name
                }
                bool closed = CustomerBills.IsClosedBooking(RowText(row, "BookingStatusCode"), RowText(row, "BookingStatusLabel"));
                var s = !closed && suspensions.TryGetValue(ids[i], out var found) ? found : null;
                row["AccessSuspended"] = s != null;
                string? covers = s?.InvoiceId is int sid && combinedSuspensions.TryGetValue(sid, out var cb) ? CustomerBills.CombinedSpacesLabel(cb) : null;
                row["AccessSuspendedReason"] = s != null ? CustomerBills.SuspensionMessage(s.InvoiceNumber, s.InvoiceDueOn, RowText(row, "ChallanNumber"), covers) : null;
                row["AccessSuspendedInvoiceId"] = s?.InvoiceId;
                row["AccessSuspendedInvoiceNumber"] = s?.InvoiceNumber;
            }
            return (rows, suspensions);
        }

        private static string? RowText(IDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null && v is not DBNull && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString()!.Trim() : null;

        private static decimal RowDecimal(IDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : 0m;

        private static int? RowInt(IDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null && v is not DBNull ? Convert.ToInt32(v) : null;

        private static DateTime? RowDate(IDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) ? ParseDateSafely(v is DBNull ? null : v) : null;

        public async Task<MyBillsDto> GetMyBillsAsync(string userEmail)
        {
            var today = _clock.Today;
            var now = _clock.Now;
            var invoiceRows = await _db.GetMyInvoicesDbAsync(userEmail);
            var (bookingRows, suspensions) = await GetMyBookingRowsAsync(userEmail, withRooms: false);
            var bills = new List<MyBillDto>();
            // A combined invoice (step 3.6) is one row here already (one invoice); it names every booking's space, and its door
            // notice counts for every booking on it. Its total, paid and balance are the whole invoice's: the customer pays it once.
            var combinedOf = await CombinedOfAsync(invoiceRows.Select(r => RowInt(r, "Id")));

            foreach (var r in invoiceRows)
            {
                int statusId = RowInt(r, "StatusId") ?? 0;
                if (statusId == 40) continue;
                var statusDescription = RowText(r, "StatusDescription");
                decimal total = Math.Round(RowDecimal(r, "GrandTotal"), 2), withheld = Math.Round(RowDecimal(r, "WHTAmount"), 2), paid = Math.Round(RowDecimal(r, "PaidTotal"), 2);
                var dueOn = RowDate(r, "DueOn")?.Date;
                var state = CustomerBills.ClassifyInvoice(statusId, statusDescription, total, withheld, paid, dueOn, today);
                if (state.IsVoid && paid < 1m) continue; // a voided invoice with nothing paid on it is not a bill any more

                int? bookingId = RowInt(r, "BookingId");
                bool closed = CustomerBills.IsClosedBooking(RowText(r, "BookingStatusCode"), RowText(r, "BookingStatusLabel"));
                int invoiceId = RowInt(r, "Id") ?? 0;
                var s = bookingId.HasValue && !closed && suspensions.TryGetValue(bookingId.Value, out var found) ? found : null;
                bool suspendedNow = s != null && s.InvoiceId == invoiceId;
                combinedOf.TryGetValue(invoiceId, out var onInvoice);
                if (onInvoice != null && !suspendedNow)
                    suspendedNow = onInvoice.Any(b => suspensions.TryGetValue(b.BookingId, out var bs) && bs.InvoiceId == invoiceId);
                DateTime? suspendsOn = null;
                if (!closed && !suspendedNow && bookingId.HasValue && dueOn.HasValue && state.Balance >= 1m
                    && CustomerBills.CountsForSuspension(statusId, statusDescription))
                {
                    var on = CustomerBills.AccessSuspendsOn(dueOn.Value);
                    if (on > today) suspendsOn = on;
                }

                bills.Add(new MyBillDto
                {
                    Kind = "invoice",
                    InvoiceId = invoiceId,
                    InvoicePublicId = r.TryGetValue("PublicId", out var pid) && pid is Guid g ? g : null,
                    Number = RowText(r, "InvoiceNumber") ?? $"Invoice #{invoiceId}",
                    Title = CustomerBills.InvoiceTitle(RowInt(r, "InvoiceTypeId")),
                    BookingId = bookingId,
                    BookingStatus = RowText(r, "BookingStatusLabel") ?? RowText(r, "BookingStatusCode"),
                    BookingClosed = closed,
                    SpaceName = onInvoice != null ? CustomerBills.CombinedSpacesLabel(onInvoice) : RowText(r, "SpaceName"),
                    IsCombined = onInvoice != null,
                    BookingIds = onInvoice?.Select(b => b.BookingId).ToList(),
                    SpaceCode = RowText(r, "SpaceCode"),
                    LocationName = RowText(r, "LocationName"),
                    IssuedOn = RowDate(r, "IssuedOn")?.Date,
                    DueOn = dueOn,
                    PeriodStart = RowDate(r, "PeriodStart"),
                    PeriodEnd = RowDate(r, "PeriodEnd"),
                    CurrencyCode = RowText(r, "CurrencyCode") ?? "PKR",
                    Total = total,
                    SubTotal = Math.Round(RowDecimal(r, "SubTotal"), 2),
                    DiscountTotal = Math.Round(RowDecimal(r, "DiscountTotal"), 2),
                    RoomRentExclTax = Math.Round(RowDecimal(r, "RoomRentExclTax"), 2),
                    ServiceCharges = Math.Round(RowDecimal(r, "ServiceCharges"), 2),
                    TaxTotal = Math.Round(RowDecimal(r, "TaxTotal"), 2),
                    OneTimeDiscountAmount = r.TryGetValue("OneTimeDiscountAmount", out var otdVal) && otdVal is not null && otdVal is not DBNull
                        ? Math.Round(Convert.ToDecimal(otdVal), 2)
                        : null,
                    OneTimeDiscountDescription = RowText(r, "OneTimeDiscountDescription"),
                    TaxWithheld = withheld,
                    // Marked paid in the database (bank / fee receipt) counts as paid in full.
                    Paid = state.Status == CustomerBills.Paid ? Math.Max(paid, total - withheld) : paid,
                    Balance = state.Balance,
                    Status = state.Status,
                    IsOverdue = state.IsOverdue,
                    DaysOverdue = state.DaysOverdue,
                    AccessSuspendsOn = suspendsOn,
                    AccessSuspended = suspendedNow,
                    HasPdf = invoiceId > 0
                });
            }

            // Booking challans with no invoice at all (older bookings): the challan is the bill.
            var invoicedBookings = new HashSet<int>(invoiceRows.Select(r => RowInt(r, "BookingId") ?? 0).Where(id => id > 0)
                .Concat(combinedOf.Values.SelectMany(v => v.Select(b => b.BookingId))));
            foreach (var row in bookingRows)
            {
                int bookingId = RowInt(row, "BookingId") ?? 0;
                var challanNumber = RowText(row, "ChallanNumber");
                if (bookingId <= 0 || challanNumber == null || invoicedBookings.Contains(bookingId)) continue;
                if (!row.TryGetValue("TotalPayable", out var tp) || tp is null) continue; // amount unknown: not shown as a bill
                decimal total = Math.Round(Convert.ToDecimal(tp), 2), paid = Math.Round(RowDecimal(row, "TotalPaidAmount"), 2);
                var code = RowText(row, "BookingStatusCode");
                var label = RowText(row, "BookingStatusLabel");
                bool closed = CustomerBills.IsClosedBooking(code, label);
                bool pending = CustomerBills.IsPendingBooking(code, label);
                var validUntil = RowDate(row, "ChallanValidUntil");
                var state = CustomerBills.ClassifyChallan(pending, closed, total, paid, validUntil, now);
                if (state.IsVoid) continue; // rejected / cancelled with nothing paid: nothing to show
                var bookedOn = RowDate(row, "BookedOn");
                bool suspendedNow = !closed && suspensions.TryGetValue(bookingId, out var s) && s.InvoiceId == null;

                bills.Add(new MyBillDto
                {
                    Kind = "challan",
                    Number = challanNumber,
                    Title = "Booking challan",
                    BookingId = bookingId,
                    BookingStatus = label ?? code,
                    BookingClosed = closed,
                    SpaceName = RowText(row, "SpaceName"),
                    SpaceCode = RowText(row, "SpaceCode"),
                    LocationName = RowText(row, "LocationName"),
                    // WN_Bookings.CreatedOn is UTC; shown as the Pakistan date.
                    IssuedOn = bookedOn.HasValue ? _clock.FromUtc(bookedOn.Value).Date : null,
                    DueOn = validUntil,
                    PeriodStart = RowDate(row, "StartOn"),
                    PeriodEnd = RowDate(row, "EndOn"),
                    Total = total,
                    // A booking is confirmed once its challan is paid.
                    Paid = state.Status == CustomerBills.Paid && !closed ? Math.Max(paid, total) : paid,
                    Balance = state.Balance,
                    Status = state.Status,
                    AccessSuspended = suspendedNow,
                    HasPdf = false
                });
            }

            var sorted = CustomerBills.Sort(bills);
            return new MyBillsDto { Items = sorted, Summary = CustomerBills.Summarize(sorted) };
        }

        public async Task<IEnumerable<object>> GetRecentBookingsAsync(int top = 10) =>
            (await _db.GetRecentBookingsAsync(top)).Cast<object>();

        public async Task<ApiResponse> GetBookingByIdAsync(Guid publicId, string? userEmail)
        {
            var data = await _db.GetBookingByPublicIdAsync(publicId, userEmail);
            if (data is null) return ApiResponse.Fail("Booking not found");
            // Same flag and door-access notice as GET booking/{id}: the row is WN_vw_BookingSummary (v.*).
            data["BillingFiguresReliable"] = BillingFiguresReliable(data);
            int bookingId = RowInt(data, "BookingId") ?? 0;
            if (_offers != null) PutOffer(data, (await OfferSnapshotsOfAsync(new[] { bookingId })).TryGetValue(bookingId, out var offerSn) ? offerSn : null);
            var s = bookingId > 0 && !CustomerBills.IsClosedBooking(RowText(data, "BookingStatusCode"), RowText(data, "BookingStatusLabel"))
                    && (await SuspensionsOfAsync(new[] { bookingId })).TryGetValue(bookingId, out var found) ? found : null;
            data["AccessSuspended"] = s != null;
            data["AccessSuspendedReason"] = s != null ? CustomerBills.SuspensionMessage(s.InvoiceNumber, s.InvoiceDueOn, RowText(data, "ChallanNumber")) : null;
            data["AccessSuspendedInvoiceId"] = s?.InvoiceId;
            data["AccessSuspendedInvoiceNumber"] = s?.InvoiceNumber;
            await BookingRoomsDisplay.PutAsync(_rooms, data);   // several-room bookings: Rooms (stage 6)
            return ApiResponse.Ok(data);
        }

        public async Task<ApiResponse> GetBookingCalendarAsync(int spaceId, int year, int month, bool includeBookings = false)
        {
            var result = await _db.GetBookingCalendarAsync(spaceId, year, month);
            var bookedDates = new HashSet<string>();
            foreach (var b in result)
            {
                var s = b.TryGetValue("StartOn", out var sv) ? sv as DateTime? : null;
                var e = b.TryGetValue("EndOn",   out var ev) ? ev as DateTime? : null;
                if (s is null || e is null) continue;
                for (var d = s.Value.Date; d <= e.Value.Date; d = d.AddDays(1))
                    bookedDates.Add(d.ToString("yyyy-MM-dd"));
            }
            // Booker names / emails are for staff only; the public calendar gets the booked dates.
            return includeBookings ? ApiResponse.Ok(new { bookedDates, bookings = result }) : ApiResponse.Ok(new { bookedDates });
        }

        public async Task<ApiResponse> GetAvailableSpacesForBookingAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int? capacity, string? shiftType = "24_7")
        {
            var result = await _db.GetAvailableSpacesForBookingAsync(spaceTypeId, startOn, endOn, capacity, shiftType);
            return ApiResponse.Ok(result);
        }

        public async Task<ApiResponse> GetAvailableSpacesForReassignmentAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int excludeBookingId, string? shiftType = "24_7")
        {
            var result = await _db.GetAvailableSpacesForReassignmentAsync(spaceTypeId, startOn, endOn, excludeBookingId, shiftType);
            return ApiResponse.Ok(result);
        }

        public async Task<ApiResponse> GetSmartAvailableSpacesAsync(string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? shiftType = "24_7", int? locationId = null)
        {
            var result = await _db.GetSmartAvailableSpacesAsync(categoryCode, startOn, endOn, capacity, shiftType, locationId);
            return ApiResponse.Ok(result);
        }

        public async Task<ApiResponse> CreateBookingAsync(BookingRequest request, string userEmail)
        {
            var cnicError = Cnic.Validate(request.CnicOrPassport);
            if (cnicError != null) return ApiResponse.Fail(cnicError);
            var phoneError = Phone.Validate(request.PhoneNumber);
            if (phoneError != null) return ApiResponse.Fail(phoneError);

            var userRow = await _db.GetUserByEmailAsync(userEmail);
            if (userRow is null) return ApiResponse.Fail("User not found");
            var userId = userRow.TryGetValue("Id", out var uid) ? Convert.ToInt32(uid) : (int?)null;
            if (userId is null) return ApiResponse.Fail("User ID not resolved");

            var customerRow = await _db.GetCustomerByUserIdAsync(userId.Value);
            if (customerRow is null)
            {
                if (string.IsNullOrWhiteSpace(request.FirstName))
                {
                    return new ApiResponse
                    {
                        IsSuccessful = false,
                        Message = "CustomerProfileRequired",
                        Errors = new List<string> { "Please complete your customer profile details to book a space." }
                    };
                }
            }

            var pricingId = await ResolvePricingIdAsync(request.SpaceId ?? 0);
            // pricingId may be 0; WN_Bookings_Insert handles category fallback

            var shiftType = !string.IsNullOrWhiteSpace(request.ShiftType) ? request.ShiftType : null;
            if (string.IsNullOrWhiteSpace(shiftType) && request.OfferingTypeId.HasValue)
            {
                int otId = request.OfferingTypeId.Value;
                if (otId == 2 || otId == 5) shiftType = "morning";
                else if (otId == 3 || otId == 6) shiftType = "evening";
                else if (otId == 1 || otId == 4) shiftType = "24_7";
            }
            if (string.IsNullOrWhiteSpace(shiftType))
            {
                shiftType = !string.IsNullOrWhiteSpace(request.OfferingType) ? request.OfferingType : "24_7";
            }

            var result = await _db.InsertBookingAsync(
                userId.Value, request.SpaceId ?? 0, pricingId,
                request.StartDateTime, request.EndDateTime,
                request.Notes, userId, userEmail,
                request.FirstName != null ? userEmail : null,
                request.FirstName, request.LastName, request.PhoneNumber,
                request.CnicOrPassport, request.Address, request.CityId,
                "Created during self-booking",
                0, "Percentage", 0, null, null, null, null, null, shiftType);

            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                return ApiResponse.Fail(err.ToString() ?? "An error occurred");

            return ApiResponse.Ok(result, "Booking created.");
        }

        public const string EndNotAfterStartMessage = "End date must be after start date.";
        public const string PastStartMessage = "Only a super admin can create a booking that starts in the past.";

        public async Task<ApiResponse> CreateAdminBookingAsync(AdminBookingRequest request, string? actorEmail, IReadOnlyCollection<int>? allowedLocationIds = null,
            bool mayBackdate = true)
        {
            if (request is null)
                return ApiResponse.Fail("Request body is required.");

            var phoneError = Phone.Validate(request.Phone);
            if (phoneError != null) return ApiResponse.Fail(phoneError);

            // Security Deposit (Months): 0, 1, 2 or 3 only.
            if (!SecurityDepositRules.IsValidMonths(request.SecurityDepositMonths))
                return ApiResponse.Fail(SecurityDepositRules.InvalidMonthsMessage);

            // Dates are checked before anything is saved (resolving the customer may create their login).
            DateTime startOn = request.StartDateTime ?? ParseFlexibleDate(
                request.StartDate ?? request.StartOn ?? request.ContractStartDate ?? request.BillingStartDate ?? request.EffectiveFrom);

            DateTime endOn = request.EndDateTime ?? ParseFlexibleDate(
                request.EndDate ?? request.EndOn ?? request.ContractEndDate);

            if (startOn == default)
            {
                startOn = _clock.Today;
            }

            if (startOn.Date < _clock.Today.Date && !mayBackdate)
                return ApiResponse.Fail(PastStartMessage);

            if (endOn == default)
            {
                int months = request.BillingPeriodMonths ?? request.AdvanceRentMonths ?? 1;
                if (months <= 0) months = 1;
                // Inclusive end date: a booking starting on the 1st ends on the last day of the month, not the 1st of the next.
                endOn = startOn.AddMonths(months).AddDays(-1);
            }
            else if (endOn <= startOn)
            {
                return ApiResponse.Fail(EndNotAfterStartMessage);
            }

            // Staff bookings go to an existing customer (one with a customer code) only: never to a login made up on the spot.
            var (userId, bookingCustomer, customerError) = await ResolveAdminBookingCustomerAsync(request);
            if (customerError is not null)
                return ApiResponse.Fail(customerError);
            // WN_Bookings_Insert finds the customer code from the user, then the email: send this customer's email.
            var customerEmail = Str(bookingCustomer!, "Email") ?? request.CustomerEmail;

            int spaceId = request.SpaceId ?? 0;

            if (spaceId == 0 && !string.IsNullOrWhiteSpace(request.SpaceIdGuid))
            {
                if (int.TryParse(request.SpaceIdGuid, out var sIdInt) && sIdInt > 0)
                {
                    spaceId = sIdInt;
                }
                else
                {
                    var (rows, _) = await _db.GetSpacesAsync(1, 10000, null);
                    var match = rows.FirstOrDefault(r =>
                        (r.TryGetValue("PublicId", out var g) || r.TryGetValue("IdGUID", out g) || r.TryGetValue("publicId", out g) || r.TryGetValue("idGUID", out g) || r.TryGetValue("Id", out g) || r.TryGetValue("id", out g)) &&
                        string.Equals(g?.ToString(), request.SpaceIdGuid, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                        spaceId = match.TryGetValue("Id", out var sid) ? Convert.ToInt32(sid) : 0;
                }
            }

            if (spaceId == 0)
                return ApiResponse.Fail("SpaceId or SpaceIdGuid is required.");

            // Location-bound staff (Admin / Sales Executive) may only book spaces in the location they are working in.
            if (allowedLocationIds != null && await _db.GetSpaceLocationIdAsync(spaceId) is int spaceLocationId && !allowedLocationIds.Contains(spaceLocationId))
                return ApiResponse.Fail("You can only create bookings for the locations you're assigned to.");

            int? actorId = null;
            if (!string.IsNullOrWhiteSpace(actorEmail))
            {
                var actorRow = await _db.GetUserByEmailAsync(actorEmail);
                actorId = actorRow?.TryGetValue("Id", out var aid) == true ? Convert.ToInt32(aid) : (int?)null;
            }

            var pricingId = await ResolvePricingIdAsync(spaceId);

            var discountType = string.IsNullOrWhiteSpace(request.DiscountType) ? "Percentage" : request.DiscountType;
            var discountValue = request.DiscountValue > 0 ? request.DiscountValue : request.DiscountPercentage;
            if (discountType == "Percentage" && (discountValue < 0 || discountValue > 100))
                return ApiResponse.Fail("Percentage discount must be between 0 and 100.");
            if (discountValue < 0)
                return ApiResponse.Fail("Discount value cannot be negative.");

            // Base price and discount cap: same rules as QuotationService.CreateQuotationAsync.
            var (standardPerSeat, spaceCapacity, categoryCode, spaceName, spaceTypeName) = await GetSpacePricingAsync(spaceId);
            bool isPrivate = categoryCode is "PrivateOffice" or "Private";
            // Deposit months for the space kind: private office / shared space 0-3 (default 2), meeting room always 0.
            // WN_Bookings_Insert and the update after it work the amount out from these months (no override).
            int securityDepositMonths = SecurityDepositRules.ResolveMonths(
                SecurityDepositRules.KindOf(categoryCode, spaceTypeName), request.SecurityDepositMonths);
            bool isMeetingRoom = categoryCode.Contains("Meeting", StringComparison.OrdinalIgnoreCase);
            // WN_Bookings_Insert prices a private office per seat (price x capacity). Meeting rooms also multiply
            // by @Capacity, so it is sent for private offices only.
            int? capacity = isPrivate ? (request.Capacity is > 0 ? request.Capacity : spaceCapacity) : null;
            int seats = Math.Max(1, capacity ?? 1);

            decimal? perSeatBasePrice = null;
            if (request.PerSeatBasePrice is > 0 && !isMeetingRoom)
            {
                if (standardPerSeat > 0 && request.PerSeatBasePrice.Value < standardPerSeat)
                    return ApiResponse.Fail($"Base price for {spaceName} is locked and can only be increased. Minimum allowed base price is PKR {standardPerSeat:N0}.");
                if (request.PerSeatBasePrice.Value > standardPerSeat)
                    perSeatBasePrice = request.PerSeatBasePrice.Value;
            }

            if (!isMeetingRoom && discountValue > 0)
            {
                // Q8: the offering type of this id at the space's location, else the same id at any location; no hardcoded cap.
                var offeringTypes = (await _db.GetOfferingTypesAsync()).ToList();
                var offering = OfferingTypeLookup.Find(offeringTypes, request.OfferingTypeId, request.OfferingType, await _db.GetSpaceLocationIdAsync(spaceId));
                decimal? offeringCap = OfferingTypeLookup.CapOf(offering);
                if (offeringCap == null) return ApiResponse.Fail(OfferingTypeLookup.NotSetUpMessage);
                decimal baseCap = offeringCap.Value;
                decimal perSeat = perSeatBasePrice ?? standardPerSeat;
                decimal monthlyRent = isPrivate ? perSeat * seats : perSeat;

                // The cap protects a floor per seat (standard rate minus the cap); a raised base price may be
                // discounted down to that floor and no further.
                decimal cap = baseCap;
                decimal maxFixed = Math.Round(monthlyRent * baseCap / 100m, 2);
                if (perSeatBasePrice.HasValue && standardPerSeat > 0)
                {
                    decimal floorPerSeat = standardPerSeat * (1 - baseCap / 100m);
                    cap = Math.Round((perSeat - floorPerSeat) / perSeat * 100m, 2, MidpointRounding.ToZero);
                    maxFixed = Math.Round((perSeat - floorPerSeat) * (isPrivate ? seats : 1), 2);
                }

                bool isPercentage = discountType is "Percentage" or "Percent";
                if (isPercentage && discountValue > cap)
                    return ApiResponse.Fail($"Discount ({discountValue}%) exceeds the maximum allowed discount of {cap}%.");
                if (!isPercentage && monthlyRent > 0 && discountValue > maxFixed)
                    return ApiResponse.Fail($"Discount (PKR {discountValue:N0}) exceeds the maximum allowed discount of PKR {maxFixed:N0} per month.");
            }

            string? firstName = request.CustomerName;
            string? lastName = null;
            if (!string.IsNullOrWhiteSpace(request.CustomerName))
            {
                var parts = request.CustomerName.Split(' ', 2);
                firstName = parts[0];
                if (parts.Length > 1) lastName = parts[1];
            }

            var shiftType = !string.IsNullOrWhiteSpace(request.ShiftType) ? request.ShiftType : (!string.IsNullOrWhiteSpace(request.OfferingType) ? request.OfferingType : "24_7");

            // WhtRate is the Id of the chosen WN_WHTaxRate row (the dropdown), not a percentage.
            if (request.SendWhtInvoice && !await _db.IsActiveWhtTaxRateIdAsync(request.WhtRate))
                return ApiResponse.Fail("Select a WHT rate from the list.");

            // Offers: the offer running now at the space's location (never anything the client sent); private offices / shared spaces only.
            // The cap above checked the MANUAL discount only (Q10).
            OfferDto? runningOffer = null;
            if (!isMeetingRoom && _offers != null)
                runningOffer = await _offers.GetRunningAsync(await _db.GetSpaceLocationIdAsync(spaceId), _clock.Now);

            var result = await _db.InsertBookingAsync(
                userId, spaceId, pricingId,
                startOn, endOn,
                request.Notes, actorId, customerEmail,
                customerEmail, firstName, lastName, request.Phone,
                null, null, null, "Created by administrator",
                discountType == "Percentage" ? discountValue : 0,
                discountType, discountValue,
                null, request.FloorId, request.BillingPeriodMonths, securityDepositMonths, request.AdvanceRentMonths,
                shiftType, capacity, perSeatBasePrice, request.SendWhtInvoice, request.SendWhtInvoice ? request.WhtRate : null,
                runningOffer, Math.Max(1, spaceCapacity),
                customerCode: Str(bookingCustomer!, "Code"));   // the customer picked, not a guess from the login / email

            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                return ApiResponse.Fail(err.ToString() ?? "An error occurred");

            if (result.TryGetValue("BookingId", out var newIdObj) && int.TryParse(newIdObj?.ToString(), out var newBookingId) && newBookingId > 0)
            {
                // Its rent schedule: the table the Rent Schedule page projects from these terms, stored now (as an admin saving that page
                // unchanged), so the booking bills from its schedule like a quotation's booking and can be on a combined invoice. Before this,
                // a booking made here had no stored schedule and was always billed on its own. The booking stands if this fails.
                if (_schedules != null)
                {
                    try { result["rentScheduleRows"] = await _schedules.EnsureStoredAsync(newBookingId); }
                    catch (Exception)
                    {
                        result["rentScheduleWarning"] = "The booking was made, but its rent schedule could not be stored. Open the booking's Rent Schedule and save it.";
                    }
                }
                // Will its monthly invoice be combined with the customer's other bookings (CMB 3.1), as signing an agreement answers.
                if (_combined != null)
                {
                    try { WorkNest.Application.Services.CombinedInvoices.CombinedInvoiceForecaster.PutInto(result, await _combined.ForecastAsync(newBookingId)); }
                    catch (Exception) { /* only an answer: the booking was made */ }
                }
            }

            return ApiResponse.Ok(result, "Admin booking created.");
        }

        public const string CreateCustomerFirstMessage =
            "Create the customer first (Create Customer), then pick them for the booking.";

        private static string? Str(IDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var v) && v is not null && v is not DBNull && !string.IsNullOrWhiteSpace(v.ToString())
                ? v.ToString()!.Trim() : null;

        private static int? IntOf(IDictionary<string, object?>? row, string key) =>
            row is not null && row.TryGetValue(key, out var v) && v is not null && v is not DBNull
            && int.TryParse(v.ToString(), out var i) && i > 0 ? i : null;

        /// <summary>
        /// The customer a staff booking is for, and their login (the booking's UserId). In order:
        /// the customer picked in the form (CustomerIdGuid; older forms sent the customer's GUID as UserIdGuid), else the login
        /// given (UserId / UserIdGuid), else the login or customer with CustomerEmail. A customer without a login gets one
        /// (their own email), as when the customer is created. Refused: no such customer, no customer record with a customer
        /// code (the booking would miss the customer's ledger and invoices), an inactive customer. A login is never created for
        /// an email that no customer has.
        /// </summary>
        public async Task<(int UserId, IDictionary<string, object?>? Customer, string? Error)> ResolveAdminBookingCustomerAsync(AdminBookingRequest request)
        {
            IDictionary<string, object?>? customer = null;
            int userId = request.UserId ?? 0;

            if (!string.IsNullOrWhiteSpace(request.CustomerIdGuid))
                customer = await _db.GetCustomerByGuidAsync(request.CustomerIdGuid.Trim());

            if (customer is null && userId == 0 && !string.IsNullOrWhiteSpace(request.UserIdGuid))
            {
                var key = request.UserIdGuid.Trim();
                if (int.TryParse(key, out var uIdInt) && uIdInt > 0)
                    userId = uIdInt;
                else if (Guid.TryParse(key, out var guid))
                {
                    userId = IntOf(await _db.GetUserByPublicIdAsync(guid), "Id") ?? 0;
                    if (userId == 0) customer = await _db.GetCustomerByGuidAsync(key);
                }
            }

            var email = request.CustomerEmail?.Trim();
            if (customer is null && userId == 0 && !string.IsNullOrWhiteSpace(email))
            {
                userId = IntOf(await _db.GetUserByEmailAsync(email), "Id") ?? 0;
                if (userId == 0)
                {
                    customer = await _db.GetCustomerByEmailAsync(email);
                    if (customer is null)
                        return (0, null, $"No customer has the email {email}. {CreateCustomerFirstMessage}");
                }
            }

            if (customer is not null)
            {
                // The customer's own login: linked, else the login with their email, else a new one for their email.
                userId = IntOf(customer, "UserId") ?? 0;
                var customerEmail = Str(customer, "Email");
                if (userId == 0 && customerEmail is not null)
                    userId = IntOf(await _db.GetUserByEmailAsync(customerEmail), "Id") ?? 0;
                if (userId == 0 && customerEmail is not null)
                {
                    var name = string.Join(' ', new[] { Str(customer, "FirstName"), Str(customer, "LastName") }.Where(x => x is not null));
                    var (id, _) = await _db.SyncUserAsync(customerEmail, string.IsNullOrWhiteSpace(name) ? null : name, Str(customer, "PhoneNumber"));
                    userId = id ?? 0;
                }
                if (userId == 0)
                    return (0, null, $"{(Str(customer, "Code") is { } code ? $"Customer {code}" : "This customer")} has no email, so their login cannot be found. Add their email on the Customers page first.");
            }
            else if (userId == 0)
                return (0, null, "Pick the customer for the booking.");
            else
            {
                // A login was given: its customer record (by login, else by the login's email), as WN_Bookings_Insert looks it up.
                customer = await _db.GetCustomerByUserIdAsync(userId);
                if (customer is null)
                {
                    var userEmail = Str(await _db.GetUserByIdAsync(userId) ?? new Dictionary<string, object?>(), "Email");
                    if (userEmail is not null) customer = await _db.GetCustomerByEmailAsync(userEmail);
                }
            }

            if (customer is null || Str(customer, "Code") is null)
                return (0, null, $"This person has no customer record with a customer code, so the booking would not reach the customer's ledger and invoices. {CreateCustomerFirstMessage}");

            if (customer.TryGetValue("IsActive", out var active) && active is bool isActive && !isActive)
                return (0, null, $"Customer {Str(customer, "Code")} is inactive. Activate the customer on the Customers page first.");

            return (userId, customer, null);
        }

        /// <summary>Standard per-seat monthly price (the space's WN_SpaceConfig price, as WN_Bookings_Insert charges it; other categories: s.Price), capacity, category and type name of a space.</summary>
        private async Task<(decimal StandardPerSeat, int Capacity, string CategoryCode, string Name, string SpaceTypeName)> GetSpacePricingAsync(int spaceId)
        {
            var (rows, _) = await _db.GetSpacesAsync(1, 10000, null);
            var row = rows.FirstOrDefault(r => r.TryGetValue("Id", out var id) && id is not null && Convert.ToInt32(id) == spaceId);
            if (row is null) return (0m, 1, "", "this space", "");
            decimal price = row.TryGetValue("Price", out var p) && p is not null ? Convert.ToDecimal(p) : 0m;
            int cap = row.TryGetValue("Capacity", out var c) && c is not null ? Convert.ToInt32(c) : 1;
            string category = row.TryGetValue("CategoryCode", out var cc) ? cc?.ToString() ?? "" : "";
            // PRC_02: meeting room, private office and shared space are priced by WN_SpaceConfig (location + space type), no
            // fallback to the space's own price; a missing / 0 price stays 0 (WN_Bookings_Insert then refuses the booking).
            if (SpaceConfigPricing.PeriodOf(category) is not null)
            {
                var cfg = await _db.GetSpaceConfigPriceAsync(spaceId);
                price = cfg is null ? 0m : SpaceConfigPricing.SeatPrice(category,
                    SpaceConfigPricing.Money(cfg, "PricePerHour"), SpaceConfigPricing.Money(cfg, "PricePerMonth"));
            }
            string name = row.TryGetValue("Name", out var n) ? n?.ToString() ?? "this space" : "this space";
            string typeName = row.TryGetValue("SpaceTypeName", out var tn) ? tn?.ToString() ?? "" : "";
            return (price, Math.Max(1, cap), category, name, typeName);
        }

        public async Task<ApiResponse> CreateSmartBookingAsync(SmartBookingRequest request, string userEmail)
        {
            var cnicError = Cnic.Validate(request.CnicOrPassport);
            if (cnicError != null) return ApiResponse.Fail(cnicError);
            var phoneError = Phone.Validate(request.PhoneNumber);
            if (phoneError != null) return ApiResponse.Fail(phoneError);

            var userRow = await _db.GetUserByEmailAsync(userEmail);
            if (userRow is null) return ApiResponse.Fail("User not found");
            var userId = userRow.TryGetValue("Id", out var uid) ? Convert.ToInt32(uid) : (int?)null;
            if (userId is null) return ApiResponse.Fail("User ID not resolved");

            var customerRow = await _db.GetCustomerByUserIdAsync(userId.Value);
            if (customerRow is null)
            {
                if (string.IsNullOrWhiteSpace(request.FirstName))
                {
                    return new ApiResponse
                    {
                        IsSuccessful = false,
                        Message = "CustomerProfileRequired",
                        Errors = new List<string> { "Please complete your customer profile details to book a space." }
                    };
                }
            }

            var smartShiftType = !string.IsNullOrWhiteSpace(request.ShiftType) ? request.ShiftType : (!string.IsNullOrWhiteSpace(request.OfferingType) ? request.OfferingType : "24_7");

            var result = await _db.InsertSmartBookingAsync(
                userEmail, request.CategoryCode,
                request.StartDateTime, request.EndDateTime,
                request.Capacity, request.Notes, userId,
                request.FirstName != null ? userEmail : null,
                request.FirstName, request.LastName, request.PhoneNumber,
                request.CnicOrPassport, request.Address, request.CityId,
                "Created during self-booking",
                smartShiftType,
                request.LocationId is > 0 ? request.LocationId : null);

            if (result.TryGetValue("ErrorMessage", out var err) && err is not null && !string.IsNullOrWhiteSpace(err.ToString()))
                return ApiResponse.Fail(err.ToString() ?? "An error occurred");

            // Sent again within 2 minutes (e.g. the app timed out and the customer retried): the booking made a moment
            // ago comes back instead of a second one (WN_Bookings_InsertSmart, QA_03).
            if (SmartBookingRules.IsDuplicate(result))
                return ApiResponse.Ok(result, SmartBookingRules.DuplicateMessage);

            return ApiResponse.Ok(result, "Smart booking created.");
        }

        public async Task<ApiResponse> UpdateBookingAsync(int id, BookingUpdateRequest request, int? actorId)
        {
            // Security Deposit (Months): 0, 1, 2 or 3 only; checked before anything is saved.
            if (!SecurityDepositRules.IsValidMonths(request.SecurityDepositMonths))
                return ApiResponse.Fail(SecurityDepositRules.InvalidMonthsMessage);

            // End must be after start, with the booking's own date for the one not sent. Checked before anything is saved.
            if (request.StartDateTime.HasValue || request.EndDateTime.HasValue)
            {
                DateTime? start = request.StartDateTime, end = request.EndDateTime;
                if (start is null || end is null)
                {
                    var current = await _db.GetBookingSummaryRowDbAsync(id);
                    if (current is null) return ApiResponse.Fail("Booking not found.");
                    start ??= current.TryGetValue("StartOn", out var s) ? s as DateTime? : null;
                    end ??= current.TryGetValue("EndOn", out var e) ? e as DateTime? : null;
                }
                if (start.HasValue && end.HasValue && end.Value <= start.Value)
                    return ApiResponse.Fail(EndNotAfterStartMessage);
            }

            // Deposit and dates are saved together: if the date change is refused (WN_Bookings_Update raises an error, e.g.
            // the space is taken) the deposit is left as it was.
            using var scope = request.SecurityDepositMonths.HasValue && (request.StartDateTime.HasValue || request.EndDateTime.HasValue)
                ? new TransactionScope(TransactionScopeOption.Required,
                    new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled)
                : null;

            // A new month count recomputes the stored deposit (WN_Bookings_UpdateSecurityDeposit, SD_01: shared spaces
            // and meeting rooms stay 0; the same months change nothing; refused once the booking has an invoice, as
            // issued invoices never change). Done first so a refusal leaves the whole booking unchanged.
            IDictionary<string, object?>? deposit = null;
            if (request.SecurityDepositMonths.HasValue)
            {
                deposit = await _db.UpdateBookingSecurityDepositAsync(id, request.SecurityDepositMonths.Value, actorId);
                if (deposit.TryGetValue("ErrorMessage", out var err) && err is not null && err is not DBNull && !string.IsNullOrWhiteSpace(err.ToString()))
                    return ApiResponse.Fail(err.ToString()!);
            }

            await _db.UpdateBookingAsync(id, request.StartDateTime, request.EndDateTime, request.Notes, actorId);
            scope?.Complete();
            return deposit is { Count: > 0 } ? ApiResponse.Ok(deposit, "Booking updated.") : ApiResponse.Ok("Booking updated.");
        }

        public async Task<ApiResponse> UpdateBookingStatusAsync(int id, byte statusId, int? actorId)
        {
            // Only the statuses of dbo.WN_BookingStatuses (looked up, never a list of numbers here): the old 1 / 2 / 4 and
            // any other id are refused, so they can never be written again.
            var statuses = await _db.GetBookingStatusesDbAsync() ?? Array.Empty<(int Id, string Code)>();
            if (!statuses.Any(s => s.Id == statusId))
                return ApiResponse.Fail(statuses.Count == 0
                    ? $"Booking status {statusId} is not a booking status."
                    : $"Booking status {statusId} is not a booking status. Use one of: {string.Join(", ", statuses.Select(s => $"{s.Id} {s.Code}"))}.");
            await _db.UpdateBookingStatusAsync(id, statusId, actorId);
            return ApiResponse.Ok("Booking status updated.");
        }

        public async Task<ApiResponse> CancelBookingAsync(int id, string userEmail, string? cancelReason)
        {
            var userRow = await _db.GetUserByEmailAsync(userEmail);
            var actorId = userRow?.TryGetValue("Id", out var uid) == true ? Convert.ToInt32(uid) : (int?)null;
            await _db.CancelBookingAsync(id, userEmail, cancelReason, actorId);
            return ApiResponse.Ok("Booking cancelled.");
        }

        public async Task<ApiResponse> ReassignBookingAsync(int id, ReassignBookingRequest request, string userEmail)
        {
            if (_rooms != null && await _rooms.IsMultiRoomAsync(id)) return ApiResponse.Fail(MultiRoomBooking.MoveRoomMessage);
            var userRow = await _db.GetUserByEmailAsync(userEmail);
            var actorId = userRow?.TryGetValue("Id", out var uid) == true ? Convert.ToInt32(uid) : (int?)null;
            var newPricingId = await ResolvePricingIdAsync(request.NewSpaceId);
            await _db.ReassignBookingAsync(id, request.NewSpaceId, newPricingId, userEmail, actorId);
            return ApiResponse.Ok("Booking reassigned.");
        }

                public async Task<ApiResponse> GetBookingDetailsAsync(string bookingIdentifier, string? userEmail)
        {
            var (header, lines) = await _db.GetBookingDetailsAsync(bookingIdentifier, userEmail);
            if (header == null)
            {
                return ApiResponse.Fail("Booking details not found");
            }

            var startOn = ParseDateSafely(header["StartOn"]);
            var endOn = ParseDateSafely(header["EndOn"]);
            var contractStart = ParseDateSafely(header.TryGetValue("ContractStartDate", out var csd) ? csd : header["StartOn"]);
            var contractEnd = ParseDateSafely(header.TryGetValue("ContractEndDate", out var ced) ? ced : header["EndOn"]);
            var spaceNum = header.TryGetValue("SpaceNumber", out var sn) && sn != null ? sn.ToString() : (header["SpaceCode"]?.ToString() ?? header["SpaceName"]?.ToString());
            var monthlyRent = header.TryGetValue("MonthlyRent", out var mr) && mr != null ? Convert.ToDecimal(mr) : 0m;
            var billingPeriodMonths = header.TryGetValue("BillingPeriodMonths", out var bpm) && bpm != null ? Convert.ToInt32(bpm) : 1;
            var billingPeriod = header.TryGetValue("BillingPeriod", out var bp) && bp != null ? bp.ToString() : (header.TryGetValue("BillingPeriodLabel", out var bpl) && bpl != null ? bpl.ToString() : $"{billingPeriodMonths} Month(s)");
            var numberOfMonths = header.TryGetValue("NumberOfMonths", out var nom) && nom != null ? Convert.ToInt32(nom) : 1;
            var currentCycleAmount = header.TryGetValue("CurrentCycleAmount", out var cca) && cca != null ? Convert.ToDecimal(cca) : 0m;
            var totalContractAmount = header.TryGetValue("TotalContractAmount", out var tca) && tca != null ? Convert.ToDecimal(tca) : 0m;

            if (currentCycleAmount <= 0m || (totalContractAmount > 0m && currentCycleAmount >= totalContractAmount && billingPeriodMonths < numberOfMonths))
            {
                if (monthlyRent > 0m && billingPeriodMonths > 0)
                {
                    currentCycleAmount = monthlyRent * billingPeriodMonths;
                }
            }

            var balanceLeft = header.TryGetValue("BalanceLeft", out var bl) && bl != null ? Convert.ToDecimal(bl) : 0m;
            var securityDeposit = header.TryGetValue("SecurityDeposit", out var sd) && sd != null ? Convert.ToDecimal(sd) : 0m;
            var totalPaidAmount = header.TryGetValue("TotalPaidAmount", out var tpa) && tpa != null ? Convert.ToDecimal(tpa) : 0m;
            var nextBillDueDate = ParseDateSafely(header.TryGetValue("NextBillDueDate", out var nbdd) ? nbdd : null);
            var nextBillingDate = ParseDateSafely(header.TryGetValue("NextBillingDate", out var nbd) ? nbd : nextBillDueDate);
            int detailsBookingId = header.TryGetValue("BookingId", out var dbi) && dbi != null ? Convert.ToInt32(dbi) : 0;
            var detailsTerms = await TermsOfAsync(detailsBookingId);
            var calcInput = new ChallanCalculationInput
            {
                SpaceTypeName = header["SpaceTypeName"]?.ToString(),
                SpaceCode = header["SpaceCode"]?.ToString(),
                SpaceName = header["SpaceName"]?.ToString(),
                Capacity = header.TryGetValue("SpaceCapacity", out var scVal) && scVal != null ? Convert.ToInt32(scVal) : 1,
                StartOn = contractStart ?? startOn,
                EndOn = contractEnd ?? endOn,
                MonthlyRent = monthlyRent,
                CurrentCycleAmount = currentCycleAmount,
                TotalContractAmount = totalContractAmount,
                BillingPeriodMonths = billingPeriodMonths,
                ContractPeriodMonths = numberOfMonths,
                SecurityDeposit = securityDeposit,
                DiscountPercentage = header.TryGetValue("DiscountPercentage", out var dp) && dp != null ? Convert.ToDecimal(dp) : 0m,
                DiscountAmount = header.TryGetValue("DiscountAmount", out var da) && da != null ? Convert.ToDecimal(da) : 0m,
                AppliedTaxPercentage = detailsTerms.TaxPercent,
                PerSeatSupportRate = header.TryGetValue("PerSeatSupportRate", out var pssr) && pssr != null ? Convert.ToDecimal(pssr) : 2000.00m
            };
            if (calcInput.DiscountPercentage == 0m && calcInput.DiscountAmount == 0m)   // as on the confirmation
                (calcInput.DiscountPercentage, calcInput.DiscountAmount) = (detailsTerms.DiscountPercentage, detailsTerms.DiscountAmount);
            var detailsOffer = (await OfferSnapshotsOfAsync(new[] { detailsBookingId })).TryGetValue(detailsBookingId, out var dOffer) ? dOffer : null;
            if (detailsOffer is { HasOffer: true })
            {
                // The booking's offer snapshot (never WN_Offers): room rent only, and the stored final deposit as it is.
                calcInput.OfferName = detailsOffer.OfferName;
                calcInput.OfferDiscountType = detailsOffer.OfferDiscountType;
                calcInput.OfferDiscountValue = detailsOffer.OfferDiscountValue ?? 0m;
                calcInput.SecurityDepositIsFinal = true;
                if (detailsOffer.FinalSecurityDeposit.HasValue) calcInput.SecurityDeposit = detailsOffer.FinalSecurityDeposit.Value;
            }
            var calcResult = ChallanCalculationService.Calculate(calcInput);

            decimal supportTaxOnCycle = calcResult.TaxAmount;
            decimal totalPayableInitial = calcResult.TotalPayable;
            securityDeposit = calcResult.SecurityDeposit;

            var contractObj = new ContractDetailsDto
            {
                ContractStartDate = contractStart ?? startOn,
                ContractEndDate = contractEnd ?? endOn,
                NumberOfMonths = numberOfMonths,
                MonthlyRent = monthlyRent,
                BillingPeriod = billingPeriod,
                BillingPeriodMonths = billingPeriodMonths,
                CurrentCycleAmount = currentCycleAmount,
                TotalContractAmount = totalContractAmount,
                NextBillingDate = nextBillingDate ?? nextBillDueDate,
                BalanceLeft = balanceLeft,
                SecurityDeposit = securityDeposit,
                SpaceNumber = spaceNum
            };

            var result = new BookingDetailsResponseDto
            {
                BookingId = Convert.ToInt32(header["BookingId"]),
                BookingPublicId = header["BookingPublicId"]?.ToString(),
                CustomerName = header["CustomerName"]?.ToString(),
                CustomerEmail = header["CustomerEmail"]?.ToString(),
                SpaceCode = header["SpaceCode"]?.ToString(),
                SpaceName = header["SpaceName"]?.ToString(),
                SpaceNumber = spaceNum,
                SpaceCapacity = header.TryGetValue("SpaceCapacity", out var sc) && sc != null ? Convert.ToInt32(sc) : 1,
                SpaceTypeName = header["SpaceTypeName"]?.ToString(),
                LocationName = header["LocationName"]?.ToString(),
                LocationAddress = header.TryGetValue("LocationAddress", out var la) && la != null ? la.ToString() : null,
                CityName = header.TryGetValue("CityName", out var cn) && cn != null ? cn.ToString() : null,
                CustomerAddress = header.TryGetValue("CustomerAddress", out var ca) && ca != null ? ca.ToString() : null,
                BranchName = header["BranchName"]?.ToString(),
                CompanyName = header["CompanyName"]?.ToString(),
                BookingStatusCode = header["BookingStatusCode"]?.ToString(),
                BookingStatusLabel = header["BookingStatusLabel"]?.ToString(),
                BookingStatus = header["BookingStatusLabel"]?.ToString() ?? header["BookingStatusCode"]?.ToString(),
                StartOn = startOn,
                EndOn = endOn,
                ContractStartDate = contractStart ?? startOn,
                ContractEndDate = contractEnd ?? endOn,
                NumberOfMonths = numberOfMonths,
                MonthlyRent = monthlyRent,
                BillingPeriod = billingPeriod,
                BillingPeriodLabel = header["BillingPeriodLabel"]?.ToString(),
                BillingPeriodMonths = billingPeriodMonths,
                CurrentCycleAmount = currentCycleAmount,
                // The advance rent on the booking's challan (same calculation as GET booking/{id}/challan: a booking
                // that starts after the 1st also pays the rest of its first month), so the two screens agree.
                FirstCycleRent = calcResult.FirstCycleRent > 0m ? calcResult.FirstCycleRent : currentCycleAmount,
                TotalContractAmount = totalContractAmount,
                NextBillDueDate = nextBillDueDate,
                NextBillingDate = nextBillingDate ?? nextBillDueDate,
                BalanceLeft = balanceLeft,
                SecurityDeposit = securityDeposit,
                TotalAmount = header.TryGetValue("TotalAmount", out var ta) && ta != null ? Convert.ToDecimal(ta) : totalContractAmount,
                TotalPayable = totalPayableInitial,
                TotalPaidAmount = totalPaidAmount,
                BookedOn = ParseDateSafely(header["BookedOn"]),
                Contract = contractObj,
                Details = lines.Cast<object>().ToList()
            };
            if (detailsOffer is { HasOffer: true })
            {
                result.OfferId = detailsOffer.OfferId; result.OfferName = detailsOffer.OfferName; result.OfferDiscountType = detailsOffer.OfferDiscountType;
                result.OfferDiscountValue = detailsOffer.OfferDiscountValue; result.OfferApplyTo = detailsOffer.OfferApplyTo; result.OfferApplyToDeposit = detailsOffer.OfferApplyToDeposit;
                result.OfferDiscountAmount = detailsOffer.OfferDiscountAmount; result.ManualDiscountAmount = detailsOffer.ManualDiscountAmount;
                result.FinalMonthlyRent = detailsOffer.FinalMonthlyRent; result.FinalSecurityDeposit = detailsOffer.FinalSecurityDeposit;
            }

            // Same challan number / validity as GET booking/{guid} and GET booking/my (WN_vw_BookingSummary).
            var summary = await _db.GetBookingSummaryRowDbAsync(result.BookingId);
            if (summary is not null)
            {
                result.ChallanNumber = summary.TryGetValue("ChallanNumber", out var chn) && chn is not null ? chn.ToString() : null;
                result.ChallanValidUntil = ParseDateSafely(summary.TryGetValue("ChallanValidUntil", out var chv) ? chv : null);
                // The stored Security Deposit (Months); 0 when there is no deposit.
                result.SecurityDepositMonths = result.SecurityDeposit > 0 && summary.TryGetValue("SecurityDepositMonths", out var sdm)
                    && sdm is not null && sdm is not DBNull ? Convert.ToInt32(sdm) : 0;
            }
            result.BillingFiguresReliable = BillingFiguresReliable(summary);

            // Door access suspended for an unpaid bill (not shown on rejected / cancelled bookings).
            if (!CustomerBills.IsClosedBooking(result.BookingStatusCode, result.BookingStatusLabel)
                && (await SuspensionsOfAsync(new[] { result.BookingId })).TryGetValue(result.BookingId, out var suspension))
            {
                result.AccessSuspended = true;
                result.AccessSuspendedReason = CustomerBills.SuspensionMessage(suspension.InvoiceNumber, suspension.InvoiceDueOn, result.ChallanNumber);
                result.AccessSuspendedInvoiceId = suspension.InvoiceId;
                result.AccessSuspendedInvoiceNumber = suspension.InvoiceNumber;
            }

            // End booking: the open (scheduled) end date, for the "Ending on" badge; null when none or before BE_01.
            result.ScheduledEndDate = BookingEnds.ScheduledEndDates.Format(
                await BookingEnds.ScheduledEndDates.OfAsync(_ends, new[] { result.BookingId }), result.BookingId);
            if ((await BookingEnds.ScheduledEndDates.KindsAsync(_ends, new[] { result.BookingId })).TryGetValue(result.BookingId, out var kind))
                result.BookingKind = kind;

            // Several-room booking: the rooms and the discount mode (omitted from the JSON for a single-room booking).
            var roomInfo = await RoomsOfAsync(result.BookingId);
            if (roomInfo != null)
            {
                result.DiscountMode = roomInfo.DiscountMode;
                result.DiscountPercent = roomInfo.DiscountPercent;
                result.Rooms = roomInfo.Rooms.ToList();
            }
            // The same first payment as the confirmation and the first invoice (the header above only knows the first room's seats and whole months of tax).
            if (await FirstPeriodOfAsync(result.BookingId) is { } firstPeriod)
            {
                var f = firstPeriod.Figures;
                result.FirstCycleRent = f.Rent;
                result.SecurityDeposit = result.Contract.SecurityDeposit = f.Deposit;
                result.SupportChargeAmount = f.ServiceCharge;
                result.TaxAmount = f.Tax;
                result.TotalPayable = f.GrandTotal;
            }

            // Combined invoices (CMB 3.1), staff only (no e-mail = staff): will the monthly invoice be combined, with whom and from when.
            // Worked out now, so the booking page always shows the current answer; a failure leaves the fields out.
            if (userEmail == null && _combined != null)
            {
                try
                {
                    var forecast = await _combined.ForecastAsync(result.BookingId);
                    if (forecast != null)
                    {
                        if (forecast.WillCombine) { result.CombinedWith = forecast.CombinedWith.ToList(); result.CombinedFrom = forecast.CombinedFrom; }
                        else result.NotCombinedReason = forecast.NotCombinedReason;
                        result.CombinedInvoiceMessage = forecast.Message;
                    }
                }
                catch (Exception) { /* only an answer: the booking page works without it */ }
            }

            return ApiResponse.Ok(result);
        }

        /// <summary>
        /// Next bill due / balance left / total contract are trustworthy only once WN_vw_BookingSummary has the
        /// QA_02 billing rules (it then returns BillingRulesVersion >= 2) and the booking's bills are known
        /// (BillingFiguresKnown: false for a confirmed booking that has no invoice to bill from).
        /// </summary>
        public static bool BillingFiguresReliable(IDictionary<string, object?>? summaryRow)
        {
            if (summaryRow is null) return false;
            if (!summaryRow.TryGetValue("BillingRulesVersion", out var version) || version is null || version is DBNull) return false;
            if (Convert.ToInt32(version) < 2) return false;
            return !summaryRow.TryGetValue("BillingFiguresKnown", out var known) || known is null || known is DBNull || Convert.ToBoolean(known);
        }

        private static DateTime? ParseDateSafely(object? value)
        {
            if (value == null) return null;
            if (value is DateTime dt) return dt;
            if (value is DateOnly dOnly) return dOnly.ToDateTime(TimeOnly.MinValue);
            if (DateTime.TryParse(value.ToString(), out var parsed)) return parsed;
            return null;
        }

        /// <summary>
        /// WN_Challans.IssuedOn defaults to SYSUTCDATETIME() (UTC), while ValidUntil is a Pakistan date: the issue time is
        /// shown in Pakistan time so both dates agree (a challan made after 7 PM was showing the day before). A value with
        /// no time of day is a date set on purpose (e.g. the signed agreement's date) and is kept.
        /// </summary>
        private DateTime? ChallanIssuedOnPakistan(DateTime? issuedOn) =>
            issuedOn is DateTime d && d.TimeOfDay != TimeSpan.Zero ? _clock.FromUtc(d) : issuedOn;

        public async Task<ApiResponse> GetChallanAsync(int bookingId)
        {
            var (header, lines) = await _db.GetChallanWithDetailsAsync(bookingId);
            if (header == null)
                return ApiResponse.Fail("Challan not found");

            return ApiResponse.Ok(await BuildChallanAsync(header, lines));
        }

        /// <summary>The challan (and its totalPayable) from a WN_Challans_GetFullByBooking header + lines.</summary>
        private async Task<ChallanResponseDto> BuildChallanAsync(IDictionary<string, object?> header, IEnumerable<IDictionary<string, object?>> lines, IReadOnlyDictionary<int, OfferSnapshot>? offerSnapshots = null, IReadOnlyDictionary<int, BookingRoomsInfo>? roomsOf = null, IReadOnlyDictionary<int, BookingBillingTerms>? termsOf = null)
        {
            var startOn = ParseDateSafely(header["StartOn"]);
            var endOn = ParseDateSafely(header["EndOn"]);
            var contractStart = ParseDateSafely(header.TryGetValue("ContractStartDate", out var csd) ? csd : header["StartOn"]);
            var contractEnd = ParseDateSafely(header.TryGetValue("ContractEndDate", out var ced) ? ced : header["EndOn"]);
            var spaceNum = header.TryGetValue("SpaceNumber", out var sn) && sn != null ? sn.ToString() : (header["SpaceCode"]?.ToString() ?? header["SpaceName"]?.ToString());
            var roomPrice = header.TryGetValue("RoomPrice", out var rp) && rp != null ? Convert.ToDecimal(rp) : 0m; var seatPrice = header.TryGetValue("SeatPrice", out var sp) && sp != null ? Convert.ToDecimal(sp) : 0m; var monthlyRent = header.TryGetValue("MonthlyRent", out var mr) && mr != null ? Convert.ToDecimal(mr) : (roomPrice > 0 ? roomPrice : seatPrice);
            var billingPeriodMonths = header.TryGetValue("BillingPeriodMonths", out var bpm) && bpm != null ? Convert.ToInt32(bpm) : 1;
            var numberOfMonths = header.TryGetValue("NumberOfMonths", out var nom) && nom != null ? Convert.ToInt32(nom) : 1;
            var currentCycleAmount = header.TryGetValue("CurrentCycleAmount", out var cca) && cca != null ? Convert.ToDecimal(cca) : 0m;
            var totalContractAmount = header.TryGetValue("TotalContractAmount", out var tca) && tca != null ? Convert.ToDecimal(tca) : 0m;
            var balanceLeft = header.TryGetValue("BalanceLeft", out var bl) && bl != null ? Convert.ToDecimal(bl) : 0m;
            var securityDeposit = header.TryGetValue("SecurityDeposit", out var sd) && sd != null ? Convert.ToDecimal(sd) : 0m;
            var totalPaidAmount = header.TryGetValue("TotalPaidAmount", out var tpa) && tpa != null ? Convert.ToDecimal(tpa) : 0m;
            var nextBillDueDate = ParseDateSafely(header.TryGetValue("NextBillDueDate", out var nbdd) ? nbdd : header["ValidUntil"]);
            var nextBillingDate = ParseDateSafely(header.TryGetValue("NextBillingDate", out var nbd) ? nbd : nextBillDueDate);
            var billingPeriod = header.TryGetValue("BillingPeriod", out var bp) && bp != null ? bp.ToString() : (header["BillingPeriodLabel"]?.ToString() ?? header["BillingPeriodCode"]?.ToString());

            // WithholdingTaxRate may hold a WN_WHTaxRate Id (new) or a percentage (old): the challan shows the percentage.
            var wtrRaw = header.TryGetValue("WHTaxId", out var wtrTaxId) && wtrTaxId is not null && wtrTaxId is not DBNull ? wtrTaxId
                       : header.TryGetValue("WHTRate_ID", out var wtrNew) && wtrNew is not null && wtrNew is not DBNull ? wtrNew
                       : header.TryGetValue("WithholdingTaxRate", out var wtrOld) ? wtrOld : null;   // WHTaxId / WHTRate_ID / old column name
            decimal? challanWhtRaw = wtrRaw is not null && wtrRaw is not DBNull ? Convert.ToDecimal(wtrRaw) : null;
            decimal challanWhtPercent = challanWhtRaw is > 0 ? await _db.ResolveWhtRatePercentAsync(challanWhtRaw) : 15.00m;

            var dto = new ChallanResponseDto
            {
                ChallanId = Convert.ToInt32(header["ChallanId"]),
                ChallanPublicId = header["ChallanPublicId"]?.ToString(),
                ChallanNumber = header["ChallanNumber"]?.ToString() ?? "",
                IssuedOn = ChallanIssuedOnPakistan(ParseDateSafely(header["IssuedOn"])),
                ValidUntil = ParseDateSafely(header["ValidUntil"]),
                ChallanStatusId = Convert.ToInt32(header["ChallanStatusId"]),
                ChallanNotes = header["ChallanNotes"]?.ToString(),

                BookingId = Convert.ToInt32(header["BookingId"]),
                BookingPublicId = header["BookingPublicId"]?.ToString(),
                StartOn = startOn,
                EndOn = endOn,
                ContractStartDate = contractStart ?? startOn,
                ContractEndDate = contractEnd ?? endOn,
                BookingStatusCode = header["BookingStatusCode"]?.ToString(),
                BookingStatusLabel = header["BookingStatusLabel"]?.ToString(),
                BookedOn = ParseDateSafely(header["BookedOn"]),

                CustomerName = header["CustomerName"]?.ToString(),
                CustomerCompany = header.TryGetValue("CustomerCompany", out var ccVal) && ccVal != null && ccVal is not DBNull ? ccVal.ToString() : null,
                CustomerEmail = header["CustomerEmail"]?.ToString(),

                SpaceCode = header["SpaceCode"]?.ToString(),
                SpaceNumber = spaceNum,
                SpaceName = header["SpaceName"]?.ToString(),
                SpaceCapacity = Convert.ToInt32(header["SpaceCapacity"]),
                SpaceTypeName = header["SpaceTypeName"]?.ToString(),

                LocationName = header["LocationName"]?.ToString(),
                LocationAddress = header.TryGetValue("LocationAddress", out var la2) && la2 != null ? la2.ToString() : null,
                CityName = header.TryGetValue("CityName", out var cn2) && cn2 != null ? cn2.ToString() : null,
                CustomerAddress = header.TryGetValue("CustomerAddress", out var ca2) && ca2 != null ? ca2.ToString() : null,
                BranchName = header["BranchName"]?.ToString(),
                CompanyName = header["CompanyName"]?.ToString(),

                BillingPeriodCode = header["BillingPeriodCode"]?.ToString(),
                BillingPeriodLabel = header["BillingPeriodLabel"]?.ToString(),
                BillingPeriod = billingPeriod,
                BillingPeriodMonths = billingPeriodMonths,
                NumberOfMonths = numberOfMonths,
                SeatPrice = Convert.ToDecimal(header["SeatPrice"]),
                RoomPrice = Convert.ToDecimal(header["RoomPrice"]),
                MonthlyRent = monthlyRent,
                CurrentCycleAmount = currentCycleAmount,
                SecurityDeposit = securityDeposit,
                DiscountPercentage = header.TryGetValue("DiscountPercentage", out var dp) && dp is not null ? Convert.ToDecimal(dp) : 0,
                DiscountAmount = header.TryGetValue("DiscountAmount", out var da) && da is not null ? Convert.ToDecimal(da) : 0,
                SubtotalAmount = header.TryGetValue("SubtotalAmount", out var sa) && sa is not null ? Convert.ToDecimal(sa) : 0,
                WithholdingTaxRate = challanWhtPercent,
                TotalContractAmount = totalContractAmount,
                TotalPaidAmount = totalPaidAmount,
                BalanceLeft = balanceLeft,
                NextBillDueDate = nextBillDueDate,
                NextBillingDate = nextBillingDate ?? nextBillDueDate
            };

            decimal lineSum = 0;
            foreach (var line in lines)
            {
                var lineTotal = Convert.ToDecimal(line["LineTotal"]);
                lineSum += lineTotal;

                dto.Details.Add(new ChallanLineDto
                {
                    LineId = Convert.ToInt32(line["LineId"]),
                    ChargeTypeCode = line["ChargeTypeCode"]?.ToString() ?? "",
                    ChargeTypeLabel = line["ChargeTypeLabel"]?.ToString() ?? "",
                    Description = line["Description"]?.ToString(),
                    Quantity = Convert.ToDecimal(line["Quantity"]),
                    UnitPrice = Convert.ToDecimal(line["UnitPrice"]),
                    DiscountAmount = Convert.ToDecimal(line["DiscountAmount"]),
                    TaxRate = Convert.ToDecimal(line["TaxRate"]),
                    TaxAmount = Convert.ToDecimal(line["TaxAmount"]),
                    LineTotal = lineTotal,
                    AccountId = line["AccountId"] != null ? Convert.ToInt32(line["AccountId"]) : (int?)null,
                    AccountName = line["AccountName"]?.ToString()
                });
            }

            dto.DiscountAmount = Math.Abs(dto.DiscountAmount);
            // The booking's offer (snapshot): the challan shows the same discount as the booking's first invoice. Lists pass all snapshots in one read.
            OfferSnapshot? challanOffer = null;
            if (offerSnapshots != null) offerSnapshots.TryGetValue(dto.BookingId, out challanOffer);
            else if (_offers != null && dto.BookingId > 0 && (await OfferSnapshotsOfAsync(new[] { dto.BookingId })).TryGetValue(dto.BookingId, out var singleOffer)) challanOffer = singleOffer;
            // Several rooms: every room's name and seats, then the first invoice's own lines and amounts. Lists pass all the rooms in one read.
            var roomInfo = roomsOf != null ? roomsOf.GetValueOrDefault(dto.BookingId) : await RoomsOfAsync(dto.BookingId);
            var firstPeriod = await FirstPeriodOfAsync(dto.BookingId);
            if (roomInfo != null) MultiRoomChallan.PutRooms(dto, roomInfo);
            var terms = await TermsOfAsync(dto.BookingId, termsOf);
            dto.AppliedTaxPercentage = firstPeriod?.Booking.TaxPercent ?? terms.TaxPercent;   // the booking's own rate (may be 0), as the invoice uses
            if (roomInfo == null && dto.DiscountPercentage == 0m && dto.DiscountAmount == 0m)   // the challan procedure does not return the discount
                (dto.DiscountPercentage, dto.DiscountAmount) = (terms.DiscountPercentage, terms.DiscountAmount);
            WorkNest.Application.Services.ChallanCalculationService.ApplyToChallan(dto, challanOffer);
            if (firstPeriod != null) MultiRoomChallan.PutFigures(dto, firstPeriod);

            if (dto.IsMeetingRoom)
            {
                dto.BalanceLeft = 0;
                dto.NextBillDueDate = null;
                dto.NextBillingDate = null;
                dto.Contract = null;
                dto.TimeSlot = dto.StartOn.HasValue && dto.EndOn.HasValue
                    ? $"{dto.StartOn.Value:hh:mm tt} - {dto.EndOn.Value:hh:mm tt}"
                    : null;
            }
            else
            {
                dto.Contract = new ContractDetailsDto
                {
                    ContractStartDate = dto.ContractStartDate ?? dto.StartOn,
                    ContractEndDate = dto.ContractEndDate ?? dto.EndOn,
                    NumberOfMonths = dto.NumberOfMonths,
                    MonthlyRent = dto.MonthlyRent,
                    BillingPeriod = dto.BillingPeriod ?? dto.BillingPeriodLabel ?? dto.BillingPeriodCode,
                    BillingPeriodMonths = dto.BillingPeriodMonths,
                    CurrentCycleAmount = dto.CurrentCycleAmount,
                    TotalContractAmount = dto.TotalContractAmount,
                    NextBillingDate = dto.NextBillingDate ?? dto.NextBillDueDate,
                    NextBillDueDate = dto.NextBillDueDate,
                    BalanceLeft = dto.BalanceLeft,
                    SecurityDeposit = dto.SecurityDeposit,
                    SpaceNumber = dto.SpaceNumber
                };
            }
            return dto;
        }

        public async Task<ApiResponse> SendChallanEmailAsync(int bookingId, byte[]? pdfBytes = null)
        {
            var challanResult = await GetChallanAsync(bookingId);
            if (!challanResult.IsSuccessful) return challanResult;

            var dto = (ChallanResponseDto)challanResult.Data!;

            if (string.IsNullOrWhiteSpace(dto.CustomerEmail))
                return ApiResponse.Fail("Customer email not found on challan.");

            var pdf = pdfBytes != null && pdfBytes.Length > 0
                ? pdfBytes
                : _pdf.GenerateBookingConfirmationPdf(dto);

            try
            {
                await _email.SendChallanEmailAsync(
                    dto.CustomerEmail,
                    dto.CustomerName ?? "Customer",
                    dto.ChallanNumber,
                    dto.SpaceName ?? dto.SpaceCode ?? "",
                    dto.BillingPeriodLabel ?? dto.BillingPeriodCode ?? "",
                    dto.TotalPayable,
                    dto.StartOn,
                    dto.EndOn,
                    dto.TotalContractAmount,
                    dto.NextBillDueDate,
                    dto.BalanceLeft,
                    dto.CurrentCycleAmount,
                    dto.SecurityDeposit,
                    dto.TaxAmount,
                    dto.DiscountAmount,
                    pdf);
            }
            catch (Exception ex)
            {
                return ApiResponse.Fail($"The challan could not be emailed: {ClientError.Message(ex)}");
            }

            return ApiResponse.Ok("Challan email sent successfully.");
        }

        public async Task<byte[]> GenerateAdvanceInvoicePdfAsync(int bookingId, int advanceMonths, int? secDepositMonths, decimal monthlyRate, decimal discountAmount)
        {
            var challanResult = await GetChallanAsync(bookingId);
            var dto = challanResult.IsSuccessful ? (ChallanResponseDto)challanResult.Data! : null;

            var start = dto?.StartOn ?? _clock.Today;
            var months = new List<AdvanceInvoiceMonthDto>();
            decimal advTotal = 0m;

            if (start.Day > 1 && monthlyRate > 0)
            {
                int startDay = start.Day;
                // 30-day calendar, same as the invoice: from the day after the start day (signed on the 9th = 21/30).
                int daysInMonth = InvoiceCalculationEngine.ProrationDaysPerMonth;
                int remainingDays = daysInMonth - Math.Min(startDay, daysInMonth);
                decimal proratedMonth1 = Math.Round(((decimal)remainingDays / daysInMonth) * monthlyRate, 2);

                months.Add(new AdvanceInvoiceMonthDto
                {
                    MonthName = $"{start:MMMM yyyy} (Prorated: {remainingDays}/{daysInMonth} days)",
                    Amount    = proratedMonth1
                });

                if (startDay < 15)
                {
                    // Current month counts as first billing month: 1 prorated + (advanceMonths - 1) full months
                    int fullMonths = Math.Max(0, advanceMonths - 1);
                    for (int i = 1; i <= fullMonths; i++)
                    {
                        var d = new DateTime(start.Year, start.Month, 1).AddMonths(i);
                        months.Add(new AdvanceInvoiceMonthDto
                        {
                            MonthName = d.ToString("MMMM yyyy"),
                            Amount    = monthlyRate
                        });
                    }
                    advTotal = proratedMonth1 + (fullMonths * monthlyRate);
                }
                else
                {
                    // Current month is separate prorated period: 1 prorated + advanceMonths full months
                    for (int i = 1; i <= advanceMonths; i++)
                    {
                        var d = new DateTime(start.Year, start.Month, 1).AddMonths(i);
                        months.Add(new AdvanceInvoiceMonthDto
                        {
                            MonthName = d.ToString("MMMM yyyy"),
                            Amount    = monthlyRate
                        });
                    }
                    advTotal = proratedMonth1 + (advanceMonths * monthlyRate);
                }
            }
            else
            {
                for (int i = 0; i < advanceMonths; i++)
                {
                    var d = start.AddMonths(i);
                    months.Add(new AdvanceInvoiceMonthDto
                    {
                        MonthName = d.ToString("MMMM yyyy"),
                        Amount    = monthlyRate
                    });
                }
                advTotal = monthlyRate * advanceMonths;
            }

            // Security deposit (never prorated, SecurityDepositRules): the booking's stored months and stored deposit;
            // months asked for explicitly (0-3) are worked out with the rent's discount. No default months.
            var depositKind = SecurityDepositRules.KindOf(dto?.SpaceType, dto?.SpaceTypeName);
            int storedMonths = 0;
            var summaryRow = await _db.GetBookingSummaryRowDbAsync(bookingId);
            if (summaryRow is not null && summaryRow.TryGetValue("SecurityDepositMonths", out var sdmVal) && sdmVal is not null && sdmVal is not DBNull)
                storedMonths = Convert.ToInt32(sdmVal);
            decimal storedDeposit = dto?.SecurityDeposit ?? 0m;
            decimal depositDiscountPct = (dto?.DiscountPercentage > 0)
                ? dto.DiscountPercentage
                : ((monthlyRate > 0 && discountAmount > 0 && advanceMonths > 0)
                    ? Math.Min(100m, (discountAmount / (monthlyRate * advanceMonths)) * 100m)
                    : 0m);
            int secMonthsShown;
            decimal secTotal;
            if (secDepositMonths is null || secDepositMonths.Value == storedMonths)
            {
                secTotal = storedDeposit > 0 ? storedDeposit : 0m;
                secMonthsShown = secTotal > 0 ? storedMonths : 0;
            }
            else
            {
                secMonthsShown = depositKind != DepositSpaceKind.MeetingRoom
                    ? Math.Clamp(secDepositMonths.Value, SecurityDepositRules.MinMonths, SecurityDepositRules.MaxMonths)
                    : 0;
                secTotal = SecurityDepositRules.AmountForPercent(secMonthsShown, monthlyRate, depositDiscountPct);
                if (secTotal <= 0) secMonthsShown = 0;
            }

            // Task 2: Support charge and PST
            int capacity = dto?.SpaceCapacity > 0 ? dto.SpaceCapacity : 1;
            decimal perSeatSupportRate = 2000.00m;
            decimal taxPercentage = dto?.AppliedTaxPercentage >= 0 ? dto.AppliedTaxPercentage : 16.00m;
            decimal supportChargeTotal = Math.Round(perSeatSupportRate * capacity * advanceMonths, 2);
            decimal taxTotal = Math.Round(supportChargeTotal * (taxPercentage / 100.0m), 2);

            decimal totalPay = Math.Max(0, advTotal + secTotal + taxTotal - discountAmount);

            var invDto = new AdvanceInvoicePdfDto
            {
                InvoiceNumber         = $"ADV-{bookingId}-{_clock.Today:yyyyMMdd}",
                CustomerName          = dto?.CustomerName ?? "Customer",
                CustomerEmail         = dto?.CustomerEmail ?? "",
                SpaceName             = dto?.SpaceName ?? dto?.SpaceCode ?? "",
                SpaceTypeName         = dto?.SpaceTypeName ?? "",
                LocationName          = dto?.LocationName ?? "",
                StartOn               = dto?.StartOn ?? _clock.Today,
                EndOn                 = dto?.EndOn ?? _clock.Today,
                DueOn                 = _clock.Today.AddDays(7), // invoice date + 7 days, like every invoice
                AdvanceRentMonths     = advanceMonths,
                SecurityDepositMonths = secMonthsShown,
                AdvanceRentTotal      = advTotal,
                SecurityDepositTotal  = secTotal,
                SupportChargeTotal    = supportChargeTotal,
                AppliedTaxPercentage  = taxPercentage,
                TaxTotal              = taxTotal,
                DiscountAmount        = discountAmount,
                TotalPayable          = totalPay,
                WithholdingTaxRate    = dto?.WithholdingTaxRate ?? 15.00m,
                MonthsBreakdown       = months,
                IssuedOn              = _clock.Today
            };

            return _pdf.GenerateAdvanceInvoicePdf(invDto);
        }

        public async Task<ApiResponse> SendBookingConfirmationEmailAsync(int bookingId)
        {
            var challanResult = await GetChallanAsync(bookingId);
            if (!challanResult.IsSuccessful) return challanResult;

            var dto = (ChallanResponseDto)challanResult.Data!;

            if (string.IsNullOrWhiteSpace(dto.CustomerEmail))
                return ApiResponse.Fail("Customer email not found on booking.");

            var pdf = _pdf.GenerateBookingConfirmationPdf(dto);

            await _email.SendBookingConfirmationAsync(
                dto.CustomerEmail,
                dto.CustomerName ?? "Customer",
                dto.ChallanNumber,
                dto.SpaceName ?? dto.SpaceCode ?? "",
                dto.StartOn,
                dto.EndOn,
                dto.BillingPeriodLabel ?? dto.BillingPeriod ?? "",
                dto.TotalPayable,
                dto.CurrentCycleAmount,
                dto.SecurityDeposit,
                dto.TaxAmount,
                dto.DiscountAmount,
                dto.TotalContractAmount,
                dto.NextBillDueDate,
                dto.BalanceLeft,
                pdf);

            return ApiResponse.Ok("Booking confirmation email sent successfully.");
        }

        // --- Helpers ---

        private async Task<int> ResolvePricingIdAsync(int spaceId)
        {
            var pricing = await _db.GetActivePricingForSpaceAsync(spaceId);
            return pricing?.TryGetValue("PricingId", out var pid) == true && pid is not null
                ? Convert.ToInt32(pid) : 0;
        }

        public async Task<ApiResponse> GetBookingFinancialBreakdownAsync(int bookingId)
        {
            var challanRes = await GetChallanAsync(bookingId);
            if (!challanRes.IsSuccessful || challanRes.Data is not ChallanResponseDto dto)
                return ApiResponse.Fail("Booking/Challan not found");

            double durationHours = dto.StartOn.HasValue && dto.EndOn.HasValue ? (dto.EndOn.Value - dto.StartOn.Value).TotalHours : 0;
            decimal quantity = dto.IsMeetingRoom ? (decimal)(durationHours >= 24 ? Math.Ceiling(durationHours / 24.0) : Math.Ceiling(durationHours)) : dto.BillingPeriodMonths;
            if (quantity <= 0) quantity = 1;
            decimal unitPrice = dto.SubtotalAmount > 0 && quantity > 0 ? Math.Round(dto.SubtotalAmount / quantity, 2) : dto.SubtotalAmount;
            decimal supportAmt = dto.SupportChargeAmount > 0 ? dto.SupportChargeAmount : (dto.IsMeetingRoom ? Math.Round(dto.SubtotalAmount * 0.10m, 2) : Math.Round(2000.00m * (dto.SpaceCapacity > 0 ? dto.SpaceCapacity : 1) * dto.BillingPeriodMonths, 2));

            var breakdown = new
            {
                bookingGuid = dto.BookingPublicId ?? dto.ChallanPublicId,
                challanNumber = dto.ChallanNumber,
                startDateTime = dto.StartOn,
                endDateTime = dto.EndOn,
                calculatedDuration = dto.IsMeetingRoom ? (durationHours >= 24 ? $"{quantity} Days" : $"{durationHours} Hours") : $"{dto.BillingPeriodMonths} Months",
                quantity = quantity,
                unitPrice = unitPrice,
                baseAmount = dto.SubtotalAmount,
                supportServiceAmount = supportAmt,
                taxableAmount = supportAmt,
                pstRate = dto.AppliedTaxPercentage >= 0 ? dto.AppliedTaxPercentage : 16.00m,
                pstAmount = dto.TaxAmount,
                totalAmount = dto.TotalPayable
            };

            return ApiResponse.Ok(breakdown);
        }

        private static DateTime ParseFlexibleDate(string? dateStr)
        {
            if (string.IsNullOrWhiteSpace(dateStr)) return default;
            if (DateTime.TryParse(dateStr, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;
            if (DateTime.TryParse(dateStr, out var dtLocal))
                return dtLocal;
            return default;
        }
    }

}