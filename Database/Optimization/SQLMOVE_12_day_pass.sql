-- =====================================================================================================================
-- SQLMOVE_12: batch 12 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- WorkNest.Infrastructure/Repositories/DayPassRepository.cs. 27 new procedures, each doing what the C# does today:
--   dbo.WN_DayPass_GetSpaceInfo                   <- GetSpaceInfoAsync (the space, its location and the tax of its province today)
--   dbo.WN_DayPass_GetCustomer                    <- ReadCustomerAsync (an active customer by code, for the form)
--   dbo.WN_DayPass_FindCustomerConflict           <- FindConflictAsync (a customer with the walk-in's email or CNIC)
--   dbo.WN_DayPass_IsBankAccountForLocation       <- IsBankAccountForLocationAsync
--   dbo.WN_Users_ResolveActorByEmail              <- ResolveActorAsync
--   dbo.WN_DayPass_LockSpace                      <- CreateAsync step 1: the application lock, one sale per space at a time
--   dbo.WN_DayPass_LockBookingRange               <- CreateAsync step 1: the range lock the booking procedures take
--   dbo.WN_DayPass_GetCustomerForCreate           <- CreateAsync step 2: the chosen customer, read inside the transaction
--   dbo.WN_Customers_GetCodeById                  <- CreateAsync step 2: the code WN_Customers_Insert gave a walk-in
--   dbo.WN_Spaces_GetNameCodeCategoryLabel        <- CreateAsync step 3: the names the booking detail carries
--   dbo.WN_DayPasses_Insert                       <- CreateAsync step 3: the pass row, returns its id
--   dbo.WN_DayPasses_SetPassNumber                <- CreateAsync step 3
--   dbo.WN_Invoices_ApproveWithLocation           <- CreateAsync step 4: the pass's invoice is approved at once
--   dbo.WN_FeeReceipts_GetLatestActiveIdByInvoice <- CreateAsync step 5: the receipt WN_FeeReceipts_Insert wrote
--   dbo.WN_DayPasses_SetInvoiceReceipt            <- CreateAsync step 5
--   dbo.WN_DayPassHistory_Insert                  <- HistoryAsync (create, cancel and AddHistoryAsync)
--   dbo.WN_DayPasses_GetById                      <- GetAsync
--   dbo.WN_DayPassHistory_GetByPass               <- GetAsync (withHistory)
--   dbo.WN_DayPasses_GetList                      <- ListAsync: every filter variant in one procedure (rule 3), the page and then
--                                                    the totals, which the C# read with two commands
--   dbo.WN_DayPasses_GetForCancel                 <- CancelAsync (locks the pass row)
--   dbo.WN_DayPasses_Cancel                       <- CancelAsync (the booking to status 86 and the pass to Cancelled)
--   dbo.WN_DayPasses_GetByBooking                 <- GetByBookingAsync
--   dbo.WN_BookingDetails_GetFirstIdByBooking     <- GetBookingDetailIdAsync
--   dbo.WN_DayPasses_GetAccessDue                 <- GetAccessDueAsync
--   dbo.WN_BookingAttendants_GetPersonIdsByDetail <- GetAttendantPersonIdsAsync
--   dbo.WN_Persons_GetNameById                    <- GetPersonNameAsync
--   dbo.WN_DayPasses_MarkAccessRemoved            <- MarkAccessRemovedAsync
-- Existing procedure reused (rule 2): CreateAsync and CancelAsync set the audit session context with
--   dbo.WN_Audit_SetSessionContext (@SourceApp = N'DayPass'); "SET XACT_ABORT ON" stays on their connection.
-- Not moved (rule 8): IsInstalledAsync (it checks that DP_01 is installed) and the WN_Bookings insert in CreateAsync, which
--   names WN_Bookings.BookingKind, a column DP_01 adds: a procedure naming a missing column cannot be created.
-- The day pass tables are DP_01's; a procedure naming a table that is not there yet is still created (it is resolved when it
--   runs), and the C# calls these only after IsInstalledAsync. The writes run inside the caller's transaction, as before.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_12_day_pass.json.
--
-- RUN ORDER: after SQLMOVE_11, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 27 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- The space, its location and category, and the sales tax of its province on @today.
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_GetSpaceInfo
    @id INT,
    @today DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.Name, ISNULL(NULLIF(s.Capacity, 0), 1) AS Capacity, s.IsActive, s.LocationId, l.Name AS LocationName, sc.Code AS Category,
           ISNULL(tax.TaxPercentage, 0) AS TaxPercent
    FROM dbo.WN_Spaces s WITH (NOLOCK)
    JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
    JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    OUTER APPLY (SELECT TOP 1 t.TaxPercentage FROM dbo.WN_Tax t WITH (NOLOCK)
                  WHERE t.ProvinceId = l.ProvinceId AND t.StartDate <= @today AND (t.EndDate IS NULL OR t.EndDate > @today)
                  ORDER BY t.StartDate DESC) tax
    WHERE s.Id = @id;
