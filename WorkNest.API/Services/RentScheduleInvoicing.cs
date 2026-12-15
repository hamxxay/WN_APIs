using System.Data;
using Microsoft.Data.SqlClient;
using WorkNest.API.Controllers;
using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

namespace WorkNest.API.Services
{
    /// <summary>
    /// A session application lock per booking that every rent-schedule billing path takes (first invoice, "generate next invoice", the
    /// Billing Automation job), so a row is never billed twice even when two different paths run together. Dispose releases it.
    /// </summary>
    public sealed class RentScheduleLock : IAsyncDisposable
    {
        private readonly SqlConnection _conn;
        private readonly string _resource;

        private RentScheduleLock(SqlConnection conn, string resource) { _conn = conn; _resource = resource; }

        public static string ResourceFor(int bookingId) => $"wn-rent-schedule-{bookingId}";

        /// <summary>Null when the lock could not be had within the timeout (another path is billing this booking).</summary>
        public static Task<RentScheduleLock?> AcquireAsync(string connectionString, int bookingId, int timeoutMs = 20000, CancellationToken ct = default) =>
            AcquireResourceAsync(connectionString, ResourceFor(bookingId), timeoutMs, ct);

        /// <summary>The same session lock on any resource name (combined invoices lock a customer's location with it). Null when not granted in time.</summary>
        public static async Task<RentScheduleLock?> AcquireResourceAsync(string connectionString, string resource, int timeoutMs = 20000, CancellationToken ct = default)
        {
            var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            try
            {
                using var cmd = new SqlCommand("sp_getapplock", conn) { CommandType = CommandType.StoredProcedure, CommandTimeout = Math.Max(30, timeoutMs / 1000 + 10) };
                cmd.Parameters.AddWithValue("@Resource", resource);
                cmd.Parameters.AddWithValue("@LockMode", "Exclusive");
                cmd.Parameters.AddWithValue("@LockOwner", "Session");
                cmd.Parameters.AddWithValue("@LockTimeout", timeoutMs);
                var ret = cmd.Parameters.Add("@ReturnValue", SqlDbType.Int);
                ret.Direction = ParameterDirection.ReturnValue;
                await cmd.ExecuteNonQueryAsync(ct);
                if (ret.Value is int code && code >= 0) return new RentScheduleLock(conn, resource);
                await conn.DisposeAsync();
                return null;
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var cmd = new SqlCommand("sp_releaseapplock", _conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@Resource", _resource);
                cmd.Parameters.AddWithValue("@LockOwner", "Session");
                await cmd.ExecuteNonQueryAsync();
            }
            catch
            {
                SqlConnection.ClearPool(_conn);   // end the physical session, and the lock it owns
            }
            await _conn.DisposeAsync();
        }
    }

    /// <summary><see cref="IRentScheduleGate"/> over <see cref="RentScheduleLock"/>.</summary>
    public sealed class RentScheduleGate : IRentScheduleGate
    {
        private readonly string _connectionString;
        public RentScheduleGate(Microsoft.Extensions.Configuration.IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("DefaultConnection string is missing.");
        }

        public async Task<IAsyncDisposable> AcquireAsync(int bookingId, CancellationToken ct = default) =>
            await RentScheduleLock.AcquireAsync(_connectionString, bookingId, 20000, ct)
            ?? throw new BookingScheduleConflictException("This booking is being invoiced right now - try again in a moment.");
    }

    /// <summary>Shapes an invoice from schedule rows the way the existing invoice paths shape theirs.</summary>
    public static class RentScheduleInvoiceShape
    {
        /// <summary>
        /// The CreateCustomInvoice request of "generate next invoice" for one schedule month: rent line net of the discount (DiscountTotal sent
        /// separately), a security deposit line when the row has one, service charge and tax in the header fields.
        /// </summary>
        /// <summary>The rent line text: "Rent for ..." or, for a space-transfer month that bills only its difference, the difference wording.</summary>
        public static string RentDescription(ScheduleInvoiceFigures f) => f.HasDifferenceRows
            ? $"Rent difference for {f.PeriodStart:MMM d, yyyy} to {f.PeriodEnd:MMM d, yyyy} (new space, less already paid)"
            : $"Rent for {f.PeriodStart:MMM d, yyyy} to {f.PeriodEnd:MMM d, yyyy}";

