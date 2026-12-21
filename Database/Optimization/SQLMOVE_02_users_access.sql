-- =====================================================================================================================
-- SQLMOVE_02: batch 2 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the user reads and the ownership / access checks of DbRepository.cs. 20 new procedures, each holding the SQL text the
-- C# sends today, unchanged in meaning:
--   dbo.WN_Users_GetEmailStatus                  <- CheckUserEmailStatusAsync
--   dbo.WN_Users_GetSignInStatus                 <- GetUserSignInStatusAsync
--   dbo.WN_Users_GetManagerMap                   <- GetUserManagerMapAsync              (@UserIds "1,2,3")
--   dbo.WN_Users_GetEligibleManagers             <- GetEligibleManagersAsync            (@LocationIds "1,2,3")
--   dbo.WN_Users_GetPaymentHistory               <- GetUserPaymentHistoryAsync
--   dbo.WN_Users_GetBookingHistory               <- GetUserHistoryAsync                 (dbo.WN_Users_GetHistory differs: not reused)
--   dbo.WN_UserLocations_GetByUser               <- GetUserLocationIdsAsync
--   dbo.WN_UserLocations_GetByUsers              <- GetUserLocationsMapAsync            (@UserIds "1,2,3")
--   dbo.WN_BillingPeriods_GetActive              <- GetBillingPeriodsAsync              (dbo.WN_BillingPeriods_GetList differs: not reused)
--   dbo.WN_Invoices_IsOwnedBy                    <- IsInvoiceOwnedByDbAsync
--   dbo.WN_Bookings_IsOwnedBy                    <- IsBookingOwnedByDbAsync
--   dbo.WN_Spaces_GetLocationId                  <- GetSpaceLocationIdAsync
--   dbo.WN_CustomerSTInvoice_GetPublicIdByInvoice <- GetSTInvoicePublicIdByInvoiceIdAsync
--   dbo.WN_Bookings_IsOfCustomer                 <- IsCustomerOfBookingAsync
--   dbo.WN_Bookings_IsOfSpace                    <- IsSpaceOfBookingAsync
--   dbo.WN_BookingDetails_IsOfCustomer           <- IsCustomerOfBookingDetailAsync
--   dbo.WN_CustomerAttendants_IsActive           <- IsActiveCustomerAttendantAsync
--   dbo.WN_BookingAttendants_Exists              <- HasBookingAttendantAsync
--   dbo.WN_Persons_GetScope                      <- GetPersonScopeAsync                 (3 result sets, as the C# batch)
--   dbo.WN_BookingDetails_GetIdsInLocations      <- GetBookingDetailIdsInLocationsAsync (@LocationIds "1,2,3"; "" = none)
-- Not moved: CheckBookingOwnershipAsync has no caller; it is listed for deletion (plan, section 7), no procedure made.
-- Parameter types copy what the C# sends today: e-mails NVARCHAR(256) (as declared in the C#), ids INT, flags BIT.
-- Id lists that the C# sent as one INT parameter each (@U0, @U1 ... / @SecLoc0 ...) come as one comma string, split here.
-- The single-row checks run on nearly every request: no OPTION (RECOMPILE) (plan, phase 4, rule 3).
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_02_users_access.json (old SQL vs procedure, real inputs).
--
-- RUN ORDER: this script on the database BEFORE the API version that calls these procedures. SAC400 first; live only with the
--   owner's permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 20 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ---- Users ----------------------------------------------------------------------------------------------------------

-- CheckUserEmailStatusAsync: is this e-mail taken (and is that user active)? The C# trims the e-mail.
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetEmailStatus
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, IsActive FROM dbo.WN_Users WITH (NOLOCK) WHERE Email = @Email;
END;
GO

-- GetUserSignInStatusAsync: the sign-in check (active users first, then the newest).
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetSignInStatus
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, IsActive, PasswordHash FROM dbo.WN_Users WITH (NOLOCK) WHERE Email = @Email ORDER BY IsActive DESC, Id DESC;
END;
GO

-- GetUserManagerMapAsync: each user's manager and the manager's display name. @UserIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetManagerMap
    @UserIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@UserIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT u.Id, u.ManagerId,
           COALESCE(NULLIF(m.Name, N''), NULLIF(m.UserName, N''), m.Email) AS ManagerName
    FROM dbo.WN_Users u WITH (NOLOCK)
    LEFT JOIN dbo.WN_Users m WITH (NOLOCK) ON m.Id = u.ManagerId
    WHERE u.Id IN (SELECT Id FROM @Ids);
END;
GO

-- GetEligibleManagersAsync: active managers (role 18) of any of the given locations. @LocationIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetEligibleManagers
    @LocationIds NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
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
    ORDER BY Name, m.Id;
END;
GO

-- GetUserPaymentHistoryAsync: the payments of the user's bookings (booked under their user id, or under their customer code),
-- on the booking itself or on one of its invoices. Newest first.
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetPaymentHistory
    @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
    WITH bk AS (SELECT b.Id FROM dbo.WN_Bookings b WITH (NOLOCK) WHERE b.IsDeleted = 0 AND (b.UserId = @UserId OR b.CustomerCode IN (SELECT c.Code FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.UserId = @UserId AND c.Code IS NOT NULL)))
    SELECT p.Id AS PaymentId, p.IdGUID AS PaymentPublicId, p.Amount, p.StatusId,
           ISNULL(pm.Label, 'Bank Transfer / Challan') AS PaymentMethod,
           CASE WHEN ISNULL(p.StatusId, 1) = 2 THEN 'Paid' WHEN ISNULL(p.StatusId, 1) = 3 THEN 'Failed'
                WHEN ISNULL(p.StatusId, 1) = 4 THEN 'Refunded' WHEN ISNULL(p.StatusId, 1) = 5 THEN 'Cancelled' ELSE 'Pending' END AS PaymentStatus,
           p.TransactionRef, p.PaidOn, p.CreatedOn, p.BookingIdInt AS BookingId, p.InvoiceId
    FROM dbo.WN_Payments p WITH (NOLOCK)
    LEFT JOIN dbo.WN_PaymentMethods pm WITH (NOLOCK) ON pm.Id = p.PaymentMethodId
    WHERE p.BookingIdInt IN (SELECT Id FROM bk)
       OR p.InvoiceId IN (SELECT i.Id FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.BookingId IN (SELECT Id FROM bk))
    ORDER BY ISNULL(p.PaidOn, p.CreatedOn) DESC, p.Id DESC;
END;
GO

-- GetUserHistoryAsync: the user's bookings (same filter as above). Newest first.
CREATE OR ALTER PROCEDURE dbo.WN_Users_GetBookingHistory
    @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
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
      AND (b.UserId = @UserId OR b.CustomerCode IN (SELECT c.Code FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.UserId = @UserId AND c.Code IS NOT NULL))
    ORDER BY b.CreatedOn DESC;
END;
GO

-- GetUserLocationIdsAsync: the user's assigned locations.
CREATE OR ALTER PROCEDURE dbo.WN_UserLocations_GetByUser
    @UserId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LocationId FROM dbo.WN_UserLocations WITH (NOLOCK) WHERE UserId = @UserId;
END;
GO

-- GetUserLocationsMapAsync: assigned locations (id, name) of several users, for the Users list. @UserIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_UserLocations_GetByUsers
    @UserIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@UserIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT ul.UserId, ul.LocationId, ISNULL(l.Name, '') AS Name
    FROM dbo.WN_UserLocations ul WITH (NOLOCK)
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ul.LocationId
    WHERE ul.UserId IN (SELECT Id FROM @Ids);
END;
GO

-- GetBillingPeriodsAsync: the active billing periods, with IsActive, ordered by SortOrder then Id.
CREATE OR ALTER PROCEDURE dbo.WN_BillingPeriods_GetActive
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, Code, Label, DurationDays, SortOrder, IsActive FROM dbo.WN_BillingPeriods WHERE IsActive = 1 ORDER BY SortOrder, Id;
END;
GO

-- ---- Ownership and access checks (single row, nearly every request: no RECOMPILE) ----------------------------------

-- IsInvoiceOwnedByDbAsync: 1 when the invoice belongs (directly or through its booking) to the user with this e-mail.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_IsOwnedBy
    @Id    INT,
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK)
        LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
        JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(i.UserId, b.UserId)
        WHERE i.Id = @Id AND u.Email = @Email) THEN 1 ELSE 0 END;
