using WorkNest.Application.Helpers;
using Microsoft.AspNetCore.Mvc;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Services.BookingSchedules;
using WorkNest.Infrastructure.Repositories;

namespace WorkNest.API.Controllers
{
    /// <summary>
    /// Rent schedule (CQ_01): a booking that has WN_BookingSchedule rows is invoiced from them. The first invoice takes the rows of the first-invoice
    /// period, "generate next invoice" the next un-invoiced row; both through the existing CreateCustomInvoice, and the invoice is stored on the rows
    /// under a per-booking lock (<see cref="RentScheduleLock"/>) so a row is never billed twice. A booking without rows (or before CQ_01) takes the old code, untouched.
    /// </summary>
    public partial class InvoiceController
    {
        private IBookingScheduleService? ScheduleService => HttpContext?.RequestServices.GetService<IBookingScheduleService>();

        /// <summary>
        /// The answer of either manual button when it made a combined invoice (Tasks/combined_invoice_build_plan.md 2.7): the fields both buttons answer
        /// with, plus isCombined and combinedBookingIds. The invoice waits in the approval queue: never approved or e-mailed by the button.
        /// </summary>
        private static object CombinedInvoiceAnswer(int? invoiceId, string? invoiceNumber, decimal total, DateTime? start, DateTime? end,
            IReadOnlyList<int> bookingIds, string message) => new
        {
            isSuccessful = true,
            alreadyExisted = false,
            invoiceId,
            invoiceNumber,
            grandTotal = total,
            totalAmount = total,
            billingPeriodStart = start,
            billingPeriodEnd = end,
            approvalStatus = "PendingApproval",
            emailSent = false,
            isCombined = true,
            combinedBookingIds = bookingIds,
            message
        };

