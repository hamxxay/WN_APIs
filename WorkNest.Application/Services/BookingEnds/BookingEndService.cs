using WorkNest.Application.Helpers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.BookingEnds
{
    /// <summary>
    /// End booking (spec 2026-12-05). Billing stop and invoice clean-up happen at once; door removal and status 88 happen on the end date
    /// (right away when it is today, otherwise through <see cref="CompleteDueAsync"/>, run by the daily job).
    /// </summary>
    public sealed class BookingEndService : IBookingEndService
    {
        public const string AlreadyScheduled = "An end is already scheduled for this booking.";
        public const string RebillPaid = "The re-billed invoice is already paid, so this end can't be cancelled.";
        public const string NoScheduledEnd = "There is no scheduled end for this booking.";
        public const string AlreadyCarriedOut = "This end has already been carried out.";
        private const string Scheduled = "Scheduled";
        private const string Done = "Done";

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private readonly IBookingEndRepository _repo;
        private readonly IHikEnrollmentService _hik;
        private readonly IRentScheduleBookingRepository _schedule;
        private readonly IRecurringInvoicer _invoicer;
        private readonly IDbRepository _db;
        private readonly IBusinessClock _clock;
        private readonly ILogger<BookingEndService> _log;
        private readonly INoticePeriodRepository? _notices;

        public BookingEndService(IBookingEndRepository repo, IHikEnrollmentService hik, IRentScheduleBookingRepository schedule, IRecurringInvoicer invoicer,
            IDbRepository db, IBusinessClock clock, ILogger<BookingEndService>? log = null, INoticePeriodRepository? notices = null)
        {
            _repo = repo; _hik = hik; _schedule = schedule; _invoicer = invoicer; _db = db; _clock = clock;
            _log = log ?? NullLogger<BookingEndService>.Instance;
            _notices = notices;
        }

        /// <summary>A cancelled end would hold a space that another booking has taken since.</summary>
        public static string SpaceTakenMessage(string spaceName) =>
            $"{spaceName} has been booked for another customer after this end date, so the end can't be cancelled.";

        private async Task<BookingEndTarget> TargetAsync(int bookingId) =>
            await _repo.GetTargetAsync(bookingId) ?? throw new BookingEndException("Booking not found.", notFound: true);

        // ---- preview ------------------------------------------------------------------------------------------------------------

        public async Task<BookingEndPreview> PreviewAsync(int bookingId, DateTime endDate)
        {
            var end = endDate.Date;
            var target = await TargetAsync(bookingId);
            string? error = BookingEndRules.Validate(target, end, _clock.Today);
            if (error == null && await _repo.GetOpenEndAsync(bookingId) != null) error = AlreadyScheduled;

            var plan = BookingEndRules.PlanInvoices(await _repo.GetInvoicesAsync(bookingId), end);
            var rows = await _schedule.GetRowsAsync(bookingId);
            var cut = BookingEndRules.CutSchedule(rows, end, plan.Rebill?.Id);
            bool deleteCompletely = !await _repo.CustomerHasOtherActiveBookingAsync(bookingId);
            var (people, kept) = await CountPeopleAsync(bookingId, deleteCompletely);
            return new BookingEndPreview(error, end, plan, cut, deleteCompletely, people, kept);
        }

        /// <summary>
        /// Distinct enrolled people (an employee number) across the booking's details, as the door removal counts them, and of those the people
        /// kept (on another active booking, so they lose this room only) when the end deletes completely.
        /// </summary>
        private async Task<(int People, int Kept)> CountPeopleAsync(int bookingId, bool deleteCompletely)
        {
            var people = new Dictionary<string, int>();
            foreach (var detailId in await _db.GetBookingDetailIdsForBookingDbAsync(bookingId))
                foreach (var p in await _db.GetHikAttendantContextsDbAsync(detailId, null))
                    if (!string.IsNullOrWhiteSpace(p.EmployeeNo)) people[p.EmployeeNo!] = p.PersonId;
            if (!deleteCompletely || people.Count == 0) return (people.Count, deleteCompletely ? 0 : people.Count);
            var kept = await _db.GetPeopleOnOtherActiveBookingsDbAsync(bookingId, people.Values.Distinct().ToList()) ?? new HashSet<int>();
            return (people.Count, people.Values.Count(kept.Contains));
        }

        // ---- end ----------------------------------------------------------------------------------------------------------------

        public Task<BookingEndResult> EndAsync(int bookingId, DateTime endDate, string? reason, int? userId, string? email) =>
            EndCoreAsync(bookingId, endDate, reason, userId, email, afterNotice: false);

        // ---- end after a notice period ------------------------------------------------------------------------------------------

        public const string NoticeEndReason = "Notice period ended";

        public async Task<int> EndAfterNoticesAsync()
        {
            if (_notices == null) return 0;
            var today = _clock.Today.Date;
            var due = (await _notices.GetStaffNoticesDbAsync(null, null, null))
                .Where(n => BookingEndRules.NoticeEnds(n.Status, n.ExitDate, today))
                .GroupBy(n => n.BookingId)
                .Select(g => (BookingId: g.Key, Exit: g.Min(n => n.ExitDate!.Value.Date)))
                .ToList();
            int count = 0;
            foreach (var (bookingId, exit) in due)
            {
                try
                {
                    var target = await _repo.GetTargetAsync(bookingId);
                    if (target == null || !BookingEndRules.IsActive(target.StatusId)) continue;          // ended, cancelled or transferred already
                    if (await _repo.GetOpenEndAsync(bookingId) != null) continue;                         // staff scheduled an end: that one stands
                    var end = target.EndOn is DateTime endOn && endOn.Date < exit ? endOn.Date : exit;
                    var r = await EndCoreAsync(bookingId, end, $"{NoticeEndReason} (exit date {exit:d MMM yyyy}).", null, null, afterNotice: true);
                    _log.LogInformation("Booking {BookingId} ended automatically on its notice exit date {Exit:yyyy-MM-dd} (end {EndId}, {State}).", bookingId, end, r.EndId, r.State);
                    count++;
                }
                catch (Exception ex) { _log.LogError(ex, "Booking {BookingId}: ending after its notice period failed; retried on the next run.", bookingId); }
            }
            return count;
        }

        /// <summary>
        /// End Booking. <paramref name="afterNotice"/>: the automatic end on a passed notice exit date, which may lie in the past and may equal the
        /// booking's current end; it is carried out (doors, Ended) at once.
        /// </summary>
        private async Task<BookingEndResult> EndCoreAsync(int bookingId, DateTime endDate, string? reason, int? userId, string? email, bool afterNotice)
        {
            var end = endDate.Date;
            var today = _clock.Today.Date;
            var target = await TargetAsync(bookingId);
            var error = afterNotice ? BookingEndRules.ValidateAfterNotice(target, end) : BookingEndRules.Validate(target, end, today);
            if (error != null) throw new BookingEndException(error);
            if (await _repo.GetOpenEndAsync(bookingId) != null) throw new BookingEndException(AlreadyScheduled);

            // 1. Billing stop: EndOn, schedule rows cut (snapshot first, for a cancel).
            var plan = BookingEndRules.PlanInvoices(await _repo.GetInvoicesAsync(bookingId), end);
            var rows = await _schedule.GetRowsAsync(bookingId);
            var cut = BookingEndRules.CutSchedule(rows, end, plan.Rebill?.Id);
            string snapshot = JsonSerializer.Serialize(rows.ToList());
            int endId = await _repo.ApplyStopAsync(bookingId, end, cut, snapshot, reason ?? "", userId);

            // 2. Invoices after the end date, and the unpaid invoice of the end month: deleted (pending approval) or cancelled (approved).
            var errors = new List<string>();
            var deleted = new List<int>();
            var cancelled = new List<int>();
            foreach (var inv in plan.Delete)
            {
                try { await _repo.DeleteUnapprovedInvoiceAsync(inv.Id, userId, email); deleted.Add(inv.Id); }
                catch (Exception ex) { errors.Add($"Could not delete invoice {inv.Number}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End booking {BookingId}: delete of invoice {InvoiceId} failed.", bookingId, inv.Id); }
            }
            foreach (var inv in plan.Cancel)
            {
                try { await _repo.CancelInvoiceAsync(inv.Id, userId, email); cancelled.Add(inv.Id); }
                catch (Exception ex) { errors.Add($"Could not cancel invoice {inv.Number}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End booking {BookingId}: cancel of invoice {InvoiceId} failed.", bookingId, inv.Id); }
            }
            var removed = deleted.Concat(cancelled).ToHashSet();

            // 2a. Schedule rows after the end date whose invoice was just removed: they would be billable again otherwise.
            var rowNos = rows.Where(r => r.InvoiceId is int id && removed.Contains(id) && r.PeriodStart.Date > end).Select(r => r.RowNo).OrderBy(n => n).ToList();
            var deletedRows = new List<int>();
            if (rowNos.Count > 0)
            {
                try { await _repo.DeleteScheduleRowsAsync(bookingId, rowNos); deletedRows.AddRange(rowNos); }
                catch (Exception ex) { errors.Add($"Could not remove the rent schedule months after {end:d MMM yyyy}: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End booking {BookingId}: schedule row delete failed.", bookingId); }
            }

            // 3. Re-bill the end month up to the end date when its unpaid invoice was removed.
            int? rebilledId = null;
            string? rebilledNumber = null;
            if (plan.Rebill is { } rebill && removed.Contains(rebill.Id))
            {
                try
                {
                    var made = await _invoicer.CreateAsync(new RecurringInvoiceRequest(bookingId, rebill.PeriodStart.Date, end, ExactPeriod: true, userId, email));
                    if (made.Status == RecurringInvoiceStatus.Created && made.InvoiceId != null)
                    {
                        rebilledId = made.InvoiceId;
                        rebilledNumber = made.InvoiceNumber;
                    }
                    else
                        errors.Add($"Could not re-bill invoice {rebill.Number} up to {end:d MMM yyyy}: {made.Message ?? made.Status.ToString()}");
                }
                catch (Exception ex)
                {
                    errors.Add($"Could not re-bill invoice {rebill.Number} up to {end:d MMM yyyy}: {ClientError.Message(ex)}");
                    _log.LogWarning(ex, "End booking {BookingId}: re-bill failed.", bookingId);
                }
            }

            var invoiceResult = new BookingEndInvoiceResult(deleted, cancelled, plan.Attention.Select(i => i.Id).ToList(), rebilledId, rebilledNumber, deletedRows, errors);
            try { await _repo.SaveInvoiceResultAsync(endId, JsonSerializer.Serialize(invoiceResult, WebJson)); }
            catch (Exception ex) { errors.Add($"Could not save the invoice result: {ClientError.Message(ex)}"); _log.LogWarning(ex, "End booking {BookingId}: invoice result not saved.", bookingId); }

            // 4. Ending today (or, after a notice, on a past exit date): doors and Ended status now. A failure leaves it Scheduled for the daily job.
            string state = Scheduled;
            BookingEndDoorResult? doors = null;
            if (end == today || (afterNotice && end < today))
            {
                try
                {
                    doors = await CompleteAsync(new BookingEndRecord(endId, bookingId, end, Scheduled, _clock.Now, userId));
                    if (doors != null) state = Done;
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "End booking {BookingId}: completion failed; the daily job retries it.", bookingId);
                    doors = new BookingEndDoorResult(0, 0, 0, new List<string>(), new List<string> { $"Door removal failed ({ClientError.Message(ex)}); it is retried automatically." });
                }
            }

            return new BookingEndResult(endId, state, plan, rebilledNumber, errors, doors);
        }

        // ---- cancel -------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Cancels a scheduled end. The re-billed invoice the end made is removed first by the same rule as the planned invoices (deleted when pending
        /// approval, cancelled when approved and unpaid); when it is already paid or part-paid the cancel is refused. Then EndOn and the schedule rows
        /// are restored (UndoStopAsync).
        /// Undo does NOT restore the invoices the end deleted or cancelled: their months become billable again and are billed anew.
        /// </summary>
        public async Task CancelAsync(int bookingId, int? userId, string? email = null)
        {
            var open = await _repo.GetOpenEndAsync(bookingId);
            if (open == null)
            {
                // Ended already (status 88): the end was carried out, so there is nothing to cancel.
                var booking = await _repo.GetTargetAsync(bookingId);
                if (booking?.StatusId == EndedStatus) throw new BookingEndException(AlreadyCarriedOut);
                throw new BookingEndException(NoScheduledEnd, notFound: true);
            }
            // Due already (its date has passed, or a same-day end): the doors are being or have been removed.
            if (IsDue(open, _clock.Today.Date)) throw new BookingEndException(AlreadyCarriedOut);

            // EndOn changed after the end was scheduled (an extension, say): keep it, and the schedule that change made.
            var target = await _repo.GetTargetAsync(bookingId);
            bool restoreEndOn = target?.EndOn is DateTime endOn && endOn.Date == open.EndDate.Date;

            // The space may have been booked again for after the end date: refused before any invoice changes (checked again in UndoStopAsync).
            if (restoreEndOn && await _repo.GetTakenSpaceAsync(open.Id) is string taken) throw new BookingEndException(SpaceTakenMessage(taken));

            var rebillId = ReadRebillId(await _repo.GetInvoiceResultAsync(open.Id));
            if (rebillId != null)
            {
                var inv = (await _repo.GetInvoicesAsync(bookingId)).FirstOrDefault(i => i.Id == rebillId.Value);
                if (inv != null && inv.StatusId is not (5 or 40 or 86))
                {
                    if (inv.PaidTotal != 0m) throw new BookingEndException(RebillPaid);
                    if (string.Equals(inv.ApprovalStatus, "PendingApproval", StringComparison.Ordinal))
                        await _repo.DeleteUnapprovedInvoiceAsync(inv.Id, userId, email);
                    else
                        await _repo.CancelInvoiceAsync(inv.Id, userId, email);
                }
            }

            await _repo.UndoStopAsync(open.Id, userId, restoreEndOn);
        }

        private const byte EndedStatus = 88;

        /// <summary>The same rule as GetDueEndsAsync: the end date has passed, or it is a same-day end (due at once).</summary>
        private static bool IsDue(BookingEndRecord end, DateTime today) =>
            end.EndDate.Date < today || (end.EndDate.Date == today && end.RequestedOn.Date == today);

        private static int? ReadRebillId(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try { return JsonSerializer.Deserialize<BookingEndInvoiceResult>(json, WebJson)?.RebilledInvoiceId; }
            catch (JsonException) { return null; }
        }

        // ---- complete -----------------------------------------------------------------------------------------------------------

        public async Task<int> CompleteDueAsync()
        {
            int count = 0;
            foreach (var end in await _repo.GetDueEndsAsync(_clock.Today))
            {
                try { if (await CompleteAsync(end) != null) count++; }
                catch (Exception ex) { _log.LogError(ex, "End booking {BookingId} (end {EndId}): completion failed; retried on the next run.", end.BookingId, end.Id); }
            }
            return count;
        }

        /// <summary>Doors, then State Done and status 88. Null (nothing done) when the end is no longer the booking's open scheduled end.</summary>
        private async Task<BookingEndDoorResult?> CompleteAsync(BookingEndRecord end)
        {
            if (end.State != Scheduled) return null;
            var open = await _repo.GetOpenEndAsync(end.BookingId);
            if (open == null || open.Id != end.Id) return null;   // done, cancelled or replaced meanwhile

            // The booking may have changed since the end was scheduled: transferred, cancelled, extended or its end date changed.
            // Then the end no longer applies: no door removal and no status change, the end is marked Cancelled with the reason.
            var target = await _repo.GetTargetAsync(end.BookingId);
            string? stale = target == null ? "The booking no longer exists."
                : !BookingEndRules.IsActive(target.StatusId) ? $"The booking is no longer active (status {target.StatusId})."
                : target.EndOn is not DateTime endOn || endOn.Date != end.EndDate.Date
                    ? $"The booking's end date changed after the end was scheduled (now {(target.EndOn is DateTime e ? e.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : "none")})."
                : null;
            if (stale != null)
            {
                _log.LogWarning("End booking {BookingId} (end {EndId}) not carried out: {Reason}", end.BookingId, end.Id, stale);
                await _repo.SupersedeAsync(end.Id, JsonSerializer.Serialize(new { cancelled = true, reason = stale }, WebJson));
                return null;
            }

            // Per person: the door removal deletes completely only the people on no other active booking (any customer's). The customer
            // check is a shortcut: when the customer keeps another booking, everyone keeps their records and loses this room only.
            bool deleteCompletely = !await _repo.CustomerHasOtherActiveBookingAsync(end.BookingId);
            var doors = await _hik.RemoveBookingPeopleAsync(end.BookingId, deleteCompletely);
            await _repo.MarkDoneAsync(end.Id, null, JsonSerializer.Serialize(doors, WebJson));
            return doors;
        }
    }
}