END;
GO

-- IsBookingOwnedByDbAsync: 1 when the booking belongs to the user with this e-mail.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_IsOwnedBy
    @Id    INT,
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
        JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
        WHERE b.Id = @Id AND u.Email = @Email) THEN 1 ELSE 0 END;
END;
GO

-- GetSpaceLocationIdAsync: the space's location (no row when the space does not exist).
CREATE OR ALTER PROCEDURE dbo.WN_Spaces_GetLocationId
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LocationId FROM dbo.WN_Spaces WITH (NOLOCK) WHERE Id = @Id;
END;
GO

-- GetSTInvoicePublicIdByInvoiceIdAsync: the newest sales-tax invoice of a customer invoice.
CREATE OR ALTER PROCEDURE dbo.WN_CustomerSTInvoice_GetPublicIdByInvoice
    @InvoiceId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 PublicId FROM dbo.WN_CustomerSTInvoice WITH (NOLOCK) WHERE CustomerInvoiceId = @InvoiceId ORDER BY Id DESC;
END;
GO

-- IsCustomerOfBookingAsync: 1 when the booking is the customer's (code, user, or the user's e-mail).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_IsOfCustomer
    @BookingId  INT,
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
          JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = @CustomerId
          LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
         WHERE b.Id = @BookingId
           AND (c.Code = b.CustomerCode OR (c.UserId IS NOT NULL AND c.UserId = b.UserId) OR (u.Email IS NOT NULL AND c.Email = u.Email))
    ) THEN 1 ELSE 0 END;
