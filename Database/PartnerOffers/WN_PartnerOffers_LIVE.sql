-- =====================================================================================================================
-- WN_PartnerOffers_LIVE: Partner Offers for the LIVE database, in one file.
--   Part 1 = WN_PartnerOffers_Setup.sql (tables, types, audit triggers, function, procedures).
--   Part 2 = WN_PartnerOffers_Seed_MOU.sql (the 9 MOU partner offers).
-- Run the whole file in SSMS on the live database (select all, Execute). Safe to run again: nothing is duplicated.
-- Nothing that already exists is changed. Logos are uploaded afterwards in the CMS (Partner Offers > Edit).
-- Generated from the two files above: change those, not this one.
-- =====================================================================================================================

-- =====================================================================================================================
-- WN_PartnerOffers_Setup: Partner Offers (discounts from companies WorkNest signed an MOU with), shown to customers.
--
-- WHAT THIS SCRIPT DOES, in plain words
--   1. Creates two tables: dbo.WN_PartnerOffers (one row per offer) and dbo.WN_PartnerOfferLocations (which locations an
--      offer is for, when it is not for all locations). No foreign keys, same as the other WN_ tables.
--   2. Creates two table types: dbo.WN_PartnerOfferLocationIdList (a list of location ids) and dbo.WN_PartnerOfferOrderList
--      (offer id + display order, for the Reorder screen).
--   3. Creates the audit triggers on both tables (every insert / update / delete is written to WN_AuditLog, the same
--      trigger as TR_WN_Offers_Audit).
--   4. Creates one helper function and 9 procedures. ALL Partner Offers data access goes through these procedures:
--        WN_PartnerOffers_Manageable      (function) the offers a staff user may see and change
--        WN_PartnerOffers_SetAuditContext who made the change, for the audit triggers
--        WN_PartnerOffers_GetForCustomer  the offers a signed-in customer sees
--        WN_PartnerOffers_GetAdminList    the admin table
--        WN_PartnerOffers_GetById         one offer for the edit form
--        WN_PartnerOffers_Insert / _Update / _SetActive / _Reorder / _UpdateImage
--   Nothing that already exists is changed.
--
-- WHO MAY DO WHAT (checked inside the procedures; the API passes the caller's role and locations from the sign-in token)
--   super_admin      every offer, active or not; may make an offer for all locations or for chosen locations.
--   sales_executive  only offers that are linked ONLY to locations they are assigned to (WN_Users.LocationId plus
--                    WN_UserLocations). Their new offers are never "all locations" and may only use their own locations
--                    (no locations sent = all of theirs).
--   anyone else      refused.
--
-- ERRORS (the API turns them into HTTP status codes)
--   THROW 50000  a rule was broken (missing name, bad dates, ...)        -> 400 with the message
--   THROW 50403  the caller may not see or change this offer             -> 403
--   THROW 50404  the offer does not exist                                -> 404
--
-- BEFORE YOU RUN
--   Run on the TEST database (SAC400) first, then on live. Run the whole file in SSMS (select all, Execute).
--
-- SAFE TO RUN AGAIN: tables and types are created only if missing; the function, triggers and procedures use CREATE OR ALTER.
-- Changing a table type later: drop the procedures that use it first (a type in use cannot be altered).
--
-- Dates are Pakistan dates. Server time zone is never assumed: CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time').
-- =====================================================================================================================

SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.WN_Locations', N'U') IS NULL OR OBJECT_ID(N'dbo.WN_Bookings', N'U') IS NULL
   OR OBJECT_ID(N'dbo.WN_Customers', N'U') IS NULL OR OBJECT_ID(N'dbo.WN_Spaces', N'U') IS NULL
   OR OBJECT_ID(N'dbo.WN_Users', N'U') IS NULL OR OBJECT_ID(N'dbo.WN_AuditLog', N'U') IS NULL
   OR OBJECT_ID(N'dbo.WN_BookingStatuses', N'U') IS NULL
    THROW 50030, N'WN_PartnerOffers_Setup: a required WN_ table is missing (Locations / Bookings / Customers / Spaces / Users / AuditLog / BookingStatuses): wrong database? Nothing was changed.', 1;
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 1. Tables
-- ---------------------------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.WN_PartnerOffers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WN_PartnerOffers (
        Id                    INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_WN_PartnerOffers PRIMARY KEY CLUSTERED,
        CompanyName           NVARCHAR(150)  NOT NULL,
        DiscountTag           NVARCHAR(50)   NOT NULL,          -- e.g. '20% OFF', 'Flat PKR 5,000'
        ShortDescription      NVARCHAR(300)  NULL,              -- shown on the card
        FullDetails           NVARCHAR(MAX)  NULL,              -- the rest is shown in the details dialog
        TermsAndConditions    NVARCHAR(MAX)  NULL,
        HowToClaim            NVARCHAR(MAX)  NULL,
        WebsiteUrl            NVARCHAR(300)  NULL,              -- http:// or https:// only
        ImagePath             NVARCHAR(400)  NULL,              -- logo file name, e.g. '3f2c....webp' (stored outside wwwroot, see PartnerOfferStorage)
        ValidAt               NVARCHAR(150)  NULL,              -- where the partner honours it, e.g. 'I-8 outlet', 'All branches'
        ValidFrom             DATE           NULL,              -- NULL = no start date
        ValidTo               DATE           NULL,              -- NULL = no end date
        AppliesToAllLocations BIT            NOT NULL CONSTRAINT DF_WN_PartnerOffers_AllLocations DEFAULT (1),
        IsActive              BIT            NOT NULL CONSTRAINT DF_WN_PartnerOffers_IsActive DEFAULT (1),
        DisplayOrder          INT            NOT NULL CONSTRAINT DF_WN_PartnerOffers_DisplayOrder DEFAULT (0),
        CreatedAt             DATETIME2(0)   NOT NULL CONSTRAINT DF_WN_PartnerOffers_CreatedAt DEFAULT (SYSDATETIME()),
        CreatedBy             INT            NULL,              -- WN_Users.Id
        UpdatedAt             DATETIME2(0)   NULL,
        UpdatedBy             INT            NULL               -- WN_Users.Id
    );
    CREATE NONCLUSTERED INDEX IX_WN_PartnerOffers_Active_Order ON dbo.WN_PartnerOffers (IsActive, DisplayOrder) INCLUDE (ValidFrom, ValidTo, AppliesToAllLocations);
END
GO

-- ValidAt was added after the first version of this script: add it to a table created before.
IF COL_LENGTH(N'dbo.WN_PartnerOffers', N'ValidAt') IS NULL
    ALTER TABLE dbo.WN_PartnerOffers ADD ValidAt NVARCHAR(150) NULL;
GO

IF OBJECT_ID(N'dbo.WN_PartnerOfferLocations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.WN_PartnerOfferLocations (
        OfferId    INT NOT NULL,                                -- WN_PartnerOffers.Id
        LocationId INT NOT NULL,                                -- WN_Locations.Id
        CONSTRAINT PK_WN_PartnerOfferLocations PRIMARY KEY CLUSTERED (OfferId, LocationId)
    );
    CREATE NONCLUSTERED INDEX IX_WN_PartnerOfferLocations_Location ON dbo.WN_PartnerOfferLocations (LocationId) INCLUDE (OfferId);
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 2. Table types
-- ---------------------------------------------------------------------------------------------------------------------
IF TYPE_ID(N'dbo.WN_PartnerOfferLocationIdList') IS NULL
    CREATE TYPE dbo.WN_PartnerOfferLocationIdList AS TABLE (LocationId INT NOT NULL PRIMARY KEY);
GO

IF TYPE_ID(N'dbo.WN_PartnerOfferOrderList') IS NULL
    CREATE TYPE dbo.WN_PartnerOfferOrderList AS TABLE (OfferId INT NOT NULL PRIMARY KEY, DisplayOrder INT NOT NULL);
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 3. Audit triggers (same pattern as TR_WN_Offers_Audit; who changed it comes from SESSION_CONTEXT, set by
--    WN_PartnerOffers_SetAuditContext at the start of every write procedure).
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER TRIGGER dbo.TR_WN_PartnerOffers_Audit
ON dbo.WN_PartnerOffers
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    DECLARE @UserId INT = CAST(SESSION_CONTEXT(N'AppUserId') AS INT);
    IF @UserId IS NULL SET @UserId = -1;

    DECLARE @UserEmail NVARCHAR(256) = CAST(SESSION_CONTEXT(N'AppUserEmail') AS NVARCHAR(256));
    DECLARE @SourceApp NVARCHAR(50) = CAST(SESSION_CONTEXT(N'SourceApp') AS NVARCHAR(50));
    DECLARE @EntityName NVARCHAR(128) = N'WN_PartnerOffers';
    DECLARE @SysUtc DATETIME2(3) = SYSUTCDATETIME();

    BEGIN TRY
        IF EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        BEGIN
            INSERT INTO dbo.WN_AuditLog (
                EntityName, RecordId, Operation, OldValues, NewValues,
                ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
            )
            SELECT @EntityName, CAST(i.[Id] AS NVARCHAR(64)), 'I', NULL,
                   (SELECT i.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                   NULL, NULL, NULL, @UserId, @UserEmail, @SysUtc, @SourceApp
            FROM inserted i;
        END
        ELSE IF EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
        BEGIN
            INSERT INTO dbo.WN_AuditLog (
                EntityName, RecordId, Operation, OldValues, NewValues,
                ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
            )
            SELECT @EntityName, CAST(i.[Id] AS NVARCHAR(64)), 'U',
                   (SELECT d.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                   (SELECT i.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                   NULL, NULL, NULL, @UserId, @UserEmail, @SysUtc, @SourceApp
            FROM inserted i
            INNER JOIN deleted d ON i.[Id] = d.[Id];
        END
        ELSE IF NOT EXISTS (SELECT 1 FROM inserted) AND EXISTS (SELECT 1 FROM deleted)
        BEGIN
            INSERT INTO dbo.WN_AuditLog (
                EntityName, RecordId, Operation, OldValues, NewValues,
                ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
            )
            SELECT @EntityName, CAST(d.[Id] AS NVARCHAR(64)), 'D',
                   (SELECT d.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), NULL,
                   NULL, NULL, NULL, @UserId, @UserEmail, @SysUtc, @SourceApp
            FROM deleted d;
        END
    END TRY
    BEGIN CATCH
        BEGIN TRY
            INSERT INTO dbo.WN_AuditLog (
                EntityName, RecordId, Operation, OldValues, NewValues,
                ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
            )
            VALUES (@EntityName, 'TRIGGER_ERROR', 'E', NULL, NULL, ERROR_MESSAGE(), 'Error',
                    CONCAT('Line: ', ERROR_LINE(), ' State: ', ERROR_STATE(), ' Procedure: ', ERROR_PROCEDURE()),
                    @UserId, @UserEmail, SYSUTCDATETIME(), @SourceApp);
        END TRY
        BEGIN CATCH
        END CATCH
    END CATCH
END
GO

CREATE OR ALTER TRIGGER dbo.TR_WN_PartnerOfferLocations_Audit
ON dbo.WN_PartnerOfferLocations
AFTER INSERT, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    DECLARE @UserId INT = CAST(SESSION_CONTEXT(N'AppUserId') AS INT);
    IF @UserId IS NULL SET @UserId = -1;

    DECLARE @UserEmail NVARCHAR(256) = CAST(SESSION_CONTEXT(N'AppUserEmail') AS NVARCHAR(256));
    DECLARE @SourceApp NVARCHAR(50) = CAST(SESSION_CONTEXT(N'SourceApp') AS NVARCHAR(50));
    DECLARE @EntityName NVARCHAR(128) = N'WN_PartnerOfferLocations';
    DECLARE @SysUtc DATETIME2(3) = SYSUTCDATETIME();

    BEGIN TRY
        INSERT INTO dbo.WN_AuditLog (
            EntityName, RecordId, Operation, OldValues, NewValues,
            ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
        )
        SELECT @EntityName, CONCAT(i.OfferId, ':', i.LocationId), 'I', NULL,
               (SELECT i.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
               NULL, NULL, NULL, @UserId, @UserEmail, @SysUtc, @SourceApp
        FROM inserted i;

        INSERT INTO dbo.WN_AuditLog (
            EntityName, RecordId, Operation, OldValues, NewValues,
            ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
        )
        SELECT @EntityName, CONCAT(d.OfferId, ':', d.LocationId), 'D',
               (SELECT d.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), NULL,
               NULL, NULL, NULL, @UserId, @UserEmail, @SysUtc, @SourceApp
        FROM deleted d;
    END TRY
    BEGIN CATCH
        BEGIN TRY
            INSERT INTO dbo.WN_AuditLog (
                EntityName, RecordId, Operation, OldValues, NewValues,
                ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
            )
            VALUES (@EntityName, 'TRIGGER_ERROR', 'E', NULL, NULL, ERROR_MESSAGE(), 'Error',
                    CONCAT('Line: ', ERROR_LINE(), ' State: ', ERROR_STATE(), ' Procedure: ', ERROR_PROCEDURE()),
                    @UserId, @UserEmail, SYSUTCDATETIME(), @SourceApp);
        END TRY
        BEGIN CATCH
        END CATCH
    END CATCH
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 4. Helper function: the offers a staff user may see and change.
--    super_admin: every offer. sales_executive: offers that are not "all locations", have at least one location, and whose
--    locations are ALL in the user's locations. Any other role: none.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER FUNCTION dbo.WN_PartnerOffers_Manageable
(
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY
)
RETURNS TABLE
AS
RETURN
    SELECT o.Id
    FROM dbo.WN_PartnerOffers o
    WHERE @UserRole = N'super_admin'
       OR (@UserRole = N'sales_executive'
           AND o.AppliesToAllLocations = 0
           AND EXISTS (SELECT 1 FROM dbo.WN_PartnerOfferLocations pl WHERE pl.OfferId = o.Id)
           AND NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOfferLocations pl
                           WHERE pl.OfferId = o.Id
                             AND pl.LocationId NOT IN (SELECT u.LocationId FROM @UserLocationIds u)));
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 5. Audit identity: writes who is making the change into SESSION_CONTEXT (read by the audit triggers) and returns the
--    caller's WN_Users.Id for CreatedBy / UpdatedBy. Called at the start of every write procedure.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_SetAuditContext
    @UserEmail NVARCHAR(256),
    @UserId    INT OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET @UserId = NULL;
    IF @UserEmail IS NOT NULL
        SELECT TOP 1 @UserId = Id FROM dbo.WN_Users WITH (NOLOCK) WHERE Email = @UserEmail;
    IF @UserId IS NOT NULL EXEC sp_set_session_context @key = N'AppUserId', @value = @UserId;
    IF @UserEmail IS NOT NULL EXEC sp_set_session_context @key = N'AppUserEmail', @value = @UserEmail;
    EXEC sp_set_session_context @key = N'SourceApp', @value = N'WebAPI';
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 6. Customer: the offers a signed-in customer sees.
--    Active, valid today (NULL dates = open-ended), and either for all locations or for a location where the customer has
--    a booking. A booking counts unless it is deleted or Rejected / NoShow / Cancelled. The customer is found the same way
--    as WN_Bookings_GetMyList (WN_vw_BookingSummary): WN_Customers.Email, bookings by CustomerCode, else by UserId.
--    No bookings = only the all-locations offers. Card and dialog fields only (no admin fields).
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_GetForCustomer
    @UserEmail NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);

    DECLARE @CustomerLocations TABLE (LocationId INT NOT NULL PRIMARY KEY);
    INSERT INTO @CustomerLocations (LocationId)
    SELECT DISTINCT s.LocationId
    FROM dbo.WN_Customers cust WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK)
      ON (b.CustomerCode = cust.Code OR (b.CustomerCode IS NULL AND cust.UserId IS NOT NULL AND b.UserId = cust.UserId))
    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    WHERE cust.Email = @UserEmail
      AND s.LocationId IS NOT NULL
      AND ISNULL(b.IsDeleted, 0) = 0
      AND b.BookingStatusId NOT IN (SELECT bs.Id FROM dbo.WN_BookingStatuses bs WHERE bs.Code IN (N'Rejected', N'NoShow', N'Cancelled'));

    SELECT o.Id, o.CompanyName, o.DiscountTag, o.ShortDescription, o.FullDetails, o.TermsAndConditions, o.HowToClaim,
           o.WebsiteUrl, o.ImagePath, o.ValidAt, o.ValidFrom, o.ValidTo
    FROM dbo.WN_PartnerOffers o WITH (NOLOCK)
    WHERE o.IsActive = 1
      AND (o.ValidFrom IS NULL OR o.ValidFrom <= @Today)
      AND (o.ValidTo IS NULL OR o.ValidTo >= @Today)
      AND (o.AppliesToAllLocations = 1
           OR EXISTS (SELECT 1 FROM dbo.WN_PartnerOfferLocations pl WITH (NOLOCK)
                      JOIN @CustomerLocations cl ON cl.LocationId = pl.LocationId
                      WHERE pl.OfferId = o.Id))
    ORDER BY o.DisplayOrder, o.Id;
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 7. Admin list: the offers the caller may manage (inactive included), in display order.
--    Result set 1: the offers. Result set 2: their locations (OfferId, LocationId, LocationName).
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_GetAdminList
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY
AS
BEGIN
    SET NOCOUNT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;

    DECLARE @Ids TABLE (Id INT NOT NULL PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT m.Id FROM dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m;

    SELECT o.Id, o.CompanyName, o.DiscountTag, o.ShortDescription, o.FullDetails, o.TermsAndConditions, o.HowToClaim,
           o.WebsiteUrl, o.ImagePath, o.ValidAt, o.ValidFrom, o.ValidTo, o.AppliesToAllLocations, o.IsActive, o.DisplayOrder,
           o.CreatedAt, o.CreatedBy, cu.Name AS CreatedByName, o.UpdatedAt, o.UpdatedBy, uu.Name AS UpdatedByName
    FROM dbo.WN_PartnerOffers o
    JOIN @Ids i ON i.Id = o.Id
    LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = o.CreatedBy
    LEFT JOIN dbo.WN_Users uu WITH (NOLOCK) ON uu.Id = o.UpdatedBy
    ORDER BY o.DisplayOrder, o.Id;

    SELECT pl.OfferId, pl.LocationId, l.Name AS LocationName
    FROM dbo.WN_PartnerOfferLocations pl
    JOIN @Ids i ON i.Id = pl.OfferId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = pl.LocationId
    ORDER BY pl.OfferId, l.Name;
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 8. One offer for the edit form (same visibility as the list). Same two result sets as GetAdminList.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_GetById
    @Id              INT,
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY
AS
BEGIN
    SET NOCOUNT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers WHERE Id = @Id)
        THROW 50404, N'The offer was not found.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m WHERE m.Id = @Id)
        THROW 50403, N'You can only manage offers for your own location.', 1;

    SELECT o.Id, o.CompanyName, o.DiscountTag, o.ShortDescription, o.FullDetails, o.TermsAndConditions, o.HowToClaim,
           o.WebsiteUrl, o.ImagePath, o.ValidAt, o.ValidFrom, o.ValidTo, o.AppliesToAllLocations, o.IsActive, o.DisplayOrder,
           o.CreatedAt, o.CreatedBy, cu.Name AS CreatedByName, o.UpdatedAt, o.UpdatedBy, uu.Name AS UpdatedByName
    FROM dbo.WN_PartnerOffers o
    LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = o.CreatedBy
    LEFT JOIN dbo.WN_Users uu WITH (NOLOCK) ON uu.Id = o.UpdatedBy
    WHERE o.Id = @Id;

    SELECT pl.OfferId, pl.LocationId, l.Name AS LocationName
    FROM dbo.WN_PartnerOfferLocations pl
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = pl.LocationId
    WHERE pl.OfferId = @Id
    ORDER BY l.Name;
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 9. Create an offer. Returns the new Id (one row, column Id). New offers go to the end of the display order.
--    sales_executive: never "all locations"; the locations must be their own (none sent = all of theirs).
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_Insert
    @CompanyName           NVARCHAR(200),
    @DiscountTag           NVARCHAR(100),
    @ShortDescription      NVARCHAR(400)  = NULL,
    @FullDetails           NVARCHAR(MAX)  = NULL,
    @TermsAndConditions    NVARCHAR(MAX)  = NULL,
    @HowToClaim            NVARCHAR(MAX)  = NULL,
    @WebsiteUrl            NVARCHAR(400)  = NULL,
    @ValidAt               NVARCHAR(200)  = NULL,
    @ValidFrom             DATE           = NULL,
    @ValidTo               DATE           = NULL,
    @AppliesToAllLocations BIT,
    @IsActive              BIT            = 1,
    @Locations             dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserRole              NVARCHAR(50),
    @UserLocationIds       dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserEmail             NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;

    -- Values and rules.
    SET @CompanyName      = NULLIF(LTRIM(RTRIM(@CompanyName)), N'');
    SET @DiscountTag      = NULLIF(LTRIM(RTRIM(@DiscountTag)), N'');
    SET @ShortDescription = NULLIF(LTRIM(RTRIM(@ShortDescription)), N'');
    SET @WebsiteUrl       = NULLIF(LTRIM(RTRIM(@WebsiteUrl)), N'');
    SET @ValidAt          = NULLIF(LTRIM(RTRIM(@ValidAt)), N'');

    IF @CompanyName IS NULL THROW 50000, N'Enter the company name.', 1;
    IF LEN(@CompanyName) > 150 THROW 50000, N'The company name can be at most 150 characters.', 1;
    IF @DiscountTag IS NULL THROW 50000, N'Enter the discount tag (for example 20%% OFF).', 1;
    IF LEN(@DiscountTag) > 50 THROW 50000, N'The discount tag can be at most 50 characters.', 1;
    IF LEN(@ShortDescription) > 300 THROW 50000, N'The short description can be at most 300 characters.', 1;
    IF LEN(@WebsiteUrl) > 300 THROW 50000, N'The website link can be at most 300 characters.', 1;
    IF LEN(@ValidAt) > 150 THROW 50000, N'Valid at can be at most 150 characters.', 1;
    IF @WebsiteUrl IS NOT NULL AND @WebsiteUrl NOT LIKE N'http://%' AND @WebsiteUrl NOT LIKE N'https://%'
        THROW 50000, N'The website link must start with http:// or https://.', 1;
    IF @ValidFrom IS NOT NULL AND @ValidTo IS NOT NULL AND @ValidTo < @ValidFrom
        THROW 50000, N'The end date cannot be before the start date.', 1;

    -- The locations to link.
    DECLARE @Links TABLE (LocationId INT NOT NULL PRIMARY KEY);
    IF @UserRole = N'sales_executive'
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM @UserLocationIds)
            THROW 50403, N'You have no location assigned, so you cannot add offers.', 1;
        IF EXISTS (SELECT 1 FROM @Locations l WHERE l.LocationId NOT IN (SELECT u.LocationId FROM @UserLocationIds u))
            THROW 50403, N'You can only add offers for your own location.', 1;
        SET @AppliesToAllLocations = 0;
        IF EXISTS (SELECT 1 FROM @Locations)
            INSERT INTO @Links (LocationId) SELECT LocationId FROM @Locations;
        ELSE
            INSERT INTO @Links (LocationId) SELECT LocationId FROM @UserLocationIds;
    END
    ELSE IF ISNULL(@AppliesToAllLocations, 1) = 0
        INSERT INTO @Links (LocationId) SELECT LocationId FROM @Locations;

    SET @AppliesToAllLocations = ISNULL(@AppliesToAllLocations, 1);
    IF @AppliesToAllLocations = 0 AND NOT EXISTS (SELECT 1 FROM @Links)
        THROW 50000, N'Choose at least one location, or tick All locations.', 1;
    IF EXISTS (SELECT 1 FROM @Links k WHERE NOT EXISTS (SELECT 1 FROM dbo.WN_Locations l WHERE l.Id = k.LocationId))
        THROW 50000, N'A chosen location was not found.', 1;

    DECLARE @UserId INT;
    EXEC dbo.WN_PartnerOffers_SetAuditContext @UserEmail = @UserEmail, @UserId = @UserId OUTPUT;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @NextOrder INT = ISNULL((SELECT MAX(DisplayOrder) FROM dbo.WN_PartnerOffers WITH (UPDLOCK, HOLDLOCK)), 0) + 1;

        INSERT INTO dbo.WN_PartnerOffers (
            CompanyName, DiscountTag, ShortDescription, FullDetails, TermsAndConditions, HowToClaim, WebsiteUrl,
            ImagePath, ValidAt, ValidFrom, ValidTo, AppliesToAllLocations, IsActive, DisplayOrder, CreatedAt, CreatedBy
        )
        VALUES (
            @CompanyName, @DiscountTag, @ShortDescription, @FullDetails, @TermsAndConditions, @HowToClaim, @WebsiteUrl,
            NULL, @ValidAt, @ValidFrom, @ValidTo, @AppliesToAllLocations, ISNULL(@IsActive, 1), @NextOrder, SYSDATETIME(), @UserId
        );

        DECLARE @NewId INT = CAST(SCOPE_IDENTITY() AS INT);

        IF @AppliesToAllLocations = 0
            INSERT INTO dbo.WN_PartnerOfferLocations (OfferId, LocationId) SELECT @NewId, LocationId FROM @Links;

        COMMIT TRANSACTION;

        SELECT @NewId AS Id;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 10. Edit an offer (not its image or display order). The location links are replaced in the same transaction.
--     sales_executive: only offers linked only to their own locations, and the new locations must be theirs too.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_Update
    @Id                    INT,
    @CompanyName           NVARCHAR(200),
    @DiscountTag           NVARCHAR(100),
    @ShortDescription      NVARCHAR(400)  = NULL,
    @FullDetails           NVARCHAR(MAX)  = NULL,
    @TermsAndConditions    NVARCHAR(MAX)  = NULL,
    @HowToClaim            NVARCHAR(MAX)  = NULL,
    @WebsiteUrl            NVARCHAR(400)  = NULL,
    @ValidAt               NVARCHAR(200)  = NULL,
    @ValidFrom             DATE           = NULL,
    @ValidTo               DATE           = NULL,
    @AppliesToAllLocations BIT,
    @IsActive              BIT            = 1,
    @Locations             dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserRole              NVARCHAR(50),
    @UserLocationIds       dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserEmail             NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;

    SET @CompanyName      = NULLIF(LTRIM(RTRIM(@CompanyName)), N'');
    SET @DiscountTag      = NULLIF(LTRIM(RTRIM(@DiscountTag)), N'');
    SET @ShortDescription = NULLIF(LTRIM(RTRIM(@ShortDescription)), N'');
    SET @WebsiteUrl       = NULLIF(LTRIM(RTRIM(@WebsiteUrl)), N'');
    SET @ValidAt          = NULLIF(LTRIM(RTRIM(@ValidAt)), N'');

    IF @CompanyName IS NULL THROW 50000, N'Enter the company name.', 1;
    IF LEN(@CompanyName) > 150 THROW 50000, N'The company name can be at most 150 characters.', 1;
    IF @DiscountTag IS NULL THROW 50000, N'Enter the discount tag (for example 20%% OFF).', 1;
    IF LEN(@DiscountTag) > 50 THROW 50000, N'The discount tag can be at most 50 characters.', 1;
    IF LEN(@ShortDescription) > 300 THROW 50000, N'The short description can be at most 300 characters.', 1;
    IF LEN(@WebsiteUrl) > 300 THROW 50000, N'The website link can be at most 300 characters.', 1;
    IF LEN(@ValidAt) > 150 THROW 50000, N'Valid at can be at most 150 characters.', 1;
    IF @WebsiteUrl IS NOT NULL AND @WebsiteUrl NOT LIKE N'http://%' AND @WebsiteUrl NOT LIKE N'https://%'
        THROW 50000, N'The website link must start with http:// or https://.', 1;
    IF @ValidFrom IS NOT NULL AND @ValidTo IS NOT NULL AND @ValidTo < @ValidFrom
        THROW 50000, N'The end date cannot be before the start date.', 1;

    DECLARE @Links TABLE (LocationId INT NOT NULL PRIMARY KEY);
    IF @UserRole = N'sales_executive'
    BEGIN
        IF EXISTS (SELECT 1 FROM @Locations l WHERE l.LocationId NOT IN (SELECT u.LocationId FROM @UserLocationIds u))
            THROW 50403, N'You can only use your own location.', 1;
        SET @AppliesToAllLocations = 0;
        IF EXISTS (SELECT 1 FROM @Locations)
            INSERT INTO @Links (LocationId) SELECT LocationId FROM @Locations;
        ELSE
            INSERT INTO @Links (LocationId) SELECT LocationId FROM @UserLocationIds;
    END
    ELSE IF ISNULL(@AppliesToAllLocations, 1) = 0
        INSERT INTO @Links (LocationId) SELECT LocationId FROM @Locations;

    SET @AppliesToAllLocations = ISNULL(@AppliesToAllLocations, 1);
    IF @AppliesToAllLocations = 0 AND NOT EXISTS (SELECT 1 FROM @Links)
        THROW 50000, N'Choose at least one location, or tick All locations.', 1;
    IF EXISTS (SELECT 1 FROM @Links k WHERE NOT EXISTS (SELECT 1 FROM dbo.WN_Locations l WHERE l.Id = k.LocationId))
        THROW 50000, N'A chosen location was not found.', 1;

    DECLARE @UserId INT;
    EXEC dbo.WN_PartnerOffers_SetAuditContext @UserEmail = @UserEmail, @UserId = @UserId OUTPUT;

    BEGIN TRY
        BEGIN TRANSACTION;

        IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id)
            THROW 50404, N'The offer was not found.', 1;
        IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m WHERE m.Id = @Id)
            THROW 50403, N'You can only edit offers for your own location.', 1;

        UPDATE dbo.WN_PartnerOffers
        SET CompanyName           = @CompanyName,
            DiscountTag           = @DiscountTag,
            ShortDescription      = @ShortDescription,
            FullDetails           = @FullDetails,
            TermsAndConditions    = @TermsAndConditions,
            HowToClaim            = @HowToClaim,
            WebsiteUrl            = @WebsiteUrl,
            ValidAt               = @ValidAt,
            ValidFrom             = @ValidFrom,
            ValidTo               = @ValidTo,
            AppliesToAllLocations = @AppliesToAllLocations,
            IsActive              = ISNULL(@IsActive, IsActive),
            UpdatedAt             = SYSDATETIME(),
            UpdatedBy             = @UserId
        WHERE Id = @Id;

        -- Replace the location links (only the ones that changed, so the audit log shows the real difference).
        DELETE pl FROM dbo.WN_PartnerOfferLocations pl
        WHERE pl.OfferId = @Id AND NOT EXISTS (SELECT 1 FROM @Links k WHERE k.LocationId = pl.LocationId);

        INSERT INTO dbo.WN_PartnerOfferLocations (OfferId, LocationId)
        SELECT @Id, k.LocationId FROM @Links k
        WHERE NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOfferLocations pl WHERE pl.OfferId = @Id AND pl.LocationId = k.LocationId);

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 11. Turn an offer on or off (same permission rule as editing).
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_SetActive
    @Id              INT,
    @IsActive        BIT,
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserEmail       NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;
    IF @IsActive IS NULL THROW 50000, N'Say whether the offer is active.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers WHERE Id = @Id)
        THROW 50404, N'The offer was not found.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m WHERE m.Id = @Id)
        THROW 50403, N'You can only change offers for your own location.', 1;

    DECLARE @UserId INT;
    EXEC dbo.WN_PartnerOffers_SetAuditContext @UserEmail = @UserEmail, @UserId = @UserId OUTPUT;

    UPDATE dbo.WN_PartnerOffers
    SET IsActive = @IsActive, UpdatedAt = SYSDATETIME(), UpdatedBy = @UserId
    WHERE Id = @Id AND IsActive <> @IsActive;
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 12. Save a new display order. Only offers the caller may manage are changed; any others in the list are skipped
--     silently. Returns one row: Updated = how many offers were changed.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_Reorder
    @Order           dbo.WN_PartnerOfferOrderList READONLY,
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserEmail       NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;

    DECLARE @UserId INT;
    EXEC dbo.WN_PartnerOffers_SetAuditContext @UserEmail = @UserEmail, @UserId = @UserId OUTPUT;

    BEGIN TRY
        BEGIN TRANSACTION;

        UPDATE o
        SET o.DisplayOrder = n.DisplayOrder, o.UpdatedAt = SYSDATETIME(), o.UpdatedBy = @UserId
        FROM dbo.WN_PartnerOffers o
        JOIN @Order n ON n.OfferId = o.Id
        JOIN dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m ON m.Id = o.Id
        WHERE o.DisplayOrder <> n.DisplayOrder;

        DECLARE @Updated INT = @@ROWCOUNT;
        COMMIT TRANSACTION;

        SELECT @Updated AS Updated;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

