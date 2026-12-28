-- =====================================================================================================================
-- SQLMOVE_10: batch 10 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the last movable statement of DbRepository.cs and the small repositories. 21 new procedures, each doing what the C# does today:
--   dbo.WN_InvoiceBookings_GetCombinedIds        <- DbRepository.GetCombinedInvoiceBookingsDbAsync (invoices with 2+ bookings)
--   dbo.WN_Reception_GetMeetingRooms             <- ReceptionRepository.GetMeetingRoomsAsync
--   dbo.WN_Reception_GetInvoicesDue              <- ReceptionRepository.GetInvoicesDueAsync
--   dbo.WN_Bookings_SetFreeBookingCreator        <- ReceptionRepository.SetBookingCreatorAsync
--   dbo.WN_Persons_EmailUsedByOther              <- BookingEmployeeRepository.EmailUsedByOtherAsync
--   dbo.WN_SessionContext_SetForUser             <- the audit identity from a user id (AppUserId, that user's e-mail, SourceApp
--                                                   'WebAPI'): SecurityDepositAdjustmentRepository.ExecAsync and
--                                                   BookingEmployeeRepository.SetPersonEmailAsync send the same statements
--                                                   (rule 4)
--   dbo.WN_Persons_SetEmailIfFree                <- BookingEmployeeRepository.SetPersonEmailAsync (identity, then the update)
--   dbo.WN_CustomInvoice_GetInvoiceLocations     <- CustomInvoiceRepository.GetInvoiceLocationsAsync
--   dbo.WN_CustomInvoice_GetCustomerLocations    <- CustomInvoiceRepository.GetCustomerLocationsAsync
--   dbo.WN_EmailSenders_Get                      <- EmailSenderRepository.GetAllAsync and the read-back of SaveAsync (rule 3)
--   dbo.WN_EmailSenders_Save                     <- EmailSenderRepository.SaveAsync (update, else insert)
--   dbo.WN_Attendance_GetOwnPeopleKeys           <- AttendanceRepository.GetOwnPeopleKeysAsync
--   dbo.WN_HIK_Users_GetNamesByNos               <- AttendanceRepository.GetEmployeeNamesAsync (source 1, the machine rosters)
--   dbo.WN_HIK_PersonMap_GetNamesByNos           <- AttendanceRepository.GetEmployeeNamesAsync (source 2, the dashboard persons)
--   dbo.WN_HIK_KnownUsers_GetNamesByNos          <- AttendanceRepository.GetEmployeeNamesAsync (source 3, the permanent list)
--   dbo.WN_BookingStatuses_GetIdsByCodes         <- SalesManagerDashboardRepository.GetBookingStatusIdsByCodeAsync (INT, any order)
--   dbo.WN_BookingStatuses_GetIdsByCodesSorted   <- CeoDashboardRepository.GetBookingStatusIdsAsync (the TINYINT, by Id)
--   dbo.WN_NoticePeriods_GetBookingId            <- RecordScopeRepository.GetNoticeBookingIdAsync
--   dbo.WN_LoginHistory_HasSignedInBefore        <- LoginHistoryService.HasSignedInBeforeAsync
--   dbo.WN_BillingSettings_GetAll                <- BillingSettingsRepository.GetAllAsync
--   dbo.WN_BillingSettings_Set                   <- BillingSettingsRepository.SetAsync (update with its audit row, one transaction)
-- Existing procedures reused, no new one (rule 2): dbo.WN_SessionContext_Set (SQLMOVE_01) for CustomInvoiceRepository's audit
--   identity (the same statements as DbRepository.Open); dbo.WN_Users_GetIdByEmail for OffersRepository.ResolveUserIdAsync;
--   dbo.WN_Audit_SetSessionContext for the audit identity of BookingCustomerChangeRepository.ApplyAsync ('CustomerChange') and
--   CustomerOpeningBalanceRepository.SetAuditContextAsync ('OpeningBalance').
-- Lists of ids go as one comma-separated text, the customer pairs of GetCustomerLocationsAsync as JSON ([{"u":1,"c":2}]),
--   status codes as a JSON array (a code may hold any character); each code is cut to 50 characters, as its NVARCHAR(50)
--   parameter did.
-- Not moved (rule 8): ReceptionRepository's tours, meeting bookings, check-in / check-out and tour extras (columns chosen by
--   its COL_LENGTH checks); OfferSnapshotStore (catches 207; the table name is chosen in C#); BookingEmployeeRepository.
--   GetHistoryAsync and AttendantAddedInfoRepository.GetAsync (each source catches 207); OneTimeDiscountRepository.
--   GetBookingSummaryDbAsync (InvoiceCoverageSql.SourceAsync). CustomInvoiceRepository keeps "SET QUOTED_IDENTIFIER ON;
--   SET ANSI_NULLS ON;" on the connection: SET options made inside a procedure end with it.
-- A missing table (WN_InvoiceBookings, WN_EmailSenders, WN_HIK_KnownUsers ...) still raises 208 when the procedure runs, or is
--   skipped by the same IF OBJECT_ID check, so the C# fallbacks keep working.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_10_small_repositories.json.
--
-- RUN ORDER: after SQLMOVE_09, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 21 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- The invoices among @InvoiceIds that cover 2 or more bookings (nothing before CMB_01, when there is no share table).
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceBookings_GetCombinedIds
    @InvoiceIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id)
    SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@InvoiceIds, ',') WHERE TRY_CAST(value AS INT) > 0;
    IF OBJECT_ID(N'dbo.WN_InvoiceBookings', N'U') IS NOT NULL
        SELECT InvoiceId FROM dbo.WN_InvoiceBookings WITH (NOLOCK) WHERE InvoiceId IN (SELECT Id FROM @Ids) GROUP BY InvoiceId HAVING COUNT(*) >= 2;