END;
GO

-- IsSpaceOfBookingAsync: 1 when the space is the booking's space or one of its lines' spaces.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_IsOfSpace
    @BookingId INT,
    @SpaceId   INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
         WHERE b.Id = @BookingId
           AND (b.SpaceId = @SpaceId OR EXISTS (
                SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                  JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Code = d.SpaceCode
                 WHERE d.BookingGuid = b.IdGUID AND s.Id = @SpaceId))
    ) THEN 1 ELSE 0 END;
END;
GO

-- IsCustomerOfBookingDetailAsync: 1 when the booking line is the customer's.
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_IsOfCustomer
    @BookingDetailId INT,
    @CustomerId      INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
          JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = @CustomerId
          LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
          LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
         WHERE d.Id = @BookingDetailId
           AND (c.Code = d.CustomerCode OR c.Code = b.CustomerCode
                OR (c.UserId IS NOT NULL AND c.UserId = b.UserId) OR (u.Email IS NOT NULL AND c.Email = u.Email))
    ) THEN 1 ELSE 0 END;
END;
GO

-- IsActiveCustomerAttendantAsync: 1 when the person is an active attendant of the customer.
CREATE OR ALTER PROCEDURE dbo.WN_CustomerAttendants_IsActive
    @CustomerId INT,
    @PersonId   INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK)
         WHERE ca.CustomerId = @CustomerId AND ca.PersonId = @PersonId AND ca.IsActive = 1
    ) THEN 1 ELSE 0 END;
END;
GO

-- HasBookingAttendantAsync: 1 when the booking line has an attendant of the customer (that person, when given;
-- with @ActiveOnly = 1 only an assignment that has not ended before today in Pakistan).
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_Exists
    @BookingDetailId INT,
    @CustomerId      INT,
    @PersonId        INT = NULL,
    @ActiveOnly      BIT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
         WHERE ba.BookingDetailId = @BookingDetailId AND ba.CustomerId = @CustomerId
           AND (@PersonId IS NULL OR ba.PersonId = @PersonId)
           AND (@ActiveOnly = 0 OR ba.AssignedTo IS NULL
                OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
    ) THEN 1 ELSE 0 END;
END;
GO

-- GetPersonScopeAsync: result set 1 = does the person exist (count); 2 = locations of their bookings; 3 = their customers.
CREATE OR ALTER PROCEDURE dbo.WN_Persons_GetScope
    @PersonId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(1) FROM dbo.WN_Persons p WITH (NOLOCK) WHERE p.PersonId = @PersonId;
    SELECT DISTINCT s.LocationId
      FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
      JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.Id = ba.BookingDetailId
      JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     WHERE ba.PersonId = @PersonId AND s.LocationId IS NOT NULL;
    SELECT DISTINCT ca.CustomerId FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK) WHERE ca.PersonId = @PersonId;
END;
GO

-- GetBookingDetailIdsInLocationsAsync: the booking lines of spaces in these locations. @LocationIds: "1,2,3";
-- "" or NULL = no location = no rows (the C# sent IN (NULL)).
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_GetIdsInLocations
    @LocationIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Locs TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Locs (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@LocationIds, ''), ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
      JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     WHERE s.LocationId IN (SELECT Id FROM @Locs);
END;
GO

-- After: the 20 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_Users_GetEmailStatus', N'WN_Users_GetSignInStatus', N'WN_Users_GetManagerMap', N'WN_Users_GetEligibleManagers',
               N'WN_Users_GetPaymentHistory', N'WN_Users_GetBookingHistory', N'WN_UserLocations_GetByUser', N'WN_UserLocations_GetByUsers',
               N'WN_BillingPeriods_GetActive', N'WN_Invoices_IsOwnedBy', N'WN_Bookings_IsOwnedBy', N'WN_Spaces_GetLocationId',
               N'WN_CustomerSTInvoice_GetPublicIdByInvoice', N'WN_Bookings_IsOfCustomer', N'WN_Bookings_IsOfSpace',
               N'WN_BookingDetails_IsOfCustomer', N'WN_CustomerAttendants_IsActive', N'WN_BookingAttendants_Exists',
               N'WN_Persons_GetScope', N'WN_BookingDetails_GetIdsInLocations')
ORDER BY name;