        /// <summary>
        /// "Generate next invoice" (2.7): the combined invoice first, under the button's per-booking lock. Null when the booking does not combine
        /// (or the combined invoice failed, rolled back and logged): the booking is then billed on its own, as before. A held lock answers 409.
        /// Like the rent-schedule path it bills the next month, so pressing again bills the following month, as for any booking.
        /// </summary>
        private async Task<IActionResult?> TryGenerateNextCombinedAsync(int bookingId)
        {
            var builder = HttpContext?.RequestServices.GetService<ICombinedInvoiceBuilder>();
            if (builder == null) return null;
            var r = await builder.TryBillAsync(bookingId, _clock.Today, CombinedBillMode.NextMonth, null, HttpContext?.RequestAborted ?? default);
            switch (r.Outcome)
            {
                case CombinedBillOutcome.Billed:
                    return Ok(CombinedInvoiceAnswer(r.InvoiceId, r.InvoiceNumber, r.Total, r.PeriodStart, r.PeriodEnd, r.BookingIds, CombinedInvoiceBuilder.CreatedMessage(r)));
                case CombinedBillOutcome.Skipped:
                    return Conflict(new { isSuccessful = false, message = r.Message });
                case CombinedBillOutcome.Failed:
                    HttpContext?.RequestServices.GetService<ILogger<InvoiceController>>()?
                        .LogWarning("Booking {BookingId}: the combined invoice failed ({Message}); billing the booking on its own.", bookingId, r.Message);
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>The rows of the first invoice, or null (no table / meeting room / nothing to take): the old calculation stands.</summary>
        private async Task<ScheduleInvoiceSource?> TryScheduleFirstInvoiceAsync(int bookingId, bool isMeetingRoom)
        {
            if (isMeetingRoom) return null;
            var svc = ScheduleService;
            return svc == null ? null : await svc.GetFirstInvoiceSourceAsync(bookingId);
        }

        /// <summary>CreateCustomInvoice for a first invoice made from rows: under the lock, after checking the rows are still the ones it was figured from, then the rows get the invoice.</summary>
        private async Task<IActionResult> CreateFirstInvoiceFromScheduleAsync(CreateCustomInvoiceDto dto, int bookingId, ScheduleInvoiceSource src)
        {
            var svc = ScheduleService!;
            await using var guard = await RentScheduleLock.AcquireAsync(GetConnectionString(), bookingId);
            if (guard == null)
                return Conflict(new { isSuccessful = false, message = "This booking is already being invoiced - try again in a moment." });
            var fresh = await svc.GetFirstInvoiceSourceAsync(bookingId);
            if (fresh == null || !fresh.Figures.RowNos.SequenceEqual(src.Figures.RowNos) || fresh.Figures.GrandTotal != src.Figures.GrandTotal)
                return Conflict(new { isSuccessful = false, message = "The rent schedule changed while the invoice was being prepared. Open the first invoice again." });
            return await CreateAndLinkAsync(svc, dto, bookingId, src);
        }

        /// <summary>
        /// Creates the invoice and stores it on the rows. If the period already has a live invoice (an earlier create whose link failed) that invoice is
        /// linked instead and nothing is created. If the link fails after the create it is retried through the period lookup; if that fails too the
        /// answer is an error (500), never a 200 that would let the next call bill the month again.
        /// </summary>
        private async Task<IActionResult> CreateAndLinkAsync(IBookingScheduleService svc, CreateCustomInvoiceDto dto, int bookingId, ScheduleInvoiceSource src)
        {
            var f = src.Figures;
            var existing = await svc.FindLiveInvoiceForPeriodAsync(bookingId, f.PeriodStart, f.PeriodEnd);
            if (existing != null)
            {
                if (!await svc.MarkInvoicedAsync(bookingId, f.RowNos, existing.Value))
                    return StatusCode(500, new { isSuccessful = false, message = $"Invoice {existing} already covers this period but could not be linked to the rent schedule. Nothing new was created." });
                return Ok(new { isSuccessful = true, message = "This period was already invoiced; the invoice is now linked to the rent schedule.", invoiceId = existing.Value });
            }

            // Transfer credit (space transfer): the figures (and so the dto) already have it taken off. CreateCustomInvoice runs its own transaction inside
            // WN_CreateCustomInvoice, so the credit is reserved first (guarded UPDATE + movement row) and handed back if no invoice comes out; never spent twice.
            int? creditMovementId = null;
            if (f.TransferCredit > 0m)
            {
                try
                {
                    await using var cc = new Microsoft.Data.SqlClient.SqlConnection(GetConnectionString());
                    await cc.OpenAsync();
                    if (!await TransferCreditStore.IsAvailableAsync(cc, null)
                        || (creditMovementId = await TransferCreditStore.ConsumeAsync(cc, null, bookingId, f.TransferCredit, null, "Reserved for the invoice being created")) == null)
                        return Conflict(new { isSuccessful = false, message = "The booking's transfer credit changed while the invoice was being prepared. Open the invoice again." });
                }
                catch (Exception ex)
                {
                    return StatusCode(500, new { isSuccessful = false, message = $"The transfer credit could not be reserved: {ClientError.Message(ex)}" });
                }
            }

            IActionResult result;
            int? invoiceId;
            try
            {
                result = await CreateCustomInvoice(dto);
                invoiceId = RentScheduleInvoiceShape.InvoiceIdOf(result);
            }
            catch
            {
                await ReleaseCreditAsync(bookingId, f, creditMovementId);
                throw;
            }
            if (invoiceId == null)
            {
                await ReleaseCreditAsync(bookingId, f, creditMovementId);
                return result;
            }
            if (creditMovementId != null)
            {
                try
                {
                    await using var cc = new Microsoft.Data.SqlClient.SqlConnection(GetConnectionString());
                    await cc.OpenAsync();
                    await TransferCreditStore.LinkMovementAsync(cc, null, creditMovementId.Value, invoiceId.Value);
                    await TransferCreditStore.SetRowCreditsAsync(cc, null, bookingId, TransferCreditMath.SplitOverRows(src.Rows, f.TransferCredit));
                }
                catch (Exception ex) { Console.WriteLine($"[RentSchedule] transfer credit link failed: {ex.Message}"); }
            }
            bool linked = false;
            try { linked = await svc.MarkInvoicedAsync(bookingId, f.RowNos, invoiceId.Value); } catch (Exception ex) { Console.WriteLine($"[RentSchedule] link failed: {ex.Message}"); }
            if (!linked)
            {
                try
                {
                    var found = await svc.FindLiveInvoiceForPeriodAsync(bookingId, f.PeriodStart, f.PeriodEnd) ?? invoiceId;
                    linked = await svc.MarkInvoicedAsync(bookingId, f.RowNos, found.Value);
                }
                catch (Exception ex) { Console.WriteLine($"[RentSchedule] link retry failed: {ex.Message}"); }
            }
            if (!linked)
                return StatusCode(500, new { isSuccessful = false, invoiceId = invoiceId.Value,
                    message = $"Invoice {invoiceId} was created but could not be linked to the rent schedule rows. Do not create it again: calling generate next invoice again links it." });
            return result;
        }

        private async Task ReleaseCreditAsync(int bookingId, ScheduleInvoiceFigures f, int? movementId)
        {
            if (movementId == null) return;
            try
            {
                await using var cc = new Microsoft.Data.SqlClient.SqlConnection(GetConnectionString());
                await cc.OpenAsync();
                await TransferCreditStore.ReleaseAsync(cc, null, bookingId, f.TransferCredit, movementId.Value);
            }
            catch (Exception ex) { Console.WriteLine($"[RentSchedule] transfer credit release failed (movement {movementId}): {ex.Message}"); }
        }

        /// <summary>
        /// "Generate next invoice" for a booking with a table: the next un-invoiced row. Null = the booking has no table (the old code runs);
        /// otherwise the answer of CreateCustomInvoice, or a 400 when there is nothing to bill.
        /// </summary>
        private async Task<IActionResult?> TryGenerateNextFromScheduleAsync(int bookingId, int userId, string spaceName, int secMonths)
        {
            try
            {
                return await GenerateNextFromScheduleAsync(bookingId, userId, spaceName, secMonths);
            }
            catch (BookingScheduleRuleException e)
            {
                return BadRequest(new { isSuccessful = false, message = e.Message });   // multi-room before MRQ_41 / MRQ_42
            }
        }

        /// <summary>A multi-room booking without rows never takes the old single-line code: a 400 with <see cref="MultiRoomInvoiceMath.NoScheduleMessage"/>. Null otherwise.</summary>
        private async Task<IActionResult?> MultiRoomWithoutRowsAsync(int bookingId)
        {
            await using var c = new Microsoft.Data.SqlClient.SqlConnection(GetConnectionString());
            await c.OpenAsync();
            return await MultiRoomInvoiceRepository.IsMultiRoomAsync(c, null, bookingId)
                ? BadRequest(new { isSuccessful = false, message = MultiRoomInvoiceMath.NoScheduleMessage })
                : null;
        }

        private async Task<IActionResult?> GenerateNextFromScheduleAsync(int bookingId, int userId, string spaceName, int secMonths)
        {
            var svc = ScheduleService;
            if (svc == null) return null;
            if (!(await svc.GetNextInvoiceSourceAsync(bookingId)).HasSchedule) return await MultiRoomWithoutRowsAsync(bookingId);   // no lock for the many bookings without a table
            await using var guard = await RentScheduleLock.AcquireAsync(GetConnectionString(), bookingId);
            if (guard == null)
                return Conflict(new { isSuccessful = false, message = "The next invoice for this booking is already being created - try again in a moment." });
            var (has, next) = await svc.GetNextInvoiceSourceAsync(bookingId);
            if (!has) return await MultiRoomWithoutRowsAsync(bookingId);
            if (next == null)
                return BadRequest(new { isSuccessful = false, message = "Every month of this booking's rent schedule is already invoiced; there is no further period to invoice." });
            if (!next.AnyRowInvoiced)
                return BadRequest(new { isSuccessful = false, message = "Send the first invoice first: the rent schedule has no invoiced month yet." });
            var dto = RentScheduleInvoiceShape.NextInvoiceDto(next, bookingId, userId, spaceName, secMonths, _clock.Today, InvoiceDueDays);
            return await CreateAndLinkAsync(svc, dto, bookingId, next);
        }
    }
}