-- ---------------------------------------------------------------------------------------------------------------------
-- 13. Set (or clear, with NULL) the offer's image. Returns one row: OldImagePath, so the API can delete the old file.
-- ---------------------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_PartnerOffers_UpdateImage
    @Id              INT,
    @ImagePath       NVARCHAR(400) = NULL,
    @UserRole        NVARCHAR(50),
    @UserLocationIds dbo.WN_PartnerOfferLocationIdList READONLY,
    @UserEmail       NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF ISNULL(@UserRole, N'') NOT IN (N'super_admin', N'sales_executive')
        THROW 50403, N'You do not have permission to manage partner offers.', 1;

    DECLARE @UserId INT;
    EXEC dbo.WN_PartnerOffers_SetAuditContext @UserEmail = @UserEmail, @UserId = @UserId OUTPUT;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @Old NVARCHAR(400), @Found BIT = 0;
        SELECT @Old = ImagePath, @Found = 1 FROM dbo.WN_PartnerOffers WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;
        IF @Found = 0 THROW 50404, N'The offer was not found.', 1;
        IF NOT EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers_Manageable(@UserRole, @UserLocationIds) m WHERE m.Id = @Id)
            THROW 50403, N'You can only change offers for your own location.', 1;

        UPDATE dbo.WN_PartnerOffers
        SET ImagePath = NULLIF(LTRIM(RTRIM(@ImagePath)), N''), UpdatedAt = SYSDATETIME(), UpdatedBy = @UserId
        WHERE Id = @Id;

        COMMIT TRANSACTION;

        SELECT @Old AS OldImagePath;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

