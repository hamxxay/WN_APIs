using WorkNest.Application.Helpers;
using System.Text.Json;
using WorkNest.Application.DTOs.RentSchedule;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services.BookingSchedules
{
    /// <summary><see cref="IBookingScheduleService"/> over <see cref="IRentScheduleBookingRepository"/> (script CQ_01_rent_schedule).</summary>
    public sealed class BookingScheduleService : IBookingScheduleService
    {
        public const string Pending = "Pending";
        public const string Approved = "Approved";
        public const string SentBack = "SentBack";
        public const int NoteMaxLength = 500;
        public const string MonthlySpacesOnly = "A rent schedule is only for monthly spaces (private office, shared space), not meeting rooms.";
        public const string AlreadyPendingMessage = "This booking already has a rent schedule change waiting for the sales manager.";
        public const string NotPendingMessage = "This change has already been decided.";
        public const string NoteRequiredMessage = "A note is required when sending a change back.";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private readonly IRentScheduleBookingRepository _repo;

        private readonly IRentScheduleGate? _gate;

        private readonly IBookingRoomsRepository? _rooms;   // several-room bookings (MRQ_03 to MRQ_14); null = every booking is single-room

        private readonly IMultiRoomInvoiceRepository? _roomInvoices;   // room rows and room invoice lines (MRQ_41, MRQ_42)

        private readonly IManagerAlerts? _alerts;

        public BookingScheduleService(IRentScheduleBookingRepository repo, IRentScheduleGate? gate = null, IBookingRoomsRepository? rooms = null, IMultiRoomInvoiceRepository? roomInvoices = null,
            IManagerAlerts? alerts = null)
        { _repo = repo; _gate = gate; _rooms = rooms; _roomInvoices = roomInvoices; _alerts = alerts; }

        /// <summary>A several-room booking keeps its rent table (combined rows) until stage 4: refuse before anything is saved.</summary>
        private async Task EnsureSingleRoomAsync(int bookingId, CancellationToken ct)
        {
            if (_rooms != null && await _rooms.IsMultiRoomAsync(bookingId, ct)) throw new BookingScheduleRuleException(MultiRoomBooking.ScheduleEditMessage);
        }

        private async Task<IAsyncDisposable?> LockAsync(int bookingId, CancellationToken ct) =>
            _gate == null ? null : await _gate.AcquireAsync(bookingId, ct);

        /// <summary>The stored rows; a booking without any first gets its quotation's rows copied if the conversion could not (throws if that fails).</summary>
        private async Task<IReadOnlyList<BookingScheduleRow>> StoredRowsAsync(int bookingId, CancellationToken ct)
        {
            var rows = await _repo.GetRowsAsync(bookingId, ct);
            if (rows.Count > 0) return rows;
            if (await _repo.EnsureBookingScheduleFromQuotationAsync(bookingId, ct) > 0) return await _repo.GetRowsAsync(bookingId, ct);
            return rows;
        }

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            try { return await _repo.IsSetUpAsync(ct); } catch (OperationCanceledException) { throw; } catch (Exception) { return false; }
        }

        private async Task EnsureSetUpAsync(CancellationToken ct)
        {
            if (!await IsSetUpAsync(ct)) throw new BookingScheduleNotSetUpException();
        }

        // ---- the table -----------------------------------------------------------------------------------------------------------

        private sealed record Loaded(BookingBillingInfo Info, bool HasSchedule, List<BookingScheduleRow> Rows);

        private async Task<Loaded> LoadAsync(int bookingId, CancellationToken ct)
        {
            var info = await _repo.GetBillingInfoAsync(bookingId, ct) ?? throw new BookingScheduleNotFoundException();
            if (info.IsMeetingRoom) throw new BookingScheduleRuleException(MonthlySpacesOnly);
            var stored = await StoredRowsAsync(bookingId, ct);
            if (stored.Count > 0) return new Loaded(info, true, stored.ToList());

            if (info.StartOn is null || info.EndOn is null)
                throw new BookingScheduleRuleException("The booking has no start and end date, so there is nothing to schedule.");
            var invoiced = await _repo.GetInvoicedPeriodsAsync(bookingId, ct);
            var rows = BookingScheduleMath.Project(new BookingProjectionInput
            {
                ContractStart = info.StartOn.Value, ContractEnd = info.EndOn.Value,
                MonthlyRent = ResolveMonthlyRent(info), Seats = info.Seats, SupportRate = info.SupportRate, TaxPercent = info.TaxPercent,
                DiscountPercentage = info.DiscountPercentage, DiscountAmount = info.DiscountAmount,
                BillingPeriodMonths = info.BillingPeriodMonths,
                InitialDeposit = info.SecurityDepositRequired > 0 ? info.SecurityDepositRequired : info.ResolvedSecurityDeposit,
                Invoiced = invoiced,
                // The booking's own offer snapshot (a booking made in the CMS, or an older booking stored before a combined invoice):
                // without it the stored table, and every invoice made from it, would bill full price.
                Offer = info.Offer is { HasOffer: true } o && (o.OfferDiscountValue ?? 0m) > 0m
                    ? RentSchedule.ScheduleOffer.From(o.OfferDiscountType, o.OfferDiscountValue ?? 0m, o.OfferApplyTo, info.StartOn.Value, info.BillingPeriodMonths)
                    : null
            });
            return new Loaded(info, false, rows);
        }

        /// <summary>The monthly rent the invoices use (WN_GetBookingInvoiceDetails.MonthlyRent; when 0, the subtotal / total over the contract months, as GenerateNextInvoiceCoreAsync).</summary>
        public static decimal ResolveMonthlyRent(BookingBillingInfo info)
        {
            if (info.MonthlyRent > 0) return info.MonthlyRent;
            int months = info.StartOn.HasValue && info.EndOn.HasValue && (info.EndOn.Value - info.StartOn.Value).TotalDays > 20
                ? Math.Max(1, (int)Math.Round((info.EndOn.Value - info.StartOn.Value).TotalDays / 30.4375)) : 12;
            if (info.SubtotalAmount > 0) return BookingScheduleMath.Round2(info.SubtotalAmount / months);
            if (info.TotalAmount > 0) return BookingScheduleMath.Round2(info.TotalAmount / months);
            return 0m;
        }

        private static BookingScheduleView ToView(Loaded l)
        {
            decimal monthly = ResolveMonthlyRent(l.Info);
            int seats = Math.Max(1, l.Info.Seats);
            return new BookingScheduleView
            {
                Rows = l.Rows.OrderBy(r => r.RowNo).ToList(),
                Totals = BookingScheduleMath.Totals(l.Rows),
                TaxPercent = l.Info.TaxPercent, SupportRate = l.Info.SupportRate, Seats = seats,
                PerSeatPrice = BookingScheduleMath.Round2(monthly / seats),
                DefaultSecurityDeposit = l.Info.SecurityDepositRequired > 0 ? l.Info.SecurityDepositRequired : l.Info.ResolvedSecurityDeposit,
                OfferType = l.Info.Offer is { HasOffer: true } o ? o.OfferDiscountType : null,
                OfferValue = l.Info.Offer is { HasOffer: true } ov ? ov.OfferDiscountValue : null
            };
        }

        private static BookingScheduleView ToView(BookingBillingInfo info, List<BookingScheduleRow> rows) =>
            ToView(new Loaded(info, true, rows));

        public async Task<BookingScheduleResponse> GetAsync(int bookingId, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            var l = await LoadAsync(bookingId, ct);
            var pending = await _repo.GetPendingChangeAsync(bookingId, ct);
            if (l.Rows.Any(r => r.InvoiceId != null))
            {
                // Each invoiced month shows whether its invoice is paid (read only; never saved with the rows).
                var pay = await _repo.GetInvoicePaymentsAsync(bookingId, ct);
                foreach (var r in l.Rows)
                    if (r.InvoiceId is int id && pay.TryGetValue(id, out var p))
                    {
                        r.InvoiceStatus = p.StatusLabel; r.InvoiceTotal = p.GrandTotal; r.InvoicePaid = p.PaidTotal; r.InvoiceBalance = p.BalanceDue;
                    }
            }
            return new BookingScheduleResponse
            {
                HasSchedule = l.HasSchedule,
                PendingChange = pending == null ? null : new BookingSchedulePendingChange { Id = pending.Id, RequestedBy = pending.RequestedByName, RequestedAt = pending.RequestedAt },
                Schedule = ToView(l)
            };
        }

        // ---- saving --------------------------------------------------------------------------------------------------------------

        public async Task<int> EnsureStoredAsync(int bookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return 0;
            if (_rooms != null && await _rooms.IsMultiRoomAsync(bookingId, ct)) return 0;   // several rooms: their own tables
            await using (await LockAsync(bookingId, ct) ?? NoLock.Instance)
            {
                var info = await _repo.GetBillingInfoAsync(bookingId, ct);
                if (info == null || info.IsMeetingRoom || info.StartOn is null || info.EndOn is null) return 0;
                var l = await LoadAsync(bookingId, ct);   // stored rows (or the quotation's, copied), else the projection
                if (l.HasSchedule || l.Rows.Count == 0) return 0;
                await _repo.SaveRowsAsync(bookingId, l.Rows, ct);
                return l.Rows.Count;
            }
        }

        public async Task<SaveBookingScheduleResult> SaveAsync(BookingScheduleCaller caller, int bookingId, IReadOnlyList<BookingScheduleInputRow>? rows, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            if (!caller.IsAdmin && !caller.IsSuperAdmin && !caller.IsSalesExecutive)
                throw new BookingScheduleForbiddenException("You cannot change a booking's rent schedule.");
            await EnsureSingleRoomAsync(bookingId, ct);

            if (caller.IsAdmin || caller.IsSuperAdmin)
            {
                await using (await LockAsync(bookingId, ct) ?? NoLock.Instance)
                {
                    var locked = await LoadAsync(bookingId, ct);   // under the lock: no invoice is being built from rows we are about to change
                    var (savedRows, saveError) = BookingScheduleMath.Apply(locked.Rows, rows, locked.Info.TaxPercent);
                    if (savedRows == null) throw new BookingScheduleRuleException(saveError!);
                    await _repo.SaveRowsAsync(bookingId, savedRows, ct);
                }
                return new SaveBookingScheduleResult { PendingApproval = false, Schedule = await GetAsync(bookingId, ct) };
            }

            var l = await LoadAsync(bookingId, ct);
            var (applied, error) = BookingScheduleMath.Apply(l.Rows, rows, l.Info.TaxPercent);
            if (applied == null) throw new BookingScheduleRuleException(error!);

            // Sales executive: a pending change for the sales manager (one per booking). Only the input values are kept.
            if (await _repo.GetPendingChangeAsync(bookingId, ct) != null)
                throw new BookingScheduleConflictException(AlreadyPendingMessage);
            string json = JsonSerializer.Serialize(rows!.OrderBy(r => r.RowNo).Select(r => new BookingScheduleInputRow
            {
                RowNo = r.RowNo, DiscountType = BookingScheduleMath.NormalizeDiscountType(r.DiscountType), DiscountValue = r.DiscountValue, SecurityDeposit = r.SecurityDeposit
            }), Json);
            var id = await _repo.InsertChangeAsync(bookingId, caller.UserId, json, ct);
            if (id == null) throw new BookingScheduleConflictException(AlreadyPendingMessage);
            if (_alerts != null)
            {
                string exec = await _alerts.NameOfAsync(caller.UserId) ?? "A sales executive";
                string what = string.Join(", ", new[] { l.Info.CustomerName, l.Info.SpaceName, l.Info.LocationName }.Where(x => !string.IsNullOrWhiteSpace(x)));
                await _alerts.NotifyManagerAsync(caller.UserId, "Rent schedule change needs your approval",
                    $"{exec} asked to change the rent schedule of booking #{bookingId}{(what.Length > 0 ? " (" + what + ")" : "")}.",
                    "/admin/rent-schedule-changes");
            }
            return new SaveBookingScheduleResult { PendingApproval = true, ChangeId = id };
        }

        // ---- the manager's queue -------------------------------------------------------------------------------------------------

        private static void EnsureMayAct(BookingScheduleCaller caller, BookingScheduleChange change)
        {
            if (caller.IsSuperAdmin) return;
            if (!caller.IsSalesManager) throw new BookingScheduleForbiddenException("Only a sales manager or a super admin can decide a rent schedule change.");
            bool mine = change.RequestedByManagerId == caller.UserId
                || (change.LocationId is > 0 && caller.LocationIds != null && caller.LocationIds.Contains(change.LocationId.Value));
            if (!mine) throw new BookingScheduleForbiddenException("This change is not routed to you.");
        }

        private static T Fill<T>(T dto, BookingScheduleChange c) where T : BookingScheduleChangeRowDto
        {
            dto.Id = c.Id; dto.BookingId = c.BookingId; dto.CustomerName = c.CustomerName; dto.SpaceName = c.SpaceName;
            dto.LocationId = c.LocationId; dto.LocationName = c.LocationName; dto.RequestedById = c.RequestedById;
            dto.RequestedBy = c.RequestedByName; dto.RequestedAt = c.RequestedAt; dto.Status = c.Status;
            dto.DecidedBy = c.DecidedByName; dto.DecidedAt = c.DecidedAt; dto.Note = c.Note;
            return dto;
        }

        public async Task<IReadOnlyList<BookingScheduleChangeRowDto>> ListChangesAsync(BookingScheduleCaller caller, bool pendingOnly, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            var list = await _repo.ListChangesAsync(pendingOnly, caller.IsSuperAdmin ? null : caller.UserId, caller.IsSuperAdmin ? null : caller.LocationIds, ct);
            return list.Select(c => Fill(new BookingScheduleChangeRowDto(), c)).ToList();
        }

        public async Task<IReadOnlyList<BookingScheduleListItem>> ListBookingsAsync(BookingScheduleCaller caller, string? search, bool activeOnly, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            // Location-bound staff (the sales manager included) see their own locations only; no location = nothing.
            IReadOnlyCollection<int>? locations = caller.IsSuperAdmin ? null : (caller.LocationIds ?? (IReadOnlyCollection<int>)Array.Empty<int>());
            var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
            if (term is { Length: > 100 }) term = term[..100];
            return await _repo.ListBookingsAsync(term, locations, activeOnly, ct);
        }

        public async Task<BookingScheduleChangeDetailDto> GetChangeAsync(BookingScheduleCaller caller, int changeId, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            var change = await _repo.GetChangeAsync(changeId, ct) ?? throw new BookingScheduleNotFoundException("Change not found.");
            EnsureMayAct(caller, change);
            return await BuildDetailAsync(change, ct);
        }

        private async Task<BookingScheduleChangeDetailDto> BuildDetailAsync(BookingScheduleChange change, CancellationToken ct)
        {
            var detail = Fill(new BookingScheduleChangeDetailDto(), change);
            Loaded l;
            try { l = await LoadAsync(change.BookingId, ct); }
            catch (BookingScheduleRuleException ex) { detail.Problem = ex.Message; return detail; }
            detail.Current = ToView(l);
            var rows = ParseRows(change.RowsJson);
            var (applied, error) = BookingScheduleMath.Apply(l.Rows, rows, l.Info.TaxPercent);
            if (applied != null) detail.Requested = ToView(l.Info, applied); else detail.Problem = error;
            return detail;
        }

        private static List<BookingScheduleInputRow> ParseRows(string json)
        {
            try { return JsonSerializer.Deserialize<List<BookingScheduleInputRow>>(json, Json) ?? new(); }
            catch (JsonException) { return new(); }
        }

        public async Task<(string Message, BookingScheduleChangeDetailDto Detail)> ApproveAsync(BookingScheduleCaller caller, int changeId,
            IReadOnlyList<BookingScheduleInputRow>? editedRows, string? note, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            var change = await _repo.GetChangeAsync(changeId, ct) ?? throw new BookingScheduleNotFoundException("Change not found.");
            EnsureMayAct(caller, change);
            if (!string.Equals(change.Status, Pending, StringComparison.OrdinalIgnoreCase)) throw new BookingScheduleRuleException(NotPendingMessage);
            string cleanNote = CleanNote(note);
            if (cleanNote.Length > NoteMaxLength) throw new BookingScheduleRuleException($"The note is limited to {NoteMaxLength} characters.");

            await EnsureSingleRoomAsync(change.BookingId, ct);
            IReadOnlyList<BookingScheduleInputRow> inputs = editedRows is { Count: > 0 } ? editedRows : ParseRows(change.RowsJson);
            string json = JsonSerializer.Serialize(inputs.OrderBy(r => r.RowNo).Select(r => new BookingScheduleInputRow
            {
                RowNo = r.RowNo, DiscountType = BookingScheduleMath.NormalizeDiscountType(r.DiscountType), DiscountValue = r.DiscountValue, SecurityDeposit = r.SecurityDeposit
            }), Json);
            await using (await LockAsync(change.BookingId, ct) ?? NoLock.Instance)
            {
                var l = await LoadAsync(change.BookingId, ct);
                var (applied, error) = BookingScheduleMath.Apply(l.Rows, inputs, l.Info.TaxPercent);
                if (applied == null) throw new BookingScheduleRuleException(error!);

                // Write the table first, then mark the change Approved: a failed save leaves the change Pending, never "Approved" with nothing applied.
                await _repo.SaveRowsAsync(change.BookingId, applied, ct);
                if (!await _repo.DecideChangeAsync(changeId, Approved, caller.UserId, cleanNote.Length > 0 ? cleanNote : null, json, ct))
                    throw new BookingScheduleRuleException(NotPendingMessage);
            }

            var fresh = await _repo.GetChangeAsync(changeId, ct) ?? change;
            return ("Approved. The booking now bills from this rent schedule.", await BuildDetailAsync(fresh, ct));
        }

        public async Task<BookingScheduleChangeDetailDto> SendBackAsync(BookingScheduleCaller caller, int changeId, string? note, CancellationToken ct = default)
        {
            await EnsureSetUpAsync(ct);
            string cleanNote = CleanNote(note);
            if (cleanNote.Length == 0) throw new BookingScheduleRuleException(NoteRequiredMessage);
            if (cleanNote.Length > NoteMaxLength) throw new BookingScheduleRuleException($"The note is limited to {NoteMaxLength} characters.");
            var change = await _repo.GetChangeAsync(changeId, ct) ?? throw new BookingScheduleNotFoundException("Change not found.");
            EnsureMayAct(caller, change);
            if (!string.Equals(change.Status, Pending, StringComparison.OrdinalIgnoreCase)) throw new BookingScheduleRuleException(NotPendingMessage);
            if (!await _repo.DecideChangeAsync(changeId, SentBack, caller.UserId, cleanNote, null, ct))
                throw new BookingScheduleRuleException(NotPendingMessage);
            var fresh = await _repo.GetChangeAsync(changeId, ct) ?? change;
            return await BuildDetailAsync(fresh, ct);
        }

        private sealed class NoLock : IAsyncDisposable
        {
            public static readonly NoLock Instance = new();
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private static string CleanNote(string? note) => (note ?? "").Trim();

        // ---- invoicing -----------------------------------------------------------------------------------------------------------

        public async Task<ScheduleInvoiceSource?> GetFirstInvoiceSourceAsync(int bookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return null;
            var rows = await StoredRowsAsync(bookingId, ct);
            if (rows.Count == 0) return null;
            var info = await _repo.GetBillingInfoAsync(bookingId, ct);
            if (info?.StartOn == null || info.IsMeetingRoom) return null;
            var group = BookingScheduleMath.FirstInvoiceGroup(rows.ToList(), info.StartOn.Value, info.BillingPeriodMonths);
            if (group.Count == 0) return null;
            var figures = BookingScheduleMath.Figures(group);
            var src = await WithRoomsAsync(bookingId, new ScheduleInvoiceSource { Booking = info, Rows = group, Figures = figures }, ct);
            ApplyTransferCredit(src, info.TransferCreditBalance);
            return src;
        }

        public Task<IReadOnlyDictionary<int, BookingBillingTerms>> GetBillingTermsAsync(IReadOnlyCollection<int> bookingIds, CancellationToken ct = default) =>
            _repo.GetBillingTermsAsync(bookingIds, ct);

        public async Task<ScheduleInvoiceSource?> GetFirstPeriodAsync(int bookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return null;
            bool multiRoom = _rooms != null && await _rooms.IsMultiRoomAsync(bookingId, ct);
            if (multiRoom && (_roomInvoices == null || !await _roomInvoices.IsSetUpAsync(ct))) return null;
            var rows = multiRoom ? await StoredRowsAsync(bookingId, ct) : await _repo.GetRowsAsync(bookingId, ct);
            if (rows.Count == 0) return null;
            var info = await _repo.GetBillingInfoAsync(bookingId, ct);
            if (rows.Count == 0 || info?.StartOn == null || info.IsMeetingRoom) return null;
            var end = BookingScheduleMath.FirstInvoicePeriod(info.StartOn.Value, info.BillingPeriodMonths).End.Date;
            var group = rows.OrderBy(r => r.RowNo).TakeWhile(r => r.PeriodEnd.Date <= end).ToList();
            if (group.Count == 0) return null;
            var figures = BookingScheduleMath.Figures(group);
            if (!multiRoom && (figures.HasDifferenceRows || group.Any(r => r.TransferSettled))) return null;
            var src = new ScheduleInvoiceSource { Booking = info, Rows = group, Figures = figures };
            return multiRoom ? await WithRoomsAsync(bookingId, src, ct) : src;
        }

        public async Task<(bool HasSchedule, ScheduleInvoiceSource? Next)> GetNextInvoiceSourceAsync(int bookingId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return (false, null);
            var rows = (await StoredRowsAsync(bookingId, ct)).ToList();
            if (rows.Count == 0) return (false, null);
            var info = await _repo.GetBillingInfoAsync(bookingId, ct);
            if (info == null || info.IsMeetingRoom) return (false, null);
            var next = BookingScheduleMath.NextUninvoiced(rows);
            if (next == null) return (true, null);
            var group = new List<BookingScheduleRow> { next };
            var figures = BookingScheduleMath.Figures(group);
            var src = await WithRoomsAsync(bookingId, new ScheduleInvoiceSource { Booking = info, Rows = group, Figures = figures, AnyRowInvoiced = rows.Any(r => r.Locked) }, ct);
            ApplyTransferCredit(src, info.TransferCreditBalance);
            return (true, src);
        }

        public async Task<ScheduleInvoiceSource?> GetMonthSourceAsync(int bookingId, DateTime month, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(ct)) return null;
            var l = await LoadAsync(bookingId, ct);   // reads only; projects when nothing is stored
            var rows = l.Rows.OrderBy(r => r.RowNo).ToList();
            var row = rows.FirstOrDefault(r => !r.Locked && r.InvoiceId == null && r.PeriodStart.Year == month.Year && r.PeriodStart.Month == month.Month);
            if (row == null) return null;
            var group = new List<BookingScheduleRow> { row };
            var src = await WithRoomsAsync(bookingId, new ScheduleInvoiceSource
            {
                Booking = l.Info, Rows = group, Figures = BookingScheduleMath.Figures(group), AnyRowInvoiced = rows.Any(r => r.Locked)
            }, ct);
            if (BookingScheduleMath.NextUninvoiced(rows)?.RowNo == row.RowNo) ApplyTransferCredit(src, l.Info.TransferCreditBalance);
            return src;
        }

        /// <summary>Takes the booking's transfer credit off the figures the source carries; a multi-room source also gets the credit line.</summary>
        private static void ApplyTransferCredit(ScheduleInvoiceSource src, decimal balance)
        {
            var credit = TransferCreditMath.Apply(src.Figures, balance);
            if (src.Rooms != null && credit > 0m) src.Rooms.CreditLine = MultiRoomInvoiceMath.CreditLine(credit);
        }

        /// <summary>
        /// A multi-room booking's source carries its room lines and the figures built from each room's own rows (the transfer credit is taken after);
        /// a single-room source is returned as it is. Multi-room before MRQ_41 / MRQ_42: refused, never billed as one room.
        /// </summary>
        private async Task<ScheduleInvoiceSource> WithRoomsAsync(int bookingId, ScheduleInvoiceSource src, CancellationToken ct)
        {
            if (_rooms == null) return src;
            var info = await _rooms.GetRoomsAsync(bookingId, ct);
            if (info == null) return src;
            if (_roomInvoices == null || !await _roomInvoices.IsSetUpAsync(ct)) throw new BookingScheduleRuleException(MultiRoomInvoiceMath.NotSetUpMessage);
            var roomRows = await _roomInvoices.GetRoomRowsAsync(bookingId, ct);
            var (rooms, figures) = MultiRoomInvoiceMath.Build(src.Rows, info, roomRows, src.Booking.TaxPercent);
            return new ScheduleInvoiceSource { Booking = src.Booking, Rows = src.Rows, Figures = figures, AnyRowInvoiced = src.AnyRowInvoiced, Rooms = rooms };
        }

        public Task<int?> FindLiveInvoiceForPeriodAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default) =>
            _repo.FindLiveInvoiceForPeriodAsync(bookingId, start, end, ct);

        public async Task<bool> MarkInvoicedAsync(int bookingId, IReadOnlyCollection<int> rowNos, int invoiceId, CancellationToken ct = default)
        {
            if (!await _repo.MarkRowsInvoicedAsync(bookingId, rowNos, invoiceId, ct)) return false;
            if (_rooms != null && _roomInvoices != null && await _rooms.IsMultiRoomAsync(bookingId, ct))
                await _roomInvoices.MarkRoomRowsInvoicedAsync(bookingId, rowNos, invoiceId, ct);
            return true;
        }
    }
}