        /// <summary>The transfer credit sentence added to the notes ("" when none was taken). The rent line is already net of it.</summary>
        public static string CreditNote(ScheduleInvoiceFigures f) => f.TransferCredit > 0m
            ? $" | Transfer credit (space transfer) of PKR {f.TransferCredit:N2} deducted from the rent"
            : "";

        public static CreateCustomInvoiceDto NextInvoiceDto(ScheduleInvoiceSource src, int bookingId, int userId, string spaceName, int secMonths,
            DateTime today, int dueDays)
        {
            var f = src.Figures;
            var b = src.Booking;
            if (src.Rooms != null) spaceName = src.Rooms.RoomsLabel;   // multi-room: the notes and the deposit line name every room
            var dto = new CreateCustomInvoiceDto
            {
                BookingId = bookingId,
                UserId = userId,
                IssuedOn = today,
                DueOn = today.AddDays(dueDays),
                Notes = $"Cycle Billing Invoice for Booking #{bookingId} - {spaceName}{CreditNote(f)}",
                SendEmail = true,
                BillingPeriodStart = f.PeriodStart,
                BillingPeriodEnd = f.PeriodEnd,
                AdvanceRentMonths = f.Months,
                SecurityDepositMonths = f.Deposit > 0 ? secMonths : 0,
                SecurityDepositAmount = f.Deposit,
                RoomRentExclTax = f.RoomRentExclTax,
                ServiceCharges = f.ServiceCharge,
                TaxOnServiceCharges = f.Tax,
                SubTotal = f.Rent,
                DiscountTotal = f.Discount,
                TaxTotal = f.Tax,
                GrandTotal = f.GrandTotal,
                RentAccountId = b.RentAccountId,
                SecurityReceivedId = b.SecurityReceivedId,
                ServicesIncomeId = b.ServicesIncomeId,
                SalesTaxId = b.SalesTaxId,
                AccountReceivableId = b.AccountReceivableId,
                AccountsCoaId = b.RentAccountId,
                Lines = new List<CreateCustomInvoiceLineDto>(),
                OfferSnapshotForInvoice = InvoiceOffer(src)
            };
            if (src.Rooms != null)
            {
                dto.Lines.AddRange(RoomLines(src.Rooms));
                if (f.Deposit > 0) dto.Lines.Add(DepositLine(spaceName, f.Deposit));
                return dto;
            }
            if (f.RentAfterDiscount > 0)
                dto.Lines.Add(new CreateCustomInvoiceLineDto
                {
                    Description = RentDescription(f),
                    Quantity = 1, UnitPrice = f.RentAfterDiscount, DiscountAmount = 0m, TaxRate = 0m, ChargeTypeId = 1
                });
            if (f.Deposit > 0)
                dto.Lines.Add(new CreateCustomInvoiceLineDto
                {
                    Description = $"Security Deposit (Refundable - {spaceName})",
                    Quantity = 1, UnitPrice = f.Deposit, DiscountAmount = 0m, TaxRate = 0m, ChargeTypeId = 2
                });
            if (dto.Lines.Count == 0)
                dto.Lines.Add(new CreateCustomInvoiceLineDto
                {
                    Description = RentDescription(f),
                    Quantity = 1, UnitPrice = 0m, DiscountAmount = 0m, TaxRate = 0m, ChargeTypeId = 1
                });
            return dto;
        }

        /// <summary>The rent lines of a multi-room invoice, one to one with <see cref="MultiRoomInvoice.AllLines"/>: each room's gross rent with its discount, then the "Discount on total" line and the transfer-credit line.</summary>
        public static List<CreateCustomInvoiceLineDto> RoomLines(MultiRoomInvoice rooms) =>
            rooms.AllLines.Select(l => new CreateCustomInvoiceLineDto
            {
                Description = l.Description, Quantity = l.Quantity, UnitPrice = l.UnitPrice, DiscountAmount = l.DiscountAmount,
                TaxRate = 0m, ChargeTypeId = l.ChargeTypeId, BookingDetailId = l.BookingDetailId
            }).ToList();