PRINT N'WN_PartnerOffers_Setup: done.';
GO

-- =====================================================================================================================
-- WN_PartnerOffers_Seed_MOU: the 9 MOU partner offers (run AFTER WN_PartnerOffers_Setup.sql).
--
-- WHAT THIS SCRIPT DOES, in plain words
--   Adds the partner offers below through dbo.WN_PartnerOffers_Insert (the same procedure the CMS uses), as a super admin.
--   A partner whose company name is already in dbo.WN_PartnerOffers is skipped, so it is SAFE TO RUN AGAIN.
--   GritFit Fitness is only for customers of the WorkNest location named 'I-8' (found by name, not by id); every other
--   offer is for all locations. No end dates. Logos are NOT set here: upload them in the CMS (Partner Offers > Edit).
--
-- BEFORE YOU RUN
--   * Run Database/PartnerOffers/WN_PartnerOffers_Setup.sql first.
--   * Optional: put your own super admin email in @AuditEmail below (it is recorded as the creator in WN_AuditLog).
--     Left NULL, the first active super admin is used.
--   * Runs in one transaction: either every missing offer is added or nothing is.
-- =====================================================================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @AuditEmail NVARCHAR(256) = NULL;   -- e.g. N'you@worknest.pk'

IF OBJECT_ID(N'dbo.WN_PartnerOffers_Insert', N'P') IS NULL
    THROW 50030, N'WN_PartnerOffers_Seed_MOU: run WN_PartnerOffers_Setup.sql first. Nothing was changed.', 1;

