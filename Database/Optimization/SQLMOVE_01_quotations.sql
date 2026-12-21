-- =====================================================================================================================
-- SQLMOVE_01: the first batch of SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4).
-- 10 new procedures, each holding the SQL text DbRepository.cs sends today, unchanged in meaning:
--   dbo.WN_SessionContext_Set           <- DbRepository.Open()            (audit session context, every connection)
--   dbo.WN_OfferingType_GetList         <- GetOfferingTypesAsync
--   dbo.WN_Quotations_GetByCustomer     <- GetQuotationsByCustomerAsync
--   dbo.WN_QuotationResponses_GetList   <- GetQuotationResponsesAsync     (result set 1 = total, result set 2 = the page)
--   dbo.WN_QuotationResponses_Insert    <- AcceptQuotationAsync, DeclineQuotationAsync
--   dbo.WN_Quotations_InsertNewVersion  <- CreateQuotationNewVersionAsync (QuotationNewVersionInsertSql)
--   dbo.WN_QuotationDetails_Insert      <- CreateQuotationNewVersionAsync, InsertQuotationDetailsAsync
--   dbo.WN_Quotations_GetNextVersion    <- GetNextQuotationVersionAsync
--   dbo.WN_Quotations_MarkAsNewVersion  <- MarkQuotationAsNewVersionAsync
--   dbo.WN_QuotationActivities_GetList  <- GetQuotationActivitiesAsync
-- Parameter types copy what the C# sends today, so values convert exactly as before:
--   text  -> NVARCHAR(MAX) (AddWithValue sends nvarchar; a too-long value still fails at the INSERT, it is not cut at the parameter);
--            except the responses search: VARCHAR(MAX), because the C# pasted it as a '...' (varchar) literal;
--   dates -> DATETIME (AddWithValue sends a DateTime as datetime, rounded to 1/300 s, before it is stored);
--   money -> the column's own DECIMAL type (the value rounds once, as the INSERT rounded it).
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_01_quotations.json (old SQL vs procedure, real inputs).
--
-- RUN ORDER: this script on the database BEFORE the API version that calls these procedures. SAC400 first; live only with the
--   owner's permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 10 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- DbRepository.Open(): who is calling, for the audit triggers (session context AppUserId / AppUserEmail / SourceApp).
CREATE OR ALTER PROCEDURE dbo.WN_SessionContext_Set
    @UserIdOrGuid NVARCHAR(4000) = NULL,
    @UserEmail    NVARCHAR(4000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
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

    EXEC sp_set_session_context @key = N'SourceApp', @value = N'WebAPI';
END;
GO

-- GetOfferingTypesAsync(activeOnly, locationId): the C# added each filter only when it was given (locationId only when > 0).
CREATE OR ALTER PROCEDURE dbo.WN_OfferingType_GetList
    @ActiveOnly BIT = NULL,
    @LocationId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, Description, DiscountCap, ISNULL(Status, 1) AS Status, LocationId
    FROM dbo.WN_OfferingType
    WHERE (@ActiveOnly IS NULL OR ISNULL(Status, 1) = CASE WHEN @ActiveOnly = 1 THEN 1 ELSE 0 END)
      AND (@LocationId IS NULL OR @LocationId <= 0 OR (LocationId = @LocationId OR LocationId IS NULL))
    ORDER BY Id ASC
    OPTION (RECOMPILE);
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetByCustomer
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT q.*, CONCAT(cu.FirstName, ' ', ISNULL(cu.LastName, '')) AS CustomerName, cu.Email AS CustomerEmail, cu.Company AS CustomerCompany,
           s.Name AS SpaceName, s.Code AS SpaceCode, l.Name AS LocationName, st.Name AS SpaceTypeName
    FROM dbo.WN_Quotations q
    LEFT JOIN dbo.WN_Customers cu ON cu.Id = q.CustomerId
    LEFT JOIN dbo.WN_Spaces s ON s.Id = q.SpaceId
    LEFT JOIN dbo.WN_Locations l ON l.Id = s.LocationId
    LEFT JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId
    WHERE q.CustomerId = @CustomerId
    ORDER BY q.CreatedDate DESC;
END;
GO

-- GetQuotationResponsesAsync(page, limit, search, locationIds). Result set 1: the total; result set 2: the page.
-- @Search: NULL = no search (the C# sends NULL for blank). VARCHAR, as the C# pasted it into a '...' literal.
-- @LocationIds: NULL = every location; else "1,2,3" (the API sends -1 for a user with none).
CREATE OR ALTER PROCEDURE dbo.WN_QuotationResponses_GetList
    @Offset      INT,
    @Limit       INT,
    @Search      VARCHAR(MAX) = NULL,
    @LocationIds VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Locs TABLE (Id INT PRIMARY KEY);
    IF @LocationIds IS NOT NULL
        INSERT INTO @Locs (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT COUNT(1)
    FROM dbo.WN_QuotationResponses qr WITH (NOLOCK)
    LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = qr.QuotationId
    LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = COALESCE(qr.RespondedByCustomerId, q.CustomerId)
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
    WHERE (@Search IS NULL OR (q.QuotationNumber LIKE '%' + @Search + '%' OR c.FirstName LIKE '%' + @Search + '%' OR c.LastName LIKE '%' + @Search + '%'
                               OR c.Company LIKE '%' + @Search + '%' OR c.Email LIKE '%' + @Search + '%' OR qr.Note LIKE '%' + @Search + '%'
                               OR qr.ResponseType LIKE '%' + @Search + '%'))
      AND (@LocationIds IS NULL OR s.LocationId IN (SELECT Id FROM @Locs))
    OPTION (RECOMPILE);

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
    WHERE (@Search IS NULL OR (q.QuotationNumber LIKE '%' + @Search + '%' OR c.FirstName LIKE '%' + @Search + '%' OR c.LastName LIKE '%' + @Search + '%'
                               OR c.Company LIKE '%' + @Search + '%' OR c.Email LIKE '%' + @Search + '%' OR qr.Note LIKE '%' + @Search + '%'
                               OR qr.ResponseType LIKE '%' + @Search + '%'))
      AND (@LocationIds IS NULL OR s.LocationId IN (SELECT Id FROM @Locs))
    ORDER BY qr.RespondedDate DESC
    OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
    OPTION (RECOMPILE);
END;
GO

-- AcceptQuotationAsync ('Accepted') / DeclineQuotationAsync ('Declined').
CREATE OR ALTER PROCEDURE dbo.WN_QuotationResponses_Insert
    @QuotationId  INT,
    @Version      INT,
    @ResponseType NVARCHAR(MAX),
    @Note         NVARCHAR(MAX) = NULL,
    @UserId       INT = NULL,
    @CustomerId   INT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationResponses (QuotationId, Version, ResponseType, Note, RespondedByUserId, RespondedByCustomerId, RespondedDate)
    VALUES (@QuotationId, @Version, @ResponseType, @Note, @UserId, @CustomerId, SYSUTCDATETIME());
END;
GO

-- CreateQuotationNewVersionAsync: the copy a new quotation version is saved with (Draft). Returns NewId.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_InsertNewVersion
    @QuotationNumber       NVARCHAR(MAX),
    @ValidUntil            DATETIME,
    @CustomerId            INT,
    @SpaceId               INT,
    @StartDateTime         DATETIME,
    @EndDateTime           DATETIME,
    @SubtotalAmount        DECIMAL(18, 2),
    @DiscountPercentage    DECIMAL(5, 2),
    @DiscountAmount        DECIMAL(18, 2),
    @TotalAmount           DECIMAL(18, 2),
    @Remarks               NVARCHAR(MAX) = NULL,
    @Version               INT,
    @CreatedById           INT = NULL,
    @DiscountType          NVARCHAR(MAX),
    @SecurityDeposit       DECIMAL(18, 2),
    @SecurityDepositMonths INT,
    @FloorId               INT = NULL,
    @BillingPeriodMonths   INT
AS
BEGIN
    SET NOCOUNT ON;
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
    SELECT SCOPE_IDENTITY() AS NewId;
END;
GO

-- CreateQuotationNewVersionAsync (a copy of each detail line) and InsertQuotationDetailsAsync (one call per line).
CREATE OR ALTER PROCEDURE dbo.WN_QuotationDetails_Insert
    @QuotationId INT,
    @FeeType     NVARCHAR(MAX) = NULL,
    @Description NVARCHAR(MAX) = NULL,
    @Quantity    DECIMAL(18, 2),
    @UnitPrice   DECIMAL(18, 2),
    @Amount      DECIMAL(18, 2),
    @CreatedById INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationDetails (QuotationId, FeeType, Description, Quantity, UnitPrice, Amount, CreatedById)
    VALUES (@QuotationId, @FeeType, @Description, @Quantity, @UnitPrice, @Amount, @CreatedById);
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetNextVersion
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(MAX(v.Version), 0) + 1 FROM dbo.WN_Quotations q
    JOIN dbo.WN_Quotations v ON v.QuotationNumber = q.QuotationNumber AND v.CustomerId = q.CustomerId
    WHERE q.Id = @Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_MarkAsNewVersion
    @Id INT,
    @V  INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET Version = @V, Status = 'Draft', IsActive = 1 WHERE Id = @Id;
END;
GO

-- GetQuotationActivitiesAsync(quotationId, limit, locationIds): each filter only when given, as the C# built it.
CREATE OR ALTER PROCEDURE dbo.WN_QuotationActivities_GetList
    @QuotationId INT = NULL,
    @Limit       INT,
    @LocationIds VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Locs TABLE (Id INT PRIMARY KEY);
    IF @LocationIds IS NOT NULL
        INSERT INTO @Locs (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT TOP (@Limit) a.*
    FROM dbo.WN_QuotationActivities a
    WHERE (@QuotationId IS NULL OR a.QuotationId = @QuotationId)
      AND (@LocationIds IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Quotations q WITH (NOLOCK)
                    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
                    WHERE q.Id = a.QuotationId AND s.LocationId IN (SELECT Id FROM @Locs)))
    ORDER BY a.CreatedDate DESC
    OPTION (RECOMPILE);
END;
GO

-- After: the 10 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_SessionContext_Set', N'WN_OfferingType_GetList', N'WN_Quotations_GetByCustomer', N'WN_QuotationResponses_GetList',
               N'WN_QuotationResponses_Insert', N'WN_Quotations_InsertNewVersion', N'WN_QuotationDetails_Insert', N'WN_Quotations_GetNextVersion',
               N'WN_Quotations_MarkAsNewVersion', N'WN_QuotationActivities_GetList')
ORDER BY name;