END;
GO
-- Front desk: the active meeting rooms (category 2) of the locations in @Locs ("1,2"; NULL = every location).
CREATE OR ALTER PROCEDURE dbo.WN_Reception_GetMeetingRooms
    @Locs NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.Name, s.Capacity, s.LocationId, l.Name AS LocationName
      FROM dbo.WN_Spaces s WITH (NOLOCK)
      JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
     WHERE s.IsActive = 1 AND st.CategoryId = 2 AND (@Locs IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
     ORDER BY l.Name, s.Name, s.Id
    OPTION (RECOMPILE);
END;
GO
-- Front desk: invoices due on @Day with a balance (not void / cancelled, not waiting for approval) in the locations in @Locs:
-- the invoice's own location, else the location of its booked space.
CREATE OR ALTER PROCEDURE dbo.WN_Reception_GetInvoicesDue
    @Day DATE,
    @Locs NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.InvoiceNumber, u.Name AS CustomerName, i.DueOn, i.BalanceDue
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = i.UserId
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = b.SpaceId
     WHERE i.DueOn = @Day AND i.BalanceDue > 0 AND i.StatusId NOT IN (40, 62)
       AND ISNULL(i.ApprovalStatus, N'') <> N'PendingApproval'
       AND (@Locs IS NULL OR COALESCE(i.LocationId, sp.LocationId) IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
     ORDER BY i.Id
    OPTION (RECOMPILE);
END;
GO
-- Front desk: the staff member who booked a free meeting room for a customer.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetFreeBookingCreator
    @Id INT,
    @By INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET CreatedById = @By WHERE Id = @Id AND IsFree = 1;
END;
GO
-- 1 when another person already has this e-mail (@E: trimmed, lower case), else 0.
CREATE OR ALTER PROCEDURE dbo.WN_Persons_EmailUsedByOther
    @P INT,
    @E NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Persons o WITH (NOLOCK) WHERE o.PersonId <> @P AND LOWER(LTRIM(RTRIM(o.Email))) = @E) THEN 1 ELSE 0 END;
END;
GO
-- The audit identity of a user id, as the audit triggers read it: AppUserId, the user's e-mail (when there is one) and
-- SourceApp 'WebAPI'.
CREATE OR ALTER PROCEDURE dbo.WN_SessionContext_SetForUser
    @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
    EXEC sp_set_session_context @key = N'AppUserId', @value = @UserId;
    DECLARE @UserEmail NVARCHAR(256) = (SELECT TOP 1 Email FROM dbo.WN_Users WITH (NOLOCK) WHERE Id = @UserId);
    IF @UserEmail IS NOT NULL EXEC sp_set_session_context @key = N'AppUserEmail', @value = @UserEmail;
    EXEC sp_set_session_context @key = N'SourceApp', @value = N'WebAPI';
END;
GO
-- A person's e-mail, unless another person has it. Returns the rows changed (0 or 1). The audit trigger sees @U as the actor.
CREATE OR ALTER PROCEDURE dbo.WN_Persons_SetEmailIfFree
    @U INT,
    @P INT,
    @E NVARCHAR(150)
AS
BEGIN
    SET NOCOUNT ON;
    EXEC dbo.WN_SessionContext_SetForUser @UserId = @U;
    UPDATE dbo.WN_Persons SET Email = @E
     WHERE PersonId = @P
       AND NOT EXISTS (SELECT 1 FROM dbo.WN_Persons o WHERE o.PersonId <> @P AND LOWER(LTRIM(RTRIM(o.Email))) = LOWER(@E));
    SELECT @@ROWCOUNT;
END;
GO
-- The location of each invoice: the invoice's own, else the one chosen on the custom invoice (CI_01), else the booking's.
CREATE OR ALTER PROCEDURE dbo.WN_CustomInvoice_GetInvoiceLocations
    @InvoiceIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id)
    SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@InvoiceIds, ',') WHERE TRY_CAST(value AS INT) > 0;
    SELECT i.Id AS InvoiceId, COALESCE(i.LocationId, ci.LocationId, s.LocationId) AS LocationId
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_CustomInvoices ci WITH (NOLOCK) ON ci.InvoiceId = i.Id
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     WHERE i.Id IN (SELECT Id FROM @Ids);
END;
GO
-- The locations of each customer: the user's own, and the locations of the spaces booked by the user or by the customer code.
-- @Pairs: JSON [{"u": userId, "c": customerId or null}].
CREATE OR ALTER PROCEDURE dbo.WN_CustomInvoice_GetCustomerLocations
    @Pairs NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @P TABLE (UserId INT NOT NULL, CustomerId INT NULL);
    INSERT INTO @P (UserId, CustomerId)
    SELECT j.UserId, j.CustomerId FROM OPENJSON(@Pairs) WITH (UserId INT '$.u', CustomerId INT '$.c') j;
    SELECT p.UserId, u.LocationId
      FROM @P p
      JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = p.UserId
     WHERE u.LocationId IS NOT NULL
    UNION
    SELECT p.UserId, s.LocationId
      FROM @P p
      LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = p.CustomerId
      JOIN dbo.WN_Bookings b WITH (NOLOCK)
        ON b.UserId = p.UserId OR (c.Code IS NOT NULL AND c.Code <> N'' AND b.CustomerCode = c.Code)
      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     WHERE s.LocationId IS NOT NULL;
