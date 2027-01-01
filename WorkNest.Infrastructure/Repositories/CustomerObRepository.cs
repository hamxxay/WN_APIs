using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Customer;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Customer Opening Balance form over the accounts system's own table and procedures (dbo.CustomersVendorsOB_*,
    /// dbo.CustomerInvoice_*), called as its CustVendOBHelpher does for a customer. Differences, all fixes of that form: the
    /// reference number is saved, a refused second advance is an error, and a delete marks the entry's OWN invoice.
    /// </summary>
    public sealed class CustomerObRepository : ICustomerObRepository
    {
        private const int CommandTimeoutSeconds = 60;
        // The accounts system's codes (GeneralEnums): MStatusEnum, CustomerInvocieTypeEnum, customer = 1 / vendor = 2.
        private const byte Approved = 2, Pending = 5, Deleted = 40, OpeningInvoiceType = 4, CustomerType = 1;
        private const string HasReceipt = "This bill already has a receipt, so it cannot be changed or deleted.";
        private const string HasVoucher = "This bill is already posted to the ledger, so it cannot be changed or deleted.";
        private const string AdvanceUsed = "This advance has already been adjusted against an invoice, so it cannot be changed or deleted.";
        private readonly string _cs;

        public CustomerObRepository(IConfiguration configuration)
        {
            _cs = configuration.GetConnectionString("DefaultConnection")
                  ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new SqlConnection(_cs);
            await c.OpenAsync(ct);
            return c;
        }

        private static SqlCommand Cmd(string sql, SqlConnection c, SqlTransaction? tx, params (string Name, object? Value)[] args)
        {
            var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = CommandTimeoutSeconds };
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            return cmd;
        }

        /// <summary>207 column, 208 table, 2812 procedure: not on this database.</summary>
        private static Exception Map(SqlException ex) => ex.Number is 207 or 208 or 2812 ? new CustomerObNotInstalledException(ex) : ex;

        private static T? Get<T>(SqlDataReader r, string name)
        {
            var i = r.GetOrdinal(name);
            return r.IsDBNull(i) ? default : (T)Convert.ChangeType(r.GetValue(i), Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
        }

        private async Task<List<T>> ListAsync<T>(string sql, Func<SqlDataReader, T> map, CancellationToken ct, params (string, object?)[] args)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await using var cmd = Cmd(sql, c, null, args);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var list = new List<T>();
                while (await r.ReadAsync(ct)) list.Add(map(r));
                return list;
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        // ── Reads ─────────────────────────────────────────────────────────────────────────────────────────────

        public async Task<CustomerObCustomer?> GetCustomerAsync(int customerId, CancellationToken ct = default) =>
            (await ListAsync(@"
                SELECT cu.Id, cu.Code, cv.Id AS CustomerVendorId, u.LocationId AS DefaultLocationId,
                       COALESCE(NULLIF(LTRIM(RTRIM(cu.Company)), N''),
                                NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Code, N'') AS Name
                  FROM dbo.WN_Customers cu
                  LEFT JOIN dbo.CustomersVendors cv ON cv.Id = cu.CustomerVendorId
                  LEFT JOIN dbo.WN_Users u ON u.Id = cu.UserId
                 WHERE cu.Id = @id;",
                r => new CustomerObCustomer
                {
                    Id = Get<int>(r, "Id"), Code = Get<string>(r, "Code"), Name = Get<string>(r, "Name") ?? "",
                    CustomerVendorId = Get<int?>(r, "CustomerVendorId"), DefaultLocationId = Get<int?>(r, "DefaultLocationId")
                }, ct, ("@id", customerId))).FirstOrDefault();

        public Task<List<CustomerObLocation>> GetLocationsAsync(int customerId, CancellationToken ct = default) =>
            ListAsync(@"
                SELECT l.Id, CAST(l.Name AS NVARCHAR(200)) AS Name, l.CompanyId, l.BranchId,
                       DATEADD(DAY, -1, CAST(co.PeriodStartDate AS DATE)) AS MinDate,
                       CASE WHEN bk.Id IS NULL THEN 0 ELSE 1 END AS HasBooking,
                       (SELECT a.Id FROM dbo.AccountsCOA a WHERE a.Id = COALESCE(ra.AccountReceivableId, mp.AccountReceivableId)) AS AccountId
                  FROM dbo.WN_Locations l
                  JOIN dbo.Company co ON co.Id = l.CompanyId
                 OUTER APPLY (SELECT TOP 1 b.Id
                                FROM dbo.WN_Customers cu
                                JOIN dbo.WN_Bookings b ON b.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND b.UserId = cu.UserId)
                                JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId
                               WHERE cu.Id = @id AND s.LocationId = l.Id AND ISNULL(b.IsDeleted, 0) = 0
                               ORDER BY b.Id DESC) bk
                 OUTER APPLY (SELECT x.AccountReceivableId
                                FROM dbo.WN_Invoice_ResolveAccounts(bk.Id, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE)) x) ra
                 OUTER APPLY (SELECT TOP 1 m.AccountReceivableId
                                FROM dbo.WN_ChargeTypeAccountMapping m
                               WHERE m.LocationId = l.Id AND m.ChargeTypeId = 1 AND m.AccountReceivableId > 0
                               ORDER BY m.EffectiveFrom DESC, m.Id DESC) mp
                 WHERE l.BranchId IS NOT NULL AND ISNULL(l.IsActive, 1) = 1
                 ORDER BY l.Name;",
                r => new CustomerObLocation
                {
                    Id = Get<int>(r, "Id"), Name = Get<string>(r, "Name") ?? "", CompanyId = Get<int>(r, "CompanyId"), BranchId = Get<int>(r, "BranchId"),
                    MinDate = Get<DateTime?>(r, "MinDate"), HasBooking = Get<bool>(r, "HasBooking"), AccountId = Get<int?>(r, "AccountId")
                }, ct, ("@id", customerId));

        public async Task<(List<CustomerObOption> TransTypes, List<CustomerObOption> Provinces)> GetListsAsync(CancellationToken ct = default)
        {
            static CustomerObOption Option(SqlDataReader r) => new() { Id = Get<int>(r, "Id"), Name = (Get<string>(r, "Description") ?? "").Trim() };
            return (await ListAsync("EXEC dbo.TaxType_GetAll;", Option, ct), await ListAsync("EXEC dbo.ProvinceState_GetAll;", Option, ct));
        }

        /// <summary>Why entry ob cannot be changed any more (0 = it can): 1 receipt, 2 voucher, 3 advance adjusted. Same tests as the old form.</summary>
        private const string LockSql = @"
            CASE WHEN EXISTS (SELECT 1 FROM dbo.ReceiptsDetail rd JOIN dbo.Receipts rc ON rc.Id = rd.ReceiptId
                               WHERE rd.CustomerInvoiceId = ob.CustomerInvoiceId AND ISNULL(rc.ReceiptsStatus, 0) NOT IN (3, 40)) THEN 1
                 WHEN EXISTS (SELECT 1 FROM dbo.CustomerInvoice ci WHERE ci.Id = ob.CustomerInvoiceId AND ci.VoucherId IS NOT NULL) THEN 2
                 WHEN ob.Type = 'Advance' AND EXISTS (SELECT 1 FROM dbo.CustomerInvoice ci
                               WHERE ci.CustomerId = ob.CustomersVendorsId AND ci.AdvanceAdjustOB > 0
                                 AND ISNULL(ci.CustomerInvoiceStatus, 0) NOT IN (3, 40)) THEN 3
                 ELSE 0 END";

        private static string? LockText(int code) => code switch { 1 => HasReceipt, 2 => HasVoucher, 3 => AdvanceUsed, _ => null };

        public async Task<List<CustomerObEntryDto>> GetEntriesAsync(int customerVendorId, CancellationToken ct = default)
        {
            var list = await ListAsync("EXEC dbo.CustomersVendorsOB_GetListByCustVendId @CustVenId = @cv, @CustVendTypeId = 1, @BranchId = 0;",
                r => new CustomerObEntryDto
                {
                    Id = Get<int>(r, "Id"), Date = Get<DateTime?>(r, "TransDate"), ReferenceNo = Get<string>(r, "RefNo"), Amount = Get<decimal>(r, "Amount"),
                    Type = Get<string>(r, "Type"), TransTypeId = Get<int?>(r, "PurchaseSalesTypeId"), TransType = Get<string>(r, "PurchaseSalesType"),
                    ProvinceId = Get<int?>(r, "ProvinceId"), Province = Get<string>(r, "Province"), Branch = Get<string>(r, "Branch"), CompanyId = Get<int?>(r, "CompanyId")
                }, ct, ("@cv", customerVendorId));
            if (list.Count == 0) return list;

            var more = (await ListAsync($@"
                SELECT ob.Id, DATEADD(DAY, -1, CAST(co.PeriodStartDate AS DATE)) AS MinDate, {LockSql} AS LockCode
                  FROM dbo.CustomersVendorsOB ob LEFT JOIN dbo.Company co ON co.Id = ob.CompanyId
                 WHERE ob.CustomersVendorsId = @cv AND ob.CustVendTypeId = 1;",
                r => (Id: Get<int>(r, "Id"), MinDate: Get<DateTime?>(r, "MinDate"), Lock: Get<int>(r, "LockCode")), ct, ("@cv", customerVendorId)))
                .ToDictionary(x => x.Id);
            foreach (var e in list)
                if (more.TryGetValue(e.Id, out var m)) { e.MinDate = m.MinDate; e.LockedReason = LockText(m.Lock); }
            return list.OrderBy(e => e.Date).ThenBy(e => e.Id).ToList();
        }

        // ── Writes ────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>One transaction, one writer per customer at a time (a double click cannot add a second advance), audited as the user.</summary>
        private async Task<T> WriteAsync<T>(string lockKey, int userId, string? email, Func<SqlConnection, SqlTransaction, Task<T>> work, CancellationToken ct)
        {
            try
            {
                await using var c = await OpenAsync(ct);
                await using (var audit = Cmd("EXEC dbo.WN_Audit_SetSessionContext @UserId = @u, @UserEmail = @e, @SourceApp = N'CustomerOB';", c, null, ("@u", userId), ("@e", email)))
                    await audit.ExecuteNonQueryAsync(ct);
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
                await using (var l = Cmd(@"DECLARE @r INT;
                    EXEC @r = sys.sp_getapplock @Resource = @k, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 15000;
                    SELECT @r;", c, tx, ("@k", lockKey)))
                    if (Convert.ToInt32(await l.ExecuteScalarAsync(ct)) < 0)
                        throw new OpeningBalanceRuleException("Someone else is saving this customer's opening balance. Try again.");
                var result = await work(c, tx);
                await tx.CommitAsync(ct);
                return result;   // any exception above: the transaction is rolled back when it is disposed
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        /// <summary>
        /// Calls an accounts system procedure with every parameter it has on this database: the ones named here get their value,
        /// all others NULL (its parameters have no defaults, and dbo.CustomerInvoice_Insert has 56). Returns the first value it selects.
        /// </summary>
        private static async Task<object?> ProcAsync(string name, SqlConnection c, SqlTransaction tx, CancellationToken ct, params (string Name, object? Value)[] args)
        {
            await using var cmd = new SqlCommand(name, c, tx) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
            var known = new List<string>();
            await using (var q = Cmd("SELECT name FROM sys.parameters WHERE object_id = OBJECT_ID(@p) AND parameter_id > 0 ORDER BY parameter_id;", c, tx, ("@p", name)))
            await using (var r = await q.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) known.Add(r.GetString(0));
            if (known.Count == 0) throw new CustomerObNotInstalledException();
            var values = args.ToDictionary(a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase);
            if (values.Keys.FirstOrDefault(k => !known.Contains(k, StringComparer.OrdinalIgnoreCase)) is { } missing)
                throw new InvalidOperationException($"{name} has no parameter {missing} on this database.");
            foreach (var p in known) cmd.Parameters.AddWithValue(p, values.GetValueOrDefault(p) ?? DBNull.Value);

            // Every result set is read to the end: an error raised after the first one must not be lost.
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            object? first = null;
            do { while (await reader.ReadAsync(ct)) first ??= reader.IsDBNull(0) ? null : reader.GetValue(0); } while (await reader.NextResultAsync(ct));
            return first;
        }

        public Task<int> InsertAsync(CustomerObCustomer customer, CustomerObLocation location, CustomerObEntry entry, int userId, string? email, CancellationToken ct = default) =>
            WriteAsync($"WN_CustomerOB_{customer.Id}", userId, email, async (c, tx) =>
            {
                var vendorId = customer.CustomerVendorId ?? await CreateVendorAsync(customer.Id, location.Id, userId, c, tx, ct);
                return await InsertEntryAsync(vendorId, location.CompanyId, location.BranchId, location.AccountId, null, entry, userId, c, tx, ct);
            }, ct);

        /// <summary>
        /// The customer's accounting record, made as an invoice makes it (WN_CustomersVendors_SyncOnInvoice, which also saves its id on
        /// the customer). Without a booking that procedure always uses the I-8 company, so a new record gets the chosen location's.
        /// </summary>
        private static async Task<int> CreateVendorAsync(int customerId, int locationId, int userId, SqlConnection c, SqlTransaction tx, CancellationToken ct)
        {
            // It selects the new record's short GUID only when it makes one. Only the customer id is passed: a login or booking could point at another customer.
            var created = await ProcAsync("dbo.WN_CustomersVendors_SyncOnInvoice", c, tx, ct, ("@CustomerId", customerId), ("@CreatedById", userId)) != null;
            await using var find = Cmd("SELECT cv.Id FROM dbo.WN_Customers cu JOIN dbo.CustomersVendors cv ON cv.Id = cu.CustomerVendorId WHERE cu.Id = @id;", c, tx, ("@id", customerId));
            if (await find.ExecuteScalarAsync(ct) is not int vendorId)
                throw new OpeningBalanceRuleException("This customer's accounting record could not be made: another accounting record already has their email, or they have no customer code.");
            if (created)
            {
                await using var place = Cmd(@"UPDATE cv SET cv.CompanyId = l.CompanyId, cv.BranchId = l.BranchId, cv.ProvinceId = l.ProvinceId
                    FROM dbo.CustomersVendors cv JOIN dbo.WN_Locations l ON l.Id = @loc WHERE cv.Id = @cv;", c, tx, ("@loc", locationId), ("@cv", vendorId));
                await place.ExecuteNonQueryAsync(ct);
            }
            return vendorId;
        }

        private static async Task<int> InsertEntryAsync(int vendorId, int? companyId, int? branchId, int? accountId, int? fundId, CustomerObEntry e, int userId,
            SqlConnection c, SqlTransaction tx, CancellationToken ct)
        {
            static string Guid50() => Guid.NewGuid().ToString("N");
            object? invoiceId = null;
            if (e.Type == CustomerObTypes.Bill)
            {
                invoiceId = await ProcAsync("dbo.CustomerInvoice_Insert", c, tx, ct,
                    ("@CustomerId", vendorId), ("@CustomerInvoiceDate", e.Date), ("@TotalAmount", e.Amount), ("@CompanyId", companyId),
                    ("@Status", Approved), ("@CreatedById", userId), ("@ShortGUID", Guid50()), ("@CustomerInvoiceStatus", Pending),
                    ("@BranchId", branchId), ("@FundMangId", fundId), ("@InvoiceType", OpeningInvoiceType), ("@ProvinceId", e.ProvinceId), ("@TaxTypeId", (byte)e.TransTypeId));
                if (invoiceId == null) throw new OpeningBalanceRuleException("The customer invoice of this bill could not be created. Nothing was saved.");
            }
            var id = await ProcAsync("dbo.CustomersVendorsOB_Insert", c, tx, ct,
                ("@TransDate", e.Date), ("@RefNo", e.ReferenceNo), ("@Amount", e.Amount), ("@Type", e.Type), ("@CustomersVendorsId", vendorId),
                ("@AccountId", accountId), ("@CustVendTypeId", CustomerType), ("@CustomerInvoiceId", invoiceId == null ? null : Convert.ToInt32(invoiceId)),
                ("@CompanyId", companyId), ("@CreatedById", userId), ("@ShortGUID", Guid50()), ("@BranchId", branchId), ("@FundMangId", fundId),
                ("@IsMoblizationOB", false), ("@PurchaseSaleTypeId", e.TransTypeId), ("@ProvinceId", e.ProvinceId));
            // 0 = the procedure skipped it: the customer already has an advance.
            return Convert.ToInt32(id ?? 0) is var n and > 0 ? n : throw new OpeningBalanceRuleException("This customer already has an advance. Change that entry instead.");
        }

        private sealed record Stored(int? CompanyId, int? BranchId, int? AccountId, int? FundId, int? InvoiceId);

        private static async Task<Stored> ReadForChangeAsync(int vendorId, int entryId, SqlConnection c, SqlTransaction tx, CancellationToken ct)
        {
            await using var cmd = Cmd($@"SELECT ob.CompanyId, ob.BranchId, ob.AccountId, ob.FundMangId, ob.CustomerInvoiceId, {LockSql} AS LockCode
                FROM dbo.CustomersVendorsOB ob WITH (UPDLOCK, HOLDLOCK)
                WHERE ob.Id = @id AND ob.CustomersVendorsId = @cv AND ob.CustVendTypeId = 1;", c, tx, ("@id", entryId), ("@cv", vendorId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new OpeningBalanceNotFoundException("This opening balance entry was not found for this customer. Refresh the page.");
            if (LockText(Get<int>(r, "LockCode")) is { } reason) throw new OpeningBalanceRuleException(reason);
            return new Stored(Get<int?>(r, "CompanyId"), Get<int?>(r, "BranchId"), Get<int?>(r, "AccountId"), Get<int?>(r, "FundMangId"), Get<int?>(r, "CustomerInvoiceId"));
        }

        public Task<int> UpdateAsync(int customerVendorId, int entryId, CustomerObEntry entry, int userId, string? email, CancellationToken ct = default) =>
            WriteAsync($"WN_CustomerOB_V{customerVendorId}", userId, email, async (c, tx) =>
            {
                var old = await ReadForChangeAsync(customerVendorId, entryId, c, tx, ct);
                if (old.InvoiceId is { } invoice) await ProcAsync("dbo.CustomerInvoice_Deletes", c, tx, ct, ("@Id", invoice));
                await ProcAsync("dbo.CustomersVendorsOB_Deletes", c, tx, ct, ("@Id", entryId));
                return await InsertEntryAsync(customerVendorId, old.CompanyId, old.BranchId, old.AccountId, old.FundId, entry, userId, c, tx, ct);
            }, ct);

        public Task DeleteAsync(int customerVendorId, int entryId, int userId, string? email, CancellationToken ct = default) =>
            WriteAsync($"WN_CustomerOB_V{customerVendorId}", userId, email, async (c, tx) =>
            {
                var old = await ReadForChangeAsync(customerVendorId, entryId, c, tx, ct);
                // Its @CustVendId is the entry's own id.
                await ProcAsync("dbo.CustomersVendorsOB_Delete", c, tx, ct, ("@CustVendId", entryId), ("@CompanyId", old.CompanyId));
                await using var left = Cmd("SELECT COUNT(*) FROM dbo.CustomersVendorsOB WHERE Id = @id;", c, tx, ("@id", entryId));
                if (Convert.ToInt32(await left.ExecuteScalarAsync(ct)) > 0) throw new OpeningBalanceRuleException("This entry could not be deleted. Nothing was changed.");
                if (old.InvoiceId is { } invoice)
                    await ProcAsync("dbo.CustomerInvoice_UpdateInvoiceStatus", c, tx, ct, ("@Id", invoice), ("@CustomerInvoiceStatus", Deleted));
                return 0;
            }, ct);
    }
}