        private static CreateCustomInvoiceLineDto DepositLine(string spaceName, decimal deposit) => new()
        {
            Description = $"Security Deposit (Refundable - {spaceName})",
            Quantity = 1, UnitPrice = deposit, DiscountAmount = 0m, TaxRate = 0m, ChargeTypeId = 2
        };

        /// <summary>
        /// The lines of a multi-room first invoice: <see cref="RoomLines"/>, then the deposit line (when there is a deposit) built exactly as the
        /// single-room first invoice builds it (its description, quantity = deposit months, unit price per month).
        /// </summary>
        public static List<CreateCustomInvoiceLineDto> FirstInvoiceLines(MultiRoomInvoice rooms, decimal securityDeposit, string depositDescription,
            decimal depositQty, decimal depositUnitPrice)
        {
            var lines = RoomLines(rooms);
            if (securityDeposit > 0)
                lines.Add(new CreateCustomInvoiceLineDto
                {
                    Description = depositDescription, Quantity = depositQty, UnitPrice = depositUnitPrice, DiscountAmount = 0, TaxRate = 0, ChargeTypeId = 2
                });
            return lines;
        }

        /// <summary>
        /// The lines the Billing Automation job writes for one schedule month. Single room: the net rent line (when RentAfterDiscount &gt; 0 or there is
        /// no deposit) and the deposit line, as before. Multi-room: <see cref="RoomLines"/>, then one deposit line naming every room.
        /// </summary>
        public static List<CreateCustomInvoiceLineDto> JobLines(ScheduleInvoiceSource src, string? spaceName)
        {
            var f = src.Figures;
            var lines = new List<CreateCustomInvoiceLineDto>();
            if (src.Rooms != null)
            {
                lines.AddRange(RoomLines(src.Rooms));
                if (f.Deposit > 0) lines.Add(DepositLine(src.Rooms.RoomsLabel, f.Deposit));
                return lines;
            }
            if (f.RentAfterDiscount > 0 || f.Deposit <= 0)
                lines.Add(new CreateCustomInvoiceLineDto { Description = RentDescription(f), Quantity = 1m, UnitPrice = f.RentAfterDiscount, DiscountAmount = 0m, TaxRate = 0m, ChargeTypeId = 1 });
            if (f.Deposit > 0)
                lines.Add(DepositLine(spaceName ?? "Workspace", f.Deposit));
            return lines;
        }

        /// <summary>Overwrites the engine's figures with the rows' sums, so the preview, the lines and the invoice all follow the table.</summary>
        public static void ApplyToCalc(InvoiceCalculationResult calc, ScheduleInvoiceSource src)
        {
            var f = src.Figures;
            calc.IsProrated = false;
            calc.ProratedDays = 0;
            calc.BillingPeriodStart = f.PeriodStart;
            calc.BillingPeriodEnd = f.PeriodEnd;
            calc.BillingPeriodMonths = f.Months;
            calc.Rent = f.Rent;
            calc.Discount = f.Discount;             // manual + offer (the invoice's DiscountTotal)
            calc.OfferDiscount = f.OfferDiscount;   // OFFER_02: the offer's part, as on a recurring invoice
            calc.ManualDiscount = Math.Max(0m, f.Discount - f.OfferDiscount);
            calc.ServiceCharge = f.ServiceCharge;
            calc.Tax = f.Tax;
            calc.DepositBase = f.Deposit;
            calc.DepositDiscount = 0m;
            calc.DepositAfterDiscount = f.Deposit;
            calc.DepositInstallments = 1;
            calc.DepositFirstInstallment = f.Deposit;
            calc.GrandTotal = f.GrandTotal;
        }