END;
GO
-- An active customer by code (the day pass form).
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_GetCustomer
    @c NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 c.Id, c.Code, LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))) AS FullName, c.Company, c.Email, c.PhoneNumber, c.CnicOrPassport
    FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.Code = @c AND c.IsActive = 1;
END;
GO
-- A customer who already has the walk-in's email (Why 1) or CNIC digits (Why 2); email first.
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_FindCustomerConflict
    @e NVARCHAR(4000),
    @n NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 c.Code, CASE WHEN LOWER(LTRIM(RTRIM(c.Email))) = LOWER(@e) THEN 1 ELSE 2 END AS Why
    FROM dbo.WN_Customers c WITH (NOLOCK)
    WHERE LOWER(LTRIM(RTRIM(c.Email))) = LOWER(@e)
       OR (@n <> '' AND REPLACE(REPLACE(ISNULL(c.CnicOrPassport, ''), '-', ''), ' ', '') = @n)
    ORDER BY 2;
END;
GO
-- 1 when the account is an active bank account of the location's company (or of all companies), else 0.
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_IsBankAccountForLocation
    @a INT,
    @loc INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.AccountsCOA a WITH (NOLOCK)
        JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = @loc
        WHERE a.Id = @a
          AND (a.CompanyId = l.CompanyId OR a.IsForAllCompanies = 1 OR a.CompanyId IS NULL)
          AND ISNULL(a.ActiveStatus, 1) = 1 AND a.Description NOT LIKE '%DONATION%'
          AND (a.AccountNature IN ('Bank Account', 'Bank Credit Card Account') OR a.Description LIKE '%Bank%' OR a.AccountsCategoryId = 21)
          AND ISNULL(a.AccountNature, '') NOT IN ('Cash in Hand', 'Petty Cash')
          AND a.Description NOT IN ('CASH IN HAND', 'CASH')
    ) THEN 1 ELSE 0 END;
END;
GO
-- The signed-in user by email: id and display name (active first).
CREATE OR ALTER PROCEDURE dbo.WN_Users_ResolveActorByEmail
    @e NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, ISNULL(NULLIF(Name, ''), Email) AS Name FROM dbo.WN_Users WITH (NOLOCK) WHERE LOWER(LTRIM(RTRIM(Email))) = LOWER(@e) ORDER BY IsActive DESC, Id;
END;
GO
-- One day pass sale per space at a time: the transaction's application lock. Returns sp_getapplock's result (< 0 = not got).
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_LockSpace
    @SpaceId INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @res NVARCHAR(255) = N'WN_DayPass_Space_' + CAST(@SpaceId AS NVARCHAR(12));
    DECLARE @rc INT; EXEC @rc = sys.sp_getapplock @Resource = @res, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 15000; SELECT @rc;
END;
GO
-- The same range lock the booking procedures take on the space's bookings over the block (the count is not used).
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_LockBookingRange
    @s INT,
    @bs DATETIME2,
    @be DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE SpaceId = @s AND IsDeleted = 0 AND BookingStatusId IN (1, 2, 5, 33) AND @bs < EndOn AND @be > StartOn;
