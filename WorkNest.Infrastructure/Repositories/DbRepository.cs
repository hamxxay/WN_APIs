using WorkNest.Application.DTOs.Offers;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.DTOs.Contact;
using WorkNest.Application.DTOs.Dashboard;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Data;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.DTOs.SpaceConfig;
using WorkNest.Application.DTOs.Payment;
using WorkNest.Application.DTOs.Announcement;
using WorkNest.Application.DTOs.HikDevice;
using WorkNest.Application.Helpers;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;

namespace WorkNest.Infrastructure.Repositories
{
    public class DbRepository : IDbRepository
    {
        private readonly string _connectionString;
        private readonly IHttpContextAccessor? _httpContextAccessor;
        private readonly IBusinessClock _clock;
        private readonly ILogger _logger;

        public DbRepository(IConfiguration configuration, IHttpContextAccessor? httpContextAccessor = null, IBusinessClock? clock = null,
            ILogger<DbRepository>? logger = null)
        {
            _logger = (ILogger?)logger ?? NullLogger.Instance;
            _clock = clock ?? BusinessClock.Default;
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
            _httpContextAccessor = httpContextAccessor;
        }

        private static object? N(object? v) => v is DBNull ? null : v;

        private static IDictionary<string, object?> ToDict(System.Data.Common.DbDataReader r)
        {
            var d = new Dictionary<string, object?>(r.FieldCount, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < r.FieldCount; i++)
            {
                var name = r.GetName(i);
                d[name] = DbDateTimeKinds.Normalize(name, N(r.GetValue(i))); // UTC audit columns get Kind = Utc (JSON "Z")
            }
            return d;
        }

        private static async Task<List<IDictionary<string, object?>>> ReadAll(SqlDataReader r)
        {
            var list = new List<IDictionary<string, object?>>();
            while (await r.ReadAsync()) list.Add(ToDict(r));
            return list;
        }

        // Legacy aliases used by older code sections
        private static Task<List<IDictionary<string, object?>>> ReadAllRowsAsync(SqlDataReader r) => ReadAll(r);
        private static IDictionary<string, object?> RowToDictionary(SqlDataReader r) => ToDict(r);

        private SqlCommand SP(string name, SqlConnection c, SqlTransaction? tx = null)
        {
            var cmd = tx is null ? new SqlCommand(name, c) : new SqlCommand(name, c, tx);
            cmd.CommandType = CommandType.StoredProcedure;
            return cmd;
        }

        private async Task<SqlConnection> Open()
        {
            var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            await using (var cmd = new SqlCommand("SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;", c))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            try
            {
                var httpContext = _httpContextAccessor?.HttpContext;
                string? userIdOrGuid = null;
                string? userEmail = null;

                if (httpContext != null)
                {
                    var user = httpContext.User;
                    if (user != null)
                    {
                        userIdOrGuid = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                                    ?? user.FindFirst("sub")?.Value
                                    ?? user.FindFirst("UserId")?.Value
                                    ?? user.FindFirst("id")?.Value;

                        userEmail = user.FindFirst(ClaimTypes.Email)?.Value
                                 ?? user.FindFirst("email")?.Value
                                 ?? user.Identity?.Name;
                    }

                    // Identity for the audit session context comes only from the JWT; the x-user-email / x-user-id
                    // request headers are client-controlled and are no longer used.
                }

                if (!string.IsNullOrWhiteSpace(userIdOrGuid) || !string.IsNullOrWhiteSpace(userEmail))
                {
                    await using var setCtx = new SqlCommand(@"
                        DECLARE @ResolvedId INT = NULL;
                        
                        IF @UserIdOrGuid IS NOT NULL AND ISNUMERIC(@UserIdOrGuid) = 1
                        BEGIN
                            SET @ResolvedId = CAST(@UserIdOrGuid AS INT);
                        END
                        
                        IF @ResolvedId IS NULL
                        BEGIN
                            SELECT TOP 1 @ResolvedId = Id 
                            FROM dbo.WN_Users WITH (NOLOCK)
                            WHERE (CAST(IdGUID AS NVARCHAR(64)) = @UserIdOrGuid OR Email = @UserIdOrGuid OR Email = @UserEmail);
                        END

                        IF @ResolvedId IS NOT NULL
                        BEGIN
                            EXEC sp_set_session_context @key = N'AppUserId', @value = @ResolvedId;
                        END

                        IF @UserEmail IS NOT NULL
                        BEGIN
                            EXEC sp_set_session_context @key = N'AppUserEmail', @value = @UserEmail;
                        END

                        EXEC sp_set_session_context @key = N'SourceApp', @value = N'WebAPI';", c);

                    setCtx.Parameters.AddWithValue("@UserIdOrGuid", (object?)userIdOrGuid ?? DBNull.Value);
                    setCtx.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
                    await setCtx.ExecuteNonQueryAsync();
                }
            }
            catch
            {
                // Silently swallow session context setup issues to ensure database connectivity is preserved
            }

            return c;
        }

        // --- User ---

        public async Task<(int? Id, string? PublicId)> SyncUserAsync(string email, string? name, string? phone, string? passwordHash = null, int? roleId = null, int? companyId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetByEmail", c);
            cmd.Parameters.AddWithValue("@Email", email);
            await using var r = await cmd.ExecuteReaderAsync();

            var resolvedName = !string.IsNullOrWhiteSpace(name)
                ? name.Trim()
                : (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "User");
            var userName = resolvedName;
            var finalRoleId = roleId ?? WorkNest.Common.Constants.Roles.GeneralId;

            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                var id = row.TryGetValue("Id", out var eid) ? Convert.ToInt32(eid) : (int?)null;
                var pub = (row.TryGetValue("IdGUID", out var idg) && idg is not null) ? idg.ToString() : (row.TryGetValue("PublicId", out var eg) ? eg?.ToString() : null);
                await r.CloseAsync();

                var existingName = row.TryGetValue("Name", out var exN) ? exN?.ToString() : null;
                var existingUserName = row.TryGetValue("UserName", out var exUN) ? exUN?.ToString() : null;
                var existingRoleId = row.TryGetValue("RoleId", out var exR) && exR is not null ? Convert.ToInt32(exR) : (int?)null;
                var existingCompanyId = row.TryGetValue("CompanyId", out var exC) && exC is not null ? Convert.ToInt32(exC) : (int?)null;

                var nameToSet = !string.IsNullOrWhiteSpace(existingName) ? existingName : resolvedName;
                var userNameToSet = !string.IsNullOrWhiteSpace(existingUserName) ? existingUserName : userName;
                var roleToSet = existingRoleId ?? finalRoleId;
                var companyToSet = companyId ?? existingCompanyId;

                await using var upd = SP("dbo.WN_Users_Update", c);
                upd.Parameters.AddWithValue("@Id", id);
                upd.Parameters.AddWithValue("@Name", (object?)nameToSet ?? DBNull.Value);
                upd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
                upd.Parameters.AddWithValue("@CompanyId", (object?)companyToSet ?? DBNull.Value);
                upd.Parameters.AddWithValue("@CityId", DBNull.Value);
                upd.Parameters.AddWithValue("@Address", DBNull.Value);
                upd.Parameters.AddWithValue("@CnicOrPassport", DBNull.Value);
                upd.Parameters.AddWithValue("@AvatarUrl", DBNull.Value);
                upd.Parameters.AddWithValue("@Notes", DBNull.Value);
                await upd.ExecuteNonQueryAsync();

                await using var rawCmd = new SqlCommand("UPDATE dbo.WN_Users SET RoleId = ISNULL(RoleId, @RoleId), UserName = ISNULL(UserName, @UserName), CompanyId = COALESCE(@CompanyId, CompanyId) WHERE Id = @Id", c);
                rawCmd.Parameters.AddWithValue("@RoleId", (object?)roleToSet ?? DBNull.Value);
                rawCmd.Parameters.AddWithValue("@UserName", (object?)userNameToSet ?? DBNull.Value);
                rawCmd.Parameters.AddWithValue("@CompanyId", (object?)companyToSet ?? DBNull.Value);
                rawCmd.Parameters.AddWithValue("@Id", id);
                await rawCmd.ExecuteNonQueryAsync();

                return (id, pub);
            }
            await r.CloseAsync();

            await using var ins = SP("dbo.WN_Users_Insert", c);
            ins.Parameters.AddWithValue("@Email", email);
            ins.Parameters.AddWithValue("@PasswordHash", (object?)passwordHash ?? DBNull.Value);
            ins.Parameters.AddWithValue("@Name", (object?)resolvedName ?? DBNull.Value);
            ins.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
            ins.Parameters.AddWithValue("@RoleId", (object?)finalRoleId ?? DBNull.Value);
            ins.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
            ins.Parameters.AddWithValue("@CityId", DBNull.Value);
            ins.Parameters.AddWithValue("@Address", DBNull.Value);
            ins.Parameters.AddWithValue("@CnicOrPassport", DBNull.Value);
            ins.Parameters.AddWithValue("@AvatarUrl", DBNull.Value);
            ins.Parameters.AddWithValue("@Notes", DBNull.Value);
            ins.Parameters.AddWithValue("@CreatedById", DBNull.Value);
            await using var ir = await ins.ExecuteReaderAsync();
            if (await ir.ReadAsync())
            {
                var row = ToDict(ir);
                var insertedId = row.TryGetValue("Id", out var nid) ? Convert.ToInt32(nid) : (int?)null;
                var insertedPub = (row.TryGetValue("IdGUID", out var idg) && idg is not null) ? idg.ToString() : (row.TryGetValue("PublicId", out var ng) ? ng?.ToString() : null);
                await ir.CloseAsync();

                if (insertedId.HasValue)
                {
                    await using var rawCmd = new SqlCommand("UPDATE dbo.WN_Users SET UserName = ISNULL(UserName, @UserName), RoleId = ISNULL(RoleId, @RoleId), CompanyId = COALESCE(@CompanyId, CompanyId) WHERE Id = @Id", c);
                    rawCmd.Parameters.AddWithValue("@UserName", (object?)userName ?? DBNull.Value);
                    rawCmd.Parameters.AddWithValue("@RoleId", (object?)finalRoleId ?? DBNull.Value);
                    rawCmd.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
                    rawCmd.Parameters.AddWithValue("@Id", insertedId.Value);
                    await rawCmd.ExecuteNonQueryAsync();
                }

                return (insertedId, insertedPub);
            }
            return (null, null);
        }
        public async Task<IDictionary<string, object?>> InsertQuotationAsync(
            string quotationNumber,
            DateTime validUntil,
            int? customerId,
            int? spaceId,
            DateTime startDateTime,
            DateTime endDateTime,
            decimal subtotalAmount,
            decimal discountPercentage,
            string? remarks = null,
            int? createdById = null,
            string discountType = "Percentage",
            decimal discountValue = 0,
            decimal? securityDepositOverride = null,
            int? floorId = null,
            int? billingPeriodMonths = null,
            decimal? perSeatBasePrice = null,
            int? capacity = null,
            decimal? monthlyBasePrice = null,
            decimal? maxDiscountPercent = null,
            int? securityDepositMonths = null,
            decimal? securityDeposit = null,
            string? offeringType = null,
            decimal? withholdingTaxRate = null,
            bool? sendWhtInvoice = null,
            OfferSnapshot? offerSnapshot = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_Insert", c);

            cmd.Parameters.AddWithValue("@QuotationNumber", quotationNumber);
            cmd.Parameters.AddWithValue("@ValidUntil", validUntil);
            cmd.Parameters.AddWithValue("@CustomerId", (object?)customerId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@StartDateTime", startDateTime);
            cmd.Parameters.AddWithValue("@EndDateTime", endDateTime);
            cmd.Parameters.AddWithValue("@SubtotalAmount", subtotalAmount);
            cmd.Parameters.AddWithValue("@DiscountPercentage", discountPercentage);
            cmd.Parameters.AddWithValue("@Remarks", (object?)remarks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            IDictionary<string, object?> result = new Dictionary<string, object?>();
            if (await r.ReadAsync()) result = ToDict(r);
            await r.CloseAsync();

            // Persist new breakdown and cap fields after insert
            if (result.TryGetValue("Id", out var qidObj) && qidObj is not null)
            {
                int quotationId = Convert.ToInt32(qidObj);

                decimal discountAmount = (discountType == "Amount" || discountType == "Fixed")
                    ? discountValue
                    : subtotalAmount * (discountValue / 100m);

                // The deposit worked out by QuotationService from the months (SecurityDepositRules); the override is ignored.
                decimal secDeposit = securityDeposit ?? 0m;

                var updateParts = new List<string> {
                    "DiscountType = @DT",
                    "DiscountAmount = @DA",
                    "SecurityDeposit = @SD"
                };
                if (floorId.HasValue) updateParts.Add("FloorId = @FID");
                if (billingPeriodMonths.HasValue) updateParts.Add("BillingPeriodMonths = @BPM");
                if (securityDepositMonths.HasValue) updateParts.Add("SecurityDepositMonths = @SDM");
                if (perSeatBasePrice.HasValue) updateParts.Add("PerSeatBasePrice = @PSBP");
                if (capacity.HasValue) updateParts.Add("Capacity = @CAP");
                if (monthlyBasePrice.HasValue) updateParts.Add("MonthlyBasePrice = @MBP");
                if (maxDiscountPercent.HasValue) updateParts.Add("MaxDiscountPercent = @MDP");
                if (!string.IsNullOrWhiteSpace(offeringType)) updateParts.Add("OfferingType = @OT");
                // WHT columns are only written when a value is passed (Create Quotation no longer passes one: WHT is
                // chosen on the Initial Invoice Preview), so WN_Quotations.WHTaxId keeps its default.
                if (withholdingTaxRate.HasValue)
                    updateParts.Add($"{await WhtIdColumnAsync(c, "dbo.WN_Quotations", "WithholdingTaxRate")} = @WTR");
                if (sendWhtInvoice == true) updateParts.Add("SendWhtInvoice = 1"); // only when ticked: untouched quotations keep the default 0

                var updateSql = $"UPDATE dbo.WN_Quotations SET {string.Join(", ", updateParts)} WHERE Id = @QID";
                await using var upd = new SqlCommand(updateSql, c);
                upd.Parameters.AddWithValue("@DT", discountType);
                upd.Parameters.AddWithValue("@DA", discountAmount);
                upd.Parameters.AddWithValue("@SD", secDeposit);
                upd.Parameters.AddWithValue("@QID", quotationId);
                if (floorId.HasValue) upd.Parameters.AddWithValue("@FID", floorId.Value);
                if (billingPeriodMonths.HasValue) upd.Parameters.AddWithValue("@BPM", billingPeriodMonths.Value);
                if (securityDepositMonths.HasValue) upd.Parameters.AddWithValue("@SDM", securityDepositMonths.Value);
                if (perSeatBasePrice.HasValue) upd.Parameters.AddWithValue("@PSBP", perSeatBasePrice.Value);
                if (capacity.HasValue) upd.Parameters.AddWithValue("@CAP", capacity.Value);
                if (monthlyBasePrice.HasValue) upd.Parameters.AddWithValue("@MBP", monthlyBasePrice.Value);
                if (maxDiscountPercent.HasValue) upd.Parameters.AddWithValue("@MDP", maxDiscountPercent.Value);
                if (!string.IsNullOrWhiteSpace(offeringType)) upd.Parameters.AddWithValue("@OT", offeringType);
                if (withholdingTaxRate.HasValue) upd.Parameters.AddWithValue("@WTR", withholdingTaxRate.Value);

                await upd.ExecuteNonQueryAsync();

                // Offer snapshot (OFFER_01): a separate defensive UPDATE, so the quotation still saves before the script has run.
                if (offerSnapshot != null && offerSnapshot.HasOffer)
                    await OfferSnapshotStore.WriteAsync(c, OfferEntity.Quotation, quotationId, offerSnapshot);

                result["DiscountType"] = discountType;
                result["DiscountAmount"] = discountAmount;
                result["SecurityDeposit"] = secDeposit;
                if (billingPeriodMonths.HasValue) result["BillingPeriodMonths"] = billingPeriodMonths.Value;
                if (securityDepositMonths.HasValue) result["SecurityDepositMonths"] = securityDepositMonths.Value;
                if (perSeatBasePrice.HasValue) result["PerSeatBasePrice"] = perSeatBasePrice.Value;
                if (capacity.HasValue) result["Capacity"] = capacity.Value;
                if (monthlyBasePrice.HasValue) result["MonthlyBasePrice"] = monthlyBasePrice.Value;
                if (maxDiscountPercent.HasValue) result["MaxDiscountPercent"] = maxDiscountPercent.Value;
                if (!string.IsNullOrWhiteSpace(offeringType)) result["OfferingType"] = offeringType;
                if (withholdingTaxRate.HasValue) result["WithholdingTaxRate"] = withholdingTaxRate.Value;
                if (sendWhtInvoice == true) result["SendWhtInvoice"] = true;
            }

            return result;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetOfferingTypesAsync(bool? activeOnly = null, int? locationId = null)
        {
            await using var c = await Open();
            string sql = "SELECT Id, Description, DiscountCap, ISNULL(Status, 1) AS Status, LocationId FROM dbo.WN_OfferingType WHERE 1=1";
            if (activeOnly.HasValue)
            {
                sql += activeOnly.Value ? " AND ISNULL(Status, 1) = 1" : " AND ISNULL(Status, 1) = 0";
            }
            if (locationId.HasValue && locationId.Value > 0)
            {
                sql += $" AND (LocationId = {locationId.Value} OR LocationId IS NULL)";
            }
            sql += " ORDER BY Id ASC";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }
        public async Task<IEnumerable<IDictionary<string, object?>>> GetQuotationHistoryAsync(
            int quotationId,
            string? userEmail = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_GetHistory", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetQuotationsByCustomerAsync(int customerId)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(
                "SELECT q.*, CONCAT(cu.FirstName, ' ', ISNULL(cu.LastName, '')) AS CustomerName, cu.Email AS CustomerEmail, cu.Company AS CustomerCompany, " +
                "s.Name AS SpaceName, s.Code AS SpaceCode, l.Name AS LocationName, st.Name AS SpaceTypeName " +
                "FROM dbo.WN_Quotations q " +
                "LEFT JOIN dbo.WN_Customers cu ON cu.Id = q.CustomerId " +
                "LEFT JOIN dbo.WN_Spaces s ON s.Id = q.SpaceId " +
                "LEFT JOIN dbo.WN_Locations l ON l.Id = s.LocationId " +
                "LEFT JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId " +
                "WHERE q.CustomerId = @CustomerId " +
                "ORDER BY q.CreatedDate DESC", c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IDictionary<string, object?>?> GetQuotationByIdAsync(
            int quotationId,
            string? userEmail = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_GetById", c);
            cmd.Parameters.AddWithValue("@Id", quotationId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetQuotationDetailsAsync(
            int quotationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_QuotationDetails_GetByQuotation", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetQuotationsAsync(
            int page,
            int limit,
            string? search,
            int? locationId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_GetList", c);

            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();

            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetQuotationResponsesAsync(
            int page,
            int limit,
            string? search,
            IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            int offset = Math.Max(0, (page - 1) * limit);

            var conditions = new List<string>();
            if (!string.IsNullOrWhiteSpace(search))
            {
                string escaped = search.Replace("'", "''");
                conditions.Add($"(q.QuotationNumber LIKE '%{escaped}%' OR c.FirstName LIKE '%{escaped}%' OR c.LastName LIKE '%{escaped}%' OR c.Company LIKE '%{escaped}%' OR c.Email LIKE '%{escaped}%' OR qr.Note LIKE '%{escaped}%' OR qr.ResponseType LIKE '%{escaped}%')");
            }
            // Location-bound staff: only quotations of their locations. Ids are ints from the caller's claims.
            if (locationIds != null)
                conditions.Add($"s.LocationId IN ({string.Join(",", locationIds)})");
            string whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";

            string countSql = $@"
                SELECT COUNT(1)
                FROM dbo.WN_QuotationResponses qr WITH (NOLOCK)
                LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = qr.QuotationId
                LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = COALESCE(qr.RespondedByCustomerId, q.CustomerId)
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                {whereClause};";

            await using var countCmd = new SqlCommand(countSql, c);
            int total = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

            string sql = $@"
                SELECT 
                    qr.Id,
                    qr.QuotationId,
                    qr.Version,
                    qr.ResponseType,
                    qr.Note,
                    qr.RespondedByUserId,
                    qr.RespondedByCustomerId,
                    qr.RespondedDate,
                    q.QuotationNumber,
                    q.Status AS QuotationStatus,
                    COALESCE(NULLIF(LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))), ''), c.Company, 'Customer') AS CustomerName,
                    c.Email AS CustomerEmail,
                    c.PhoneNumber AS CustomerPhone,
                    s.Name AS SpaceName
                FROM dbo.WN_QuotationResponses qr WITH (NOLOCK)
                LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = qr.QuotationId
                LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = COALESCE(qr.RespondedByCustomerId, q.CustomerId)
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                {whereClause}
                ORDER BY qr.RespondedDate DESC
                OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY;";

            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            var resRows = await ReadAll(r);
            return (resRows, total);
        }

        /// <summary>The batch ConvertQuotationToBookingAsync runs after the procedure (booking totals, deposit, invoices).</summary>
        public const string ConvertSyncSql = @"
                    UPDATE dbo.WN_Bookings
                    SET MonthlyRent = @MonthlyRent,
                        SubtotalAmount = @SubtotalAmount,
                        BillingPeriodMonths = @BPM,
                        AdvanceRentMonths = @BPM,
                        SecurityDepositMonths = @SecMonths,
                        SecurityDepositRequired = @SecurityDeposit,
                        DiscountType = @DiscountType,
                        DiscountPercentage = @DiscountPct,
                        DiscountValue = @DiscountVal,
                        DiscountAmount = @DiscountVal,
                        WHTRate = @WhtRate
                    WHERE Id = @BookingId;

                    -- WHT invoice flag travels with the quotation (rate already copied above as WHTRate).
                    IF COL_LENGTH('dbo.WN_Bookings', 'SendWhtInvoice') IS NOT NULL AND COL_LENGTH('dbo.WN_Quotations', 'SendWhtInvoice') IS NOT NULL
                        EXEC sp_executesql
                            N'UPDATE b SET SendWhtInvoice = ISNULL(q.SendWhtInvoice, 0)
                                FROM dbo.WN_Bookings b JOIN dbo.WN_Quotations q ON q.Id = @QID
                               WHERE b.Id = @BID',
                            N'@QID INT, @BID INT', @QID = @QuotationId, @BID = @BookingId;

                    UPDATE dbo.WN_BookingDetails
                    SET SecurityDeposit = @SecurityDeposit
                    WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId);

                    UPDATE dbo.WN_Invoices
                    SET AdvanceRentMonths = @BPM,
                        BillingPeriodMonths = @BPM,
                        SecurityDepositMonths = @SecMonths,
                        SecurityDepositAmount = @SecurityDeposit
                    WHERE BookingId = @BookingId;";

        private const string ConvertDetailDepositWhere = "WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId);";

        /// <summary>
        /// <see cref="ConvertSyncSql"/>; for a multi-room booking the deposit goes on the first detail row only (the other rooms' rows keep 0).
        /// A single-room booking gets today's text unchanged.
        /// </summary>
        public static string ConvertSyncSqlFor(bool multiRoom) => multiRoom
            ? ConvertSyncSql.Replace(ConvertDetailDepositWhere,
                "WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId) AND Id = (SELECT MIN(d.Id) FROM dbo.WN_BookingDetails d WHERE d.BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId));")
            : ConvertSyncSql;

        /// <summary>
        /// The first row of the convert procedure's first result set; but MRQ_05 can answer a later error row (BookingId NULL, ErrorMessage set,
        /// the transaction rolled back) AFTER the success row WN_Bookings_Insert returned. Every later result set is read, and such an error row
        /// replaces the success row, so a rolled-back conversion never reports its booking id.
        /// A first row that already carries an ErrorMessage is answered at once, with no further result set read: after WN_Bookings_Insert
        /// rolls back, the next result set only raises the "transaction count" error (266), which would hide the clean message.
        /// </summary>
        public static async Task<Dictionary<string, object?>> ReadConvertResultAsync(System.Data.Common.DbDataReader r)
        {
            var result = new Dictionary<string, object?>();
            if (await r.ReadAsync())
                result = new Dictionary<string, object?>(ToDict(r), StringComparer.OrdinalIgnoreCase);
            if (result.TryGetValue("ErrorMessage", out var firstErr) && firstErr != null && firstErr is not DBNull && !string.IsNullOrWhiteSpace(firstErr.ToString()))
                return result;
            while (await r.NextResultAsync())
            {
                if (!await r.ReadAsync()) continue;
                var later = new Dictionary<string, object?>(ToDict(r), StringComparer.OrdinalIgnoreCase);
                if (later.TryGetValue("ErrorMessage", out var err) && err != null && !string.IsNullOrWhiteSpace(err.ToString()))
                    return later;
            }
            return result;
        }

        public async Task<IDictionary<string, object?>> ConvertQuotationToBookingAsync(
            int quotationId,
            int? createdById)
        {
            await using var c = await Open();
            
            var quotation = await GetQuotationByIdAsync(quotationId);

            await using var cmd = SP("dbo.WN_Quotations_ConvertToBooking", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            var result = await ReadConvertResultAsync(r);
            await r.CloseAsync();

            if (result.TryGetValue("BookingId", out var bIdObj) && bIdObj != null && Convert.ToInt32(bIdObj) > 0 && quotation != null)
            {
                int bookingId = Convert.ToInt32(bIdObj);
                // Rent schedule: the quotation's table (if it has one) becomes the booking's (CQ_01; nothing happens without the tables or rows).
                // The booking already exists (the procedure committed), so a failure cannot undo it: try twice, and if it still fails the invoice paths
                // heal it before billing (EnsureBookingScheduleFromQuotationAsync) and fail loudly if they cannot, so a booking never bills from contract totals.
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try { await RentScheduleBookingRepository.CopyQuotationScheduleToBookingAsync(c, quotationId, bookingId); break; }
                    catch (Exception ex) { Console.WriteLine($"[RentSchedule] copy quotation {quotationId} -> booking {bookingId} failed (attempt {attempt}): {ex.Message}"); }
                }
                
                int capacity = quotation.TryGetValue("Capacity", out var capObj) && capObj != null ? Convert.ToInt32(capObj) : 1;
                decimal perSeatPrice = quotation.TryGetValue("PerSeatBasePrice", out var psObj) && psObj != null ? Convert.ToDecimal(psObj) : 0m;
                decimal monthlyPrice = quotation.TryGetValue("MonthlyBasePrice", out var mbObj) && mbObj != null ? Convert.ToDecimal(mbObj) : 0m;
                int bpm = quotation.TryGetValue("BillingPeriodMonths", out var bpmObj) && bpmObj != null ? Convert.ToInt32(bpmObj) : 3;
                // Stored months (no default: NULL / 0 = no deposit) and stored amount.
                int secMonths = quotation.TryGetValue("SecurityDepositMonths", out var smObj) && smObj != null && smObj is not DBNull ? Convert.ToInt32(smObj) : 0;
                decimal secDeposit = quotation.TryGetValue("SecurityDeposit", out var sdObj) && sdObj != null && sdObj is not DBNull ? Convert.ToDecimal(sdObj) : 0m;
                string discountType = quotation.TryGetValue("DiscountType", out var dtObj) && dtObj != null ? dtObj.ToString()! : "Percentage";
                decimal discountPct = quotation.TryGetValue("DiscountPercentage", out var dpObj) && dpObj != null ? Convert.ToDecimal(dpObj) : 0m;
                decimal discountVal = quotation.TryGetValue("DiscountValue", out var dvObj) && dvObj != null && Convert.ToDecimal(dvObj) > 0
                    ? Convert.ToDecimal(dvObj)
                    : (quotation.TryGetValue("DiscountAmount", out var daObj) && daObj != null ? Convert.ToDecimal(daObj) : 0m);
                decimal subtotal = quotation.TryGetValue("SubtotalAmount", out var stObj) && stObj != null ? Convert.ToDecimal(stObj) : 0m;
                // The booking gets the quotation's WN_WHTaxRate Id only when the quotation has WHT ticked; otherwise no WHT rate.
                // Q7: the booking copies the quotation's offer snapshot without re-evaluating WN_Offers, EXCEPT when the quotation is past
                // its ValidUntil day (Pakistan date, QuotationValidity): then the booking has no offer and its deposit is the one without it.
                var offerSnap = await OfferSnapshotStore.ReadOneAsync(c, OfferEntity.Quotation, quotationId);
                bool hasOffer = offerSnap?.HasOffer == true;
                bool offerExpired = hasOffer && quotation.TryGetValue("ValidUntil", out var vuObj) && vuObj is not null && vuObj is not DBNull
                    && !OfferPricing.QuotationKeepsOffer(Convert.ToDateTime(vuObj), _clock.Today);
                // OFFER_02: a table quotation's rows carry the offer; past its validity the booking's rows lose it too (and the deposit goes back to the full one).
                bool tableOffer = offerExpired && await RentScheduleBookingRepository.QuotationHasOfferRowsAsync(c, quotationId);
                bool quotationSendsWht = await GetQuotationSendWhtInvoiceAsync(quotationId);
                var whtObj = WhtIdValue(quotation, "WithholdingTaxRate");
                decimal? whtRate = quotationSendsWht && whtObj is not null ? Convert.ToDecimal(whtObj) : null;

                decimal resolvedMonthlyRent = monthlyPrice > 0 ? monthlyPrice : (perSeatPrice > 0 ? perSeatPrice * Math.Max(1, capacity) : (subtotal > 0 && bpm > 0 ? subtotal / bpm : 0m));
                if (resolvedMonthlyRent <= 0 && subtotal > 0) resolvedMonthlyRent = subtotal;

                // The booking gets the quotation's stored deposit; an older quotation with months but no amount (private
                // office only) = months x monthly rent x (1 - rent discount); otherwise none (SecurityDepositRules).
                var depositKind = SecurityDepositRules.KindOf(null, quotation.TryGetValue("SpaceTypeName", out var stnObj) ? stnObj?.ToString() : null);
                decimal depositDiscount = SecurityDepositRules.DiscountFraction(discountType,
                    SecurityDepositRules.IsFixedDiscount(discountType) ? discountVal : discountPct, resolvedMonthlyRent);
                decimal resolvedSecDeposit = SecurityDepositRules.Stored(depositKind, secDeposit, secMonths, resolvedMonthlyRent, depositDiscount);
                if (hasOffer && !offerExpired) resolvedSecDeposit = offerSnap!.FinalSecurityDeposit ?? resolvedSecDeposit;   // the final deposit, even when 0
                else if (offerExpired && tableOffer)
                    resolvedSecDeposit = OfferPricing.UndoDeposit(offerSnap!.FinalSecurityDeposit ?? secDeposit, secMonths, offerSnap.OfferDiscountType, offerSnap.OfferDiscountValue ?? 0m, offerSnap.OfferApplyToDeposit ?? false);   // the table's own full deposit
                else if (offerExpired) resolvedSecDeposit = SecurityDepositRules.Amount(secMonths, resolvedMonthlyRent, depositDiscount);   // no offer: months x rent less the manual discount
                if (resolvedSecDeposit <= 0m) secMonths = 0;

                bool multiRoom = await BookingRoomsRepository.IsMultiRoomQuotationAsync(c, quotationId);
                string syncSql = ConvertSyncSqlFor(multiRoom);

                syncSql = syncSql.Replace("WHTRate = @WhtRate", (await WhtIdColumnAsync(c, "dbo.WN_Bookings", "WHTRate")) + " = @WhtRate");
                await using var syncCmd = new SqlCommand(syncSql, c);
                syncCmd.Parameters.AddWithValue("@MonthlyRent", resolvedMonthlyRent);
                syncCmd.Parameters.AddWithValue("@SubtotalAmount", subtotal > 0 ? subtotal : (resolvedMonthlyRent * bpm));
                syncCmd.Parameters.AddWithValue("@BPM", bpm);
                syncCmd.Parameters.AddWithValue("@SecMonths", secMonths);
                syncCmd.Parameters.AddWithValue("@SecurityDeposit", resolvedSecDeposit);
                syncCmd.Parameters.AddWithValue("@DiscountType", discountType);
                syncCmd.Parameters.AddWithValue("@DiscountPct", discountPct);
                syncCmd.Parameters.AddWithValue("@DiscountVal", discountVal);
                syncCmd.Parameters.AddWithValue("@WhtRate", (object?)whtRate ?? DBNull.Value);
                syncCmd.Parameters.AddWithValue("@BookingId", bookingId);
                syncCmd.Parameters.AddWithValue("@QuotationId", quotationId);
                await syncCmd.ExecuteNonQueryAsync();

                if (hasOffer && !offerExpired)
                    await OfferSnapshotStore.CopyQuotationToBookingAsync(c, quotationId, bookingId);
                else if (offerExpired)
                {
                    // The booking keeps no offer; the deposit records the procedure made from the quotation's (offer-reduced) deposit follow the full one.
                    await OfferSnapshotStore.ClearAsync(c, OfferEntity.Booking, bookingId);
                    if (tableOffer)
                    {
                        await RentScheduleBookingRepository.RemoveOfferFromBookingRowsAsync(c, bookingId, resolvedSecDeposit);
                        if (multiRoom) await BookingRoomsRepository.RemoveOfferFromRoomRowsAsync(c, bookingId, resolvedSecDeposit);   // each room's rows too
                    }
                    await using var depCmd = new SqlCommand(@"
                        UPDATE dbo.WN_SecurityDeposits SET Amount = @SD WHERE BookingId = @BID AND RefId IS NULL AND @SD > 0;
                        UPDATE dbo.WN_BookingLines SET UnitPrice = CASE WHEN @SDM > 0 THEN @SD / @SDM ELSE @SD END, Quantity = CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END
                        WHERE BookingId = @BID AND ChargeTypeId = 2 AND @SD > 0;", c);
                    depCmd.Parameters.AddWithValue("@SD", resolvedSecDeposit);
                    depCmd.Parameters.AddWithValue("@SDM", secMonths);
                    depCmd.Parameters.AddWithValue("@BID", bookingId);
                    await depCmd.ExecuteNonQueryAsync();
                }
            }

            return result;
        }



        public async Task<IDictionary<string, object?>> AcceptQuotationAsync(int quotationId, int version, int customerId, string? note, int? userId)
        {
            await using var c = await Open();

            var q = await GetQuotationByIdAsync(quotationId);
            if (q == null) throw new InvalidOperationException("Quotation not found.");

            int ownerCustId = Convert.ToInt32(q["CustomerId"]);
            if (ownerCustId != customerId)
                throw new UnauthorizedAccessException("Unauthorized: Quotation does not belong to this customer.");

            string status = q["Status"]?.ToString() ?? "";
            if (!status.Equals("Sent", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Quotation is in '{status}' state and cannot be accepted (must be Sent).");

            string qNo = q["QuotationNumber"]?.ToString() ?? "";
            await UpdateQuotationStatusAsync(quotationId, "Accepted");

            const string respSql = @"
INSERT INTO dbo.WN_QuotationResponses (QuotationId, Version, ResponseType, Note, RespondedByUserId, RespondedByCustomerId, RespondedDate)
VALUES (@QuotationId, @Version, 'Accepted', @Note, @UserId, @CustomerId, SYSUTCDATETIME())";
            await using (var respCmd = new SqlCommand(respSql, c))
            {
                respCmd.Parameters.AddWithValue("@QuotationId", quotationId);
                respCmd.Parameters.AddWithValue("@Version", version);
                respCmd.Parameters.AddWithValue("@Note", (object?)note ?? DBNull.Value);
                respCmd.Parameters.AddWithValue("@UserId", (object?)userId ?? DBNull.Value);
                respCmd.Parameters.AddWithValue("@CustomerId", customerId);
                await respCmd.ExecuteNonQueryAsync();
            }

            string msg = $"Quotation {qNo} (Version {version}) was accepted by the customer.";
            await AddQuotationActivityAsync(quotationId, version, "Accepted", msg, userId, note);

            return new Dictionary<string, object?>
            {
                { "QuotationId", quotationId },
                { "Version", version },
                { "Status", "Accepted" },
                { "Note", note }
            };
        }

        public async Task<IDictionary<string, object?>> DeclineQuotationAsync(int quotationId, int version, int customerId, string note, int? userId)
        {
            if (string.IsNullOrWhiteSpace(note))
                throw new ArgumentException("Decline reason note is mandatory.");

            await using var c = await Open();

            var q = await GetQuotationByIdAsync(quotationId);
            if (q == null) throw new InvalidOperationException("Quotation not found.");

            int ownerCustId = Convert.ToInt32(q["CustomerId"]);
            if (ownerCustId != customerId)
                throw new UnauthorizedAccessException("Unauthorized: Quotation does not belong to this customer.");

            string status = q["Status"]?.ToString() ?? "";
            if (!status.Equals("Sent", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Quotation is in '{status}' state and cannot be declined (must be Sent).");

            string qNo = q["QuotationNumber"]?.ToString() ?? "";
            await UpdateQuotationStatusAsync(quotationId, "Declined");

            const string respSql = @"
INSERT INTO dbo.WN_QuotationResponses (QuotationId, Version, ResponseType, Note, RespondedByUserId, RespondedByCustomerId, RespondedDate)
VALUES (@QuotationId, @Version, 'Declined', @Note, @UserId, @CustomerId, SYSUTCDATETIME())";
            await using (var respCmd = new SqlCommand(respSql, c))
            {
                respCmd.Parameters.AddWithValue("@QuotationId", quotationId);
                respCmd.Parameters.AddWithValue("@Version", version);
                respCmd.Parameters.AddWithValue("@Note", note);
                respCmd.Parameters.AddWithValue("@UserId", (object?)userId ?? DBNull.Value);
                respCmd.Parameters.AddWithValue("@CustomerId", customerId);
                await respCmd.ExecuteNonQueryAsync();
            }

            string msg = $"Quotation {qNo} (Version {version}) was declined by the customer.";
            await AddQuotationActivityAsync(quotationId, version, "Declined", msg, userId, note);

            return new Dictionary<string, object?>
            {
                { "QuotationId", quotationId },
                { "Version", version },
                { "Status", "Declined" },
                { "Note", note }
            };
        }

        /// <summary>The copy a new quotation version is saved with (Draft); it keeps the deposit months and amount.</summary>
        public const string QuotationNewVersionInsertSql = @"
INSERT INTO dbo.WN_Quotations (
    QuotationNumber, QuotationDate, ValidUntil, CustomerId, SpaceId, StartDateTime, EndDateTime,
    SubtotalAmount, DiscountPercentage, DiscountAmount, TotalAmount, Remarks, Status,
    Version, IsActive, CreatedById, DiscountType, SecurityDeposit, SecurityDepositMonths, FloorId, BillingPeriodMonths
)
VALUES (
    @QuotationNumber, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE), @ValidUntil, @CustomerId, @SpaceId, @StartDateTime, @EndDateTime,
    @SubtotalAmount, @DiscountPercentage, @DiscountAmount, @TotalAmount, @Remarks, 'Draft',
    @Version, 1, @CreatedById, @DiscountType, @SecurityDeposit, @SecurityDepositMonths, @FloorId, @BillingPeriodMonths
);
SELECT SCOPE_IDENTITY() AS NewId;";

        /// <summary>
        /// A new quotation version copies the source's stored deposit amount AND months as they are (no default months:
        /// a missing value stays NULL), so the version bills the same deposit (SecurityDepositRules).
        /// </summary>
        public static (object Amount, object Months) QuotationVersionDeposit(IDictionary<string, object?> source) =>
            (source.TryGetValue("SecurityDeposit", out var sd) && sd is not null && sd is not DBNull ? sd : 0m,
             source.TryGetValue("SecurityDepositMonths", out var sm) && sm is not null && sm is not DBNull ? sm : 0);

        /// <summary>@LocationIds of the user procedures (USR_02): NULL for no locations. An empty list must not be sent as ""
        /// (STRING_SPLIT gives one blank value, which the procedures refuse as error 51010 / 51017).</summary>
        public static object LocationIdsCsv(IEnumerable<int>? locationIds)
        {
            var ids = locationIds?.Where(id => id > 0).Distinct().ToList();
            return ids is null || ids.Count == 0 ? DBNull.Value : string.Join(",", ids);
        }

        public async Task<IDictionary<string, object?>> CreateQuotationNewVersionAsync(int quotationId, int? createdById)
        {
            await using var c = await Open();

            var source = await GetQuotationByIdAsync(quotationId);
            if (source == null) throw new InvalidOperationException("Source quotation not found.");

            string qNo = source["QuotationNumber"]?.ToString() ?? "";
            int srcVersion = Convert.ToInt32(source["Version"]);

            var allRows = await GetQuotationsByCustomerAsync(Convert.ToInt32(source["CustomerId"]));
            int maxVersion = allRows.Where(r => r["QuotationNumber"]?.ToString() == qNo)
                                   .Select(r => Convert.ToInt32(r["Version"]))
                                   .DefaultIfEmpty(srcVersion)
                                   .Max();
            int newVersion = maxVersion + 1;

            // Restrict discount type to fixed accepted values only
            string rawDiscountType = source.TryGetValue("DiscountType", out var dtObj) && dtObj != null ? dtObj.ToString()!.Trim() : "Percentage";
            string discountType = rawDiscountType.Equals("Amount", StringComparison.OrdinalIgnoreCase) || rawDiscountType.Equals("Fixed", StringComparison.OrdinalIgnoreCase)
                ? (rawDiscountType.Equals("Fixed", StringComparison.OrdinalIgnoreCase) ? "Fixed" : "Amount")
                : "Percentage";

            await using var cmd = new SqlCommand(QuotationNewVersionInsertSql, c);
            cmd.Parameters.AddWithValue("@QuotationNumber", qNo);
            cmd.Parameters.AddWithValue("@ValidUntil", Convert.ToDateTime(source["ValidUntil"]));
            cmd.Parameters.AddWithValue("@CustomerId", source["CustomerId"]);
            cmd.Parameters.AddWithValue("@SpaceId", source["SpaceId"]);
            cmd.Parameters.AddWithValue("@StartDateTime", Convert.ToDateTime(source["StartDateTime"]));
            cmd.Parameters.AddWithValue("@EndDateTime", Convert.ToDateTime(source["EndDateTime"]));
            cmd.Parameters.AddWithValue("@SubtotalAmount", source["SubtotalAmount"]);
            cmd.Parameters.AddWithValue("@DiscountPercentage", source["DiscountPercentage"]);
            cmd.Parameters.AddWithValue("@DiscountAmount", source["DiscountAmount"]);
            cmd.Parameters.AddWithValue("@TotalAmount", source["TotalAmount"]);
            cmd.Parameters.AddWithValue("@Remarks", source["Remarks"] ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Version", newVersion);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DiscountType", discountType);
            var (depositAmount, depositMonths) = QuotationVersionDeposit(source);
            cmd.Parameters.AddWithValue("@SecurityDeposit", depositAmount);
            cmd.Parameters.AddWithValue("@SecurityDepositMonths", depositMonths);
            cmd.Parameters.AddWithValue("@FloorId", source.TryGetValue("FloorId", out var fid) && fid != null ? fid : DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodMonths", source.TryGetValue("BillingPeriodMonths", out var bpm) && bpm != null ? bpm : 3);

            var newIdObj = await cmd.ExecuteScalarAsync();
            int newQuotationId = Convert.ToInt32(newIdObj);

            // The new version carries the source's offer snapshot (its price and space are unchanged); defensive before OFFER_01.
            await OfferSnapshotStore.CopyQuotationToQuotationAsync(c, quotationId, newQuotationId);

            var details = await GetQuotationDetailsAsync(quotationId);
            const string detSql = @"
INSERT INTO dbo.WN_QuotationDetails (QuotationId, FeeType, Description, Quantity, UnitPrice, Amount, CreatedById)
VALUES (@QuotationId, @FeeType, @Description, @Quantity, @UnitPrice, @Amount, @CreatedById)";

            foreach (var d in details)
            {
                await using var detCmd = new SqlCommand(detSql, c);
                detCmd.Parameters.AddWithValue("@QuotationId", newQuotationId);
                detCmd.Parameters.AddWithValue("@FeeType", d["FeeType"] ?? DBNull.Value);
                detCmd.Parameters.AddWithValue("@Description", d["Description"] ?? DBNull.Value);
                detCmd.Parameters.AddWithValue("@Quantity", d["Quantity"] ?? 1);
                detCmd.Parameters.AddWithValue("@UnitPrice", d["UnitPrice"] ?? 0);
                detCmd.Parameters.AddWithValue("@Amount", d["Amount"] ?? 0);
                detCmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
                await detCmd.ExecuteNonQueryAsync();
            }

            string msg = $"Version {newVersion} created from Version {srcVersion}.";
            await AddQuotationActivityAsync(newQuotationId, newVersion, "VersionCreated", msg, createdById);

            return new Dictionary<string, object?>
            {
                { "NewQuotationId", newQuotationId },
                { "NewVersion", newVersion },
                { "QuotationNumber", qNo },
                { "Status", "Draft" }
            };
        }

        public async Task<int> GetNextQuotationVersionAsync(int quotationId)
        {
            await using var c = await Open();
            const string sql = @"SELECT ISNULL(MAX(v.Version), 0) + 1 FROM dbo.WN_Quotations q
JOIN dbo.WN_Quotations v ON v.QuotationNumber = q.QuotationNumber AND v.CustomerId = q.CustomerId
WHERE q.Id = @Id";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            var o = await cmd.ExecuteScalarAsync();
            int next = o == null || o is DBNull ? 0 : Convert.ToInt32(o);
            if (next < 2) throw new InvalidOperationException("Source quotation not found.");
            return next;
        }

        public async Task MarkQuotationAsNewVersionAsync(int quotationId, int version)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("UPDATE dbo.WN_Quotations SET Version = @V, Status = 'Draft', IsActive = 1 WHERE Id = @Id", c);
            cmd.Parameters.Add("@V", SqlDbType.Int).Value = version;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = quotationId;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetQuotationVersionsAsync(int quotationId)
        {
            await using var c = await Open();
            var q = await GetQuotationByIdAsync(quotationId);
            if (q == null) return new List<IDictionary<string, object?>>();

            string qNo = q["QuotationNumber"]?.ToString() ?? "";
            var rows = await GetQuotationsByCustomerAsync(Convert.ToInt32(q["CustomerId"]));
            return rows.Where(r => r["QuotationNumber"]?.ToString() == qNo)
                       .OrderBy(r => Convert.ToInt32(r["Version"]))
                       .ToList();
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetQuotationActivitiesAsync(int? quotationId, int limit, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();

            var conditions = new List<string>();
            if (quotationId.HasValue) conditions.Add($"a.QuotationId = {quotationId.Value}");
            // Location ids are ints from the caller's claims, never user text.
            if (locationIds != null)
                conditions.Add($@"EXISTS (SELECT 1 FROM dbo.WN_Quotations q WITH (NOLOCK)
                    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                    WHERE q.Id = a.QuotationId AND s.LocationId IN ({string.Join(",", locationIds)}))");
            string whereClause = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
            string sql = $"SELECT TOP ({limit}) a.* FROM dbo.WN_QuotationActivities a {whereClause} ORDER BY a.CreatedDate DESC";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task SendQuotationStatusAsync(int quotationId, string status, int? userId)
        {
            await using var c = await Open();

            var q = await GetQuotationByIdAsync(quotationId);
            if (q == null) throw new InvalidOperationException("Quotation not found.");

            string qNo = q["QuotationNumber"]?.ToString() ?? "";
            int ver = Convert.ToInt32(q["Version"]);

            await UpdateQuotationStatusAsync(quotationId, status);

            string msg = $"Quotation {qNo} (Version {ver}) status changed to {status}.";
            await AddQuotationActivityAsync(quotationId, ver, "Sent", msg, userId);
        }

        public async Task<(int? Id, string? PublicId)> GetUserIdByEmailAsync(string email)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetByEmail", c);
            cmd.Parameters.AddWithValue("@Email", email);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        (row.TryGetValue("IdGUID", out var idg) && idg is not null) ? idg.ToString() : (row.TryGetValue("PublicId", out var g) ? g?.ToString() : null));
            }
            return (null, null);
        }

        public async Task<IDictionary<string, object?>?> GetUserByEmailAsync(string email)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetByEmail", c);
            cmd.Parameters.AddWithValue("@Email", email);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<(int? Id, bool IsActive)?> CheckUserEmailStatusAsync(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            await using var c = await Open();
            await using var cmd = new SqlCommand("SELECT TOP 1 Id, IsActive FROM dbo.WN_Users WITH (NOLOCK) WHERE Email = @Email", c);
            cmd.Parameters.Add(new SqlParameter("@Email", SqlDbType.NVarChar, 256) { Value = email.Trim() });
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var id = r.IsDBNull(0) ? (int?)null : r.GetInt32(0);
                var active = !r.IsDBNull(1) && Convert.ToBoolean(r.GetValue(1));
                return (id, active);
            }
            return null;
        }

        public async Task<WorkNest.Application.DTOs.Auth.UserSignInStatus?> GetUserSignInStatusAsync(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            await using var c = await Open();
            await using var cmd = new SqlCommand(
                "SELECT TOP 1 Id, IsActive, PasswordHash FROM dbo.WN_Users WITH (NOLOCK) WHERE Email = @Email ORDER BY IsActive DESC, Id DESC", c);
            cmd.Parameters.Add(new SqlParameter("@Email", SqlDbType.NVarChar, 256) { Value = email.Trim() });
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            return new WorkNest.Application.DTOs.Auth.UserSignInStatus(
                r.GetInt32(0),
                !r.IsDBNull(1) && Convert.ToBoolean(r.GetValue(1)),
                r.IsDBNull(2) ? null : Convert.ToString(r.GetValue(2)));
        }

        public async Task<IDictionary<string, object?>?> GetUserByIdAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetById", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IDictionary<string, object?>?> GetUserByPublicIdAsync(Guid publicId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetByPublicId", c);
            cmd.Parameters.AddWithValue("@PublicId", publicId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetUsersAsync(int page, int limit, string? search, int? locationId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<Dictionary<int, (int? ManagerId, string? ManagerName)>> GetUserManagerMapAsync(IEnumerable<int> userIds)
        {
            var ids = userIds.Distinct().ToList();
            var result = new Dictionary<int, (int?, string?)>();
            if (ids.Count == 0) return result;

            await using var c = await Open();
            var names = string.Join(",", ids.Select((_, i) => "@U" + i));
            await using var cmd = new SqlCommand($@"
                SELECT u.Id, u.ManagerId,
                       COALESCE(NULLIF(m.Name, N''), NULLIF(m.UserName, N''), m.Email) AS ManagerName
                FROM dbo.WN_Users u WITH (NOLOCK)
                LEFT JOIN dbo.WN_Users m WITH (NOLOCK) ON m.Id = u.ManagerId
                WHERE u.Id IN ({names})", c);
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue("@U" + i, ids[i]);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                result[r.GetInt32(0)] = (r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2));
            return result;
        }

        public async Task<List<WorkNest.Application.DTOs.User.EligibleManagerDto>> GetEligibleManagersAsync(IReadOnlyCollection<int> locationIds)
        {
            var locations = locationIds.Where(x => x > 0).Distinct().ToList();
            if (locations.Count == 0) return new List<WorkNest.Application.DTOs.User.EligibleManagerDto>();

            await using var c = await Open();
            await using var cmd = new SqlCommand(@"
                SELECT DISTINCT m.Id,
                       COALESCE(NULLIF(m.Name, N''), NULLIF(m.UserName, N''), m.Email) AS Name
                FROM dbo.WN_Users m WITH (NOLOCK)
                WHERE m.IsActive = 1 AND m.RoleId = 18
                  AND (
                    m.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, N','))
                    OR EXISTS (
                        SELECT 1
                        FROM dbo.WN_UserLocations ul WITH (NOLOCK)
                        WHERE ul.UserId = m.Id
                          AND ul.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, N','))
                    )
                  )
                ORDER BY Name, m.Id", c);
            cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = string.Join(",", locations);
            await using var r = await cmd.ExecuteReaderAsync();
            var result = new List<WorkNest.Application.DTOs.User.EligibleManagerDto>();
            while (await r.ReadAsync())
                result.Add(new WorkNest.Application.DTOs.User.EligibleManagerDto
                {
                    Id = r.GetInt32(0),
                    Name = r.IsDBNull(1) ? string.Empty : r.GetString(1)
                });
            return result;
        }

        /// <summary>
        /// The bookings of user @UserId (alias b): booked under their user id, or under their customer code (a booking staff
        /// made for the customer).
        /// </summary>
        private const string UserBookingsFilter =
            "(b.UserId = @UserId OR b.CustomerCode IN (SELECT c.Code FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.UserId = @UserId AND c.Code IS NOT NULL))";

        /// <summary>
        /// The payments of user @UserId's bookings: on the booking itself, or on one of its invoices. Status and method as the
        /// Payments list shows them (WN_Payments_GetList). Newest first.
        /// </summary>
        public async Task<IEnumerable<IDictionary<string, object?>>> GetUserPaymentHistoryAsync(int userId)
        {
            await using var c = await Open();
            string sql = @"
                WITH bk AS (SELECT b.Id FROM dbo.WN_Bookings b WITH (NOLOCK) WHERE b.IsDeleted = 0 AND " + UserBookingsFilter + @")
                SELECT p.Id AS PaymentId, p.IdGUID AS PaymentPublicId, p.Amount, p.StatusId,
                       ISNULL(pm.Label, 'Bank Transfer / Challan') AS PaymentMethod,
                       CASE WHEN ISNULL(p.StatusId, 1) = 2 THEN 'Paid' WHEN ISNULL(p.StatusId, 1) = 3 THEN 'Failed'
                            WHEN ISNULL(p.StatusId, 1) = 4 THEN 'Refunded' WHEN ISNULL(p.StatusId, 1) = 5 THEN 'Cancelled' ELSE 'Pending' END AS PaymentStatus,
                       p.TransactionRef, p.PaidOn, p.CreatedOn, p.BookingIdInt AS BookingId, p.InvoiceId
                FROM dbo.WN_Payments p WITH (NOLOCK)
                LEFT JOIN dbo.WN_PaymentMethods pm WITH (NOLOCK) ON pm.Id = p.PaymentMethodId
                WHERE p.BookingIdInt IN (SELECT Id FROM bk)
                   OR p.InvoiceId IN (SELECT i.Id FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.BookingId IN (SELECT Id FROM bk))
                ORDER BY ISNULL(p.PaidOn, p.CreatedOn) DESC, p.Id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetUserHistoryAsync(int userId)
        {
            await using var c = await Open();
            string sql = @"
                SELECT
                    b.Id            AS BookingId,
                    b.IdGUID        AS BookingPublicId,
                    s.Name          AS SpaceName,
                    s.Code          AS SpaceCode,
                    ISNULL(st.Name, st.Description) AS SpaceTypeName,
                    b.StartOn, b.EndOn,
                    bs.Label        AS BookingStatus,
                    bp.Label        AS BillingPeriod,
                    ISNULL(b.SubtotalAmount, b.TotalAmount) AS RoomPrice,
                    b.TotalAmount,
                    b.BookingStatusId,
                    b.CreatedOn     AS BookedOn
                FROM dbo.WN_Bookings        b  WITH (NOLOCK)
                LEFT JOIN dbo.WN_Spaces          s  WITH (NOLOCK) ON s.Id  = b.SpaceId
                LEFT JOIN dbo.WN_SpaceTypes      st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                LEFT JOIN dbo.WN_SpacePricing    sp WITH (NOLOCK) ON sp.Id = b.PricingId
                LEFT JOIN dbo.WN_BillingPeriods  bp WITH (NOLOCK) ON bp.Id = sp.BillingPeriodId
                LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
                WHERE b.IsDeleted = 0
                  AND " + UserBookingsFilter + @"
                ORDER BY b.CreatedOn DESC;";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int? Id, string? PublicId)> CreateUserAsync(string email, string? passwordHash, string? name, string? phone, int? roleId, int? companyId, int? cityId, string? address, string? cnic, string? avatarUrl, string? notes, int? createdById, int? locationId = null, int? managerId = null, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_Insert", c);
            cmd.Parameters.AddWithValue("@Email", email);
            cmd.Parameters.AddWithValue("@PasswordHash", (object?)passwordHash ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RoleId", (object?)roleId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CityId", (object?)cityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CnicOrPassport", (object?)cnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AvatarUrl", (object?)avatarUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ManagerId", (object?)managerId ?? DBNull.Value);
            cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value =
                LocationIdsCsv(locationIds);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        (row.TryGetValue("IdGUID", out var idg) && idg is not null) ? idg.ToString() : (row.TryGetValue("PublicId", out var g) ? g?.ToString() : null));
            }
            return (null, null);
        }

        public async Task<int?> SetUserPasswordAsync(int id, string password)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_SetPassword", c);
            cmd.Parameters.AddWithValue("@UserId", id);
            cmd.Parameters.Add("@Password", System.Data.SqlDbType.NVarChar, 500).Value = password;
            try
            {
                return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 2812)
            {
                return null; // PW_01 not run yet
            }
        }

        public async Task UpdateUserAsync(int id, string? name, string? phone, int? companyId, int? cityId, string? address, string? cnic, string? avatarUrl, string? notes, int? locationId = null, string? email = null,
            int? managerId = null, bool managerIdSpecified = false, IReadOnlyCollection<int>? locationIds = null, bool locationIdsSpecified = false, bool locationIdSpecified = false)
        {
            await using var c = await Open();
            try
            {
                await using var cmd = SP("dbo.WN_Users_Update", c);
                cmd.Parameters.AddWithValue("@Id", id);
                cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CityId", (object?)cityId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CnicOrPassport", (object?)cnic ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@AvatarUrl", (object?)avatarUrl ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Email", (object?)email ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ManagerId", (object?)managerId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ManagerIdSpecified", managerIdSpecified);
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value =
                    LocationIdsCsv(locationIds);
                cmd.Parameters.AddWithValue("@LocationIdsSpecified", locationIdsSpecified);
                cmd.Parameters.AddWithValue("@LocationIdSpecified", locationIdSpecified);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Microsoft.Data.SqlClient.SqlException ex) when (!managerIdSpecified && !locationIdsSpecified && !locationIdSpecified
                && (ex.Message.Contains("@LocationId") || ex.Message.Contains("@Email") || ex.Message.Contains("too many arguments")))
            {
                await using var fallback = SP("dbo.WN_Users_Update", c);
                fallback.Parameters.AddWithValue("@Id", id);
                fallback.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@CityId", (object?)cityId ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@CnicOrPassport", (object?)cnic ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@AvatarUrl", (object?)avatarUrl ?? DBNull.Value);
                fallback.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
                await fallback.ExecuteNonQueryAsync();
            }
        }

        public async Task DeleteUserAsync(int id)
        {
            await using var c = await Open();
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            await using (var cmd = new SqlCommand("dbo.WN_Users_Delete", c, tx) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("@Id", id);
                await cmd.ExecuteNonQueryAsync();
            }
            await using (var cleanup = new SqlCommand("UPDATE dbo.WN_Users SET ManagerId = NULL WHERE ManagerId = @Id;", c, tx))
            {
                cleanup.Parameters.AddWithValue("@Id", id);
                await cleanup.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        public async Task SetUserStatusAsync(int id, bool isActive)
        {
            await using var c = await Open();
            if (!isActive)
            {
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
                await using (var statusCmd = new SqlCommand("dbo.WN_Users_SetStatus", c, tx) { CommandType = CommandType.StoredProcedure })
                {
                    statusCmd.Parameters.AddWithValue("@Id", id);
                    statusCmd.Parameters.AddWithValue("@IsActive", 0);
                    await statusCmd.ExecuteNonQueryAsync();
                }
                await using (var cleanup = new SqlCommand("UPDATE dbo.WN_Users SET ManagerId = NULL WHERE ManagerId = @Id;", c, tx))
                {
                    cleanup.Parameters.AddWithValue("@Id", id);
                    await cleanup.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
                return;
            }
            await using var cmd = SP("dbo.WN_Users_SetStatus", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@IsActive", isActive ? 1 : 0);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task SetUserRoleAsync(int id, int roleId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_SetRole", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@RoleId", roleId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task SetUserRoleAndLocationAsync(int id, int roleId, int? locationId, int? managerId = null, bool managerIdSpecified = false,
            IReadOnlyCollection<int>? locationIds = null, bool locationIdsSpecified = false, bool locationIdSpecified = true)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Users_SetRole", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@RoleId", roleId);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationIdSpecified", locationIdSpecified);
            cmd.Parameters.AddWithValue("@ManagerId", (object?)managerId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ManagerIdSpecified", managerIdSpecified);
            cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value =
                LocationIdsCsv(locationIds);
            cmd.Parameters.AddWithValue("@LocationIdsSpecified", locationIdsSpecified);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Space ---

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetSpacesAsync(int page, int limit, string? search)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetSpaceSummaryAsync(int id)
        {
        // --- Space ---
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_GetList", c);
            cmd.Parameters.AddWithValue("@Page", 1);
            cmd.Parameters.AddWithValue("@Limit", 10000);
            cmd.Parameters.AddWithValue("@Search", DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            return rows.FirstOrDefault(row => row.TryGetValue("Id", out var rid) && Convert.ToInt32(rid) == id);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesAsync(string? shiftType = "24_7", bool includeOccupied = false)
        {
            if (includeOccupied)
            {
                try
                {
                    return await ReadAvailableSpacesAsync(shiftType, true);
                }
                catch (SqlException ex) when (ex.Number == 8144)
                {
                    // "Too many arguments": the database does not have QA_03_customer_booking yet (no @IncludeOccupied).
                    // The spaces free right now, as before (rows without OccupiedNow = free now).
                }
            }
            return await ReadAvailableSpacesAsync(shiftType, false);
        }

        private async Task<List<IDictionary<string, object?>>> ReadAvailableSpacesAsync(string? shiftType, bool includeOccupied)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_GetAvailable", c);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            // Only sent when asked for, so the list keeps working on a database without QA_03.
            if (includeOccupied) cmd.Parameters.AddWithValue("@IncludeOccupied", true);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesByTypeAsync(int spaceTypeId, DateTime startOn, DateTime endOn, string? shiftType = "24_7")
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetAvailableSpaces", c);
            cmd.Parameters.AddWithValue("@SpaceTypeId", spaceTypeId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Capacity", DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAvailabilityCountsAsync(string? shiftType = "24_7")
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_GetAvailabilityCounts", c);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int? Id, string? PublicId)> InsertSpaceAsync(string name, int locationId, int spaceTypeId, string? code, string? description, int? floorId, string? imageUrl, int capacity, int? createdById, decimal? price = null, byte? billingPeriodId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_Insert", c);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Code", (object?)code ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", locationId);
            cmd.Parameters.AddWithValue("@FloorId", (object?)floorId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", spaceTypeId);
            cmd.Parameters.AddWithValue("@Capacity", (short)capacity);
            cmd.Parameters.AddWithValue("@ImageUrl", (object?)imageUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Price", (object?)price ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)billingPeriodId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task UpdateSpaceAsync(int id, string? name, int? locationId, int? spaceTypeId, string? code, string? description, int? floorId, string? imageUrl, int? capacity, int? updatedById, decimal? price = null, byte? billingPeriodId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@FloorId", (object?)floorId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", (object?)spaceTypeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Capacity", capacity.HasValue ? (object)(short)capacity.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@ImageUrl", (object?)imageUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Price", (object?)price ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)billingPeriodId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetBillingPeriodsAsync()
        {
            await using var c = await Open();
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
                "SELECT Id, Code, Label, DurationDays, SortOrder, IsActive FROM dbo.WN_BillingPeriods WHERE IsActive = 1 ORDER BY SortOrder, Id", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task DeleteSpaceAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Spaces_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Booking ---



        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetBookingsAsync(int page, int limit, string? search, int? locationId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetBookingByPublicIdAsync(Guid publicId, string? userEmail = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetByPublicId", c);
            cmd.Parameters.AddWithValue("@PublicId", publicId);
            cmd.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetMyBookingsAsync(string userEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetMyList", c);
            cmd.Parameters.AddWithValue("@UserEmail", userEmail);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetRecentBookingsAsync(int top = 10)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetRecent", c);
            cmd.Parameters.AddWithValue("@Top", top);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetBookingCalendarAsync(int spaceId, int year, int month)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetCalendar", c);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            cmd.Parameters.AddWithValue("@Year", year);
            cmd.Parameters.AddWithValue("@Month", month);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesForBookingAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int? capacity = null, string? shiftType = "24_7")
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetAvailableSpaces", c);
            cmd.Parameters.AddWithValue("@SpaceTypeId", spaceTypeId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Capacity", (object?)capacity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAvailableSpacesForReassignmentAsync(int spaceTypeId, DateTime startOn, DateTime endOn, int excludeBookingId, string? shiftType = "24_7")
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetAvailableSpacesForReassignment", c);
            cmd.Parameters.AddWithValue("@SpaceTypeId", spaceTypeId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@ExcludeBookingId", excludeBookingId);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetSmartAvailableSpacesAsync(string categoryCode, DateTime startOn, DateTime endOn, int? capacity = null, string? shiftType = "24_7", int? locationId = null)
        {
            if (locationId is not null)
            {
                try
                {
                    return await ReadSmartAvailableAsync(categoryCode, startOn, endOn, capacity, shiftType, locationId);
                }
                catch (SqlException ex) when (ex.Number == 8144)
                {
                    // "Too many arguments": no QA_03_customer_booking yet (no @LocationId). Every location's free
                    // spaces, kept to the asked location here (the rows carry their LocationId).
                    return SmartBookingRules.AtLocation(await ReadSmartAvailableAsync(categoryCode, startOn, endOn, capacity, shiftType, null), locationId);
                }
            }
            return await ReadSmartAvailableAsync(categoryCode, startOn, endOn, capacity, shiftType, null);
        }

        private async Task<List<IDictionary<string, object?>>> ReadSmartAvailableAsync(string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? shiftType, int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_GetSmartAvailable", c);
            cmd.Parameters.AddWithValue("@CategoryCode", categoryCode);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Capacity", (object?)capacity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            // Only sent for a location, so availability keeps working on a database without QA_03.
            if (locationId is not null) cmd.Parameters.AddWithValue("@LocationId", locationId.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IDictionary<string, object?>> InsertBookingAsync(
            int userId, int spaceId, int pricingId, DateTime startOn, DateTime endOn, string? notes, int? createdById, string? userEmail,
            string? customerEmail = null, string? customerFirstName = null, string? customerLastName = null, string? customerPhone = null,
            string? customerCnic = null, string? customerAddress = null, int? customerCityId = null, string? customerNotes = null,
            decimal discountPercentage = 0, string discountType = "Percentage", decimal discountValue = 0,
            decimal? securityDepositOverride = null, int? floorId = null, int? billingPeriodMonths = null, int? securityDepositMonths = null, int? advanceRentMonths = null,
            string? shiftType = "24_7", int? capacity = null, decimal? perSeatBasePrice = null, bool sendWhtInvoice = false, decimal? whtRate = null, OfferDto? offer = null, int offerSeats = 1)
        {
            await using var c = await Open();
            // The booking and the discount / deposit / offer written after it are one transaction: when a later step fails,
            // the booking is rolled back too, instead of staying wrongly priced and holding the space.
            await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
            await using var cmd = SP("dbo.WN_Bookings_Insert", c);
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            cmd.Parameters.AddWithValue("@PricingId", pricingId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerEmail", (object?)customerEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerFirstName", (object?)customerFirstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerLastName", (object?)customerLastName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerPhone", (object?)customerPhone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCnic", (object?)customerCnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerAddress", (object?)customerAddress ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCityId", (object?)customerCityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerNotes", (object?)customerNotes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DiscountPercentage", discountPercentage);
            cmd.Parameters.AddWithValue("@BillingPeriodMonths", (object?)billingPeriodMonths ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecurityDepositMonths", (object?)securityDepositMonths ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AdvanceRentMonths", (object?)advanceRentMonths ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            // Only sent when set, so the call still works before the WN_Bookings_Insert update adds @PerSeatBasePrice.
            if (capacity is > 0) cmd.Parameters.AddWithValue("@Capacity", capacity.Value);
            if (perSeatBasePrice is > 0) cmd.Parameters.AddWithValue("@PerSeatBasePrice", perSeatBasePrice.Value);
            IDictionary<string, object?> result = new Dictionary<string, object?>();
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                if (await r.ReadAsync()) result = ToDict(r);
                await r.CloseAsync();
            }
            catch (SqlException ex) when (ex.Number == 266 && result.Count > 0)
            {
                // WN_Bookings_Insert refused (space taken, or its CATCH): its own ROLLBACK ended this transaction too, and SQL
                // Server reports the changed transaction count (266) after the procedure's answer row. Nothing was saved;
                // the answer row (BookingId NULL and the reason) is returned as before.
                return result;
            }

            // Persist new fields (DiscountType, DiscountAmount, SecurityDepositOverride, FloorId) if booking was created
            if (!result.TryGetValue("BookingId", out var bidObj) || bidObj is null || bidObj is DBNull)
            {
                if (tx.Connection != null) await tx.RollbackAsync();
                return result;
            }
            {
                int bookingId = Convert.ToInt32(bidObj);

                // Calculate discount amount against office rent subtotal
                decimal subtotal = result.TryGetValue("SubtotalAmount", out var sa) && sa is not null ? Convert.ToDecimal(sa) : 0;
                decimal discountAmount = 0;
                if (discountType == "Amount" || discountType == "Fixed")
                {
                    discountAmount = subtotal > 0 ? Math.Min(discountValue, subtotal) : discountValue;
                }
                else if ((discountType == "Percentage" || discountType == "Percent") && discountValue > 0)
                {
                    discountAmount = Math.Round(subtotal * (discountValue / 100m), 2);
                }
                else if (discountPercentage > 0)
                {
                    discountAmount = Math.Round(subtotal * (discountPercentage / 100m), 2);
                }

                int advRentM = advanceRentMonths ?? billingPeriodMonths ?? 1;
                int secDepM = securityDepositMonths ?? 0;
                // Monthly rent before discount as WN_Bookings_Insert worked it out (private: seat price x seats, shared:
                // seat price); only without one is it taken from the advance rent.
                decimal monthlyRent = result.TryGetValue("MonthlyRent", out var mrObj) && mrObj is not null && mrObj is not DBNull ? Convert.ToDecimal(mrObj) : 0m;
                if (monthlyRent <= 0m && result.TryGetValue("SubtotalAmount", out var subObj) && subObj is not null && subObj is not DBNull)
                {
                    decimal subVal = Convert.ToDecimal(subObj);
                    if (subVal > 0m) monthlyRent = subVal / Math.Max(1, advRentM);
                }
                // Deposit = months x monthly rent x (1 - rent discount) (SecurityDepositRules); the months were already
                // checked and forced to 0 for shared spaces / meeting rooms by BookingService. No override.
                decimal secDepReq = SecurityDepositRules.Amount(secDepM, monthlyRent,
                    SecurityDepositRules.DiscountFraction(discountType, discountValue > 0 ? discountValue : discountPercentage, monthlyRent));

                // Offer (CMS Create Booking only: BookingService passes the offer running now): room rent only, on top of the manual discount;
                // with "apply to deposit" the deposit is reduced too. The FINAL deposit goes to every place below that holds the deposit.
                OfferSnapshot? offerSnap = null;
                if (offer != null)
                {
                    var ob = OfferPricing.Breakdown(offer.DiscountType, offer.DiscountValue, offer.ApplyToDeposit, monthlyRent, offerSeats,
                        OfferPricing.DefaultPerSeatSupportRate, discountType, discountValue > 0 ? discountValue : discountPercentage, secDepM, secDepReq);
                    offerSnap = OfferPricing.ToSnapshot(offer, ob);
                    secDepReq = ob.FinalSecurityDeposit;
                }
                if (secDepReq <= 0m) secDepM = 0;

                var updateParts = new List<string> {
                    "DiscountType = @DT",
                    "DiscountAmount = @DA",
                    "AdvanceRentMonths = @ARM",
                    "SecurityDepositMonths = @SDM",
                    "SecurityDepositRequired = @SDR",
                    "SecurityDepositPaid = ISNULL(SecurityDepositPaid, 0.00)"
                };
                if (billingPeriodMonths.HasValue) updateParts.Add("BillingPeriodMonths = @BPM");
                if (securityDepositOverride.HasValue) updateParts.Add("SecurityDepositOverride = @SDO");
                if (floorId.HasValue) updateParts.Add("FloorId = @FID");
                if (!string.IsNullOrWhiteSpace(shiftType)) updateParts.Add("ShiftType = @ST");
                if (sendWhtInvoice && whtRate is > 0) { updateParts.Add("SendWhtInvoice = 1"); updateParts.Add((await WhtIdColumnAsync(c, "dbo.WN_Bookings", "WHTRate", tx)) + " = @WHTR"); } // rate snapshot

                var updateSql = $@"
                    UPDATE dbo.WN_Bookings 
                    SET {string.Join(", ", updateParts)},
                        TotalAmount = CASE WHEN @SDR > 0 THEN SubtotalAmount - @DA + ISNULL((SELECT TOP 1 TaxTotal FROM dbo.WN_Invoices WHERE BookingId = @BID), 0) + @SDR ELSE TotalAmount END
                    WHERE Id = @BID;

                    UPDATE dbo.WN_BookingDetails
                    SET SecurityDeposit = @SDR
                    WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BID);

                    -- The deposit record WN_Bookings_Insert just made (not invoiced yet) gets the discounted amount too.
                    UPDATE dbo.WN_SecurityDeposits
                    SET Amount = @SDR
                    WHERE BookingId = @BID AND RefId IS NULL AND @SDR > 0;

                    UPDATE dbo.WN_BookingLines
                    SET DiscountAmount = CASE WHEN ChargeTypeId = 1 THEN @DA ELSE 0 END,
                        Quantity = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END) ELSE Quantity END,
                        UnitPrice = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDR / @SDM ELSE @SDR END) ELSE UnitPrice END
                    WHERE BookingId = @BID;

                    UPDATE dbo.WN_Invoices
                    SET SecurityDepositAmount = @SDR,
                        SecurityDepositMonths = @SDM,
                        DiscountTotal = @DA,
                        GrandTotal = SubTotal - @DA + ISNULL(TaxTotal, 0) + @SDR,
                        LocationId = COALESCE(LocationId, (SELECT COALESCE(s.LocationId, f.LocationId) FROM dbo.WN_Bookings b LEFT JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId LEFT JOIN dbo.WN_Floors f ON f.Id = b.FloorId WHERE b.Id = @BID))
                    WHERE BookingId = @BID;

                    UPDATE dbo.WN_InvoiceLines
                    SET DiscountAmount = CASE WHEN ChargeTypeId = 1 THEN @DA ELSE 0 END,
                        Quantity = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END) ELSE Quantity END,
                        UnitPrice = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDR / @SDM ELSE @SDR END) ELSE UnitPrice END,
                        Description = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 1 THEN 'Security Deposit (' + CAST(@SDM AS NVARCHAR(5)) + ' Month(s) Refundable)' ELSE 'Security Deposit (Refundable)' END) ELSE Description END
                    WHERE InvoiceId IN (SELECT Id FROM dbo.WN_Invoices WHERE BookingId = @BID);
                ";
                await using var upd = new SqlCommand(updateSql, c, tx);
                upd.Parameters.AddWithValue("@DT", discountType);
                upd.Parameters.AddWithValue("@DA", discountAmount);
                upd.Parameters.AddWithValue("@ARM", advRentM);
                upd.Parameters.AddWithValue("@SDM", secDepM);
                upd.Parameters.AddWithValue("@SDR", secDepReq);
                upd.Parameters.AddWithValue("@BID", bookingId);
                if (billingPeriodMonths.HasValue) upd.Parameters.AddWithValue("@BPM", billingPeriodMonths.Value);
                if (securityDepositOverride.HasValue) upd.Parameters.AddWithValue("@SDO", securityDepositOverride.Value);
                if (floorId.HasValue) upd.Parameters.AddWithValue("@FID", floorId.Value);
                if (!string.IsNullOrWhiteSpace(shiftType)) upd.Parameters.AddWithValue("@ST", shiftType);
                if (sendWhtInvoice && whtRate is > 0) upd.Parameters.AddWithValue("@WHTR", whtRate.Value);
                await upd.ExecuteNonQueryAsync();

                // The booking's TotalAmount (= the amount of the WN_Payments challan record made below) is one month of rent - discount + deposit:
                // it takes the offer's one-month discount too (DiscountAmount stays the manual part; if the manual part was cut to keep the
                // room rent above 0, the cut is added back). Only when the snapshot was saved, so nothing changes before the script has run.
                decimal offerTotalCut = 0m;
                if (offerSnap != null && await OfferSnapshotStore.WriteAsync(c, OfferEntity.Booking, bookingId, offerSnap, tx: tx))
                {
                    offerTotalCut = (offerSnap.OfferDiscountAmount ?? 0m) + (offerSnap.ManualDiscountAmount ?? discountAmount) - discountAmount;
                    if (offerTotalCut != 0m)
                    {
                        await using var totCmd = new SqlCommand("UPDATE dbo.WN_Bookings SET TotalAmount = CASE WHEN TotalAmount - @Cut < 0 THEN 0 ELSE TotalAmount - @Cut END WHERE Id = @BID AND TotalAmount IS NOT NULL", c, tx);
                        totCmd.Parameters.Add("@Cut", SqlDbType.Decimal).Value = offerTotalCut;
                        totCmd.Parameters.Add("@BID", SqlDbType.Int).Value = bookingId;
                        await totCmd.ExecuteNonQueryAsync();
                    }
                    result["OfferId"] = offerSnap.OfferId; result["OfferName"] = offerSnap.OfferName;
                    result["OfferDiscountAmount"] = offerSnap.OfferDiscountAmount; result["ManualDiscountAmount"] = offerSnap.ManualDiscountAmount;
                    result["FinalMonthlyRent"] = offerSnap.FinalMonthlyRent; result["FinalSecurityDeposit"] = offerSnap.FinalSecurityDeposit;
                }

                result["DiscountType"] = discountType;
                result["DiscountAmount"] = discountAmount;
                result["AdvanceRentMonths"] = advRentM;
                result["SecurityDepositMonths"] = secDepM;
                result["SecurityDepositRequired"] = secDepReq;
                result["SecurityDepositPaid"] = 0.00m;
                if (!string.IsNullOrWhiteSpace(shiftType)) result["ShiftType"] = shiftType;
                if (result.TryGetValue("TotalAmount", out var curTotalObj) && curTotalObj is not null)
                {
                    decimal sub = result.TryGetValue("SubtotalAmount", out var saVal) && saVal is not null ? Convert.ToDecimal(saVal) : 0m;
                    decimal tax = result.TryGetValue("TaxAmount", out var taVal) && taVal is not null ? Convert.ToDecimal(taVal) : 0m;
                    result["TotalAmount"] = (sub - discountAmount) + tax + secDepReq - offerTotalCut;
                }

                // The booking is complete: saved together with its discount, deposit and offer, or not at all.
                await tx.CommitAsync();

                // Ensure WN_Payments entry is created for this booking cycle (the pending challan record of the Payments list).
                // Not part of the booking: when it can't be written the booking stands, and the failure is logged.
                try
                {
                    var challanNum = result.TryGetValue("ChallanNumber", out var cn) ? cn?.ToString() : null;
                    var validity = result.TryGetValue("ChallanValidUntil", out var vu) && vu is not null && vu is not DBNull ? Convert.ToDateTime(vu) : _clock.Today.AddDays(5);

                    await using var amtCmd = new SqlCommand("SELECT TotalAmount FROM dbo.WN_Bookings WHERE Id = @BID", c);
                    amtCmd.Parameters.AddWithValue("@BID", bookingId);
                    var amtObj = await amtCmd.ExecuteScalarAsync();
                    decimal totalAmt = amtObj is null or DBNull ? 0m : Convert.ToDecimal(amtObj);

                    var checkPaymentSql = "SELECT COUNT(1) FROM dbo.WN_Payments WHERE (BookingIdInt = @BID OR TransactionRef = @Ref)";
                    await using var checkCmd = new SqlCommand(checkPaymentSql, c);
                    checkCmd.Parameters.AddWithValue("@BID", bookingId);
                    checkCmd.Parameters.AddWithValue("@Ref", (object?)challanNum ?? DBNull.Value);
                    var existingCount = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());

                    if (existingCount == 0 && totalAmt > 0)
                    {
                        var invSql = "SELECT TOP 1 Id FROM dbo.WN_Invoices WHERE BookingId = @BID ORDER BY Id DESC";
                        await using var invCmd = new SqlCommand(invSql, c);
                        invCmd.Parameters.AddWithValue("@BID", bookingId);
                        var invIdObj = await invCmd.ExecuteScalarAsync();
                        int? invoiceId = invIdObj != null && invIdObj != DBNull.Value ? Convert.ToInt32(invIdObj) : null;

                        // The columns WN_Payments has (as WN_RecordInvoicePayment writes them): a pending (StatusId 1) record,
                        // method 1 and the challan number as reference, as the rows made before this insert broke in August 2026.
                        const string paySql = @"
                            INSERT INTO dbo.WN_Payments (
                                IdGUID, Amount, TransactionRef, InvoiceId, PaymentMethodId, CurrencyCode, GatewayRef,
                                StatusId, ExpiresOn, CreatedById, CreatedOn, UserIdInt, BookingIdInt
                            ) VALUES (
                                NEWID(), @AMT, @REF, @INV, 1, 'PKR', @REF,
                                1, @EXP, @CBY, SYSDATETIME(), @UID, @BID
                            );";
                        await using var payCmd = new SqlCommand(paySql, c);
                        payCmd.Parameters.AddWithValue("@UID", userId);
                        payCmd.Parameters.AddWithValue("@BID", bookingId);
                        payCmd.Parameters.AddWithValue("@INV", (object?)invoiceId ?? DBNull.Value);
                        payCmd.Parameters.AddWithValue("@AMT", totalAmt);
                        payCmd.Parameters.AddWithValue("@REF", (object?)challanNum ?? $"WN-BK-{bookingId}");
                        payCmd.Parameters.AddWithValue("@EXP", validity);
                        payCmd.Parameters.AddWithValue("@CBY", (object?)createdById ?? DBNull.Value);
                        await payCmd.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Booking {BookingId} was saved, but its pending payment record (WN_Payments) could not be written", bookingId);
                }
            }

            return result;
        }

        public async Task<IDictionary<string, object?>> InsertSmartBookingAsync(
            string userEmail, string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? notes, int? createdById,
            string? customerEmail = null, string? customerFirstName = null, string? customerLastName = null, string? customerPhone = null,
            string? customerCnic = null, string? customerAddress = null, int? customerCityId = null, string? customerNotes = null,
            string? shiftType = "24_7", int? locationId = null)
        {
            try
            {
                return await ExecInsertSmartAsync(userEmail, categoryCode, startOn, endOn, capacity, notes, createdById, customerEmail,
                    customerFirstName, customerLastName, customerPhone, customerCnic, customerAddress, customerCityId, customerNotes, shiftType, locationId);
            }
            catch (SqlException ex) when (ex.Number == 8144 && locationId is not null)
            {
                // "Too many arguments": no QA_03_customer_booking yet (WN_Bookings_InsertSmart without @LocationId). Pick the
                // space here, as the procedure would, but only at the chosen location, and book it with WN_Bookings_Insert.
                return await InsertSmartAtLocationAsync(userEmail, categoryCode, startOn, endOn, capacity, notes, createdById, customerEmail,
                    customerFirstName, customerLastName, customerPhone, customerCnic, customerAddress, customerCityId, customerNotes, shiftType, locationId.Value);
            }
        }

        private async Task<IDictionary<string, object?>> ExecInsertSmartAsync(
            string userEmail, string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? notes, int? createdById,
            string? customerEmail, string? customerFirstName, string? customerLastName, string? customerPhone,
            string? customerCnic, string? customerAddress, int? customerCityId, string? customerNotes, string? shiftType, int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_InsertSmart", c);
            cmd.Parameters.AddWithValue("@UserEmail", userEmail);
            cmd.Parameters.AddWithValue("@CategoryCode", categoryCode);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Capacity", (object?)capacity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerEmail", (object?)customerEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerFirstName", (object?)customerFirstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerLastName", (object?)customerLastName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerPhone", (object?)customerPhone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCnic", (object?)customerCnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerAddress", (object?)customerAddress ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCityId", (object?)customerCityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerNotes", (object?)customerNotes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            // Only sent for a location, so booking keeps working on a database without QA_03.
            if (locationId is not null) cmd.Parameters.AddWithValue("@LocationId", locationId.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return ToDict(r);
            return new Dictionary<string, object?>();
        }

        /// <summary>
        /// WN_Bookings_InsertSmart's steps for one location, for a database without QA_03: the first free space there with
        /// a price for the booking period (smallest first, WN_Bookings_GetSmartAvailable's order), then WN_Bookings_Insert
        /// with the same values the procedure passes (a private office is charged for its seats, as after QA_03).
        /// WN_Bookings_Insert checks again, under lock, that the space is still free.
        /// </summary>
        private async Task<IDictionary<string, object?>> InsertSmartAtLocationAsync(
            string userEmail, string categoryCode, DateTime startOn, DateTime endOn, int? capacity, string? notes, int? createdById,
            string? customerEmail, string? customerFirstName, string? customerLastName, string? customerPhone,
            string? customerCnic, string? customerAddress, int? customerCityId, string? customerNotes, string? shiftType, int locationId)
        {
            static IDictionary<string, object?> Failed(string message) => new Dictionary<string, object?>
            {
                ["BookingId"] = null, ["BookingPublicId"] = null, ["ChallanNumber"] = null, ["ChallanValidUntil"] = null, ["ErrorMessage"] = message
            };

            var user = await GetUserByEmailAsync(userEmail);
            int? userId = user is not null ? SmartBookingRules.IntOf(user, "Id") : null;
            if (userId is null) return Failed("User not found or inactive.");

            var rows = await ReadSmartAvailableAsync(categoryCode, startOn, endOn, capacity, shiftType, null);
            var space = SmartBookingRules.PickSpace(rows, categoryCode, locationId);
            if (space is null) return Failed(SmartBookingRules.NoSpaceMessage);
            if (!SmartBookingRules.IsBookable(space, categoryCode))
                return Failed($"No active {SmartBookingRules.BookingPeriodCode(categoryCode)} pricing found for selected space.");

            int spaceId = SmartBookingRules.IntOf(space, "Id") ?? 0;
            var pricing = await GetActivePricingForSpaceAsync(spaceId);
            int pricingId = pricing is not null ? SmartBookingRules.IntOf(pricing, "PricingId") ?? SmartBookingRules.IntOf(pricing, "Id") ?? 0 : 0;

            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_Insert", c);
            cmd.Parameters.AddWithValue("@UserId", userId.Value);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            cmd.Parameters.AddWithValue("@PricingId", pricingId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", endOn);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UserEmail", userEmail);
            cmd.Parameters.AddWithValue("@CustomerEmail", (object?)customerEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerFirstName", (object?)customerFirstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerLastName", (object?)customerLastName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerPhone", (object?)customerPhone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCnic", (object?)customerCnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerAddress", (object?)customerAddress ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCityId", (object?)customerCityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerNotes", (object?)customerNotes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ShiftType", (object?)shiftType ?? "24_7");
            if (SmartBookingRules.ChargedSeats(categoryCode, space) is int seats) cmd.Parameters.AddWithValue("@Capacity", seats);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return ToDict(r);
            return new Dictionary<string, object?>();
        }

        public async Task UpdateBookingAsync(int id, DateTime? startOn, DateTime? endOn, string? notes, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@StartOn", (object?)startOn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@EndOn", (object?)endOn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IDictionary<string, object?>> UpdateBookingSecurityDepositAsync(int id, int securityDepositMonths, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_UpdateSecurityDeposit", c);
            cmd.Parameters.AddWithValue("@BookingId", id);
            cmd.Parameters.AddWithValue("@SecurityDepositMonths", securityDepositMonths);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : new Dictionary<string, object?>();
            }
            catch (SqlException ex) when (ex.Number == 2812)
            {
                // SD_01 not run yet: the months are ignored, as before.
                return new Dictionary<string, object?>();
            }
        }

        public async Task<List<int>> GetPendingBookingsWithPaidFirstInvoiceDbAsync(IEnumerable<int> pendingStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds)
        {
            // IDs are ints from code (OrderStatus / booking status lookups), never user input.
            static string List(IEnumerable<int> ids) { var l = ids.Distinct().ToList(); return l.Count == 0 ? "-1" : string.Join(",", l); }
            await using var c = await Open();
            string source = await InvoiceCoverageSql.SourceAsync(c);   // combined invoice (CMB_02): by booking through the view
            var sql = $@"
                SELECT b.Id
                FROM dbo.WN_Bookings b WITH (NOLOCK)
                CROSS APPLY (SELECT TOP 1 i.StatusId
                               FROM {source} i WITH (NOLOCK)
                              WHERE i.BookingId = b.Id AND i.StatusId NOT IN ({List(voidStatusIds)})
                              ORDER BY i.IssuedOn, i.Id) fi
                WHERE ISNULL(b.IsDeleted, 0) = 0
                  AND b.BookingStatusId IN ({List(pendingStatusIds)})
                  AND fi.StatusId IN ({List(paidStatusIds)});";
            await using var cmd = new SqlCommand(sql, c);
            var ids = new List<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetCustomerAgreementsDbAsync(int customerId)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT a.Id, a.QuotationId, q.QuotationNumber, a.BookingId, a.Status, a.SentDate, a.SignedDate,
                       a.SignedPdfUploadedAt, CAST(CASE WHEN a.SignedPdfPath IS NULL OR a.SignedPdfPath = '' THEN 0 ELSE 1 END AS BIT) AS HasSignedCopy,
                       a.FeeAmount, a.SecurityDeposit, a.CustomerName, a.CompanyName,
                       COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName
                  FROM dbo.WN_Agreements a WITH (NOLOCK)
                  JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
                  LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                 WHERE q.CustomerId = @CustomerId
                 ORDER BY a.Id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task SetAgreementStatusDbAsync(int agreementId, string status, DateTime? signedDate = null)
        {
            await using var c = await Open();
            const string sql = @"
                UPDATE dbo.WN_Agreements
                   SET Status = @Status, SignedDate = COALESCE(@Signed, SignedDate)
                 WHERE Id = @Id AND BookingId IS NULL;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = agreementId;
            cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = status;
            cmd.Parameters.Add("@Signed", SqlDbType.DateTime2).Value = (object?)signedDate?.Date ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task MarkAgreementEmailHeldDbAsync(int agreementId, int outboxId)
        {
            await using var c = await Open();
            // AGR_04 adds HeldEmailOutboxId; before it, only the status changes (the agreement then stays "Email switched off").
            bool hasColumn;
            await using (var chk = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_Agreements', N'HeldEmailOutboxId') IS NULL THEN 0 ELSE 1 END", c))
                hasColumn = Convert.ToInt32(await chk.ExecuteScalarAsync()) == 1;
            var sql = hasColumn
                ? @"UPDATE dbo.WN_Agreements SET Status = 'EmailHeld', HeldEmailOutboxId = @Outbox WHERE Id = @Id AND BookingId IS NULL;"
                : @"UPDATE dbo.WN_Agreements SET Status = 'EmailHeld' WHERE Id = @Id AND BookingId IS NULL;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = agreementId;
            cmd.Parameters.Add("@Outbox", SqlDbType.Int).Value = outboxId;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> IsInvoiceOwnedByDbAsync(int invoiceId, string email)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK)
                    LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                    JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(i.UserId, b.UserId)
                    WHERE i.Id = @Id AND u.Email = @Email) THEN 1 ELSE 0 END;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = invoiceId;
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 256).Value = email;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }

        public async Task<bool> IsBookingOwnedByDbAsync(int bookingId, string email)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT CASE WHEN EXISTS (
                    SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                    JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
                    WHERE b.Id = @Id AND u.Email = @Email) THEN 1 ELSE 0 END;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 256).Value = email;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
        }

        public async Task<List<IDictionary<string, object?>>> GetMyInvoicesDbAsync(string email)
        {
            await using var c = await Open();
            // Owner rule = IsInvoiceOwnedByDbAsync (invoice user, else its booking's user), so every row's PDF opens.
            const string sql = @"
                SELECT i.Id, i.PublicId, i.InvoiceNumber, i.BookingId, i.LocationId, i.InvoiceTypeId,
                       i.IssuedOn, i.DueOn,
                       COALESCE(i.BillingPeriodStart, b.StartOn) AS PeriodStart,
                       COALESCE(i.BillingPeriodEnd, b.EndOn) AS PeriodEnd,
                       ISNULL(i.SubTotal, 0) AS SubTotal,
                       ISNULL(i.DiscountTotal, 0) AS DiscountTotal,
                       ISNULL(i.RoomRentExclTax, 0) AS RoomRentExclTax,
                       ISNULL(i.ServiceCharges, 0) AS ServiceCharges,
                       ISNULL(i.TaxTotal, 0) AS TaxTotal,
                       ISNULL(i.GrandTotal, 0) AS GrandTotal, ISNULL(i.WHTAmount, 0) AS WHTAmount, ISNULL(i.PaidTotal, 0) AS PaidTotal,
                       ISNULL(i.CurrencyCode, 'PKR') AS CurrencyCode,
                       CAST(ISNULL(i.StatusId, 0) AS INT) AS StatusId, LTRIM(RTRIM(os.Description)) AS StatusDescription,
                       CAST(b.BookingStatusId AS INT) AS BookingStatusId, bs.Code AS BookingStatusCode, bs.Label AS BookingStatusLabel,
                       COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName, s.Code AS SpaceCode, l.Name AS LocationName,
                       otd.AppliedDiscountAmount AS OneTimeDiscountAmount,
                       otdLine.Description AS OneTimeDiscountDescription
                  FROM dbo.WN_Invoices i WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                  JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(i.UserId, b.UserId)
                  LEFT JOIN dbo.OrderStatus os WITH (NOLOCK) ON os.Id = i.StatusId
                  LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
                  LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                  LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = COALESCE(i.LocationId, s.LocationId)
                  OUTER APPLY (   -- combined invoice step 4.6: one discount per booking on it, so their sum (one row as before)
                      SELECT SUM(x.AppliedDiscountAmount) AS AppliedDiscountAmount
                      FROM dbo.WN_OneTimeDiscounts x WITH (NOLOCK)
                      WHERE x.AppliedInvoiceId = i.Id AND x.Status = 'Applied'
                  ) otd
                  OUTER APPLY (
                      SELECT TOP 1 il.Description
                      FROM dbo.WN_InvoiceLines il WITH (NOLOCK)
                      WHERE il.InvoiceId = i.Id AND il.UnitPrice < 0
                      ORDER BY il.Id DESC
                  ) otdLine
                 WHERE u.Email = @Email
                   AND (b.Id IS NULL OR ISNULL(b.IsDeleted, 0) = 0)
                   AND ISNULL(i.StatusId, 0) <> 40
                   AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus <> 'PendingApproval')
                 ORDER BY i.Id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 256).Value = email;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IDictionary<int, IReadOnlyList<CombinedInvoiceBooking>>> GetCombinedInvoiceBookingsDbAsync(IEnumerable<int> invoiceIds)
        {
            var result = new Dictionary<int, IReadOnlyList<CombinedInvoiceBooking>>();
            var ids = invoiceIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            await using var c = await Open();
            // Invoice ids are ints, never user text. Nothing to read before CMB_01 (no share table).
            var combined = new List<int>();
            await using (var cmd = new SqlCommand($@"IF OBJECT_ID(N'dbo.WN_InvoiceBookings', N'U') IS NOT NULL
                EXEC (N'SELECT InvoiceId FROM dbo.WN_InvoiceBookings WITH (NOLOCK) WHERE InvoiceId IN ({string.Join(",", ids)}) GROUP BY InvoiceId HAVING COUNT(*) >= 2');", c))
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync()) combined.Add(r.GetInt32(0));
            foreach (var id in combined)
            {
                // The same reader as the PDF and e-mail (CMB_45): spaces as printed, several-room bookings with their rooms.
                var read = await InvoiceBookingsReader.ReadAsync(c, id);
                if (read.IsCombined)
                    result[id] = read.Bookings.Select(b => new CombinedInvoiceBooking(b.BookingId, string.IsNullOrWhiteSpace(b.SpaceName) ? "Space" : b.SpaceName.Trim())).ToList();
            }
            return result;
        }

        public async Task<IDictionary<int, BookingAccessSuspensionInfo>> GetOpenAccessSuspensionsDbAsync(IEnumerable<int> bookingIds, DateTime today)
        {
            var result = new Dictionary<int, BookingAccessSuspensionInfo>();
            var ids = bookingIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            await using var c = await Open();
            // Same "in force" rule as WN_HIK_AccessSuspension_Run step 3: not resolved and no temporary access running today.
            // Booking ids are ints read from the database, never user text.
            var sql = $@"
                SELECT s.BookingId, s.InvoiceId, i.InvoiceNumber, i.DueOn, s.SuspendedAt
                  FROM dbo.WN_HIK_BookingAccessSuspensions s WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId
                 WHERE s.ResolvedAt IS NULL
                   AND (s.OverrideUntil IS NULL OR s.OverrideUntil < @Today)
                   AND s.BookingId IN ({string.Join(",", ids)})
                 ORDER BY s.Id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    int bookingId = r.GetInt32(0);
                    if (result.ContainsKey(bookingId)) continue; // newest open suspension per booking
                    result[bookingId] = new BookingAccessSuspensionInfo
                    {
                        BookingId = bookingId,
                        InvoiceId = r.IsDBNull(1) ? null : r.GetInt32(1),
                        InvoiceNumber = r.IsDBNull(2) ? null : r.GetString(2),
                        InvoiceDueOn = r.IsDBNull(3) ? null : r.GetDateTime(3),
                        SuspendedAt = r.IsDBNull(4) ? null : r.GetDateTime(4) // SYSDATETIME(): the server's (Pakistan) clock
                    };
                }
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                // WN_HIK_BookingAccessSuspensions not installed on this database: nothing is suspended.
            }
            return result;
        }

        // Amount recorded as paid on a booking (alias b): the larger of its invoices' PaidTotal (fee receipts and
        // WN_RecordInvoicePayment set it) and its paid (StatusId 2) WN_Payments rows, by booking or by one of its
        // invoices. Larger, not sum: WN_RecordInvoicePayment writes both for the same money. Used by the customer
        // cancel check and GET booking/my (totalPaidAmount), so "anything paid" means the same in both.
        private const string BookingPaidApplySql = @"
                  OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pi.PaidTotal, 0)), 0) AS InvoicePaid
                                 FROM dbo.WN_Invoices pi WITH (NOLOCK) WHERE pi.BookingId = b.Id AND ISNULL(pi.StatusId, 0) <> 40) paid_inv
                  OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pp.Amount, 0)), 0) AS PaymentsPaid
                                 FROM dbo.WN_Payments pp WITH (NOLOCK)
                                WHERE pp.StatusId = 2
                                  AND (pp.BookingIdInt = b.Id
                                       OR pp.InvoiceId IN (SELECT pi2.Id FROM dbo.WN_Invoices pi2 WITH (NOLOCK) WHERE pi2.BookingId = b.Id AND ISNULL(pi2.StatusId, 0) <> 40))) paid_pay";

        // The same with combined invoices (CMB_56, step 3.5): the booking's share of each invoice it is on. A combined invoice's PaidTotal,
        // and a payment made on it, count for each booking times its share (share total / invoice total; the owner's decision of
        // 15 Dec 2026, display only). Every other invoice and payment counts exactly as above.
        private const string BookingPaidApplySharesSql = @"
                  OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pi.PaidTotal, 0)), 0) AS InvoicePaid
                                 FROM dbo.WN_vw_BookingInvoiceShares pi WITH (NOLOCK) WHERE pi.BookingId = b.Id AND ISNULL(pi.StatusId, 0) <> 40) paid_inv
                  OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pp.Amount, 0) * ISNULL(ps.ShareRatio, 1)), 0) AS PaymentsPaid
                                 FROM dbo.WN_Payments pp WITH (NOLOCK)
                                 OUTER APPLY (SELECT TOP 1 s.ShareRatio FROM dbo.WN_vw_BookingInvoiceShares s WITH (NOLOCK)
                                               WHERE s.Id = pp.InvoiceId AND s.BookingId = b.Id AND s.IsCombined = 1 AND ISNULL(s.StatusId, 0) <> 40) ps
                                WHERE pp.StatusId = 2
                                  AND (ps.ShareRatio IS NOT NULL
                                       OR (NOT EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings cb WITH (NOLOCK) WHERE cb.InvoiceId = pp.InvoiceId)
                                           AND (pp.BookingIdInt = b.Id
                                                OR pp.InvoiceId IN (SELECT pi2.Id FROM dbo.WN_Invoices pi2 WITH (NOLOCK) WHERE pi2.BookingId = b.Id AND ISNULL(pi2.StatusId, 0) <> 40))))) paid_pay";

        private static volatile bool _bookingSharesView;
        private static long _bookingSharesViewChecked;

        /// <summary>The paid-on-a-booking APPLY for this database: share-aware once CMB_56 is there (re-checked each minute until then).</summary>
        private static async Task<string> BookingPaidApplyAsync(SqlConnection c)
        {
            if (!_bookingSharesView && DateTime.UtcNow.Ticks - Interlocked.Read(ref _bookingSharesViewChecked) >= TimeSpan.FromMinutes(1).Ticks)
            {
                await using var chk = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_vw_BookingInvoiceShares', N'V') IS NOT NULL THEN 1 ELSE 0 END", c);
                _bookingSharesView = Convert.ToInt32(await chk.ExecuteScalarAsync()) == 1;
                Interlocked.Exchange(ref _bookingSharesViewChecked, DateTime.UtcNow.Ticks);
            }
            return _bookingSharesView ? BookingPaidApplySharesSql : BookingPaidApplySql;
        }

        private const string BookingPaidAmountSql =
            "CAST(CASE WHEN paid_inv.InvoicePaid > paid_pay.PaymentsPaid THEN paid_inv.InvoicePaid ELSE paid_pay.PaymentsPaid END AS DECIMAL(18,2))";

        public async Task<(int StatusId, bool HasPayment)?> GetBookingCancelCheckDbAsync(int bookingId, string email)
        {
            await using var c = await Open();
            // Same owner rule as WN_Bookings_Cancel (the booking's user has this email).
            var sql = @"
                SELECT b.BookingStatusId, " + BookingPaidAmountSql + @" AS TotalPaid
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId" + await BookingPaidApplyAsync(c) + @"
                 WHERE b.Id = @Id AND b.IsDeleted = 0 AND u.Email = @Email;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 256).Value = email;
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            return (r.IsDBNull(0) ? 0 : Convert.ToInt32(r.GetValue(0)), !r.IsDBNull(1) && Convert.ToDecimal(r.GetValue(1)) > 0m);
        }

        public async Task<IDictionary<int, decimal>> GetBookingPaidAmountsDbAsync(IEnumerable<int> bookingIds)
        {
            var result = new Dictionary<int, decimal>();
            var ids = bookingIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            await using var c = await Open();
            // Booking ids are ints read from the database, never user text.
            var sql = @"
                SELECT b.Id, " + BookingPaidAmountSql + @" AS TotalPaid
                  FROM dbo.WN_Bookings b WITH (NOLOCK)" + await BookingPaidApplyAsync(c) + $@"
                 WHERE b.Id IN ({string.Join(",", ids)});";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                result[r.GetInt32(0)] = r.IsDBNull(1) ? 0m : Convert.ToDecimal(r.GetValue(1));
            return result;
        }

        public async Task<IDictionary<string, object?>?> GetBookingSummaryRowDbAsync(int bookingId)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("SELECT v.* FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK) WHERE v.BookingId = @Id;", c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = bookingId;
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task ApplyAgreementSignedDateDbAsync(int agreementId, int? bookingId, DateTime signedDate)
        {
            await using var c = await Open();
            const string sql = @"
                UPDATE dbo.WN_Agreements SET SignedDate = @Signed WHERE Id = @AgreementId;
                IF @BookingId IS NOT NULL
                BEGIN
                    -- The booking is dated on the agreement; the challan is valid for 7 days from that date.
                    UPDATE dbo.WN_Bookings
                       SET BookingDate = @Signed, TransactionDate = @Signed, ValidityDate = DATEADD(DAY, 7, @Signed)
                     WHERE Id = @BookingId;
                    UPDATE dbo.WN_Challans
                       SET IssuedOn = @Signed, ValidUntil = DATEADD(DAY, 7, @Signed)
                     WHERE BookingId = @BookingId;
                END";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = agreementId;
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = (object?)bookingId ?? DBNull.Value;
            cmd.Parameters.Add("@Signed", SqlDbType.DateTime2).Value = signedDate.Date;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IReadOnlyList<(int Id, string Code)>> GetBookingStatusesDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_BookingStatuses_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            var list = new List<(int Id, string Code)>();
            while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.IsDBNull(1) ? "" : r.GetString(1)));
            return list;
        }

        public async Task UpdateBookingStatusAsync(int id, byte statusId, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_UpdateStatus", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@BookingStatusId", statusId);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task CancelBookingAsync(int id, string? userEmail, string? cancelReason, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_Cancel", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CancelReason", (object?)cancelReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task ReassignBookingAsync(int id, int newSpaceId, int newPricingId, string? userEmail, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Bookings_Reassign", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@NewSpaceId", newSpaceId);
            cmd.Parameters.AddWithValue("@NewPricingId", newPricingId);
            cmd.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Payment ---

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetPaymentsAsync(int page, int limit, string? search)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Payments_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetPaymentSummaryAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Payments_GetSummary", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            var payment = ToDict(r);
            // PAY_02: second result set = the customer's payment stats (the popup shows them as "User Payment Stats").
            IDictionary<string, object?>? stats = null;
            if (await r.NextResultAsync() && await r.ReadAsync()) stats = ToDict(r);
            return new Dictionary<string, object?> { ["payment"] = payment, ["userPaymentStats"] = stats };
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetMyPaymentsAsync(string userEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Payments_GetMyList", c);
            cmd.Parameters.AddWithValue("@UserEmail", userEmail);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int InvoiceId, string? InvoiceNumber, decimal AmountDue, DateTime? DueOn)?> GetBookingOpenInvoiceDbAsync(int bookingId)
        {
            // The oldest open invoice is paid first. Net due as WN_RecordInvoicePayment (CMB_73) and One Bill: GrandTotal less
            // WHT (WHTAmount, or WHTRate% of a type 6 invoice without it) less what is paid. 40 = deleted, 86 = cancelled.
            const string sql = @"
                SELECT TOP 1 i.Id, i.InvoiceNumber, i.DueOn,
                       ROUND(ISNULL(i.GrandTotal, 0), 2)
                       - CASE WHEN ISNULL(i.WHTAmount, 0) > 0 THEN ROUND(i.WHTAmount, 2)
                              WHEN i.InvoiceTypeId = 6 THEN ROUND(ROUND(ISNULL(i.GrandTotal, 0), 2) * (ISNULL(i.WHTRate, 0) / 100.0), 2)
                              ELSE 0 END
                       - ISNULL(i.PaidTotal, 0) AS AmountDue
                FROM dbo.WN_Invoices i WITH (NOLOCK)
                WHERE i.BookingId = @BookingId
                  AND ISNULL(i.StatusId, 0) NOT IN (40, 86)
                  AND ISNULL(NULLIF(i.ApprovalStatus, ''), 'Approved') = 'Approved'
                  AND ROUND(ISNULL(i.GrandTotal, 0), 2)
                      - CASE WHEN ISNULL(i.WHTAmount, 0) > 0 THEN ROUND(i.WHTAmount, 2)
                             WHEN i.InvoiceTypeId = 6 THEN ROUND(ROUND(ISNULL(i.GrandTotal, 0), 2) * (ISNULL(i.WHTRate, 0) / 100.0), 2)
                             ELSE 0 END
                      - ISNULL(i.PaidTotal, 0) >= 1
                ORDER BY i.Id;";
            await using var c = await Open();
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            return (r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), Convert.ToDecimal(r.GetValue(3)),
                    r.IsDBNull(2) ? null : Convert.ToDateTime(r.GetValue(2)));
        }

        public async Task UpdatePaymentStatusAsync(int id, byte statusId, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Payments_UpdateStatus", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@StatusId", statusId);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeletePaymentAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Payments_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Membership ---

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetMembershipsAsync(int page, int limit, string? search)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Memberships_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetMembershipSummaryAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Memberships_GetSummary", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IDictionary<string, object?>> InsertMembershipAsync(int userId, int planId, DateTime startOn, DateTime? endOn, bool autoRenew, string? notes, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Memberships_Insert", c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@PlanId", planId);
            cmd.Parameters.AddWithValue("@StartOn", startOn);
            cmd.Parameters.AddWithValue("@EndOn", (object?)endOn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AutoRenew", autoRenew ? 1 : 0);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return ToDict(r);
            return new Dictionary<string, object?>();
        }

        public async Task UpdateMembershipStatusAsync(int id, byte statusId, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Memberships_UpdateStatus", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@StatusId", statusId);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteMembershipAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Memberships_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- PricingPlan ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllPricingPlansAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_GetAll", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetPricingPlansAsync(int page, int limit)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetPricingPlanSummaryAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_GetSummary", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<(int? Id, string? PublicId)> InsertPricingPlanAsync(string name, string? description, byte billingPeriodId, decimal price, int? includesHours, string currencyCode, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_Insert", c);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodId", billingPeriodId);
            cmd.Parameters.AddWithValue("@Price", price);
            cmd.Parameters.AddWithValue("@IncludesHours", (object?)includesHours ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CurrencyCode", currencyCode);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task UpdatePricingPlanAsync(int id, string? name, string? description, byte? billingPeriodId, decimal? price, int? includesHours, string? currencyCode)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)billingPeriodId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Price", (object?)price ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IncludesHours", (object?)includesHours ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CurrencyCode", (object?)currencyCode ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeletePricingPlanAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlans_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- PlanFeature ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetPlanFeaturesByPlanIdAsync(int planId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlanFeatures_GetByPlan", c);
            cmd.Parameters.AddWithValue("@PlanId", planId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int? Id, string? PublicId)> InsertPlanFeatureAsync(int planId, string featureName, string? featureValue, short sortOrder)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlanFeatures_Insert", c);
            cmd.Parameters.AddWithValue("@PlanId", planId);
            cmd.Parameters.AddWithValue("@FeatureName", featureName);
            cmd.Parameters.AddWithValue("@FeatureValue", (object?)featureValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SortOrder", sortOrder);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task UpdatePlanFeatureAsync(int id, string? featureName, string? featureValue, short? sortOrder)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlanFeatures_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@FeatureName", (object?)featureName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@FeatureValue", (object?)featureValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SortOrder", (object?)sortOrder ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeletePlanFeatureAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_MembershipPlanFeatures_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Location ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllLocationsAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Locations_GetAll", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetLocationsAsync(int page, int limit, string? search)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Locations_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BranchId", DBNull.Value);
            cmd.Parameters.AddWithValue("@CompanyId", DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<(int? Id, string? PublicId)> InsertLocationAsync(int branchId, string name, string? address, int cityId, string? openingTime, string? closingTime, decimal? latitude, decimal? longitude, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Locations_Insert", c);
            cmd.Parameters.AddWithValue("@BranchId", branchId);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CityId", cityId);
            cmd.Parameters.AddWithValue("@OpeningTime", (object?)openingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ClosingTime", (object?)closingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Latitude", (object?)latitude ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Longitude", (object?)longitude ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task UpdateLocationAsync(int id, string? name, string? address, int? cityId, string? openingTime, string? closingTime, decimal? latitude, decimal? longitude)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Locations_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CityId", (object?)cityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@OpeningTime", (object?)openingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ClosingTime", (object?)closingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Latitude", (object?)latitude ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Longitude", (object?)longitude ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteLocationAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Locations_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Branch ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllBranchesAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Branches_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllCompaniesAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Companies_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllCitiesAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Cities_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        // --- Floor ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetFloorsAsync(int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Floors_GetList", c);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<int?> InsertFloorAsync(int locationId, string name, short floorNumber, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Floors_Insert", c);
            cmd.Parameters.AddWithValue("@LocationId", locationId);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@FloorNumber", floorNumber);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null;
            }
            return null;
        }

        // --- Space ---

        // Space types per location (SpaceTypes_Location P1_02..P1_04): @LocationId is only sent when there is one, and a
        // database without those scripts answers 8144 / 8145, so the call runs again without it (SpaceTypeSql).

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllSpaceTypesAsync(int? locationId = null) =>
            await SpaceTypeSql.WithLocationAsync(locationId, ReadSpaceTypesAsync);

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetSpaceTypesAsync(int page, int limit, int? locationId = null)
        {
            var all = await SpaceTypeSql.WithLocationAsync(locationId, ReadSpaceTypesAsync);
            int total = all.Count > 0 && all[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : all.Count;
            var rows = all.Skip((page - 1) * limit).Take(limit).ToList();
            return (rows, total);
        }

        /// <summary>WN_SpaceTypes_GetList: every type, or one location's (rows gain LocationId / LocationName with P1_02).</summary>
        private async Task<List<IDictionary<string, object?>>> ReadSpaceTypesAsync(int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceTypes_GetList", c);
            cmd.Parameters.AddWithValue("@CategoryId", DBNull.Value);
            if (locationId is not null) cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = locationId.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public Task<(int? Id, string? PublicId, int? LocationId)> InsertSpaceTypeAsync(string name, string? description, byte? categoryId, short? capacity, bool hourlyAllowed, int? accountReceivableId, int? rentAccountId, int? servicesIncomeId, int? salesTaxId, int? securityReceivedId, int? createdById, int? locationId = null) =>
            SpaceTypeSql.RulesAsync(() => SpaceTypeSql.WithLocationAsync(locationId, async loc =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_SpaceTypes_Insert", c);
                cmd.Parameters.AddWithValue("@Name", name);
                cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CategoryId", (object?)categoryId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Capacity", (object?)capacity ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@HourlyAllowed", hourlyAllowed ? 1 : 0);
                cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)accountReceivableId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@RentAccountId", (object?)rentAccountId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)servicesIncomeId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SalesTaxId", (object?)salesTaxId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)securityReceivedId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
                if (loc is not null) cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = loc.Value;   // none = location 1
                await using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return ((int?)null, (string?)null, (int?)null);
                var row = ToDict(r);
                // The procedure returns Id, IdGUID, Capacity (+ LocationId with P1_03).
                var publicId = row.TryGetValue("IdGUID", out var g) && g is not null ? g.ToString()
                             : row.TryGetValue("PublicId", out var p) ? p?.ToString() : null;
                return (row.TryGetValue("Id", out var id) && id is not null ? Convert.ToInt32(id) : (int?)null,
                        publicId,
                        row.TryGetValue("LocationId", out var l) && l is not null ? Convert.ToInt32(l) : (int?)null);
            }));

        public Task UpdateSpaceTypeAsync(int id, string? name, string? description, byte? categoryId, short? capacity, bool? hourlyAllowed, int? accountReceivableId, int? rentAccountId, int? servicesIncomeId, int? salesTaxId, int? securityReceivedId, int? updatedById, int? locationId = null) =>
            SpaceTypeSql.RulesAsync(() => SpaceTypeSql.WithLocationAsync(locationId, async loc =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_SpaceTypes_Update", c);
                cmd.Parameters.AddWithValue("@Id", id);
                cmd.Parameters.AddWithValue("@Name", (object?)name ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CategoryId", (object?)categoryId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Capacity", (object?)capacity ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@HourlyAllowed", hourlyAllowed.HasValue ? (object)(hourlyAllowed.Value ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)accountReceivableId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@RentAccountId", (object?)rentAccountId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)servicesIncomeId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SalesTaxId", (object?)salesTaxId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)securityReceivedId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
                if (loc is not null) cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = loc.Value;   // none = stays where it is
                await cmd.ExecuteNonQueryAsync();
                return true;
            }));

        public async Task<IEnumerable<IDictionary<string, object?>>> GetSpaceCategoriesAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceCategories_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public Task DeleteSpaceTypeAsync(int id) =>
            SpaceTypeSql.RulesAsync(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_SpaceTypes_Delete", c);
                cmd.Parameters.AddWithValue("@Id", id);
                await cmd.ExecuteNonQueryAsync();
                return true;
            });

        // --- Space ---



        public async Task<IEnumerable<IDictionary<string, object?>>> GetSpaceConfigAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetSpaceConfigV2Async(int? companyId, int? branchId, int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_GetListV2", c);
            cmd.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BranchId", (object?)branchId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<int> InsertSpaceConfigV2Async(SpaceConfigV2Request req, string? createdBy)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_Insert", c);

            decimal pricePerHour = req.PricePerHour ?? (req.BillingPeriodId == 1 ? req.Price : 0);
            decimal pricePerDay = req.PricePerDay ?? (req.BillingPeriodId == 2 ? req.Price : 0);
            decimal pricePerMonth = req.PricePerMonth ?? (req.BillingPeriodId == 4 || req.BillingPeriodId == null || (pricePerHour == 0 && pricePerDay == 0) ? req.Price : 0);

            cmd.Parameters.AddWithValue("@SpaceCategory", (object?)req.SpaceCategory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TotalSpaces", req.TotalSpaces);
            cmd.Parameters.AddWithValue("@CodePrefix", req.CodePrefix ?? string.Empty);
            cmd.Parameters.AddWithValue("@MinCode", req.MinCode);
            cmd.Parameters.AddWithValue("@OpeningTime", (object?)req.OpeningTime ?? "08:00");
            cmd.Parameters.AddWithValue("@ClosingTime", (object?)req.ClosingTime ?? "20:00");
            cmd.Parameters.AddWithValue("@SecurityDeposit", req.SecurityDeposit);
            cmd.Parameters.AddWithValue("@FloorId", (object?)req.FloorId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PricePerHour", pricePerHour);
            cmd.Parameters.AddWithValue("@PricePerDay", pricePerDay);
            cmd.Parameters.AddWithValue("@PricePerMonth", pricePerMonth);
            cmd.Parameters.AddWithValue("@Price", req.Price);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)req.BillingPeriodId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Amenities", (object?)req.Amenities ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)req.LocationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", (object?)req.SpaceTypeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedBy", (object?)createdBy ?? (object?)req.CreatedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RentAccountId", (object?)req.RentAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)req.SecurityReceivedId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)req.AccountReceivableId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)req.ServicesIncomeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SalesTaxId", (object?)req.SalesTaxId ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync() && r["NewId"] != DBNull.Value)
            {
                return Convert.ToInt32(r["NewId"]);
            }
            return 0;
        }

        public async Task UpdateSpaceConfigV2Async(int id, SpaceConfigV2Request req, string? updatedBy)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_Update", c);

            decimal pricePerHour = req.PricePerHour ?? (req.BillingPeriodId == 1 ? req.Price : 0);
            decimal pricePerDay = req.PricePerDay ?? (req.BillingPeriodId == 2 ? req.Price : 0);
            decimal pricePerMonth = req.PricePerMonth ?? (req.BillingPeriodId == 4 || req.BillingPeriodId == null || (pricePerHour == 0 && pricePerDay == 0) ? req.Price : 0);

            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@TotalSpaces", req.TotalSpaces);
            cmd.Parameters.AddWithValue("@CodePrefix", req.CodePrefix ?? string.Empty);
            cmd.Parameters.AddWithValue("@MinCode", req.MinCode);
            cmd.Parameters.AddWithValue("@OpeningTime", (object?)req.OpeningTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ClosingTime", (object?)req.ClosingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecurityDeposit", req.SecurityDeposit);
            cmd.Parameters.AddWithValue("@FloorId", (object?)req.FloorId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PricePerHour", pricePerHour);
            cmd.Parameters.AddWithValue("@PricePerDay", pricePerDay);
            cmd.Parameters.AddWithValue("@PricePerMonth", pricePerMonth);
            cmd.Parameters.AddWithValue("@Price", req.Price);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)req.BillingPeriodId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Amenities", (object?)req.Amenities ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)req.LocationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceTypeId", (object?)req.SpaceTypeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UpdatedBy", (object?)updatedBy ?? (object?)req.UpdatedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@RentAccountId", (object?)req.RentAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecurityReceivedId", (object?)req.SecurityReceivedId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AccountReceivableId", (object?)req.AccountReceivableId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ServicesIncomeId", (object?)req.ServicesIncomeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SalesTaxId", (object?)req.SalesTaxId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteSpaceConfigV2Async(int id)
        {
            await using var c = await Open();
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
                "UPDATE dbo.WN_SpaceConfig SET Status = 0, UpdatedOn = GETUTCDATE() WHERE Id = @Id", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<decimal> GetSecurityDepositAsync(string category)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_GetDepositByCategory", c);
            cmd.Parameters.AddWithValue("@CategoryCode", category);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return row.TryGetValue("SecurityDeposit", out var d) && d is not null ? Convert.ToDecimal(d) : 0;
            }
            return 0;
        }

        public async Task UpdateSpaceConfigAsync(string category, string? updatedBy, int? totalSpaces, string? defaultCapacities, string? openingTime, string? closingTime, decimal? securityDeposit, decimal? price = null, byte? billingPeriodId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_Update", c);
            cmd.Parameters.AddWithValue("@SpaceCategory", category);
            cmd.Parameters.AddWithValue("@UpdatedBy", (object?)updatedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TotalSpaces", (object?)totalSpaces ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DefaultCapacities", (object?)defaultCapacities ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@OpeningTime", (object?)openingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ClosingTime", (object?)closingTime ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecurityDeposit", (object?)securityDeposit ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Price", (object?)price ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BillingPeriodId", (object?)billingPeriodId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IDictionary<string, object?>> GenerateSpaceInventoryAsync(int locationId, int spaceTypeId, string codePrefix, int minCode, int totalSpaces)
        {
            await using var c = await Open();
            // If called with just a configId (locationId param used as configId, rest zero)
            int configId = (spaceTypeId == 0 && minCode == 0 && totalSpaces == 0)
                ? locationId
                : 0;

            if (configId == 0)
            {
                // Find config by locationId + spaceTypeId
                await using var find = new Microsoft.Data.SqlClient.SqlCommand(
                    "SELECT Id FROM dbo.WN_SpaceConfig WHERE LocationId=@L AND SpaceTypeId=@ST AND Status=1", c);
                find.Parameters.AddWithValue("@L", locationId);
                find.Parameters.AddWithValue("@ST", spaceTypeId);
                await using var fr = await find.ExecuteReaderAsync();
                if (await fr.ReadAsync()) configId = Convert.ToInt32(fr["Id"]);
            }

            if (configId == 0)
                return new Dictionary<string, object?> { ["ErrorMessage"] = "No active config found." };

            int actualLocationId = 0;
            int actualSpaceTypeId = 0;
            int configMinCode = 0;
            int configTotalSpaces = 0;

            await using (var configCmd = new Microsoft.Data.SqlClient.SqlCommand(
                "SELECT sc.MinCode, sc.TotalSpaces, sc.LocationId, sc.SpaceTypeId " +
                "FROM dbo.WN_SpaceConfig sc " +
                "WHERE sc.Id = @ConfigId AND sc.Status = 1", c))
            {
                configCmd.Parameters.AddWithValue("@ConfigId", configId);
                await using var configReader = await configCmd.ExecuteReaderAsync();
                if (await configReader.ReadAsync())
                {
                    configMinCode = Convert.ToInt32(configReader["MinCode"]);
                    configTotalSpaces = Convert.ToInt32(configReader["TotalSpaces"]);
                    actualLocationId = configReader["LocationId"] is int lid ? lid : Convert.ToInt32(configReader["LocationId"]);
                    actualSpaceTypeId = configReader["SpaceTypeId"] is int stid ? stid : Convert.ToInt32(configReader["SpaceTypeId"]);
                }
            }

            await using var cmd = SP("dbo.WN_SpaceConfig_GenerateSpaces", c);
            cmd.Parameters.AddWithValue("@ConfigId", configId);

            IDictionary<string, object?>? result;
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                result = await r.ReadAsync() ? ToDict(r) : null;
            }

            if (actualLocationId > 0 && actualSpaceTypeId > 0)
            {
                await using var fix = new Microsoft.Data.SqlClient.SqlCommand(
                    "UPDATE s SET " +
                    "    IsActive = ISNULL(s.IsActive, 1)," +
                    "    Status   = ISNULL(s.Status, 1) " +
                    "FROM dbo.WN_Spaces s " +
                    "WHERE s.LocationId = @LocationId AND s.SpaceTypeId = @SpaceTypeId;", c);
                fix.Parameters.AddWithValue("@LocationId", actualLocationId);
                fix.Parameters.AddWithValue("@SpaceTypeId", actualSpaceTypeId);
                await fix.ExecuteNonQueryAsync();
            }

            return result ?? new Dictionary<string, object?>();
        }



        public async Task<IEnumerable<IDictionary<string, object?>>> GetSpaceStatusForConfigAsync(int configId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_GetSpaceStatus", c);
            cmd.Parameters.AddWithValue("@ConfigId", configId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(List<string> Deleted, List<string> Blocked)> DeleteSpacesFromConfigAsync(int configId, string? spaceGuids)
        {
            var deleted = new List<string>();
            var blocked = new List<string>();

            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpaceConfig_DeleteSpaces", c);
            cmd.Parameters.AddWithValue("@ConfigId", configId);
            cmd.Parameters.AddWithValue("@SpaceGuids", (object?)spaceGuids ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                if (r["DeletedCode"] != DBNull.Value)
                    deleted.Add(r["DeletedCode"].ToString()!);
            }

            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    if (r["BlockedCode"] != DBNull.Value)
                        blocked.Add(r["BlockedCode"].ToString()!);
                }
            }

            return (deleted, blocked);
        }

        // --- Amenity ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllAmenitiesAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Amenities_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<int?> InsertAmenityAsync(string name, string? icon)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Amenities_Insert", c);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Icon", (object?)icon ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null;
            }
            return null;
        }

        // --- Gallery ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllGalleryImagesAsync(int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GalleryImages_GetAll", c);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetGalleryImagesAsync(int page, int limit, int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GalleryImages_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<(int? Id, string? PublicId)> InsertGalleryImageAsync(int? locationId, int? spaceId, string? title, string? description, string imageUrl, int sortOrder, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GalleryImages_Insert", c);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Title", (object?)title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ImageUrl", imageUrl);
            cmd.Parameters.AddWithValue("@SortOrder", sortOrder);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                        row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task UpdateGalleryImageAsync(int id, string? title, string? description, string? imageUrl, int? sortOrder)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GalleryImages_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@Title", (object?)title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ImageUrl", (object?)imageUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SortOrder", (object?)sortOrder ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteGalleryImageAsync(int id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GalleryImages_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Contact ---

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetContactsAsync(int page, int limit, string? search, string? inquiryType = null,
            BranchFilter? branch = null, string? category = null)
        {
            var scoped = branch is { IsNone: false } ? branch : null;
            List<IDictionary<string, object?>> rows;
            try
            {
                // INQ_01: the category-aware list (the old dbo.WN_Contacts_GetList is not changed).
                rows = await ReadContactListByCategoryAsync(page, limit, search, inquiryType, scoped, category);
            }
            catch (SqlException ex) when (ex.Number == 2812)
            {
                // No INQ_01 yet: every inquiry is a tour inquiry, so the old list answers "all" and "tour" alike, and there
                // are no Simple Inquiries (an empty page, so the CMS / app tab simply shows none).
                if (category == InquiryCategories.General)
                    return (new List<IDictionary<string, object?>>(), 0);
                try
                {
                    rows = await ReadContactListAsync(page, limit, search, inquiryType, scoped);
                }
                catch (SqlException ex2) when (ex2.Number == 8144 && scoped is not null)
                {
                    // "Too many arguments": the database does not have BR_01 yet (WN_Contacts_GetList without @LocationIds).
                    if (scoped.Requested)
                        throw new InvalidOperationException("Filtering by branch needs the database update BR_01_branch_routing.");
                    rows = await ReadContactListAsync(page, limit, search, inquiryType, null);   // everyone sees every inquiry, as before
                }
            }
            AddLocationColumns(rows);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        /// <summary>dbo.WN_Contacts_GetListByCategory (INQ_01): the list + @Category (null = all) + column InquiryCategory.</summary>
        private async Task<List<IDictionary<string, object?>>> ReadContactListByCategoryAsync(int page, int limit, string? search, string? inquiryType,
            BranchFilter? branch, string? category)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_GetListByCategory", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.Add("@InquiryType", SqlDbType.NVarChar, 20).Value = string.IsNullOrWhiteSpace(inquiryType) ? DBNull.Value : inquiryType;
            AddBranchParameters(cmd, branch);
            cmd.Parameters.Add("@Category", SqlDbType.NVarChar, 20).Value = (object?)category ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        private async Task<List<IDictionary<string, object?>>> ReadContactListAsync(int page, int limit, string? search, string? inquiryType, BranchFilter? branch)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            // Only sent when filtering, so the list keeps working on a database without CT_01 (no @InquiryType there).
            if (!string.IsNullOrWhiteSpace(inquiryType)) cmd.Parameters.AddWithValue("@InquiryType", inquiryType);
            // Only sent when there is a branch filter, so the list keeps working on a database without BR_01.
            AddBranchParameters(cmd, branch);
            SqlDataReader r;
            try { r = await cmd.ExecuteReaderAsync(); }
            catch (SqlException ex) when (ex.Number == 8144 && branch is null)
            {
                throw new InvalidOperationException("Filtering by Type needs the database update Database/Contact/CT_01_inquiry_type.txt.");
            }
            await using var _ = r;
            return await ReadAll(r);
        }

        /// <summary>@LocationIds (CSV, "-1" = none) and @IncludeNoLocation of the BR_01 list procedures.</summary>
        private static void AddBranchParameters(SqlCommand cmd, BranchFilter? branch)
        {
            if (branch is null || branch.IsNone) return;
            cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = branch.Csv!;
            cmd.Parameters.Add("@IncludeNoLocation", SqlDbType.Bit).Value = branch.IncludeUnassigned;
        }

        /// <summary>Rows read before BR_01 have no branch columns: add them empty, so every row has locationId / locationName.
        /// Rows read before INQ_01 have no InquiryCategory: every inquiry there is a tour inquiry.</summary>
        private static void AddLocationColumns(IEnumerable<IDictionary<string, object?>> rows)
        {
            foreach (var row in rows)
            {
                if (!row.ContainsKey("LocationId")) row["LocationId"] = null;
                if (!row.ContainsKey("LocationName")) row["LocationName"] = null;
                if (!row.TryGetValue("InquiryCategory", out var cat) || cat is null or DBNull) row["InquiryCategory"] = InquiryCategories.Tour;
            }
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetRecentContactsAsync(int top, BranchFilter? branch = null, string? category = null)
        {
            var scoped = branch is { IsNone: false } ? branch : null;
            List<IDictionary<string, object?>> rows;
            try
            {
                rows = await ReadRecentContactsByCategoryAsync(top, scoped, category);   // INQ_01
            }
            catch (SqlException ex) when (ex.Number == 2812)
            {
                // No INQ_01 yet: every inquiry is a tour inquiry; nothing is "general".
                if (category == InquiryCategories.General) return new List<IDictionary<string, object?>>();
                try
                {
                    rows = await ReadRecentContactsAsync(top, scoped);
                }
                catch (SqlException ex2) when (ex2.Number == 8144 && scoped is not null)
                {
                    rows = await ReadRecentContactsAsync(top, null);   // no BR_01 yet: every inquiry, as before
                }
            }
            AddLocationColumns(rows);
            return rows;
        }

        private async Task<List<IDictionary<string, object?>>> ReadRecentContactsByCategoryAsync(int top, BranchFilter? branch, string? category)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_GetRecentByCategory", c);
            cmd.Parameters.AddWithValue("@Top", top);
            AddBranchParameters(cmd, branch);
            cmd.Parameters.Add("@Category", SqlDbType.NVarChar, 20).Value = (object?)category ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        private async Task<List<IDictionary<string, object?>>> ReadRecentContactsAsync(int top, BranchFilter? branch)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_GetRecent", c);
            cmd.Parameters.AddWithValue("@Top", top);
            AddBranchParameters(cmd, branch);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int? Id, string? PublicId)> InsertContactAsync(string contactType, int? userId, string name, string email, string? phone, string? message,
            string? inquiryType = null, string? referenceName = null, int? locationId = null)
        {
            try
            {
                return await InsertContactCoreAsync(contactType, userId, name, email, phone, message, inquiryType, referenceName, locationId);
            }
            catch (SqlException ex) when (ex.Number is 8144 or 8145 && locationId is not null)
            {
                // "Too many arguments" (8144) or "@LocationId is not a parameter" (8145, the usual answer to a named
                // parameter the procedure lacks): the database does not have BR_01 yet (WN_Contacts_Insert without @LocationId).
                // Save the inquiry without its branch (the branch name stays in the message) rather than lose it.
                return await InsertContactAsync(contactType, userId, name, email, phone, message, inquiryType, referenceName, null);
            }
            catch (SqlException ex) when (ex.Number is 8144 or 8145 && inquiryType is not null)
            {
                // 8144 / 8145 (see above): the database does not have CT_01 yet (WN_Contacts_Insert without @InquiryType).
                // Save the inquiry without its Type rather than lose it (website / WhatsApp forms keep working).
                return await InsertContactCoreAsync(contactType, userId, name, email, phone, message, null, null, null);
            }
        }

        private async Task<(int? Id, string? PublicId)> InsertContactCoreAsync(string contactType, int? userId, string name, string email, string? phone, string? message,
            string? inquiryType, string? referenceName, int? locationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_Insert", c);
            cmd.Parameters.AddWithValue("@ContactType", contactType);
            cmd.Parameters.AddWithValue("@UserId", (object?)userId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Email", email);
            cmd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Message", (object?)message ?? DBNull.Value);
            if (inquiryType is not null)
            {
                cmd.Parameters.AddWithValue("@InquiryType", inquiryType);
                cmd.Parameters.AddWithValue("@ReferenceName", (object?)referenceName ?? DBNull.Value);
            }
            if (locationId is not null) cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = locationId.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var row = ToDict(r);
                return (row.TryGetValue("Id", out var id) ? Convert.ToInt32(id) : (int?)null,
                                row.TryGetValue("PublicId", out var g) ? g?.ToString() : null);
            }
            return (null, null);
        }

        public async Task<int?> UpdateContactLocationAsync(Guid publicId, int? locationId, int? updatedById, string? scopeLocationIds)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Contacts_UpdateLocation", c);
                cmd.Parameters.Add("@PublicId", SqlDbType.UniqueIdentifier).Value = publicId;
                cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
                cmd.Parameters.Add("@UpdatedById", SqlDbType.Int).Value = (object?)updatedById ?? DBNull.Value;
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)scopeLocationIds ?? DBNull.Value;
                return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; } // procedure missing: BR_01 not run
        }

        public async Task<int?> UpdateContactInquiryTypeAsync(Guid publicId, string inquiryType, string? referenceName, int? updatedById)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Contacts_UpdateInquiryType", c);
                cmd.Parameters.AddWithValue("@PublicId", publicId);
                cmd.Parameters.AddWithValue("@InquiryType", inquiryType);
                cmd.Parameters.AddWithValue("@ReferenceName", (object?)referenceName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; } // procedure missing: CT_01 not run
        }

        public async Task<bool> UpdateContactStatusAsync(int id, byte statusId, int? updatedById, string? source = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_UpdateStatus", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@StatusId", statusId);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);
            // @Source (QA_05): only the row of that table. Only sent when given, so the call works before QA_05.
            if (source is not null) cmd.Parameters.Add("@Source", SqlDbType.NVarChar, 20).Value = source;
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqlException ex) when (ex.Number == 8144 && source is not null) { return false; } // no QA_05 yet: nothing changed
            return true;
        }

        public async Task<bool> DeleteContactAsync(int id, string? source = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Contacts_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            if (source is not null) cmd.Parameters.Add("@Source", SqlDbType.NVarChar, 20).Value = source;
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqlException ex) when (ex.Number == 8144 && source is not null) { return false; } // no QA_05 yet: nothing deleted
            return true;
        }

        // ---- Tour inquiry feedback (dbo.WN_ContactFeedback). SQL error 208 = table not created yet. ----

        public async Task<bool> InsertContactFeedbackAsync(int contactId, string outcome, string? reason, DateTime? followUpOn, int? quotationId, int? createdById)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = new SqlCommand(@"
                    INSERT INTO dbo.WN_ContactFeedback (ContactId, Outcome, Reason, FollowUpOn, QuotationId, CreatedById)
                    VALUES (@ContactId, @Outcome, @Reason, @FollowUpOn, @QuotationId, @CreatedById);", c);
                cmd.Parameters.AddWithValue("@ContactId", contactId);
                cmd.Parameters.AddWithValue("@Outcome", outcome);
                cmd.Parameters.AddWithValue("@Reason", (object?)reason ?? DBNull.Value);
                cmd.Parameters.Add("@FollowUpOn", SqlDbType.Date).Value = (object?)followUpOn?.Date ?? DBNull.Value;
                cmd.Parameters.AddWithValue("@QuotationId", (object?)quotationId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number == 208) { return false; }
        }

        public async Task<Dictionary<int, IDictionary<string, object?>>> GetLatestContactFeedbackAsync(IEnumerable<int> contactIds)
        {
            var result = new Dictionary<int, IDictionary<string, object?>>();
            var ids = contactIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            try
            {
                await using var c = await Open();
                // Ids are ints from the inquiry list, never user text.
                await using var cmd = new SqlCommand($@"
                    SELECT f.ContactId, f.Outcome, f.Reason, f.FollowUpOn, f.QuotationId, f.CreatedOn
                    FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY ContactId ORDER BY Id DESC) AS rn
                          FROM dbo.WN_ContactFeedback WITH (NOLOCK)
                          WHERE ContactId IN ({string.Join(",", ids)})) f
                    WHERE f.rn = 1;", c);
                await using var r = await cmd.ExecuteReaderAsync();
                foreach (var row in await ReadAll(r))
                    result[Convert.ToInt32(row["ContactId"])] = row;
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return result;
        }

        public async Task<List<(int ContactId, DateTime FollowUpOn)>> GetDueContactFollowUpsAsync(DateTime today, IReadOnlyCollection<int>? locationIds = null,
            string? category = null)
        {
            var list = new List<(int, DateTime)>();
            try
            {
                await using var c = await Open();
                // Location-bound staff: their inquiries + those without a branch (once BR_01 has added the column).
                var branch = BranchSql.Contacts(await BranchSql.ContactsHaveLocationAsync(c), "ct", locationIds)
                             + BranchSql.ContactsCategory(await BranchSql.ContactsHaveCategoryAsync(c), "ct", category);
                await using var cmd = new SqlCommand($@"
                    SELECT f.ContactId, f.FollowUpOn
                    FROM (SELECT ContactId, Outcome, FollowUpOn, ROW_NUMBER() OVER (PARTITION BY ContactId ORDER BY Id DESC) AS rn
                          FROM dbo.WN_ContactFeedback WITH (NOLOCK)) f
                    JOIN dbo.WN_Contacts ct WITH (NOLOCK) ON ct.Id = f.ContactId
                    WHERE f.rn = 1 AND f.Outcome = N'future_prospect' AND f.FollowUpOn <= @Today{branch};", c);
                cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.GetDateTime(1)));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return list;
        }

        // --- Dashboard ---

        /// <summary>
        /// Live bookings on the admin dashboard: WN_BookingStatuses codes Pending / Confirmed (ids from the table). A space is "in use"
        /// (Occupancy KPI and its list of rooms) when it is active (WN_Spaces.Status = 1) and a live, not deleted booking on it
        /// has StartOn &lt;= now &lt;= EndOn (business time, to the second). Keep GetDashboardOverviewDbAsync and
        /// GetDashboardOccupiedSpacesDbAsync on this rule so the list always matches the card.
        /// </summary>
        private const string DashboardLiveBookingStatuses =
            "SELECT bs_.Id FROM dbo.WN_BookingStatuses bs_ WITH (NOLOCK) WHERE bs_.Code IN (N'Pending', N'Confirmed')";

        /// <summary>Closed bookings (WN_BookingStatuses Rejected, NoShow, Cancelled), a subquery for IN (...).</summary>
        private const string DashboardClosedBookingStatuses =
            "SELECT bs_.Id FROM dbo.WN_BookingStatuses bs_ WITH (NOLOCK) WHERE bs_.Code IN (N'Rejected', N'NoShow', N'Cancelled')";

        /// <summary>dbo.WN_BookingRoomLines (MRQ_61) is on the server: a yes is kept, a no is re-checked every minute (process-wide).</summary>
        private static volatile bool _roomLines;
        private static long _roomLinesCheckedTicks;

        private static async Task<bool> HasRoomLinesAsync(SqlConnection c)
        {
            if (_roomLines) return true;
            long last = Interlocked.Read(ref _roomLinesCheckedTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < TimeSpan.TicksPerMinute) return false;
            await using var cmd = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.WN_BookingRoomLines', N'IF') IS NOT NULL THEN 1 ELSE 0 END", c);
            bool ok = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            if (ok) _roomLines = true; else Interlocked.Exchange(ref _roomLinesCheckedTicks, DateTime.UtcNow.Ticks);
            return ok;
        }

        /// <summary>WN_Invoices has its own LocationId (custom invoices); read once, it does not go away.</summary>
        private static bool? _invoicesHaveLocation;

        private static async Task<bool> InvoicesHaveLocationColumnAsync(SqlConnection c)
        {
            if (_invoicesHaveLocation is bool known) return known;
            await using var cmd = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_Invoices', N'LocationId') IS NULL THEN 0 ELSE 1 END", c);
            var has = Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            _invoicesHaveLocation = has;
            return has;
        }

        /// <summary>
        /// Admin dashboard overview (read-only): [0] headline numbers, [1] last 6 months,
        /// [2] overdue invoices, [3] leases ending soon, [4] bookings waiting for confirmation,
        /// [5] receivables aging, [6] occupancy by space type, [7] top customers, [8] lease expiries next 6 months.
        /// Live bookings = WN_BookingStatuses Pending / Confirmed; leases ending soon (card and list) = Confirmed, as the
        /// chart drill-down (WN_Dash_OverviewBookings, BK_12). The previous period never reaches into the current one.
        /// A custom range (<paramref name="customFrom"/> .. <paramref name="customTo"/>, both days included) replaces the
        /// period: invoiced / paid / top customers count invoices issued in it, the comparison is the same number of days
        /// just before it (occupancy and active bookings: that many days ago), the trend shows every month it touches
        /// (inside the range) and lease expiries look 3 months ahead, as for a month. Without it nothing changes.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetDashboardOverviewDbAsync(IReadOnlyCollection<int>? locationIds, int endingSoonDays,
            IEnumerable<int> openInvoiceStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds, string period = "month", DateTime? businessNow = null,
            DateTime? customFrom = null, DateTime? customTo = null)
        {
            // Period: this month / quarter / year (calendar, to date). Comparisons are against the previous period;
            // trend charts cover 6 / 12 / 24 months and lease expiries look 3 / 6 / 12 months ahead.
            var custom = customFrom.HasValue && customTo.HasValue && customFrom.Value.Date <= customTo.Value.Date;
            var months = period == "year" ? 12 : period == "quarter" ? 3 : 1;
            var seriesMonths = period == "year" ? 24 : period == "quarter" ? 12 : 6;
            var aheadMonths = period == "year" ? 12 : period == "quarter" ? 6 : 3;
            if (custom)
            {
                // Every calendar month the range touches (at most 25 for the longest range, two years); ahead as a month.
                seriesMonths = Math.Clamp((customTo!.Value.Year - customFrom!.Value.Year) * 12 + customTo.Value.Month - customFrom.Value.Month + 1, 1, 25);
                aheadMonths = 3;
            }
            // Status IDs are ints from code (OrderStatus lookups), never user input.
            static string List(IEnumerable<int> ids) { var l = ids.Distinct().ToList(); return l.Count == 0 ? "-1" : string.Join(",", l); }
            // Still owed is worked out from the amounts (Owed below, as the Invoices list), so openInvoiceStatusIds is not used.
            var paid = List(paidStatusIds); var voids = List(voidStatusIds);
            // Location filter: null = all locations; otherwise only spaces in those locations (ints, never user text).
            var spaceLocFilter = locationIds is null ? "1 = 1" : $"s.LocationId IN ({List(locationIds)})";
            await using var c = await Open();
            // Every room of a multi-room booking counts for occupancy once MRQ_61 is on the server (DashboardRoomsSql); else today's text.
            var roomLines = await HasRoomLinesAsync(c);
            var bookingRows = DashboardRoomsSql.OverviewBookings(roomLines);
            // An invoice belongs to its own location (custom invoices), else its booking's room location; the customer's
            // profile location never counts. Same rule as the Invoices list (LST_02), so the cards and the list agree.
            var invLocFilter = locationIds is null ? "1 = 1"
                : await InvoicesHaveLocationColumnAsync(c)
                    ? $"COALESCE(i.LocationId, s.LocationId) IN ({List(locationIds)})"
                    : $"s.LocationId IN ({List(locationIds)})";
            var sql = $@"
                DECLARE @Now DATETIME2(0) = @BizNow;   -- business (Pakistan) wall-clock time from the app clock
                -- same point, one period ago (a custom range: as many days ago as the range is long)
                DECLARE @MonthAgo DATETIME2(0) = CASE WHEN @FromP IS NULL THEN DATEADD(MONTH, -@PMonths, @Now)
                                                      ELSE DATEADD(DAY, -(DATEDIFF(DAY, @FromP, @ToP) + 1), @Now) END;
                DECLARE @Today DATE = CAST(@Now AS DATE);
                DECLARE @MonthStart DATE = DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1);
                DECLARE @PStart DATE = CASE WHEN @FromP IS NOT NULL THEN @FromP ELSE CASE @PMonths
                    WHEN 12 THEN DATEFROMPARTS(YEAR(@Today), 1, 1)
                    WHEN 3  THEN DATEFROMPARTS(YEAR(@Today), ((MONTH(@Today) - 1) / 3) * 3 + 1, 1)
                    ELSE @MonthStart END END;
                DECLARE @PEnd DATE = DATEADD(DAY, 1, @ToP);   -- custom range: the day after its last day; NULL = to date
                -- Invoiced / Paid / still owed of the period count invoices by their rent period, so the period has an END: the
                -- whole month / quarter / year (an invoice made early for a later month belongs to that month, not to this one).
                -- They are compared with the WHOLE previous period, as the CEO and Sales dashboards do.
                DECLARE @PBillEnd DATE = COALESCE(@PEnd, DATEADD(MONTH, @PMonths, @PStart));
                -- previous period to date (a custom range: the same number of days just before it)
                DECLARE @PrevMonthStart DATE = CASE WHEN @FromP IS NULL THEN DATEADD(MONTH, -@PMonths, @PStart)
                                                    ELSE DATEADD(DAY, -(DATEDIFF(DAY, @FromP, @ToP) + 1), @FromP) END;
                DECLARE @PrevEnd DATE = CASE WHEN @FromP IS NULL THEN DATEADD(DAY, DATEDIFF(DAY, @PStart, @Today) + 1, @PrevMonthStart)
                                             ELSE @FromP END;
                -- never past the start of the current period (e.g. 31 Mar: the previous month to date would run into March)
                IF @PrevEnd > @PStart SET @PrevEnd = @PStart;
                DECLARE @SeriesEnd DATE = CASE WHEN @ToP IS NULL THEN @MonthStart ELSE DATEFROMPARTS(YEAR(@ToP), MONTH(@ToP), 1) END;
                DECLARE @SoonEnd DATETIME2(0) = DATEADD(DAY, @Days, @Now);

                DECLARE @Spaces TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200));
                INSERT INTO @Spaces (Id, Name)
                SELECT s.Id, COALESCE(NULLIF(s.Name, ''), s.Code)
                  FROM dbo.WN_Spaces s WITH (NOLOCK)
                 WHERE s.Status = 1 AND {spaceLocFilter};

{DashboardRoomsSql.OverviewLive(roomLines)}

                DECLARE @Inv TABLE (Id INT PRIMARY KEY, InvoiceNumber NVARCHAR(50), BookingId INT NULL, UserId INT NULL, IssuedOn DATETIME NULL, DueOn DATE NULL, GrandTotal DECIMAL(18,4), PaidTotal DECIMAL(18,4), StatusId INT, WhtAmount DECIMAL(18,4), Owed BIT, PeriodStart DATETIME NULL,
                                     Deposit DECIMAL(18,4) NOT NULL DEFAULT 0);   -- the refundable security deposit on the invoice (not revenue; capped at the total)
                -- Owed = still owed, as the Invoices list works it out from the amounts: not Paid (nothing left after WHT, and
                -- something paid or a Paid status). A Paid status with nothing paid is still owed.
                INSERT INTO @Inv
                SELECT i.Id, i.InvoiceNumber, i.BookingId, i.UserId, i.IssuedOn, i.DueOn, ISNULL(i.GrandTotal, 0), ISNULL(i.PaidTotal, 0), i.StatusId, ISNULL(i.WHTAmount, 0),
                       CASE WHEN ROUND(ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0), 2) <= 0.005
                                 AND (ISNULL(i.PaidTotal, 0) > 0 OR i.StatusId IN ({paid})) THEN 0 ELSE 1 END,
                       COALESCE(i.BillingPeriodStart, b.StartOn, i.IssuedOn),  -- rent period the invoice is for (Invoiced / Paid / Owed cards of the period)
                       CASE WHEN ISNULL(i.SecurityDepositAmount, 0) <= 0 OR ISNULL(i.GrandTotal, 0) <= 0 THEN 0
                            WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END   -- as the CEO / Sales dashboards
                  FROM dbo.WN_Invoices i WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                  LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                 WHERE i.StatusId NOT IN ({voids})
                    AND ISNULL(i.StatusId, 0) <> 40
                    AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus = N'Approved')
                   AND {invLocFilter};

{DashboardRoomsSql.OverviewCounts(roomLines, paid)}

                -- [1] last 12 months (occupancy measured at month end, or now for the current month); a custom range:
                -- the months it touches, money and new bookings inside it
                ;WITH m AS (
                    SELECT n, DATEADD(MONTH, -n, @SeriesEnd) AS MStart
                      FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12),(13),(14),(15),(16),(17),(18),(19),(20),(21),(22),(23),(24)) v(n)
                     WHERE n < @Series
                )
                SELECT CONVERT(VARCHAR(7), m.MStart, 126) AS Month,
                       (SELECT COUNT(*) FROM dbo.WN_Bookings nb WITH (NOLOCK)
                         WHERE ISNULL(nb.IsDeleted, 0) = 0 AND nb.SpaceId IN (SELECT Id FROM @Spaces)
                           AND nb.CreatedOn >= m.MStart AND nb.CreatedOn < DATEADD(MONTH, 1, m.MStart)
                           AND (@PEnd IS NULL OR (nb.CreatedOn >= DATEADD(MINUTE, -@UtcShift, CAST(@PStart AS DATETIME2(0)))
                                                  AND nb.CreatedOn < DATEADD(MINUTE, -@UtcShift, CAST(@PEnd AS DATETIME2(0)))))   -- CreatedOn is UTC
                           AND nb.BookingStatusId NOT IN ({DashboardClosedBookingStatuses})) AS NewBookings,
                       (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE IssuedOn >= m.MStart AND IssuedOn < DATEADD(MONTH, 1, m.MStart)
                           AND (@PEnd IS NULL OR (IssuedOn >= @PStart AND IssuedOn < @PEnd))) AS Invoiced,   -- without security deposits
                       (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE IssuedOn >= m.MStart AND IssuedOn < DATEADD(MONTH, 1, m.MStart)
                           AND (@PEnd IS NULL OR (IssuedOn >= @PStart AND IssuedOn < @PEnd)) AND StatusId IN ({paid})) AS Paid,
                       (SELECT COUNT(DISTINCT SpaceId) FROM @Live
                         WHERE StartOn <= x.At AND EndOn >= x.At) AS Occupied
                  FROM m
                 CROSS APPLY (SELECT CASE WHEN m.MStart = @MonthStart THEN @Now ELSE DATEADD(SECOND, -1, CAST(DATEADD(MONTH, 1, m.MStart) AS DATETIME2(0))) END AS At) x
                 ORDER BY m.MStart;

                -- [2] overdue invoices
                SELECT TOP 6 i.BookingId, i.InvoiceNumber AS Reference, i.DueOn AS [Date], (i.GrandTotal - i.WhtAmount - i.PaidTotal) AS Amount,
                       sp.Name AS Space,
                       COALESCE(NULLIF(cust.Name, ''), NULLIF(u.Name, ''), NULLIF(u.UserName, ''), NULLIF(u.Email, ''), 'Customer') AS Customer
                  FROM @Inv i
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                  LEFT JOIN @Spaces sp ON sp.Id = b.SpaceId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(b.UserId, i.UserId)
                 OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                                  OR (ISNULL(b.UserId, i.UserId) IS NOT NULL AND cu.UserId = ISNULL(b.UserId, i.UserId))
                                  OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
                 WHERE i.Owed = 1 AND i.DueOn < @Today
                 ORDER BY i.DueOn, i.Id;

                -- [3] leases ending soon
                SELECT TOP 6 l.Id AS BookingId, CONCAT('#', l.Id) AS Reference, l.EndOn AS [Date], l.TotalAmount AS Amount,
                       sp.Name AS Space,
                       COALESCE(NULLIF(cust.Name, ''), NULLIF(u.Name, ''), NULLIF(u.UserName, ''), NULLIF(u.Email, ''), 'Customer') AS Customer
                  FROM {bookingRows} l
                  JOIN @Spaces sp ON sp.Id = l.SpaceId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = l.UserId
                 OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (l.CustomerCode IS NOT NULL AND cu.Code = l.CustomerCode)
                                  OR (l.UserId IS NOT NULL AND cu.UserId = l.UserId)
                                  OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
                 WHERE l.StatusCode = N'Confirmed' AND l.EndOn >= @Now AND l.EndOn <= @SoonEnd
                 ORDER BY l.EndOn;

                -- [4] bookings waiting for confirmation
                SELECT TOP 6 l.Id AS BookingId, CONCAT('#', l.Id) AS Reference, l.StartOn AS [Date], l.TotalAmount AS Amount,
                       sp.Name AS Space,
                       COALESCE(NULLIF(cust.Name, ''), NULLIF(u.Name, ''), NULLIF(u.UserName, ''), NULLIF(u.Email, ''), 'Customer') AS Customer
                  FROM {bookingRows} l
                  JOIN @Spaces sp ON sp.Id = l.SpaceId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = l.UserId
                 OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (l.CustomerCode IS NOT NULL AND cu.Code = l.CustomerCode)
                                  OR (l.UserId IS NOT NULL AND cu.UserId = l.UserId)
                                  OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
                 WHERE l.StatusCode = N'Pending' AND l.EndOn >= @Now
                 ORDER BY l.StartOn;

                -- [5] receivables aging (open balance by days past due)
                SELECT b.Bucket, b.SortOrder, ISNULL(SUM(x.Balance), 0) AS Amount, COUNT(x.Id) AS Invoices
                  FROM (VALUES ('Not due', 0), ('1-30 days', 1), ('31-60 days', 2), ('61-90 days', 3), ('90+ days', 4)) b(Bucket, SortOrder)
                  LEFT JOIN (
                        SELECT i.Id, (i.GrandTotal - i.WhtAmount - i.PaidTotal) AS Balance,
                               CASE WHEN i.DueOn IS NULL OR i.DueOn >= @Today THEN 0
                                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 30 THEN 1
                                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 60 THEN 2
                                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 90 THEN 3
                                    ELSE 4 END AS SortOrder
                          FROM @Inv i WHERE i.Owed = 1
                  ) x ON x.SortOrder = b.SortOrder
                 GROUP BY b.Bucket, b.SortOrder
                 ORDER BY b.SortOrder;

                -- [6] occupancy by space type (right now)
                SELECT COALESCE(NULLIF(st.Description, ''), 'Other') AS SpaceType,
                       COUNT(*) AS Total,
                       SUM(occ.IsOccupied) AS Occupied
                  FROM dbo.WN_Spaces s WITH (NOLOCK)
                  JOIN @Spaces sp ON sp.Id = s.Id
                  LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                 OUTER APPLY (SELECT CASE WHEN EXISTS (SELECT 1 FROM @Live l WHERE l.SpaceId = s.Id AND l.StartOn <= @Now AND l.EndOn >= @Now)
                                          THEN 1 ELSE 0 END AS IsOccupied) occ
                 GROUP BY COALESCE(NULLIF(st.Description, ''), 'Other')
                 ORDER BY COUNT(*) DESC;

                -- [7] top customers by invoiced amount, last 12 months
                SELECT TOP 5 t.Customer, SUM(t.GrandTotal) AS Amount, COUNT(*) AS Invoices
                  FROM (
                        SELECT i.GrandTotal,
                               COALESCE(NULLIF(cust.Name, ''), NULLIF(u.Name, ''), NULLIF(u.UserName, ''), CONCAT('Customer #', ISNULL(b.UserId, i.UserId))) AS Customer
                          FROM @Inv i
                          LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                          LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(b.UserId, i.UserId)
                         OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                        FROM dbo.WN_Customers cu WITH (NOLOCK)
                                       WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                                          OR (ISNULL(b.UserId, i.UserId) IS NOT NULL AND cu.UserId = ISNULL(b.UserId, i.UserId))
                                          OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
                         WHERE i.IssuedOn >= @PStart AND (@PEnd IS NULL OR i.IssuedOn < @PEnd)
                  ) t
                 GROUP BY t.Customer
                 ORDER BY SUM(t.GrandTotal) DESC;

                -- [8] leases expiring, next 6 months
                ;WITH f AS (
                    SELECT n, DATEADD(MONTH, n, @MonthStart) AS MStart FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11)) v(n) WHERE n < @Ahead
                )
                SELECT CONVERT(VARCHAR(7), f.MStart, 126) AS Month,
                       (SELECT COUNT(*) FROM {bookingRows} l WHERE l.EndOn >= f.MStart AND l.EndOn < DATEADD(MONTH, 1, f.MStart) AND l.EndOn >= @Now) AS Leases,
                       (SELECT ISNULL(SUM(l.TotalAmount), 0) FROM {bookingRows} l WHERE l.EndOn >= f.MStart AND l.EndOn < DATEADD(MONTH, 1, f.MStart) AND l.EndOn >= @Now) AS Value
                  FROM f
                 ORDER BY f.MStart;";
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
            cmd.Parameters.Add("@Days", SqlDbType.Int).Value = endingSoonDays;
            cmd.Parameters.Add("@PMonths", SqlDbType.Int).Value = months;
            cmd.Parameters.Add("@BizNow", SqlDbType.DateTime2).Value = businessNow ?? _clock.Now;
            cmd.Parameters.Add("@Series", SqlDbType.Int).Value = seriesMonths;
            cmd.Parameters.Add("@Ahead", SqlDbType.Int).Value = aheadMonths;
            cmd.Parameters.Add("@FromP", SqlDbType.Date).Value = custom ? (object)customFrom!.Value.Date : DBNull.Value;
            cmd.Parameters.Add("@ToP", SqlDbType.Date).Value = custom ? (object)customTo!.Value.Date : DBNull.Value;
            // Bookings.CreatedOn is stored in UTC: a custom range's Pakistan days start this many minutes earlier in UTC.
            cmd.Parameters.Add("@UtcShift", SqlDbType.Int).Value = custom ? (int)_clock.TimeZone.GetUtcOffset(customFrom!.Value).TotalMinutes : 0;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>
        /// The rooms behind the overview's Occupancy KPI (read-only), on the same rule (see DashboardLiveBookingStatuses):
        /// [0] TotalSpaces = active spaces in the locations, [1] one row per active space with a live booking covering now.
        /// When a space has several (e.g. morning + evening shifts) the row shows a confirmed one before a pending one,
        /// then the earliest start, and BookingCount says how many there are. Sorted by location, then room.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetDashboardOccupiedSpacesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow)
        {
            // Location filter as the overview: null = all locations; otherwise only spaces in those locations (ints, never user text).
            var ids = locationIds?.Distinct().ToList();
            var spaceLocFilter = ids is null ? "1 = 1" : $"s.LocationId IN ({(ids.Count == 0 ? "-1" : string.Join(",", ids))})";
            await using var c = await Open();
            var roomLines = await HasRoomLinesAsync(c);   // every room of a multi-room booking (DashboardRoomsSql), as the overview
            var sql = $@"
                DECLARE @Now DATETIME2(0) = @BizNow;   -- business (Pakistan) wall-clock time from the app clock, as the overview

                -- [0] the card's ""of Y"": active spaces
                SELECT COUNT(*) AS TotalSpaces
                  FROM dbo.WN_Spaces s WITH (NOLOCK)
                 WHERE s.Status = 1 AND {spaceLocFilter};

                -- [1] the card's ""X"": active spaces with a live booking right now, one row each
{DashboardRoomsSql.OccupiedSpacesLive(roomLines, spaceLocFilter, DashboardLiveBookingStatuses)}
                SELECT s.Id AS SpaceId, s.Code AS SpaceCode, COALESCE(NULLIF(s.Name, ''), s.Code) AS Room,
                       s.LocationId, loc.Name AS Location, COALESCE(NULLIF(st.Description, ''), 'Other') AS SpaceType,
                       s.Capacity AS Seats, NULLIF(l.Capacity, 0) AS BookedSeats,
                       l.Id AS BookingId, l.StartOn, l.EndOn, l.BookingStatusId AS StatusId,
                       COALESCE(NULLIF(bs.Label, ''),
                                CASE l.BookingStatusId WHEN 1 THEN 'Pending' WHEN 2 THEN 'Confirmed' END,
                                CONCAT('Status ', l.BookingStatusId)) AS Status,
                       l.BookingCount, l.CustomerCode,
                       COALESCE(NULLIF(cust.Name, ''), NULLIF(u.Name, ''), NULLIF(u.UserName, ''), NULLIF(u.Email, ''), 'Customer') AS Customer
                  FROM live l
                  JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = l.SpaceId
                  LEFT JOIN dbo.WN_Locations loc WITH (NOLOCK) ON loc.Id = s.LocationId
                  LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                  LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = l.BookingStatusId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = l.UserId
                 OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (l.CustomerCode IS NOT NULL AND cu.Code = l.CustomerCode)
                                  OR (l.UserId IS NOT NULL AND cu.UserId = l.UserId)
                                  OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                               ORDER BY CASE WHEN cu.Code = l.CustomerCode THEN 0 WHEN cu.UserId = l.UserId THEN 1 ELSE 2 END, cu.Id) cust
                 WHERE l.rn = 1
                 ORDER BY loc.Name, Room, s.Code, s.Id;";
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
            cmd.Parameters.Add("@BizNow", SqlDbType.DateTime2).Value = businessNow;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>
        /// Security-deposit money actually received (read-only; the dashboard's "Security collected" card and its list). Same rule as the CEO
        /// dashboard's money received (dbo.WN_Ceo_Records_Receipts, RC_06), deposit part only: an active fee receipt (WN_FeeReceipts.Status = 1)
        /// counts its SecurityDepositAmount (at most its TotalAmount) on its ReceiptDate; a paid payment (WN_Payments.StatusId = 2) counts its
        /// share of its invoice's deposit (Amount x deposit / GrandTotal) on its Pakistan paid day (PaidOn, else CreatedOn, UTC), unless its
        /// invoice has an active receipt (counted once, as the receipt). Rows without deposit money are left out. Location as the overview's
        /// invoices: the invoice's own location, else its booking's space; null = all. [from, toExclusive) and [prevFrom, prevToExclusive) are Pakistan days.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetDashboardSecurityCollectedDbAsync(IReadOnlyCollection<int>? locationIds, DateTime from,
            DateTime? toExclusive, DateTime prevFrom, DateTime prevToExclusive)
        {
            var ids = locationIds?.Distinct().ToList();
            await using var c = await Open();
            var locExpr = await InvoicesHaveLocationColumnAsync(c) ? "COALESCE(i.LocationId, s.LocationId)" : "s.LocationId";
            // Location ids are ints from code, never user text.
            var locFilter = ids is null ? "1 = 1" : $"{locExpr} IN ({(ids.Count == 0 ? "-1" : string.Join(",", ids))})";
            // One SELECT (CTEs, no temporary tables): every receipt / payment with deposit money in the period or the previous one;
            // the service totals them, so the card and the list can never disagree.
            var sql = $@"
                ;WITH rec AS (
                    -- active fee receipts: the deposit inside the receipt, on the receipt date
                    SELECT N'receipt' AS Kind, fr.Id AS RefId, fr.ReceiptDate AS ReceivedOn, CAST(fr.Code AS NVARCHAR(150)) AS ReceiptNumber,
                           CAST(v.Code AS NVARCHAR(100)) AS VoucherNumber, i.Id AS InvoiceId, CAST(i.InvoiceNumber AS NVARCHAR(100)) AS InvoiceNumber,
                           b.Id AS BookingId, CAST(b.ChallanNumber AS NVARCHAR(100)) AS ChallanNumber, COALESCE(NULLIF(s.Name, ''), s.Code) AS Space,
                           {locExpr} AS LocationId, ISNULL(b.UserId, i.UserId) AS UserId, b.CustomerCode, fr.CustomerIdGUID AS CustomerGuid,
                           CAST(CASE WHEN fr.SecurityDepositAmount > fr.TotalAmount THEN fr.TotalAmount ELSE fr.SecurityDepositAmount END AS DECIMAL(18,4)) AS Amount
                      FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
                      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.PublicId = fr.InvoiceIdGUID
                      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                      LEFT JOIN dbo.Vouchers v WITH (NOLOCK) ON v.Id = fr.VoucherId
                     WHERE fr.Status = 1 AND ISNULL(fr.SecurityDepositAmount, 0) > 0 AND ISNULL(fr.TotalAmount, 0) > 0
                       AND (fr.ReceiptDate >= @PrevFrom AND fr.ReceiptDate < @PrevEnd OR fr.ReceiptDate >= @From AND (@To IS NULL OR fr.ReceiptDate < @To))
                       AND {locFilter}
                    UNION ALL
                    -- paid payments (Pakistan day = UTC + the zone's offset): their share of the invoice's deposit
                    SELECT N'payment', p.Id, pd.PaidDay,
                           CAST(COALESCE(NULLIF(LTRIM(RTRIM(p.TransactionRef)), N''), NULLIF(LTRIM(RTRIM(p.GatewayRef)), N''), CONCAT(N'Payment #', p.Id)) AS NVARCHAR(150)),
                           NULL, i.Id, CAST(i.InvoiceNumber AS NVARCHAR(100)), b.Id, CAST(b.ChallanNumber AS NVARCHAR(100)), COALESCE(NULLIF(s.Name, ''), s.Code),
                           {locExpr}, COALESCE(b.UserId, i.UserId, p.UserIdInt), b.CustomerCode, NULL,
                           CAST(ISNULL(p.Amount, 0) * (CASE WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END) / i.GrandTotal AS DECIMAL(18,4))
                      FROM dbo.WN_Payments p WITH (NOLOCK)
                      JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = p.InvoiceId
                      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = COALESCE(p.BookingIdInt, i.BookingId)
                      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                     CROSS APPLY (SELECT CAST(DATEADD(MINUTE, @UtcShift, COALESCE(p.PaidOn, p.CreatedOn)) AS DATE) AS PaidDay) pd
                     WHERE p.StatusId = 2 AND ISNULL(p.Amount, 0) > 0 AND ISNULL(i.SecurityDepositAmount, 0) > 0 AND ISNULL(i.GrandTotal, 0) > 0
                       AND (pd.PaidDay >= @PrevFrom AND pd.PaidDay < @PrevEnd OR pd.PaidDay >= @From AND (@To IS NULL OR pd.PaidDay < @To))
                       AND {locFilter}
                       AND NOT EXISTS (SELECT 1 FROM dbo.WN_FeeReceipts fr WITH (NOLOCK) WHERE fr.Status = 1 AND fr.InvoiceIdGUID = i.PublicId)
                )
                -- the customer of a row: the receipt's customer first, else the booking's code, else the user
                SELECT r.Kind, r.RefId, r.ReceivedOn, r.ReceiptNumber, r.VoucherNumber, r.InvoiceId, r.InvoiceNumber, r.BookingId, r.ChallanNumber, r.Space,
                       r.LocationId, loc.Name AS Location, r.Amount,
                       COALESCE(NULLIF(cust.Person, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(cust.Company, N''), NULLIF(u.Email, N''),
                                CASE WHEN r.UserId IS NOT NULL THEN CONCAT(N'Customer #', r.UserId) ELSE N'Customer' END) AS Customer,
                       NULLIF(cust.Company, N'') AS Company,
                       COALESCE(CAST(cust.Id AS NVARCHAR(60)), CONCAT(N'u', r.UserId), CONCAT(N'r', r.Kind, r.RefId)) AS CustomerKey,
                       CASE WHEN r.ReceivedOn >= @From AND (@To IS NULL OR r.ReceivedOn < @To) THEN 1 ELSE 0 END AS InPeriod
                  FROM rec r
                  LEFT JOIN dbo.WN_Locations loc WITH (NOLOCK) ON loc.Id = r.LocationId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = r.UserId
                 OUTER APPLY (SELECT TOP 1 cu.Id, NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N'') AS Person, cu.Company
                                FROM dbo.WN_Customers cu WITH (NOLOCK)
                               WHERE (r.CustomerGuid IS NOT NULL AND cu.IdGUID = r.CustomerGuid)
                                  OR (r.CustomerCode IS NOT NULL AND cu.Code = r.CustomerCode)
                                  OR (r.UserId IS NOT NULL AND cu.UserId = r.UserId)
                               ORDER BY CASE WHEN r.CustomerGuid IS NOT NULL AND cu.IdGUID = r.CustomerGuid THEN 0
                                             WHEN r.CustomerCode IS NOT NULL AND cu.Code = r.CustomerCode THEN 1 ELSE 2 END, cu.Id) cust
                 ORDER BY r.ReceivedOn DESC, r.Kind, r.RefId DESC;";
            await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
            cmd.Parameters.Add("@From", SqlDbType.Date).Value = from.Date;
            cmd.Parameters.Add("@To", SqlDbType.Date).Value = (object?)toExclusive?.Date ?? DBNull.Value;
            cmd.Parameters.Add("@PrevFrom", SqlDbType.Date).Value = prevFrom.Date;
            cmd.Parameters.Add("@PrevEnd", SqlDbType.Date).Value = prevToExclusive.Date;
            cmd.Parameters.Add("@UtcShift", SqlDbType.Int).Value = (int)_clock.TimeZone.GetUtcOffset(from).TotalMinutes;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>
        /// Admin sidebar badges (read-only, polled every 60 s by every open admin tab): one row of scalar counts of
        /// work waiting on staff right now. @Loc limits the counts that have a location (via the space) to that
        /// location; machines stay global; tour inquiries (contacts) follow @branchLocationIds (their branches + those without
        /// one, BR_01). Status values are the ones the screens and services write:
        /// agreements 'EmailFailed' / 'EmailHeld' / 'EmailDiscarded' / signed copy on file (WN_Agreements.SignedPdfPath), contacts StatusId 1 = New,
        /// bookings 1 / 5 = old / new Pending, quotations 'Accepted' / 'Declined', KYC document Status 0 = Pending.
        /// </summary>
        public async Task<List<(string Key, string ItemKey)>> GetNavBadgeItemsDbAsync(IReadOnlyCollection<int>? locationIds, IEnumerable<int> openInvoiceStatusIds, DateTime businessToday, DateTime businessNow,
            IReadOnlyCollection<int>? branchLocationIds = null)
        {
            // One row per item waiting on staff: K = badge, ItemKey = what "read" remembers. The key includes the
            // part that makes an item new again (e.g. agreement status, quotation status, KYC document count).
            // Status IDs are ints from code (OrderStatus lookups), never user input.
            var open = openInvoiceStatusIds.Distinct().ToList();
            var openList = open.Count == 0 ? "-1" : string.Join(",", open);
            // Location-bound staff: every location they are assigned to (ints from claims, never user text); null = all.
            var locList = locationIds is null ? null : (locationIds.Distinct().ToList() is { Count: > 0 } ll ? string.Join(",", ll) : "-1");
            string InLoc(string column) => locList is null ? "1 = 1" : $"{column} IN ({locList})";
            string SpaceIn(string spaceIdColumn) => locList is null ? "1 = 1"
                : $"EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = {spaceIdColumn} AND s.LocationId IN ({locList}))";
            await using var c = await Open();
            // Offline machines of the caller's locations (and unassigned ones) once machines have a location.
            var machinesLoc = DeviceLocationSql.Filter(await DeviceLocationSql.HasColumnAsync(c), "hd", locationIds);
            // Tour inquiries of the caller's locations and those without a branch (once BR_01 has added WN_Contacts.LocationId).
            var contactsLoc = BranchSql.Contacts(await BranchSql.ContactsHaveLocationAsync(c), "ct", branchLocationIds);
            // INQ_01: the Tour Inquiries badge counts tour inquiries only; new Simple Inquiries have their own badge.
            var hasCategory = await BranchSql.ContactsHaveCategoryAsync(c);
            var tourOnly = BranchSql.ContactsCategory(hasCategory, "ct", InquiryCategories.Tour);
            var sql = $@"
                DECLARE @Items TABLE (K VARCHAR(20) NOT NULL, ItemKey NVARCHAR(100) NOT NULL);

                -- KYC: the documents table is read only by stored procedures elsewhere; skip it if it is not there.
                IF OBJECT_ID(N'dbo.WN_CustomerKYCDocuments', N'U') IS NOT NULL
                    INSERT INTO @Items (K, ItemKey)
                    SELECT 'Kyc', CONCAT(d.CustomerId, ':', COUNT(*))
                      FROM dbo.WN_CustomerKYCDocuments d WITH (NOLOCK)
                     WHERE d.IsActive = 1 AND d.Status = 0   -- KycDocumentStatus.Pending
                       AND ({(locList is null ? "1 = 1" : $@"EXISTS (
                            SELECT 1
                              FROM dbo.WN_Customers cu WITH (NOLOCK)
                              LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = cu.UserId
                             WHERE cu.Id = d.CustomerId
                               AND ({InLoc("u.LocationId")} OR EXISTS (
                                    SELECT 1
                                      FROM dbo.WN_Bookings kb WITH (NOLOCK)
                                      JOIN dbo.WN_Spaces ks WITH (NOLOCK) ON ks.Id = kb.SpaceId
                                     WHERE {InLoc("ks.LocationId")}
                                       AND (kb.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND kb.UserId = cu.UserId)))))")})
                     GROUP BY d.CustomerId;

                INSERT INTO @Items (K, ItemKey)
                -- signed copy waiting for verification (customer upload or admin upload not yet confirmed) + send failures
                SELECT 'Agreements', CONCAT(a.Id, ':', a.Status)
                  FROM dbo.WN_Agreements a WITH (NOLOCK)
                  JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
                 WHERE a.BookingId IS NULL
                   AND (a.Status IN ('EmailFailed', 'EmailHeld', 'EmailDiscarded') OR (a.SignedPdfPath IS NOT NULL AND a.SignedPdfPath <> ''))
                   AND ISNULL(q.Status, '') NOT IN ('Declined', 'Rejected', 'Cancelled', 'Expired')
                   AND NOT EXISTS (SELECT 1 FROM dbo.WN_Agreements a2 WITH (NOLOCK)
                                    WHERE a2.QuotationId = a.QuotationId AND a2.Id > a.Id)
                   AND {SpaceIn("q.SpaceId")}
                UNION ALL
                -- contact + book-tour messages still New (WN_Contacts_Insert writes StatusId 1), plus the old website bookings
                -- still only in WN_BookTour (no branch; status 0 / 1 / empty = New, as the list shows them): the same
                -- inquiries as the Tour Inquiries New filter and the dashboard figure. Their keys start with bt.
                SELECT 'Contacts', CAST(ct.Id AS NVARCHAR(20)) FROM dbo.WN_Contacts ct WITH (NOLOCK) WHERE ct.StatusId = 1{contactsLoc}{tourOnly}
                UNION ALL{(hasCategory ? $@"
                -- Simple Inquiries (INQ_01): WhatsApp customers who typed free text, still New.
                SELECT 'ContactsGeneral', CAST(ct.Id AS NVARCHAR(20)) FROM dbo.WN_Contacts ct WITH (NOLOCK)
                 WHERE ct.StatusId = 1{contactsLoc}{BranchSql.ContactsCategory(true, "ct", InquiryCategories.General)}
                UNION ALL" : "")}
                SELECT 'Contacts', CONCAT('bt', bt.Id) FROM dbo.WN_BookTour bt WITH (NOLOCK) WHERE {BranchSql.OldWebsiteNewWhere}
                UNION ALL
                -- bookings waiting for confirmation (same rule as the dashboard's PendingConfirmations)
                SELECT 'Bookings', CAST(b.Id AS NVARCHAR(20))
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                 WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 5) AND b.EndOn >= @Now
                   AND {SpaceIn("b.SpaceId")}
                UNION ALL
                -- accepted by the customer (agreement not sent yet) + declined in the last 7 days
                SELECT 'Quotations', CONCAT(q.Id, ':', q.Status)
                  FROM dbo.WN_Quotations q WITH (NOLOCK)
                 WHERE (q.Status = 'Accepted'
                        OR (q.Status = 'Declined' AND EXISTS (
                               SELECT 1 FROM dbo.WN_QuotationResponses qr WITH (NOLOCK)
                                WHERE qr.QuotationId = q.Id AND qr.ResponseType = 'Declined'
                                  AND qr.RespondedDate >= DATEADD(DAY, -7, GETUTCDATE()))))   -- RespondedDate is written with GETUTCDATE()
                   AND {SpaceIn("q.SpaceId")}
                UNION ALL
                -- overdue: still owed (Unpaid / Partial / Challan Expire, legacy + OrderStatus) and past the due date
                SELECT 'Invoices', CAST(i.Id AS NVARCHAR(20))
                  FROM dbo.WN_Invoices i WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                 WHERE i.StatusId IN ({openList}) AND i.DueOn < @Today AND ISNULL(i.StatusId, 0) <> 40
                   AND {SpaceIn("b.SpaceId")}
                UNION ALL
                -- door access suspended right now: open suspension, no override running, booking still running
                -- (same conditions as GetHikAccessOverviewDbAsync)
                SELECT 'AccessSuspended', CAST(sus.Id AS NVARCHAR(20))
                  FROM dbo.WN_HIK_BookingAccessSuspensions sus WITH (NOLOCK)
                  JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = sus.BookingId
                 WHERE sus.ResolvedAt IS NULL
                   AND (sus.OverrideUntil IS NULL OR sus.OverrideUntil < @Today)
                   AND ISNULL(b.IsDeleted, 0) = 0
                   AND b.BookingStatusId NOT IN (3, 4, 6, 86) -- rejected / old cancelled / no show / cancelled
                   AND EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                                WHERE d.BookingGuid = b.IdGUID AND d.IsDeleted = 0
                                  AND d.EndDateTime >= @Today)   -- = MAX(EndDateTime) >= @Today
                   AND {SpaceIn("b.SpaceId")}
                UNION ALL
                -- offline door machines; Last_seen makes a machine that drops off again count as new
                SELECT 'MachinesOffline', CONCAT(hd.Id, ':', CONVERT(VARCHAR(19), hd.Last_seen, 126))
                  FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 0{machinesLoc};

                SELECT K, ItemKey FROM @Items;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = businessToday.Date;
            cmd.Parameters.Add("@Now", SqlDbType.DateTime2).Value = businessNow;
            var list = new List<(string, string)>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add((r.GetString(0), r.GetString(1)));
            return list;
        }

        public async Task<Dictionary<string, HashSet<string>>> GetNavBadgeReadsDbAsync(string userEmail)
        {
            // Item keys each user marked as read, per sidebar route (WN_NAV_BadgeReads; created by the user's script).
            await using var c = await Open();
            const string sql = @"
                IF OBJECT_ID(N'dbo.WN_NAV_BadgeReads', N'U') IS NOT NULL
                    SELECT RouteKey, ReadItems FROM dbo.WN_NAV_BadgeReads WITH (NOLOCK) WHERE UserEmail = @Email;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 200).Value = userEmail;
            var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var items = r.IsDBNull(1) ? null : System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(1));
                result[r.GetString(0)] = new HashSet<string>(items ?? new List<string>());
            }
            return result;
        }

        public async Task<bool> SaveNavBadgeReadsDbAsync(string userEmail, IDictionary<string, List<string>> itemsByRoute)
        {
            await using var c = await Open();
            const string ensureTableSql = @"
                IF OBJECT_ID(N'dbo.WN_NAV_BadgeReads', N'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.WN_NAV_BadgeReads (
                        UserEmail NVARCHAR(200) NOT NULL,
                        RouteKey NVARCHAR(100) NOT NULL,
                        ReadItems NVARCHAR(MAX) NULL,
                        ReadAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                        CONSTRAINT PK_WN_NAV_BadgeReads PRIMARY KEY CLUSTERED (UserEmail, RouteKey)
                    );
                END";
            await using (var ensureCmd = new SqlCommand(ensureTableSql, c))
                await ensureCmd.ExecuteNonQueryAsync();

            const string sql = @"
                UPDATE dbo.WN_NAV_BadgeReads SET ReadItems = @Items, ReadAt = SYSUTCDATETIME()
                 WHERE UserEmail = @Email AND RouteKey = @Route;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.WN_NAV_BadgeReads (UserEmail, RouteKey, ReadItems, ReadAt)
                    VALUES (@Email, @Route, @Items, SYSUTCDATETIME());";
            foreach (var (route, items) in itemsByRoute)
            {
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 200).Value = userEmail;
                cmd.Parameters.Add("@Route", SqlDbType.NVarChar, 100).Value = route;
                cmd.Parameters.Add("@Items", SqlDbType.NVarChar, -1).Value = System.Text.Json.JsonSerializer.Serialize(items);
                await cmd.ExecuteNonQueryAsync();
            }
            return true;
        }

        public async Task<IEnumerable<IEnumerable<IDictionary<string, object?>>>> GetDashboardSummaryAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Dashboard_GetSummary", c);
            await using var r = await cmd.ExecuteReaderAsync();
            var results = new List<List<IDictionary<string, object?>>>();
            do { results.Add(await ReadAll(r)); } while (await r.NextResultAsync());
            return results;
        }

        public async Task<(CustomerBalanceSummaryDto Summary, List<CustomerBalanceItemDto> Customers)> GetCustomerBalancesDbAsync(
            int? locationId, string? allowedLocationIds, string? search, bool onlyWithBalance, int top)
        {
            var summary = new CustomerBalanceSummaryDto();
            var customers = new List<CustomerBalanceItemDto>();
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Dashboard_GetCustomerBalances", c);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Search", string.IsNullOrWhiteSpace(search) ? DBNull.Value : (object)search.Trim());
            cmd.Parameters.AddWithValue("@OnlyWithBalance", onlyWithBalance);
            cmd.Parameters.AddWithValue("@Top", top);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                summary.TotalCustomersWithBalance = r["TotalCustomersWithBalance"] != DBNull.Value ? Convert.ToInt32(r["TotalCustomersWithBalance"]) : 0;
                summary.TotalBalanceRemaining = r["TotalBalanceRemaining"] != DBNull.Value ? Convert.ToDecimal(r["TotalBalanceRemaining"]) : 0m;
                summary.TotalOverdueBalance = r["TotalOverdueBalance"] != DBNull.Value ? Convert.ToDecimal(r["TotalOverdueBalance"]) : 0m;
                summary.TotalOpenInvoices = r["TotalOpenInvoices"] != DBNull.Value ? Convert.ToInt32(r["TotalOpenInvoices"]) : 0;
                summary.TotalCustomers = r["TotalCustomers"] != DBNull.Value ? Convert.ToInt32(r["TotalCustomers"]) : 0;
            }

            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    customers.Add(new CustomerBalanceItemDto
                    {
                        CustomerId = Convert.ToInt32(r["CustomerId"]),
                        CustomerCode = r["CustomerCode"] != DBNull.Value ? Convert.ToString(r["CustomerCode"]) ?? "" : "",
                        CustomerName = r["CustomerName"] != DBNull.Value ? Convert.ToString(r["CustomerName"]) ?? "" : "",
                        CompanyName = r["CompanyName"] != DBNull.Value ? Convert.ToString(r["CompanyName"]) ?? "" : "",
                        Email = r["Email"] != DBNull.Value ? Convert.ToString(r["Email"]) : null,
                        PhoneNumber = r["PhoneNumber"] != DBNull.Value ? Convert.ToString(r["PhoneNumber"]) : null,
                        TotalInvoices = r["TotalInvoices"] != DBNull.Value ? Convert.ToInt32(r["TotalInvoices"]) : 0,
                        OpenInvoicesCount = r["OpenInvoicesCount"] != DBNull.Value ? Convert.ToInt32(r["OpenInvoicesCount"]) : 0,
                        OverdueInvoicesCount = r["OverdueInvoicesCount"] != DBNull.Value ? Convert.ToInt32(r["OverdueInvoicesCount"]) : 0,
                        TotalInvoiced = r["TotalInvoiced"] != DBNull.Value ? Convert.ToDecimal(r["TotalInvoiced"]) : 0m,
                        TotalPaid = r["TotalPaid"] != DBNull.Value ? Convert.ToDecimal(r["TotalPaid"]) : 0m,
                        BalanceRemaining = r["BalanceRemaining"] != DBNull.Value ? Convert.ToDecimal(r["BalanceRemaining"]) : 0m,
                        OverdueBalance = r["OverdueBalance"] != DBNull.Value ? Convert.ToDecimal(r["OverdueBalance"]) : 0m,
                        LatestInvoiceDate = r["LatestInvoiceDate"] != DBNull.Value ? Convert.ToDateTime(r["LatestInvoiceDate"]).ToString("yyyy-MM-dd") : null
                    });
                }
            }
            return (summary, customers);
        }

        // --- AccountCOA ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllAccountsCoaAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccountsCOA_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IDictionary<string, object?>?> GetAccountCoaByIdAsync(int accountId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccountsCOA_GetById", c);
            cmd.Parameters.AddWithValue("@AccountId", accountId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        // --- AmountFields ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllAmountFieldsAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AmountFields_GetList", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetWhtRateOptionsAsync(bool includeInactive = false)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_WHTaxRate_GetList", c);
            if (includeInactive) cmd.Parameters.AddWithValue("@IncludeInactive", true);   // WHT_13 adds the parameter
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        private static (int Id, decimal Rate, bool Active)? WhtRow(IDictionary<string, object?> r)
        {
            object? Get(string k) => r.FirstOrDefault(kv => string.Equals(kv.Key, k, StringComparison.OrdinalIgnoreCase)).Value;
            var id = Get("Id"); var rate = Get("WHRate"); var st = Get("Status");
            if (id is null || id is DBNull || rate is null || rate is DBNull) return null;
            bool active = st is null || st is DBNull || Convert.ToInt32(st) != 0;
            return (Convert.ToInt32(id), Convert.ToDecimal(rate), active);
        }

        /// <summary>
        /// Column holding the chosen WN_WHTaxRate Id: WHTaxId (after rename) or WHTRate_ID or the old name
        /// (WN_Bookings.WHTRate / WN_Quotations.WithholdingTaxRate), so the API works across schema versions.
        /// </summary>
        private static async Task<string> WhtIdColumnAsync(SqlConnection c, string table, string oldName, SqlTransaction? tx = null)
        {
            await using var cmd = new SqlCommand("SELECT CASE WHEN COL_LENGTH(@T, 'WHTaxId') IS NOT NULL THEN 'WHTaxId' WHEN COL_LENGTH(@T, 'WHTRate_ID') IS NOT NULL THEN 'WHTRate_ID' ELSE @O END", c, tx);
            cmd.Parameters.AddWithValue("@T", table);
            cmd.Parameters.AddWithValue("@O", oldName);
            return (string)(await cmd.ExecuteScalarAsync() ?? oldName);
        }

        /// <summary>The WHT rate Id from a quotation / booking row, under WHTaxId, WHTRate_ID, or the old column name.</summary>
        public static object? WhtIdValue(IDictionary<string, object?> row, string oldName)
        {
            if (row.TryGetValue("WHTaxId", out var t) && t is not null && t is not DBNull) return t;
            if (row.TryGetValue("WHTRate_ID", out var v) && v is not null && v is not DBNull) return v;
            return row.TryGetValue(oldName, out var o) && o is not null && o is not DBNull ? o : null;
        }

        public async Task<decimal> ResolveWhtRatePercentAsync(decimal? value)
        {
            if (value is not > 0) return value ?? 0m;
            if (value.Value != Math.Floor(value.Value)) return value.Value;   // a fraction is always a percentage
            try
            {
                var rows = await GetWhtRateOptionsAsync(includeInactive: true);
                var match = rows.Select(WhtRow).FirstOrDefault(x => x.HasValue && x.Value.Id == (int)value.Value);
                return match?.Rate ?? value.Value;
            }
            catch (SqlException)
            {
                return value.Value;   // list not installed yet: the stored value is a percentage
            }
        }

        public async Task<bool> IsActiveWhtTaxRateIdAsync(decimal? value)
        {
            if (value is not > 0 || value.Value != Math.Floor(value.Value)) return false;
            var rows = await GetWhtRateOptionsAsync();
            return rows.Select(WhtRow).Any(x => x.HasValue && x.Value.Id == (int)value.Value && x.Value.Active);
        }

        public async Task UpdateAmountFieldAccountAsync(int id, int? accountId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AmountFields_UpdateAccount", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@AccountId", (object?)accountId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Customer ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAllCustomersAsync(int page, int limit, string? search)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> SearchCustomersAsync(string query)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_Search", c);
            cmd.Parameters.AddWithValue("@Query", query);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        private static void AddIdOrGuidParameters(SqlCommand cmd, string identifier)
        {
            if (Guid.TryParse(identifier, out var guidVal))
            {
                cmd.Parameters.AddWithValue("@IdGUID", guidVal);
                cmd.Parameters.AddWithValue("@Id", DBNull.Value);
            }
            else if (int.TryParse(identifier, out var intVal))
            {
                cmd.Parameters.AddWithValue("@IdGUID", DBNull.Value);
                cmd.Parameters.AddWithValue("@Id", intVal);
            }
            else
            {
                cmd.Parameters.AddWithValue("@IdGUID", DBNull.Value);
                cmd.Parameters.AddWithValue("@Id", DBNull.Value);
            }
        }

        public async Task<IDictionary<string, object?>?> GetCustomerByGuidAsync(string guid)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetByGuid", c);
            AddIdOrGuidParameters(cmd, guid);
            IDictionary<string, object?>? row;
            await using (var r = await cmd.ExecuteReaderAsync())
                row = await r.ReadAsync() ? ToDict(r) : null;
            if (row is null) return null;

            // WN_Customers_GetByGuid has no NTN / SECP columns; the list (WN_Customers_GetList) has them.
            if (!row.ContainsKey("NTN") && row.TryGetValue("Id", out var cid) && cid is not null)
            {
                await using var tax = new SqlCommand(
                    "SELECT NTN, SecpRegistrationNo FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @Id;", c);
                tax.Parameters.Add("@Id", SqlDbType.Int).Value = Convert.ToInt32(cid);
                await using var tr = await tax.ExecuteReaderAsync();
                if (await tr.ReadAsync())
                {
                    row["NTN"] = N(tr["NTN"]);
                    row["SecpRegistrationNo"] = N(tr["SecpRegistrationNo"]);
                }
            }

            // Combined invoices (CMB 2.8): the "keep invoices separate" option (CMB_01's column; false before it).
            if (!row.ContainsKey("KeepInvoicesSeparate") && row.TryGetValue("Id", out var kid) && kid is not null)
                row["KeepInvoicesSeparate"] = await ReadKeepInvoicesSeparateAsync(c, Convert.ToInt32(kid));
            return row;
        }

        private static volatile bool _keepSeparateColumn;   // once there, kept
        private static volatile bool _customerOptionReady;  // CMB_44: once there, kept

        private static async Task<bool> ReadKeepInvoicesSeparateAsync(SqlConnection c, int customerId)
        {
            if (!_keepSeparateColumn)
            {
                // A batch naming a missing column fails to compile, so look first.
                await using var chk = new SqlCommand("SELECT CASE WHEN COL_LENGTH(N'dbo.WN_Customers', N'KeepInvoicesSeparate') IS NULL THEN 0 ELSE 1 END;", c);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync()) == 0) return false;
                _keepSeparateColumn = true;
            }
            await using var cmd = new SqlCommand("SELECT CAST(KeepInvoicesSeparate AS BIT) FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @Id;", c);
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = customerId;
            var v = await cmd.ExecuteScalarAsync();
            return v is bool b && b;
        }

        private static async Task<bool> CustomerOptionReadyAsync(SqlConnection c)
        {
            if (_customerOptionReady) return true;
            await using var chk = new SqlCommand(@"SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.parameters
                WHERE object_id = OBJECT_ID(N'dbo.WN_Customers_Update') AND name = N'@KeepInvoicesSeparate') THEN 1 ELSE 0 END;", c);
            bool ok = Convert.ToInt32(await chk.ExecuteScalarAsync()) == 1;
            if (ok) _customerOptionReady = true;
            return ok;
        }

        public async Task<List<List<IDictionary<string, object?>>>?> GetCustomerOverviewAsync(int customerId, DateTime bizNow,
            IEnumerable<int> openStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds, int top)
        {
            // Status ids are ints from the OrderStatus lookup, never user input.
            static string Csv(IEnumerable<int> ids) => string.Join(",", ids.Distinct());
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Customers_GetOverview", c);
                cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                cmd.Parameters.Add("@BizNow", SqlDbType.DateTime2).Value = bizNow;
                cmd.Parameters.Add("@OpenStatusIds", SqlDbType.NVarChar, 400).Value = Csv(openStatusIds);
                cmd.Parameters.Add("@PaidStatusIds", SqlDbType.NVarChar, 400).Value = Csv(paidStatusIds);
                cmd.Parameters.Add("@VoidStatusIds", SqlDbType.NVarChar, 400).Value = Csv(voidStatusIds);
                cmd.Parameters.Add("@Top", SqlDbType.Int).Value = top;
                await using var r = await cmd.ExecuteReaderAsync();
                var sets = new List<List<IDictionary<string, object?>>>();
                do { sets.Add(await ReadAll(r)); } while (await r.NextResultAsync());
                return sets;
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; } // procedure missing: CD_01 not run
        }

        public async Task<IDictionary<string, object?>> CreateCustomerAsync(string firstName, string? lastName, string email, string? phone, string? cnic, string? address, int? cityId, string? notes, string? createdBy, int? userId = null, string? company = null, string? CustomerTypeId = null, int? CountryId = null, string? IdentificationDocumentTypeId = null, string? ntn = null, string? secp = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_Insert", c);
            cmd.Parameters.AddWithValue("@FirstName", firstName);
            cmd.Parameters.AddWithValue("@LastName", string.IsNullOrWhiteSpace(lastName) ? DBNull.Value : (object)lastName);
            cmd.Parameters.AddWithValue("@Email", email);
            cmd.Parameters.AddWithValue("@PhoneNumber", string.IsNullOrWhiteSpace(phone) ? DBNull.Value : (object)phone);
            cmd.Parameters.AddWithValue("@CnicOrPassport", string.IsNullOrWhiteSpace(cnic) ? DBNull.Value : (object)cnic);
            cmd.Parameters.AddWithValue("@Address", string.IsNullOrWhiteSpace(address) ? DBNull.Value : (object)address);
            cmd.Parameters.AddWithValue("@CityId", cityId is > 0 ? (object)cityId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@Notes", string.IsNullOrWhiteSpace(notes) ? DBNull.Value : (object)notes);
            cmd.Parameters.AddWithValue("@CreatedBy", string.IsNullOrWhiteSpace(createdBy) ? DBNull.Value : (object)createdBy);
            cmd.Parameters.AddWithValue("@UserId", userId is > 0 ? (object)userId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@Company", string.IsNullOrWhiteSpace(company) ? DBNull.Value : (object)company);
            cmd.Parameters.AddWithValue("@CustomerTypeId", string.IsNullOrWhiteSpace(CustomerTypeId) || CustomerTypeId == "0" ? DBNull.Value : (object)CustomerTypeId);
            cmd.Parameters.AddWithValue("@CountryId", CountryId is > 0 ? (object)CountryId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@IdentificationDocumentTypeId", string.IsNullOrWhiteSpace(IdentificationDocumentTypeId) || IdentificationDocumentTypeId == "0" ? DBNull.Value : (object)IdentificationDocumentTypeId);
            cmd.Parameters.AddWithValue("@NTN", string.IsNullOrWhiteSpace(ntn) ? DBNull.Value : (object)ntn);
            cmd.Parameters.AddWithValue("@SecpRegistrationNo", string.IsNullOrWhiteSpace(secp) ? DBNull.Value : (object)secp);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return ToDict(r);
            return new Dictionary<string, object?>();
        }

        public async Task<IDictionary<string, object?>?> UpdateCustomerAsync(string guid, string? firstName, string? lastName, string? email, string? phone, string? cnic, string? address, int? cityId, string? notes, bool? isActive, string? company = null, string? ntn = null, string? secp = null, bool? keepInvoicesSeparate = null)
        {
            await using var c = await Open();
            // Combined invoices (CMB_44): the parameter is sent only for a change, and only once the procedure takes it; checked before
            // anything is saved, so a database without CMB_44 refuses the change instead of saving the other fields without it.
            if (keepInvoicesSeparate.HasValue && !await CustomerOptionReadyAsync(c))
                throw new WorkNest.Application.Services.CombinedInvoices.CustomerOptionMissingException();
            await using var cmd = SP("dbo.WN_Customers_Update", c);
            if (keepInvoicesSeparate.HasValue) cmd.Parameters.Add("@KeepInvoicesSeparate", SqlDbType.Bit).Value = keepInvoicesSeparate.Value;
            AddIdOrGuidParameters(cmd, guid);
            cmd.Parameters.AddWithValue("@FirstName", (object?)firstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LastName", (object?)lastName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Email", (object?)email ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CnicOrPassport", (object?)cnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CityId", (object?)cityId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IsActive", isActive.HasValue ? (object)(isActive.Value ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("@Company", (object?)company ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@NTN", (object?)ntn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecpRegistrationNo", (object?)secp ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<int> SyncCustomerDetailsAsync(int customerId, string? oldEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_SyncDetails", c);
            cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
            cmd.Parameters.Add("@OldEmail", SqlDbType.NVarChar, 255).Value = (object?)oldEmail ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() && !r.IsDBNull(0) ? Convert.ToInt32(r.GetValue(0)) : 0;
        }

        public async Task<bool> CustomerEmailInUseAsync(int customerId, string email)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_EmailInUse", c);
            cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
            cmd.Parameters.Add("@Email", SqlDbType.NVarChar, 255).Value = email;
            var v = await cmd.ExecuteScalarAsync();
            return v is not null && v != DBNull.Value && Convert.ToBoolean(v);
        }

        public async Task DeleteCustomerAsync(string guid)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_Delete", c);
            AddIdOrGuidParameters(cmd, guid);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IDictionary<string, object?>?> GetCustomerByUserIdAsync(int userId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetByUserId", c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IDictionary<string, object?>?> GetCustomerByEmailAsync(string email)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetByEmail", c);
            cmd.Parameters.AddWithValue("@Email", email);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IReadOnlyList<IDictionary<string, object?>>?> FindPossibleDuplicateCustomersAsync(
            WorkNest.Application.DTOs.Customer.CustomerDuplicateQuery query)
        {
            static object V(string? s) => string.IsNullOrWhiteSpace(s) ? DBNull.Value : s.Trim();
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Customers_FindPossibleDuplicates", c);
                cmd.Parameters.Add("@Phone", SqlDbType.NVarChar, 50).Value = V(query.Phone);
                cmd.Parameters.Add("@Cnic", SqlDbType.NVarChar, 50).Value = V(query.Cnic);
                cmd.Parameters.Add("@Ntn", SqlDbType.NVarChar, 50).Value = V(query.Ntn);
                cmd.Parameters.Add("@FirstName", SqlDbType.NVarChar, 100).Value = V(query.FirstName);
                cmd.Parameters.Add("@LastName", SqlDbType.NVarChar, 100).Value = V(query.LastName);
                cmd.Parameters.Add("@Company", SqlDbType.NVarChar, 250).Value = V(query.Company);
                cmd.Parameters.Add("@ExcludeCustomerId", SqlDbType.Int).Value = (object?)query.ExcludeCustomerId ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadAll(r);
            }
            catch (SqlException ex) when (ex.Number == 2812) // Could not find stored procedure: CUS_04 not run yet
            {
                return null;
            }
        }

        public async Task<IDictionary<string, object?>?> GetActivePricingForSpaceAsync(int spaceId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_SpacePricing_GetActive", c);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            cmd.Parameters.AddWithValue("@BillingPeriodId", DBNull.Value);
            cmd.Parameters.AddWithValue("@TierTypeId", 1);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IDictionary<string, object?>?> GetSpaceConfigPriceAsync(int spaceId)
        {
            // Same row WN_Bookings_Insert charges from (PRC_02): the space's location + space type, else a space type of the
            // same category at that location.
            await using var c = await Open();
            await using var cmd = new SqlCommand(@"
                SELECT TOP 1 pc.PricePerHour, pc.PricePerDay, pc.PricePerMonth, pc.SecurityDeposit
                FROM dbo.WN_SpaceConfig pc WITH (NOLOCK)
                JOIN dbo.WN_Spaces      s   WITH (NOLOCK) ON s.Id   = @SpaceId
                JOIN dbo.WN_SpaceTypes  st  WITH (NOLOCK) ON st.Id  = s.SpaceTypeId
                LEFT JOIN dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id = pc.SpaceTypeId
                WHERE pc.LocationId = s.LocationId AND pc.Status = 1
                  AND (pc.SpaceTypeId = s.SpaceTypeId OR pst.CategoryId = st.CategoryId)
                ORDER BY CASE WHEN pc.SpaceTypeId = s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC", c);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<(IDictionary<string, object?>? Header, IEnumerable<IDictionary<string, object?>> Lines)> GetBookingDetailsAsync(string bookingIdentifier, string? userEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_BookingDetails_GetByBooking", c);
            cmd.Parameters.AddWithValue("@BookingIdentifier", bookingIdentifier);
            cmd.Parameters.AddWithValue("@UserEmail", (object?)userEmail ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();

            IDictionary<string, object?>? header = null;
            if (await r.ReadAsync())
                header = ToDict(r);

            var lines = new List<IDictionary<string, object?>>();
            if (await r.NextResultAsync())
                lines = await ReadAll(r);

            return (header, lines);
        }

        public async Task<(IDictionary<string, object?>? ChallanHeader, IEnumerable<IDictionary<string, object?>> Lines)> GetChallanWithDetailsAsync(int bookingId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Challans_GetFullByBooking", c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            await using var r = await cmd.ExecuteReaderAsync();

            // Result Set 1: Challan + Booking header (take first row)
            IDictionary<string, object?>? header = null;
            if (await r.ReadAsync())
                header = ToDict(r);

            // Result Set 2: BookingLines breakdown
            var lines = new List<IDictionary<string, object?>>();
            if (await r.NextResultAsync())
                lines = await ReadAll(r);

            return (header, lines);
        }

        /// <summary>
        /// GetChallanWithDetailsAsync for several bookings in one round trip: the same procedure
        /// (WN_Challans_GetFullByBooking) once per booking in one batch. Key = booking id.
        /// </summary>
        public async Task<IDictionary<int, (IDictionary<string, object?>? ChallanHeader, IEnumerable<IDictionary<string, object?>> Lines)>> GetChallansWithDetailsAsync(IEnumerable<int> bookingIds)
        {
            var result = new Dictionary<int, (IDictionary<string, object?>? ChallanHeader, IEnumerable<IDictionary<string, object?>> Lines)>();
            var ids = bookingIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0) return result;

            await using var c = await Open();
            foreach (var chunk in ids.Chunk(100))
            {
                await using var cmd = new SqlCommand { Connection = c };
                var sql = new System.Text.StringBuilder();
                for (int i = 0; i < chunk.Length; i++)
                {
                    sql.Append("EXEC dbo.WN_Challans_GetFullByBooking @BookingId = @B").Append(i).Append(";\n");
                    cmd.Parameters.Add("@B" + i, SqlDbType.Int).Value = chunk[i];
                }
                cmd.CommandText = sql.ToString();
                await using var r = await cmd.ExecuteReaderAsync();

                // Two result sets per booking, in order: challan header (first row = latest challan), then the lines.
                for (int i = 0; i < chunk.Length; i++)
                {
                    if (i > 0 && !await r.NextResultAsync()) break;
                    IDictionary<string, object?>? header = null;
                    if (await r.ReadAsync())
                        header = ToDict(r);
                    var lines = new List<IDictionary<string, object?>>();
                    if (await r.NextResultAsync())
                        lines = await ReadAll(r);
                    result[chunk[i]] = (header, lines);
                }
            }
            return result;
        }

        public async Task InsertQuotationDetailsAsync(int quotationId, IEnumerable<QuotationDetailDto> details, int? createdById)
        {
            await using var c = await Open();
            const string sql = @"
INSERT INTO dbo.WN_QuotationDetails (QuotationId, FeeType, Description, Quantity, UnitPrice, Amount, CreatedById)
VALUES (@QuotationId, @FeeType, @Description, @Quantity, @UnitPrice, @Amount, @CreatedById)";

            foreach (var det in details)
            {
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.AddWithValue("@QuotationId", quotationId);
                cmd.Parameters.AddWithValue("@FeeType", (object?)det.FeeType ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Description", (object?)det.Description ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@Quantity", det.Quantity);
                cmd.Parameters.AddWithValue("@UnitPrice", det.UnitPrice);
                cmd.Parameters.AddWithValue("@Amount", det.Amount);
                cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        public async Task GenerateBookingMeetingRoomEntitlementsIfPrivateAsync(int bookingId)
        {
            await using var c = await Open();
            const string sql = @"
DECLARE @UId INT = NULL;
DECLARE @Start DATETIME2 = NULL;
DECLARE @End DATETIME2 = NULL;
DECLARE @IsPrivate BIT = 0;

SELECT 
    @UId = b.UserId,
    @Start = b.StartOn,
    @End = b.EndOn,
    @IsPrivate = CASE 
        WHEN st.CategoryId = 1 
          OR LOWER(ISNULL(st.Name, '')) LIKE '%private%'
          OR LOWER(ISNULL(st.DisplayName, '')) LIKE '%private%'
          OR LOWER(ISNULL(s.CategoryCode, '')) LIKE '%private%'
          OR LOWER(ISNULL(s.Name, '')) LIKE '%private%'
        THEN 1 ELSE 0 END
FROM dbo.WN_Bookings b
JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId
LEFT JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeIdInt OR st.IdGUID = s.SpaceTypeId
WHERE b.Id = @BookingId;

IF @IsPrivate = 1 AND @UId IS NOT NULL AND @UId > 0 AND @Start IS NOT NULL AND @End IS NOT NULL
BEGIN
    EXEC dbo.WN_BookingMeetingRoomEntitlements_Generate 
        @BookingId = @BookingId, 
        @UserId = @UId, 
        @StartOn = @Start, 
        @EndOn = @End;
END";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Free meeting-room hours (dbo.WN_MeetingRooms_*, script MR_01_meeting_rooms) ---
        // SQL errors 2812 (procedure missing) / 208 (a table it uses missing) = MR_01 not run yet.

        private static async Task<T> MeetingRoomsCall<T>(Func<Task<T>> call)
        {
            try { return await call(); }
            catch (SqlException ex) when (ex.Number is 2812 or 208) { throw new MeetingRoomsNotInstalledException(ex); }
        }

        public Task<IDictionary<string, object?>?> GetMeetingRoomEntitlementDbAsync(int userId, DateTime date) =>
            MeetingRoomsCall(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_MeetingRooms_GetEntitlement", c);
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@Date", SqlDbType.Date).Value = date.Date;
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : null;
            });

        public Task<(List<IDictionary<string, object?>> Rooms, List<IDictionary<string, object?>> Busy)> GetMeetingRoomsForFreeHoursDbAsync(int userId, DateTime date) =>
            MeetingRoomsCall(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_MeetingRooms_GetRooms", c);
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@Date", SqlDbType.Date).Value = date.Date;
                await using var r = await cmd.ExecuteReaderAsync();
                var rooms = await ReadAll(r);
                var busy = await r.NextResultAsync() ? await ReadAll(r) : new List<IDictionary<string, object?>>();
                return (rooms, busy);
            });

        public Task<IDictionary<string, object?>> BookFreeMeetingRoomDbAsync(int userId, int spaceId, DateTime startOn, int durationHours, string? notes) =>
            MeetingRoomsCall(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_MeetingRooms_BookFree", c);
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@SpaceId", SqlDbType.Int).Value = spaceId;
                cmd.Parameters.Add("@StartOn", SqlDbType.DateTime2).Value = startOn;
                cmd.Parameters.Add("@DurationHours", SqlDbType.Int).Value = durationHours;
                cmd.Parameters.Add("@Notes", SqlDbType.NVarChar, -1).Value = (object?)notes ?? DBNull.Value;
                cmd.Parameters.Add("@CreatedById", SqlDbType.Int).Value = userId;
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : new Dictionary<string, object?>();
            });

        public Task<IDictionary<string, object?>> CancelFreeMeetingRoomDbAsync(int bookingId, int userId, string? cancelReason) =>
            MeetingRoomsCall(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_MeetingRooms_CancelFree", c);
                cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@CancelReason", SqlDbType.NVarChar, 400).Value = (object?)cancelReason ?? DBNull.Value;
                cmd.Parameters.Add("@UpdatedById", SqlDbType.Int).Value = userId;
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : new Dictionary<string, object?>();
            });

        public Task<List<IDictionary<string, object?>>> GetMyFreeMeetingRoomsDbAsync(int userId) =>
            MeetingRoomsCall(async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_MeetingRooms_GetMyFree", c);
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadAll(r);
            });

        // --- AccessCard ---
        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAccessCardsAsync(int page, int limit, string? search, int? bookingId, int? customerId, int? spaceId, int? status)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page < 1 ? 1 : page);
            cmd.Parameters.AddWithValue("@Limit", limit < 1 ? 20 : limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BookingId", (object?)bookingId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerId", (object?)customerId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        public async Task<IDictionary<string, object?>?> GetAccessCardByIdAsync(string id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_GetById", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IDictionary<string, object?>> CreateAccessCardAsync(int locationId, int customerId, int bookingId, int spaceId, string? cardNumber, DateTime startDate, DateTime endDate, int status, int? createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_Insert", c);
            cmd.Parameters.AddWithValue("@LocationId", locationId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            cmd.Parameters.AddWithValue("@SpaceId", spaceId);
            cmd.Parameters.AddWithValue("@CardNumber", (object?)cardNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@StartDate", startDate);
            cmd.Parameters.AddWithValue("@EndDate", endDate);
            cmd.Parameters.AddWithValue("@Status", status);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)createdById ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : new Dictionary<string, object?>();
        }

        public async Task UpdateAccessCardAsync(string id, int? locationId, int? customerId, int? bookingId, int? spaceId, string? cardNumber, DateTime? startDate, DateTime? endDate, int? status, int? updatedById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_Update", c);
            cmd.Parameters.AddWithValue("@Id", id);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerId", (object?)customerId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BookingId", (object?)bookingId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CardNumber", (object?)cardNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@StartDate", (object?)startDate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@EndDate", (object?)endDate ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UpdatedById", (object?)updatedById ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteAccessCardAsync(string id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_Delete", c);
            cmd.Parameters.AddWithValue("@Id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task GenerateAccessCardsForBookingDbAsync(int bookingId, int? createdById = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AccessCards_PopulateAllBookings", c);
            cmd.Parameters.AddWithValue("@TargetBookingId", bookingId);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- Attendants & Access Control Implementation ---

        public async Task<(int PersonId, Guid PersonGuid)> AddAttendantSpAsync(string name, string email, string phone, string idType, string idNumber, int customerId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AddAttendant", c);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Email", email);
            cmd.Parameters.AddWithValue("@Phone", phone);
            cmd.Parameters.AddWithValue("@IdType", idType);
            cmd.Parameters.AddWithValue("@IdNumber", idNumber);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);

            var pId = new SqlParameter("@PersonId", SqlDbType.Int) { Direction = ParameterDirection.Output };
            var pGuid = new SqlParameter("@PersonGuid", SqlDbType.UniqueIdentifier) { Direction = ParameterDirection.Output };
            cmd.Parameters.Add(pId);
            cmd.Parameters.Add(pGuid);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var personId = Convert.ToInt32(r["PersonId"]);
                var personGuid = (Guid)r["PersonGuid"];
                return (personId, personGuid);
            }

            return ((int)(pId.Value ?? 0), pGuid.Value is Guid g ? g : Guid.Empty);
        }

        public async Task UpdatePersonAsync(int personId, string name, string email, string phone)
        {
            await using var c = await Open();
            const string sql = @"UPDATE dbo.WN_Persons SET Name = @Name, Email = @Email, Phone = @Phone WHERE PersonId = @PersonId;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@PersonId", personId);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@Email", email);
            cmd.Parameters.AddWithValue("@Phone", phone);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetCustomerAttendantsDbAsync(int customerId)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT ca.Id AS CustomerAttendantId, p.PersonId, p.PersonGuid, p.Name, p.Email, p.Phone, p.IdType, p.IdNumber, ca.CustomerId, ca.IsActive, ca.CreatedAt
                FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK)
                JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ca.PersonId
                WHERE ca.CustomerId = @CustomerId AND ca.IsActive = 1
                ORDER BY p.Name ASC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAllRowsAsync(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetBookingAttendantsDbAsync(int bookingDetailId)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT 
                    ba.Id,
                    ba.BookingDetailId,
                    ba.PersonId,
                    p.PersonGuid,
                    ba.CustomerId,
                    p.Name,
                    p.Email,
                    p.Phone,
                    p.IdType,
                    p.IdNumber,
                    ba.AssignedFrom,
                    ba.AssignedTo,
                    ISNULL(acc.IsEnabled, 1) AS IsEnabled,
                    ba.IsOverCapacity,
                    ba.ExcessSeatCount,
                    ba.SurchargeApplied,
                    hpm.MachineID AS MachineId,
                    (SELECT COUNT(1) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) WHERE po.employee_no = hpm.MachineID) AS HikPendingOps
                FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ba.PersonId
                LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
                LEFT JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
                WHERE ba.BookingDetailId = @BookingDetailId AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
                ORDER BY p.Name ASC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAllRowsAsync(r);
        }

        /// <summary>
        /// Current booking assignments of attendants matching ANY of the given values (read-only; mobile access
        /// matching). Empty values are ignored; the caller scores how many fields actually match.
        /// </summary>
        public async Task<IEnumerable<IDictionary<string, object?>>> GetActiveAttendantAssignmentCandidatesDbAsync(string email, string idNumber, string phoneKey, string name)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT
                    p.PersonId, p.PersonGuid, p.Name, p.Email, p.Phone, p.IdType, p.IdNumber,
                    ba.BookingDetailId,
                    ISNULL(bd.SpaceName, '') AS SpaceName,
                    ISNULL(acc.IsEnabled, 1) AS IsEnabled
                FROM dbo.WN_Persons p WITH (NOLOCK)
                JOIN dbo.WN_BookingAttendants ba WITH (NOLOCK) ON ba.PersonId = p.PersonId
                LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
                LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
                WHERE (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
                  AND (
                        (@Email <> '' AND LOWER(LTRIM(RTRIM(p.Email))) = @Email)
                     OR (@IdNumber <> '' AND UPPER(REPLACE(REPLACE(p.IdNumber, '-', ''), ' ', '')) = @IdNumber)
                     OR (@Phone <> '' AND REPLACE(REPLACE(REPLACE(p.Phone, '-', ''), ' ', ''), '+', '') LIKE '%' + @Phone)
                     OR (@Name <> '' AND LOWER(LTRIM(RTRIM(p.Name))) = @Name)
                  );";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Email", (email ?? "").Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("@IdNumber", idNumber ?? "");
            cmd.Parameters.AddWithValue("@Phone", phoneKey ?? "");
            cmd.Parameters.AddWithValue("@Name", name ?? "");
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAllRowsAsync(r);
        }

        /// <summary>WN_Quotations.SendWhtInvoice (false if the column doesn't exist yet: error 207).</summary>
        public async Task<bool> GetQuotationSendWhtInvoiceAsync(int quotationId)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = new SqlCommand("SELECT SendWhtInvoice FROM dbo.WN_Quotations WITH (NOLOCK) WHERE Id = @Id", c);
                cmd.Parameters.AddWithValue("@Id", quotationId);
                var v = await cmd.ExecuteScalarAsync();
                return v is not null && v is not DBNull && Convert.ToBoolean(v);
            }
            catch (SqlException ex) when (ex.Number == 207) { return false; }
        }

        public async Task<(bool SendWht, decimal? WhTaxId)> GetBookingWhtAsync(int bookingId)
        {
            await using var c = await Open();
            var col = await WhtIdColumnAsync(c, "dbo.WN_Bookings", "WHTRate");
            await using var cmd = new SqlCommand($"SELECT ISNULL(SendWhtInvoice, 0) AS SendWhtInvoice, {col} AS WhTaxId FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @Id", c);
            cmd.Parameters.AddWithValue("@Id", bookingId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, null);
            bool send = Convert.ToBoolean(r["SendWhtInvoice"]);
            decimal? id = r["WhTaxId"] is DBNull ? null : Convert.ToDecimal(r["WhTaxId"]);
            return send && id is > 0 ? (true, id) : (false, null);
        }

        public async Task SetBookingWhtAsync(int bookingId, decimal? whTaxId)
        {
            await using var c = await Open();
            var col = await WhtIdColumnAsync(c, "dbo.WN_Bookings", "WHTRate");
            // Standard: flag off and no Id (the column may be NOT NULL on older schemas: then it is left as is).
            var sql = whTaxId is > 0
                ? $"UPDATE dbo.WN_Bookings SET SendWhtInvoice = 1, {col} = @W WHERE Id = @Id"
                : $"UPDATE dbo.WN_Bookings SET SendWhtInvoice = 0, {col} = CASE WHEN COLUMNPROPERTY(OBJECT_ID(N'dbo.WN_Bookings'), '{col}', 'AllowsNull') = 1 THEN NULL ELSE {col} END WHERE Id = @Id";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Id", bookingId);
            if (whTaxId is > 0) cmd.Parameters.AddWithValue("@W", whTaxId.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // ---- Roles (dbo.WN_Roles_GetList, script SM_01). SQL error 2812 = procedure not created yet. ----

        public async Task<List<IDictionary<string, object?>>?> GetRolesAsync()
        {
            try
            {
                await using var c = await Open();
                await using var ensureCmd = new SqlCommand(@"
                    IF OBJECT_ID(N'dbo.WN_Roles', N'U') IS NOT NULL
                    BEGIN
                        IF NOT EXISTS (SELECT 1 FROM dbo.WN_Roles WHERE Id = 20 OR RoleName = N'network_engineer')
                            INSERT INTO dbo.WN_Roles (Id, RoleName, DisplayName, IsActive, CreatedAt)
                            VALUES (20, N'network_engineer', N'Network Engineer', 1, SYSUTCDATETIME());
                        ELSE
                            UPDATE dbo.WN_Roles SET IsActive = 1 WHERE (Id = 20 OR RoleName = N'network_engineer') AND IsActive = 0;
                    END", c);
                try { await ensureCmd.ExecuteNonQueryAsync(); } catch { }
                await using var cmd = SP("dbo.WN_Roles_GetList", c);
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadAll(r);
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; }
        }

        // ---- Extra locations per user (WN_UserLocations). SQL error 208 = table not created yet. ----

        /// <summary>Locations assigned in WN_UserLocations (empty if none or the table doesn't exist yet).</summary>
        public async Task<List<int>> GetUserLocationIdsAsync(int userId)
        {
            var ids = new List<int>();
            try
            {
                await using var c = await Open();
                await using var cmd = new SqlCommand("SELECT LocationId FROM dbo.WN_UserLocations WITH (NOLOCK) WHERE UserId = @UserId", c);
                cmd.Parameters.AddWithValue("@UserId", userId);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return ids;
        }

        /// <summary>Assigned locations (id, name) for several users at once, for the Users list.</summary>
        public async Task<Dictionary<int, List<(int Id, string Name)>>> GetUserLocationsMapAsync(IEnumerable<int> userIds)
        {
            var map = new Dictionary<int, List<(int Id, string Name)>>();
            var idList = userIds.Distinct().ToList();
            if (idList.Count == 0) return map;
            try
            {
                await using var c = await Open();
                var names = string.Join(",", idList.Select((_, i) => "@U" + i));
                await using var cmd = new SqlCommand($@"
                    SELECT ul.UserId, ul.LocationId, ISNULL(l.Name, '') AS Name
                    FROM dbo.WN_UserLocations ul WITH (NOLOCK)
                    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ul.LocationId
                    WHERE ul.UserId IN ({names})", c);
                for (int i = 0; i < idList.Count; i++) cmd.Parameters.AddWithValue("@U" + i, idList[i]);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var uid = r.GetInt32(0);
                    if (!map.TryGetValue(uid, out var list)) map[uid] = list = new List<(int, string)>();
                    list.Add((r.GetInt32(1), r.GetString(2)));
                }
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return map;
        }

        /// <summary>
        /// Replaces the user's assigned locations. Returns false if WN_UserLocations doesn't exist yet
        /// (only WN_Users.LocationId is then saved).
        /// </summary>
        public async Task<bool> SetUserLocationsAsync(int userId, IReadOnlyCollection<int> locationIds, int? actorId)
        {
            try
            {
                await using var c = await Open();
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
                await using (var userLock = new SqlCommand(
                    "SELECT Id FROM dbo.WN_Users WITH (UPDLOCK, HOLDLOCK) WHERE Id = @UserId;", c, tx))
                {
                    userLock.Parameters.AddWithValue("@UserId", userId);
                    await userLock.ExecuteScalarAsync();
                }
                await using (var del = new SqlCommand("DELETE FROM dbo.WN_UserLocations WHERE UserId = @UserId", c, tx))
                {
                    del.Parameters.AddWithValue("@UserId", userId);
                    await del.ExecuteNonQueryAsync();
                }
                foreach (var locId in locationIds.Distinct())
                {
                    await using var ins = new SqlCommand(
                        "INSERT INTO dbo.WN_UserLocations (UserId, LocationId, CreatedById) VALUES (@UserId, @LocationId, @CreatedById)", c, tx);
                    ins.Parameters.AddWithValue("@UserId", userId);
                    ins.Parameters.AddWithValue("@LocationId", locId);
                    ins.Parameters.AddWithValue("@CreatedById", (object?)actorId ?? DBNull.Value);
                    await ins.ExecuteNonQueryAsync();
                }
                await using (var clearOwn = new SqlCommand(
                    "UPDATE dbo.WN_Users SET ManagerId = NULL WHERE Id = @UserId AND RoleId <> 16;", c, tx))
                {
                    clearOwn.Parameters.AddWithValue("@UserId", userId);
                    await clearOwn.ExecuteNonQueryAsync();
                }
                await using (var clearStaleAssignment = new SqlCommand(@"
                    UPDATE executive
                    SET ManagerId = NULL
                    FROM dbo.WN_Users executive
                    WHERE executive.Id = @UserId
                      AND executive.ManagerId IS NOT NULL
                      AND NOT EXISTS (
                        SELECT 1
                        FROM dbo.WN_Users manager
                        WHERE manager.Id = executive.ManagerId AND manager.IsActive = 1 AND manager.RoleId = 18
                          AND (
                            (manager.LocationId IS NOT NULL AND manager.LocationId = executive.LocationId)
                            OR (manager.LocationId IS NOT NULL AND EXISTS (
                                SELECT 1 FROM dbo.WN_UserLocations executiveLocation
                                WHERE executiveLocation.UserId = executive.Id AND executiveLocation.LocationId = manager.LocationId))
                            OR (executive.LocationId IS NOT NULL AND EXISTS (
                                SELECT 1 FROM dbo.WN_UserLocations managerLocation
                                WHERE managerLocation.UserId = manager.Id AND managerLocation.LocationId = executive.LocationId))
                            OR EXISTS (
                                SELECT 1
                                FROM dbo.WN_UserLocations executiveLocation
                                JOIN dbo.WN_UserLocations managerLocation ON managerLocation.LocationId = executiveLocation.LocationId
                                WHERE executiveLocation.UserId = executive.Id AND managerLocation.UserId = manager.Id)
                          )
                      );", c, tx))
                {
                    clearStaleAssignment.Parameters.AddWithValue("@UserId", userId);
                    await clearStaleAssignment.ExecuteNonQueryAsync();
                }
                await using (var cleanup = new SqlCommand(@"
                    UPDATE report
                    SET ManagerId = NULL
                    FROM dbo.WN_Users report
                    WHERE report.ManagerId = @UserId
                      AND (
                        NOT EXISTS (SELECT 1 FROM dbo.WN_Users manager
                                    WHERE manager.Id = @UserId AND manager.IsActive = 1 AND manager.RoleId = 18)
                        OR NOT EXISTS (
                            SELECT 1
                            FROM dbo.WN_Users manager
                            WHERE manager.Id = @UserId
                              AND (
                                (manager.LocationId IS NOT NULL AND manager.LocationId = report.LocationId)
                                OR (manager.LocationId IS NOT NULL AND EXISTS (
                                    SELECT 1 FROM dbo.WN_UserLocations reportLocation
                                    WHERE reportLocation.UserId = report.Id AND reportLocation.LocationId = manager.LocationId))
                                OR (report.LocationId IS NOT NULL AND EXISTS (
                                    SELECT 1 FROM dbo.WN_UserLocations managerLocation
                                    WHERE managerLocation.UserId = @UserId AND managerLocation.LocationId = report.LocationId))
                                OR EXISTS (
                                    SELECT 1
                                    FROM dbo.WN_UserLocations reportLocation
                                    JOIN dbo.WN_UserLocations managerLocation ON managerLocation.LocationId = reportLocation.LocationId
                                    WHERE reportLocation.UserId = report.Id AND managerLocation.UserId = @UserId)
                              )
                        )
                      );", c, tx))
                {
                    cleanup.Parameters.AddWithValue("@UserId", userId);
                    await cleanup.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return false;
            }
        }

        public async Task<int?> GetSpaceLocationIdAsync(int spaceId)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("SELECT LocationId FROM dbo.WN_Spaces WITH (NOLOCK) WHERE Id = @Id", c);
            cmd.Parameters.AddWithValue("@Id", spaceId);
            var v = await cmd.ExecuteScalarAsync();
            return v is null || v is DBNull ? null : Convert.ToInt32(v);
        }

        public async Task<IDictionary<string, object?>> AssignAttendantToBookingSpAsync(int bookingDetailId, int personId, int customerId, DateTime assignedFrom, bool allowOverCapacity = true)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_AssignAttendantToBooking", c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            cmd.Parameters.AddWithValue("@PersonId", personId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@AssignedFrom", assignedFrom.Date);
            // Refuse a full room inside the procedure (under its per-room lock). Only sent when refusing, so an
            // admin assignment still works before Database/Booking/BK_02_booking_concurrency.txt has been run.
            if (!allowOverCapacity) cmd.Parameters.AddWithValue("@AllowOverCapacity", false);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return RowToDictionary(r);
            }
            return new Dictionary<string, object?>();
        }

        public async Task SoftRemoveAttendantFromBookingDbAsync(int bookingDetailId, int personId)
        {
            await using var c = await Open();
            const string sql = @"
                -- ATT_03: remember the removal day on the assignments being ended now, so attendance still counts that
                -- day (the seat is free from today: the last day on the room becomes yesterday, below).
                IF COL_LENGTH('dbo.WN_BookingAttendants', 'RemovedOn') IS NOT NULL
                    EXEC sys.sp_executesql N'UPDATE dbo.WN_BookingAttendants
                        SET RemovedOn = CAST(SYSDATETIMEOFFSET() AT TIME ZONE ''Pakistan Standard Time'' AS DATE)
                        WHERE BookingDetailId = @B AND PersonId = @P
                          AND (AssignedTo IS NULL OR AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE ''Pakistan Standard Time'' AS DATE));',
                        N'@B INT, @P INT', @B = @BookingDetailId, @P = @PersonId;

                UPDATE dbo.WN_BookingAttendants 
                SET AssignedTo = DATEADD(day, -1, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE)) 
                WHERE BookingDetailId = @BookingDetailId AND PersonId = @PersonId AND (AssignedTo IS NULL OR AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE));

                UPDATE dbo.WN_AccessStatus 
                SET IsEnabled = 0, RevokedAt = SYSUTCDATETIME() 
                WHERE BookingDetailId = @BookingDetailId AND PersonId = @PersonId;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            cmd.Parameters.AddWithValue("@PersonId", personId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<int> ToggleAccessStatusSpAsync(int bookingDetailId, int customerId, int? personId, bool isEnabled)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_ToggleAccessStatus", c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@PersonId", (object?)personId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IsEnabled", isEnabled);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return Convert.ToInt32(r["RowsUpdated"]);
            }
            return 0;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAccessStatusExportDbAsync()
        {
            await using var c = await Open();
            const string sql = @"SELECT PersonGuid, Name, Phone, Email, IsEnabled, BookingDetailId, CustomerId FROM dbo.WN_vw_AccessStatusExport;";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAllRowsAsync(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetCustomerActiveSpacesDbAsync(int customerId)
        {
            await using var c = await Open();
            const string sqlTemplate = @"
                SELECT 
                    bd.Id AS BookingDetailId,
                    bd.BookingGuid,
                    ISNULL(bd.SpaceName, N'Dedicated Space') AS SpaceName,
                    ISNULL(bd.SpaceCode, N'') AS SpaceCode,
                    ISNULL(bd.SpaceCategory, N'Private Office') AS SpaceCategory,
                    bd.StartDateTime,
                    bd.EndDateTime,
                    ISNULL(s.Capacity, 1) AS Capacity,
                    (SELECT COUNT(1) FROM dbo.WN_BookingAttendants ba WHERE ba.BookingDetailId = bd.Id AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))) AS ActiveAttendantsCount
                FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
                JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                CROSS JOIN (SELECT Code, Email FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @CustomerId) cust
                -- The detail's own space (two spaces can share a name, e.g. Office 312 at I-8 and at F-7): one row, its capacity. A room of a multi-room booking uses its own detail's space.
                OUTER APPLY (SELECT TOP 1 sp.Capacity, sp.Price FROM dbo.WN_Spaces sp WITH (NOLOCK)
                              WHERE sp.Id = {room} OR ({room} IS NULL AND sp.Code = bd.SpaceCode)
                              ORDER BY CASE WHEN sp.Id = {room} THEN 0 ELSE 1 END, sp.Id) s
                WHERE (bd.CustomerCode = cust.Code OR (cust.Email IS NOT NULL AND bd.CustomerEmail = cust.Email))
                  AND bd.IsDeleted = 0
                  -- current bookings only (same rule as the door-access overview / suspensions):
                  AND ISNULL(b.IsDeleted, 0) = 0
                  AND b.BookingStatusId NOT IN (3, 4, 6, 86) -- rejected / old cancelled / no show / cancelled
                  AND bd.EndDateTime >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) -- not ended
                ORDER BY bd.Id DESC;";
            var room = await BookingRoomsRepository.HasRoomColumnsAsync(c) ? "COALESCE(bd.SpaceId, b.SpaceId)" : "b.SpaceId";
            var sql = sqlTemplate.Replace("{room}", room);
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAllRowsAsync(r);
        }

        public async Task<IDictionary<string, object?>?> GetBookingDetailSummaryDbAsync(int bookingDetailId)
        {
            await using var c = await Open();
            const string sqlTemplate = @"
                SELECT 
                    bd.Id AS BookingDetailId,
                    bd.BookingGuid,
                    bd.SpaceName,
                    bd.SpaceCode,
                    bd.SpaceCategory,
                    bd.RentAmount,
                    bd.Amount,
                    s.Price AS SpacePrice,
                    ISNULL(s.Capacity, 1) AS Capacity,
                    (SELECT COUNT(1) FROM dbo.WN_BookingAttendants ba WHERE ba.BookingDetailId = bd.Id AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))) AS CurrentActiveAttendants
                FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
                LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                -- The detail's own space (two spaces can share a name, e.g. Office 312 at I-8 and at F-7): one row, its capacity. A room of a multi-room booking uses its own detail's space.
                OUTER APPLY (SELECT TOP 1 sp.Capacity, sp.Price FROM dbo.WN_Spaces sp WITH (NOLOCK)
                              WHERE sp.Id = {room} OR ({room} IS NULL AND sp.Code = bd.SpaceCode)
                              ORDER BY CASE WHEN sp.Id = {room} THEN 0 ELSE 1 END, sp.Id) s
                WHERE bd.Id = @BookingDetailId;";
            var room = await BookingRoomsRepository.HasRoomColumnsAsync(c) ? "COALESCE(bd.SpaceId, b.SpaceId)" : "b.SpaceId";
            var sql = sqlTemplate.Replace("{room}", room);
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return RowToDictionary(r);
            }
            return null;
        }

        public async Task<IDictionary<string, object?>> CreateSurchargeInvoiceSpAsync(int bookingDetailId, int personId, int customerId, decimal surchargeAmount, int excessSeatCount)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_CreateSurchargeInvoice", c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            cmd.Parameters.AddWithValue("@PersonId", personId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@SurchargeAmount", surchargeAmount);
            cmd.Parameters.AddWithValue("@ExcessSeatCount", excessSeatCount);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return RowToDictionary(r);
            }
            return new Dictionary<string, object?>();
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerQuotationsAsync(
            int customerId,
            int page,
            int limit,
            string? status)
        {
            await using var c = await Open();
            if (page < 1) page = 1;
            if (limit < 1) limit = 10;
            int offset = (page - 1) * limit;

            string whereClause = "WHERE q.CustomerId = @CustomerId AND (@Status IS NULL OR @Status = '' OR @Status = 'all' OR q.Status = @Status) ";

            string countSql = $"SELECT COUNT(1) FROM dbo.WN_Quotations q {whereClause}";
            await using var countCmd = new SqlCommand(countSql, c);
            countCmd.Parameters.AddWithValue("@CustomerId", customerId);
            countCmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
            int total = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

            string sql = $@"
                SELECT q.*, CONCAT(cu.FirstName, ' ', ISNULL(cu.LastName, '')) AS CustomerName, cu.Email AS CustomerEmail, cu.Company AS CustomerCompany, 
                       s.Name AS SpaceName, s.Code AS SpaceCode, l.Name AS LocationName, st.Name AS SpaceTypeName
                FROM dbo.WN_Quotations q 
                LEFT JOIN dbo.WN_Customers cu ON cu.Id = q.CustomerId 
                LEFT JOIN dbo.WN_Spaces s ON s.Id = q.SpaceId 
                LEFT JOIN dbo.WN_Locations l ON l.Id = s.LocationId 
                LEFT JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId 
                {whereClause}
                ORDER BY q.CreatedDate DESC 
                OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Offset", offset);
            cmd.Parameters.AddWithValue("@Limit", limit);

            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            return (rows, total);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerInvoicesDbAsync(
            int customerId,
            int userId,
            int page,
            int limit,
            int? statusId,
            int? bookingId = null)
        {
            await using var c = await Open();
            if (page < 1) page = 1;
            if (limit < 1) limit = 10;
            int offset = (page - 1) * limit;

            // Combined invoice (CMB_02): the one-booking filter also finds a combined invoice that includes the booking. The list itself
            // stays on dbo.WN_Invoices (by customer), so a combined invoice is listed once.
            string bookingFilter = await InvoiceCoverageSql.HasViewAsync(c)
                ? "(@BookingId IS NULL OR i.BookingId = @BookingId OR EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings ib WITH (NOLOCK) WHERE ib.InvoiceId = i.Id AND ib.BookingId = @BookingId))"
                : "(@BookingId IS NULL OR i.BookingId = @BookingId)";

            string whereClause = $@"
                WHERE (
                    (@CustomerId > 0 AND (
                        -- Never compare i.UserId with @CustomerId: user and customer ids are different sequences,
                        -- so customer #50 would get user #50's invoices (another person's).
                        i.UserId IN (SELECT UserId FROM dbo.WN_Customers WHERE Id = @CustomerId AND UserId IS NOT NULL)
                        -- WN_Bookings has no CustomerId: a booking belongs to the customer by CustomerCode or UserId.
                        OR i.BookingId IN (
                            SELECT bk.Id FROM dbo.WN_Bookings bk WITH (NOLOCK)
                            JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = @CustomerId
                            WHERE bk.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND bk.UserId = cu.UserId)
                        )
                        OR i.UserId IN (
                            SELECT u.Id FROM dbo.WN_Users u WITH (NOLOCK)
                            INNER JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Email = u.Email
                            WHERE c.Id = @CustomerId
                              AND LTRIM(RTRIM(ISNULL(c.Email, ''))) <> ''  -- a blank email must not match other blank-email accounts
                        )
                    ))
                    OR (@UserId > 0 AND i.UserId = @UserId)
                )
                AND (@StatusId IS NULL OR @StatusId <= 0 OR i.StatusId = @StatusId)
                AND {bookingFilter}   -- one booking of the customer (customer page filter)
                AND ISNULL(i.StatusId, 0) <> 40
                AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus <> 'PendingApproval')";

            string countSql = $"SELECT COUNT(1) FROM dbo.WN_Invoices i WITH (NOLOCK) {whereClause}";
            await using var countCmd = new SqlCommand(countSql, c);
            countCmd.Parameters.AddWithValue("@CustomerId", customerId);
            countCmd.Parameters.AddWithValue("@UserId", userId);
            countCmd.Parameters.AddWithValue("@StatusId", (object?)statusId ?? DBNull.Value);
            countCmd.Parameters.AddWithValue("@BookingId", bookingId is > 0 ? bookingId.Value : DBNull.Value);
            int total = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

            string sql = $@"
                SELECT 
                    i.Id,
                    i.PublicId,
                    i.InvoiceNumber,
                    i.UserId,
                    i.BookingId,
                    i.IssuedOn,
                    i.DueOn,
                    COALESCE(i.BillingPeriodStart, b.StartOn) AS BillingPeriodStart,
                    COALESCE(i.BillingPeriodEnd, b.EndOn) AS BillingPeriodEnd,
                    ISNULL(i.SubTotal, 0) AS SubTotal,
                    ISNULL(i.DiscountTotal, 0) AS DiscountTotal,
                    ISNULL(i.TaxTotal, 0) AS TaxTotal,
                    ISNULL(i.GrandTotal, 0) AS GrandTotal,
                    ISNULL(i.PaidTotal, 0) AS PaidTotal,
                    ISNULL(i.GrandTotal - ISNULL(i.WHTAmount, 0) - i.PaidTotal, 0) AS BalanceDue,
                    i.CurrencyCode,
                    i.StatusId,
                    i.InvoiceTypeId,
                    i.Notes,
                    i.CreatedOn,
                    CASE
                        WHEN bs.BaseStatus IN ('Paid', 'Cancelled') THEN bs.BaseStatus
                        WHEN ISNULL(i.GrandTotal - ISNULL(i.WHTAmount, 0) - i.PaidTotal, 0) <= 0 THEN 'Paid'
                        WHEN bs.BaseStatus IN ('Unpaid', 'Partial') AND i.DueOn IS NOT NULL AND CAST(i.DueOn AS DATE) < CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) THEN 'Overdue'
                        WHEN ISNULL(i.PaidTotal, 0) > 0 THEN 'Partial'
                        ELSE bs.BaseStatus
                    END AS StatusLabel
                FROM dbo.WN_Invoices i WITH (NOLOCK)
                LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
                CROSS APPLY (
                    SELECT COALESCE(
                        -- legacy values on older rows
                        CASE i.StatusId WHEN 1 THEN 'Unpaid' WHEN 2 THEN 'Paid' WHEN 3 THEN 'Partial' WHEN 4 THEN 'Overdue' WHEN 5 THEN 'Cancelled' END,
                        -- OrderStatus IDs (looked up, not hard-coded)
                        (SELECT CASE LTRIM(RTRIM(os.Description)) WHEN 'Un Paid' THEN 'Unpaid' WHEN 'Challan Expire' THEN 'Overdue' ELSE LTRIM(RTRIM(os.Description)) END
                           FROM dbo.OrderStatus os WITH (NOLOCK) WHERE os.Id = i.StatusId),
                        'Unknown') AS BaseStatus
                ) bs
                {whereClause}
                ORDER BY i.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@StatusId", (object?)statusId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@BookingId", bookingId is > 0 ? bookingId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@Offset", offset);
            cmd.Parameters.AddWithValue("@Limit", limit);

            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            return (rows, total);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetCustomerAttendantsPaginatedDbAsync(
            int customerId,
            int page,
            int limit)
        {
            await using var c = await Open();
            if (page < 1) page = 1;
            if (limit < 1) limit = 10;
            int offset = (page - 1) * limit;

            string countSql = "SELECT COUNT(1) FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK) WHERE ca.CustomerId = @CustomerId AND ca.IsActive = 1";
            await using var countCmd = new SqlCommand(countSql, c);
            countCmd.Parameters.AddWithValue("@CustomerId", customerId);
            int total = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

            string sql = @"
                SELECT ca.Id AS CustomerAttendantId, p.PersonId, p.PersonGuid, p.Name, p.Email, p.Phone, p.IdType, p.IdNumber, ca.CustomerId, ca.IsActive, ca.CreatedAt,
                       b.Id AS BookingId, s.Name AS SpaceName
                FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK)
                JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ca.PersonId
                LEFT JOIN dbo.WN_BookingAttendants ba WITH (NOLOCK) ON ba.PersonId = p.PersonId AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
                LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
                LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                WHERE ca.CustomerId = @CustomerId AND ca.IsActive = 1
                ORDER BY ca.Id DESC
                OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@Offset", offset);
            cmd.Parameters.AddWithValue("@Limit", limit);

            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            return (rows, total);
        }

        public async Task<bool> CheckBookingOwnershipAsync(int bookingId, int customerId, int userId)
        {
            await using var c = await Open();
            string sql = @"
                SELECT TOP 1 1 
                FROM dbo.WN_Bookings b WITH (NOLOCK)
                LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.BookingGuid = b.IdGUID
                WHERE (b.Id = @BookingId OR bd.Id = @BookingId)
                  AND (b.CustomerId = @CustomerId 
                    OR b.UserGuid IN (SELECT IdGUID FROM dbo.WN_Users WHERE Id = @UserId)
                    OR b.CustomerId IN (SELECT Id FROM dbo.WN_Customers WHERE UserId = @UserId))";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@UserId", userId);
            var res = await cmd.ExecuteScalarAsync();
            return res != null && res != DBNull.Value;
        }

        public async Task<CustomerSTInvoiceDto?> GetCustomerSTInvoiceByPublicIdAsync(Guid publicId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_GetCustomerSTInvoiceByPublicId", c);
            cmd.Parameters.AddWithValue("@PublicId", publicId);

            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;

            var dto = new CustomerSTInvoiceDto
            {
                STInvoiceId = r.GetInt32(r.GetOrdinal("STInvoiceId")),
                STPublicId = r.GetGuid(r.GetOrdinal("STPublicId")),
                CustomerInvoiceId = r.GetInt32(r.GetOrdinal("CustomerInvoiceId")),
                STInvoiceNumber = r.GetString(r.GetOrdinal("STInvoiceNumber")),
                ParentInvoiceNumber = r.GetString(r.GetOrdinal("ParentInvoiceNumber")),
                IssuedOn = r.GetDateTime(r.GetOrdinal("IssuedOn")),
                DueOn = r.GetDateTime(r.GetOrdinal("DueOn")),
                CurrencyCode = r.IsDBNull(r.GetOrdinal("CurrencyCode")) ? "PKR" : r.GetString(r.GetOrdinal("CurrencyCode")),

                TariffHeading = r.GetString(r.GetOrdinal("TariffHeading")),
                TariffLabel = r.GetString(r.GetOrdinal("TariffLabel")),

                RoomRentDescription = r.GetString(r.GetOrdinal("RoomRentDescription")),
                RoomRentAmount = r.GetDecimal(r.GetOrdinal("RoomRentAmount")),
                RoomRentTaxRate = r.GetDecimal(r.GetOrdinal("RoomRentTaxRate")),
                RoomRentTaxAmount = r.GetDecimal(r.GetOrdinal("RoomRentTaxAmount")),

                ServiceChargeDescription = r.GetString(r.GetOrdinal("ServiceChargeDescription")),
                ServiceChargeAmount = r.GetDecimal(r.GetOrdinal("ServiceChargeAmount")),
                ServiceChargeTaxRate = r.GetDecimal(r.GetOrdinal("ServiceChargeTaxRate")),
                ServiceChargeTaxAmount = r.GetDecimal(r.GetOrdinal("ServiceChargeTaxAmount")),

                SecurityDepositDescription = r.IsDBNull(r.GetOrdinal("SecurityDepositDescription")) ? null : r.GetString(r.GetOrdinal("SecurityDepositDescription")),
                SecurityDepositAmount = r.IsDBNull(r.GetOrdinal("SecurityDepositAmount")) ? null : r.GetDecimal(r.GetOrdinal("SecurityDepositAmount")),
                SecurityDepositTaxRate = r.GetDecimal(r.GetOrdinal("SecurityDepositTaxRate")),
                SecurityDepositTaxAmount = r.GetDecimal(r.GetOrdinal("SecurityDepositTaxAmount")),

                SubTotal = r.GetDecimal(r.GetOrdinal("SubTotal")),
                TaxTotal = r.GetDecimal(r.GetOrdinal("TaxTotal")),
                GrandTotal = r.GetDecimal(r.GetOrdinal("GrandTotal")),
                CreatedOn = r.GetDateTime(r.GetOrdinal("CreatedOn")),

                CustomerName = r.IsDBNull(r.GetOrdinal("CustomerName")) ? "Valued Customer" : r.GetString(r.GetOrdinal("CustomerName")),
                CustomerAddress = r.IsDBNull(r.GetOrdinal("CustomerAddress")) ? "" : r.GetString(r.GetOrdinal("CustomerAddress")),
                CustomerCode = r.IsDBNull(r.GetOrdinal("CustomerCode")) ? "" : r.GetString(r.GetOrdinal("CustomerCode")),
                SntnNtnNic = r.IsDBNull(r.GetOrdinal("SntnNtnNic")) ? "" : r.GetString(r.GetOrdinal("SntnNtnNic")),

                CenterName = HasColumn(r, "CenterName") && !r.IsDBNull(r.GetOrdinal("CenterName")) ? r.GetString(r.GetOrdinal("CenterName")) : null,
                LocationId = HasColumn(r, "LocationId") && !r.IsDBNull(r.GetOrdinal("LocationId")) ? Convert.ToInt32(r.GetValue(r.GetOrdinal("LocationId"))) : (int?)null,
                OneBillNumber = HasColumn(r, "OneBillNumber") && !r.IsDBNull(r.GetOrdinal("OneBillNumber")) ? r.GetString(r.GetOrdinal("OneBillNumber")) : null,
                VendorLegalName = r.IsDBNull(r.GetOrdinal("VendorLegalName")) ? "WorkNest Coworking Spaces (Pvt) Ltd" : r.GetString(r.GetOrdinal("VendorLegalName")),
                VendorAddress = r.IsDBNull(r.GetOrdinal("VendorAddress")) ? "3rd Floor EOBI Building-II, I-8 Markaz, Islamabad" : r.GetString(r.GetOrdinal("VendorAddress")),
                VendorPhone = r.IsDBNull(r.GetOrdinal("VendorPhone")) ? "+92 328 0256000 / +92 320 1809696" : r.GetString(r.GetOrdinal("VendorPhone")),
                VendorNtn = r.IsDBNull(r.GetOrdinal("VendorNtn")) ? "7492018-3" : r.GetString(r.GetOrdinal("VendorNtn")),
            };

            // Single line item: Service Charges, Tax on it, and Total
            decimal serviceChargeTaxRate = dto.ServiceChargeTaxRate > 0 ? dto.ServiceChargeTaxRate : (dto.TaxTotal > 0 ? 16m : 0m);
            decimal serviceChargeTaxAmount = dto.ServiceChargeTaxAmount > 0 ? dto.ServiceChargeTaxAmount : dto.TaxTotal;
            decimal serviceChargeExclusive = dto.ServiceChargeAmount > 0
                ? dto.ServiceChargeAmount
                : (serviceChargeTaxAmount > 0 && serviceChargeTaxRate > 0
                    ? Math.Round(serviceChargeTaxAmount / (serviceChargeTaxRate / 100m), 2)
                    : dto.SubTotal);

            dto.LineItems.Add(new CustomerSTInvoiceLineDto
            {
                Description = !string.IsNullOrWhiteSpace(dto.ServiceChargeDescription) ? dto.ServiceChargeDescription : "Service Charges",
                ExclusiveAmount = serviceChargeExclusive,
                TaxPercentage = serviceChargeTaxRate,
                TaxAmount = serviceChargeTaxAmount
            });

            // Set ST Invoice totals strictly to the Service Charges entry
            dto.SubTotal = serviceChargeExclusive;
            dto.TaxTotal = serviceChargeTaxAmount;
            dto.GrandTotal = serviceChargeExclusive + serviceChargeTaxAmount;

            return dto;
        }

        public async Task<Guid?> GetSTInvoicePublicIdByInvoiceIdAsync(int invoiceId)
        {
            await using var c = await Open();
            string sql = "SELECT TOP 1 PublicId FROM dbo.WN_CustomerSTInvoice WITH (NOLOCK) WHERE CustomerInvoiceId = @InvoiceId ORDER BY Id DESC";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@InvoiceId", invoiceId);
            var res = await cmd.ExecuteScalarAsync();
            if (res != null && res != DBNull.Value && res is Guid g)
            {
                return g;
            }
            if (res != null && res != DBNull.Value && Guid.TryParse(res.ToString(), out var parsedGuid))
            {
                return parsedGuid;
            }
            return null;
        }

        private static bool HasColumn(System.Data.Common.DbDataReader r, string columnName)
        {
            for (int i = 0; i < r.FieldCount; i++)
            {
                if (r.GetName(i).Equals(columnName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public async Task<int> InsertAgreementDbAsync(int quotationId, int customerId, string entityType, int refundDays, decimal feeAmount, decimal securityDeposit, string? opHours, string? custName, string? custCnic, string? custPhone, string? custAddress, string? compName, string? ntn, string? secp, int? userId, int? templateVersionId = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_Insert", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@EntityType", entityType);
            cmd.Parameters.AddWithValue("@RefundDays", refundDays > 0 ? refundDays : 30);
            cmd.Parameters.AddWithValue("@FeeAmount", feeAmount);
            cmd.Parameters.AddWithValue("@SecurityDeposit", securityDeposit);
            cmd.Parameters.AddWithValue("@OperatingHours", (object?)opHours ?? "24/7");
            cmd.Parameters.AddWithValue("@CustomerName", (object?)custName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerCnic", (object?)custCnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerPhone", (object?)custPhone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerAddress", (object?)custAddress ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CompanyName", (object?)compName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Ntn", (object?)ntn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecpRegistrationNo", (object?)secp ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedById", (object?)userId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@TemplateVersionId", (object?)templateVersionId ?? DBNull.Value);

            var res = await cmd.ExecuteScalarAsync();
            return Convert.ToInt32(res);
        }

        public async Task<IDictionary<string, object?>?> GetAgreementByIdDbAsync(int agreementId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_GetById", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return ToDict(r);

            return null;
        }

        public async Task<IDictionary<string, object?>?> GetQuotationLocationAndCompanyDetailsDbAsync(int quotationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_GetLocationAndCompanyDetails", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return ToDict(r);

            return null;
        }

        /// <summary>Rows read when the procedure can't filter by location yet (QA_06 not run): every agreement.</summary>
        private const int AgreementScopeFallbackLimit = 100000;

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAgreementsListDbAsync(int page, int limit, string? search, string? status,
            IReadOnlyCollection<int>? locationIds = null)
        {
            if (locationIds == null) return await ReadAgreementsPageDbAsync(page, limit, search, status, null);
            try
            {
                return await ReadAgreementsPageDbAsync(page, limit, search, status, AgreementScope.LocationCsv(locationIds));
            }
            catch (SqlException ex) when (ex.Number == 8144)
            {
                // QA_06 not run yet: WN_Agreements_GetList has no @LocationIds. Read every match and keep the caller's
                // locations here, so other branches' customers (CNIC, phone, address) are never listed.
                var (all, _) = await ReadAgreementsPageDbAsync(1, AgreementScopeFallbackLimit, search, status, null);
                var locations = await GetAgreementLocationsDbAsync();
                var (rows, total) = AgreementScope.FilterAndPage(all, locations, locationIds, page, limit);
                return (rows, total);
            }
        }

        /// <summary>Each agreement's location: the booked space's, else the quoted space's (null = none). Same rule as RecordScope.</summary>
        private async Task<Dictionary<int, int?>> GetAgreementLocationsDbAsync()
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(@"
                SELECT a.Id, COALESCE(sb.LocationId, sq.LocationId) AS LocationId
                  FROM dbo.WN_Agreements a WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
                  LEFT JOIN dbo.WN_Spaces sq WITH (NOLOCK) ON sq.Id = q.SpaceId
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
                  LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId;", c);
            var map = new Dictionary<int, int?>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                map[r.GetInt32(0)] = r.IsDBNull(1) ? null : Convert.ToInt32(r.GetValue(1));
            return map;
        }

        private async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> ReadAgreementsPageDbAsync(int page, int limit, string? search, string? status,
            string? locationCsv)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
            // Sent only for location-bound staff, so super admins never depend on QA_06.
            if (locationCsv != null) cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, 4000).Value = locationCsv;

            int total = 0;
            var list = new List<IDictionary<string, object?>>();

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                total = r.GetInt32(0);

            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                    list.Add(ToDict(r));
            }

            return (list, total);
        }

        public async Task MarkAgreementSignedDbAsync(int agreementId, int? userId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_MarkSigned", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            cmd.Parameters.AddWithValue("@UserId", (object?)userId ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task SetAgreementBookingIdAsync(int agreementId, int bookingId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_SetBookingId", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task UpdateCustomerAgreementDetailsDbAsync(int customerId, string? fullName, string? phone, string? cnic, string? address, string? company, string? ntn, string? secp)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Customers_UpdateAgreementDetails", c);
            string? firstName = fullName;
            string? lastName = null;
            if (!string.IsNullOrWhiteSpace(fullName))
            {
                var parts = fullName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                firstName = parts.Length > 0 ? parts[0] : fullName;
                lastName = parts.Length > 1 ? parts[1] : null;
            }
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@FirstName", (object?)firstName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LastName", (object?)lastName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@PhoneNumber", (object?)phone ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Cnic", (object?)cnic ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Address", (object?)address ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CompanyName", (object?)company ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@NTN", (object?)ntn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SecpRegistrationNo", (object?)secp ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task UpdateQuotationStatusAsync(int quotationId, string status)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_UpdateStatus", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            cmd.Parameters.AddWithValue("@Status", status);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task AddQuotationActivityAsync(int quotationId, int version, string activityType, string message, int? userId = null, string? customerNote = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_QuotationActivities_Insert", c);
            cmd.Parameters.AddWithValue("@QuotationId", quotationId);
            cmd.Parameters.AddWithValue("@Version", version);
            cmd.Parameters.AddWithValue("@ActivityType", activityType);
            cmd.Parameters.AddWithValue("@Message", message);
            cmd.Parameters.AddWithValue("@CreatedByUserId", (object?)userId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomerNote", (object?)customerNote ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetAgreementsAwaitingSignatureDbAsync(int? agreementId = null)
        {
            await using var c = await Open();
            // Reminders are logged per quotation; only those after this agreement's SentDate count, so a
            // re-sent agreement for the same quotation starts again. Only the newest agreement of a quotation is returned.
            const string sql = @"
                SELECT a.Id AS AgreementId, a.QuotationId, q.QuotationNumber, q.Version, a.Status, a.SentDate,
                       COALESCE(NULLIF(LTRIM(RTRIM(a.CustomerName)), ''), NULLIF(LTRIM(RTRIM(a.CompanyName)), ''),
                                NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', ISNULL(cu.LastName, '')))), '')) AS CustomerName,
                       cu.Email AS CustomerEmail,
                       COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName,
                       ISNULL(rem.ReminderCount, 0) AS ReminderCount, rem.LastReminderAt
                  FROM dbo.WN_Agreements a WITH (NOLOCK)
                  JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
                  LEFT JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = q.CustomerId
                  LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                 OUTER APPLY (SELECT COUNT(1) AS ReminderCount, MAX(qa.CreatedDate) AS LastReminderAt
                                FROM dbo.WN_QuotationActivities qa WITH (NOLOCK)
                               WHERE qa.QuotationId = a.QuotationId
                                 AND qa.ActivityType = 'AgreementReminder'
                                 AND qa.CreatedDate >= a.SentDate) rem
                 WHERE a.Status IN ('AgreementSent', 'EmailFailed', 'EmailHeld', 'EmailDiscarded')
                   AND a.BookingId IS NULL
                   AND (a.SignedPdfPath IS NULL OR a.SignedPdfPath = '')
                   AND a.SentDate IS NOT NULL
                   AND ISNULL(q.Status, '') NOT IN ('Declined', 'Rejected', 'Cancelled', 'Expired', 'Signed', 'Converted')
                   AND NOT EXISTS (SELECT 1 FROM dbo.WN_Agreements a2 WITH (NOLOCK)
                                    WHERE a2.QuotationId = a.QuotationId AND a2.Id > a.Id)
                   AND (@AgreementId IS NULL OR a.Id = @AgreementId)
                 ORDER BY a.SentDate, a.Id;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = (object?)agreementId ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IDictionary<int, (int Count, DateTime? LastReminderAt)>> GetAgreementReminderStatsDbAsync(IEnumerable<int> agreementIds)
        {
            var result = new Dictionary<int, (int Count, DateTime? LastReminderAt)>();
            // Ids are ints from our own list query, never user input.
            var ids = agreementIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;

            await using var c = await Open();
            string sql = $@"
                SELECT a.Id, COUNT(qa.Id) AS ReminderCount, MAX(qa.CreatedDate) AS LastReminderAt
                  FROM dbo.WN_Agreements a WITH (NOLOCK)
                  JOIN dbo.WN_QuotationActivities qa WITH (NOLOCK)
                    ON qa.QuotationId = a.QuotationId
                   AND qa.ActivityType = 'AgreementReminder'
                   AND qa.CreatedDate >= a.SentDate
                 WHERE a.Id IN ({string.Join(",", ids)})
                 GROUP BY a.Id;";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                result[r.GetInt32(0)] = (r.GetInt32(1), r.IsDBNull(2) ? null : r.GetDateTime(2));
            return result;
        }

        public async Task<bool> InsertAgreementESignatureDbAsync(WorkNest.Application.DTOs.Agreement.AgreementESignatureEvidence e)
        {
            try
            {
                await using var c = await Open();
                const string sql = @"
                    INSERT INTO dbo.WN_AgreementESignatures
                        (AgreementId, SignerName, SignerEmail, SignedAt, IpAddress, UserAgent, DocumentSha256, SignatureImage)
                    VALUES (@AgreementId, @SignerName, @SignerEmail, @SignedAt, @IpAddress, @UserAgent, @DocumentSha256, @SignatureImage);";
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = e.AgreementId;
                cmd.Parameters.Add("@SignerName", SqlDbType.NVarChar, 100).Value = e.SignerName;
                cmd.Parameters.Add("@SignerEmail", SqlDbType.NVarChar, 256).Value = (object?)e.SignerEmail ?? DBNull.Value;
                cmd.Parameters.Add("@SignedAt", SqlDbType.DateTime2).Value = e.SignedAt;
                cmd.Parameters.Add("@IpAddress", SqlDbType.NVarChar, 64).Value = (object?)e.IpAddress ?? DBNull.Value;
                cmd.Parameters.Add("@UserAgent", SqlDbType.NVarChar, 400).Value = (object?)e.UserAgent ?? DBNull.Value;
                cmd.Parameters.Add("@DocumentSha256", SqlDbType.Char, 64).Value = e.DocumentSha256;
                cmd.Parameters.Add("@SignatureImage", SqlDbType.VarBinary, -1).Value = e.SignatureImage;
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number == 208) { return false; } // table not created yet
        }

        public async Task<IDictionary<string, object?>?> GetAgreementESignatureDbAsync(int agreementId)
        {
            try
            {
                await using var c = await Open();
                const string sql = @"
                    SELECT TOP 1 Id, AgreementId, SignerName, SignerEmail, SignedAt, IpAddress, UserAgent, DocumentSha256, SignatureImage, CreatedOn
                      FROM dbo.WN_AgreementESignatures WITH (NOLOCK)
                     WHERE AgreementId = @AgreementId
                     ORDER BY Id DESC;";
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = agreementId;
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : null;
            }
            catch (SqlException ex) when (ex.Number == 208) { return null; }
        }

        public async Task<IDictionary<int, (string? SignerName, DateTime SignedAt)>> GetAgreementESignatureStatsDbAsync(IEnumerable<int> agreementIds)
        {
            var result = new Dictionary<int, (string? SignerName, DateTime SignedAt)>();
            // Ids are ints from our own list query, never user input.
            var ids = agreementIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            try
            {
                await using var c = await Open();
                string sql = $@"
                    SELECT e.AgreementId, e.SignerName, e.SignedAt
                      FROM (SELECT AgreementId, SignerName, SignedAt,
                                   ROW_NUMBER() OVER (PARTITION BY AgreementId ORDER BY Id DESC) AS rn
                              FROM dbo.WN_AgreementESignatures WITH (NOLOCK)
                             WHERE AgreementId IN ({string.Join(",", ids)})) e
                     WHERE e.rn = 1;";
                await using var cmd = new SqlCommand(sql, c);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    result[r.GetInt32(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.GetDateTime(2));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return result;
        }

        public async Task<(bool Installed, IDictionary<string, object?>? Row)> GetAgreementProviderSignatureDbAsync(int agreementId)
        {
            try
            {
                await using var c = await Open();
                const string sql = @"
                    SELECT TOP 1 Id, AgreementId, SignedByUserId, SignerName, SignedAt, IpAddress, SignatureImage, CreatedOn
                      FROM dbo.WN_AgreementProviderSignatures WITH (NOLOCK)
                     WHERE AgreementId = @AgreementId;";
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = agreementId;
                await using var r = await cmd.ExecuteReaderAsync();
                return (true, await r.ReadAsync() ? ToDict(r) : null);
            }
            catch (SqlException ex) when (ex.Number == 208) { return (false, null); }   // AGR_02 not run yet
        }

        public async Task<bool> InsertAgreementProviderSignatureDbAsync(int agreementId, int? userId, string? signerName, DateTime signedAt, string? ipAddress, byte[] image)
        {
            try
            {
                await using var c = await Open();
                const string sql = @"
                    INSERT INTO dbo.WN_AgreementProviderSignatures (AgreementId, SignedByUserId, SignerName, SignedAt, IpAddress, SignatureImage)
                    VALUES (@AgreementId, @UserId, @SignerName, @SignedAt, @IpAddress, @SignatureImage);";
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@AgreementId", SqlDbType.Int).Value = agreementId;
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = (object?)userId ?? DBNull.Value;
                cmd.Parameters.Add("@SignerName", SqlDbType.NVarChar, 200).Value = (object?)signerName ?? DBNull.Value;
                cmd.Parameters.Add("@SignedAt", SqlDbType.DateTime2).Value = signedAt;
                cmd.Parameters.Add("@IpAddress", SqlDbType.NVarChar, 64).Value = (object?)ipAddress ?? DBNull.Value;
                cmd.Parameters.Add("@SignatureImage", SqlDbType.VarBinary, -1).Value = image;
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { return false; }   // already signed (unique per agreement)
        }

        public async Task<IDictionary<int, (string? SignerName, DateTime SignedAt)>> GetAgreementProviderSignatureStatsDbAsync(IEnumerable<int> agreementIds)
        {
            var result = new Dictionary<int, (string? SignerName, DateTime SignedAt)>();
            // Ids are ints from our own list query, never user input.
            var ids = agreementIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            try
            {
                await using var c = await Open();
                string sql = $@"
                    SELECT AgreementId, SignerName, SignedAt
                      FROM dbo.WN_AgreementProviderSignatures WITH (NOLOCK)
                     WHERE AgreementId IN ({string.Join(",", ids)});";
                await using var cmd = new SqlCommand(sql, c);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    result[r.GetInt32(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.GetDateTime(2));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return result;
        }

        public async Task<IAsyncDisposable?> TryAcquireAppLockDbAsync(string resource)
        {
            var c = await Open();
            try
            {
                await using var cmd = new SqlCommand("sp_getapplock", c) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
                cmd.Parameters.Add("@LockMode", SqlDbType.VarChar, 32).Value = "Exclusive";
                cmd.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
                cmd.Parameters.Add("@LockTimeout", SqlDbType.Int).Value = 0;
                var ret = cmd.Parameters.Add("@Result", SqlDbType.Int);
                ret.Direction = ParameterDirection.ReturnValue;
                await cmd.ExecuteNonQueryAsync();
                if (ret.Value is int code && code >= 0)
                    return new SqlAppLock(c, resource);
            }
            catch
            {
                await c.DisposeAsync();
                throw;
            }
            await c.DisposeAsync();
            return null;
        }

        /// <summary>Holds the connection that owns a session app lock; releases the lock and closes it on dispose.</summary>
        private sealed class SqlAppLock : IAsyncDisposable
        {
            private readonly SqlConnection _c;
            private readonly string _resource;
            public SqlAppLock(SqlConnection c, string resource) { _c = c; _resource = resource; }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await using var cmd = new SqlCommand("sp_releaseapplock", _c) { CommandType = CommandType.StoredProcedure };
                    cmd.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = _resource;
                    cmd.Parameters.Add("@LockOwner", SqlDbType.VarChar, 32).Value = "Session";
                    await cmd.ExecuteNonQueryAsync();
                }
                catch { /* closing the session releases the lock anyway */ }
                await _c.DisposeAsync();
            }
        }

        public async Task<IDictionary<string, object?>?> GetActiveLeaseTemplateByNameDbAsync(string name)
        {
            await using var c = await Open();
            string sql = @"
                SELECT TOP 1 
                    t.Id,
                    t.Name,
                    t.ContentHtml,
                    t.IsActive,
                    t.CreatedAt,
                    t.CreatedBy,
                    ISNULL(u.Name, u.Email) AS CreatedByName
                FROM dbo.WN_LeaseTemplates t WITH (NOLOCK)
                LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = t.CreatedBy
                WHERE t.Name = @Name AND t.IsActive = 1
                ORDER BY t.Id DESC;";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Name", name);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return ToDict(r);

            return null;
        }

        public async Task<IDictionary<string, object?>> PublishLeaseTemplateDbAsync(string name, string contentHtml, int? createdBy)
        {
            await using var c = await Open();
            string sql = @"
                BEGIN TRANSACTION;
                BEGIN TRY
                    UPDATE dbo.WN_LeaseTemplates
                    SET IsActive = 0
                    WHERE Name = @Name AND IsActive = 1;

                    INSERT INTO dbo.WN_LeaseTemplates (
                        Name, ContentHtml, IsActive, CreatedAt, CreatedBy
                    )
                    OUTPUT 
                        INSERTED.Id,
                        INSERTED.Name,
                        INSERTED.ContentHtml,
                        INSERTED.IsActive,
                        INSERTED.CreatedAt,
                        INSERTED.CreatedBy
                    VALUES (
                        @Name, @ContentHtml, 1, SYSUTCDATETIME(), @CreatedBy
                    );

                    COMMIT TRANSACTION;
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                    THROW;
                END CATCH;";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Name", name);
            cmd.Parameters.AddWithValue("@ContentHtml", contentHtml);
            cmd.Parameters.AddWithValue("@CreatedBy", (object?)createdBy ?? DBNull.Value);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return ToDict(r);

            throw new InvalidOperationException("Failed to publish lease template.");
        }

        public async Task UpdateAgreementSignedPdfDbAsync(int agreementId, string signedPdfPath, DateTime uploadedAt)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_UpdateSignedPdf", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            cmd.Parameters.AddWithValue("@SignedPdfPath", signedPdfPath);
            cmd.Parameters.AddWithValue("@SignedPdfUploadedAt", uploadedAt);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task ClearAgreementSignedPdfDbAsync(int agreementId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_ClearSignedPdf", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> DeleteAgreementDbAsync(int agreementId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Agreements_Delete", c);
            cmd.Parameters.AddWithValue("@AgreementId", agreementId);
            int rowsAffected = await cmd.ExecuteNonQueryAsync();
            return rowsAffected > 0;
        }

        // --- Announcements & Alerts Implementations ---

        public async Task<AnnouncementDetailDto?> CreateAnnouncementAsync(
            string title, string body, string type, string targetScope,
            int? locationId, int? spaceId, IEnumerable<int>? customUserIds,
            DateTime? scheduledAt, int createdById)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_Create", c);
            cmd.Parameters.AddWithValue("@Title", title);
            cmd.Parameters.AddWithValue("@Body", body);
            cmd.Parameters.AddWithValue("@Type", type);
            cmd.Parameters.AddWithValue("@TargetScope", targetScope);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CustomUserIds", customUserIds != null ? (object)string.Join(",", customUserIds) : DBNull.Value);
            cmd.Parameters.AddWithValue("@ScheduledAt", (object?)scheduledAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@CreatedBy", createdById);

            await using var r = await cmd.ExecuteReaderAsync();
            AnnouncementDetailDto? dto = null;

            if (await r.ReadAsync())
            {
                dto = MapAnnouncementDetail(r);
            }

            if (dto != null && await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    dto.Recipients.Add(MapAnnouncementRecipient(r));
                }
            }

            return dto;
        }

        public async Task<(IEnumerable<AnnouncementSummaryDto> Rows, int Total)> GetAnnouncementsAsync(int page = 1, int limit = 20, string? search = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);

            var list = new List<AnnouncementSummaryDto>();
            int total = 0;

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(MapAnnouncementSummary(r));
                if (total == 0 && !r.IsDBNull(r.GetOrdinal("TotalRecords")))
                {
                    total = Convert.ToInt32(r["TotalRecords"]);
                }
            }

            return (list, total > 0 ? total : list.Count);
        }

        public async Task<AnnouncementDetailDto?> GetAnnouncementByIdAsync(Guid id)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_GetById", c);
            cmd.Parameters.AddWithValue("@AnnouncementId", id);

            AnnouncementDetailDto? dto = null;
            await using var r = await cmd.ExecuteReaderAsync();

            if (await r.ReadAsync())
            {
                dto = MapAnnouncementDetail(r);
            }

            if (dto != null && await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    dto.Recipients.Add(MapAnnouncementRecipient(r));
                }
            }

            return dto;
        }

        public async Task<(IEnumerable<UserAnnouncementDto> Rows, int Total)> GetUserAnnouncementsAsync(int userId, int page = 1, int limit = 20)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_GetForUser", c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);

            var list = new List<UserAnnouncementDto>();
            int total = 0;

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                // WN_Announcements_* write these with SYSUTCDATETIME(): marked UTC so the JSON carries "Z" and the app
                // shows the right local time (it reads a time without "Z" as Pakistan time).
                list.Add(new UserAnnouncementDto
                {
                    Id = r.GetGuid(r.GetOrdinal("Id")),
                    Title = r.GetString(r.GetOrdinal("Title")),
                    Body = r.GetString(r.GetOrdinal("Body")),
                    Type = r.GetString(r.GetOrdinal("Type")),
                    TargetScope = r.GetString(r.GetOrdinal("TargetScope")),
                    ScheduledAt = r.IsDBNull(r.GetOrdinal("ScheduledAt")) ? null : AsUtc(r.GetDateTime(r.GetOrdinal("ScheduledAt"))),
                    SentAt = r.IsDBNull(r.GetOrdinal("SentAt")) ? null : AsUtc(r.GetDateTime(r.GetOrdinal("SentAt"))),
                    CreatedAt = AsUtc(r.GetDateTime(r.GetOrdinal("CreatedAt"))),
                    IsRead = !r.IsDBNull(r.GetOrdinal("IsRead")) && Convert.ToBoolean(r["IsRead"]),
                    ReadAt = r.IsDBNull(r.GetOrdinal("ReadAt")) ? null : AsUtc(r.GetDateTime(r.GetOrdinal("ReadAt")))
                });

                if (total == 0 && !r.IsDBNull(r.GetOrdinal("TotalRecords")))
                {
                    total = Convert.ToInt32(r["TotalRecords"]);
                }
            }

            return (list, total > 0 ? total : list.Count);
        }

        /// <summary>A value the database wrote with SYSUTCDATETIME(): Kind = Utc (serialised with "Z").</summary>
        public static DateTime AsUtc(DateTime value) =>
            value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        public async Task<bool> MarkAnnouncementReadAsync(Guid announcementId, int userId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_MarkRead", c);
            cmd.Parameters.AddWithValue("@AnnouncementId", announcementId);
            cmd.Parameters.AddWithValue("@UserId", userId);

            var result = await cmd.ExecuteScalarAsync();
            return Convert.ToInt32(result) > 0;
        }

        public async Task<IEnumerable<PendingDeliveryItemDto>> GetPendingAnnouncementDeliveriesAsync(int batchSize = 200)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_GetPendingDeliveries", c);
            cmd.Parameters.AddWithValue("@BatchSize", batchSize);

            var list = new List<PendingDeliveryItemDto>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new PendingDeliveryItemDto
                {
                    RecipientId = r.GetInt64(r.GetOrdinal("RecipientId")),
                    AnnouncementId = r.GetGuid(r.GetOrdinal("AnnouncementId")),
                    UserId = r.GetInt32(r.GetOrdinal("UserId")),
                    Channel = r.GetString(r.GetOrdinal("Channel")),
                    RetryCount = r.GetInt32(r.GetOrdinal("RetryCount")),
                    Title = r.GetString(r.GetOrdinal("Title")),
                    Body = r.GetString(r.GetOrdinal("Body")),
                    Type = r.GetString(r.GetOrdinal("Type")),
                    UserEmail = r.IsDBNull(r.GetOrdinal("UserEmail")) ? null : r.GetString(r.GetOrdinal("UserEmail")),
                    UserName = r.IsDBNull(r.GetOrdinal("UserName")) ? null : r.GetString(r.GetOrdinal("UserName"))
                });
            }

            return list;
        }

        public async Task UpdateAnnouncementDeliveryStatusAsync(long recipientId, string status, int retryCount)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_UpdateDeliveryStatus", c);
            cmd.Parameters.AddWithValue("@RecipientId", recipientId);
            cmd.Parameters.AddWithValue("@Status", status);
            cmd.Parameters.AddWithValue("@RetryCount", retryCount);

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task CheckAndUpdateAnnouncementTerminalStatusAsync(Guid announcementId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Announcements_CheckTerminalStatus", c);
            cmd.Parameters.AddWithValue("@AnnouncementId", announcementId);

            await cmd.ExecuteNonQueryAsync();
        }

        public async Task RegisterDeviceTokenAsync(int userId, string token, string platform)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_DeviceTokens_Upsert", c);
            cmd.Parameters.AddWithValue("@UserId", userId);
            cmd.Parameters.AddWithValue("@Token", token);
            cmd.Parameters.AddWithValue("@Platform", platform);

            await cmd.ExecuteNonQueryAsync();
        }

        private static AnnouncementSummaryDto MapAnnouncementSummary(SqlDataReader r)
        {
            return new AnnouncementSummaryDto
            {
                Id = r.GetGuid(r.GetOrdinal("Id")),
                Title = r.GetString(r.GetOrdinal("Title")),
                Body = r.GetString(r.GetOrdinal("Body")),
                Type = r.GetString(r.GetOrdinal("Type")),
                TargetScope = r.GetString(r.GetOrdinal("TargetScope")),
                LocationId = r.IsDBNull(r.GetOrdinal("LocationId")) ? null : r.GetInt32(r.GetOrdinal("LocationId")),
                LocationName = r.IsDBNull(r.GetOrdinal("LocationName")) ? null : r.GetString(r.GetOrdinal("LocationName")),
                SpaceId = r.IsDBNull(r.GetOrdinal("SpaceId")) ? null : r.GetInt32(r.GetOrdinal("SpaceId")),
                SpaceName = r.IsDBNull(r.GetOrdinal("SpaceName")) ? null : r.GetString(r.GetOrdinal("SpaceName")),
                ScheduledAt = r.IsDBNull(r.GetOrdinal("ScheduledAt")) ? null : r.GetDateTime(r.GetOrdinal("ScheduledAt")),
                SentAt = r.IsDBNull(r.GetOrdinal("SentAt")) ? null : r.GetDateTime(r.GetOrdinal("SentAt")),
                Status = r.GetString(r.GetOrdinal("Status")),
                CreatedBy = r.GetInt32(r.GetOrdinal("CreatedBy")),
                CreatedByName = r.IsDBNull(r.GetOrdinal("CreatedByName")) ? null : r.GetString(r.GetOrdinal("CreatedByName")),
                CreatedAt = r.GetDateTime(r.GetOrdinal("CreatedAt")),
                TotalRecipients = r.IsDBNull(r.GetOrdinal("TotalRecipients")) ? 0 : Convert.ToInt32(r["TotalRecipients"]),
                TotalUsers = r.IsDBNull(r.GetOrdinal("TotalUsers")) ? 0 : Convert.ToInt32(r["TotalUsers"]),
                SentCount = r.IsDBNull(r.GetOrdinal("SentCount")) ? 0 : Convert.ToInt32(r["SentCount"]),
                FailedCount = r.IsDBNull(r.GetOrdinal("FailedCount")) ? 0 : Convert.ToInt32(r["FailedCount"]),
                ReadCount = r.IsDBNull(r.GetOrdinal("ReadCount")) ? 0 : Convert.ToInt32(r["ReadCount"]),
                PendingCount = r.IsDBNull(r.GetOrdinal("PendingCount")) ? 0 : Convert.ToInt32(r["PendingCount"]),
                PushSentCount = r.IsDBNull(r.GetOrdinal("PushSentCount")) ? 0 : Convert.ToInt32(r["PushSentCount"]),
                EmailSentCount = r.IsDBNull(r.GetOrdinal("EmailSentCount")) ? 0 : Convert.ToInt32(r["EmailSentCount"])
            };
        }

        private static AnnouncementDetailDto MapAnnouncementDetail(SqlDataReader r)
        {
            var summary = MapAnnouncementSummary(r);
            return new AnnouncementDetailDto
            {
                Id = summary.Id,
                Title = summary.Title,
                Body = summary.Body,
                Type = summary.Type,
                TargetScope = summary.TargetScope,
                LocationId = summary.LocationId,
                LocationName = summary.LocationName,
                SpaceId = summary.SpaceId,
                SpaceName = summary.SpaceName,
                ScheduledAt = summary.ScheduledAt,
                SentAt = summary.SentAt,
                Status = summary.Status,
                CreatedBy = summary.CreatedBy,
                CreatedByName = summary.CreatedByName,
                CreatedAt = summary.CreatedAt,
                TotalRecipients = summary.TotalRecipients,
                TotalUsers = summary.TotalUsers,
                SentCount = summary.SentCount,
                FailedCount = summary.FailedCount,
                ReadCount = summary.ReadCount,
                PendingCount = summary.PendingCount,
                PushSentCount = summary.PushSentCount,
                EmailSentCount = summary.EmailSentCount,
                Recipients = new List<AnnouncementRecipientDto>()
            };
        }

        private static AnnouncementRecipientDto MapAnnouncementRecipient(SqlDataReader r)
        {
            return new AnnouncementRecipientDto
            {
                Id = r.GetInt64(r.GetOrdinal("Id")),
                AnnouncementId = r.GetGuid(r.GetOrdinal("AnnouncementId")),
                UserId = r.GetInt32(r.GetOrdinal("UserId")),
                UserName = r.IsDBNull(r.GetOrdinal("UserName")) ? null : r.GetString(r.GetOrdinal("UserName")),
                UserEmail = r.IsDBNull(r.GetOrdinal("UserEmail")) ? null : r.GetString(r.GetOrdinal("UserEmail")),
                Channel = r.GetString(r.GetOrdinal("Channel")),
                Status = r.GetString(r.GetOrdinal("Status")),
                RetryCount = r.GetInt32(r.GetOrdinal("RetryCount")),
                SentAt = r.IsDBNull(r.GetOrdinal("SentAt")) ? null : r.GetDateTime(r.GetOrdinal("SentAt"))
            };
        }

        // --- Hikvision Devices & Cache Snapshots Implementation ---

        public async Task<IEnumerable<HikDeviceDto>> GetHikDevicesAsync(string? location = null, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var conn = await Open();
            var hasLoc = await DeviceLocationSql.HasColumnAsync(conn);
            var sql = $@"SELECT 
                            d.Id AS id, 
                            d.Device_Name AS name, 
                            g.Name AS grp, 
                            d.Code AS code, 
                            d.Location AS location, 
                            d.Online AS online, 
                            d.Last_seen AS last_seen,
                            {(hasLoc ? "d.LocationId AS location_id, wl.Name AS location_name" : "CAST(NULL AS INT) AS location_id, CAST(NULL AS NVARCHAR(200)) AS location_name")}
                        FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
                        LEFT JOIN dbo.WN_HIK_Groups g WITH (NOLOCK) ON g.Id = d.Group_id
                        {(hasLoc ? "LEFT JOIN dbo.WN_Locations wl WITH (NOLOCK) ON wl.Id = d.LocationId" : "")}
                        WHERE 1 = 1{DeviceLocationSql.Filter(hasLoc, "d", locationIds)}";
            var shouldFilterLocation = !string.IsNullOrWhiteSpace(location)
                && !int.TryParse(location, out _)
                && !string.Equals(location, "all", StringComparison.OrdinalIgnoreCase);

            if (shouldFilterLocation)
            {
                sql += " AND d.Location = @Location";
            }
            sql += " ORDER BY d.Device_Name";

            await using var cmd = new SqlCommand(sql, conn);
            if (shouldFilterLocation)
            {
                cmd.Parameters.AddWithValue("@Location", location);
            }

            var devices = new List<HikDeviceDto>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                devices.Add(new HikDeviceDto
                {
                    Id = r.GetInt32(r.GetOrdinal("id")),
                    Name = r.GetString(r.GetOrdinal("name")),
                    Grp = r.IsDBNull(r.GetOrdinal("grp")) ? null : r.GetString(r.GetOrdinal("grp")),
                    Code = r.IsDBNull(r.GetOrdinal("code")) ? null : r.GetString(r.GetOrdinal("code")),
                    Location = r.IsDBNull(r.GetOrdinal("location")) ? null : r.GetString(r.GetOrdinal("location")),
                    Online = !r.IsDBNull(r.GetOrdinal("online")) && r.GetBoolean(r.GetOrdinal("online")) ? 1 : 0,
                    LastSeen = r.IsDBNull(r.GetOrdinal("last_seen")) ? null : r.GetDateTime(r.GetOrdinal("last_seen")).ToString("yyyy-MM-ddTHH:mm:ss"),
                    LocationId = r.IsDBNull(r.GetOrdinal("location_id")) ? null : r.GetInt32(r.GetOrdinal("location_id")),
                    LocationName = r.IsDBNull(r.GetOrdinal("location_name")) ? null : r.GetString(r.GetOrdinal("location_name"))
                });
            }
            return devices;
        }

        // ---------------------------------------------------------------------
        // Over-capacity requests (WN_AttendantCapacityRequests) — stored procedures in
        // Database/HikSync/WN_AttendantCapacityRequests_Procedures.txt. Until the table / procedures exist
        // (SQL errors 208 / 2812) the feature reports "not set up" instead of failing.
        // ---------------------------------------------------------------------

        private static bool IsCapacityRequestsMissing(SqlException ex) => ex.Number is 208 or 2812;

        public async Task<int> CreateCapacityRequestDbAsync(int bookingDetailId, int personId, int customerId, string requestedByEmail, DateTime atUtc)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = SP("dbo.WN_AttendantCapacityRequest_Create", conn);
                cmd.Parameters.Add("@BookingDetailId", SqlDbType.Int).Value = bookingDetailId;
                cmd.Parameters.Add("@PersonId", SqlDbType.Int).Value = personId;
                cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                cmd.Parameters.Add("@RequestedByEmail", SqlDbType.NVarChar, 256).Value = requestedByEmail;
                cmd.Parameters.Add("@RequestedAt", SqlDbType.DateTime2).Value = atUtc;
                return Convert.ToInt32(await cmd.ExecuteScalarAsync());
            }
            catch (SqlException ex) when (IsCapacityRequestsMissing(ex)) { return -1; }
        }

        public Task<List<IDictionary<string, object?>>> GetCapacityRequestsDbAsync(string? status, int? bookingDetailId, IReadOnlyCollection<int>? locationIds) =>
            ListCapacityRequestsAsync(null, status, bookingDetailId, locationIds);

        public async Task<IDictionary<string, object?>?> GetCapacityRequestDbAsync(int id) =>
            (await ListCapacityRequestsAsync(id, null, null, null)).FirstOrDefault();

        private async Task<List<IDictionary<string, object?>>> ListCapacityRequestsAsync(int? id, string? status, int? bookingDetailId, IReadOnlyCollection<int>? locationIds)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = SP("dbo.WN_AttendantCapacityRequest_List", conn);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = (object?)id ?? DBNull.Value;
                cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 20).Value = string.IsNullOrWhiteSpace(status) ? DBNull.Value : status;
                cmd.Parameters.Add("@BookingDetailId", SqlDbType.Int).Value = (object?)bookingDetailId ?? DBNull.Value;
                // Location-bound staff: their location ids (ints from claims) as "1,2"; null = every location.
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value =
                    locationIds is null ? DBNull.Value : string.Join(",", locationIds.Distinct());
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadAllRowsAsync(r);
            }
            catch (SqlException ex) when (IsCapacityRequestsMissing(ex)) { return new List<IDictionary<string, object?>>(); }
        }

        public async Task ReopenCapacityRequestDbAsync(int id)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = SP("dbo.WN_AttendantCapacityRequest_Reopen", conn);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
                await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (IsCapacityRequestsMissing(ex)) { }
        }

        public async Task<bool> DecideCapacityRequestDbAsync(int id, string status, string decidedByEmail, string? note, DateTime atUtc)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = SP("dbo.WN_AttendantCapacityRequest_Decide", conn);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
                cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 20).Value = status;
                cmd.Parameters.Add("@DecidedByEmail", SqlDbType.NVarChar, 256).Value = decidedByEmail;
                cmd.Parameters.Add("@DecisionNote", SqlDbType.NVarChar, 500).Value = string.IsNullOrWhiteSpace(note) ? DBNull.Value : note.Trim();
                cmd.Parameters.Add("@DecidedAt", SqlDbType.DateTime2).Value = atUtc;
                return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
            }
            catch (SqlException ex) when (IsCapacityRequestsMissing(ex)) { return false; }
        }

        public async Task<bool> UpsertMobileAccessVerificationDbAsync(int personId, int? bookingDetailId, string accountEmail, DateTime verifiedAtUtc, DateTime expiresAtUtc)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = new SqlCommand(@"
                    UPDATE dbo.WN_MobileAccessVerifications
                       SET BookingDetailId = @Bd, VerifiedAt = @At, ExpiresAt = @Exp
                     WHERE PersonId = @P AND AccountEmail = @E;
                    IF @@ROWCOUNT = 0
                        INSERT INTO dbo.WN_MobileAccessVerifications (PersonId, BookingDetailId, AccountEmail, VerifiedAt, ExpiresAt)
                        VALUES (@P, @Bd, @E, @At, @Exp);", conn);
                cmd.Parameters.Add("@P", SqlDbType.Int).Value = personId;
                cmd.Parameters.Add("@Bd", SqlDbType.Int).Value = (object?)bookingDetailId ?? DBNull.Value;
                cmd.Parameters.Add("@E", SqlDbType.NVarChar, 256).Value = accountEmail;
                cmd.Parameters.Add("@At", SqlDbType.DateTime2).Value = verifiedAtUtc;
                cmd.Parameters.Add("@Exp", SqlDbType.DateTime2).Value = expiresAtUtc;
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (SqlException ex) when (ex.Number == 208) { return false; }
        }

        public async Task TouchMobileAccessUnlockDbAsync(int personId, string accountEmail, DateTime atUtc)
        {
            try
            {
                await using var conn = await Open();
                await using var cmd = new SqlCommand(@"
                    UPDATE dbo.WN_MobileAccessVerifications SET LastUnlockAt = @At, UnlockCount = UnlockCount + 1
                     WHERE PersonId = @P AND AccountEmail = @E;", conn);
                cmd.Parameters.Add("@P", SqlDbType.Int).Value = personId;
                cmd.Parameters.Add("@E", SqlDbType.NVarChar, 256).Value = accountEmail;
                cmd.Parameters.Add("@At", SqlDbType.DateTime2).Value = atUtc;
                await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (ex.Number == 208) { }
        }

        public async Task<Dictionary<int, WorkNest.Application.DTOs.Attendant.MobileAccessVerificationDto>> GetMobileAccessVerificationsDbAsync(IEnumerable<int> personIds)
        {
            var map = new Dictionary<int, WorkNest.Application.DTOs.Attendant.MobileAccessVerificationDto>();
            var ids = personIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return map;
            try
            {
                await using var conn = await Open();
                // Person ids are ints from our own query results, never user text. Newest verification per person.
                await using var cmd = new SqlCommand($@"
                    SELECT PersonId, AccountEmail, VerifiedAt, ExpiresAt, LastUnlockAt, UnlockCount
                      FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY PersonId ORDER BY VerifiedAt DESC) rn
                              FROM dbo.WN_MobileAccessVerifications WITH (NOLOCK)
                             WHERE PersonId IN ({string.Join(",", ids)})) x
                     WHERE rn = 1;", conn);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    map[r.GetInt32(0)] = new WorkNest.Application.DTOs.Attendant.MobileAccessVerificationDto
                    {
                        AccountEmail = r.GetString(1),
                        VerifiedAt = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc),
                        ExpiresAt = DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc),
                        LastUnlockAt = r.IsDBNull(4) ? null : DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc),
                        UnlockCount = r.GetInt32(5)
                    };
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return map;
        }

        public async Task InsertHikDoorLogDbAsync(int deviceId, string action, bool ok, string detail)
        {
            await using var conn = await Open();
            await using var cmd = new SqlCommand(@"
                IF OBJECT_ID('dbo.WN_HIK_SyncLog', 'U') IS NOT NULL
                    INSERT INTO dbo.WN_HIK_SyncLog (Employee_id, Device_id, Action, Ok, Detail) VALUES (NULL, @Device, @Action, @Ok, @Detail);", conn);
            cmd.Parameters.Add("@Device", SqlDbType.Int).Value = deviceId;
            cmd.Parameters.Add("@Action", SqlDbType.NVarChar, 50).Value = action;
            cmd.Parameters.Add("@Ok", SqlDbType.Bit).Value = ok;
            cmd.Parameters.Add("@Detail", SqlDbType.NVarChar, 1000).Value = detail.Length > 1000 ? detail[..1000] : detail;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> SetHikDeviceLocationDbAsync(int deviceId, int? locationId)
        {
            await using var conn = await Open();
            if (!await DeviceLocationSql.HasColumnAsync(conn)) return false;
            await using var cmd = new SqlCommand("UPDATE dbo.WN_HIK_Devices SET LocationId = @Loc WHERE Id = @Id;", conn);
            cmd.Parameters.Add("@Loc", SqlDbType.Int).Value = (object?)locationId ?? DBNull.Value;
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = deviceId;
            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<IEnumerable<(int DeviceId, string? RosterJson)>> GetHikDeviceSnapshotsAsync(string? location = null)
        {
            var shouldFilterLocation = !string.IsNullOrWhiteSpace(location)
                && !int.TryParse(location, out _)
                && !string.Equals(location, "all", StringComparison.OrdinalIgnoreCase);

            // Prefer the machines' real user lists, cached by the HIK sync engine (UserInfo incl. numOfFP/numOfFace).
            await using (var cacheConn = await Open())
            {
                var cacheSql = @"SELECT d.Id, dc.Users_snapshot
                                 FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
                                 LEFT JOIN dbo.WN_HIK_DevCache dc WITH (NOLOCK) ON dc.Device_id = d.Id"
                               + (shouldFilterLocation ? " WHERE d.Location = @Location" : "")
                               + " ORDER BY d.Id";
                await using var cacheCmd = new SqlCommand(cacheSql, cacheConn);
                if (shouldFilterLocation) cacheCmd.Parameters.AddWithValue("@Location", location);
                var cached = new List<(int, string?)>();
                await using (var cr = await cacheCmd.ExecuteReaderAsync())
                {
                    while (await cr.ReadAsync()) cached.Add((cr.GetInt32(0), cr.IsDBNull(1) ? null : cr.GetString(1)));
                }
                if (cached.Any(x => !string.IsNullOrWhiteSpace(x.Item2))) return cached;
            }

            await using var conn = await Open();
            var sql = @"SELECT 
                            d.Id AS device_id,
                            e.employee_no,
                            e.name,
                            e.card_no,
                            e.valid_begin,
                            e.valid_end,
                            e.status,
                            e.kind
                        FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
                        LEFT JOIN dbo.WN_HIK_AccessGrants g WITH (NOLOCK) ON g.device_id = d.Id
                        LEFT JOIN dbo.WN_HIK_Employees e WITH (NOLOCK) ON e.id = g.employee_id";
            if (shouldFilterLocation)
            {
                sql += " WHERE d.Location = @Location";
            }
            sql += " ORDER BY d.Id, e.employee_no";

            await using var cmd = new SqlCommand(sql, conn);
            if (shouldFilterLocation)
            {
                cmd.Parameters.AddWithValue("@Location", location);
            }

            var deviceMap = new Dictionary<int, List<object>>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var deviceId = r.GetInt32(r.GetOrdinal("device_id"));
                if (!deviceMap.ContainsKey(deviceId))
                {
                    deviceMap[deviceId] = new List<object>();
                }

                if (!r.IsDBNull(r.GetOrdinal("employee_no")))
                {
                    var empNo = r.GetString(r.GetOrdinal("employee_no"));
                    var name = r.IsDBNull(r.GetOrdinal("name")) ? "" : r.GetString(r.GetOrdinal("name"));
                    var cardNo = r.IsDBNull(r.GetOrdinal("card_no")) ? null : r.GetString(r.GetOrdinal("card_no"));
                    var validBegin = r.IsDBNull(r.GetOrdinal("valid_begin")) ? (DateTime?)null : r.GetDateTime(r.GetOrdinal("valid_begin"));
                    var validEnd = r.IsDBNull(r.GetOrdinal("valid_end")) ? (DateTime?)null : r.GetDateTime(r.GetOrdinal("valid_end"));
                    var status = r.IsDBNull(r.GetOrdinal("status")) ? "active" : r.GetString(r.GetOrdinal("status"));
                    var kind = r.IsDBNull(r.GetOrdinal("kind")) ? "normal" : r.GetString(r.GetOrdinal("kind"));

                    deviceMap[deviceId].Add(new
                    {
                        employeeNo = empNo,
                        name = name,
                        userType = kind == "admin" ? "admin" : "normal",
                        numOfCard = string.IsNullOrEmpty(cardNo) ? 0 : 1,
                        Valid = new
                        {
                            enable = status == "active",
                            beginTime = validBegin?.ToString("yyyy-MM-ddTHH:mm:ss"),
                            endTime = validEnd?.ToString("yyyy-MM-ddTHH:mm:ss")
                        }
                    });
                }
            }

            return deviceMap.Select(kv => (kv.Key, (string?)System.Text.Json.JsonSerializer.Serialize(kv.Value)));
        }

        public async Task<Dictionary<string, string>> GetHikCnicMapAsync()
        {
            await using var conn = await Open();
            var cnics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using var cmd = new SqlCommand(
                @"SELECT employee_no, name, cnic
                  FROM dbo.WN_HIK_Users WITH (NOLOCK)
                  WHERE employee_no IS NOT NULL AND cnic IS NOT NULL AND cnic <> ''", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var empNo = r.GetString(0);
                var name = r.IsDBNull(1) ? "" : r.GetString(1).Trim().ToLowerInvariant();
                cnics[$"{empNo}||{name}"] = r.GetString(2);
            }
            return cnics;
        }

        /// <summary>
        /// Active booked rooms per machine employee # - attendants enrolled from Attendants &amp; Access
        /// (WN_HIK_PersonMap â†’ WN_BookingAttendants â†’ WN_BookingDetails â†’ WN_Customers).
        /// </summary>
        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikBookedRoomsDbAsync()
        {
            await using var c = await Open();
            const string sql = @"
                SELECT DISTINCT
                    hpm.MachineID AS employee_no,
                    ISNULL(bd.SpaceName, N'') AS space,
                    bd.SpaceCode AS space_code,
                    bd.EndDateTime AS booking_end,
                    COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email, bd.CustomerEmail) AS customer
                FROM dbo.WN_HIK_PersonMap hpm WITH (NOLOCK)
                JOIN dbo.WN_BookingAttendants ba WITH (NOLOCK) ON ba.PersonId = hpm.PersonId
                JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId AND bd.IsDeleted = 0
                OUTER APPLY (SELECT TOP 1 Company, FirstName, LastName, Email FROM dbo.WN_Customers WITH (NOLOCK)
                             WHERE Code = bd.CustomerCode OR Email = bd.CustomerEmail) cu
                WHERE ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<Dictionary<string, string>> GetHikStaffTagMapDbAsync()
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(
                @"SELECT u.employee_no, t.Name
                  FROM dbo.WN_HIK_Users u WITH (NOLOCK)
                  JOIN dbo.WN_HIK_Tags t WITH (NOLOCK) ON t.Id = u.tag_id", c);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) map[r.GetString(0)] = r.GetString(1);
            return map;
        }

        public async Task<string?> GetHikDeviceSnapshotByIdAsync(int deviceId)
        {
            var snapshots = await GetHikDeviceSnapshotsAsync();
            var match = snapshots.FirstOrDefault(s => s.DeviceId == deviceId);
            return match.RosterJson;
        }

        public async Task<int> GetNextHikEmployeeNoAsync()
        {
            await using var conn = await Open();
            await using var cmd = new SqlCommand(
                @"SELECT MAX(n) FROM (
                    SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Employees WITH (NOLOCK)
                  ) t WHERE n IS NOT NULL AND n < 8500", conn);
            var max = await cmd.ExecuteScalarAsync();
            var next = (max is int m ? m : 999) + 1;
            return next;
        }

        // --- Hikvision Attendant Enrollment ---

        public async Task<HikAttendantContext?> GetHikAttendantContextDbAsync(int bookingDetailId, int personId)
        {
            return (await GetHikAttendantContextsDbAsync(bookingDetailId, personId)).FirstOrDefault();
        }

        /// <summary>
        /// Active attendants of a booking (or one person) with the booking window, room, current access flag
        /// (WN_AccessStatus) and machine employee # (WN_HIK_PersonMap, null if never enrolled).
        /// </summary>
        public async Task<IEnumerable<HikAttendantContext>> GetHikAttendantContextsDbAsync(int? bookingDetailId, int? personId)
        {
            await using var c = await Open();
            const string sqlTemplate = @"
                SELECT
                    p.PersonId,
                    ba.BookingDetailId,
                    p.Name,
                    p.Email,
                    p.IdType,
                    p.IdNumber,
                    bd.StartDateTime,
                    bd.EndDateTime,
                    bd.SpaceCode,
                    bd.SpaceName,
                    bd.SpaceCategory,
                    spt.SpaceTypeName,
                    spt.SpaceTypeCategory,
                    bd.BookingGuid,
                    ISNULL(acc.IsEnabled, 1) AS IsEnabled,
                    hpm.MachineID AS EmployeeNo,
                    CASE WHEN EXISTS (
                        SELECT 1 FROM dbo.WN_HIK_BookingAccessSuspensions sus WITH (NOLOCK)
                        JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = sus.BookingId
                        WHERE bk.IdGUID = bd.BookingGuid AND sus.ResolvedAt IS NULL
                          AND (sus.OverrideUntil IS NULL OR sus.OverrideUntil < CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
                    ) THEN 1 ELSE 0 END AS IsSuspended
                FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ba.PersonId
                JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
                LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
                LEFT JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
                -- The booked space's type (a shared space has no room machine: enrolment uses the entrance machines). A room of a multi-room booking uses its own detail's space.
                OUTER APPLY (SELECT TOP 1 st.Name AS SpaceTypeName, sc.Label AS SpaceTypeCategory
                             FROM dbo.WN_Bookings b WITH (NOLOCK)
                             JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = {room}
                             JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = sp.SpaceTypeId
                             LEFT JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                             WHERE b.IdGUID = bd.BookingGuid) spt
                WHERE (@BookingDetailId IS NULL OR ba.BookingDetailId = @BookingDetailId)
                  AND (@PersonId IS NULL OR ba.PersonId = @PersonId)
                  AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE));";
            var room = await BookingRoomsRepository.HasRoomColumnsAsync(c) ? "COALESCE(bd.SpaceId, b.SpaceId)" : "b.SpaceId";
            var sql = sqlTemplate.Replace("{room}", room);
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@BookingDetailId", SqlDbType.Int).Value = (object?)bookingDetailId ?? DBNull.Value;
            cmd.Parameters.Add("@PersonId", SqlDbType.Int).Value = (object?)personId ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();

            var list = new List<HikAttendantContext>();
            foreach (var row in await ReadAll(r))
            {
                list.Add(new HikAttendantContext
                {
                    PersonId = Convert.ToInt32(row["PersonId"]),
                    BookingDetailId = Convert.ToInt32(row["BookingDetailId"]),
                    Name = Convert.ToString(row["Name"]) ?? "",
                    Email = Convert.ToString(row["Email"]),
                    IdType = Convert.ToString(row["IdType"]) ?? "",
                    IdNumber = Convert.ToString(row["IdNumber"]) ?? "",
                    StartDateTime = row["StartDateTime"] is DateTime s ? s : null,
                    EndDateTime = row["EndDateTime"] is DateTime e ? e : null,
                    SpaceCode = Convert.ToString(row["SpaceCode"]),
                    SpaceName = Convert.ToString(row["SpaceName"]),
                    SpaceCategory = row["SpaceCategory"] == null ? null : Convert.ToString(row["SpaceCategory"]),
                    SpaceTypeName = row["SpaceTypeName"] == null ? null : Convert.ToString(row["SpaceTypeName"]),
                    SpaceTypeCategory = row["SpaceTypeCategory"] == null ? null : Convert.ToString(row["SpaceTypeCategory"]),
                    BookingGuid = row["BookingGuid"] is Guid g ? g : null,
                    IsEnabled = row["IsEnabled"] == null || Convert.ToBoolean(row["IsEnabled"]),
                    EmployeeNo = Convert.ToString(row["EmployeeNo"]),
                    IsSuspended = row["IsSuspended"] != null && Convert.ToInt32(row["IsSuspended"]) == 1
                });
            }
            return list;
        }

        /// <summary>
        /// Returns the terminal employee # for a WorkNest person, allocating the next free member number
        /// (below 8500, same range as the HIK dashboard) on first use. Serialised with an app lock.
        /// </summary>
        public async Task<string> GetOrCreateHikEmployeeNoDbAsync(int personId, int floor = 0)
        {
            await using var c = await Open();
            const string sql = @"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                EXEC sp_getapplock @Resource = 'WN_HIK_PersonMap_Allocate', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;

                DECLARE @emp NVARCHAR(32) = (SELECT MachineID FROM dbo.WN_HIK_PersonMap WHERE PersonId = @PersonId);
                IF @emp IS NULL
                BEGIN
                    DECLARE @max INT = CASE WHEN @Floor > 999 AND @Floor < 8500 THEN @Floor ELSE 999 END;
                    SELECT @max = CASE WHEN MAX(n) > @max THEN MAX(n) ELSE @max END
                    FROM (SELECT TRY_CAST(MachineID AS INT) AS n FROM dbo.WN_HIK_PersonMap) t WHERE n < 8500;

                    IF OBJECT_ID('dbo.WN_HIK_Employees') IS NOT NULL
                        EXEC sp_executesql N'SELECT @m = CASE WHEN MAX(n) > @m THEN MAX(n) ELSE @m END FROM (SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Employees) t WHERE n < 8500',
                            N'@m INT OUTPUT', @m = @max OUTPUT;
                    IF OBJECT_ID('dbo.WN_HIK_Users') IS NOT NULL
                        EXEC sp_executesql N'SELECT @m = CASE WHEN MAX(n) > @m THEN MAX(n) ELSE @m END FROM (SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Users) t WHERE n < 8500',
                            N'@m INT OUTPUT', @m = @max OUTPUT;
                    IF OBJECT_ID('dbo.WN_HIK_Settings') IS NOT NULL
                        EXEC sp_executesql N'SELECT @m = CASE WHEN MAX(n) > @m THEN MAX(n) ELSE @m END FROM (SELECT TRY_CAST([value] AS INT) AS n FROM dbo.WN_HIK_Settings WHERE [key] = ''max_member_no'') t WHERE n < 8500',
                            N'@m INT OUTPUT', @m = @max OUTPUT;

                    IF @max + 1 >= 8500 THROW 50001, 'Machine ID range (1000-8499) is full.', 1;
                    SET @emp = CAST(@max + 1 AS NVARCHAR(32));
                    INSERT INTO dbo.WN_HIK_PersonMap (PersonId, MachineID) VALUES (@PersonId, @emp);
                END

                COMMIT;
                SELECT @emp;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@PersonId", personId);
            cmd.Parameters.AddWithValue("@Floor", floor);
            var result = await cmd.ExecuteScalarAsync();
            return Convert.ToString(result) ?? throw new InvalidOperationException("Could not allocate a Hikvision employee number.");
        }

        /// <summary>
        /// Gives a person a new Machine ID above @Floor (only WN_HIK_PersonMap, WorkNest's own table, is written).
        /// Used when a freshly allocated number turns out to be taken on a machine.
        /// </summary>
        public async Task<string> ReallocateHikEmployeeNoDbAsync(int personId, int floor)
        {
            await using (var c = await Open())
            await using (var del = new SqlCommand("DELETE FROM dbo.WN_HIK_PersonMap WHERE PersonId = @PersonId;", c))
            {
                del.Parameters.AddWithValue("@PersonId", personId);
                await del.ExecuteNonQueryAsync();
            }
            return await GetOrCreateHikEmployeeNoDbAsync(personId, floor);
        }

        /// <summary>Devices that still have queued ops (any kind) for this machine user - read only.</summary>
        public async Task<HashSet<int>> GetHikPendingOpDeviceIdsForEmployeeDbAsync(string employeeNo)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("SELECT DISTINCT device_id FROM dbo.WN_HIK_PendingOps WITH (NOLOCK) WHERE employee_no = @Emp;", c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            var ids = new HashSet<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        public async Task<IEnumerable<HikDeviceConnection>> GetHikDeviceConnectionsDbAsync(IEnumerable<int> deviceIds)
        {
            var ids = deviceIds.Distinct().ToList();
            if (ids.Count == 0) return Enumerable.Empty<HikDeviceConnection>();

            await using var c = await Open();
            var names = ids.Select((_, i) => "@Id" + i).ToList();
            var sql = $@"
                SELECT Id, Device_Name, Host, Host2, Port, Use_https, Username, Password, Online, Code
                FROM dbo.WN_HIK_Devices WITH (NOLOCK)
                WHERE Id IN ({string.Join(",", names)});";
            await using var cmd = new SqlCommand(sql, c);
            for (var i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue(names[i], ids[i]);

            var list = new List<HikDeviceConnection>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var row = ToDict(r);
                list.Add(new HikDeviceConnection
                {
                    Id = Convert.ToInt32(row["Id"]),
                    Name = Convert.ToString(row["Device_Name"]) ?? "",
                    Host = Convert.ToString(row["Host"]) ?? "",
                    Host2 = Convert.ToString(row["Host2"]),
                    Port = row["Port"] != null ? Convert.ToInt32(row["Port"]) : 80,
                    UseHttps = row["Use_https"] != null && Convert.ToBoolean(row["Use_https"]),
                    Username = Convert.ToString(row["Username"]) ?? "",
                    Password = Convert.ToString(row["Password"]) ?? "",
                    Online = row["Online"] != null && Convert.ToBoolean(row["Online"]),
                    Code = Convert.ToString(row["Code"])
                });
            }
            return list;
        }

        public async Task<string?> GetHikPendingOpPayloadDbAsync(int deviceId, string op, string employeeNo)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT TOP 1 payload FROM dbo.WN_HIK_PendingOps WITH (NOLOCK)
                WHERE device_id = @DeviceId AND op = @Op AND ISNULL(employee_no, '') = @Emp
                ORDER BY id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@DeviceId", deviceId);
            cmd.Parameters.AddWithValue("@Op", op);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            var result = await cmd.ExecuteScalarAsync();
            return result is string json ? json : null;
        }

        /// <summary>
        /// Queue an op for an offline machine. Same semantics as HIK queueOp(): one row per device + op + employee,
        /// replaced on re-queue, and a 'queued:op' line in WN_HIK_SyncLog.
        /// </summary>
        public async Task QueueHikPendingOpDbAsync(int deviceId, string op, string employeeNo, string payloadJson)
        {
            await using var c = await Open();
            const string sql = @"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                DELETE FROM dbo.WN_HIK_PendingOps WHERE device_id = @DeviceId AND op = @Op AND ISNULL(employee_no, '') = @Emp;
                INSERT INTO dbo.WN_HIK_PendingOps (device_id, op, employee_no, payload) VALUES (@DeviceId, @Op, @Emp, @Payload);
                IF OBJECT_ID('dbo.WN_HIK_SyncLog', 'U') IS NOT NULL
                    INSERT INTO dbo.WN_HIK_SyncLog (Employee_id, Device_id, Action, Ok, Detail)
                    VALUES (NULL, @DeviceId, CONCAT('queued:', @Op), 1, CONCAT('{""employee_no"":""', @Emp, '"",""source"":""worknest""}'));
                COMMIT;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@DeviceId", deviceId);
            cmd.Parameters.AddWithValue("@Op", op);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            cmd.Parameters.AddWithValue("@Payload", payloadJson);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteHikPersonRecordsDbAsync(string employeeNo)
        {
            await using var c = await Open();
            const string sql = @"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                DELETE FROM dbo.WN_HIK_FpVault WHERE employee_no = @Emp;
                DELETE FROM dbo.WN_HIK_FaceVault WHERE employee_no = @Emp;
                DELETE FROM dbo.WN_HIK_Users WHERE employee_no = @Emp;
                -- The synced grants (WN_HIK_AccessGrants.employee_id = WN_HIK_Employees.id) and the person -> employee # link.
                -- Queued delete-user ops carry the employee # themselves, so they still replay without the PersonMap row.
                DELETE g FROM dbo.WN_HIK_AccessGrants g
                WHERE g.employee_id IN (SELECT e.id FROM dbo.WN_HIK_Employees e WITH (NOLOCK) WHERE e.employee_no = @Emp);
                DELETE FROM dbo.WN_HIK_PersonMap WHERE MachineID = @Emp;
                COMMIT;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<HashSet<int>> GetPeopleOnOtherActiveBookingsDbAsync(int bookingId, IReadOnlyCollection<int> personIds)
        {
            var result = new HashSet<int>();
            var ids = personIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return result;
            string list = string.Join(",", ids.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));   // ints only
            await using var c = await Open();
            string sql = $@"
                DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
                SELECT DISTINCT ba.PersonId
                FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
                JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                WHERE ba.PersonId IN ({list})
                  AND b.Id <> @BookingId AND b.IsDeleted = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
                  AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) >= @Today)
                  AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= @Today);";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) result.Add(r.GetInt32(0));
            return result;
        }

        // --- dbo.OrderStatus (status lookup by description) ---

        public async Task<IReadOnlyDictionary<int, string>> GetOrderStatusesDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_OrderStatus_GetList", c);
            var map = new Dictionary<int, string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) map[Convert.ToInt32(r.GetValue(0))] = r.IsDBNull(1) ? "" : Convert.ToString(r.GetValue(1)) ?? "";
            return map;
        }

        // --- Challan Validity Extension (existing WN_Challan_* procedures) ---

        public async Task<IDictionary<string, object?>?> SearchChallanDbAsync(string query)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Challan_Search", c);
            cmd.Parameters.Add("@Query", SqlDbType.NVarChar, 100).Value = query;
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        /// <summary>Returns the procedure's validation message (RAISERROR) as an error instead of throwing.</summary>
        public async Task<(bool Ok, string? Error)> ExtendBookingDbAsync(int bookingId, DateTime newEndDate, string updatedBy, string? remarks)
        {
            try
            {
                await using var c = await Open();
                // Also here, not only in the procedure: before MRQ_80 it does not see a space held as an extra room of a several-room booking.
                if (await SpaceHoldCheck.ForExtensionAsync(c, bookingId, newEndDate) is string taken)
                    return (false, $"{taken} is already booked for another customer in the added period.");
                await using var cmd = SP("dbo.WN_Bookings_Extend", c);
                cmd.Parameters.AddWithValue("@BookingId", bookingId);
                cmd.Parameters.Add("@NewEndDate", SqlDbType.Date).Value = newEndDate.Date;
                cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value = updatedBy;
                cmd.Parameters.Add("@Remarks", SqlDbType.NVarChar, 500).Value = (object?)remarks ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync();
                return (true, null);
            }
            catch (SqlException ex) when (ex.Class == 16)
            {
                return (false, ex.Message); // e.g. "New end date must be after the current end date."
            }
        }

        /// <summary>Returns the procedure's validation message (RAISERROR) as an error instead of throwing.</summary>
        public async Task<(bool Ok, string? Error)> ExtendChallanValidityDbAsync(int bookingId, DateTime newExpiryDate, string updatedBy, string? remarks)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Challan_ExtendValidity", c);
                cmd.Parameters.AddWithValue("@BookingId", bookingId);
                cmd.Parameters.Add("@NewExpiryDate", SqlDbType.Date).Value = newExpiryDate.Date;
                cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value = updatedBy;
                cmd.Parameters.Add("@Remarks", SqlDbType.NVarChar, 500).Value = (object?)remarks ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync();
                return (true, null);
            }
            catch (SqlException ex) when (ex.Class == 16)
            {
                return (false, ex.Message); // e.g. "New expiry date must be after the current expiry date."
            }
        }

        // --- Hikvision challan-based access suspension (WN_HIK_AccessSuspension_* SPs) ---

        public async Task<IEnumerable<HikAccessSuspensionChange>> RunHikAccessSuspensionDbAsync(DateTime? today = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_AccessSuspension_Run", c);
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = (today ?? _clock.Today).Date; // business (Pakistan) date
            var list = new List<HikAccessSuspensionChange>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var row = ToDict(r);
                list.Add(new HikAccessSuspensionChange
                {
                    SuspensionId = Convert.ToInt32(row["SuspensionId"]),
                    BookingId = Convert.ToInt32(row["BookingId"]),
                    ShouldBlock = row["ShouldBlock"] != null && Convert.ToBoolean(row["ShouldBlock"])
                });
            }
            return list;
        }

        public async Task SetHikAccessSuspensionAppliedDbAsync(int suspensionId, bool machinesBlocked)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_AccessSuspension_SetApplied", c);
            cmd.Parameters.AddWithValue("@SuspensionId", suspensionId);
            cmd.Parameters.AddWithValue("@MachinesBlocked", machinesBlocked);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IDictionary<string, object?>?> GetHikAccessSuspensionByBookingDetailDbAsync(int bookingDetailId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_AccessSuspension_GetByBookingDetail", c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        /// <summary>
        /// Dashboard overview (read-only): [0] machine / queued-operation counts,
        /// [1] open suspensions of bookings that are still running.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetHikAccessOverviewDbAsync(IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            var devLoc = DeviceLocationSql.Filter(await DeviceLocationSql.HasColumnAsync(c), "hd", locationIds);
            // Machines are shared by the building, so they stay unfiltered; suspended bookings follow the location.
            // Location ids are ints from the caller's claims, never user text.
            var ids = locationIds?.Distinct().ToList();
            var locFilter = ids is null ? "" :
                $"AND EXISTS (SELECT 1 FROM dbo.WN_Spaces sp WITH (NOLOCK) WHERE sp.Id = b.SpaceId AND sp.LocationId IN ({(ids.Count == 0 ? "-1" : string.Join(",", ids))}))";
            var sql = $@"
                DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
                SELECT
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE 1 = 1{devLoc}) AS Devices,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 1{devLoc}) AS DevicesOnline,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) JOIN dbo.WN_HIK_Devices hd WITH (NOLOCK) ON hd.Id = po.device_id WHERE 1 = 1{devLoc}) AS PendingOps,
                    (SELECT COUNT(DISTINCT po.device_id) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) JOIN dbo.WN_HIK_Devices hd WITH (NOLOCK) ON hd.Id = po.device_id WHERE 1 = 1{devLoc}) AS PendingOpsDevices;

                SELECT
                    s.Id AS SuspensionId, s.BookingId, s.Reason, s.SuspendedAt, s.OverrideUntil,
                    bd.BookingDetailId, bd.SpaceName, bd.SpaceCode, bd.SpaceCount, bd.BookingEnd,
                    COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email, bd.CustomerEmail) AS Customer,
                    ppl.EnrolledPeople,
                    ovr.CreatedByEmail AS OverrideByEmail, ovr.Reason AS OverrideReason
                FROM dbo.WN_HIK_BookingAccessSuspensions s WITH (NOLOCK)
                JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = s.BookingId
                CROSS APPLY (SELECT MIN(d.Id) AS BookingDetailId, MIN(d.SpaceName) AS SpaceName, MIN(d.SpaceCode) AS SpaceCode,
                                    COUNT(*) AS SpaceCount, MAX(d.EndDateTime) AS BookingEnd,
                                    MIN(d.CustomerCode) AS CustomerCode, MIN(d.CustomerEmail) AS CustomerEmail
                               FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                              WHERE d.BookingGuid = b.IdGUID AND d.IsDeleted = 0) bd
                OUTER APPLY (SELECT TOP 1 Company, FirstName, LastName, Email FROM dbo.WN_Customers WITH (NOLOCK)
                             WHERE Code = bd.CustomerCode OR Email = bd.CustomerEmail) cu
                OUTER APPLY (SELECT COUNT(DISTINCT ba.PersonId) AS EnrolledPeople
                               FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                               JOIN dbo.WN_BookingDetails d2 WITH (NOLOCK) ON d2.Id = ba.BookingDetailId AND d2.IsDeleted = 0
                               JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
                              WHERE d2.BookingGuid = b.IdGUID
                                AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= @Today)) ppl
                OUTER APPLY (SELECT TOP 1 o.CreatedByEmail, o.Reason FROM dbo.WN_HIK_BookingAccessOverrides o WITH (NOLOCK)
                              WHERE o.SuspensionId = s.Id ORDER BY o.Id DESC) ovr
                WHERE s.ResolvedAt IS NULL
                  AND ISNULL(b.IsDeleted, 0) = 0
                  AND b.BookingStatusId NOT IN (3, 4, 6, 86) -- rejected / old cancelled / no show / cancelled
                  AND bd.BookingDetailId IS NOT NULL
                  AND bd.BookingEnd >= @Today   -- booking still running
                  {locFilter}
                ORDER BY CASE WHEN s.OverrideUntil >= @Today THEN 1 ELSE 0 END, ppl.EnrolledPeople DESC, s.SuspendedAt DESC;";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        public async Task<(int? SuspensionId, int? BookingId)> ExtendHikAccessSuspensionDbAsync(int bookingDetailId, DateTime overrideUntil, string reason, int? createdById, string? createdByEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_AccessSuspension_Extend", c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            cmd.Parameters.Add("@OverrideUntil", SqlDbType.Date).Value = overrideUntil.Date;
            cmd.Parameters.AddWithValue("@Reason", reason);
            cmd.Parameters.Add("@CreatedById", SqlDbType.Int).Value = (object?)createdById ?? DBNull.Value;
            cmd.Parameters.Add("@CreatedByEmail", SqlDbType.NVarChar, 200).Value = (object?)createdByEmail ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (null, null);
            var row = ToDict(r);
            return (row["SuspensionId"] != null ? Convert.ToInt32(row["SuspensionId"]) : null,
                    row["BookingId"] != null ? Convert.ToInt32(row["BookingId"]) : null);
        }

        /// <summary>
        /// Challans of the booking behind a booked space - read only.
        /// Result sets: [0] booking (Id, ChallanNumber, ValidityDate), [1] invoices (void = 5 excluded),
        /// [2] booking challans (WN_Challans + amounts from WN_vw_BookingSummary + voucher status from WN_Payments).
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetBookingChallansByBookingDetailDbAsync(int bookingDetailId)
        {
            await using var c = await Open();
            string source = await InvoiceCoverageSql.SourceAsync(c);   // combined invoice (CMB_02): by booking through the view
            string sql = $@"
                DECLARE @BookingId INT = (
                    SELECT TOP 1 b.Id
                    FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
                    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                    WHERE bd.Id = @BookingDetailId);

                SELECT b.Id AS BookingId, b.ChallanNumber, b.ValidityDate
                FROM dbo.WN_Bookings b WITH (NOLOCK)
                WHERE b.Id = @BookingId;

                SELECT i.Id, i.InvoiceNumber, i.InvoiceTypeId, i.IssuedOn, i.DueOn,
                       i.BillingPeriodStart, i.BillingPeriodEnd,
                       ISNULL(i.GrandTotal, 0) AS GrandTotal, ISNULL(i.PaidTotal, 0) AS PaidTotal, i.StatusId
                FROM {source} i WITH (NOLOCK)
                WHERE i.BookingId = @BookingId AND ISNULL(i.StatusId, 0) <> 5
                  AND ISNULL(i.StatusId, 0) <> 40
                  AND ISNULL(i.StatusId, 0) NOT IN (SELECT Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) IN ('Cancelled', 'Delete', 'Deleted'))
                ORDER BY i.IssuedOn DESC, i.Id DESC;

                SELECT c.Id, c.ChallanNumber, c.IssuedOn, c.ValidUntil, c.StatusId AS ChallanStatusId,
                       (SELECT bk.ValidityDate FROM dbo.WN_Bookings bk WITH (NOLOCK) WHERE bk.Id = c.BookingId) AS BookingValidityDate,
                       v.CurrentCycleAmount, v.TotalContractAmount, v.TotalPaidAmount, v.BalanceLeft,
                       p.StatusId AS PaymentStatusId, p.Amount AS VoucherAmount
                FROM dbo.WN_Challans c WITH (NOLOCK)
                LEFT JOIN dbo.WN_vw_BookingSummary v WITH (NOLOCK) ON v.BookingId = c.BookingId
                OUTER APPLY (SELECT TOP 1 pay.StatusId, pay.Amount
                             FROM dbo.WN_Payments pay WITH (NOLOCK)
                             WHERE pay.TransactionRef = c.ChallanNumber -- the challan's own voucher only
                             ORDER BY pay.Id DESC) p
                WHERE c.BookingId = @BookingId
                ORDER BY c.CreatedOn DESC, c.Id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingDetailId", bookingDetailId);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>Booked spaces (WN_BookingDetails) of a booking - read only.</summary>
        public async Task<IEnumerable<int>> GetBookingDetailIdsForBookingDbAsync(int bookingId)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT bd.Id
                FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
                JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
                WHERE b.Id = @BookingId;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@BookingId", bookingId);
            var ids = new List<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        // --- Hikvision Staff (janitors, office boys, ... - tagged machine users without a booking) ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikStaffDbAsync(string? employeeNo = null)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT u.employee_no, u.name, u.cnic, u.tag_id, t.Name AS tag,
                       (SELECT COUNT(1) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) WHERE po.employee_no = u.employee_no) AS pending_ops
                FROM dbo.WN_HIK_Users u WITH (NOLOCK)
                LEFT JOIN dbo.WN_HIK_Tags t WITH (NOLOCK) ON t.Id = u.tag_id
                WHERE u.tag_id IS NOT NULL AND (@Emp IS NULL OR u.employee_no = @Emp)
                ORDER BY u.name;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Emp", SqlDbType.NVarChar, 32).Value = string.IsNullOrWhiteSpace(employeeNo) ? DBNull.Value : employeeNo.Trim();
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikTagsDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_Tags_GetActive", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        /// <summary>Adds a job tag (or re-activates an inactive one with the same name); returns its Id.</summary>
        public async Task<int> AddHikTagDbAsync(string name)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_Tags_Upsert", c);
            cmd.Parameters.AddWithValue("@Name", name.Trim());
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        /// <summary>
        /// Allocates the next free member employee # (same range and lock as attendants) and records the
        /// staff member in WN_HIK_Users (CNIC + tag) - the HIK sync keeps that row across its rebuilds.
        /// </summary>
        public async Task<string> CreateHikStaffDbAsync(string name, string cnic, int? tagId, int floor = 0)
        {
            await using var c = await Open();
            const string sql = @"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                EXEC sp_getapplock @Resource = 'WN_HIK_PersonMap_Allocate', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;

                DECLARE @max INT = CASE WHEN @Floor > 999 AND @Floor < 8500 THEN @Floor ELSE 999 END;
                SELECT @max = CASE WHEN MAX(n) > @max THEN MAX(n) ELSE @max END
                FROM (SELECT TRY_CAST(MachineID AS INT) AS n FROM dbo.WN_HIK_PersonMap) t WHERE n < 8500;
                SELECT @max = CASE WHEN MAX(n) > @max THEN MAX(n) ELSE @max END
                FROM (SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Users) t WHERE n < 8500;
                IF OBJECT_ID('dbo.WN_HIK_Employees') IS NOT NULL
                    EXEC sp_executesql N'SELECT @m = CASE WHEN MAX(n) > @m THEN MAX(n) ELSE @m END FROM (SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Employees) t WHERE n < 8500',
                        N'@m INT OUTPUT', @m = @max OUTPUT;
                IF OBJECT_ID('dbo.WN_HIK_Settings') IS NOT NULL
                    EXEC sp_executesql N'SELECT @m = CASE WHEN MAX(n) > @m THEN MAX(n) ELSE @m END FROM (SELECT TRY_CAST([value] AS INT) AS n FROM dbo.WN_HIK_Settings WHERE [key] = ''max_member_no'') t WHERE n < 8500',
                        N'@m INT OUTPUT', @m = @max OUTPUT;

                IF @max + 1 >= 8500 THROW 50001, 'Machine ID range (1000-8499) is full.', 1;
                DECLARE @emp NVARCHAR(32) = CAST(@max + 1 AS NVARCHAR(32));
                INSERT INTO dbo.WN_HIK_Users (employee_no, name, cnic, tag_id, machines, machine_count)
                VALUES (@emp, @Name, @Cnic, @TagId, '[]', 0);

                COMMIT;
                SELECT @emp;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Name", name.Trim());
            cmd.Parameters.AddWithValue("@Cnic", cnic);
            cmd.Parameters.Add("@TagId", SqlDbType.Int).Value = (object?)tagId ?? DBNull.Value;
            cmd.Parameters.AddWithValue("@Floor", floor);
            return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? throw new InvalidOperationException("Could not allocate an employee number.");
        }

        public async Task DeleteHikStaffDbAsync(string employeeNo)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("DELETE FROM dbo.WN_HIK_Users WHERE employee_no = @Emp AND tag_id IS NOT NULL;", c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Per-device user rosters as cached by the HIK sync engine (WN_HIK_DevCache.Users_snapshot).</summary>
        public async Task<IEnumerable<(int DeviceId, string? UsersJson)>> GetHikDevCacheSnapshotsDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_DevCache_GetSnapshots", c);
            var list = new List<(int, string?)>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add((r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1)));
            return list;
        }

        public async Task<IEnumerable<int>> GetHikPendingOpDeviceIdsDbAsync(string employeeNo)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_PendingOps_GetGrantDeviceIds", c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            var ids = new List<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        /// <summary>
        /// All machines in an Entrance group (group name starting with "Entrance", as the HIK dashboard treats them).
        /// </summary>
        public async Task<IEnumerable<int>> GetHikEntranceDeviceIdsDbAsync()
        {
            await using var c = await Open();
            const string sql = @"
                SELECT d.Id
                FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
                JOIN dbo.WN_HIK_Groups g WITH (NOLOCK) ON g.Id = d.Group_id
                WHERE g.Name LIKE N'Entrance%';";
            await using var cmd = new SqlCommand(sql, c);
            var ids = new List<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        // --- Hikvision Access Dashboard / Activity Log / Analytics (read-only) ---

        // Denied codes used when WN_HIK_EventCategories has no row for an event code.
        private const string HikDeniedFallbackSql = "CASE WHEN e.access_event IN (9, 23, 39, 76, 112) THEN 1 ELSE 0 END";

        private static async Task<List<List<IDictionary<string, object?>>>> ReadResultSets(SqlDataReader r)
        {
            var sets = new List<List<IDictionary<string, object?>>>();
            do { sets.Add(await ReadAll(r)); } while (await r.NextResultAsync());
            return sets;
        }

        public async Task<IDictionary<string, object?>> GetHikAccessStatsDbAsync(IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            // Location-bound callers: machines of their locations (+ unassigned), scans on those machines,
            // members / grants with access on those machines.
            var hasLoc = await DeviceLocationSql.HasColumnAsync(c);
            var devLoc = DeviceLocationSql.Filter(hasLoc, "hd", locationIds);
            var evDev = DeviceLocationSql.DeviceIdIn(hasLoc, "device_id", locationIds);
            var evDevE = DeviceLocationSql.DeviceIdIn(hasLoc, "e.device_id", locationIds);
            var grDev = DeviceLocationSql.DeviceIdIn(hasLoc, "device_id", locationIds);
            var mem = DeviceLocationSql.MemberIn(hasLoc, "em.id", locationIds);
            var sql = $@"
                DECLARE @Today DATETIME2(0) = CAST(CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) AS DATETIME2(0));
                DECLARE @Tomorrow DATETIME2(0) = DATEADD(day, 1, @Today);
                DECLARE @Yesterday DATETIME2(0) = DATEADD(day, -1, @Today);
                SELECT
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE 1 = 1{devLoc}) AS devices,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 1{devLoc}) AS devicesOnline,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.status = 'active'{mem}) AS activeMembers,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.status = 'expired'{mem}) AS expiredMembers,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.kind = 'card'{mem}) AS cards,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_AccessGrants WITH (NOLOCK) WHERE sync_state IN ('pending', 'error', 'removing'){grDev}) AS pendingSync,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Events WITH (NOLOCK) WHERE event_time >= @Today AND event_time < @Tomorrow{evDev}) AS todayScans,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Events WITH (NOLOCK) WHERE event_time >= @Yesterday AND event_time < @Today{evDev}) AS yesterdayScans,
                    (SELECT COUNT(DISTINCT employee_no) FROM dbo.WN_HIK_Events WITH (NOLOCK)
                        WHERE event_time >= @Today AND event_time < @Tomorrow AND employee_no IS NOT NULL AND employee_no <> ''{evDev}) AS uniqueToday,
                    (SELECT COUNT(*) FROM dbo.WN_HIK_Events e WITH (NOLOCK)
                        LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
                        WHERE e.event_time >= @Today AND e.event_time < @Tomorrow{evDevE}
                          AND COALESCE(CAST(ec.Is_denied AS INT), {HikDeniedFallbackSql}) = 1) AS deniedToday;";
            await using var cmd = new SqlCommand(sql, c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikAccessEventsDbAsync(DateTime? from, DateTime? to, int? deviceId, string? employeeNo, string? name, int limit, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            var evDevE = DeviceLocationSql.DeviceIdIn(await DeviceLocationSql.HasColumnAsync(c), "e.device_id", locationIds);
            var sql = $@"
                SELECT TOP (@Limit)
                    e.id,
                    e.device_id,
                    e.device_name,
                    e.employee_no,
                    e.name,
                    e.card_no,
                    e.access_event,
                    e.event_time,
                    COALESCE(ec.Label, e.access_event_details) AS label,
                    COALESCE(CAST(ec.Is_denied AS INT), {HikDeniedFallbackSql}) AS is_denied
                FROM dbo.WN_HIK_Events e WITH (NOLOCK)
                LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
                WHERE (@From IS NULL OR e.event_time >= @From)
                  AND (@To IS NULL OR e.event_time < @To)
                  AND (@DeviceId IS NULL OR e.device_id = @DeviceId){evDevE}
                  AND ((@Emp IS NULL AND @Name IS NULL)
                       OR (@Emp IS NOT NULL AND e.employee_no = @Emp)
                       OR (@Emp IS NULL AND e.name = @Name))
                ORDER BY e.event_time DESC, e.id DESC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = (object?)from ?? DBNull.Value;
            cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = (object?)to ?? DBNull.Value;
            cmd.Parameters.Add("@DeviceId", SqlDbType.Int).Value = (object?)deviceId ?? DBNull.Value;
            cmd.Parameters.Add("@Emp", SqlDbType.NVarChar, 32).Value = string.IsNullOrWhiteSpace(employeeNo) ? DBNull.Value : employeeNo.Trim();
            cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 128).Value = string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim();
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikSyncActivityDbAsync(int limit)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_HIK_Activity_Recent", c);
            cmd.Parameters.AddWithValue("@limit", limit);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetHikExpiringDbAsync(int days, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            var devLocD = DeviceLocationSql.Filter(await DeviceLocationSql.HasColumnAsync(c), "d", locationIds);
            var sql = $@"
                SELECT e.employee_no, e.name, e.valid_end, d.Device_Name AS device
                FROM dbo.WN_HIK_Employees e WITH (NOLOCK)
                JOIN dbo.WN_HIK_AccessGrants g WITH (NOLOCK) ON g.employee_id = e.id
                JOIN dbo.WN_HIK_Devices d WITH (NOLOCK) ON d.Id = g.device_id
                WHERE e.valid_end IS NOT NULL AND e.valid_end <= DATEADD(day, @Days, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0))){devLocD}
                ORDER BY e.valid_end ASC;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Days", days);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        /// <summary>
        /// Result sets: [0] hourly, [1] doors, [2] top users, [3] totals + method split, [4] daily.
        /// Range is [from, to) on the terminal's local event_time.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetHikAccessAnalyticsDbAsync(DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            var hasLocA = await DeviceLocationSql.HasColumnAsync(c);
            var evDevA = DeviceLocationSql.DeviceIdIn(hasLocA, "device_id", locationIds);
            var evDevAE = DeviceLocationSql.DeviceIdIn(hasLocA, "e.device_id", locationIds);
            var sql = $@"
                SELECT DATEPART(hour, event_time) AS hr, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE event_time >= @From AND event_time < @To{evDevA}
                GROUP BY DATEPART(hour, event_time);

                SELECT device_name AS name, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE event_time >= @From AND event_time < @To{evDevA} AND device_name IS NOT NULL
                GROUP BY device_name
                ORDER BY cnt DESC;

                SELECT TOP 10 employee_no, name, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE event_time >= @From AND event_time < @To{evDevA}
                  AND ((employee_no IS NOT NULL AND employee_no <> '') OR (name IS NOT NULL AND name <> ''))
                GROUP BY employee_no, name
                ORDER BY cnt DESC;

                SELECT
                    COUNT(*) AS total,
                    COUNT(DISTINCT NULLIF(e.employee_no, '')) AS uniquePeople,
                    SUM(CASE WHEN COALESCE(CAST(ec.Is_denied AS INT), {HikDeniedFallbackSql}) = 1 THEN 1 ELSE 0 END) AS denied,
                    SUM(CASE WHEN e.access_event IN (38, 39) THEN 1 ELSE 0 END) AS fingerprint,
                    SUM(CASE WHEN e.access_event IN (75, 76, 104) THEN 1 ELSE 0 END) AS face,
                    SUM(CASE WHEN e.access_event NOT IN (38, 39, 75, 76, 104) AND NULLIF(e.card_no, '') IS NOT NULL THEN 1 ELSE 0 END) AS card,
                    SUM(CASE WHEN NULLIF(e.card_no, '') IS NULL AND (e.access_event BETWEEN 21 AND 26 OR e.access_event = 31) THEN 1 ELSE 0 END) AS door
                FROM dbo.WN_HIK_Events e WITH (NOLOCK)
                LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
                WHERE e.event_time >= @From AND e.event_time < @To{evDevAE};

                SELECT CAST(event_time AS DATE) AS d, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE event_time >= @From AND event_time < @To{evDevA}
                GROUP BY CAST(event_time AS DATE)
                ORDER BY d;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>
        /// Result sets: [0] profile (WN_HIK_Employees + WN_HIK_Users), [1] doors, [2] hourly, [3] range totals, [4] all-time total.
        /// The person is matched by employee # when given, otherwise by name.
        /// </summary>
        public async Task<List<List<IDictionary<string, object?>>>> GetHikUserAnalyticsDbAsync(string? employeeNo, string? name, DateTime from, DateTime to, IReadOnlyCollection<int>? locationIds = null)
        {
            await using var c = await Open();
            var evDevU = DeviceLocationSql.DeviceIdIn(await DeviceLocationSql.HasColumnAsync(c), "device_id", locationIds);
            const string who = "((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name))";
            var sql = $@"
                SELECT
                    COALESCE(u.employee_no, emp.employee_no) AS employee_no,
                    COALESCE(u.name, emp.name) AS name,
                    emp.card_no, emp.status, emp.valid_end, u.room
                FROM (SELECT 1 AS x) one
                OUTER APPLY (SELECT TOP 1 employee_no, name, room FROM dbo.WN_HIK_Users WITH (NOLOCK) WHERE {who}) u
                OUTER APPLY (SELECT TOP 1 employee_no, name, card_no, status, valid_end
                             FROM dbo.WN_HIK_Employees WITH (NOLOCK) WHERE {who}
                             ORDER BY valid_end DESC) emp;

                SELECT device_name AS name, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE {who}{evDevU} AND event_time >= @From AND event_time < @To AND device_name IS NOT NULL
                GROUP BY device_name
                ORDER BY cnt DESC;

                SELECT DATEPART(hour, event_time) AS hr, COUNT(*) AS cnt
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE {who}{evDevU} AND event_time >= @From AND event_time < @To
                GROUP BY DATEPART(hour, event_time);

                SELECT COUNT(*) AS total, MIN(event_time) AS firstScan, MAX(event_time) AS lastScan,
                       MAX(NULLIF(card_no, '')) AS cardNo
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE {who}{evDevU} AND event_time >= @From AND event_time < @To;

                SELECT COUNT(*) AS total
                FROM dbo.WN_HIK_Events WITH (NOLOCK)
                WHERE {who}{evDevU};";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@Emp", SqlDbType.NVarChar, 32).Value = string.IsNullOrWhiteSpace(employeeNo) ? DBNull.Value : employeeNo.Trim();
            cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 128).Value = string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim();
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadResultSets(r);
        }

        /// <summary>
        /// Stores the CNIC against the member in WN_HIK_Users (keyed by employee # + name, as the HIK dashboard does).
        /// </summary>
        public async Task SaveHikUserCnicDbAsync(string employeeNo, string name, string? cnic)
        {
            await using var c = await Open();
            const string sql = @"
                IF OBJECT_ID('dbo.WN_HIK_Users') IS NOT NULL
                    EXEC sp_executesql N'
                        MERGE dbo.WN_HIK_Users WITH (HOLDLOCK) AS t
                        USING (SELECT @Emp AS emp, @Name AS nm) s ON t.employee_no = s.emp AND t.name = s.nm
                        WHEN MATCHED THEN UPDATE SET cnic = COALESCE(@Cnic, cnic)
                        WHEN NOT MATCHED THEN INSERT (employee_no, name, cnic) VALUES (s.emp, s.nm, @Cnic);',
                        N'@Emp NVARCHAR(32), @Name NVARCHAR(128), @Cnic NVARCHAR(20)',
                        @Emp = @Emp, @Name = @Name, @Cnic = @Cnic;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            cmd.Parameters.AddWithValue("@Name", name.Trim());
            cmd.Parameters.AddWithValue("@Cnic", (object?)cnic ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>
        /// Vaults a captured fingerprint template in WN_HIK_FpVault so the HIK sync engine can replicate it later.
        /// </summary>
        public async Task SaveHikFingerprintTemplateDbAsync(string employeeNo, string name, int fingerNo, string template)
        {
            await using var c = await Open();
            const string sql = @"
                IF OBJECT_ID('dbo.WN_HIK_FpVault') IS NOT NULL
                    EXEC sp_executesql N'
                        MERGE dbo.WN_HIK_FpVault WITH (HOLDLOCK) AS t
                        USING (SELECT @Emp AS emp, @Name AS nm, @FingerNo AS fno) s
                            ON t.employee_no = s.emp AND t.name = s.nm AND t.finger_no = s.fno
                        WHEN MATCHED THEN UPDATE SET template = @Template, updated_at = SYSDATETIME()
                        WHEN NOT MATCHED THEN INSERT (employee_no, name, finger_no, template) VALUES (s.emp, s.nm, s.fno, @Template);',
                        N'@Emp NVARCHAR(32), @Name NVARCHAR(128), @FingerNo INT, @Template NVARCHAR(MAX)',
                        @Emp = @Emp, @Name = @Name, @FingerNo = @FingerNo, @Template = @Template;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Emp", employeeNo);
            cmd.Parameters.AddWithValue("@Name", name.Trim());
            cmd.Parameters.AddWithValue("@FingerNo", fingerNo);
            cmd.Parameters.AddWithValue("@Template", template);
            await cmd.ExecuteNonQueryAsync();
        }

        // --- UniFi dashboard: client-count history + client aliases (all times UTC) ---

        public async Task<IEnumerable<(DateTime SampledAt, int Wifi, int Wired, int Guest, int Online, int Offline, string? SitesJson)>> GetUnifiHistoryDbAsync(int days)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT SampledAt, Wifi, Wired, Guest, Online, Offline, SitesJson
                FROM dbo.WN_UNIFI_History WITH (NOLOCK)
                WHERE SampledAt >= DATEADD(DAY, -@Days, SYSUTCDATETIME())
                ORDER BY SampledAt;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@Days", days);
            var list = new List<(DateTime, int, int, int, int, int, string?)>();
            await using var r = await cmd.ExecuteReaderAsync();
            static int I(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToInt32(r.GetValue(i));
            while (await r.ReadAsync())
            {
                list.Add((DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc), I(r, 1), I(r, 2), I(r, 3), I(r, 4), I(r, 5),
                          r.IsDBNull(6) ? null : r.GetString(6)));
            }
            return list;
        }

        /// <summary>
        /// Inserts a history sample unless one already exists within minGapSeconds of it, so several API
        /// instances polling the same network don't write duplicate samples. Returns true when inserted.
        /// </summary>
        public async Task<bool> InsertUnifiHistoryDbAsync(DateTime sampledAt, int wifi, int wired, int guest, int online, int offline, string? sitesJson, int minGapSeconds)
        {
            await using var c = await Open();
            const string sql = @"
                SET XACT_ABORT ON;
                BEGIN TRAN;
                IF NOT EXISTS (SELECT 1 FROM dbo.WN_UNIFI_History WITH (UPDLOCK, HOLDLOCK)
                               WHERE SampledAt > DATEADD(SECOND, -@MinGap, @SampledAt))
                BEGIN
                    INSERT INTO dbo.WN_UNIFI_History (SampledAt, Wifi, Wired, Guest, Online, Offline, SitesJson)
                    VALUES (@SampledAt, @Wifi, @Wired, @Guest, @Online, @Offline, @SitesJson);
                    SELECT 1;
                END
                ELSE
                    SELECT 0;
                COMMIT;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@SampledAt", SqlDbType.DateTime2).Value = sampledAt;
            cmd.Parameters.AddWithValue("@MinGap", Math.Max(0, minGapSeconds));
            cmd.Parameters.AddWithValue("@Wifi", wifi);
            cmd.Parameters.AddWithValue("@Wired", wired);
            cmd.Parameters.AddWithValue("@Guest", guest);
            cmd.Parameters.AddWithValue("@Online", online);
            cmd.Parameters.AddWithValue("@Offline", offline);
            cmd.Parameters.Add("@SitesJson", SqlDbType.NVarChar, -1).Value = (object?)sitesJson ?? DBNull.Value;
            var result = await cmd.ExecuteScalarAsync();
            return Convert.ToInt32(result ?? 0) == 1;
        }

        public async Task<int> DeleteUnifiHistoryOlderThanDbAsync(int days)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand("DELETE FROM dbo.WN_UNIFI_History WHERE SampledAt < DATEADD(DAY, -@Days, SYSUTCDATETIME());", c);
            cmd.Parameters.AddWithValue("@Days", days);
            return await cmd.ExecuteNonQueryAsync();
        }

        /// <summary>Client aliases keyed by MAC (lower-case aa:bb:cc:dd:ee:ff).</summary>
        public async Task<Dictionary<string, string>> GetUnifiClientAliasesDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_UNIFI_ClientAliases_GetList", c);
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                if (!r.IsDBNull(0) && !r.IsDBNull(1)) map[r.GetString(0)] = r.GetString(1);
            }
            return map;
        }

        public async Task UpsertUnifiClientAliasDbAsync(string mac, string alias, string? updatedByEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_UNIFI_ClientAliases_Upsert", c);
            cmd.Parameters.AddWithValue("@Mac", mac);
            cmd.Parameters.AddWithValue("@Alias", alias);
            cmd.Parameters.AddWithValue("@Email", (object?)updatedByEmail ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task DeleteUnifiClientAliasDbAsync(string mac)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_UNIFI_ClientAliases_Delete", c);
            cmd.Parameters.AddWithValue("@Mac", mac);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task InsertUnifiMacFilterLogDbAsync(string wlanId, string ssid, string? mac, string action, string? policy, string? reason, string? byEmail, int? byUserId, string? previousList)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_UNIFI_MacFilterLog_Insert", c);
            cmd.Parameters.Add("@WlanId", SqlDbType.NVarChar, 50).Value = wlanId;
            cmd.Parameters.Add("@Ssid", SqlDbType.NVarChar, 100).Value = ssid;
            cmd.Parameters.Add("@Mac", SqlDbType.NVarChar, 17).Value = (object?)mac ?? DBNull.Value;
            cmd.Parameters.Add("@Action", SqlDbType.NVarChar, 20).Value = action;
            cmd.Parameters.Add("@Policy", SqlDbType.NVarChar, 10).Value = (object?)policy ?? DBNull.Value;
            cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = (object?)reason ?? DBNull.Value;
            cmd.Parameters.Add("@ByEmail", SqlDbType.NVarChar, 200).Value = (object?)byEmail ?? DBNull.Value;
            cmd.Parameters.Add("@ByUserId", SqlDbType.Int).Value = (object?)byUserId ?? DBNull.Value;
            cmd.Parameters.Add("@PreviousList", SqlDbType.NVarChar, -1).Value = (object?)previousList ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<(string WlanId, string Mac, string? Name, string? RoomNo)>> GetUnifiSsidDevicesDbAsync()
        {
            var list = new List<(string, string, string?, string?)>();
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_UNIFI_SsidDevices_GetList", c);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return list;
        }

        public async Task UpsertUnifiSsidDeviceDbAsync(string wlanId, string mac, string? name, string? roomNo, string? updatedBy)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(@"
                UPDATE dbo.WN_UNIFI_SsidDevices SET Name = @Name, RoomNo = @RoomNo, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @By
                 WHERE WlanId = @WlanId AND Mac = @Mac;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.WN_UNIFI_SsidDevices (WlanId, Mac, Name, RoomNo, UpdatedBy) VALUES (@WlanId, @Mac, @Name, @RoomNo, @By);", c);
            cmd.Parameters.Add("@WlanId", SqlDbType.NVarChar, 50).Value = wlanId;
            cmd.Parameters.Add("@Mac", SqlDbType.NVarChar, 17).Value = mac;
            cmd.Parameters.Add("@Name", SqlDbType.NVarChar, 100).Value = (object?)name ?? DBNull.Value;
            cmd.Parameters.Add("@RoomNo", SqlDbType.NVarChar, 50).Value = (object?)roomNo ?? DBNull.Value;
            cmd.Parameters.Add("@By", SqlDbType.NVarChar, 200).Value = (object?)updatedBy ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<string?> GetUnifiSettingDbAsync(string key)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = new SqlCommand("SELECT SettingValue FROM dbo.WN_UNIFI_Settings WITH (NOLOCK) WHERE SettingKey = @Key;", c);
                cmd.Parameters.Add("@Key", SqlDbType.NVarChar, 50).Value = key;
                return await cmd.ExecuteScalarAsync() as string;
            }
            catch (SqlException ex) when (ex.Number == 208) { return null; }
        }

        public async Task SetUnifiSettingDbAsync(string key, string? value, string? updatedBy)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(@"
                UPDATE dbo.WN_UNIFI_Settings SET SettingValue = @Value, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @By WHERE SettingKey = @Key;
                IF @@ROWCOUNT = 0
                    INSERT INTO dbo.WN_UNIFI_Settings (SettingKey, SettingValue, UpdatedBy) VALUES (@Key, @Value, @By);", c);
            cmd.Parameters.Add("@Key", SqlDbType.NVarChar, 50).Value = key;
            cmd.Parameters.Add("@Value", SqlDbType.NVarChar, 1000).Value = (object?)value ?? DBNull.Value;
            cmd.Parameters.Add("@By", SqlDbType.NVarChar, 200).Value = (object?)updatedBy ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<IReadOnlyList<(string SiteId, int LocationId)>> GetUnifiSiteLocationsDbAsync()
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_UNIFI_SiteLocations_GetAll", c);
                var list = new List<(string SiteId, int LocationId)>();
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    if (r["SiteId"] is DBNull || r["LocationId"] is DBNull) continue;
                    list.Add((Convert.ToString(r["SiteId"]) ?? "", Convert.ToInt32(r["LocationId"])));
                }
                return list;
            }
            catch (SqlException ex) when (ex.Number is 2812 or 208) // procedure / table missing: NET_01 not run
            {
                throw new UnifiSiteLocationsMissingException(ex);
            }
        }

        public async Task SetUnifiSiteLocationsDbAsync(string siteId, string? siteName, IReadOnlyCollection<int> locationIds, string? updatedBy)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_UNIFI_SiteLocations_Set", c);
                cmd.Parameters.Add("@SiteId", SqlDbType.NVarChar, 64).Value = siteId;
                cmd.Parameters.Add("@SiteName", SqlDbType.NVarChar, 200).Value =
                    string.IsNullOrWhiteSpace(siteName) ? DBNull.Value : (siteName.Length > 200 ? siteName[..200] : siteName);
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, 1000).Value =
                    string.Join(",", locationIds.Where(id => id > 0).Distinct().Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value =
                    string.IsNullOrWhiteSpace(updatedBy) ? DBNull.Value : (updatedBy.Length > 200 ? updatedBy[..200] : updatedBy);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) when (ex.Number is 2812 or 208) // procedure / table missing: NET_01 not run
            {
                throw new UnifiSiteLocationsMissingException(ex);
            }
        }

        public async Task DeleteUnifiSsidDeviceDbAsync(string wlanId, string mac)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_UNIFI_SsidDevices_Delete", c);
            cmd.Parameters.Add("@WlanId", SqlDbType.NVarChar, 50).Value = wlanId;
            cmd.Parameters.Add("@Mac", SqlDbType.NVarChar, 17).Value = mac;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<List<IDictionary<string, object?>>> GetUnifiMacFilterLogDbAsync(string? wlanId, string? mac, int top)
        {
            var list = new List<IDictionary<string, object?>>();
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_UNIFI_MacFilterLog_GetPaged", c);
                cmd.Parameters.Add("@Top", SqlDbType.Int).Value = top;
                cmd.Parameters.Add("@WlanId", SqlDbType.NVarChar, 50).Value = (object?)wlanId ?? DBNull.Value;
                cmd.Parameters.Add("@Mac", SqlDbType.NVarChar, 17).Value = (object?)mac ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) list.Add(ToDict(r));
            }
            catch (SqlException ex) when (ex.Number == 208) { }
            return list;
        }

        // --- KYC Portal ---

        public async Task<IEnumerable<WorkNest.Domain.Entities.KYCDocumentType>> GetActiveKycDocumentTypesDbAsync(string? category = null)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_KYCDocumentTypes_GetActive", conn);
            cmd.Parameters.AddWithValue("@Category", (object?)category ?? DBNull.Value);

            var list = new List<WorkNest.Domain.Entities.KYCDocumentType>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new WorkNest.Domain.Entities.KYCDocumentType
                {
                    Id = r.GetInt32(r.GetOrdinal("Id")),
                    Code = r.GetString(r.GetOrdinal("Code")),
                    Name = r.GetString(r.GetOrdinal("Name")),
                    IndividualRequirement = r.GetByte(r.GetOrdinal("IndividualRequirement")),
                    BusinessRequirement = r.GetByte(r.GetOrdinal("BusinessRequirement")),
                    GroupCode = r.IsDBNull(r.GetOrdinal("GroupCode")) ? null : r.GetString(r.GetOrdinal("GroupCode")),
                    AlternativeCode = r.IsDBNull(r.GetOrdinal("AlternativeCode")) ? null : r.GetString(r.GetOrdinal("AlternativeCode")),
                    AllowMultiple = r.GetBoolean(r.GetOrdinal("AllowMultiple")),
                    RequiresHolderName = r.GetBoolean(r.GetOrdinal("RequiresHolderName")),
                    RequiresExpiry = r.GetBoolean(r.GetOrdinal("RequiresExpiry")),
                    SortOrder = r.GetInt32(r.GetOrdinal("SortOrder")),
                    IsActive = r.GetBoolean(r.GetOrdinal("IsActive"))
                });
            }
            return list;
        }

        public async Task<IEnumerable<WorkNest.Domain.Entities.CustomerKYCDocument>> GetCustomerKycDocumentsDbAsync(int customerId, bool includeInactive = false)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_CustomerKYCDocuments_GetByCustomerId", conn);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@IncludeInactive", includeInactive ? 1 : 0);

            var list = new List<WorkNest.Domain.Entities.CustomerKYCDocument>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new WorkNest.Domain.Entities.CustomerKYCDocument
                {
                    Id = r.GetInt32(r.GetOrdinal("Id")),
                    CustomerId = r.GetInt32(r.GetOrdinal("CustomerId")),
                    FolderName = r.GetString(r.GetOrdinal("FolderName")),
                    DocumentTypeId = r.GetInt32(r.GetOrdinal("DocumentTypeId")),
                    DocumentTypeCode = r.IsDBNull(r.GetOrdinal("DocumentTypeCode")) ? null : r.GetString(r.GetOrdinal("DocumentTypeCode")),
                    DocumentTypeName = r.IsDBNull(r.GetOrdinal("DocumentTypeName")) ? null : r.GetString(r.GetOrdinal("DocumentTypeName")),
                    GroupCode = r.IsDBNull(r.GetOrdinal("GroupCode")) ? null : r.GetString(r.GetOrdinal("GroupCode")),
                    AlternativeCode = r.IsDBNull(r.GetOrdinal("AlternativeCode")) ? null : r.GetString(r.GetOrdinal("AlternativeCode")),
                    AllowMultiple = !r.IsDBNull(r.GetOrdinal("AllowMultiple")) && r.GetBoolean(r.GetOrdinal("AllowMultiple")),
                    RequiresHolderName = !r.IsDBNull(r.GetOrdinal("RequiresHolderName")) && r.GetBoolean(r.GetOrdinal("RequiresHolderName")),
                    RequiresExpiry = !r.IsDBNull(r.GetOrdinal("RequiresExpiry")) && r.GetBoolean(r.GetOrdinal("RequiresExpiry")),
                    SlotNo = r.GetByte(r.GetOrdinal("SlotNo")),
                    HolderName = r.IsDBNull(r.GetOrdinal("HolderName")) ? null : r.GetString(r.GetOrdinal("HolderName")),
                    StoredPath = r.GetString(r.GetOrdinal("StoredPath")),
                    OriginalFileName = r.GetString(r.GetOrdinal("OriginalFileName")),
                    FileHash = r.GetString(r.GetOrdinal("FileHash")).Trim(),
                    ExpiryDate = r.IsDBNull(r.GetOrdinal("ExpiryDate")) ? null : r.GetDateTime(r.GetOrdinal("ExpiryDate")),
                    VersionNo = r.GetInt32(r.GetOrdinal("VersionNo")),
                    IsActive = r.GetBoolean(r.GetOrdinal("IsActive")),
                    Status = r.GetByte(r.GetOrdinal("Status")),
                    Remarks = r.IsDBNull(r.GetOrdinal("Remarks")) ? null : r.GetString(r.GetOrdinal("Remarks")),
                    VerifiedBy = r.IsDBNull(r.GetOrdinal("VerifiedBy")) ? null : r.GetInt32(r.GetOrdinal("VerifiedBy")),
                    VerifiedByName = r.IsDBNull(r.GetOrdinal("VerifiedByName")) ? null : r.GetString(r.GetOrdinal("VerifiedByName")),
                    VerifiedOn = r.IsDBNull(r.GetOrdinal("VerifiedOn")) ? null : r.GetDateTime(r.GetOrdinal("VerifiedOn")),
                    UploadedBy = r.GetInt32(r.GetOrdinal("UploadedBy")),
                    UploadedByName = r.IsDBNull(r.GetOrdinal("UploadedByName")) ? null : r.GetString(r.GetOrdinal("UploadedByName")),
                    UploadedOn = r.GetDateTime(r.GetOrdinal("UploadedOn")),
                    ReplacedBy = r.IsDBNull(r.GetOrdinal("ReplacedBy")) ? null : r.GetInt32(r.GetOrdinal("ReplacedBy")),
                    ReplacedOn = r.IsDBNull(r.GetOrdinal("ReplacedOn")) ? null : r.GetDateTime(r.GetOrdinal("ReplacedOn"))
                });
            }
            return list;
        }

        public async Task<int> InsertOrReplaceCustomerKycDocumentDbAsync(
            int customerId,
            string folderName,
            int documentTypeId,
            byte slotNo,
            string? holderName,
            string storedPath,
            string originalFileName,
            string fileHash,
            DateTime? expiryDate,
            int uploadedBy)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_CustomerKYCDocuments_InsertOrReplace", conn);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@FolderName", folderName);
            cmd.Parameters.AddWithValue("@DocumentTypeId", documentTypeId);
            cmd.Parameters.AddWithValue("@SlotNo", slotNo);
            cmd.Parameters.AddWithValue("@HolderName", (object?)holderName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@StoredPath", storedPath);
            cmd.Parameters.AddWithValue("@OriginalFileName", originalFileName);
            cmd.Parameters.AddWithValue("@FileHash", fileHash);
            cmd.Parameters.AddWithValue("@ExpiryDate", (object?)expiryDate?.Date ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@UploadedBy", uploadedBy);

            var outParam = new SqlParameter("@NewDocId", System.Data.SqlDbType.Int)
            {
                Direction = System.Data.ParameterDirection.Output
            };
            cmd.Parameters.Add(outParam);

            await cmd.ExecuteNonQueryAsync();
            return (int)(outParam.Value ?? 0);
        }

        public async Task SetCustomerKycDocumentStatusDbAsync(int documentId, byte status, string? remarks, int verifiedBy)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_CustomerKYCDocuments_SetStatus", conn);
            cmd.Parameters.AddWithValue("@DocumentId", documentId);
            cmd.Parameters.AddWithValue("@Status", status);
            cmd.Parameters.AddWithValue("@Remarks", (object?)remarks ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@VerifiedBy", verifiedBy);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<WorkNest.Domain.Entities.CustomerKYCDocument?> GetCustomerKycDocumentByIdDbAsync(int documentId)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_CustomerKYCDocuments_GetById", conn);
            cmd.Parameters.AddWithValue("@Id", documentId);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return new WorkNest.Domain.Entities.CustomerKYCDocument
                {
                    Id = r.GetInt32(r.GetOrdinal("Id")),
                    CustomerId = r.GetInt32(r.GetOrdinal("CustomerId")),
                    FolderName = r.GetString(r.GetOrdinal("FolderName")),
                    DocumentTypeId = r.GetInt32(r.GetOrdinal("DocumentTypeId")),
                    DocumentTypeCode = r.IsDBNull(r.GetOrdinal("DocumentTypeCode")) ? null : r.GetString(r.GetOrdinal("DocumentTypeCode")),
                    DocumentTypeName = r.IsDBNull(r.GetOrdinal("DocumentTypeName")) ? null : r.GetString(r.GetOrdinal("DocumentTypeName")),
                    GroupCode = r.IsDBNull(r.GetOrdinal("GroupCode")) ? null : r.GetString(r.GetOrdinal("GroupCode")),
                    AlternativeCode = r.IsDBNull(r.GetOrdinal("AlternativeCode")) ? null : r.GetString(r.GetOrdinal("AlternativeCode")),
                    AllowMultiple = !r.IsDBNull(r.GetOrdinal("AllowMultiple")) && r.GetBoolean(r.GetOrdinal("AllowMultiple")),
                    RequiresHolderName = !r.IsDBNull(r.GetOrdinal("RequiresHolderName")) && r.GetBoolean(r.GetOrdinal("RequiresHolderName")),
                    RequiresExpiry = !r.IsDBNull(r.GetOrdinal("RequiresExpiry")) && r.GetBoolean(r.GetOrdinal("RequiresExpiry")),
                    SlotNo = r.GetByte(r.GetOrdinal("SlotNo")),
                    HolderName = r.IsDBNull(r.GetOrdinal("HolderName")) ? null : r.GetString(r.GetOrdinal("HolderName")),
                    StoredPath = r.GetString(r.GetOrdinal("StoredPath")),
                    OriginalFileName = r.GetString(r.GetOrdinal("OriginalFileName")),
                    FileHash = r.GetString(r.GetOrdinal("FileHash")).Trim(),
                    ExpiryDate = r.IsDBNull(r.GetOrdinal("ExpiryDate")) ? null : r.GetDateTime(r.GetOrdinal("ExpiryDate")),
                    VersionNo = r.GetInt32(r.GetOrdinal("VersionNo")),
                    IsActive = r.GetBoolean(r.GetOrdinal("IsActive")),
                    Status = r.GetByte(r.GetOrdinal("Status")),
                    Remarks = r.IsDBNull(r.GetOrdinal("Remarks")) ? null : r.GetString(r.GetOrdinal("Remarks")),
                    VerifiedBy = r.IsDBNull(r.GetOrdinal("VerifiedBy")) ? null : r.GetInt32(r.GetOrdinal("VerifiedBy")),
                    VerifiedOn = r.IsDBNull(r.GetOrdinal("VerifiedOn")) ? null : r.GetDateTime(r.GetOrdinal("VerifiedOn")),
                    UploadedBy = r.GetInt32(r.GetOrdinal("UploadedBy")),
                    UploadedOn = r.GetDateTime(r.GetOrdinal("UploadedOn")),
                    ReplacedBy = r.IsDBNull(r.GetOrdinal("ReplacedBy")) ? null : r.GetInt32(r.GetOrdinal("ReplacedBy")),
                    ReplacedOn = r.IsDBNull(r.GetOrdinal("ReplacedOn")) ? null : r.GetDateTime(r.GetOrdinal("ReplacedOn"))
                };
            }
            return null;
        }

        public async Task<(IEnumerable<WorkNest.Application.DTOs.Kyc.KycCustomerListItemViewModel> Rows, int Total)> GetCustomersKycListDbAsync(int page, int limit, string? search, int? locationId = null)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetKycList", conn);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            // The KYC portal lists every customer, not only those with an active booking or signed agreement.
            cmd.Parameters.AddWithValue("@IncludeAll", true);

            var list = new List<WorkNest.Application.DTOs.Kyc.KycCustomerListItemViewModel>();
            int total = 0;

            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                if (total == 0 && !r.IsDBNull(r.GetOrdinal("TotalRecords")))
                {
                    total = r.GetInt32(r.GetOrdinal("TotalRecords"));
                }

                var company = r.IsDBNull(r.GetOrdinal("Company")) ? null : r.GetString(r.GetOrdinal("Company"));
                var (category, _, _) = WorkNest.Application.DTOs.Kyc.KycCategoryMapper.ResolveCategory(company);
                var totalDocs = r.GetInt32(r.GetOrdinal("TotalActiveDocs"));
                var verifiedDocs = r.GetInt32(r.GetOrdinal("VerifiedDocsCount"));
                var pendingDocs = r.GetInt32(r.GetOrdinal("PendingDocsCount"));
                var rejectedDocs = r.GetInt32(r.GetOrdinal("RejectedDocsCount"));

                string overallStatus = "Not Uploaded";
                string badgeClass = "badge-secondary";

                if (totalDocs > 0)
                {
                    if (rejectedDocs > 0)
                    {
                        overallStatus = "Action Required";
                        badgeClass = "badge-danger";
                    }
                    else if (pendingDocs > 0)
                    {
                        overallStatus = "Under Review";
                        badgeClass = "badge-warning";
                    }
                    else if (verifiedDocs > 0)
                    {
                        overallStatus = "Verified";
                        badgeClass = "badge-success";
                    }
                }

                list.Add(new WorkNest.Application.DTOs.Kyc.KycCustomerListItemViewModel
                {
                    Id = r.GetInt32(r.GetOrdinal("Id")),
                    IdGUID = r.GetGuid(r.GetOrdinal("IdGUID")),
                    Code = r.GetString(r.GetOrdinal("Code")),
                    FullName = r.GetString(r.GetOrdinal("FullName")),
                    Company = company,
                    Email = r.GetString(r.GetOrdinal("Email")),
                    PhoneNumber = r.IsDBNull(r.GetOrdinal("PhoneNumber")) ? null : r.GetString(r.GetOrdinal("PhoneNumber")),
                    Offices = HasColumn(r, "Offices") && !r.IsDBNull(r.GetOrdinal("Offices")) ? r.GetString(r.GetOrdinal("Offices")) : null,   // KYC_01
                    Category = category,
                    TotalActiveDocs = totalDocs,
                    VerifiedDocsCount = verifiedDocs,
                    PendingDocsCount = pendingDocs,
                    RejectedDocsCount = rejectedDocs,
                    OverallStatus = overallStatus,
                    OverallBadgeClass = badgeClass,
                    CreatedAt = r.GetDateTime(r.GetOrdinal("CreatedAt"))
                });
            }

            return (list, total);
        }

        public async Task<IDictionary<string, object?>?> GetCustomerByIdOrGuidDbAsync(string idOrGuid)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_Customers_GetBasicInfo", conn);
            cmd.Parameters.Add("@IdOrGuid", SqlDbType.NVarChar, 64).Value = idOrGuid;

            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<bool> CustomerBelongsToLocationDbAsync(int customerId, int locationId)
        {
            await using var conn = await Open();
            await using var cmd = SP("dbo.WN_Customers_CheckLocationAccess", conn);
            cmd.Parameters.AddWithValue("@CustomerId", customerId);
            cmd.Parameters.AddWithValue("@LocationId", locationId);

            var res = await cmd.ExecuteScalarAsync();
            return res != null && res != DBNull.Value;
        }

        public async Task<WorkNest.Application.Services.InvoiceCalculationResult> CalculateInvoiceAmountsDbAsync(WorkNest.Application.Services.InvoiceCalculationRequest request)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_CalculateInvoiceAmounts", c);
            
            decimal monthlyRent = request.MonthlyRent;
            if (monthlyRent <= 0)
            {
                if (request.RoomPrice > 0) monthlyRent = request.RoomPrice;
                else if (request.SeatPrice > 0) monthlyRent = request.SeatPrice * (request.Capacity > 0 ? request.Capacity : 1);
                else if (request.SubtotalAmount > 0 && request.BillingPeriodMonths > 0) monthlyRent = request.SubtotalAmount / request.BillingPeriodMonths;
            }

            decimal discountPct = request.DiscountPercentage > 0 ? request.DiscountPercentage :
                (string.Equals(request.DiscountType, "Percentage", StringComparison.OrdinalIgnoreCase) ? request.DiscountValue : 0m);

            decimal discountAmt = request.DiscountAmount > 0 ? request.DiscountAmount :
                (!string.Equals(request.DiscountType, "Percentage", StringComparison.OrdinalIgnoreCase) ? request.DiscountValue : 0m);

            cmd.Parameters.AddWithValue("@MonthlyRent", monthlyRent);
            cmd.Parameters.AddWithValue("@SeatCapacity", (decimal)(request.Capacity > 0 ? request.Capacity : 1));
            cmd.Parameters.AddWithValue("@BillingMonths", request.BillingPeriodMonths > 0 ? request.BillingPeriodMonths : 1);
            cmd.Parameters.AddWithValue("@DiscountPercentage", discountPct);
            cmd.Parameters.AddWithValue("@DiscountAmount", discountAmt);
            cmd.Parameters.AddWithValue("@SecurityDepositMonths", request.SecurityDepositMonths);
            cmd.Parameters.AddWithValue("@SecurityDepositOverride", request.SecurityDeposit > 0 ? (object)request.SecurityDeposit : DBNull.Value);
            cmd.Parameters.AddWithValue("@StartDateTime", (object?)request.StartOn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IsDepositInstallmentEnabled", request.SecurityDepositInstallments > 1);
            cmd.Parameters.AddWithValue("@DepositInstallmentsCount", request.SecurityDepositInstallments > 0 ? request.SecurityDepositInstallments : 1);
            cmd.Parameters.AddWithValue("@ReturnResultSet", true);

            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                int proratedDays = Convert.ToInt32(r.GetValue(r.GetOrdinal("ProrationDays")));
                int daysInMonth = Convert.ToInt32(r.GetValue(r.GetOrdinal("TotalDaysInStartMonth")));

                DateTime pStart = request.StartOn ?? _clock.Today;
                int bMonths = request.BillingPeriodMonths > 0 ? request.BillingPeriodMonths : 1;
                DateTime pEnd;
                if (proratedDays > 0)
                {
                    int startDay = pStart.Day;
                    if (startDay < 15)
                        pEnd = new DateTime(pStart.Year, pStart.Month, 1).AddMonths(bMonths).AddDays(-1);
                    else
                        pEnd = new DateTime(pStart.Year, pStart.Month, 1).AddMonths(bMonths + 1).AddDays(-1);
                }
                else
                {
                    pEnd = pStart.AddMonths(bMonths).AddDays(-1);
                }

                return new WorkNest.Application.Services.InvoiceCalculationResult
                {
                    MonthlyRent = monthlyRent,
                    BillingPeriodMonths = bMonths,
                    ContractPeriodMonths = request.ContractPeriodMonths > 0 ? request.ContractPeriodMonths : 12,
                    BillingPeriodStart = pStart,
                    BillingPeriodEnd = pEnd,
                    Rent = Convert.ToDecimal(r.GetValue(r.GetOrdinal("Rent"))),
                    Discount = Convert.ToDecimal(r.GetValue(r.GetOrdinal("Discount"))),
                    ServiceCharge = Convert.ToDecimal(r.GetValue(r.GetOrdinal("ServiceCharges"))),
                    Tax = Convert.ToDecimal(r.GetValue(r.GetOrdinal("TaxOnServiceCharges"))),
                    DepositBase = Convert.ToDecimal(r.GetValue(r.GetOrdinal("BaseDeposit"))),
                    DepositDiscount = Convert.ToDecimal(r.GetValue(r.GetOrdinal("DepositDiscount"))),
                    DepositAfterDiscount = Convert.ToDecimal(r.GetValue(r.GetOrdinal("DepositAfterDiscount"))),
                    DepositFirstInstallment = Convert.ToDecimal(r.GetValue(r.GetOrdinal("FirstInvoiceDeposit"))),
                    DepositInstallments = request.SecurityDepositInstallments,
                    GrandTotal = Convert.ToDecimal(r.GetValue(r.GetOrdinal("GrandTotal"))),
                    IsProrated = proratedDays > 0,
                    ProratedDays = proratedDays,
                    DaysInStartMonth = daysInMonth,
                    ProratedCurrentMonthAmount = proratedDays > 0 && daysInMonth > 0 ? Math.Round(((decimal)proratedDays / daysInMonth) * monthlyRent, 2, MidpointRounding.AwayFromZero) : 0m
                };
            }

            return WorkNest.Application.Services.InvoiceCalculationEngine.CalculateInvoice(request);
        }

        // --- Fee Receipts ---

        public async Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptUnpaidInvoicesDbAsync(string? search, int? locationId, string? allowedLocationIds, int top)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetUnpaidInvoices", c);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Top", top);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptAccountsDbAsync(int? companyId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetAccounts", c);
            cmd.Parameters.AddWithValue("@CompanyId", (object?)companyId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<(int InvoiceTypeId, decimal Balance)?> GetFeeReceiptInvoiceBalanceDbAsync(Guid invoiceIdGuid)
        {
            await using var c = await Open();
            // Same balance as the FR_01 column WN_Invoices.BalanceAmount: GrandTotal less WHT (WHTAmount, or the WHT rate of a
            // type 6 invoice) less PaidTotal, 2 decimals, never below 0.
            await using var cmd = SP("dbo.WN_Invoices_GetBalanceAndType", c);
            cmd.Parameters.Add("@PublicId", SqlDbType.UniqueIdentifier).Value = invoiceIdGuid;
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            return (Convert.ToInt32(r["InvoiceTypeId"]), Convert.ToDecimal(r["Balance"]));
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptChargeTypesDbAsync()
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetChargeTypes", c);
            await using var r = await cmd.ExecuteReaderAsync();
            return await ReadAll(r);
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetFeeReceiptInvoiceHeadsDbAsync(Guid invoiceIdGuid, string? allowedLocationIds)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetInvoiceHeads", c);
            cmd.Parameters.Add("@InvoiceIdGUID", SqlDbType.UniqueIdentifier).Value = invoiceIdGuid;
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadAll(r);
            }
            catch (SqlException ex) when (ex.Number == 50000)
            {
                throw new WorkNest.Application.DTOs.FeeReceipt.FeeReceiptRuleException(ex.Message, ex.State, ex);
            }
        }

        public async Task<IDictionary<string, object?>?> InsertFeeReceiptDbAsync(Guid invoiceIdGuid, int cashInHandAccountId, string paymentType, DateTime receiptDate, string? remarks, string depositorName, string depositorCnic, int createdById, string? allowedLocationIds, decimal? amount = null, int? chargeTypeId = null, string? otherDescription = null)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_Insert", c);
            cmd.Parameters.AddWithValue("@InvoiceIdGUID", invoiceIdGuid);
            cmd.Parameters.AddWithValue("@CashInHandAccountId", cashInHandAccountId);
            cmd.Parameters.AddWithValue("@PaymentType", (object?)paymentType ?? "Cash");
            cmd.Parameters.AddWithValue("@ReceiptDate", receiptDate);
            cmd.Parameters.AddWithValue("@Remarks", (object?)remarks ?? DBNull.Value);
            cmd.Parameters.Add("@DepositorName", SqlDbType.NVarChar, 150).Value = depositorName;
            cmd.Parameters.Add("@DepositorCNIC", SqlDbType.VarChar, 15).Value = depositorCnic;
            cmd.Parameters.AddWithValue("@CreatedById", createdById);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            // FR_01: sent only for a part payment, so a full payment also works with the procedure from before FR_01.
            if (amount.HasValue)
            {
                var p = cmd.Parameters.Add("@Amount", SqlDbType.Decimal);
                p.Precision = 18;
                p.Scale = 2;
                p.Value = amount.Value;
            }
            // FR_05: sent only for a receipt for one head, so a full payment also works with the procedure from before FR_05.
            if (chargeTypeId.HasValue)
            {
                cmd.Parameters.Add("@ChargeTypeId", SqlDbType.TinyInt).Value = (byte)chargeTypeId.Value;
                cmd.Parameters.Add("@OtherDescription", SqlDbType.NVarChar, 200).Value = (object?)otherDescription ?? DBNull.Value;
            }
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : null;
            }
            catch (SqlException ex) when (ex.Number == 50000)
            {
                throw new WorkNest.Application.DTOs.FeeReceipt.FeeReceiptRuleException(ex.Message, ex.State, ex);
            }
            catch (SqlException ex) when (chargeTypeId.HasValue && (ex.Number == 8144 || ex.Number == 8145))
            {
                // The procedure has no @ChargeTypeId yet: never save a head receipt as something else.
                throw new WorkNest.Application.DTOs.FeeReceipt.FeeReceiptRuleException(
                    "Receipts for one part of an invoice need the database update FR_05. Ask the WorkNest team to run it, or record the full balance.", 1, ex);
            }
            catch (SqlException ex) when (amount.HasValue && (ex.Number == 8144 || ex.Number == 8145))
            {
                // The procedure has no @Amount yet: never fall back to a full payment for a part payment.
                throw new WorkNest.Application.DTOs.FeeReceipt.FeeReceiptRuleException(
                    "Part payments need the database update FR_01. Ask the WorkNest team to run it, or record the full balance.", 1, ex);
            }
        }

        public async Task<(bool IsSuccessful, string Message, int? ReceiptId, bool InvoiceRestored, bool AccessCardsNeedReview, int? VoidedCount)> VoidFeeReceiptDbAsync(int? receiptId, Guid? receiptGuid, string voidReason, int updatedById, string? allowedLocationIds)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_Void", c);
            cmd.Parameters.AddWithValue("@ReceiptId", (object?)receiptId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ReceiptGUID", (object?)receiptGuid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@VoidReason", voidReason);
            cmd.Parameters.AddWithValue("@UpdatedById", updatedById);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync();
                if (await r.ReadAsync())
                {
                    var dict = ToDict(r);
                    bool ok = dict.TryGetValue("IsSuccessful", out var s) && s is not null && Convert.ToInt32(s) == 1;
                    string msg = dict.TryGetValue("Message", out var m) && m is not null ? m.ToString()! : "Success";
                    int? rid = dict.TryGetValue("ReceiptId", out var id) && id is not null ? Convert.ToInt32(id) : null;
                    bool restored = dict.TryGetValue("InvoiceRestored", out var ir) && ir is not null && Convert.ToBoolean(ir);
                    bool cards = dict.TryGetValue("AccessCardsNeedReview", out var ac) && ac is not null && Convert.ToBoolean(ac);
                    // RC_02: the receipt plus the later monthly receipts of the same invoice; missing before RC_02.
                    int? voided = dict.TryGetValue("VoidedCount", out var vc) && vc is not null ? Convert.ToInt32(vc) : null;
                    return (ok, msg, rid, restored, cards, voided);
                }
            }
            catch (SqlException ex) when (ex.Number == 50000)
            {
                throw new WorkNest.Application.DTOs.FeeReceipt.FeeReceiptRuleException(ex.Message, ex.State, ex);
            }
            // The procedure always returns a row on success; no row means the void was not confirmed.
            return (false, "The fee receipt could not be voided. Please try again.", receiptId, false, false, null);
        }

        // ---- Invoice approval revert (INV_REVERT_01) ----

        // SQL errors that mean the database update is not there: invalid column / object, procedure not found.
        private static bool IsRevertApprovalMissing(SqlException ex) => ex.Number is 207 or 208 or 2812;

        public async Task<WorkNest.Application.DTOs.InvoiceApproval.InvoiceRevertState?> GetInvoiceRevertStateDbAsync(int invoiceId)
        {
            // The same rules and status lookups as dbo.WN_Invoices_RevertApproval (which checks them again under a lock).
            const string sql = @"
                DECLARE @PaidId      INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Paid' ORDER BY Id), 2);
                DECLARE @PartialId   INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Partial' ORDER BY Id), 3);
                DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
                DECLARE @DeletedId   INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) IN ('Delete', 'Deleted') ORDER BY Id), 40);
                SELECT i.Id, i.InvoiceNumber, i.ApprovalStatus,
                       CAST(CASE WHEN ISNULL(i.StatusId, 0) IN (40, @DeletedId) THEN 1 ELSE 0 END AS BIT) AS IsDeleted,
                       CAST(CASE WHEN ISNULL(i.StatusId, 0) IN (5, @CancelledId) THEN 1 ELSE 0 END AS BIT) AS IsCancelled,
                       CAST(CASE WHEN ISNULL(i.OneBillStatus, 0) IN (1, 2) OR i.OneBillNumber IS NOT NULL OR i.EzPayInvoiceId IS NOT NULL
                                 THEN 1 ELSE 0 END AS BIT) AS OnOneBill,
                       CAST(CASE WHEN ISNULL(i.PaidTotal, 0) > 0
                                   OR ISNULL(i.StatusId, 0) IN (2, @PaidId, 3, @PartialId)
                                   OR EXISTS (SELECT 1 FROM dbo.WN_FeeReceipts fr WITH (NOLOCK) WHERE fr.InvoiceIdGUID = i.PublicId AND ISNULL(fr.Status, 1) <> 0)
                                   OR EXISTS (SELECT 1 FROM dbo.WN_Payments p WITH (NOLOCK) WHERE p.InvoiceId = i.Id AND p.StatusId = 2)
                                   OR EXISTS (SELECT 1 FROM dbo.WN_OneBill_Payments op WITH (NOLOCK) WHERE op.InvoiceId = i.Id AND op.Outcome = 'Applied')
                                 THEN 1 ELSE 0 END AS BIT) AS HasMoney
                  FROM dbo.WN_Invoices i WITH (NOLOCK)
                 WHERE i.Id = @InvoiceId;";
            try
            {
                await using var c = await Open();
                await using var cmd = new SqlCommand(sql, c);
                cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
                await using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return null;
                var row = ToDict(r);
                return new WorkNest.Application.DTOs.InvoiceApproval.InvoiceRevertState
                {
                    InvoiceId = Convert.ToInt32(row["Id"]),
                    InvoiceNumber = row["InvoiceNumber"]?.ToString(),
                    ApprovalStatus = row["ApprovalStatus"]?.ToString(),
                    IsDeleted = Convert.ToBoolean(row["IsDeleted"]),
                    IsCancelled = Convert.ToBoolean(row["IsCancelled"]),
                    OnOneBill = Convert.ToBoolean(row["OnOneBill"]),
                    HasMoney = Convert.ToBoolean(row["HasMoney"])
                };
            }
            catch (SqlException ex) when (IsRevertApprovalMissing(ex))
            {
                throw new WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertDatabaseMissingException(ex);
            }
        }

        public async Task<WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertResult?> RevertInvoiceApprovalDbAsync(int invoiceId, int userId, string? userEmail, string reason)
        {
            // Open() sets the audit session context (AppUserId / AppUserEmail / SourceApp) from the signed-in user, the same
            // way InvoiceController.SetAuditContextAsync does, so TR_WN_Invoices_Audit records who made the change.
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Invoices_RevertApproval", c);
                cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
                cmd.Parameters.Add("@UserId", SqlDbType.Int).Value = userId;
                cmd.Parameters.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)userEmail ?? DBNull.Value;
                cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = reason;
                await using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return null;
                var row = ToDict(r);
                return new WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertResult
                {
                    InvoiceId = Convert.ToInt32(row["InvoiceId"]),
                    InvoiceNumber = row["InvoiceNumber"]?.ToString(),
                    OldApprovalStatus = row["OldApprovalStatus"]?.ToString(),
                    NewApprovalStatus = row["NewApprovalStatus"]?.ToString() ?? WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertRules.PendingApproval,
                    CancelledDeliveryRows = row["CancelledDeliveryRows"] is null ? 0 : Convert.ToInt32(row["CancelledDeliveryRows"])
                };
            }
            catch (SqlException ex) when (ex.Number == 50000)   // RAISERROR in the procedure: state 1 = rule, 2 = not found
            {
                throw new WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertException(ex.Message, ex.State, ex);
            }
            catch (SqlException ex) when (IsRevertApprovalMissing(ex))
            {
                throw new WorkNest.Application.DTOs.InvoiceApproval.InvoiceApprovalRevertDatabaseMissingException(ex);
            }
        }

        public async Task<WorkNest.Application.DTOs.Invoice.UpdateInvoiceIssueDateResult?> UpdateInvoiceIssueDateDbAsync(int invoiceId, DateTime newIssueDate, string reason, int updatedBy, string? updatedByEmail)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Invoices_UpdateIssueDate", c);
            cmd.Parameters.Add("@InvoiceId", SqlDbType.Int).Value = invoiceId;
            cmd.Parameters.Add("@NewIssueDate", SqlDbType.Date).Value = newIssueDate.Date;
            cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = reason;
            cmd.Parameters.Add("@UpdatedBy", SqlDbType.Int).Value = updatedBy;
            cmd.Parameters.Add("@UpdatedByEmail", SqlDbType.NVarChar, 256).Value = (object?)updatedByEmail ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            var row = ToDict(r);
            return new WorkNest.Application.DTOs.Invoice.UpdateInvoiceIssueDateResult
            {
                InvoiceId = Convert.ToInt32(row["InvoiceId"]),
                InvoiceNumber = row["InvoiceNumber"]?.ToString(),
                IssuedOn = Convert.ToDateTime(row["IssuedOn"]),
                DueOn = Convert.ToDateTime(row["DueOn"]),
                StatusId = Convert.ToByte(row["StatusId"]),
                UpdatedOn = row["UpdatedOn"] is null or DBNull ? null : Convert.ToDateTime(row["UpdatedOn"])
            };
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Items, int Total)> GetFeeReceiptsListDbAsync(int page, int limit, string? search, int? locationId, byte? status, string? allowedLocationIds)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetList", c);
            cmd.Parameters.AddWithValue("@Page", page);
            cmd.Parameters.AddWithValue("@Limit", limit);
            cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Status", (object?)status ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);

            int total = 0;
            var items = new List<IDictionary<string, object?>>();
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                total = r.GetInt32(0);
            }
            if (await r.NextResultAsync())
            {
                items = await ReadAll(r);
            }
            return (items, total);
        }

        public async Task<IDictionary<string, object?>?> GetFeeReceiptByIdDbAsync(int? id, Guid? guid, string? allowedLocationIds)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_GetById", c);
            cmd.Parameters.AddWithValue("@Id", (object?)id ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@IdGUID", (object?)guid ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@AllowedLocationIds", (object?)allowedLocationIds ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            return await r.ReadAsync() ? ToDict(r) : null;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> CreateDueMonthlyFeeReceiptsDbAsync(DateTime today)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_FeeReceipts_CreateDueMonthly", c);
            cmd.Parameters.Add("@Today", SqlDbType.Date).Value = today.Date;
            await using var r = await cmd.ExecuteReaderAsync();
            // [0] the receipts created; [1] (RC_04) the months that failed: InvoiceNumber, MonthNo, Error.
            var created = await ReadAll(r);
            var failed = await r.NextResultAsync() ? await ReadAll(r) : new List<IDictionary<string, object?>>();
            return new MonthlyFeeReceiptRun(created, failed);
        }

        public async Task<(decimal TaxPercentage, bool TaxApplicable)> GetSupportTaxRateAsync(int? locationId = null, int? spaceId = null)
        {
            await using var c = await Open();
            const string sql = @"
DECLARE @ProvinceId INT = 4;
IF @SpaceId IS NOT NULL
BEGIN
    SELECT @ProvinceId = loc.ProvinceId 
    FROM dbo.WN_Spaces s
    JOIN dbo.WN_Locations loc ON loc.Id = s.LocationId
    WHERE s.Id = @SpaceId;
END
ELSE IF @LocationId IS NOT NULL
BEGIN
    SELECT @ProvinceId = loc.ProvinceId 
    FROM dbo.WN_Locations loc
    WHERE loc.Id = @LocationId;
END

IF @ProvinceId IS NULL SET @ProvinceId = 4;

DECLARE @TaxApplicable BIT = 1;
SELECT TOP 1 @TaxApplicable = pct.TaxApplicable
FROM dbo.WN_ProvinceChargeTypeTax pct
WHERE pct.ProvinceId = @ProvinceId AND pct.ChargeTypeId = 4;

DECLARE @TaxPercentage DECIMAL(18,2) = 0.00;
IF @TaxApplicable = 1
BEGIN
    SELECT TOP 1 @TaxPercentage = ISNULL(t.TaxPercentage, 0.00)
    FROM dbo.WN_Tax t
    WHERE t.ProvinceId = @ProvinceId
      AND (t.StartDate IS NULL OR t.StartDate <= CAST(GETDATE() AS DATE))
      AND (t.EndDate IS NULL OR t.EndDate >= CAST(GETDATE() AS DATE))
    ORDER BY t.Id DESC;
END

SELECT ISNULL(@TaxPercentage, 0.00) AS TaxPercentage, ISNULL(@TaxApplicable, 1) AS TaxApplicable;";

            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.AddWithValue("@LocationId", (object?)locationId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SpaceId", (object?)spaceId ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                var pct = Convert.ToDecimal(r["TaxPercentage"]);
                var app = Convert.ToBoolean(r["TaxApplicable"]);
                return (pct, app);
            }
            return (0.00m, false);
        }

        // --- Overview chart drill-down (DASH_02: dbo.WN_Dash_OverviewInvoices / Bookings / Spaces, read-only) ---

        /// <summary>Locations for the DASH_02 procedures: null = every location; an empty list matches none ("-1").</summary>
        private static object OverviewLocationCsv(IReadOnlyCollection<int>? locationIds)
        {
            if (locationIds is null) return DBNull.Value;
            var ids = locationIds.Distinct().ToList();
            return ids.Count == 0 ? "-1" : string.Join(",", ids);
        }

        /// <summary>Runs one DASH_02 procedure and reads every result set; null when it is missing (SQL error 2812: DASH_02 not run).</summary>
        public async Task<int?> GetDashboardNewBookingsDbAsync(IReadOnlyCollection<int>? locationIds, DateTime from, DateTime to)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Dashboard_NewBookings", c);
                cmd.Parameters.Add("@From", SqlDbType.Date).Value = from.Date;
                cmd.Parameters.Add("@To", SqlDbType.Date).Value = to.Date;
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value =
                    locationIds == null ? DBNull.Value : string.Join(",", locationIds);
                return await cmd.ExecuteScalarAsync() is int n ? n : 0;
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; } // procedure missing: DASH_NB_01 not run
        }

        private async Task<List<List<IDictionary<string, object?>>>?> RunOverviewDetailAsync(string procedure, Action<SqlParameterCollection> bind)
        {
            try
            {
                await using var c = await Open();
                await using var cmd = SP(procedure, c);
                cmd.CommandTimeout = 60;
                bind(cmd.Parameters);
                await using var r = await cmd.ExecuteReaderAsync();
                return await ReadResultSets(r);
            }
            catch (SqlException ex) when (ex.Number == 2812) { return null; } // procedure missing: DASH_02 not run
        }

        public Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailInvoicesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            IEnumerable<int> openInvoiceStatusIds, IEnumerable<int> paidStatusIds, IEnumerable<int> voidStatusIds,
            DateTime? monthStart, string? bucket, string? customer, DateTime? from, DateTime? to, int top)
        {
            // Status IDs are ints from code (OrderStatus lookups), never user input.
            static string Csv(IEnumerable<int> ids) => string.Join(",", ids.Distinct());
            return RunOverviewDetailAsync("dbo.WN_Dash_OverviewInvoices", p =>
            {
                p.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = OverviewLocationCsv(locationIds);
                p.Add("@BizNow", SqlDbType.DateTime2).Value = businessNow;
                p.Add("@OpenStatusIds", SqlDbType.NVarChar, 400).Value = Csv(openInvoiceStatusIds);
                p.Add("@PaidStatusIds", SqlDbType.NVarChar, 400).Value = Csv(paidStatusIds);
                p.Add("@VoidStatusIds", SqlDbType.NVarChar, 400).Value = Csv(voidStatusIds);
                p.Add("@MonthStart", SqlDbType.Date).Value = (object?)monthStart?.Date ?? DBNull.Value;
                p.Add("@Bucket", SqlDbType.NVarChar, 20).Value = (object?)bucket ?? DBNull.Value;
                p.Add("@Customer", SqlDbType.NVarChar, 400).Value = (object?)customer ?? DBNull.Value;
                p.Add("@From", SqlDbType.Date).Value = (object?)from?.Date ?? DBNull.Value;
                p.Add("@To", SqlDbType.Date).Value = (object?)to?.Date ?? DBNull.Value;
                p.Add("@Top", SqlDbType.Int).Value = top;
            });
        }

        public async Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailBookingsDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            string list, DateTime monthStart, int top, DateTime? from = null, DateTime? to = null)
        {
            var ranged = from.HasValue && to.HasValue;
            try
            {
                return await RunOverviewDetailAsync("dbo.WN_Dash_OverviewBookings", p =>
                {
                    p.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = OverviewLocationCsv(locationIds);
                    p.Add("@BizNow", SqlDbType.DateTime2).Value = businessNow;
                    p.Add("@List", SqlDbType.NVarChar, 20).Value = list;
                    p.Add("@MonthStart", SqlDbType.Date).Value = monthStart.Date;
                    p.Add("@Top", SqlDbType.Int).Value = top;
                    if (!ranged) return; // sent only with a range, so the month lists work before BK_12
                    p.Add("@From", SqlDbType.Date).Value = from!.Value.Date;
                    p.Add("@To", SqlDbType.Date).Value = to!.Value.Date;
                    // CreatedOn is UTC: the range's business days start this many minutes earlier (as the overview's chart).
                    p.Add("@UtcShift", SqlDbType.Int).Value = (int)_clock.TimeZone.GetUtcOffset(from.Value).TotalMinutes;
                });
            }
            catch (SqlException ex) when (ranged && ex.Number is 8144 or 8145) // BK_12 not run: no @From / @To
            {
                throw new DashboardDatabaseUpdateMissingException(
                    "Database update needed: run the script Database/Booking/BK_12_fixes.txt (new bookings of a custom date range).", ex);
            }
        }

        public Task<List<List<IDictionary<string, object?>>>?> GetOverviewDetailSpacesDbAsync(IReadOnlyCollection<int>? locationIds, DateTime businessNow,
            string list, string? spaceType, DateTime? monthStart, int top) =>
            RunOverviewDetailAsync("dbo.WN_Dash_OverviewSpaces", p =>
            {
                p.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = OverviewLocationCsv(locationIds);
                p.Add("@BizNow", SqlDbType.DateTime2).Value = businessNow;
                p.Add("@List", SqlDbType.NVarChar, 20).Value = list;
                p.Add("@SpaceType", SqlDbType.NVarChar, -1).Value = (object?)spaceType ?? DBNull.Value;
                p.Add("@MonthStart", SqlDbType.Date).Value = (object?)monthStart?.Date ?? DBNull.Value;
                p.Add("@Top", SqlDbType.Int).Value = top;
            });

        // --- Location scope of access cards / attendants / agreements (SEC_LOC_01) ---

        /// <summary>Adds one int parameter per location and returns "@SecLoc0,@SecLoc1,..." ("NULL" = matches nothing).</summary>
        private static string SecLocInList(SqlCommand cmd, IReadOnlyCollection<int> locationIds)
        {
            var names = new List<string>();
            foreach (var id in locationIds.Where(i => i > 0).Distinct())
            {
                var name = "@SecLoc" + names.Count;
                cmd.Parameters.Add(name, SqlDbType.Int).Value = id;
                names.Add(name);
            }
            return names.Count == 0 ? "NULL" : string.Join(",", names);
        }

        public async Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetAccessCardsInLocationsAsync(int page, int limit, string? search,
            int? bookingId, int? customerId, int? spaceId, int? status, IReadOnlyCollection<int> locationIds)
        {
            page = page < 1 ? 1 : page;
            limit = limit < 1 ? 20 : limit;
            await using var c = await Open();
            await using var cmd = new SqlCommand { Connection = c };
            var inList = SecLocInList(cmd, locationIds);
            // Same columns / filters as dbo.WN_AccessCards_GetList, plus the card's location (own, else its space's,
            // else its booking's space's: same rule as RecordScope AccessCard).
            cmd.CommandText = $@"
                SELECT ac.Id, ac.IdGUID, ac.LocationId, l.Name AS LocationName, ac.CustomerId,
                    COALESCE(NULLIF(RTRIM(LTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), ''), u.Name, 'Customer') AS CustomerName,
                    cu.Email AS CustomerEmail,
                    ac.BookingId, ac.SpaceId, s.Name AS SpaceName, s.Code AS SpaceCode, ac.CardNumber, ac.StartDate, ac.EndDate, ac.Status,
                    CASE WHEN ac.Status = 1 THEN 'Active' WHEN ac.Status = 2 THEN 'Restricted' WHEN ac.Status = 3 THEN 'Inactive' ELSE 'Unknown' END AS StatusLabel,
                    ac.CreatedOn, ac.UpdatedOn, COUNT(*) OVER() AS TotalCount
                FROM dbo.WN_AccessCards ac WITH (NOLOCK)
                LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ac.LocationId
                LEFT JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = ac.CustomerId
                LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = cu.UserId
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = ac.SpaceId
                LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = ac.BookingId
                LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId
                WHERE COALESCE(ac.LocationId, s.LocationId, sb.LocationId) IN ({inList})
                  AND (@BookingId IS NULL OR ac.BookingId = @BookingId)
                  AND (@CustomerId IS NULL OR ac.CustomerId = @CustomerId)
                  AND (@SpaceId IS NULL OR ac.SpaceId = @SpaceId)
                  AND (@Status IS NULL OR ac.Status = @Status)
                  AND (@Search IS NULL OR @Search = ''
                       OR ac.CardNumber LIKE '%' + @Search + '%' OR cu.FirstName LIKE '%' + @Search + '%'
                       OR cu.LastName LIKE '%' + @Search + '%' OR cu.Email LIKE '%' + @Search + '%' OR s.Name LIKE '%' + @Search + '%')
                ORDER BY ac.Id DESC
                OFFSET (@Page - 1) * @Limit ROWS FETCH NEXT @Limit ROWS ONLY;";
            cmd.Parameters.Add("@Page", SqlDbType.Int).Value = page;
            cmd.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
            cmd.Parameters.Add("@Search", SqlDbType.NVarChar, 255).Value = (object?)search ?? DBNull.Value;
            cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = (object?)bookingId ?? DBNull.Value;
            cmd.Parameters.Add("@CustomerId", SqlDbType.Int).Value = (object?)customerId ?? DBNull.Value;
            cmd.Parameters.Add("@SpaceId", SqlDbType.Int).Value = (object?)spaceId ?? DBNull.Value;
            cmd.Parameters.Add("@Status", SqlDbType.Int).Value = (object?)status ?? DBNull.Value;
            await using var r = await cmd.ExecuteReaderAsync();
            var rows = await ReadAll(r);
            int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) && t != null ? Convert.ToInt32(t) : rows.Count;
            return (rows, total);
        }

        private async Task<bool> SecLocExistsAsync(string sql, Action<SqlParameterCollection> addParams)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand(sql, c);
            addParams(cmd.Parameters);
            var v = await cmd.ExecuteScalarAsync();
            return v is not null && v is not DBNull && Convert.ToInt32(v) == 1;
        }

        public Task<bool> IsCustomerOfBookingAsync(int bookingId, int customerId) => SecLocExistsAsync(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                  JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = @CustomerId
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
                 WHERE b.Id = @BookingId
                   AND (c.Code = b.CustomerCode OR (c.UserId IS NOT NULL AND c.UserId = b.UserId) OR (u.Email IS NOT NULL AND c.Email = u.Email))
            ) THEN 1 ELSE 0 END;", p =>
            {
                p.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                p.Add("@CustomerId", SqlDbType.Int).Value = customerId;
            });

        public Task<bool> IsSpaceOfBookingAsync(int bookingId, int spaceId) => SecLocExistsAsync(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                 WHERE b.Id = @BookingId
                   AND (b.SpaceId = @SpaceId OR EXISTS (
                        SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                          JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Code = d.SpaceCode
                         WHERE d.BookingGuid = b.IdGUID AND s.Id = @SpaceId))
            ) THEN 1 ELSE 0 END;", p =>
            {
                p.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                p.Add("@SpaceId", SqlDbType.Int).Value = spaceId;
            });

        public Task<bool> IsCustomerOfBookingDetailAsync(int bookingDetailId, int customerId) => SecLocExistsAsync(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                  JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = @CustomerId
                  LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
                 WHERE d.Id = @BookingDetailId
                   AND (c.Code = d.CustomerCode OR c.Code = b.CustomerCode
                        OR (c.UserId IS NOT NULL AND c.UserId = b.UserId) OR (u.Email IS NOT NULL AND c.Email = u.Email))
            ) THEN 1 ELSE 0 END;", p =>
            {
                p.Add("@BookingDetailId", SqlDbType.Int).Value = bookingDetailId;
                p.Add("@CustomerId", SqlDbType.Int).Value = customerId;
            });

        public Task<bool> IsActiveCustomerAttendantAsync(int customerId, int personId) => SecLocExistsAsync(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK)
                 WHERE ca.CustomerId = @CustomerId AND ca.PersonId = @PersonId AND ca.IsActive = 1
            ) THEN 1 ELSE 0 END;", p =>
            {
                p.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                p.Add("@PersonId", SqlDbType.Int).Value = personId;
            });

        public Task<bool> HasBookingAttendantAsync(int bookingDetailId, int customerId, int? personId, bool activeOnly) => SecLocExistsAsync(@"
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                 WHERE ba.BookingDetailId = @BookingDetailId AND ba.CustomerId = @CustomerId
                   AND (@PersonId IS NULL OR ba.PersonId = @PersonId)
                   AND (@ActiveOnly = 0 OR ba.AssignedTo IS NULL
                        OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
            ) THEN 1 ELSE 0 END;", p =>
            {
                p.Add("@BookingDetailId", SqlDbType.Int).Value = bookingDetailId;
                p.Add("@CustomerId", SqlDbType.Int).Value = customerId;
                p.Add("@PersonId", SqlDbType.Int).Value = (object?)personId ?? DBNull.Value;
                p.Add("@ActiveOnly", SqlDbType.Bit).Value = activeOnly;
            });

        public async Task<(bool Exists, List<int> BookingLocationIds, List<int> CustomerIds)> GetPersonScopeAsync(int personId)
        {
            await using var c = await Open();
            const string sql = @"
                SELECT COUNT(1) FROM dbo.WN_Persons p WITH (NOLOCK) WHERE p.PersonId = @PersonId;
                SELECT DISTINCT s.LocationId
                  FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                  JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.Id = ba.BookingDetailId
                  JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
                  JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                 WHERE ba.PersonId = @PersonId AND s.LocationId IS NOT NULL;
                SELECT DISTINCT ca.CustomerId FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK) WHERE ca.PersonId = @PersonId;";
            await using var cmd = new SqlCommand(sql, c);
            cmd.Parameters.Add("@PersonId", SqlDbType.Int).Value = personId;
            await using var r = await cmd.ExecuteReaderAsync();
            var exists = await r.ReadAsync() && r.GetInt32(0) > 0;
            var locations = new List<int>();
            var customers = new List<int>();
            if (await r.NextResultAsync())
                while (await r.ReadAsync()) locations.Add(Convert.ToInt32(r.GetValue(0)));
            if (await r.NextResultAsync())
                while (await r.ReadAsync()) customers.Add(Convert.ToInt32(r.GetValue(0)));
            return (exists, locations, customers);
        }

        public async Task<HashSet<int>> GetBookingDetailIdsInLocationsAsync(IReadOnlyCollection<int> locationIds)
        {
            await using var c = await Open();
            await using var cmd = new SqlCommand { Connection = c };
            var inList = SecLocInList(cmd, locationIds);
            cmd.CommandText = $@"
                SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                  JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
                  JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                 WHERE s.LocationId IN ({inList});";
            var ids = new HashSet<int>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
            return ids;
        }

        public async Task<List<string>> GetQuotationCustomerEmailsAsync(int quotationId)
        {
            await using var c = await Open();
            await using var cmd = SP("dbo.WN_Quotations_GetCustomerEmail", c);
            cmd.Parameters.Add("@QuotationId", SqlDbType.Int).Value = quotationId;
            var emails = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) emails.Add(r.GetString(0).Trim());
            return emails;
        }

        // --- SEC_LOC_02: location-scoped lists (Database/Security/SEC_LOC_02_lists) ---

        /// <summary>
        /// Runs a SEC_LOC_02 procedure. When it is missing (SQL error 2812, script not run): callers without a scope
        /// (locationIds null) get the old procedure's answer; a location-bound caller gets
        /// <see cref="LocationScopeUpdateMissingException"/> (503), never unscoped rows.
        /// </summary>
        private static async Task<T> ScopedOrOldAsync<T>(string? locationIds, Func<Task<T>> scoped, Func<Task<T>> old)
        {
            try
            {
                return await scoped();
            }
            catch (SqlException ex) when (ex.Number == 2812)
            {
                if (locationIds != null) throw new LocationScopeUpdateMissingException(ex);
            }
            return await old();
        }

        public Task<IDictionary<string, object?>?> SearchChallanScopedDbAsync(string query, string? locationIds) =>
            ScopedOrOldAsync(locationIds, async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Challan_SearchScoped", c);
                cmd.Parameters.Add("@Query", SqlDbType.NVarChar, 100).Value = query;
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                return await r.ReadAsync() ? ToDict(r) : null;
            }, () => SearchChallanDbAsync(query));

        public Task<IEnumerable<IDictionary<string, object?>>> GetRecentBookingsScopedAsync(int top, string? locationIds) =>
            ScopedOrOldAsync(locationIds, async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Bookings_GetRecentScoped", c);
                cmd.Parameters.AddWithValue("@Top", top);
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                return (IEnumerable<IDictionary<string, object?>>)await ReadAll(r);
            }, () => GetRecentBookingsAsync(top));

        public Task<IEnumerable<IDictionary<string, object?>>> SearchCustomersScopedAsync(string query, string? locationIds) =>
            ScopedOrOldAsync(locationIds, async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Customers_SearchScoped", c);
                cmd.Parameters.AddWithValue("@Query", query);
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                return (IEnumerable<IDictionary<string, object?>>)await ReadAll(r);
            }, () => SearchCustomersAsync(query));

        public Task<(IEnumerable<IDictionary<string, object?>> Rows, int Total)> GetMembershipsScopedAsync(int page, int limit, string? search, string? locationIds) =>
            ScopedOrOldAsync(locationIds, async () =>
            {
                await using var c = await Open();
                await using var cmd = SP("dbo.WN_Memberships_GetListScoped", c);
                cmd.Parameters.AddWithValue("@Page", page);
                cmd.Parameters.AddWithValue("@Limit", limit);
                cmd.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
                cmd.Parameters.Add("@LocationIds", SqlDbType.NVarChar, -1).Value = (object?)locationIds ?? DBNull.Value;
                await using var r = await cmd.ExecuteReaderAsync();
                var rows = await ReadAll(r);
                int total = rows.Count > 0 && rows[0].TryGetValue("TotalCount", out var t) ? Convert.ToInt32(t) : rows.Count;
                return ((IEnumerable<IDictionary<string, object?>>)rows, total);
            }, () => GetMembershipsAsync(page, limit, search));
    }
}