IF @AuditEmail IS NULL
    SELECT TOP 1 @AuditEmail = Email FROM dbo.WN_Users WHERE RoleId = 1 AND IsActive = 1 AND Email IS NOT NULL ORDER BY Id;
IF @AuditEmail IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Users WHERE Email = @AuditEmail AND RoleId = 1)
    THROW 50031, N'WN_PartnerOffers_Seed_MOU: no super admin found for @AuditEmail. Nothing was changed.', 1;

DECLARE @I8Id INT = (SELECT TOP 1 Id FROM dbo.WN_Locations WHERE LTRIM(RTRIM(CAST(Name AS NVARCHAR(200)))) = N'I-8' ORDER BY Id);
IF @I8Id IS NULL
    THROW 50032, N'WN_PartnerOffers_Seed_MOU: no location named ''I-8'' (needed for GritFit Fitness). Nothing was changed.', 1;

DECLARE @Claim NVARCHAR(400) = N'Show your WorkNest membership card before paying.';

-- The offers, in the order customers see them. ValidAt = where the partner honours it (shown on the card).
-- I8Only = 1: only customers of WorkNest I-8 see it.
DECLARE @Seed TABLE (Seq INT PRIMARY KEY, CompanyName NVARCHAR(150), DiscountTag NVARCHAR(50), ShortDescription NVARCHAR(300),
                     FullDetails NVARCHAR(MAX), HowToClaim NVARCHAR(MAX), ValidAt NVARCHAR(150), I8Only BIT);
