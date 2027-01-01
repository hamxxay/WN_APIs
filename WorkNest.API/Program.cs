using System.Text;
using System.Security.Claims;
using FluentValidation;
using FluentValidation.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using WorkNest.API.Configurations;
using WorkNest.API.Middleware;
using WorkNest.API.Security;
using WorkNest.API.Services;
using WorkNest.Application.Interfaces;
using WorkNest.Application.Services;
using WorkNest.Application.Validators;
using WorkNest.Common.Configurations;
using WorkNest.Common.Constants;
using WorkNest.Infrastructure.ExternalServices.Email;
using WorkNest.Infrastructure.ExternalServices.Pdf;
using WorkNest.Infrastructure.ExternalServices.FileStorage;
using WorkNest.Infrastructure.ExternalServices.Hikvision;
using WorkNest.Infrastructure.ExternalServices.Reports;
using WorkNest.Infrastructure.ExternalServices.Unifi;
using WorkNest.Infrastructure.Repositories;
using WorkNest.Infrastructure.Security.Encryption;
using WorkNest.Infrastructure.Security.JWT;

// â”€â”€ Serilog bootstrap â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);
    
    // â”€â”€ Serilog full configuration â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Host.UseSerilog((ctx, lc) =>
        lc.ReadFrom.Configuration(ctx.Configuration));

    // â”€â”€ Controllers + JSON camelCase â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    // FriendlyErrorResultFilter: SQL Server / .NET error text in a failed response is logged and replaced by a friendly message.
    // CeoAccessFilter: a CEO account gets 403 on every endpoint not marked [CeoAllowed] (it only views the CEO dashboard).
    // SalesManagerAccessFilter: likewise a Sales Manager gets 403 on every endpoint not marked [SalesManagerAllowed].
    // AccessOfficerAccessFilter: and an Access Officer on every endpoint not marked [AccessOfficerAllowed].
    // NetworkEngineerAccessFilter: and a Network Engineer on every endpoint not marked [NetworkEngineerAllowed].
    // ReceptionistAccessFilter: and a Receptionist on every endpoint not marked [ReceptionistAllowed].
    builder.Services.AddControllers(o =>
        {
            o.Filters.Add<WorkNest.API.Filters.FriendlyErrorResultFilter>();
            o.Filters.Add<WorkNest.API.Filters.PasswordChangeRequiredFilter>();
            o.Filters.Add<WorkNest.API.Filters.CeoAccessFilter>();
            o.Filters.Add<WorkNest.API.Filters.SalesManagerAccessFilter>();
            o.Filters.Add<WorkNest.API.Filters.AccessOfficerAccessFilter>();
            o.Filters.Add<WorkNest.API.Filters.NetworkEngineerAccessFilter>();
            o.Filters.Add<WorkNest.API.Filters.ReceptionistAccessFilter>();
        })
        .AddJsonOptions(o =>
        {
            o.JsonSerializerOptions.PropertyNamingPolicy  = System.Text.Json.JsonNamingPolicy.CamelCase;
            o.JsonSerializerOptions.DictionaryKeyPolicy   = System.Text.Json.JsonNamingPolicy.CamelCase;
            o.JsonSerializerOptions.Converters.Add(new FlexibleDateTimeJsonConverter());
            o.JsonSerializerOptions.Converters.Add(new FlexibleNullableDateTimeJsonConverter());
        });

    // â”€â”€ FluentValidation â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddFluentValidationAutoValidation();
    builder.Services.AddValidatorsFromAssemblyContaining<UserSyncRequestValidator>();

    // â”€â”€ CORS â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddCorsConfiguration(builder.Configuration);

    // â”€â”€ Rate limiting (built-in; "RateLimiting" config section) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddRateLimitingConfiguration(builder.Configuration);

    // â”€â”€ Reverse proxy: X-Forwarded-For only from "ReverseProxy:TrustedProxies" (default: worknestpk.com relay) â”€
    builder.Services.AddReverseProxyConfiguration(builder.Configuration);

    // â”€â”€ Swagger â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddSwaggerConfiguration();
    builder.Services.AddEndpointsApiExplorer();

    // â”€â”€ Settings â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.Configure<JwtSettings>(
        builder.Configuration.GetSection("JwtSettings"));
    builder.Services.Configure<FileStorageSettings>(
        builder.Configuration.GetSection("FileStorage"));
    builder.Services.Configure<KycStorageSettings>(
        builder.Configuration.GetSection("KycStorage"));
    builder.Services.Configure<PartnerOfferStorageSettings>(
        builder.Configuration.GetSection("PartnerOfferStorage"));

    // â”€â”€ JWT Authentication â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    var jwtSection = builder.Configuration.GetSection("JwtSettings");
    var secretKey  = jwtSection["SecretKey"] ?? throw new Exception("JwtSettings:SecretKey missing");

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey        = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                ValidateIssuer          = true,
                ValidIssuer             = jwtSection["Issuer"],
                ValidateAudience        = true,
                ValidAudience           = jwtSection["Audience"],
                ValidateLifetime        = true,
                ClockSkew               = TimeSpan.Zero,
                RoleClaimType           = ClaimTypes.Role,
                NameClaimType           = ClaimTypes.NameIdentifier
            };

            options.Events = new JwtBearerEvents
            {
                // The token is only read from the Authorization header: ?token= / ?access_token= are not accepted, so a sign-in
                // token never ends up in a URL (server logs, browser history). No client or route needs it.
                // Signed-out tokens, and users deactivated or given another role / location since the token was issued, get a 401.
                OnTokenValidated = context => context.HttpContext.RequestServices
                    .GetRequiredService<TokenSessionValidator>().ValidateAsync(context)
            };
        });
    builder.Services.AddSingleton<IRevokedTokenStore, WorkNest.Infrastructure.Repositories.RevokedTokenRepository>();   // AUD_02
    builder.Services.AddSingleton<TokenSessionValidator>();

    builder.Services.AddAuthorization(options =>
    {
        // Allowed roles: super_admin, admin, sales_executive, sales_manager
        options.AddPolicy("KycAccessPolicy", policy =>
            policy.RequireAssertion(ctx =>
            {
                var roleClaim = ctx.User.FindFirst(ClaimTypes.Role)?.Value 
                             ?? ctx.User.FindFirst("role")?.Value;
                if (string.IsNullOrWhiteSpace(roleClaim)) return false;

                var role = roleClaim.Trim().ToLowerInvariant();
                return role == Roles.SuperAdmin ||
                       role == Roles.Admin ||
                       role == Roles.SalesExecutive ||
                       role == Roles.SalesManager ||
                       role == "superadmin" ||
                       role == "administrator" ||
                       role == "salesexecutive" ||
                       role == "salesmanager" ||
                       role == "1" ||
                       role == "2" ||
                       role == "16" ||
                       role == "18";
            }));

        // Verify and Reject: admin and super_admin, and a sales manager (KycService lets them decide only their own executives' uploads)
        options.AddPolicy("KycVerifyPolicy", policy =>
            policy.RequireAssertion(ctx =>
            {
                var roleClaim = ctx.User.FindFirst(ClaimTypes.Role)?.Value 
                             ?? ctx.User.FindFirst("role")?.Value;
                if (string.IsNullOrWhiteSpace(roleClaim)) return false;

                var role = roleClaim.Trim().ToLowerInvariant();
                return role == Roles.SuperAdmin ||
                       role == Roles.Admin ||
                       role == Roles.SalesManager ||
                       role == "superadmin" ||
                       role == "administrator" ||
                       role == "salesmanager" ||
                       role == "1" ||
                       role == "2" ||
                       role == "18";
            }));

        // Custom invoices (api/custom-invoices/*): a super admin, or an admin a super admin gave the CustomInvoice
        // permission (dbo.WN_UserPermissions, script CI_01_custom_invoice; cached 30 s per user, cleared on a change).
        options.AddPolicy(CustomInvoiceAccessPolicy.Name, policy =>
            policy.RequireAuthenticatedUser().AddRequirements(new CustomInvoiceAccessRequirement()));
    });
    builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, CustomInvoiceAccessHandler>();

    // â”€â”€ Infrastructure Services â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddHttpContextAccessor();
    // One business clock (Pakistan time) for every business date; "Business:TimeZone" defaults to Asia/Karachi.
    builder.Services.AddSingleton<IBusinessClock>(new BusinessClock(builder.Configuration["Business:TimeZone"]).UseAsDefault());
    builder.Services.AddScoped<IDbRepository, DbRepository>();
    builder.Services.AddScoped<IJwtService, JwtService>();
    builder.Services.AddScoped<IEncryptionService, EncryptionService>();
    builder.Services.AddSingleton<IEmailSenderRepository, WorkNest.Infrastructure.Repositories.EmailSenderRepository>();
    builder.Services.AddSingleton<IEmailSenderResolver, WorkNest.Infrastructure.Repositories.EmailSenderResolver>();
    builder.Services.AddScoped<IEmailService, EmailService>();
    builder.Services.AddScoped<IPdfService, PdfService>();
    builder.Services.AddSingleton<IHtmlToPdfService, HtmlToPdfService>();
    builder.Services.AddScoped<IPdfMergeService, PdfMergeService>();
    builder.Services.AddScoped<IKycFileStorage, LocalKycFileStorage>();
    builder.Services.AddSingleton<IHikIsapiClient, HikIsapiClient>();
    // Hikvision machine <-> DB sync (replaces the HIK Node scheduler). Off unless HikSync:Enabled = true.
    var hikSyncOptions = new HikSyncOptions();
    builder.Configuration.GetSection("HikSync").Bind(hikSyncOptions);
    builder.Services.AddSingleton(hikSyncOptions);
    builder.Services.AddSingleton<IHikSyncRepository, HikSyncRepository>();
    builder.Services.AddSingleton<IHikSyncService, HikSyncService>();
    builder.Services.AddSingleton<IUnifiClient, UnifiClient>();
    // Grandstream GWN Cloud (Gwn:* settings, local appsettings only): signed Northbound API client, shared token.
    builder.Services.AddSingleton<IGwnClient>(sp => new WorkNest.Infrastructure.ExternalServices.Gwn.GwnClient(
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<WorkNest.Infrastructure.ExternalServices.Gwn.GwnClient>>()));
    // One Bill (EzPay / 1-Link): OneBill:* settings; dbo.WN_OneBill_*, script OB_01_one_bill.
    // Singleton, so the EzPay token is reused between invoices.
    builder.Services.AddSingleton<IOneBillService, WorkNest.Infrastructure.ExternalServices.OneBill.OneBillService>();

    // â”€â”€ Application Services â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddScoped<IAuthService, AuthService>();
    // Customer temporary passwords (script AUTH_TEMP_01_customer_temp_passwords); 503 on the staff endpoints before it.
    builder.Services.AddScoped<ICustomerLoginRepository, WorkNest.Infrastructure.Repositories.CustomerLoginRepository>();
    builder.Services.AddScoped<ICustomerLoginService, CustomerLoginService>();
    // Customer opening balance (Database/Customers/COB_01..COB_03; super admin, CMS customer page)
    builder.Services.AddScoped<ICustomerOpeningBalanceRepository, WorkNest.Infrastructure.Repositories.CustomerOpeningBalanceRepository>();
    builder.Services.AddScoped<ICustomerOpeningBalanceService, CustomerOpeningBalanceService>();
    // Customer Opening Balance form (accounts system table dbo.CustomersVendorsOB; script CUS_05; super admin, "+ OB" on the CMS customer page)
    builder.Services.AddScoped<ICustomerObRepository, WorkNest.Infrastructure.Repositories.CustomerObRepository>();
    builder.Services.AddScoped<ICustomerObService, CustomerObService>();
    // Roles from dbo.WN_Roles (api/roles, roleDisplayName on sign-in / api/auth/me): dbo.WN_Roles_GetList (script SM_01).
    builder.Services.AddScoped<IRoleService, RoleService>();
    builder.Services.AddScoped<IUserService, UserService>();
    builder.Services.AddScoped<ISpaceService, SpaceService>();
    builder.Services.AddScoped<IBookingService, BookingService>();
    // Free meeting-room hours of a private office (api/booking/meeting-room/*): dbo.WN_MeetingRooms_* (script MR_01_meeting_rooms).
    builder.Services.AddScoped<IMeetingRoomService, MeetingRoomService>();
    builder.Services.AddScoped<IPaymentService, PaymentService>();
    builder.Services.AddScoped<ILocationService, LocationService>();
    builder.Services.AddScoped<ISpaceTypeService, SpaceTypeService>();
    builder.Services.AddScoped<IPricingPlanService, PricingPlanService>();
    builder.Services.AddScoped<IContactService, ContactService>();
    // Message templates (api/message-templates/*, api/contact/{publicId}/whatsapp-message): dbo.WN_MessageTemplates_Get /
    // _Save (script WT_01_whatsapp_template); before WT_01 the default wording from code is used.
    builder.Services.AddScoped<IMessageTemplateRepository, WorkNest.Infrastructure.Repositories.MessageTemplateRepository>();
    builder.Services.AddScoped<IMessageTemplateService, MessageTemplateService>();
    // Complaints (WhatsApp bot + staff) and the WhatsApp bot / Inbox (WhatsApp:* settings, webhook api/whatsapp/webhook).
    builder.Services.AddScoped<IComplaintRepository, WorkNest.Infrastructure.Repositories.ComplaintRepository>();
    builder.Services.AddScoped<IComplaintService, ComplaintService>();
    builder.Services.AddScoped<IChatbotNotifier, WhatsAppComplaintNotifier>();
    builder.Services.AddScoped<IWhatsAppRepository, WorkNest.Infrastructure.Repositories.WhatsAppRepository>();
    builder.Services.AddScoped<IWhatsAppClient, WorkNest.Infrastructure.ExternalServices.WhatsApp.WhatsAppCloudClient>();
    builder.Services.AddScoped<IWhatsAppInboxService, WhatsAppInboxService>();
    builder.Services.AddScoped<IWhatsAppBotService, WhatsAppBotService>();
    builder.Services.AddScoped<WhatsAppFollowUpProcessor>();   // Simple Inquiries follow-up (INQ_01), run by WhatsAppFollowUpService
    builder.Services.AddSingleton<INetworkAlertRepository, WorkNest.Infrastructure.Repositories.NetworkAlertRepository>();   // network outage alerts (NET_ALERT_01)
    builder.Services.AddScoped<NetworkAlertProcessor>();   // run by NetworkAlertService
    // Approvals (api/approvals, api/approvals/public, api/admin/approval-settings): dbo.WN_Approval_* (script APPROVAL_01_approvals).
    // The CMS address in the e-mail links comes from Approvals:CmsBaseUrl (default https://cms.worknestpk.com).
    builder.Services.AddScoped<IApprovalRepository, WorkNest.Infrastructure.Repositories.ApprovalRepository>();
    builder.Services.AddScoped<ApprovalService>();
    // Location-specific invoice content (api/admin/invoice-content; used by every invoice PDF): dbo.WN_InvoiceContentVersions +
    // WN_Invoices.InvoiceContentVersionId (script INVC_01_location_invoice_content). Before the script the PDFs print the built-in wording and the endpoints answer 503.
    builder.Services.AddScoped<WorkNest.Application.InvoiceContent.IInvoiceContentRepository, WorkNest.Infrastructure.Repositories.InvoiceContentRepository>();
    builder.Services.AddScoped<WorkNest.Application.InvoiceContent.IInvoiceContentResolver, WorkNest.Application.InvoiceContent.InvoiceContentResolver>();
    builder.Services.AddScoped<WorkNest.Application.InvoiceContent.InvoiceContentService>();
    // Offers (api/admin/offers, api/offers/running): dbo.WN_Offers + snapshot columns (script OFFER_01_offers); answers "no offer" / 503 before the script.
    builder.Services.AddScoped<IOffersRepository, WorkNest.Infrastructure.Repositories.OffersRepository>();
    // Partner Offers (api/partner-offers for customers, api/admin/partner-offers for super admin / sales executive): dbo.WN_PartnerOffers
    // and its procedures (Database/PartnerOffers/WN_PartnerOffers_Setup.sql); logos outside wwwroot ("PartnerOfferStorage", like KYC). 503 / empty list before the script.
    builder.Services.AddScoped<IPartnerOffersRepository, WorkNest.Infrastructure.Repositories.PartnerOffersRepository>();
    builder.Services.AddSingleton<IPartnerOfferImageStorage, WorkNest.Infrastructure.ExternalServices.FileStorage.LocalPartnerOfferImageStorage>();
    // Discount Caps (api/admin/discount-caps, super admin): dbo.WN_OfferingType.DiscountCap; works before script DISC_01.
    builder.Services.AddScoped<IDiscountCapsRepository, WorkNest.Infrastructure.Repositories.DiscountCapsRepository>();
    // The bot's branch list (active WN_Locations), shared by all requests: re-read every 10 minutes, 3 s time limit.
    builder.Services.AddSingleton<WhatsAppBranchCache>();
    builder.Services.AddScoped<IGalleryService, GalleryService>();
    builder.Services.AddScoped<ISpaceConfigService, SpaceConfigService>();
    builder.Services.AddScoped<IDashboardService, DashboardService>();
    // Main admin dashboard cards / tag lists / inventory table (DASH_01_main_dashboard procedures).
    builder.Services.AddScoped<IMainDashboardRepository, WorkNest.Infrastructure.Repositories.MainDashboardRepository>();
    builder.Services.AddScoped<IMainDashboardService, MainDashboardService>();
    builder.Services.AddScoped<IRoleDashboardRepository, WorkNest.Infrastructure.Repositories.RoleDashboardRepository>();
    builder.Services.AddScoped<IRecordScopeRepository, WorkNest.Infrastructure.Repositories.RecordScopeRepository>(); // location of one record (RecordScopeAttribute)
    builder.Services.AddScoped<IRoleDashboardService, RoleDashboardService>();
    // CEO dashboard (api/ceo/*): stored procedures dbo.WN_Ceo_* (script CEO_01_dashboard_procedures).
    builder.Services.AddScoped<ICeoDashboardRepository, WorkNest.Infrastructure.Repositories.CeoDashboardRepository>();
    builder.Services.AddScoped<ICeoDashboardService, CeoDashboardService>();
    builder.Services.AddScoped<ICeoDiscountsRepository, WorkNest.Infrastructure.Repositories.CeoDiscountsRepository>().AddScoped<ICeoDiscountsService, CeoDiscountsService>(); // CEO Discounts (api/ceo/discounts, DD_01)
    builder.Services.AddScoped<ICeoSeatsRepository, WorkNest.Infrastructure.Repositories.CeoSeatsRepository>().AddScoped<ICeoSeatsService, CeoSeatsService>(); // Seats section (api/ceo/seats, SEAT_01)
    // Sales Manager dashboard (api/sales-manager/*): stored procedures dbo.WN_SalesMgr_* (scripts SM_01_sales_manager,
    // SM_02_sales_manager_desks: desks, no money, and SM_03_sales_manager_complaints: the Complaints section).
    builder.Services.AddScoped<ISalesManagerDashboardRepository, WorkNest.Infrastructure.Repositories.SalesManagerDashboardRepository>();
    builder.Services.AddScoped<ISalesManagerDashboardService, SalesManagerDashboardService>();
    // Access Officer page (api/access-officer/*): dbo.WN_AccessOfficer_Lookup (script AO_01_access_officer); the door
    // access itself reuses the attendants, customer-employees and Hikvision enrolment services below.
    builder.Services.AddScoped<IAccessOfficerRepository, WorkNest.Infrastructure.Repositories.AccessOfficerRepository>();
    builder.Services.AddScoped<IAccessOfficerService, AccessOfficerService>();
    // Front desk (api/reception/*): dbo.WN_Contacts / WN_Bookings columns from script ROLE_01_receptionist (checked at run time).
    builder.Services.AddScoped<IReceptionRepository, WorkNest.Infrastructure.Repositories.ReceptionRepository>();
    builder.Services.AddScoped<IReceptionService, ReceptionService>();
    // Admin list filters + Excel export (status / date range / location on api/booking, quotation, invoice, payment,
    // customer and their .../statuses): new procedures of script LST_01_list_filters, used only when a filter is chosen.
    builder.Services.AddScoped<IListFilterRepository, WorkNest.Infrastructure.Repositories.ListFilterRepository>();
    builder.Services.AddScoped<IListFilterService, ListFilterService>();
    // Delete your own account (api/account/delete-check, api/account/delete; Google Play rule): customers only, through
    // dbo.WN_Account_Delete (script QA_04_account_delete); before QA_04 the check answers "not available yet".
    builder.Services.AddScoped<IAccountDeletionRepository, WorkNest.Infrastructure.Repositories.AccountDeletionRepository>();
    builder.Services.AddScoped<IAccountDeletionService, AccountDeletionService>();
    // 3-month forecast (api/dashboard/forecast) and the weekly super admin report (api/reports/weekly, WeeklyReportService).
    builder.Services.AddScoped<IReportRepository, WorkNest.Infrastructure.Repositories.ReportRepository>();
    builder.Services.AddScoped<IAuditLogRepository, WorkNest.Infrastructure.Repositories.AuditLogRepository>();
    builder.Services.AddScoped<ILoginHistoryService, WorkNest.Infrastructure.Repositories.LoginHistoryService>();
    builder.Services.AddScoped<ILoginHistoryRepository, WorkNest.Infrastructure.Repositories.LoginHistoryRepository>();
    // Cross-site sign-in codes (api/auth/handoff): dbo.WN_AuthHandoff (script AUTH_HANDOFF_01_login_handoff); 503 before it.
    builder.Services.AddScoped<IAuthHandoffRepository, WorkNest.Infrastructure.Repositories.AuthHandoffRepository>();
    builder.Services.AddScoped<IAuthHandoffService, AuthHandoffService>();
    builder.Services.AddScoped<IForecastService, ForecastService>();
    builder.Services.AddScoped<IWeeklyReportGenerator, WeeklyReportGenerator>();
    builder.Services.AddScoped<IPlanFeatureService, PlanFeatureService>();
    builder.Services.AddScoped<IBranchService, BranchService>();
    builder.Services.AddScoped<IFloorService, FloorService>();
    builder.Services.AddScoped<IAmenityService, AmenityService>();
    builder.Services.AddScoped<ICustomerService, CustomerService>();
    builder.Services.AddScoped<IMembershipService, MembershipService>();
    builder.Services.AddScoped<IAccountCoaService, AccountCoaService>();
    builder.Services.AddScoped<IFeeReceiptService, FeeReceiptService>();
    builder.Services.AddScoped<IAmountFieldService, AmountFieldService>();
    builder.Services.AddScoped<IQuotationService, QuotationService>();
    // Quotation discount approval by the sales manager (script QAPR_01_quotation_approval): old behaviour / 503 before it.
    builder.Services.AddScoped<IQuotationApprovalRepository, WorkNest.Infrastructure.Repositories.QuotationApprovalRepository>();
    builder.Services.AddScoped<IQuotationApprovalService, QuotationApprovalService>();
    builder.Services.AddScoped<IRentScheduleRepository, WorkNest.Infrastructure.Repositories.RentScheduleRepository>();   // rent schedule (script CQ_01)
    builder.Services.AddScoped<IQuotationRoomsRepository, WorkNest.Infrastructure.Repositories.QuotationRoomsRepository>();   // multi-room quotations (script MRQ_01)
    builder.Services.AddScoped<IBookingRoomsRepository, WorkNest.Infrastructure.Repositories.BookingRoomsRepository>();   // rooms of a multi-room booking (scripts MRQ_03 to MRQ_14)
    // Rent schedule of bookings (script CQ_01_rent_schedule): old behaviour / 503 before it.
    builder.Services.AddScoped<IRentScheduleBookingRepository, WorkNest.Infrastructure.Repositories.RentScheduleBookingRepository>();
    builder.Services.AddScoped<IBookingEndRepository, WorkNest.Infrastructure.Repositories.BookingEndRepository>();   // End booking (script BE_01)
    builder.Services.AddScoped<IBookingRoomEndRepository, WorkNest.Infrastructure.Repositories.BookingRoomEndRepository>();   // End room of a multi-room booking (scripts MRQ_51 to MRQ_57)
    builder.Services.AddScoped<IBookingEndService, WorkNest.Application.Services.BookingEnds.BookingEndService>();   // End booking: preview / end / cancel / complete due
    builder.Services.AddScoped<IBookingRoomEndService, WorkNest.Application.Services.BookingEnds.BookingRoomEndService>();   // End room of a multi-room booking: context / preview / end / cancel / complete due
    builder.Services.AddScoped<IRecurringInvoicer, RecurringInvoicer>();   // bill-now path of "generate recurring invoice" (also End booking's re-bill)
    builder.Services.AddScoped<IRentScheduleGate, WorkNest.API.Services.RentScheduleGate>();
    builder.Services.AddScoped<IMultiRoomInvoiceRepository, WorkNest.Infrastructure.Repositories.MultiRoomInvoiceRepository>();   // multi-room invoices (scripts MRQ_41, MRQ_42)
    builder.Services.AddScoped<ICombinedInvoiceRepository, WorkNest.Infrastructure.Repositories.CombinedInvoiceRepository>();   // combined invoices: rules' inputs and share rows (scripts CMB_01, CMB_02)
    builder.Services.AddScoped<WorkNest.API.Services.ICombinedInvoiceBuilder, WorkNest.API.Services.CombinedInvoiceBuilder>();   // combined invoices: one invoice for a customer's bookings (2.5; scripts CMB_40, CMB_42, CMB_43)
    builder.Services.AddScoped<IBillingSettingsRepository, WorkNest.Infrastructure.Repositories.BillingSettingsRepository>();   // billing settings: the combined-invoice switch (2.8)
    builder.Services.AddScoped<WorkNest.Application.Services.CombinedInvoices.ICombinedInvoiceForecaster, WorkNest.Application.Services.CombinedInvoices.CombinedInvoiceForecaster>();   // combined invoices: the forecast for staff (3.1)
    builder.Services.AddScoped<WorkNest.Application.Services.CombinedInvoices.ICombinedInvoicePreviewer, WorkNest.Application.Services.CombinedInvoices.CombinedInvoicePreviewer>();   // combined invoices: the super admin preview of a month
    builder.Services.AddScoped<WorkNest.API.Services.ICombinedInvoiceDraftReader, WorkNest.API.Services.CombinedInvoiceDraftReader>();   // combined invoices: the draft PDF's reads
    builder.Services.AddScoped<WorkNest.API.Services.ICombinedInvoiceDraft, WorkNest.API.Services.CombinedInvoiceDraft>();   // combined invoices: draft PDF for the preview page (read only)
    builder.Services.AddScoped<IBookingScheduleService, WorkNest.Application.Services.BookingSchedules.BookingScheduleService>();
    builder.Services.AddScoped<IAgreementService, AgreementService>();
    // "View and sign your agreement" links (2 days, no login): signed with a key derived from the JWT secret.
    // AgreementLinks:PageUrl overrides the website page (default https://worknestpk.com/sign-agreement).
    builder.Services.AddSingleton<IAgreementLinks>(new AgreementLinks(secretKey, builder.Configuration["AgreementLinks:PageUrl"]));
    builder.Services.AddScoped<ILeaseTemplateService, LeaseTemplateService>();
    builder.Services.AddScoped<IAttendantService, AttendantService>();
    builder.Services.AddScoped<IAttendantAddedInfoRepository, WorkNest.Infrastructure.Repositories.AttendantAddedInfoRepository>();
    builder.Services.AddScoped<IBookingEmployeeRepository, WorkNest.Infrastructure.Repositories.BookingEmployeeRepository>(); // customer "Employees" (EMP_01)
    builder.Services.AddScoped<IBookingEmployeeService, BookingEmployeeService>();
    builder.Services.AddScoped<IAttendanceRepository, WorkNest.Infrastructure.Repositories.AttendanceRepository>(); // customer attendance (ATT_01)
    builder.Services.AddScoped<IAttendanceService, AttendanceService>();
    builder.Services.AddScoped<IAnnouncementService, AnnouncementService>();
    builder.Services.AddScoped<IHikDeviceService, HikDeviceService>();
    builder.Services.AddScoped<IHikEnrollmentService, HikEnrollmentService>();
    builder.Services.AddScoped<IHikStaffService, HikEnrollmentService>();
    builder.Services.AddScoped<IHikAccessSuspensionService, HikEnrollmentService>();
    builder.Services.AddScoped<IHikMobileDoorService, HikEnrollmentService>();
    // Super admin Door control (DOOR_01).
    builder.Services.AddSingleton<IDoorControlRepository, WorkNest.Infrastructure.Repositories.DoorControlRepository>();
    builder.Services.AddSingleton(new WorkNest.Application.Services.DoorUnlockThrottle());
    builder.Services.AddScoped<IDoorControlService, WorkNest.Application.Services.DoorControlService>();
    builder.Services.AddScoped<IChallanService, ChallanService>();
    builder.Services.AddScoped<IOrderStatusService, OrderStatusService>();
    builder.Services.AddScoped<IHikAccessService, HikAccessService>();
    builder.Services.AddScoped<IRoomReportService, RoomReportService>();
    builder.Services.AddScoped<IKycService, KycService>();
    builder.Services.AddScoped<WorkNest.Application.Services.IManagerAlerts, WorkNest.Application.Services.ManagerAlerts>();
    builder.Services.AddScoped<ISecurityDepositReportService, SecurityDepositReportService>();
    builder.Services.AddSingleton<IUnifiService, UnifiService>();
    // Network (UniFi) section of the CEO / Sales Manager dashboards (api/ceo/network, api/sales-manager/network) and the
    // per-site locations (api/unifi/site-locations; dbo.WN_UNIFI_SiteLocations, script NET_01_unifi_site_locations).
    // Grandstream GWN network (api/gwn/*, F-7): dbo.WN_GWN_NetworkLocations / ClientAliases / ActionLog (script
    // GWN_01_grandstream); the CEO / Sales Manager Network section's Gwn part comes from the same service.
    builder.Services.AddScoped<IGwnRepository, WorkNest.Infrastructure.Repositories.GwnRepository>();
    builder.Services.AddSingleton<IGwnService>(sp => new GwnService(sp.GetRequiredService<IGwnClient>(),
        sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<GwnService>>()));
    builder.Services.AddScoped<INetworkDashboardService, NetworkDashboardService>();
    // On/off switch per background service (api/admin/services, super admin): dbo.WN_ServiceSwitches (script
    // SS_01_service_switches), cached 10 s. Singletons, because the hosted services below check them every cycle.
    builder.Services.AddSingleton<IServiceSwitchRepository, WorkNest.Infrastructure.Repositories.ServiceSwitchRepository>();
    builder.Services.AddSingleton<IServiceSwitch, ServiceSwitchService>();
    // Pending emails (Email Sending switch off): dbo.WN_EmailOutbox (script SS_02_email_sending); sent by EmailOutboxService.
    builder.Services.AddSingleton<IEmailOutbox, WorkNest.Infrastructure.Repositories.EmailOutboxRepository>();
    // Custom invoices (api/custom-invoices/*, super admin + permitted admins): dbo.WN_CustomInvoice_* and
    // dbo.WN_UserPermissions_* (script CI_01_custom_invoice); before CI_01 the calls answer 503 "Database update needed".
    builder.Services.AddScoped<ICustomInvoiceRepository, WorkNest.Infrastructure.Repositories.CustomInvoiceRepository>();
    builder.Services.AddScoped<ISecurityDepositAdjustmentRepository, WorkNest.Infrastructure.Repositories.SecurityDepositAdjustmentRepository>();
    builder.Services.AddScoped<ICustomInvoiceAccessService, CustomInvoiceAccessService>();
    builder.Services.AddScoped<ICustomInvoiceService, CustomInvoiceService>();
    builder.Services.AddScoped<ITransferRepository, TransferRepository>();
    builder.Services.AddScoped<IRoomTransferRepository, RoomTransferRepository>();   // one room of a multi-room booking (scripts MRQ_71 to MRQ_74)
    builder.Services.AddScoped<ITransferService, TransferService>();
    builder.Services.AddScoped<IBookingCustomerChangeRepository, WorkNest.Infrastructure.Repositories.BookingCustomerChangeRepository>();
    builder.Services.AddScoped<WorkNest.Application.Services.BookingCustomerChanges.IBookingCustomerChangeService, WorkNest.Application.Services.BookingCustomerChanges.BookingCustomerChangeService>();
    builder.Services.AddScoped<ITransferAddendumPdfService, TransferAddendumPdfService>();
    // Day pass (api/day-passes; script DP_01_day_pass): before the script the endpoints answer 503 "Day passes are not set up on this server yet".
    builder.Services.AddScoped<IDayPassRepository, WorkNest.Infrastructure.Repositories.DayPassRepository>();
    builder.Services.AddScoped<IDayPassService, DayPassService>();
    builder.Services.AddSingleton<IDayPassReceiptPdf, DayPassReceiptPdf>();

    // Notice Period & Settlement
    builder.Services.AddScoped<INoticePeriodRepository, WorkNest.Infrastructure.Repositories.NoticePeriodRepository>();
    builder.Services.AddScoped<INoticePeriodService, NoticePeriodService>();

    // One-Time Discounts (OTD_01_one_time_discounts)
    builder.Services.AddScoped<IOneTimeDiscountRepository, WorkNest.Infrastructure.Repositories.OneTimeDiscountRepository>();
    builder.Services.AddScoped<IOneTimeDiscountService, OneTimeDiscountService>();


    // â”€â”€ Background Hosted Services â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    builder.Services.AddHostedService<BillingAutomationService>();
    builder.Services.AddHostedService<InvoiceDeliveryRetryService>();
    builder.Services.AddHostedService<AnnouncementDeliveryService>();
    builder.Services.AddHostedService<EmailOutboxService>();   // Pending emails: sent once Email Sending is on
    builder.Services.AddHostedService<ChallanAccessSuspensionService>();
    builder.Services.AddHostedService<HikSyncBackgroundService>();
    builder.Services.AddHostedService<BookingAutoConfirmService>();
    builder.Services.AddHostedService<BookingEndCompletionService>();   // BookingEndCompletion switch: every 15 min, completes due booking ends
    builder.Services.AddHostedService<AgreementReminderService>();
    builder.Services.AddHostedService<WeeklyReportService>();   // Reports:Weekly (Monday 09:00 Pakistan time by default)
    builder.Services.AddMemoryCache();
    builder.Services.AddHttpClient();
    // Google's Firebase signing keys: IPv4 first + short timeouts (a hung download used to block every sign-in).
    builder.Services.AddHttpClient(WorkNest.API.Security.FirebaseTokenVerifier.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(WorkNest.API.Security.FirebaseTokenVerifier.CreateKeysHandler);
    builder.Services.AddSingleton<WorkNest.API.Security.FirebaseTokenVerifier>();
    // WhatsApp Cloud API (graph.facebook.com): the same IPv4-first connect as Firebase. With the default client a broken IPv6
    // route used up the whole 20 s timeout, so about 1 in 3 bot replies failed with "WhatsApp could not be reached".
    builder.Services.AddHttpClient(WorkNest.Infrastructure.ExternalServices.WhatsApp.WhatsAppCloudClient.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(WorkNest.API.Security.FirebaseTokenVerifier.CreateKeysHandler);
    builder.Services.AddHostedService<UnifiPollingService>();
    builder.Services.AddHostedService<GwnPollingService>();   // GwnPolling switch; Gwn:Enabled
    builder.Services.AddHostedService<WhatsAppFollowUpService>();   // WhatsAppFollowUp switch; WhatsApp:FollowUpQuietSeconds (120) / FollowUpTickSeconds (30)
    builder.Services.AddHostedService<NetworkAlertService>();   // NetworkAlerts switch; NetworkAlerts:DownMinutes (5) / ReminderHours (6) / TickSeconds (60)
    builder.Services.AddHostedService<QuotationApprovalReminderService>();   // QuotationApprovalReminders switch: 24 h reminders to the sales manager (QAPR_01)
    builder.Services.AddHostedService<ApprovalExpiryService>();   // hourly: expires approvals whose link ran out (APPROVAL_01); quiet before the script
    builder.Services.AddHostedService<OneBillSyncService>();   // OneBill:Enabled (off by default)
    // EzPay payment received: e-mail / WhatsApp to PaymentAlerts:Emails / WhatsAppNumbers (one instance: queue + sender)
    builder.Services.AddSingleton<OnlinePaymentAlertService>();
    builder.Services.AddSingleton<IOnlinePaymentAlerts>(sp => sp.GetRequiredService<OnlinePaymentAlertService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OnlinePaymentAlertService>());
    builder.Services.AddHostedService<MonthlyFeeReceiptService>();
    builder.Services.AddHostedService<DayPassAccessService>();   // removes door access when a day pass ends (HikSync:Enabled server only; Hik Sync switch)
    builder.Services.AddHostedService<TransferExpiryBackgroundService>();   // FeeReceipts:MonthlyEnabled (on by default)

    // â”€â”€ Build â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    var app = builder.Build();
    WorkNest.Application.Helpers.ClientError.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ClientError");

    // â”€â”€ JWT signing key check (logged, never stops the site) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    if (app.Environment.IsProduction())
    {
        var devKey = JwtKeyCheck.DevelopmentKeyFrom(Path.Combine(app.Environment.ContentRootPath, "appsettings.Development.json"));
        var keyWeaknesses = JwtKeyCheck.Weaknesses(secretKey, devKey);
        if (keyWeaknesses.Count > 0)
        {
            Log.Fatal("CRITICAL: JwtSettings:SecretKey is not safe for the live server: {Weaknesses}. Anyone who guesses it can sign in " +
                      "as any user, including super admin. Generate a random key (64 random bytes, base64), put it in JwtSettings:SecretKey " +
                      "(appsettings.json on the server, or the JwtSettings__SecretKey environment variable of the app pool) and recycle the " +
                      "app pool. Everyone then signs in again once.", string.Join("; ", keyWeaknesses));
        }
    }

    // â”€â”€ Forwarded Headers: first, so everything after (rate limits, logs, e-signature IP) sees the real client â”€
    app.UseForwardedHeadersWithConfig();

    // â”€â”€ Path base for IIS sub-application (configurable via appsettings/env) â”€
    var pathBase = builder.Configuration["PathBase"];
    if (!string.IsNullOrWhiteSpace(pathBase))
    {
        app.UsePathBase(pathBase);
    }

    // â”€â”€ Middleware pipeline â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    app.UseStaticFiles();
    app.UseCorsWithConfig();
    
    app.UseRouting();
    app.UseMiddleware<ExceptionMiddleware>();
    app.UseMiddleware<RequestLoggingMiddleware>();

    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("v1/swagger.json", "WorkNest API v1");
        c.RoutePrefix = "swagger";
    });

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
        app.UseHttpsRedirection();
    }
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseRateLimitingWithConfig(); // after routing + auth (per-user partitions), before endpoints
    app.MapControllers();

    // Browser for PDF rendering is lazily initialized on first use in HtmlToPdfService to avoid consuming ~200MB+ RAM at startup.

    Log.Information("WorkNest API starting on {Env}", app.Environment.EnvironmentName);
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "WorkNest API failed to start.");
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>
/// Writes DateTimes for the API. Only real UTC values (DateTimeKind.Utc â€” e.g. UTC audit columns marked by
/// DbDateTimeKinds, DateTime.UtcNow) get a "Z". Unspecified / Local values â€” business wall-clock times in
/// Pakistan time, which is what SQL returns for StartOn, DueOn, IssuedOn â€¦ â€” are written without an offset,
/// so the browser treats them as local wall-clock time instead of shifting them by +5h.
/// </summary>
public static class FlexibleDateTimeJsonWriter
{
    public static void Write(System.Text.Json.Utf8JsonWriter writer, DateTime value)
    {
        writer.WriteStringValue(value.Kind == DateTimeKind.Utc
            ? value.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("yyyy-MM-ddTHH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture));
    }
}

public class FlexibleDateTimeJsonConverter : System.Text.Json.Serialization.JsonConverter<DateTime>
{
    public override DateTime Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.String)
        {
            var str = reader.GetString();
            if (string.IsNullOrWhiteSpace(str)) return default;

            if (DateTime.TryParse(str, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;

            if (DateTime.TryParse(str, out var dtLocal))
                return dtLocal;
        }
        else if (reader.TokenType == System.Text.Json.JsonTokenType.Number)
        {
            if (reader.TryGetInt64(out var unixEpoch))
                return DateTimeOffset.FromUnixTimeMilliseconds(unixEpoch).UtcDateTime;
        }

        return default;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, DateTime value, System.Text.Json.JsonSerializerOptions options)
        => FlexibleDateTimeJsonWriter.Write(writer, value);
}

public class FlexibleNullableDateTimeJsonConverter : System.Text.Json.Serialization.JsonConverter<DateTime?>
{
    public override DateTime? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.Null)
            return null;

        if (reader.TokenType == System.Text.Json.JsonTokenType.String)
        {
            var str = reader.GetString();
            if (string.IsNullOrWhiteSpace(str)) return null;

            if (DateTime.TryParse(str, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
                return dt;

            if (DateTime.TryParse(str, out var dtLocal))
                return dtLocal;
        }

        return null;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, DateTime? value, System.Text.Json.JsonSerializerOptions options)
    {
        if (value.HasValue)
            FlexibleDateTimeJsonWriter.Write(writer, value.Value);
        else
            writer.WriteNullValue();
    }
}


