using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Booking customer change (Database/Booking/BCC_01): dbo.WN_BookingCustomerChange_Run (preview / apply in one transaction),
    /// the request procedures and dbo.WN_BookingCustomerChange_List. The audit session context is set before an apply.
    /// </summary>
    public sealed class BookingCustomerChangeRepository : IBookingCustomerChangeRepository
    {
        private const int CommandTimeoutSeconds = 120;
        private readonly string _cs;

        public BookingCustomerChangeRepository(IConfiguration configuration)
        {
            _cs = configuration.GetConnectionString("DefaultConnection")
                  ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        private async Task<SqlConnection> OpenAsync()
        {
            var c = new SqlConnection(_cs);
            await c.OpenAsync();
            return c;
        }

        private static SqlCommand Proc(string name, SqlConnection c) =>
            new(name, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };

        private static Exception Map(SqlException ex) => ex.Number switch
        {
            208 or 2812 => new CustomerChangeNotInstalledException(ex),
            50000 => new CustomerChangeRuleException(ex.Message),
            _ => ex
        };

        private static object Db(object? v) => v ?? DBNull.Value;

        private static T? Get<T>(IDataRecord r, string name)
        {
            int i;
            try { i = r.GetOrdinal(name); } catch (IndexOutOfRangeException) { return default; }
            if (r.IsDBNull(i)) return default;
            var v = r.GetValue(i);
            var t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(v, t);
        }

        private static bool HasColumn(IDataRecord r, string name)
        {
            for (var i = 0; i < r.FieldCount; i++)
                if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public async Task<CustomerChangePreview> PreviewAsync(int bookingId, int newCustomerId, string mode)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = Proc("dbo.WN_BookingCustomerChange_Run", c);
                cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                cmd.Parameters.Add("@NewCustomerId", SqlDbType.Int).Value = newCustomerId;
                cmd.Parameters.Add("@Mode", SqlDbType.VarChar, 20).Value = mode;
                cmd.Parameters.Add("@PreviewOnly", SqlDbType.Bit).Value = true;
                await using var r = await cmd.ExecuteReaderAsync();

                var p = new CustomerChangePreview { BookingId = bookingId, NewCustomerId = newCustomerId, Mode = mode };
                if (await r.ReadAsync())
                {
                    p.Error = Get<string>(r, "Error");
                    p.SpaceName = Get<string>(r, "SpaceName");
                    p.LocationId = Get<int?>(r, "LocationId");
                    p.EffectiveDate = Get<DateTime?>(r, "EffectiveDate");
                    p.BookingStartOn = Get<DateTime?>(r, "BookingStartOn");
                    p.BookingEndOn = Get<DateTime?>(r, "BookingEndOn");
                    p.OldCustomerId = Get<int?>(r, "OldCustomerId");
                    p.OldCustomerCode = Get<string>(r, "OldCustomerCode");
                    p.OldCustomerName = Get<string>(r, "OldCustomerName");
                    p.OldCustomerEmail = Get<string>(r, "OldCustomerEmail");
                    p.NewCustomerCode = Get<string>(r, "NewCustomerCode");
                    p.NewCustomerName = Get<string>(r, "NewCustomerName");
                    p.NewCustomerEmail = Get<string>(r, "NewCustomerEmail");
                    p.InvoicesMoved = Get<int?>(r, "InvoicesMoved") ?? 0;
                    p.BalanceMoved = Get<decimal?>(r, "BalanceMoved") ?? 0;
                    p.LedgerMoved = Get<decimal?>(r, "LedgerMoved") ?? 0;
                    p.DepositMoved = Get<decimal?>(r, "DepositMoved") ?? 0;
                    p.TransferCreditMoved = Get<decimal?>(r, "TransferCreditMoved") ?? 0;
                    p.EmployeeCount = Get<int?>(r, "EmployeeCount") ?? 0;
                    p.AgreementCount = Get<int?>(r, "AgreementCount") ?? 0;
                    p.NewCustomerHasLedgerAccount = Get<bool?>(r, "NewCustomerHasLedgerAccount") ?? false;
                }
                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                        p.Invoices.Add(new CustomerChangeInvoice
                        {
                            InvoiceId = Get<int>(r, "InvoiceId"),
                            InvoiceNumber = Get<string>(r, "InvoiceNumber"),
                            PeriodStart = Get<DateTime?>(r, "PeriodStart"),
                            PeriodEnd = Get<DateTime?>(r, "PeriodEnd"),
                            GrandTotal = Get<decimal?>(r, "GrandTotal") ?? 0,
                            PaidTotal = Get<decimal?>(r, "PaidTotal") ?? 0,
                            Balance = Get<decimal?>(r, "Balance") ?? 0,
                            LedgerAmount = Get<decimal?>(r, "LedgerAmount") ?? 0,
                            Cancelled = Get<bool?>(r, "Cancelled") ?? false,
                        });
                }
                return p;
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task<CustomerChangeApplied> ApplyAsync(int bookingId, int newCustomerId, string mode, string? reason, int actorId,
            string? actorEmail, int? requestId = null, DateTime? expectedEffectiveDate = null)
        {
            try
            {
                await using var c = await OpenAsync();
                await using (var set = new SqlCommand(@"EXEC sys.sp_set_session_context N'AppUserId', @u;
                    EXEC sys.sp_set_session_context N'AppUserEmail', @e;
                    EXEC sys.sp_set_session_context N'SourceApp', N'CustomerChange';", c))
                {
                    set.Parameters.Add("@u", SqlDbType.Int).Value = actorId;
                    set.Parameters.Add("@e", SqlDbType.NVarChar, 256).Value = Db(actorEmail);
                    await set.ExecuteNonQueryAsync();
                }

                await using var cmd = Proc("dbo.WN_BookingCustomerChange_Run", c);
                cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                cmd.Parameters.Add("@NewCustomerId", SqlDbType.Int).Value = newCustomerId;
                cmd.Parameters.Add("@Mode", SqlDbType.VarChar, 20).Value = mode;
                cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 1000).Value = Db(reason);
                cmd.Parameters.Add("@ActorId", SqlDbType.Int).Value = actorId;
                cmd.Parameters.Add("@ActorEmail", SqlDbType.NVarChar, 256).Value = Db(actorEmail);
                cmd.Parameters.Add("@PreviewOnly", SqlDbType.Bit).Value = false;
                cmd.Parameters.Add("@RequestId", SqlDbType.Int).Value = Db(requestId);
                cmd.Parameters.Add("@ExpectedEffectiveDate", SqlDbType.Date).Value = Db(expectedEffectiveDate?.Date);
                await using var r = await cmd.ExecuteReaderAsync();

                // Nested procedures may return rows of their own first: read to the summary row.
                do
                {
                    if (!HasColumn(r, "ChangeId")) continue;
                    if (!await r.ReadAsync()) break;
                    return new CustomerChangeApplied
                    {
                        ChangeId = Get<int>(r, "ChangeId"),
                        BookingId = Get<int>(r, "BookingId"),
                        NewBookingId = Get<int?>(r, "NewBookingId"),
                        VoucherId = Get<int?>(r, "VoucherId"),
                        VoucherCode = Get<string>(r, "VoucherCode"),
                        EffectiveDate = Get<DateTime?>(r, "EffectiveDate"),
                        InvoicesMoved = Get<int?>(r, "InvoicesMoved") ?? 0,
                        LedgerMoved = Get<decimal?>(r, "LedgerMoved") ?? 0,
                        DepositMoved = Get<decimal?>(r, "DepositMoved") ?? 0,
                        EmployeesMoved = Get<int?>(r, "EmployeesMoved") ?? 0,
                    };
                } while (await r.NextResultAsync());
                throw new InvalidOperationException("The customer change gave no result.");
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task<int> CreateRequestAsync(int bookingId, int newCustomerId, string mode, DateTime? effectiveDate, string? reason,
            int? oldCustomerId, int? locationId, int requestedById)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = Proc("dbo.WN_BookingCustomerChange_RequestCreate", c);
                cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = bookingId;
                cmd.Parameters.Add("@NewCustomerId", SqlDbType.Int).Value = newCustomerId;
                cmd.Parameters.Add("@Mode", SqlDbType.VarChar, 20).Value = mode;
                cmd.Parameters.Add("@EffectiveDate", SqlDbType.Date).Value = Db(effectiveDate?.Date);
                cmd.Parameters.Add("@Reason", SqlDbType.NVarChar, 1000).Value = Db(reason);
                cmd.Parameters.Add("@OldCustomerId", SqlDbType.Int).Value = Db(oldCustomerId);
                cmd.Parameters.Add("@LocationId", SqlDbType.Int).Value = Db(locationId);
                cmd.Parameters.Add("@RequestedById", SqlDbType.Int).Value = requestedById;
                return Convert.ToInt32(await cmd.ExecuteScalarAsync());
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task CloseRequestAsync(int id, string status, int byUserId, string? note)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = Proc("dbo.WN_BookingCustomerChange_RequestClose", c);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = id;
                cmd.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = status;
                cmd.Parameters.Add("@ByUserId", SqlDbType.Int).Value = byUserId;
                cmd.Parameters.Add("@Note", SqlDbType.NVarChar, 1000).Value = Db(note);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task<List<CustomerChangeRecord>> ListAsync(string? status, IReadOnlyCollection<int>? locationIds, int? requestedById,
            int? id = null, int? bookingId = null)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = Proc("dbo.WN_BookingCustomerChange_List", c);
                cmd.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = Db(status);
                cmd.Parameters.Add("@LocationIdsCsv", SqlDbType.NVarChar, -1).Value =
                    locationIds == null ? DBNull.Value : string.Join(",", locationIds);
                cmd.Parameters.Add("@RequestedById", SqlDbType.Int).Value = Db(requestedById);
                cmd.Parameters.Add("@Id", SqlDbType.Int).Value = Db(id);
                cmd.Parameters.Add("@BookingId", SqlDbType.Int).Value = Db(bookingId);
                await using var r = await cmd.ExecuteReaderAsync();
                var list = new List<CustomerChangeRecord>();
                while (await r.ReadAsync())
                    list.Add(new CustomerChangeRecord
                    {
                        Id = Get<int>(r, "Id"),
                        BookingId = Get<int>(r, "BookingId"),
                        NewBookingId = Get<int?>(r, "NewBookingId"),
                        Mode = Get<string>(r, "Mode") ?? "",
                        Status = Get<string>(r, "Status") ?? "",
                        EffectiveDate = Get<DateTime?>(r, "EffectiveDate"),
                        Reason = Get<string>(r, "Reason"),
                        LocationId = Get<int?>(r, "LocationId"),
                        LocationName = Get<string>(r, "LocationName"),
                        SpaceName = Get<string>(r, "SpaceName"),
                        OldCustomerId = Get<int?>(r, "OldCustomerId"),
                        OldCustomerCode = Get<string>(r, "OldCustomerCode"),
                        OldCustomerName = Get<string>(r, "OldCustomerName"),
                        NewCustomerId = Get<int>(r, "NewCustomerId"),
                        NewCustomerCode = Get<string>(r, "NewCustomerCode"),
                        NewCustomerName = Get<string>(r, "NewCustomerName"),
                        RequestedById = Get<int?>(r, "RequestedById"),
                        RequestedByName = Get<string>(r, "RequestedByName"),
                        RequestedAt = Get<DateTime?>(r, "RequestedAt") ?? DateTime.MinValue,
                        DecidedById = Get<int?>(r, "DecidedById"),
                        DecidedByName = Get<string>(r, "DecidedByName"),
                        DecidedAt = Get<DateTime?>(r, "DecidedAt"),
                        DecisionNote = Get<string>(r, "DecisionNote"),
                        AppliedAt = Get<DateTime?>(r, "AppliedAt"),
                        VoucherId = Get<int?>(r, "VoucherId"),
                        VoucherCode = Get<string>(r, "VoucherCode"),
                        InvoicesMoved = Get<int?>(r, "InvoicesMoved"),
                        BalanceMoved = Get<decimal?>(r, "BalanceMoved"),
                        DepositMoved = Get<decimal?>(r, "DepositMoved"),
                        EmployeesMoved = Get<int?>(r, "EmployeesMoved"),
                    });
                return list;
            }
            catch (SqlException ex) { throw Map(ex); }
        }

        public async Task<List<CustomerChangeCustomerOption>> SearchCustomersAsync(string query)
        {
            try
            {
                await using var c = await OpenAsync();
                await using var cmd = Proc("dbo.WN_BookingCustomerChange_SearchCustomers", c);
                cmd.Parameters.Add("@Query", SqlDbType.NVarChar, 200).Value = query ?? "";
                await using var r = await cmd.ExecuteReaderAsync();
                var list = new List<CustomerChangeCustomerOption>();
                while (await r.ReadAsync())
                    list.Add(new CustomerChangeCustomerOption
                    {
                        Id = Get<int>(r, "Id"),
                        Code = Get<string>(r, "Code"),
                        FullName = Get<string>(r, "FullName"),
                        Company = Get<string>(r, "Company"),
                        Email = Get<string>(r, "Email"),
                        PhoneNumber = Get<string>(r, "PhoneNumber"),
                        UserId = Get<int?>(r, "UserId"),
                        IsActive = Get<bool?>(r, "IsActive") ?? true,
                    });
                return list;
            }
            catch (SqlException ex) { throw Map(ex); }
        }
    }
}