        /// <summary>
        /// OFFER_02: the offer snapshot of an invoice made from rows that carry an offer part (amounts of THIS invoice, the rest is the booking's snapshot),
        /// marked the way recurring invoices are. Null when the rows have no offer part or the booking carries no snapshot.
        /// </summary>
        public static WorkNest.Application.DTOs.Offers.OfferSnapshot? InvoiceOffer(ScheduleInvoiceSource src)
        {
            var o = src.Booking.Offer;
            var f = src.Figures;
            if (o is not { HasOffer: true } || f.OfferDiscount <= 0m) return null;
            return new WorkNest.Application.DTOs.Offers.OfferSnapshot
            {
                OfferId = o.OfferId, OfferName = o.OfferName, OfferDiscountType = o.OfferDiscountType, OfferDiscountValue = o.OfferDiscountValue,
                OfferApplyTo = o.OfferApplyTo, OfferApplyToDeposit = o.OfferApplyToDeposit,
                OfferDiscountAmount = f.OfferDiscount, ManualDiscountAmount = Math.Max(0m, f.Discount - f.OfferDiscount),
                FinalMonthlyRent = o.FinalMonthlyRent, FinalSecurityDeposit = o.FinalSecurityDeposit
            };
        }

        /// <summary>The invoice id of a CreateCustomInvoice answer (200 with { invoiceId }); null for any failure.</summary>
        public static int? InvoiceIdOf(Microsoft.AspNetCore.Mvc.IActionResult? result)
        {
            if (result is not Microsoft.AspNetCore.Mvc.ObjectResult { StatusCode: null or 200, Value: { } value }) return null;
            var prop = value.GetType().GetProperty("invoiceId");
            return prop?.GetValue(value) is int id && id > 0 ? id : null;
        }
    }

    public enum RentScheduleJobOutcome
    {
        /// <summary>The booking has no table (or CQ_01 has not run): the caller bills it as it always did.</summary>
        NotScheduled,
        Billed,
        /// <summary>Nothing billed now (every month invoiced, another path holds the lock, or the period already had an invoice that was linked).</summary>
        Skipped
    }

    /// <summary>What a rent-schedule billing attempt did: the outcome, a message for "nothing billed", and the invoice when one was made or linked.</summary>
    public sealed record RentScheduleJobResult(RentScheduleJobOutcome Outcome, string? Message = null, int? InvoiceId = null, string? InvoiceNumber = null,
        decimal Total = 0m, DateTime? PeriodStart = null, DateTime? PeriodEnd = null);

    /// <summary>
    /// Billing Automation for a booking that has rent schedule rows: bills the next un-invoiced row instead of dbo.WN_Invoice_CreateRecurring.
    /// Same invoice as that procedure makes (InvoiceTypeId 2, PendingApproval, "INV-REC-" number, service charge + tax header fields, ST invoice) but the
    /// amounts come from the row, written the way CreateCustomInvoice writes an invoice (net rent line, WN_UpdateInvoiceBreakdown,
    /// WN_EnsureCustomerSTInvoice), and the row's InvoiceId is stored in the same transaction.
    /// </summary>
    public static class RentScheduleJobInvoicer
    {
        public static async Task<RentScheduleJobOutcome> TryBillNextRowAsync(SqlConnection conn, string connectionString, IBookingScheduleService schedule,
            int bookingId, DateTime today, Microsoft.Extensions.Logging.ILogger log, CancellationToken ct) =>
            (await TryBillNextRowDetailedAsync(conn, connectionString, schedule, bookingId, today, log, ct)).Outcome;

        /// <summary>
        /// Same as <see cref="TryBillNextRowAsync"/> but tells what was made (the on-demand "generate recurring invoice" answers with it).
        /// <paramref name="requireInvoicedMonth"/>: refuse to bill the first month of a table that has no invoiced month yet (the first invoice
        /// has its own path), answered as <see cref="RentScheduleJobOutcome.Skipped"/> with a message.
        /// </summary>
        /// <summary>
        /// A multi-room booking without rent schedule rows is never billed by dbo.WN_Invoice_CreateRecurring (it would bill one room): Skipped with
        /// <see cref="MultiRoomInvoiceMath.NoScheduleMessage"/>. Null for any other booking (NotScheduled, as before).
        /// </summary>
        public static RentScheduleJobResult? MultiRoomGuard(bool isMultiRoom) =>
            isMultiRoom ? new(RentScheduleJobOutcome.Skipped, MultiRoomInvoiceMath.NoScheduleMessage) : null;

