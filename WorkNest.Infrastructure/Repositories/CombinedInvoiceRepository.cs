using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services.CombinedInvoices;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Combined invoices (Tasks/combined_invoice_build_plan.md 2.2), plain SQL. Reads the inputs of CombinedInvoiceRules and the
    /// share rows of WN_InvoiceBookings (CMB_01). Objects that may be missing are looked up in the catalog first and left out of the
    /// SQL, because a batch naming a missing table or column fails to compile.
    /// </summary>
    public sealed class CombinedInvoiceRepository : ICombinedInvoiceRepository
    {
        private const int CommandTimeoutSeconds = 30;
        private static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(1);
        private static volatile Catalog? _catalog;
        private static long _catalogTicks;

        private readonly string _connectionString;

        public CombinedInvoiceRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        /// <summary>What the CMB scripts have added so far. Once everything is there it is kept; otherwise it is read again after a minute.</summary>
        private sealed record Catalog(bool Shares, bool View, bool LineBooking, bool KeepSeparate, bool RoomSchedule, bool Resolver)
        {
            public bool SetUp => Shares && View && LineBooking && KeepSeparate;
            public bool Complete => SetUp && RoomSchedule && Resolver;
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync(ct);
            return c;
        }

        private static async Task<Catalog> CatalogAsync(SqlConnection c, CancellationToken ct)
        {
            var known = _catalog;
            if (known != null && (known.Complete || DateTime.UtcNow.Ticks - Interlocked.Read(ref _catalogTicks) < RecheckEvery.Ticks)) return known;
            await using var cmd = new SqlCommand(@"SELECT
                    CASE WHEN OBJECT_ID(N'dbo.WN_InvoiceBookings', N'U') IS NOT NULL THEN 1 ELSE 0 END,
                    CASE WHEN OBJECT_ID(N'dbo.WN_vw_InvoiceBookings', N'V') IS NOT NULL THEN 1 ELSE 0 END,
                    CASE WHEN COL_LENGTH(N'dbo.WN_InvoiceLines', N'BookingId') IS NOT NULL THEN 1 ELSE 0 END,
                    CASE WHEN COL_LENGTH(N'dbo.WN_Customers', N'KeepInvoicesSeparate') IS NOT NULL THEN 1 ELSE 0 END,
                    CASE WHEN OBJECT_ID(N'dbo.WN_BookingRoomSchedule', N'U') IS NOT NULL THEN 1 ELSE 0 END,
                    CASE WHEN OBJECT_ID(N'dbo.WN_Invoice_ResolveAccounts', N'IF') IS NOT NULL THEN 1 ELSE 0 END", c) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            var cat = new Catalog(r.GetInt32(0) == 1, r.GetInt32(1) == 1, r.GetInt32(2) == 1, r.GetInt32(3) == 1, r.GetInt32(4) == 1, r.GetInt32(5) == 1);
            _catalog = cat;
            Interlocked.Exchange(ref _catalogTicks, DateTime.UtcNow.Ticks);
            return cat;
        }

        public async Task<bool> IsSetUpAsync(CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            return (await CatalogAsync(c, ct)).SetUp;
        }

        private const string SwitchSql = @"SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BillingSettings WITH (NOLOCK)
                WHERE SettingKey = N'CombineInvoices' AND LOWER(LTRIM(RTRIM(SettingValue))) IN (N'true', N'1')) THEN 1 ELSE 0 END";

        public async Task<bool> IsSwitchOnAsync(CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            await using var cmd = new SqlCommand(SwitchSql, c) { CommandTimeout = CommandTimeoutSeconds };
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        public async Task<CombineSettings> GetSettingsAsync(string? customerCode, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            var cat = await CatalogAsync(c, ct);
            string keep = cat.KeepSeparate && !string.IsNullOrWhiteSpace(customerCode)
                ? "CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Customers WITH (NOLOCK) WHERE Code = @Code AND KeepInvoicesSeparate = 1) THEN 1 ELSE 0 END"
                : "0";
            await using var cmd = new SqlCommand($"SELECT ({SwitchSql}), {keep}", c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Code", SqlDbType.NVarChar, 50).Value = (object?)customerCode?.Trim() ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            return new CombineSettings(r.GetInt32(0) == 1, r.GetInt32(1) == 1);
        }

        public async Task<IReadOnlyList<CombineCandidate>> GetCandidatesAsync(int bookingId, DateTime today, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            var cat = await CatalogAsync(c, ct);
            string sql = @"
                DECLARE @Code NVARCHAR(50) = (SELECT NULLIF(LTRIM(RTRIM(CustomerCode)), N'') FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId);"
                + CandidatesSql(cat, "", "", $@"b.Id = @BookingId
                   OR (@Code IS NOT NULL AND b.CustomerCode = @Code AND {RunningSql})");

            var list = new List<CombineCandidate>();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(ReadCandidate(r));
            return list;
        }

        public async Task<IReadOnlyList<CombinePreviewRow>> GetPreviewRowsAsync(DateTime today, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            var cat = await CatalogAsync(c, ct);
            string keep = cat.KeepSeparate ? "CAST(ISNULL(cu.KeepInvoicesSeparate, 0) AS INT)" : "0";
            string extraColumns = $@",
                       LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))) AS CustomerName, cu.Company AS CustomerCompany,
                       l.Name AS LocationName, ISNULL(NULLIF(s.Name, N''), s.Code) AS SpaceName, {keep} AS KeepsSeparate";
            string keepColumn = cat.KeepSeparate ? ", c0.KeepInvoicesSeparate" : "";
            string extraJoins = $@"
                OUTER APPLY (SELECT TOP 1 c0.FirstName, c0.LastName, c0.Company{keepColumn}
                             FROM dbo.WN_Customers c0 WITH (NOLOCK) WHERE c0.Code = b.CustomerCode ORDER BY c0.Id) cu
                LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = loc.LocationId";
            // Only customers with two or more running monthly bookings: anyone else cannot be on a combined invoice.
            string sql = CandidatesSql(cat, extraColumns, extraJoins, $@"{RunningSql}
                   AND b.CustomerCode IN (SELECT b2.CustomerCode FROM dbo.WN_Bookings b2 WITH (NOLOCK)
                                          WHERE NULLIF(LTRIM(RTRIM(b2.CustomerCode)), N'') IS NOT NULL AND {RunningSql.Replace("b.", "b2.")}
                                          GROUP BY b2.CustomerCode HAVING COUNT(*) >= 2)");

            var list = new List<CombinePreviewRow>();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                string? name = Str(r["CustomerName"]);
                list.Add(new CombinePreviewRow(ReadCandidate(r), string.IsNullOrWhiteSpace(name) ? null : name, Str(r["CustomerCompany"]),
                    Str(r["LocationName"]), Str(r["SpaceName"]), Convert.ToInt32(r["KeepsSeparate"]) == 1));
            }
            return list;
        }

        /// <summary>A running monthly booking, as WN_Billing_GetDueBookings: not deleted, an active status, not a day pass, not ended by @Today.</summary>
        private const string RunningSql = @"ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
                       AND ISNULL(b.BookingKind, N'') <> N'DayPass'
                       AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) > @Today)";

        /// <summary>The rules' inputs (one row per booking, read by <see cref="ReadCandidate"/>) for the bookings <paramref name="where"/> picks.</summary>
        private static string CandidatesSql(Catalog cat, string extraColumns, string extraJoins, string where)
        {
            string source = cat.View ? InvoiceCoverageSql.View : InvoiceCoverageSql.Table;

            // A multi-room booking's rent rows may be per room only (WN_BookingRoomSchedule, MRQ stage 3).
            string roomHas = cat.RoomSchedule ? "OR EXISTS (SELECT 1 FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK) WHERE rs.BookingId = b.Id)" : "";
            string roomNext = cat.RoomSchedule
                ? @"OUTER APPLY (
                    SELECT TOP 1 rs.PeriodStart, rs.PeriodEnd
                    FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
                    LEFT JOIN dbo.WN_Invoices ri WITH (NOLOCK) ON ri.Id = rs.InvoiceId
                    WHERE rs.BookingId = b.Id AND (rs.InvoiceId IS NULL OR ISNULL(ri.StatusId, 0) IN (5, 40, 86))
                    ORDER BY rs.PeriodStart, rs.RowNo) rnx"
                : "OUTER APPLY (SELECT CAST(NULL AS DATE) AS PeriodStart, CAST(NULL AS DATE) AS PeriodEnd) rnx";

            // The receivable account WN_Invoices_Insert would post to: dbo.WN_Invoice_ResolveAccounts (CMB_40, step h on the rent-schedule
            // path) when it exists. Before CMB_40, CMB_00's expression: space type, space, the booking's, then the location mapping.
            string receivable = cat.Resolver
                ? "ra.AccountReceivableId"
                : "COALESCE(NULLIF(st.AccountReceivableId, 0), NULLIF(s.AccountReceivableId, 0), NULLIF(b.AccountReceivableId, 0), map.AccountReceivableId)";
            string resolver = cat.Resolver ? "OUTER APPLY dbo.WN_Invoice_ResolveAccounts(b.Id, @Today) ra" : "";
            return $@"
                SELECT b.Id AS BookingId, b.CustomerCode, loc.LocationId, b.BookingStatusId, b.EndOn, b.BookingKind,
                       CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) {roomHas} THEN 1 ELSE 0 END AS HasRentSchedule,
                       CASE WHEN EXISTS (SELECT 1 FROM {source} i WITH (NOLOCK)
                                          WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
                                            AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7)) THEN 1 ELSE 0 END AS FirstInvoiceMade,
                       CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodStart ELSE rnx.PeriodStart END AS NextPeriodStart,
                       CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodEnd ELSE rnx.PeriodEnd END AS NextPeriodEnd,
                       ISNULL(NULLIF(b.BillingPeriodMonths, 0), 3) AS BillingCycleMonths,
                       CAST(ISNULL(b.SendWHTInvoice, 0) AS INT) AS SendsWhtInvoice, b.WHTaxId,
                       {receivable} AS ReceivableAccountId,
                       (SELECT TOP 1 np.ExitDate FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
                         WHERE np.BookingId = b.Id AND np.Status = 'Issued' AND np.ExitDate IS NOT NULL ORDER BY np.Id DESC) AS NoticeExitDate{extraColumns}
                FROM dbo.WN_Bookings b WITH (NOLOCK)
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                LEFT JOIN dbo.WN_Floors f WITH (NOLOCK) ON f.Id = b.FloorId
                CROSS APPLY (SELECT COALESCE(s.LocationId, f.LocationId) AS LocationId) loc
                OUTER APPLY (
                    SELECT MAX(NULLIF(m.AccountReceivableId, 0)) AS AccountReceivableId
                    FROM dbo.WN_ChargeTypeAccountMapping m WITH (NOLOCK)
                    WHERE m.LocationId = loc.LocationId AND m.ChargeTypeId = 1
                      AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today)) map
                OUTER APPLY (
                    SELECT TOP 1 bs.PeriodStart, bs.PeriodEnd
                    FROM dbo.WN_BookingSchedule bs WITH (NOLOCK)
                    LEFT JOIN dbo.WN_Invoices si WITH (NOLOCK) ON si.Id = bs.InvoiceId
                    WHERE bs.BookingId = b.Id AND (bs.InvoiceId IS NULL OR ISNULL(si.StatusId, 0) IN (5, 40, 86))
                    ORDER BY bs.RowNo) bnx
                {roomNext}
                {resolver}{extraJoins}
                WHERE {where}
                ORDER BY b.Id;";
        }

        private static CombineCandidate ReadCandidate(SqlDataReader r) => new()
        {
            BookingId = Convert.ToInt32(r["BookingId"]),
            CustomerCode = Str(r["CustomerCode"]),
            LocationId = IntN(r["LocationId"]) ?? 0,
            StatusId = r["BookingStatusId"] is DBNull ? (byte)0 : Convert.ToByte(r["BookingStatusId"], CultureInfo.InvariantCulture),
            EndOn = DateN(r["EndOn"]),
            BookingKind = Str(r["BookingKind"]),
            HasRentSchedule = Convert.ToInt32(r["HasRentSchedule"]) == 1,
            FirstInvoiceMade = Convert.ToInt32(r["FirstInvoiceMade"]) == 1,
            NextPeriodStart = DateN(r["NextPeriodStart"]),
            NextPeriodEnd = DateN(r["NextPeriodEnd"]),
            BillingCycleMonths = Convert.ToInt32(r["BillingCycleMonths"]),
            SendsWhtInvoice = Convert.ToInt32(r["SendsWhtInvoice"]) == 1,
            WhtTaxId = IntN(r["WHTaxId"]),
            ReceivableAccountId = IntN(r["ReceivableAccountId"]),
            NoticeExitDate = DateN(r["NoticeExitDate"])
        };

        public async Task<IReadOnlyList<InvoiceBookingShareDto>> GetSharesAsync(int invoiceId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            if (!(await CatalogAsync(c, ct)).Shares) return Array.Empty<InvoiceBookingShareDto>();
            const string sql = @"
                SELECT ib.InvoiceId, ib.BookingId, ib.SortOrder, ISNULL(NULLIF(s.Name, N''), s.Code) AS SpaceName, ib.PeriodStart, ib.PeriodEnd,
                       ib.Rent, ib.Discount, ib.OfferDiscount, ib.ServiceCharge, ib.RoomRentExclTax, ib.Tax, ib.TransferCredit, ib.Total,
                       ib.RentAccountId, ib.ServicesIncomeId, ib.SalesTaxId
                FROM dbo.WN_InvoiceBookings ib WITH (NOLOCK)
                JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = ib.BookingId
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                WHERE ib.InvoiceId = @InvoiceId
                ORDER BY ib.SortOrder, ib.BookingId;";
            var list = new List<InvoiceBookingShareDto>();
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                list.Add(new InvoiceBookingShareDto
                {
                    InvoiceId = Convert.ToInt32(r["InvoiceId"]),
                    BookingId = Convert.ToInt32(r["BookingId"]),
                    SortOrder = Convert.ToInt32(r["SortOrder"]),
                    SpaceName = Str(r["SpaceName"]),
                    PeriodStart = Convert.ToDateTime(r["PeriodStart"], CultureInfo.InvariantCulture),
                    PeriodEnd = Convert.ToDateTime(r["PeriodEnd"], CultureInfo.InvariantCulture),
                    Rent = Dec(r["Rent"]),
                    Discount = Dec(r["Discount"]),
                    OfferDiscount = Dec(r["OfferDiscount"]),
                    ServiceCharge = Dec(r["ServiceCharge"]),
                    RoomRentExclTax = Dec(r["RoomRentExclTax"]),
                    Tax = Dec(r["Tax"]),
                    TransferCredit = Dec(r["TransferCredit"]),
                    Total = Dec(r["Total"]),
                    RentAccountId = IntN(r["RentAccountId"]),
                    ServicesIncomeId = IntN(r["ServicesIncomeId"]),
                    SalesTaxId = IntN(r["SalesTaxId"])
                });
            }
            return list;
        }

        public async Task<bool> IsCombinedAsync(int invoiceId, CancellationToken ct = default)
        {
            await using var c = await OpenAsync(ct);
            if (!(await CatalogAsync(c, ct)).Shares) return false;
            await using var cmd = new SqlCommand(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings WITH (NOLOCK) WHERE InvoiceId = @InvoiceId) THEN 1 ELSE 0 END", c)
            { CommandTimeout = CommandTimeoutSeconds };
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }

        private static decimal Dec(object? v) => v is null or DBNull ? 0m : Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        private static int? IntN(object? v) => v is null or DBNull ? null : Convert.ToInt32(v, CultureInfo.InvariantCulture);
        private static string? Str(object? v) => v is null or DBNull ? null : v.ToString();
        private static DateTime? DateN(object? v) => v is null or DBNull ? null : Convert.ToDateTime(v, CultureInfo.InvariantCulture);
    }
}
