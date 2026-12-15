using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using WorkNest.Infrastructure.ExternalServices.Pdf;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>One booking of a combined invoice, as dbo.WN_InvoiceBookings_GetByInvoice (CMB_45) returns it.</summary>
    public sealed record InvoiceBookingOnInvoice(int BookingId, int SortOrder, DateTime? PeriodStart, DateTime? PeriodEnd, string SpaceName, decimal Total);

    /// <summary>The bookings of one invoice and, line by line in the PDF's order, the booking each line bills.</summary>
    public sealed record InvoiceBookingsOnInvoice(IReadOnlyList<InvoiceBookingOnInvoice> Bookings, IReadOnlyList<int?> LineBookingIds)
    {
        public static readonly InvoiceBookingsOnInvoice None = new(Array.Empty<InvoiceBookingOnInvoice>(), Array.Empty<int?>());
        public bool IsCombined => Bookings.Count >= 2;
    }

    /// <summary>
    /// Reads the bookings of a combined invoice for its PDF and e-mail (Tasks/combined_invoice_build_plan.md 3.2 and 3.3), used by
    /// both PDF builders (InvoiceController and InvoiceDeliveryRetryService) so they stay the same. Before CMB_45 runs, or for an
    /// invoice that is not combined, it gives nothing, and the PDF and e-mail are exactly as before.
    /// </summary>
    public static class InvoiceBookingsReader
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _setUp;
        private static long _lastCheckTicks;

        private static async Task<bool> IsSetUpAsync(SqlConnection c, CancellationToken ct)
        {
            if (_setUp) return true;
            if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastCheckTicks) < RecheckEvery.Ticks) return false;
            await using var cmd = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_InvoiceBookings_GetByInvoice', N'P') IS NOT NULL THEN 1 ELSE 0 END", c)
                { CommandTimeout = CommandTimeoutSeconds };
            _setUp = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return _setUp;
        }

        /// <summary>The invoice's bookings and its lines' bookings; <see cref="InvoiceBookingsOnInvoice.None"/> before CMB_45 runs.</summary>
        public static async Task<InvoiceBookingsOnInvoice> ReadAsync(SqlConnection c, int invoiceId, CancellationToken ct = default)
        {
            if (!await IsSetUpAsync(c, ct)) return InvoiceBookingsOnInvoice.None;
            await using var cmd = new SqlCommand("dbo.WN_InvoiceBookings_GetByInvoice", c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            var bookings = new List<InvoiceBookingOnInvoice>();
            var lines = new List<int?>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                bookings.Add(new InvoiceBookingOnInvoice(
                    Convert.ToInt32(r["BookingId"], CultureInfo.InvariantCulture),
                    r["SortOrder"] is DBNull ? 0 : Convert.ToInt32(r["SortOrder"], CultureInfo.InvariantCulture),
                    r["PeriodStart"] is DBNull ? null : Convert.ToDateTime(r["PeriodStart"], CultureInfo.InvariantCulture),
                    r["PeriodEnd"] is DBNull ? null : Convert.ToDateTime(r["PeriodEnd"], CultureInfo.InvariantCulture),
                    r["SpaceName"] is DBNull ? "" : Convert.ToString(r["SpaceName"], CultureInfo.InvariantCulture) ?? "",
                    r["Total"] is DBNull ? 0m : Convert.ToDecimal(r["Total"], CultureInfo.InvariantCulture)));
            }
            if (await r.NextResultAsync(ct))
                while (await r.ReadAsync(ct))
                    lines.Add(r[0] is DBNull ? null : Convert.ToInt32(r[0], CultureInfo.InvariantCulture));
            return new InvoiceBookingsOnInvoice(bookings, lines);
        }

        /// <summary>
        /// Puts the bookings of a combined invoice on its PDF data: a section per booking, and each line's booking. The PDF builders
        /// read the lines in the same order as CMB_45 (SortOrder, Id), so they pair by position. If the counts do not fit (the
        /// builder has fewer lines than the invoice), nothing is set and the PDF prints as an ordinary invoice: never a wrong section.
        /// An invoice that is not combined is left exactly as it is.
        /// </summary>
        public static void ApplyTo(StatementInvoicePdfDto dto, InvoiceBookingsOnInvoice read)
        {
            if (!read.IsCombined || dto.LineItems == null || dto.LineItems.Count < read.LineBookingIds.Count) return;
            for (int i = 0; i < read.LineBookingIds.Count; i++) dto.LineItems[i].BookingId = read.LineBookingIds[i];
            dto.Sections = read.Bookings.Select(b => new StatementInvoiceSectionDto
            {
                BookingId = b.BookingId, SpaceName = b.SpaceName, PeriodStart = b.PeriodStart, PeriodEnd = b.PeriodEnd
            }).ToList();
        }

        /// <summary>The spaces of a combined invoice with their booking numbers, in the invoice's order: "Office 345 (#592), Office 343 (#598)".</summary>
        public static string SpacesLabel(IEnumerable<InvoiceBookingOnInvoice> bookings) =>
            string.Join(", ", bookings.Select(b => $"{(string.IsNullOrWhiteSpace(b.SpaceName) ? "Space" : b.SpaceName.Trim())} (#{b.BookingId})"));

        /// <summary>
        /// The space name for an invoice's e-mail (step 3.3), one helper for InvoiceController.SendInvoiceEmailCoreAsync and
        /// InvoiceDeliveryRetryService: a combined invoice names every booking's space with its number; a multi-room invoice names every
        /// room (<see cref="MultiRoomInvoiceRepository.RoomsLabelForInvoiceAsync"/>, as before); any other invoice gets null, and the
        /// caller keeps the space name it read. If the combined read fails, the multi-room answer is used: the e-mail still goes.
        /// </summary>
        public static async Task<string?> SpacesLabelForInvoiceAsync(SqlConnection c, int invoiceId, CancellationToken ct = default)
        {
            try
            {
                var read = await ReadAsync(c, invoiceId, ct);
                if (read.IsCombined) return SpacesLabel(read.Bookings);
            }
            catch (SqlException) { }
            return await MultiRoomInvoiceRepository.RoomsLabelForInvoiceAsync(c, invoiceId, ct);
        }

        /// <summary>Reads and applies in one step, for the PDF builders.</summary>
        public static async Task AddSectionsAsync(SqlConnection c, int invoiceId, StatementInvoicePdfDto dto, CancellationToken ct = default)
            => ApplyTo(dto, await ReadAsync(c, invoiceId, ct));
    }
}