END;
GO
-- The chosen customer, read inside the sale's transaction (no NOLOCK).
CREATE OR ALTER PROCEDURE dbo.WN_DayPass_GetCustomerForCreate
    @c NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 c.Id, c.Code, LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))) AS FullName, c.Email, c.PhoneNumber, c.Company
    FROM dbo.WN_Customers c WHERE c.Code = @c AND c.IsActive = 1;
END;
GO
-- A customer's code by id.
CREATE OR ALTER PROCEDURE dbo.WN_Customers_GetCodeById
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Code FROM dbo.WN_Customers WHERE Id = @i;
END;
GO
-- A space's name, code and category label.
CREATE OR ALTER PROCEDURE dbo.WN_Spaces_GetNameCodeCategoryLabel
    @s INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Name, s.Code, sc.Label FROM dbo.WN_Spaces s JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId JOIN dbo.WN_SpaceCategories sc ON sc.Id = st.CategoryId WHERE s.Id = @s;
END;
GO
-- The day pass row; returns its id. Text parameters are wide so a too-long value still fails at the column, as before.
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_Insert
    @b INT,
    @date DATE,
    @w NVARCHAR(4000),
    @sa DATETIME2,
    @ea DATETIME2,
    @loc INT,
    @s INT,
    @cc NVARCHAR(4000),
    @u INT,
    @whole BIT,
    @seats INT,
    @pm NVARCHAR(4000),
    @unit DECIMAL(18, 2),
    @sub DECIMAL(18, 2),
    @at BIT,
    @tp DECIMAL(9, 4),
    @tax DECIMAL(18, 2),
    @tot DECIMAL(18, 2),
    @am NVARCHAR(4000),
    @pay NVARCHAR(4000),
    @acc INT = NULL,
    @ref NVARCHAR(4000) = NULL,
    @note NVARCHAR(4000) = NULL,
    @by INT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_DayPasses (BookingId, PassDate, Window, StartsAt, EndsAt, LocationId, SpaceId, CustomerCode, UserId, WholeSpace, Seats, PriceMode, UnitPrice,
        SubTotal, ApplyTax, TaxPercent, Tax, Total, AccessMode, PaymentMethod, PaymentAccountId, PaymentReference, Note, Status, CreatedById, CreatedAt)
    VALUES (@b, @date, @w, @sa, @ea, @loc, @s, @cc, @u, @whole, @seats, @pm, @unit, @sub, @at, @tp, @tax, @tot, @am, @pay, @acc, @ref, @note, 'Active', @by,
        CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    SELECT CAST(SCOPE_IDENTITY() AS INT);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_SetPassNumber
    @n NVARCHAR(4000),
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_DayPasses SET PassNumber = @n WHERE Id = @i;
END;
GO
-- An invoice approved at once by @u, at @loc.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_ApproveWithLocation
    @u INT,
    @loc INT,
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Invoices SET ApprovalStatus = N'Approved', ApprovedAt = SYSUTCDATETIME(), ApprovedBy = @u, LocationId = @loc WHERE Id = @i;
END;
GO
-- The latest active receipt of an invoice (by the invoice's public id).
CREATE OR ALTER PROCEDURE dbo.WN_FeeReceipts_GetLatestActiveIdByInvoice
    @g UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id FROM dbo.WN_FeeReceipts WHERE InvoiceIdGUID = @g AND ISNULL(Status, 1) = 1 ORDER BY Id DESC;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_SetInvoiceReceipt
    @i INT,
    @r INT,
    @p INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_DayPasses SET InvoiceId = @i, ReceiptId = @r WHERE Id = @p;
END;
GO
-- One history line of a pass; the name is the user's when not given.
CREATE OR ALTER PROCEDURE dbo.WN_DayPassHistory_Insert
    @p INT,
    @u INT = NULL,
    @n NVARCHAR(4000) = NULL,
    @a NVARCHAR(4000),
    @note NVARCHAR(4000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_DayPassHistory (DayPassId, At, ByUserId, ByName, Action, Note)
    VALUES (@p, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)), @u,
    COALESCE(@n, (SELECT TOP 1 ISNULL(NULLIF(Name, ''), Email) FROM dbo.WN_Users WHERE Id = @u)), @a, @note);
END;
GO
-- One pass with its names (the C# SelectPass).
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_GetById
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT dp.Id, dp.BookingId, dp.PassNumber, dp.Status, dp.PassDate, dp.Window, dp.StartsAt, dp.EndsAt, dp.LocationId, l.Name AS LocationName,
           dp.SpaceId, s.Name AS SpaceName, sc.Code AS CategoryCode, dp.WholeSpace, dp.Seats, dp.CustomerCode,
           ISNULL(NULLIF(LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))), ''), c.Company) AS CustomerName, c.Email AS CustomerEmail, c.PhoneNumber AS CustomerPhone,
           dp.PriceMode, dp.UnitPrice, dp.SubTotal, dp.TaxPercent, dp.Tax, dp.Total, dp.PaymentMethod, ac.Description AS BankAccountName, dp.PaymentReference,
           dp.InvoiceId, i.InvoiceNumber, dp.ReceiptId, fr.Code AS ReceiptNumber, dp.AccessMode,
           cu.Name AS CreatedByName, dp.CreatedAt, xu.Name AS CancelledByName, dp.CancelledAt, dp.CancelReason
    FROM dbo.WN_DayPasses dp WITH (NOLOCK)
    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = dp.SpaceId
    JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
    JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = dp.LocationId
    OUTER APPLY (SELECT TOP 1 * FROM dbo.WN_Customers c0 WITH (NOLOCK) WHERE c0.Code = dp.CustomerCode ORDER BY c0.Id) c
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = dp.InvoiceId
    LEFT JOIN dbo.WN_FeeReceipts fr WITH (NOLOCK) ON fr.Id = dp.ReceiptId
    LEFT JOIN dbo.AccountsCOA ac WITH (NOLOCK) ON ac.Id = dp.PaymentAccountId
    LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = dp.CreatedById
    LEFT JOIN dbo.WN_Users xu WITH (NOLOCK) ON xu.Id = dp.CancelledById
    WHERE dp.Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_DayPassHistory_GetByPass
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT At, ISNULL(ByName, N'System') AS ByName, Action, Note FROM dbo.WN_DayPassHistory WITH (NOLOCK) WHERE DayPassId = @id ORDER BY At, Id;
END;
GO
-- The day pass list: one page, then the totals of everything the filter holds (cancelled passes counted, their money not).
-- Every filter is optional (NULL = not used). @Locs: the caller's allowed locations as "1,2,3" ("-1" = none, so no rows);
-- @Status: 'active', 'used' or 'cancelled'; @q: the search pattern as the C# builds it ("%text%").
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_GetList
    @from DATE = NULL,
    @to DATE = NULL,
    @loc INT = NULL,
    @Locs VARCHAR(MAX) = NULL,
    @Status VARCHAR(10) = NULL,
    @now DATETIME2,
    @q NVARCHAR(4000) = NULL,
    @skip INT,
    @take INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    IF @Locs IS NOT NULL
        INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) > 0;

    SELECT dp.Id, dp.BookingId, dp.PassNumber, dp.Status, dp.PassDate, dp.Window, dp.StartsAt, dp.EndsAt, dp.LocationId, l.Name AS LocationName,
           dp.SpaceId, s.Name AS SpaceName, sc.Code AS CategoryCode, dp.WholeSpace, dp.Seats, dp.CustomerCode,
           ISNULL(NULLIF(LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))), ''), c.Company) AS CustomerName, c.Email AS CustomerEmail, c.PhoneNumber AS CustomerPhone,
           dp.PriceMode, dp.UnitPrice, dp.SubTotal, dp.TaxPercent, dp.Tax, dp.Total, dp.PaymentMethod, ac.Description AS BankAccountName, dp.PaymentReference,
           dp.InvoiceId, i.InvoiceNumber, dp.ReceiptId, fr.Code AS ReceiptNumber, dp.AccessMode,
           cu.Name AS CreatedByName, dp.CreatedAt, xu.Name AS CancelledByName, dp.CancelledAt, dp.CancelReason
    FROM dbo.WN_DayPasses dp WITH (NOLOCK)
    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = dp.SpaceId
    JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
    JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = dp.LocationId
    OUTER APPLY (SELECT TOP 1 * FROM dbo.WN_Customers c0 WITH (NOLOCK) WHERE c0.Code = dp.CustomerCode ORDER BY c0.Id) c
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = dp.InvoiceId
    LEFT JOIN dbo.WN_FeeReceipts fr WITH (NOLOCK) ON fr.Id = dp.ReceiptId
    LEFT JOIN dbo.AccountsCOA ac WITH (NOLOCK) ON ac.Id = dp.PaymentAccountId
    LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = dp.CreatedById
    LEFT JOIN dbo.WN_Users xu WITH (NOLOCK) ON xu.Id = dp.CancelledById
    WHERE (@from IS NULL OR dp.PassDate >= @from)
      AND (@to IS NULL OR dp.PassDate <= @to)
      AND (@loc IS NULL OR dp.LocationId = @loc)
      AND (@Locs IS NULL OR dp.LocationId IN (SELECT Id FROM @L))
      AND (@Status IS NULL
           OR (@Status = 'active' AND dp.Status <> 'Cancelled' AND dp.EndsAt > @now)
           OR (@Status = 'used' AND dp.Status <> 'Cancelled' AND dp.EndsAt <= @now)
           OR (@Status = 'cancelled' AND dp.Status = 'Cancelled'))
      AND (@q IS NULL OR (dp.PassNumber LIKE @q OR dp.CustomerCode LIKE @q OR s.Name LIKE @q OR c.FirstName LIKE @q OR c.LastName LIKE @q OR c.Company LIKE @q OR c.Email LIKE @q OR c.PhoneNumber LIKE @q OR i.InvoiceNumber LIKE @q OR fr.Code LIKE @q))
    ORDER BY dp.PassDate DESC, dp.Id DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
    OPTION (RECOMPILE);

    SELECT COUNT(*) AS N, ISNULL(SUM(CASE WHEN dp.Status = 'Cancelled' THEN 0 ELSE dp.SubTotal END), 0) AS Sub,
        ISNULL(SUM(CASE WHEN dp.Status = 'Cancelled' THEN 0 ELSE dp.Tax END), 0) AS Tax, ISNULL(SUM(CASE WHEN dp.Status = 'Cancelled' THEN 0 ELSE dp.Total END), 0) AS Tot
    FROM dbo.WN_DayPasses dp WITH (NOLOCK)
    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = dp.SpaceId
    OUTER APPLY (SELECT TOP 1 * FROM dbo.WN_Customers c0 WITH (NOLOCK) WHERE c0.Code = dp.CustomerCode ORDER BY c0.Id) c
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = dp.InvoiceId
    LEFT JOIN dbo.WN_FeeReceipts fr WITH (NOLOCK) ON fr.Id = dp.ReceiptId
    WHERE (@from IS NULL OR dp.PassDate >= @from)
      AND (@to IS NULL OR dp.PassDate <= @to)
      AND (@loc IS NULL OR dp.LocationId = @loc)
      AND (@Locs IS NULL OR dp.LocationId IN (SELECT Id FROM @L))
      AND (@Status IS NULL
           OR (@Status = 'active' AND dp.Status <> 'Cancelled' AND dp.EndsAt > @now)
           OR (@Status = 'used' AND dp.Status <> 'Cancelled' AND dp.EndsAt <= @now)
           OR (@Status = 'cancelled' AND dp.Status = 'Cancelled'))
      AND (@q IS NULL OR (dp.PassNumber LIKE @q OR dp.CustomerCode LIKE @q OR s.Name LIKE @q OR c.FirstName LIKE @q OR c.LastName LIKE @q OR c.Company LIKE @q OR c.Email LIKE @q OR c.PhoneNumber LIKE @q OR i.InvoiceNumber LIKE @q OR fr.Code LIKE @q))
    OPTION (RECOMPILE);
