using Microsoft.Data.SqlClient;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Where to read "which invoices cover this booking" from (combined invoice, Database/CombinedInvoice/CMB_02_view).
    /// A combined invoice covers several bookings: dbo.WN_vw_InvoiceBookings has one row per (invoice, booking it covers), with
    /// that booking's own months in BillingPeriodStart / BillingPeriodEnd and every other column of dbo.WN_Invoices unchanged.
    /// So a query that asks by booking only swaps its FROM, using <see cref="SourceAsync"/>.
    /// Before CMB_02 has run the view is missing and the answer is dbo.WN_Invoices, exactly as before. A yes is kept for the life of
    /// the process; a no is asked again every minute (as MultiRoomInvoiceRepository.IsSetUpAsync).
    /// Never use the view for a query that is not asked by booking: it lists a combined invoice once per booking on it.
    /// </summary>
    public static class InvoiceCoverageSql
    {
        public const string View = "dbo.WN_vw_InvoiceBookings";
        public const string Table = "dbo.WN_Invoices";

        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile bool _hasView;
        private static long _lastCheckTicks;

        /// <summary>The source to read invoices by booking from: <see cref="View"/> when CMB_02 has run, otherwise <see cref="Table"/>.</summary>
        public static async Task<string> SourceAsync(SqlConnection connection, CancellationToken ct = default, SqlTransaction? transaction = null)
            => await HasViewAsync(connection, ct, transaction) ? View : Table;

        /// <summary>True when dbo.WN_vw_InvoiceBookings exists (CMB_02 has run), so combined invoices can be read by booking.</summary>
        public static async Task<bool> HasViewAsync(SqlConnection connection, CancellationToken ct = default, SqlTransaction? transaction = null)
        {
            if (_hasView) return true;
            long last = Interlocked.Read(ref _lastCheckTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < RecheckEvery.Ticks) return false;
            await using var cmd = new SqlCommand(
                "SELECT CASE WHEN OBJECT_ID(N'dbo.WN_vw_InvoiceBookings', N'V') IS NOT NULL THEN 1 ELSE 0 END", connection, transaction)
            { CommandTimeout = 30 };
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
            if (ok) _hasView = true; else Interlocked.Exchange(ref _lastCheckTicks, DateTime.UtcNow.Ticks);
            return ok;
        }
    }
}