END;
GO
-- The e-mail senders: all of them, or one type (@TypeKey).
CREATE OR ALTER PROCEDURE dbo.WN_EmailSenders_Get
    @TypeKey VARCHAR(40) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TypeKey, Mailbox, FromName, UpdatedBy, UpdatedAt FROM dbo.WN_EmailSenders WITH (NOLOCK)
     WHERE (@TypeKey IS NULL OR TypeKey = @TypeKey)
    OPTION (RECOMPILE);
END;
GO
-- The mailbox and sender name of one e-mail type (update, else insert).
CREATE OR ALTER PROCEDURE dbo.WN_EmailSenders_Save
    @Key VARCHAR(40),
    @Mailbox VARCHAR(20),
    @FromName NVARCHAR(100) = NULL,
    @By NVARCHAR(256) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_EmailSenders WITH (UPDLOCK, HOLDLOCK) SET Mailbox = @Mailbox, FromName = @FromName, UpdatedBy = @By, UpdatedAt = SYSUTCDATETIME() WHERE TypeKey = @Key;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_EmailSenders (TypeKey, Mailbox, FromName, UpdatedBy, UpdatedAt) VALUES (@Key, @Mailbox, @FromName, @By, SYSUTCDATETIME());
END;
GO
-- The customer's own people: the persons ever on its bookings (PersonId) and the holder's CNIC / passport (CnicOrPassport).
CREATE OR ALTER PROCEDURE dbo.WN_Attendance_GetOwnPeopleKeys
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT ba.PersonId, CAST(NULL AS NVARCHAR(100)) AS CnicOrPassport FROM dbo.WN_BookingAttendants ba WITH (NOLOCK) WHERE ba.CustomerId=@CustomerId
    UNION ALL
    SELECT CAST(NULL AS INT), c.CnicOrPassport FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.Id=@CustomerId;
END;
GO
-- Names of machine ids (@Nos: "no1,no2"), source 1: the machine rosters.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_GetNamesByNos
    @Nos NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT u.employee_no AS EmployeeNo, u.name AS Name FROM dbo.WN_HIK_Users u WITH (NOLOCK) WHERE u.employee_no IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@Nos, N','));
END;
GO
-- Names of machine ids, source 2: the persons mapped on the dashboard.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_PersonMap_GetNamesByNos
    @Nos NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT pm.MachineID, p.Name FROM dbo.WN_HIK_PersonMap pm WITH (NOLOCK) JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId=pm.PersonId WHERE pm.MachineID IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@Nos, N','));
END;
GO
-- Names of machine ids, source 3: the permanent list (never purged).
CREATE OR ALTER PROCEDURE dbo.WN_HIK_KnownUsers_GetNamesByNos
    @Nos NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT k.employee_no, k.name FROM dbo.WN_HIK_KnownUsers k WITH (NOLOCK) WHERE k.employee_no IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@Nos, N','));
END;
GO
-- The ids (as INT) of these booking status codes (@Codes: JSON array). Sales manager dashboard.
CREATE OR ALTER PROCEDURE dbo.WN_BookingStatuses_GetIdsByCodes
    @Codes NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(Id AS INT) FROM dbo.WN_BookingStatuses WITH (NOLOCK) WHERE Code IN (SELECT CAST(value AS NVARCHAR(50)) FROM OPENJSON(@Codes));