        private static async Task<RentScheduleJobResult> NotScheduledAsync(SqlConnection conn, int bookingId, Microsoft.Extensions.Logging.ILogger log, CancellationToken ct)
        {
            var guard = MultiRoomGuard(await MultiRoomInvoiceRepository.IsMultiRoomAsync(conn, null, bookingId, ct));
            if (guard == null) return new(RentScheduleJobOutcome.NotScheduled);
            log.LogWarning("Booking {BookingId} has several rooms but no rent schedule rows; not invoiced.", bookingId);
            return guard;
        }

        public static async Task<RentScheduleJobResult> TryBillNextRowDetailedAsync(SqlConnection conn, string connectionString, IBookingScheduleService schedule,
            int bookingId, DateTime today, Microsoft.Extensions.Logging.ILogger log, CancellationToken ct, bool requireInvoicedMonth = false)
        {
            try
            {
                return await BillNextRowAsync(conn, connectionString, schedule, bookingId, today, log, ct, requireInvoicedMonth);
            }
            catch (BookingScheduleRuleException e)
            {
                // A multi-room booking before MRQ_41 / MRQ_42: refused with the message, never billed as one room (nor by the procedure).
                log.LogWarning("Booking {BookingId}: {Message}", bookingId, e.Message);
                return new(RentScheduleJobOutcome.Skipped, e.Message);
            }
        }

        private static async Task<RentScheduleJobResult> BillNextRowAsync(SqlConnection conn, string connectionString, IBookingScheduleService schedule,
            int bookingId, DateTime today, Microsoft.Extensions.Logging.ILogger log, CancellationToken ct, bool requireInvoicedMonth)
        {
            // Cheap look first (no lock for the many bookings without a table).
            if (!(await schedule.GetNextInvoiceSourceAsync(bookingId, ct)).HasSchedule) return await NotScheduledAsync(conn, bookingId, log, ct);

            await using var guard = await RentScheduleLock.AcquireAsync(connectionString, bookingId, 15000, ct);
            if (guard == null)
            {
                log.LogInformation("Booking {BookingId} is being billed from its rent schedule by another path. Skipping.", bookingId);
                return new(RentScheduleJobOutcome.Skipped, "This booking is being invoiced right now - try again in a moment.");
            }

            var (has, next) = await schedule.GetNextInvoiceSourceAsync(bookingId, ct);
            if (!has) return await NotScheduledAsync(conn, bookingId, log, ct);
            if (next == null)
            {
                log.LogInformation("Booking {BookingId}: every month of the rent schedule is invoiced.", bookingId);
                return new(RentScheduleJobOutcome.Skipped, "Every month of this booking's rent schedule is already invoiced; there is no further period to invoice.");
            }
            if (requireInvoicedMonth && !next.AnyRowInvoiced)
                return new(RentScheduleJobOutcome.Skipped, "Send the first invoice first: the rent schedule has no invoiced month yet.");

            var f = next.Figures;
            var b = next.Booking;

            // The period may already carry an invoice (a crash between the invoice and the row, an invoice made by hand): link it, never bill twice.
            using (var checkCmd = new SqlCommand("dbo.WN_Invoice_CheckExistingBillingPeriod", conn) { CommandType = CommandType.StoredProcedure })
            {
                checkCmd.Parameters.AddWithValue("@BookingId", bookingId);
                checkCmd.Parameters.AddWithValue("@BillingPeriodStart", f.PeriodStart);
                checkCmd.Parameters.AddWithValue("@BillingPeriodEnd", f.PeriodEnd);
                if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync(ct)) == 1)
                {
                    int? existing = await FindInvoiceForPeriodAsync(conn, bookingId, f.PeriodStart, f.PeriodEnd, ct);
                    if (existing != null)
                    {
                        await RentScheduleBookingRepository.MarkRowsInvoicedAsync(conn, null, bookingId, f.RowNos, existing.Value, ct);
                        if (next.Rooms != null) await MultiRoomInvoiceRepository.MarkRoomRowsInvoicedAsync(conn, null, bookingId, f.RowNos, existing.Value, ct);
                        log.LogInformation("Invoice {InvoiceId} already exists for booking {BookingId} period {Start:yyyy-MM-dd} to {End:yyyy-MM-dd}; linked to the rent schedule row.", existing, bookingId, f.PeriodStart, f.PeriodEnd);
                    }
                    return new(RentScheduleJobOutcome.Skipped, existing != null ? "This period was already invoiced; the invoice is now linked to the rent schedule." : "An invoice already exists for this period.", existing);
                }
            }

