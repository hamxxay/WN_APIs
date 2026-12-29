using WorkNest.Application.Helpers;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.BookingEnds
{
    /// <summary>
    /// End one room of a multi-room booking (spec 2026-12-14, stage 5), a sibling of <see cref="BookingEndService"/> scoped to one
    /// WN_BookingDetails row: stop (one transaction, with the deposit request), clean and re-bill the invoices, then on the end date block the
    /// room's people and end their assignments (at once for today, otherwise <see cref="CompleteDueAsync"/>, run by the daily job).
    /// </summary>
    public sealed class BookingRoomEndService : IBookingRoomEndService
    {
        public const string BookingEndScheduled = "An end is scheduled for this booking. Cancel it first, or let it end every room.";
        public const string DepositApproved = "The room's deposit request is already approved, so this end can't be cancelled.";
        public const string NoSuchEnd = "There is no such room end on this booking.";
        private const string Scheduled = "Scheduled";
        private const string Done = "Done";

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private readonly IBookingRoomEndRepository _roomEnds;
        private readonly IBookingRoomsRepository _rooms;
        private readonly IBookingEndRepository _ends;
        private readonly IHikEnrollmentService _hik;
        private readonly IRecurringInvoicer _invoicer;
        private readonly ISecurityDepositAdjustmentRepository _sda;
        private readonly IBusinessClock _clock;
        private readonly ILogger<BookingRoomEndService> _log;

        public BookingRoomEndService(IBookingRoomEndRepository roomEnds, IBookingRoomsRepository rooms, IBookingEndRepository ends, IHikEnrollmentService hik,
            IRecurringInvoicer invoicer, ISecurityDepositAdjustmentRepository sda, IBusinessClock clock, ILogger<BookingRoomEndService>? log = null)
        {
            _roomEnds = roomEnds; _rooms = rooms; _ends = ends; _hik = hik; _invoicer = invoicer; _sda = sda; _clock = clock;
            _log = log ?? NullLogger<BookingRoomEndService>.Instance;
        }

        private async Task<bool> IsSetUpAsync() => await _roomEnds.IsSetUpAsync() && await _rooms.IsSetUpAsync();

        private async Task RequireSetUpAsync()
        {
            if (!await IsSetUpAsync()) throw new BookingEndException(BookingRoomEndRules.NotSetUp);
        }

        /// <summary>The header and its rooms (empty for a single-room booking).</summary>
        private async Task<BookingRoomEndTarget> TargetAsync(int bookingId)
        {
            var target = await _roomEnds.GetTargetAsync(bookingId) ?? throw new BookingEndException("Booking not found.", notFound: true);
            var info = await _rooms.GetRoomsAsync(bookingId);
            target.Rooms = info?.Rooms.ToList() ?? new List<BookingRoomDto>();
            return target;
        }

        private static IReadOnlyCollection<int> RemovedIds(RoomEndInvoicePlan plan) => plan.Rebill.Select(i => i.Id).ToHashSet();

        // ---- context / preview --------------------------------------------------------------------------------------------------

        public async Task<BookingRoomEndContext> GetContextAsync(int bookingId)
        {
            var empty = new BookingRoomEndContext(Array.Empty<BookingRoomDto>(), 0, Array.Empty<BookingRoomEndRecord>());
            if (!await IsSetUpAsync()) return empty;
            var info = await _rooms.GetRoomsAsync(bookingId);
            if (info == null) return empty;
            var target = await _roomEnds.GetTargetAsync(bookingId);
            if (target == null) return empty;
            return new BookingRoomEndContext(info.Rooms.ToList(), target.SecurityDepositMonths, await _roomEnds.GetEndsAsync(bookingId));
        }

        public async Task<BookingRoomEndPreview> PreviewAsync(int bookingId, int bookingDetailId, DateTime endDate)
        {
            await RequireSetUpAsync();
            var end = endDate.Date;
            var target = await TargetAsync(bookingId);
            string? error = BookingRoomEndRules.Validate(target, bookingDetailId, end, _clock.Today);
            if (error == null && await _ends.GetOpenEndAsync(bookingId) != null) error = BookingEndScheduled;

            var plan = BookingRoomEndRules.PlanInvoices(await _roomEnds.GetInvoicesAsync(bookingId), end);
            var removed = RemovedIds(plan);
            var rows = await _roomEnds.GetRoomRowsAsync(bookingId, bookingDetailId);
            var cut = BookingRoomEndRules.CutRoomSchedule(rows, end, removed);
            var (free, invoices) = await _roomEnds.GetDepositAsync(bookingId);
            var room = target.Rooms.FirstOrDefault(r => r.BookingDetailId == bookingDetailId);
            decimal suggested = BookingRoomEndRules.SuggestDeposit(room?.MonthlyRent ?? 0m, target.SecurityDepositMonths, free);
            var adjustable = invoices.Where(i => !removed.Contains(i.InvoiceId)).ToList();
            int people = await _hik.CountRoomPeopleAsync(bookingDetailId);
            return new BookingRoomEndPreview(error, bookingDetailId, end, plan, cut, suggested, free, adjustable, people);
        }

        // ---- end ----------------------------------------------------------------------------------------------------------------

        public async Task<BookingRoomEndResult> EndAsync(int bookingId, int bookingDetailId, BookingRoomEndRequest request, int? userId, string? email)
        {
            // 1. Refusals, before anything is written.
            await RequireSetUpAsync();
            if (request.EndDate is not DateTime endDate) throw new BookingEndException("Choose an end date.");
            var end = endDate.Date;
            var today = _clock.Today.Date;
            var target = await TargetAsync(bookingId);
            var error = BookingRoomEndRules.Validate(target, bookingDetailId, end, today);
            if (error != null) throw new BookingEndException(error);
            if (await _ends.GetOpenEndAsync(bookingId) != null) throw new BookingEndException(BookingEndScheduled);

            // 2. Invoices and the deposit choice.
            var plan = BookingRoomEndRules.PlanInvoices(await _roomEnds.GetInvoicesAsync(bookingId), end);
            var removedPlanned = RemovedIds(plan);
            var (free, sdaInvoices) = await _roomEnds.GetDepositAsync(bookingId);
            var action = NormaliseAction(request.DepositAction);
            var choice = new DepositChoice(action, action == "Keep" ? 0m : request.DepositAmount ?? 0m, action == "Adjust" ? request.DepositInvoiceId : null);
            var chosen = choice.InvoiceId is int invId ? sdaInvoices.FirstOrDefault(i => i.InvoiceId == invId) : null;
            // A chosen invoice that is no longer in the SDA list (paid, or with an open request) still gets the "re-billed" message when the end removes it.
            if (chosen == null && choice.InvoiceId is int gone && removedPlanned.Contains(gone)) chosen = new SdaInvoiceOption(gone, "", 0m, false);
            var depositError = BookingRoomEndRules.ValidateDeposit(choice, free, chosen, removedPlanned);
            if (depositError != null) throw new BookingEndException(depositError);

            // 3. Stop: one transaction (end row, room Ended, schedule cut, deposit request).
            var rows = await _roomEnds.GetRoomRowsAsync(bookingId, bookingDetailId);
            var cut = BookingRoomEndRules.CutRoomSchedule(rows, end, removedPlanned);
            string snapshot = JsonSerializer.Serialize(rows.ToList());
            var (endId, requestId) = await _roomEnds.ApplyRoomStopAsync(new RoomStopWrite(bookingId, bookingDetailId, end, request.Reason, choice, cut, snapshot, userId));

            // 4. Remove the unpaid invoices after the end date, in period order.
            var errors = new List<string>();
            var deleted = new List<int>();
            var cancelled = new List<int>();
            var deleteIds = plan.Delete.Select(i => i.Id).ToHashSet();
            foreach (var inv in plan.Rebill)
            {
                if (deleteIds.Contains(inv.Id))
                {
                    try { await _ends.DeleteUnapprovedInvoiceAsync(inv.Id, userId, email); deleted.Add(inv.Id); }
                    catch (Exception ex) { errors.Add($"Could not delete invoice {inv.Number}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End room {BookingId}/{DetailId}: delete of invoice {InvoiceId} failed.", bookingId, bookingDetailId, inv.Id); }
                }
                else
                {
                    try { await _ends.CancelInvoiceAsync(inv.Id, userId, email); cancelled.Add(inv.Id); }
                    catch (Exception ex) { errors.Add($"Could not cancel invoice {inv.Number}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End room {BookingId}/{DetailId}: cancel of invoice {InvoiceId} failed.", bookingId, bookingDetailId, inv.Id); }
                }
            }
            var removed = deleted.Concat(cancelled).ToHashSet();

            // 5. The room's rows after the end date whose invoice was just removed.
            var rowNos = rows.Where(r => r.InvoiceId is int id && removed.Contains(id) && r.PeriodStart.Date > end).Select(r => r.RowNo).OrderBy(n => n).ToList();
            var deletedRows = new List<int>();
            if (rowNos.Count > 0)
            {
                try { await _roomEnds.DeleteRoomRowsAsync(bookingId, bookingDetailId, rowNos); deletedRows.AddRange(rowNos); }
                catch (Exception ex) { errors.Add($"Could not remove the room's rent schedule months after {Day(end)}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End room {BookingId}/{DetailId}: room row delete failed.", bookingId, bookingDetailId); }
            }

            // 6. Re-bill each removed invoice for its own period: the remaining rooms only (stage 4).
            var rebilledIds = new List<int>();
            var rebilledNumbers = new List<string>();
            foreach (var inv in plan.Rebill.Where(i => removed.Contains(i.Id)))
            {
                try
                {
                    var made = await _invoicer.CreateAsync(new RecurringInvoiceRequest(bookingId, inv.PeriodStart.Date, inv.PeriodEnd.Date, ExactPeriod: true, userId, email));
                    if (made.Status == RecurringInvoiceStatus.Created && made.InvoiceId != null)
                    {
                        rebilledIds.Add(made.InvoiceId.Value);
                        if (!string.IsNullOrWhiteSpace(made.InvoiceNumber)) rebilledNumbers.Add(made.InvoiceNumber!);
                    }
                    else
                        errors.Add($"Could not re-bill invoice {inv.Number}: {made.Message ?? made.Status.ToString()}");
                }
                catch (Exception ex)
                {
                    errors.Add($"Could not re-bill invoice {inv.Number}: {ClientError.Message(ex)}");
                    _log.LogWarning(ex, "End room {BookingId}/{DetailId}: re-bill of {InvoiceId} failed.", bookingId, bookingDetailId, inv.Id);
                }
            }

            // 7. The invoice result (a cancel reads the re-billed ids from it).
            var invoiceResult = new BookingRoomEndInvoiceResult(deleted, cancelled, rebilledIds, deletedRows, errors);
            try { await _roomEnds.SaveInvoiceResultAsync(endId, JsonSerializer.Serialize(invoiceResult, WebJson)); }
            catch (Exception ex) { errors.Add($"Could not save the invoice result: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End room {BookingId}/{DetailId}: invoice result not saved.", bookingId, bookingDetailId); }

            // 8. Ending today: doors and assignments now. A failure leaves it Scheduled for the daily job.
            string state = Scheduled;
            BookingEndDoorResult? doors = null;
            if (end == today)
            {
                try
                {
                    doors = await CompleteAsync(new BookingRoomEndRecord(endId, bookingId, bookingDetailId, end, Scheduled, _clock.Now, choice.Action, choice.Amount, requestId));
                    if (doors != null) state = Done;
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "End room {BookingId}/{DetailId}: completion failed; the daily job retries it.", bookingId, bookingDetailId);
                    doors = new BookingEndDoorResult(0, 0, 0, new List<string>(), new List<string> { $"Door blocking failed ({ClientError.Message(ex)}); it is retried automatically." });
                }
            }

            return new BookingRoomEndResult(endId, state, plan, rebilledNumbers, errors, requestId, doors);
        }

        private static string NormaliseAction(string? action) =>
            string.Equals(action, "Keep", StringComparison.OrdinalIgnoreCase) ? "Keep"
            : string.Equals(action, "Adjust", StringComparison.OrdinalIgnoreCase) ? "Adjust"
            : string.Equals(action, "Refund", StringComparison.OrdinalIgnoreCase) ? "Refund"
            : string.IsNullOrWhiteSpace(action) ? "Keep"
            : action!;   // unknown: ValidateDeposit refuses it

        private static string Day(DateTime d) => d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

        // ---- cancel -------------------------------------------------------------------------------------------------------------

        public async Task CancelAsync(int bookingId, int endId, int? userId, string? email)
        {
            await RequireSetUpAsync();
            var end = await _roomEnds.GetEndAsync(endId);
            if (end == null || end.BookingId != bookingId) throw new BookingEndException(NoSuchEnd, notFound: true);
            if (end.State != Scheduled || IsDue(end, _clock.Today.Date)) throw new BookingEndException(BookingEndService.AlreadyCarriedOut);

            // The room may have been booked again for after the end date: refused before anything changes (checked again in UndoRoomStopAsync).
            if (await _roomEnds.GetTakenRoomAsync(endId) is string taken) throw new BookingEndException(BookingEndService.SpaceTakenMessage(taken));

            // The deposit request: refused once approved; a pending one is rejected.
            string? depositStatus = end.DepositAdjustmentId is int adjId ? await _roomEnds.GetDepositRequestStatusAsync(adjId) : null;
            if (string.Equals(depositStatus, "Approved", StringComparison.OrdinalIgnoreCase)) throw new BookingEndException(DepositApproved);

            // The invoices billed with the room ended: the ones this end re-billed, and every later one (the billing job) whose period runs past
            // the end date. All are removed so the job bills them again with the room active; refused, before anything changes, when one is paid.
            var rebilledIds = ReadRebilledIds(await _roomEnds.GetInvoiceResultAsync(endId));
            var live = (await _roomEnds.GetInvoicesAsync(bookingId))
                .Where(i => i.StatusId is not (5 or 40 or 86)
                    && (rebilledIds.Contains(i.Id) || (i.PeriodEnd.Date > end.EndDate.Date && i.CreatedOn is DateTime created && created >= end.RequestedOn)))
                .OrderBy(i => i.PeriodStart).ThenBy(i => i.Id)
                .ToList();
            if (live.Any(i => i.PaidTotal != 0m)) throw new BookingEndException(BookingEndService.RebillPaid);

            // The first write: a refusal here (decided meanwhile) changes nothing.
            if (string.Equals(depositStatus, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                try { await _sda.DecideAsync(end.DepositAdjustmentId!.Value, false, "Room end cancelled.", userId ?? 0, null); }
                catch (SecurityDepositAdjustmentException ex) { throw new BookingEndException(ex.Message); }
            }

            foreach (var inv in live)
            {
                if (string.Equals(inv.ApprovalStatus, "PendingApproval", StringComparison.Ordinal))
                    await _ends.DeleteUnapprovedInvoiceAsync(inv.Id, userId, email);
                else
                    await _ends.CancelInvoiceAsync(inv.Id, userId, email);
            }

            await _roomEnds.UndoRoomStopAsync(endId, userId);
        }

        /// <summary>The same rule as GetDueEndsAsync: the end date has passed, or it is a same-day end (due at once).</summary>
        private static bool IsDue(BookingRoomEndRecord end, DateTime today) =>
            end.EndDate.Date < today || (end.EndDate.Date == today && end.RequestedOn.Date == today);

        private static IReadOnlyCollection<int> ReadRebilledIds(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<int>();
            try { return JsonSerializer.Deserialize<BookingRoomEndInvoiceResult>(json, WebJson)?.RebilledInvoiceIds?.ToHashSet() ?? new HashSet<int>(); }
            catch (JsonException) { return Array.Empty<int>(); }
        }

        // ---- complete -----------------------------------------------------------------------------------------------------------

        public async Task<int> CompleteDueAsync()
        {
            if (!await IsSetUpAsync()) return 0;
            int count = 0;
            foreach (var end in await _roomEnds.GetDueEndsAsync(_clock.Today))
            {
                try { if (await CompleteAsync(end) != null) count++; }
                catch (Exception ex) { _log.LogError(ex, "End room {BookingId} (room end {EndId}): completion failed; retried on the next run.", end.BookingId, end.Id); }
            }
            return count;
        }

        /// <summary>Doors, assignments, then Done. Null (nothing done) when the end is no longer Scheduled or End booking got there first.</summary>
        private async Task<BookingEndDoorResult?> CompleteAsync(BookingRoomEndRecord end)
        {
            if (end.State != Scheduled) return null;
            var current = await _roomEnds.GetEndAsync(end.Id);
            if (current != null && current.State != Scheduled) return null;   // done or cancelled meanwhile

            var target = await _roomEnds.GetTargetAsync(end.BookingId);
            string? stale = target == null ? "The booking no longer exists."
                : !BookingEndRules.IsActive(target.StatusId) ? $"The booking is no longer active (status {target.StatusId})."
                : target.EndOn is DateTime endOn && endOn.Date <= end.EndDate.Date
                    ? $"The booking ends on {Day(endOn)}, on or before the room's end; End booking covers it."
                : null;
            if (stale != null)
            {
                _log.LogWarning("End room {BookingId} (room end {EndId}) not carried out: {Reason}", end.BookingId, end.Id, stale);
                await _roomEnds.SupersedeAsync(end.Id, JsonSerializer.Serialize(new { cancelled = true, reason = stale }, WebJson));
                return null;
            }

            var doors = await _hik.BlockRoomPeopleAsync(end.BookingDetailId);
            await _roomEnds.EndRoomAssignmentsAsync(end.BookingDetailId, end.EndDate);
            await _roomEnds.MarkDoneAsync(end.Id, JsonSerializer.Serialize(doors, WebJson));
            return doors;
        }
    }
}