END;
GO
-- The ids of these booking status codes (@Codes: JSON array), lowest first. CEO dashboard.
CREATE OR ALTER PROCEDURE dbo.WN_BookingStatuses_GetIdsByCodesSorted
    @Codes NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.WN_BookingStatuses WHERE Code IN (SELECT CAST(value AS NVARCHAR(50)) FROM OPENJSON(@Codes)) ORDER BY Id;
END;
GO
-- The booking of a notice period.
CREATE OR ALTER PROCEDURE dbo.WN_NoticePeriods_GetBookingId
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingId FROM dbo.WN_NoticePeriods WITH (NOLOCK) WHERE Id = @Id;
END;
GO
-- 1 when the user signed in before @BeforeUtc (by user id, or by e-mail for a first sign-in that created the user row).
CREATE OR ALTER PROCEDURE dbo.WN_LoginHistory_HasSignedInBefore
    @UserId INT,
    @BeforeUtc DATETIME2,
    @Email NVARCHAR(256) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_LoginHistory WITH (NOLOCK) WHERE UserId = @UserId AND EventType = 'LOGIN' AND EventAt < @BeforeUtc) OR EXISTS (SELECT 1 FROM dbo.WN_LoginHistory WITH (NOLOCK) WHERE UserId IS NULL AND @Email IS NOT NULL AND Email = @Email AND EventType = 'LOGIN' AND EventAt < @BeforeUtc) THEN 1 ELSE 0 END;
END;
GO
-- All billing settings, by key.
CREATE OR ALTER PROCEDURE dbo.WN_BillingSettings_GetAll
AS
BEGIN
    SET NOCOUNT ON;
    SELECT SettingKey, SettingValue, Description, UpdatedOn FROM dbo.WN_BillingSettings WITH (NOLOCK) ORDER BY SettingKey;
END;
GO
-- One billing setting's value, with its audit row, in one transaction. Returns (found 1 / 0, the old value).
CREATE OR ALTER PROCEDURE dbo.WN_BillingSettings_Set
    @Key NVARCHAR(100),
    @Value NVARCHAR(MAX),
    @UserId INT = NULL,
    @UserEmail NVARCHAR(512) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRAN;
    DECLARE @old TABLE (SettingKey NVARCHAR(100), SettingValue NVARCHAR(MAX), Description NVARCHAR(MAX), UpdatedOn DATETIME2);
    UPDATE dbo.WN_BillingSettings SET SettingValue = @Value, UpdatedOn = SYSDATETIME()
        OUTPUT deleted.SettingKey, deleted.SettingValue, deleted.Description, deleted.UpdatedOn INTO @old
        WHERE SettingKey = @Key;
    IF EXISTS (SELECT 1 FROM @old)
        INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ErrorMessage, ErrorSeverity, StackTrace,
                                     ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
        SELECT N'WN_BillingSettings', @Key, 'U',
               (SELECT o.SettingKey, o.SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
               (SELECT @Key AS SettingKey, @Value AS SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
               NULL, NULL, NULL, ISNULL(@UserId, -1), @UserEmail, SYSUTCDATETIME(), N'WorkNest.API'
        FROM @old o;
    COMMIT;
    SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM @old) THEN 1 ELSE 0 END AS INT) AS Found, (SELECT TOP 1 SettingValue FROM @old) AS OldValue;
END;
GO
SELECT name, create_date, modify_date
FROM sys.procedures
WHERE name IN (N'WN_InvoiceBookings_GetCombinedIds', N'WN_Reception_GetMeetingRooms', N'WN_Reception_GetInvoicesDue',
               N'WN_Bookings_SetFreeBookingCreator', N'WN_Persons_EmailUsedByOther', N'WN_SessionContext_SetForUser',
               N'WN_Persons_SetEmailIfFree', N'WN_CustomInvoice_GetInvoiceLocations', N'WN_CustomInvoice_GetCustomerLocations',
               N'WN_EmailSenders_Get', N'WN_EmailSenders_Save', N'WN_Attendance_GetOwnPeopleKeys', N'WN_HIK_Users_GetNamesByNos',
               N'WN_HIK_PersonMap_GetNamesByNos', N'WN_HIK_KnownUsers_GetNamesByNos', N'WN_BookingStatuses_GetIdsByCodes',
               N'WN_BookingStatuses_GetIdsByCodesSorted', N'WN_NoticePeriods_GetBookingId', N'WN_LoginHistory_HasSignedInBefore',
               N'WN_BillingSettings_GetAll', N'WN_BillingSettings_Set')
ORDER BY name;