END;
GO
-- The pass to cancel, locked until the transaction ends.
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_GetForCancel
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingId, InvoiceId, ReceiptId, Status, PassDate FROM dbo.WN_DayPasses WITH (UPDLOCK, HOLDLOCK) WHERE Id = @i;
END;
GO
-- The booking to status 86 (cancelled) and the pass to Cancelled, with the reason.
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_Cancel
    @r NVARCHAR(4000),
    @u INT,
    @b INT,
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET BookingStatusId = 86, CancelReason = @r, UpdatedOn = SYSDATETIME(), UpdatedById = @u WHERE Id = @b;
    UPDATE dbo.WN_DayPasses SET Status = 'Cancelled', CancelledById = @u, CancelledAt = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)), CancelReason = @r WHERE Id = @i;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_GetByBooking
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, AccessMode, Seats, Status FROM dbo.WN_DayPasses WITH (NOLOCK) WHERE BookingId = @b;
END;
GO
-- The first booking detail of a booking.
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_GetFirstIdByBooking
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK) JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = @b ORDER BY d.Id;
END;
GO
-- Passes that ended or were cancelled and whose door access is not removed yet (the last 3 days only), 100 at a time.
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_GetAccessDue
    @now DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 100 dp.Id, dp.BookingId, dp.PassNumber, CASE WHEN dp.Status = 'Cancelled' THEN 1 ELSE 0 END AS Cancelled,
           (SELECT TOP 1 d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK) JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE b.Id = dp.BookingId ORDER BY d.Id) AS DetailId
    FROM dbo.WN_DayPasses dp WITH (NOLOCK)
    WHERE dp.AccessRemovedAt IS NULL AND (dp.Status = 'Cancelled' OR dp.EndsAt <= @now)
      AND dp.EndsAt > DATEADD(DAY, -3, @now)
    ORDER BY dp.Id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_GetPersonIdsByDetail
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT PersonId FROM dbo.WN_BookingAttendants WITH (NOLOCK) WHERE BookingDetailId = @d;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Persons_GetNameById
    @p INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Name FROM dbo.WN_Persons WITH (NOLOCK) WHERE PersonId = @p;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_DayPasses_MarkAccessRemoved
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_DayPasses SET AccessRemovedAt = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)) WHERE Id = @i AND AccessRemovedAt IS NULL;
END;
GO
SELECT name, create_date, modify_date
FROM sys.procedures
WHERE name IN (N'WN_DayPass_GetSpaceInfo', N'WN_DayPass_GetCustomer', N'WN_DayPass_FindCustomerConflict', N'WN_DayPass_IsBankAccountForLocation',
               N'WN_Users_ResolveActorByEmail', N'WN_DayPass_LockSpace', N'WN_DayPass_LockBookingRange', N'WN_DayPass_GetCustomerForCreate',
               N'WN_Customers_GetCodeById', N'WN_Spaces_GetNameCodeCategoryLabel', N'WN_DayPasses_Insert', N'WN_DayPasses_SetPassNumber',
               N'WN_Invoices_ApproveWithLocation', N'WN_FeeReceipts_GetLatestActiveIdByInvoice', N'WN_DayPasses_SetInvoiceReceipt',
               N'WN_DayPassHistory_Insert', N'WN_DayPasses_GetById', N'WN_DayPassHistory_GetByPass', N'WN_DayPasses_GetList',
               N'WN_DayPasses_GetForCancel', N'WN_DayPasses_Cancel', N'WN_DayPasses_GetByBooking', N'WN_BookingDetails_GetFirstIdByBooking',
               N'WN_DayPasses_GetAccessDue', N'WN_BookingAttendants_GetPersonIdsByDetail', N'WN_Persons_GetNameById',
               N'WN_DayPasses_MarkAccessRemoved')
ORDER BY name;