INSERT @Seed VALUES
 (1, N'Second Cup Coffee Company', N'15% OFF', N'15% off at Second Cup Coffee Company.', N'WorkNest members get 15% off at Second Cup Coffee Company.', @Claim, N'I-8 outlet', 0),
 (2, N'House of Shawaya',          N'15% OFF', N'15% off at House of Shawaya.',          N'WorkNest members get 15% off at House of Shawaya.', @Claim, N'I-8 outlet', 0),
 (3, N'GritFit Fitness',           N'15% OFF', N'15% off the GritFit Fitness monthly rolling membership.', N'WorkNest members get 15% off the GritFit Fitness monthly rolling membership.',
     N'Show your WorkNest membership card when you sign up or renew your monthly membership.', NULL, 1),
 (4, N'Ottoman',                   N'20% OFF', N'20% off at Ottoman.',                   N'WorkNest members get 20% off at Ottoman.', @Claim, N'I-8 outlet', 0),
 (5, N'Wild Wings',                N'10% OFF', N'10% off at Wild Wings.',                N'WorkNest members get 10% off at Wild Wings.', @Claim, N'I-8 outlet', 0),
 (6, N'14th Street Pizza',         N'20% OFF', N'20% off at 14th Street Pizza.',         N'WorkNest members get 20% off at 14th Street Pizza.', @Claim, N'I-8 outlet', 0),
 (7, N'Lambster',                  N'10% OFF', N'10% off at Lambster.',                  N'WorkNest members get 10% off at Lambster.', @Claim, N'I-8 outlet', 0),
 (8, N'HeatBox Pizza',             N'15% OFF', N'15% off at HeatBox Pizza.',             N'WorkNest members get 15% off at HeatBox Pizza.', @Claim, N'All branches', 0),
 (9, N'HBK',                       N'Up to 10% OFF', N'Up to 10% off at HBK.',           N'WorkNest members get up to 10% off at HBK.', @Claim, N'I-8 outlet', 0);

