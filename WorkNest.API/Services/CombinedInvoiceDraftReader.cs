using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using WorkNest.Infrastructure.ExternalServices.Pdf;

namespace WorkNest.API.Services
{
    /// <summary>A one-time discount waiting for a booking's month, with the booking facts the amount is worked out from.</summary>
    public sealed record DraftOneTimeDiscount(string AppliesTo, DateTime? TargetMonth, string DiscountType, decimal DiscountValue, string? Reason,
        DateTime? BookingStartOn, decimal BookingMonthlyRent);

    /// <summary>The reads of the draft combined invoice that no existing service gives. Every method only reads.</summary>
    public interface ICombinedInvoiceDraftReader
    {
        /// <summary>The customer and company block of the invoice PDF, from the latest-read invoice of the first of these bookings that has one.</summary>
        Task<StatementInvoicePdfDto?> GetHeaderAsync(IReadOnlyList<int> bookingIds, CancellationToken ct = default);

        /// <summary>The booking's withholding-tax rate when it sends WHT invoices (as WN_Invoices_Insert reads it); null otherwise.</summary>
        Task<decimal?> GetWhtRateAsync(int bookingId, CancellationToken ct = default);

        Task<bool> IsPeriodInvoicedAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default);

        /// <summary>The waiting one-time discounts, the one generation would take first.</summary>
        Task<IReadOnlyList<DraftOneTimeDiscount>> GetOneTimeDiscountsAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default);
    }

    public sealed class CombinedInvoiceDraftReader : ICombinedInvoiceDraftReader
    {
        private readonly string _connectionString;

        public CombinedInvoiceDraftReader(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            return c;
        }

        public async Task<StatementInvoicePdfDto?> GetHeaderAsync(IReadOnlyList<int> bookingIds, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            foreach (int bookingId in bookingIds)
            {
                int invoiceId;
                await using (var find = new SqlCommand("dbo.WN_GetInvoiceByBookingId", c) { CommandType = CommandType.StoredProcedure })
                {
                    find.Parameters.AddWithValue("@BookingId", bookingId);
                    if (await find.ExecuteScalarAsync(ct) is not int id) continue;
                    invoiceId = id;
                }
                await using var cmd = new SqlCommand("dbo.WN_GetStatementInvoicePdfData", c) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) continue;
                string S(string name) => r[name] is DBNull ? "" : Convert.ToString(r[name], CultureInfo.InvariantCulture) ?? "";
                return new StatementInvoicePdfDto
                {
                    AccountName = S("AccountName"), AttnName = S("AttnName"), BillingAddress = S("BillingAddress"), AccountNumber = S("AccountNumber"),
                    SntnNtnNic = S("SntnNtnNic"), CenterName = S("CenterName"), VendorLegalName = S("VendorLegalName"), VendorAddress = S("VendorAddress"),
                    VendorPhone = S("VendorPhone"), VendorFax = S("VendorFax"), VendorNtn = S("VendorNtn"), CurrencyCode = S("CurrencyCode"),
                    WithholdingTaxRate = r["WithholdingTaxRate"] is DBNull ? 15m : Convert.ToDecimal(r["WithholdingTaxRate"], CultureInfo.InvariantCulture),
                    LocationId = r["LocationId"] is DBNull ? null : Convert.ToInt32(r["LocationId"], CultureInfo.InvariantCulture)
                };
            }
            return null;
        }

        public async Task<decimal?> GetWhtRateAsync(int bookingId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(
                "SELECT dbo.WN_WHTaxRate_Resolve(WHTaxId) FROM dbo.WN_Bookings WHERE Id = @b AND ISNULL(SendWHTInvoice, 0) = 1", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            var v = await cmd.ExecuteScalarAsync(ct);
            return v is null or DBNull ? null : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        }

        public async Task<bool> IsPeriodInvoicedAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand("dbo.WN_Invoice_CheckExistingBillingPeriod", c) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            cmd.Parameters.AddWithValue("@BillingPeriodStart", start);
            cmd.Parameters.AddWithValue("@BillingPeriodEnd", end);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<IReadOnlyList<DraftOneTimeDiscount>> GetOneTimeDiscountsAsync(int bookingId, DateTime start, DateTime end, CancellationToken ct = default)
        {
            var list = new List<DraftOneTimeDiscount>();
            await using var c = await OpenAsync(ct);
            // CMB_67's function; before it runs, generation bills a booking with a discount on its own and none is shown here.
            await using (var has = new SqlCommand("SELECT OBJECT_ID(N'dbo.WN_CombinedInvoice_PendingOneTimeDiscounts')", c))
                if (await has.ExecuteScalarAsync(ct) is null or DBNull) return list;
            // The booking's start and monthly rent as WN_CombinedInvoice_ClaimOneTimeDiscount reads them.
            await using var cmd = new SqlCommand(@"SELECT p.AppliesTo, p.TargetMonth, p.DiscountType, p.DiscountValue, p.Reason, b.StartOn,
                    COALESCE(NULLIF(b.MonthlyRent, 0), NULLIF(q.MonthlyBasePrice, 0), NULLIF(b.MonthlyBasePrice, 0),
                        CASE WHEN ISNULL(b.BillingPeriodMonths, 0) > 0 AND ISNULL(b.SubtotalAmount, 0) > 0
                             THEN ROUND(b.SubtotalAmount / b.BillingPeriodMonths, 2) ELSE NULLIF(b.SubtotalAmount, 0) END,
                        NULLIF(b.TotalAmount, 0), 0) AS MonthlyRent
                FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(@b, @s, @e) p
                CROSS JOIN dbo.WN_Bookings b
                OUTER APPLY (SELECT TOP 1 MonthlyBasePrice FROM dbo.WN_Quotations WHERE BookingId = b.Id) q
                WHERE b.Id = @b
                ORDER BY p.Pick", c);
            cmd.Parameters.AddWithValue("@b", bookingId);
            cmd.Parameters.Add("@s", SqlDbType.Date).Value = start.Date;
            cmd.Parameters.Add("@e", SqlDbType.Date).Value = end.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                list.Add(new DraftOneTimeDiscount(
                    r.GetString(0), r.IsDBNull(1) ? null : r.GetDateTime(1), r.GetString(2), r.GetDecimal(3), r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : Convert.ToDateTime(r.GetValue(5), CultureInfo.InvariantCulture),
                    r.IsDBNull(6) ? 0m : Convert.ToDecimal(r.GetValue(6), CultureInfo.InvariantCulture)));
            return list;
        }
    }
}
