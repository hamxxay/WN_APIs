using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using WorkNest.Application.DTOs.PartnerOffers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Partner Offers: the procedures of Database/PartnerOffers/WN_PartnerOffers_Setup.sql. Raw SqlClient, one stored procedure
    /// per call and nothing else (no inline SQL: the write procedures set the audit identity themselves from @UserEmail).
    /// Location lists and the display order go as table-valued parameters (dbo.WN_PartnerOfferLocationIdList / WN_PartnerOfferOrderList).
    /// </summary>
    public sealed class PartnerOffersRepository : IPartnerOffersRepository
    {
        private const int CommandTimeoutSeconds = 15;
        private const string LocationListType = "dbo.WN_PartnerOfferLocationIdList";
        private const string OrderListType = "dbo.WN_PartnerOfferOrderList";
        private readonly string _connectionString;

        public PartnerOffersRepository(IConfiguration configuration)
        {
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is missing.");
        }

        // ── Plumbing ───────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Opens a connection, runs <paramref name="work"/> on the procedure, and turns procedure errors into exceptions.</summary>
        private async Task<T> RunAsync<T>(string procedure, Action<SqlParameterCollection> addParameters, Func<SqlCommand, Task<T>> work, CancellationToken ct)
        {
            try
            {
                await using var c = new SqlConnection(_connectionString);
                await c.OpenAsync(ct);
                await using var cmd = new SqlCommand(procedure, c) { CommandType = CommandType.StoredProcedure, CommandTimeout = CommandTimeoutSeconds };
                addParameters(cmd.Parameters);
                return await work(cmd);
            }
            catch (SqlException ex) when (ex.Number is 208 or 2812 or 2715) { throw new PartnerOffersMissingException(ex); }
            catch (SqlException ex) when (ex.Number == 50000) { throw new PartnerOfferRuleException(ex.Message); }
            catch (SqlException ex) when (ex.Number == 50403) { throw new PartnerOfferForbiddenException(ex.Message); }
            catch (SqlException ex) when (ex.Number == 50404) { throw new PartnerOfferNotFoundException(ex.Message); }
        }

        private static DataTable LocationTable(IEnumerable<int> ids)
        {
            var t = new DataTable();
            t.Columns.Add("LocationId", typeof(int));
            foreach (var id in ids.Where(i => i > 0).Distinct()) t.Rows.Add(id);
            return t;
        }

        private static void AddLocationList(SqlParameterCollection p, string name, IEnumerable<int> ids)
        {
            var tvp = p.Add(name, SqlDbType.Structured);
            tvp.TypeName = LocationListType;
            tvp.Value = LocationTable(ids);
        }

        private static void AddCaller(SqlParameterCollection p, PartnerOfferCaller caller, bool withEmail)
        {
            p.Add("@UserRole", SqlDbType.NVarChar, 50).Value = caller.Role;
            AddLocationList(p, "@UserLocationIds", caller.LocationIds);
            if (withEmail) p.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)caller.Email ?? DBNull.Value;
        }

        private static void AddSaveFields(SqlParameterCollection p, PartnerOfferSaveCommand x)
        {
            p.Add("@CompanyName", SqlDbType.NVarChar, 200).Value = x.CompanyName;
            p.Add("@DiscountTag", SqlDbType.NVarChar, 100).Value = x.DiscountTag;
            p.Add("@ShortDescription", SqlDbType.NVarChar, 400).Value = (object?)x.ShortDescription ?? DBNull.Value;
            p.Add("@FullDetails", SqlDbType.NVarChar, -1).Value = (object?)x.FullDetails ?? DBNull.Value;
            p.Add("@TermsAndConditions", SqlDbType.NVarChar, -1).Value = (object?)x.TermsAndConditions ?? DBNull.Value;
            p.Add("@HowToClaim", SqlDbType.NVarChar, -1).Value = (object?)x.HowToClaim ?? DBNull.Value;
            p.Add("@WebsiteUrl", SqlDbType.NVarChar, 400).Value = (object?)x.WebsiteUrl ?? DBNull.Value;
            p.Add("@ValidAt", SqlDbType.NVarChar, 200).Value = (object?)x.ValidAt ?? DBNull.Value;
            p.Add("@ValidFrom", SqlDbType.Date).Value = x.ValidFrom.HasValue ? x.ValidFrom.Value.Date : DBNull.Value;
            p.Add("@ValidTo", SqlDbType.Date).Value = x.ValidTo.HasValue ? x.ValidTo.Value.Date : DBNull.Value;
            p.Add("@AppliesToAllLocations", SqlDbType.Bit).Value = x.AppliesToAllLocations;
            p.Add("@IsActive", SqlDbType.Bit).Value = x.IsActive;
            AddLocationList(p, "@Locations", x.AppliesToAllLocations ? Array.Empty<int>() : x.LocationIds);
        }

        private static Func<string, object?> Reader(SqlDataReader r)
        {
            var cols = new HashSet<string>(Enumerable.Range(0, r.FieldCount).Select(r.GetName), StringComparer.OrdinalIgnoreCase);
            return n => cols.Contains(n) && !r.IsDBNull(r.GetOrdinal(n)) ? r.GetValue(r.GetOrdinal(n)) : null;
        }

        private static string? DateText(object? v) => v is DateTime d ? d.ToString("yyyy-MM-dd") : null;

        private static void FillCustomerFields(PartnerOfferCustomerDto o, Func<string, object?> v)
        {
            o.Id = Convert.ToInt32(v("Id"));
            o.CompanyName = Convert.ToString(v("CompanyName")) ?? "";
            o.DiscountTag = Convert.ToString(v("DiscountTag")) ?? "";
            o.ShortDescription = Convert.ToString(v("ShortDescription"));
            o.FullDetails = Convert.ToString(v("FullDetails"));
            o.TermsAndConditions = Convert.ToString(v("TermsAndConditions"));
            o.HowToClaim = Convert.ToString(v("HowToClaim"));
            o.WebsiteUrl = Convert.ToString(v("WebsiteUrl"));
            o.ImagePath = Convert.ToString(v("ImagePath"));
            o.ValidAt = Convert.ToString(v("ValidAt"));
            o.ValidFrom = DateText(v("ValidFrom"));
            o.ValidTo = DateText(v("ValidTo"));
        }

        /// <summary>Reads the two result sets of GetAdminList / GetById: the offers, then their locations.</summary>
        private static async Task<List<PartnerOfferAdminDto>> ReadAdminAsync(SqlCommand cmd, CancellationToken ct)
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<PartnerOfferAdminDto>();
            var v = Reader(r);
            while (await r.ReadAsync(ct))
            {
                var o = new PartnerOfferAdminDto();
                FillCustomerFields(o, v);
                o.AppliesToAllLocations = v("AppliesToAllLocations") is { } a && Convert.ToBoolean(a);
                o.IsActive = v("IsActive") is { } ia && Convert.ToBoolean(ia);
                o.DisplayOrder = v("DisplayOrder") is { } d ? Convert.ToInt32(d) : 0;
                o.CreatedAt = v("CreatedAt") as DateTime?;
                o.CreatedBy = v("CreatedBy") is { } cb ? Convert.ToInt32(cb) : null;
                o.CreatedByName = Convert.ToString(v("CreatedByName"));
                o.UpdatedAt = v("UpdatedAt") as DateTime?;
                o.UpdatedBy = v("UpdatedBy") is { } ub ? Convert.ToInt32(ub) : null;
                o.UpdatedByName = Convert.ToString(v("UpdatedByName"));
                list.Add(o);
            }

            if (await r.NextResultAsync(ct))
            {
                var byId = list.ToDictionary(o => o.Id);
                var lv = Reader(r);
                while (await r.ReadAsync(ct))
                {
                    if (byId.TryGetValue(Convert.ToInt32(lv("OfferId")), out var offer))
                        offer.Locations.Add(new PartnerOfferLocationDto
                        {
                            LocationId = Convert.ToInt32(lv("LocationId")),
                            LocationName = Convert.ToString(lv("LocationName"))
                        });
                }
            }
            return list;
        }

        // ── Calls ──────────────────────────────────────────────────────────────────────────────────────────────────

        public Task<IReadOnlyList<PartnerOfferCustomerDto>> GetForCustomerAsync(string? userEmail, CancellationToken ct = default) =>
            RunAsync<IReadOnlyList<PartnerOfferCustomerDto>>("dbo.WN_PartnerOffers_GetForCustomer",
                p => p.Add("@UserEmail", SqlDbType.NVarChar, 256).Value = (object?)userEmail ?? DBNull.Value,
                async cmd =>
                {
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    var v = Reader(r);
                    var list = new List<PartnerOfferCustomerDto>();
                    while (await r.ReadAsync(ct))
                    {
                        var o = new PartnerOfferCustomerDto();
                        FillCustomerFields(o, v);
                        list.Add(o);
                    }
                    return list;
                }, ct);

        public Task<IReadOnlyList<PartnerOfferAdminDto>> GetAdminListAsync(PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync<IReadOnlyList<PartnerOfferAdminDto>>("dbo.WN_PartnerOffers_GetAdminList",
                p => AddCaller(p, caller, withEmail: false),
                async cmd => await ReadAdminAsync(cmd, ct), ct);

        public Task<PartnerOfferAdminDto?> GetByIdAsync(int id, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_GetById",
                p => { p.Add("@Id", SqlDbType.Int).Value = id; AddCaller(p, caller, withEmail: false); },
                async cmd => (await ReadAdminAsync(cmd, ct)).FirstOrDefault(), ct);

        public Task<int> InsertAsync(PartnerOfferSaveCommand command, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_Insert",
                p => { AddSaveFields(p, command); AddCaller(p, caller, withEmail: true); },
                async cmd => Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)), ct);

        public Task UpdateAsync(int id, PartnerOfferSaveCommand command, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_Update",
                p => { p.Add("@Id", SqlDbType.Int).Value = id; AddSaveFields(p, command); AddCaller(p, caller, withEmail: true); },
                async cmd => await cmd.ExecuteNonQueryAsync(ct), ct);

        public Task SetActiveAsync(int id, bool isActive, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_SetActive",
                p =>
                {
                    p.Add("@Id", SqlDbType.Int).Value = id;
                    p.Add("@IsActive", SqlDbType.Bit).Value = isActive;
                    AddCaller(p, caller, withEmail: true);
                },
                async cmd => await cmd.ExecuteNonQueryAsync(ct), ct);

        public Task<int> ReorderAsync(IReadOnlyList<(int OfferId, int DisplayOrder)> order, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_Reorder",
                p =>
                {
                    var t = new DataTable();
                    t.Columns.Add("OfferId", typeof(int));
                    t.Columns.Add("DisplayOrder", typeof(int));
                    foreach (var (offerId, displayOrder) in order) t.Rows.Add(offerId, displayOrder);
                    var tvp = p.Add("@Order", SqlDbType.Structured);
                    tvp.TypeName = OrderListType;
                    tvp.Value = t;
                    AddCaller(p, caller, withEmail: true);
                },
                async cmd => await cmd.ExecuteScalarAsync(ct) is { } n and not DBNull ? Convert.ToInt32(n) : 0, ct);

        public Task<string?> UpdateImageAsync(int id, string? imagePath, PartnerOfferCaller caller, CancellationToken ct = default) =>
            RunAsync("dbo.WN_PartnerOffers_UpdateImage",
                p =>
                {
                    p.Add("@Id", SqlDbType.Int).Value = id;
                    p.Add("@ImagePath", SqlDbType.NVarChar, 400).Value = (object?)imagePath ?? DBNull.Value;
                    AddCaller(p, caller, withEmail: true);
                },
                async cmd => await cmd.ExecuteScalarAsync(ct) is string s ? s : null, ct);
    }
}