DECLARE @None dbo.WN_PartnerOfferLocationIdList;
DECLARE @I8 dbo.WN_PartnerOfferLocationIdList; INSERT @I8 VALUES (@I8Id);
DECLARE @NewIds TABLE (Id INT);
DECLARE @Seq INT = 0, @Company NVARCHAR(150), @Tag NVARCHAR(50), @Short NVARCHAR(300), @Full NVARCHAR(MAX), @HowTo NVARCHAR(MAX), @ValidAt NVARCHAR(150), @I8Only BIT;
DECLARE @Added INT = 0, @Skipped INT = 0;

BEGIN TRY
    BEGIN TRANSACTION;

    WHILE 1 = 1
    BEGIN
        SELECT TOP 1 @Seq = Seq, @Company = CompanyName, @Tag = DiscountTag, @Short = ShortDescription, @Full = FullDetails,
                     @HowTo = HowToClaim, @ValidAt = ValidAt, @I8Only = I8Only
        FROM @Seed WHERE Seq > @Seq ORDER BY Seq;
        IF @@ROWCOUNT = 0 BREAK;

        IF EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers WHERE CompanyName = @Company)
        BEGIN
            SET @Skipped += 1;
            PRINT N'Skipped (already there): ' + @Company;
            CONTINUE;
        END

        IF @I8Only = 1
            INSERT @NewIds EXEC dbo.WN_PartnerOffers_Insert @CompanyName = @Company, @DiscountTag = @Tag, @ShortDescription = @Short,
                 @FullDetails = @Full, @HowToClaim = @HowTo, @ValidAt = @ValidAt, @AppliesToAllLocations = 0, @Locations = @I8,
                 @UserRole = N'super_admin', @UserLocationIds = @None, @UserEmail = @AuditEmail;
        ELSE
            INSERT @NewIds EXEC dbo.WN_PartnerOffers_Insert @CompanyName = @Company, @DiscountTag = @Tag, @ShortDescription = @Short,
                 @FullDetails = @Full, @HowToClaim = @HowTo, @ValidAt = @ValidAt, @AppliesToAllLocations = 1, @Locations = @None,
                 @UserRole = N'super_admin', @UserLocationIds = @None, @UserEmail = @AuditEmail;

        SET @Added += 1;
        PRINT N'Added: ' + @Company;
    END

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH

PRINT CONCAT(N'WN_PartnerOffers_Seed_MOU: ', @Added, N' added, ', @Skipped, N' skipped.');

-- What customers will see, in order.
SELECT o.Id, o.DisplayOrder, o.CompanyName, o.DiscountTag, o.ValidAt, o.IsActive,
       CASE WHEN o.AppliesToAllLocations = 1 THEN N'All locations'
            ELSE (SELECT STRING_AGG(CAST(l.Name AS NVARCHAR(200)), N', ') FROM dbo.WN_PartnerOfferLocations pl JOIN dbo.WN_Locations l ON l.Id = pl.LocationId WHERE pl.OfferId = o.Id) END AS Locations,
       CASE WHEN o.ImagePath IS NULL THEN N'(upload in CMS)' ELSE o.ImagePath END AS Logo
FROM dbo.WN_PartnerOffers o
ORDER BY o.DisplayOrder, o.Id;

GO
