using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Lists;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// The read-only LST_01 list procedures (script LST_01_list_filters): dbo.WN_Bookings_GetListFiltered,
    /// dbo.WN_Quotations_GetListFiltered, dbo.WN_GetInvoicesListFiltered, dbo.WN_Payments_GetListFiltered,
    /// dbo.WN_Customers_GetListFiltered and dbo.WN_ListStatusOptions_Get. Rows are read like DbRepository reads the old
    /// list procedures (DBNull = null, UTC audit columns marked UTC), so the JSON is the same. SQL errors 2812 / 8144 /
    /// 8145 (procedure missing, parameters unknown) mean LST_01 has not run: <see cref="ListFiltersDatabaseUpdateMissingException"/>.
    /// GetInvoicesUnfilteredAsync reads the old dbo.WN_GetInvoicesList (the invoices fallback before LST_01).
    /// </summary>
    public class ListFilterRepository : IListFilterRepository
    {
        private readonly string _connectionString;

        public ListFilterRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        public Task<(List<IDictionary<string, object?>> Rows, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId, string? statusIds, ListDateRange startDate) =>
            ReadPageAsync("dbo.WN_Bookings_GetListFiltered", p =>
            {
                Paging(p, page, limit);
                p.Add("@Search", SqlDbType.NVarChar, 255).Value = (object?)search ?? DBNull.Value;
                p.Add("@LocationId", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
                p.Add("@StatusIds", SqlDbType.NVarChar, 400).Value = (object?)statusIds ?? DBNull.Value;
                Dates(p, startDate);
            });

        public Task<(List<IDictionary<string, object?>> Rows, int Total)> GetQuotationsAsync(int page, int limit, string? search, int? locationId, string? status, ListDateRange quotationDate) =>
            ReadPageAsync("dbo.WN_Quotations_GetListFiltered", p =>
            {
                Paging(p, page, limit);
                p.Add("@Search", SqlDbType.NVarChar, 100).Value = (object?)search ?? DBNull.Value;
                p.Add("@LocationId", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
                p.Add("@Status", SqlDbType.NVarChar, 50).Value = (object?)status ?? DBNull.Value;
                Dates(p, quotationDate);
            });

        public Task<(List<IDictionary<string, object?>> Rows, int Total)> GetInvoicesAsync(int page, int limit, string? search, int? typeId, int? locationId, string? status, DateTime today, ListDateRange issueDate, bool byRentPeriod = false) =>
            ReadPageAsync("dbo.WN_GetInvoicesListFiltered", p =>
            {
                Paging(p, page, limit);
                p.Add("@Search", SqlDbType.NVarChar, 200).Value = (object?)search ?? DBNull.Value;
                p.Add("@TypeId", SqlDbType.Int).Value = (object?)typeId ?? DBNull.Value;
                p.Add("@LocationId", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
                p.Add("@Status", SqlDbType.NVarChar, 50).Value = (object?)status ?? DBNull.Value;
                p.Add("@Today", SqlDbType.Date).Value = today.Date;
                Dates(p, issueDate);
                if (byRentPeriod) p.Add("@DateBasis", SqlDbType.VarChar, 10).Value = "period";   // LST_03 only (checked by the caller)
            });

        public Task<(List<IDictionary<string, object?>> Rows, int Total)> GetPaymentsAsync(int page, int limit, string? search, string? locationIds, int? statusId, ListDateRange paymentDateUtc, string? methodCode = null, bool includeReceipts = false) =>
            ReadPageAsync("dbo.WN_Payments_GetListFiltered", p =>
            {
                Paging(p, page, limit);
                p.Add("@Search", SqlDbType.NVarChar, 255).Value = (object?)search ?? DBNull.Value;
                p.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                p.Add("@StatusId", SqlDbType.Int).Value = (object?)statusId ?? DBNull.Value;
                Dates(p, paymentDateUtc);
                // PAY_03: sent only when a method is picked, so the list works before PAY_03 has run.
                if (!string.IsNullOrWhiteSpace(methodCode)) p.Add("@PaymentMethodCode", SqlDbType.NVarChar, 60).Value = methodCode.Trim();
                // PAY_04: sent only once it is installed (the caller checks), so the list works before PAY_04 has run.
                if (includeReceipts) p.Add("@IncludeReceipts", SqlDbType.Bit).Value = true;
            });

        public async Task<List<ListStatusOption>> GetPaymentMethodOptionsAsync()
        {
            try
            {
                var (rows, _) = await ReadPageAsync("dbo.WN_PaymentMethods_GetList", _ => { });
                return rows
                    .Select(r => new ListStatusOption
                    {
                        Value = Convert.ToString(r.TryGetValue("Code", out var v) ? v : null)?.Trim() ?? "",
                        Label = Convert.ToString(r.TryGetValue("Label", out var l) ? l : null)?.Trim() ?? ""
                    })
                    .Where(o => o.Value.Length > 0 && o.Label.Length > 0)
                    .ToList();
            }
            catch (Exception) { return new List<ListStatusOption>(); }   // before PAY_03: no Method filter
        }

        public async Task<List<ListStatusOption>> GetPaymentMethodFormOptionsAsync()
        {
            try
            {
                var (rows, _) = await ReadPageAsync("dbo.WN_PaymentMethods_GetList", _ => { });
                return rows
                    .Where(r => !r.TryGetValue("IsActive", out var a) || a == null || a is DBNull || Convert.ToBoolean(a))
                    .Select(r => new ListStatusOption
                    {
                        Value = Convert.ToString(r.TryGetValue("Code", out var v) ? v : null)?.Trim() ?? "",
                        Label = Convert.ToString(r.TryGetValue("Label", out var l) ? l : null)?.Trim() ?? ""
                    })
                    // 1Bill payments arrive from the 1Bill feed only; nobody records them by hand.
                    .Where(o => o.Value.Length > 0 && o.Label.Length > 0 && !string.Equals(o.Value, "OneBill", StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception) { return new List<ListStatusOption>(); }   // before PAY_03: the forms keep their own list
        }

        public Task<(List<IDictionary<string, object?>> Rows, int Total)> GetCustomersAsync(int page, int limit, string? search, string? locationIds, bool? isActive, ListDateRange createdUtc) =>
            ReadPageAsync("dbo.WN_Customers_GetListFiltered", p =>
            {
                Paging(p, page, limit);
                p.Add("@Search", SqlDbType.NVarChar, 255).Value = (object?)search ?? DBNull.Value;
                p.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                p.Add("@IsActive", SqlDbType.Bit).Value = (object?)isActive ?? DBNull.Value;
                Dates(p, createdUtc);
            });

        public async Task<List<ListStatusOption>> GetStatusOptionsAsync(string list, DateTime today)
        {
            var (rows, _) = await ReadPageAsync("dbo.WN_ListStatusOptions_Get", p =>
            {
                p.Add("@List", SqlDbType.NVarChar, 20).Value = list;
                p.Add("@Today", SqlDbType.Date).Value = today.Date;
            });
            return rows
                .Select(r => new ListStatusOption
                {
                    Value = Convert.ToString(r.TryGetValue("Value", out var v) ? v : null)?.Trim() ?? "",
                    Label = Convert.ToString(r.TryGetValue("Label", out var l) ? l : null)?.Trim() ?? ""
                })
                .Where(o => o.Value.Length > 0 && o.Label.Length > 0)
                .ToList();
        }

        /// <summary>Once LST_02 is seen it stays (a procedure is not taken back), so the check runs until then only.</summary>
        private static volatile bool _invoiceListKnowsOutstanding;

        private bool _invoiceListKnowsDateBasis;

        /// <summary>Once PAY_04 is seen it stays, so the check runs until then only.</summary>
        private static volatile bool _paymentListKnowsReceipts;

        public async Task<bool> PaymentListKnowsReceiptsAsync()
        {
            if (_paymentListKnowsReceipts) return true;
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = new SqlCommand(
                    "SELECT CASE WHEN OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Payments_GetListFiltered')) LIKE N'%@IncludeReceipts%' THEN 1 ELSE 0 END", c);
                var known = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
                if (known) _paymentListKnowsReceipts = true;
                return known;
            }
            catch (Exception) { return false; }
        }

        public async Task<bool> InvoiceListKnowsDateBasisAsync()
        {
            if (_invoiceListKnowsDateBasis) return true;
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT CASE WHEN CHARINDEX(N'@DateBasis', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_GetInvoicesListFiltered'))) > 0 THEN 1 ELSE 0 END", c);
            var known = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            if (known) _invoiceListKnowsDateBasis = true;
            return known;
        }

        /// <summary>Same WHERE as dbo.WN_Customers_GetList (an empty search matches every row there too, as LIKE '%%').</summary>
        public async Task<int> CountAllCustomersAsync(string? search)
        {
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand("dbo.WN_Customers_CountAll", c) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add("@Search", System.Data.SqlDbType.NVarChar, 255).Value = (object?)search ?? DBNull.Value;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        public async Task<List<ActiveBookingCustomer>> GetCustomersWithActiveBookingsAsync(string? locationIds, DateTime today)
        {
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand("dbo.WN_Customers_GetWithActiveBookings", c) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add("@Today", System.Data.SqlDbType.Date).Value = today.Date;
            cmd.Parameters.Add("@LocationIds", System.Data.SqlDbType.NVarChar, 4000).Value = (object?)locationIds ?? DBNull.Value;
            var list = new List<ActiveBookingCustomer>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(new ActiveBookingCustomer(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            return list;
        }

        public async Task<bool> InvoiceListKnowsOutstandingAsync()
        {
            if (_invoiceListKnowsOutstanding) return true;
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand(
                "SELECT CASE WHEN CHARINDEX(N'N''Outstanding''', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_GetInvoicesListFiltered'))) > 0 THEN 1 ELSE 0 END", c);
            var known = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            if (known) _invoiceListKnowsOutstanding = true;
            return known;
        }

        /// <summary>The old invoices list (dbo.WN_GetInvoicesList: a TotalCount result set, then the rows), read as GET api/invoice reads it.</summary>
        public async Task<(List<IDictionary<string, object?>> Rows, int Total)> GetInvoicesUnfilteredAsync(int page, int limit, string? search, int? typeId, int? locationId)
        {
            await using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using var cmd = new SqlCommand("dbo.WN_GetInvoicesList", c) { CommandType = CommandType.StoredProcedure };
            Paging(cmd.Parameters, page, limit);
            cmd.Parameters.Add("@Search", SqlDbType.NVarChar, 200).Value = (object?)search ?? DBNull.Value;
            cmd.Parameters.Add("@TypeId", SqlDbType.Int).Value = (object?)typeId ?? DBNull.Value;
            cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
            int total = 0;
            var rows = new List<IDictionary<string, object?>>();
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync() && !r.IsDBNull(0)) total = Convert.ToInt32(r.GetValue(0));
            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    var d = new Dictionary<string, object?>(r.FieldCount, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        var name = r.GetName(i);
                        d[name] = r.IsDBNull(i) ? null : DbDateTimeKinds.Normalize(name, r.GetValue(i));
                    }
                    rows.Add(d);
                }
            }
            return (rows, total);
        }

        private static void Paging(SqlParameterCollection p, int page, int limit)
        {
            p.Add("@Page", SqlDbType.Int).Value = page;
            p.Add("@Limit", SqlDbType.Int).Value = limit;
        }

        private static void Dates(SqlParameterCollection p, ListDateRange range)
        {
            p.Add("@DateFrom", SqlDbType.DateTime2).Value = (object?)range.Start ?? DBNull.Value;
            p.Add("@DateTo", SqlDbType.DateTime2).Value = (object?)range.End ?? DBNull.Value;
        }

        /// <summary>Runs a list procedure; Total = TotalCount of the first row (the row count when there is none).</summary>
        private async Task<(List<IDictionary<string, object?>> Rows, int Total)> ReadPageAsync(string procedure, Action<SqlParameterCollection> parameters)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync();
                await using var cmd = new SqlCommand(procedure, c) { CommandType = CommandType.StoredProcedure };
                parameters(cmd.Parameters);
                var rows = new List<IDictionary<string, object?>>();
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var d = new Dictionary<string, object?>(r.FieldCount, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        var name = r.GetName(i);
                        d[name] = r.IsDBNull(i) ? null : DbDateTimeKinds.Normalize(name, r.GetValue(i));
                    }
                    rows.Add(d);
                }
                int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) && t != null ? Convert.ToInt32(t) : rows.Count;
                return (rows, total);
            }
            catch (SqlException ex) when (ex.Number is 2812 or 8144 or 8145) // procedure missing / parameters unknown: LST_01 not run
            {
                throw new ListFiltersDatabaseUpdateMissingException(ex);
            }
        }
    }
}