            string baseNumber = $"INV-REC-{bookingId}-{f.PeriodStart:yyyyMMdd}";
            string number = baseNumber;
            for (int seq = 2; await InvoiceNumberExistsAsync(conn, number, ct); seq++) number = $"{baseNumber}-R{seq}";
            var due = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
            string notes = $"Recurring Invoice for Period {f.PeriodStart:yyyy-MM-dd} to {f.PeriodEnd:yyyy-MM-dd}{RentScheduleInvoiceShape.CreditNote(f)}"
                + (next.Rooms != null ? $" - {next.Rooms.RoomsLabel}" : "");

            var invoiceOffer = RentScheduleInvoiceShape.InvoiceOffer(next);   // OFFER_02: read before the transaction opens (the snapshot is on the source)
            using var tx = conn.BeginTransaction();
            try
            {
                int invoiceId;
                string generatedNumber;
                using (var cmd = new SqlCommand("dbo.WN_Invoices_Insert", conn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    cmd.Parameters.AddWithValue("@UserId", b.UserId);
                    cmd.Parameters.AddWithValue("@BookingId", bookingId);
                    cmd.Parameters.AddWithValue("@InvoiceNumber", number);
                    cmd.Parameters.AddWithValue("@IssuedOn", today);
                    cmd.Parameters.AddWithValue("@DueOn", due);
                    cmd.Parameters.AddWithValue("@SubTotal", f.Rent);
                    cmd.Parameters.AddWithValue("@DiscountTotal", f.Discount);
                    cmd.Parameters.AddWithValue("@TaxTotal", f.Tax);
                    cmd.Parameters.AddWithValue("@GrandTotal", f.GrandTotal);
                    cmd.Parameters.AddWithValue("@PaidTotal", 0m);
                    cmd.Parameters.AddWithValue("@CurrencyCode", "PKR");
                    cmd.Parameters.AddWithValue("@Notes", notes);
                    cmd.Parameters.AddWithValue("@InvoiceTypeId", 2);   // Recurring/Advance, as WN_Invoice_CreateRecurring
                    cmd.Parameters.AddWithValue("@AdvanceRentMonths", f.Months);
                    cmd.Parameters.AddWithValue("@SecurityDepositMonths", 0);
                    cmd.Parameters.AddWithValue("@SecurityDepositAmount", f.Deposit);
                    cmd.Parameters.AddWithValue("@AccountsCoaId", (object?)(b.RentAccountId ?? 2852) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@BillingPeriodMonths", f.Months);
                    cmd.Parameters.AddWithValue("@BillingPeriodStart", f.PeriodStart);
                    cmd.Parameters.AddWithValue("@BillingPeriodEnd", f.PeriodEnd);
                    cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)b.AccountReceivableId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@RentAccountId", (object?)(b.RentAccountId ?? 2852) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)b.ServicesIncomeId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SalesTaxId", (object?)b.SalesTaxId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)b.SecurityReceivedId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@SyncCustomerVendor", true);
                    cmd.Parameters.AddWithValue("@RoomRentExclTax", f.RoomRentExclTax);
                    cmd.Parameters.AddWithValue("@ServiceCharges", f.ServiceCharge);
                    cmd.Parameters.AddWithValue("@TaxOnServiceCharges", f.Tax);
                    var pId = new SqlParameter("@InvoiceId", SqlDbType.Int) { Direction = ParameterDirection.Output };
                    var pNum = new SqlParameter("@GeneratedInvoiceNumber", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
                    cmd.Parameters.Add(pId);
                    cmd.Parameters.Add(pNum);
                    var rc = cmd.Parameters.Add("@RetVal", SqlDbType.Int);
                    rc.Direction = ParameterDirection.ReturnValue;
                    await cmd.ExecuteNonQueryAsync(ct);
                    if (rc.Value is int r && r != 0 || pId.Value is DBNull or null || Convert.ToInt32(pId.Value) <= 0)
                        throw new InvalidOperationException($"WN_Invoices_Insert failed to create the rent schedule invoice for booking {bookingId}.");
                    invoiceId = Convert.ToInt32(pId.Value);
                    generatedNumber = pNum.Value is string s ? s : number;
                }

                using (var st = new SqlCommand("UPDATE dbo.WN_Invoices SET ApprovalStatus = 'PendingApproval' WHERE Id = @id", conn, tx))
                {
                    st.Parameters.AddWithValue("@id", invoiceId);
                    await st.ExecuteNonQueryAsync(ct);
                }

                // OFFER_02: a month with an offer part marks its invoice with the offer columns (as WN_Invoice_CreateRecurring does); skipped before OFFER_01.
                if (invoiceOffer != null)
                    await OfferSnapshotStore.WriteAsync(conn, OfferEntity.Invoice, invoiceId, invoiceOffer, ct, tx);

                // Transfer credit (space transfer): already inside f (Discount, RentAfterDiscount, RoomRentExclTax, GrandTotal), so the header, the rent line and
                // the voucher (AR = GrandTotal = rent + service + tax + deposit) agree. Taken off the balance in THIS transaction; 0 rows = the balance changed, roll back.
                if (f.TransferCredit > 0m)
                {
                    if (!await TransferCreditStore.IsAvailableAsync(conn, tx, ct)
                        || await TransferCreditStore.ConsumeAsync(conn, tx, bookingId, f.TransferCredit, invoiceId, $"Applied to invoice {generatedNumber}", ct) == null)
                        throw new InvalidOperationException($"The transfer credit of booking {bookingId} changed meanwhile; nothing was billed.");
                    await TransferCreditStore.SetRowCreditsAsync(conn, tx, bookingId, TransferCreditMath.SplitOverRows(next.Rows, f.TransferCredit), ct);
                }

                short sort = 1;
                foreach (var line in RentScheduleInvoiceShape.JobLines(next, b.SpaceName))
                    await InsertLineAsync(conn, tx, invoiceId, line.ChargeTypeId, line.Description, line.Quantity, line.UnitPrice, sort++, ct, line.DiscountAmount, line.BookingDetailId);

                using (var upd = new SqlCommand("dbo.WN_UpdateInvoiceBreakdown", conn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    upd.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    upd.Parameters.AddWithValue("@SubTotal", f.Rent);
                    upd.Parameters.AddWithValue("@DiscountTotal", f.Discount);
                    upd.Parameters.AddWithValue("@TaxTotal", f.Tax);
                    upd.Parameters.AddWithValue("@GrandTotal", f.GrandTotal);
                    upd.Parameters.AddWithValue("@BillingPeriodStart", f.PeriodStart);
                    upd.Parameters.AddWithValue("@BillingPeriodEnd", f.PeriodEnd);
                    upd.Parameters.AddWithValue("@AdvanceRentMonths", f.Months);
                    upd.Parameters.AddWithValue("@SecurityDepositMonths", 0);
                    upd.Parameters.AddWithValue("@SecurityDepositAmount", f.Deposit);
                    upd.Parameters.AddWithValue("@RoomRentExclTax", f.RoomRentExclTax);
                    upd.Parameters.AddWithValue("@ServiceCharges", f.ServiceCharge);
                    upd.Parameters.AddWithValue("@TaxOnServiceCharges", f.Tax);
                    upd.Parameters.AddWithValue("@RentAccountId", (object?)(b.RentAccountId ?? 2852) ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@SecurityReceivedId", (object?)b.SecurityReceivedId ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@ServicesIncomeId", (object?)b.ServicesIncomeId ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@SalesTaxId", (object?)b.SalesTaxId ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@AccountReceivableId", (object?)b.AccountReceivableId ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@AccountsCoaId", (object?)(b.RentAccountId ?? 2852) ?? DBNull.Value);
                    upd.Parameters.AddWithValue("@DueOn", due);
                    await upd.ExecuteNonQueryAsync(ct);
                }

                if (f.Tax > 0)
                {
                    using var ens = new SqlCommand("dbo.WN_EnsureCustomerSTInvoice", conn, tx) { CommandType = CommandType.StoredProcedure };
                    ens.Parameters.AddWithValue("@InvoiceId", invoiceId);
                    ens.Parameters.AddWithValue("@PublicId", DBNull.Value);
                    ens.Parameters.AddWithValue("@STInvoiceNumber", generatedNumber.Replace("INV-", "ST-INV-"));
                    ens.Parameters.AddWithValue("@RoomRentAmount", f.RoomRentExclTax);
                    ens.Parameters.AddWithValue("@ServiceChargeAmount", f.ServiceCharge);
                    ens.Parameters.AddWithValue("@STTaxRate", b.TaxPercent);
                    ens.Parameters.AddWithValue("@SubTotal", f.ServiceCharge);
                    ens.Parameters.AddWithValue("@TaxAmount", f.Tax);
                    ens.Parameters.AddWithValue("@GrandTotal", f.ServiceCharge + f.Tax);
                    await ens.ExecuteNonQueryAsync(ct);
                }

                if (!await RentScheduleBookingRepository.MarkRowsInvoicedAsync(conn, tx, bookingId, f.RowNos, invoiceId, ct))
                    throw new InvalidOperationException($"The rent schedule rows of booking {bookingId} were invoiced meanwhile; nothing was billed.");
                if (next.Rooms != null)
                    await MultiRoomInvoiceRepository.MarkRoomRowsInvoicedAsync(conn, tx, bookingId, f.RowNos, invoiceId, ct);

                await tx.CommitAsync(ct);
                log.LogInformation("Generated rent schedule invoice {InvoiceNo} (ID: {InvoiceId}) for Booking {BookingId}, rows {Rows}. Total: PKR {Total}.", generatedNumber, invoiceId, bookingId, string.Join(",", f.RowNos), f.GrandTotal);
                return new(RentScheduleJobOutcome.Billed, null, invoiceId, generatedNumber, f.GrandTotal, f.PeriodStart, f.PeriodEnd);
            }
            catch
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
                throw;
            }
        }

        private static async Task InsertLineAsync(SqlConnection conn, SqlTransaction tx, int invoiceId, byte chargeTypeId, string description, decimal qty, decimal unitPrice, short sort, CancellationToken ct,
            decimal discountAmount = 0m, int? bookingDetailId = null)
        {
            using var cmd = new SqlCommand("dbo.WN_InsertInvoiceLine", conn, tx) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            cmd.Parameters.AddWithValue("@ChargeTypeId", chargeTypeId);
            cmd.Parameters.AddWithValue("@Description", description);
            cmd.Parameters.AddWithValue("@Quantity", qty);
            cmd.Parameters.AddWithValue("@UnitPrice", unitPrice);
            cmd.Parameters.AddWithValue("@DiscountAmount", discountAmount);
            cmd.Parameters.AddWithValue("@TaxRate", 0m);
            cmd.Parameters.AddWithValue("@SortOrder", sort);
            if (bookingDetailId != null) cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId.Value);   // multi-room room line only (MRQ_42)
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static async Task<bool> InvoiceNumberExistsAsync(SqlConnection conn, string number, CancellationToken ct)
        {
            using var cmd = new SqlCommand("SELECT COUNT(1) FROM dbo.WN_Invoices WITH (NOLOCK) WHERE InvoiceNumber = @n", conn);
            cmd.Parameters.AddWithValue("@n", number);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
        }

        private static async Task<int?> FindInvoiceForPeriodAsync(SqlConnection conn, int bookingId, DateTime start, DateTime end, CancellationToken ct)
        {
            // Combined invoice (CMB_02): by booking through the view, so a combined invoice counts for each booking's own months.
            string source = await InvoiceCoverageSql.SourceAsync(conn, ct);
            using var cmd = new SqlCommand($@"SELECT TOP 1 i.Id FROM {source} i WITH (NOLOCK)
                WHERE i.BookingId = @b AND CAST(i.BillingPeriodStart AS DATE) = @s AND CAST(i.BillingPeriodEnd AS DATE) = @e
                  AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
                ORDER BY i.Id DESC", conn);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.Add("@s", SqlDbType.Date).Value = start.Date;
            cmd.Parameters.Add("@e", SqlDbType.Date).Value = end.Date;
            var v = await cmd.ExecuteScalarAsync(ct);
            return v is null or DBNull ? null : Convert.ToInt32(v);
        }
    }
}
