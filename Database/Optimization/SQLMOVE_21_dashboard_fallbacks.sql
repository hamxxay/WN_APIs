-- =====================================================================================================================
-- SQLMOVE_21: batch 21 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- DbRepository.cs: the admin dashboard and the sidebar badges, which the C# built for "installed or not" (DashboardRoomsSql: MRQ_61
-- dbo.WN_BookingRoomLines; WN_Invoices.LocationId; BranchSql: BR_01 WN_Contacts.LocationId and INQ_01 WN_Contacts.InquiryCategory;
-- DeviceLocationSql: WN_HIK_Devices.LocationId). The owner decided on 21 December 2026 that live gets every feature script before this API version.
-- 4 new procedures, each doing what the C# does today on a database with every feature script:
--   dbo.WN_Dash_GetOverview            <- GetDashboardOverviewDbAsync (9 result sets; every room of a multi-room booking, MRQ_61)
--   dbo.WN_Dash_GetOccupiedSpaces      <- GetDashboardOccupiedSpacesDbAsync (2 result sets)
--   dbo.WN_Dash_GetSecurityCollected   <- GetDashboardSecurityCollectedDbAsync (an invoice's own location first, then its booking's space)
--   dbo.WN_Nav_GetBadgeItems           <- GetNavBadgeItemsDbAsync (polled every 60 s by every admin tab: no RECOMPILE)
-- Id lists (VARCHAR(MAX), comma separated, built in C# from ints, '-1' = none): @Locs NULL = every location; @Paid / @Voids / @Open
-- are OrderStatus ids from code. @BranchLocs: the tour-inquiry branches (BR_01); NULL = every branch.
-- Live bookings on the dashboard: WN_BookingStatuses codes Pending / Confirmed. A space is "in use" (Occupancy KPI and its list of rooms)
-- when it is active (WN_Spaces.Status = 1) and a live, not deleted booking on it has StartOn <= now <= EndOn (business time, to the
-- second). WN_Dash_GetOverview and WN_Dash_GetOccupiedSpaces keep this rule, so the list always matches the card.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (MRQ_61, BR_01, INQ_01, the WN_Invoices.LocationId
-- and WN_HIK_Devices.LocationId scripts), before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- Admin dashboard overview (read-only): [0] headline numbers, [1] last 6 months, [2] overdue invoices, [3] leases ending soon,
-- [4] bookings waiting for confirmation, [5] receivables aging, [6] occupancy by space type, [7] top customers, [8] lease expiries.
-- Period, series and look-ahead months come from the C# (month / quarter / year or a custom range @FromP .. @ToP).
CREATE OR ALTER PROCEDURE dbo.WN_Dash_GetOverview
    @Locs     VARCHAR(MAX) = NULL,
    @Paid     VARCHAR(MAX),
    @Voids    VARCHAR(MAX),
    @Days     INT,
    @PMonths  INT,
    @BizNow   DATETIME2,
    @Series   INT,
    @Ahead    INT,
    @FromP    DATE = NULL,
    @ToP      DATE = NULL,
    @UtcShift INT = 0
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    DECLARE @PaidT TABLE (Id INT PRIMARY KEY);
    INSERT INTO @PaidT (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Paid, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    DECLARE @VoidT TABLE (Id INT PRIMARY KEY);
    INSERT INTO @VoidT (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Voids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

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
     WHERE s.Status = 1 AND (@Locs IS NULL OR s.LocationId IN (SELECT Id FROM @L))
     OPTION (RECOMPILE);

    -- one row per room (MRQ_61 dbo.WN_BookingRoomLines, rooms 2..n of a multi-room booking included): occupancy counts every room
    DECLARE @Live TABLE (Id INT NOT NULL, SpaceId INT NOT NULL, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, StatusCode NVARCHAR(50) NULL, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, TotalAmount DECIMAL(18,2) NULL, PRIMARY KEY (Id, SpaceId));
    INSERT INTO @Live
    SELECT b.Id, rl.SpaceId, rl.RoomStartOn, rl.RoomEndOn, b.BookingStatusId, bs.Code, b.UserId, b.CustomerCode, b.TotalAmount
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN dbo.WN_BookingRoomLines(@Today) rl ON rl.BookingId = b.Id
      JOIN @Spaces sp ON sp.Id = rl.SpaceId
      JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND bs.Code IN (N'Pending', N'Confirmed');

    -- one row per booking (its own dates and money, labelled by its first room): pending / leases-ending cards, their lists and lease expiries
    DECLARE @LiveB TABLE (Id INT PRIMARY KEY, SpaceId INT, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, StatusCode NVARCHAR(50) NULL, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, TotalAmount DECIMAL(18,2) NULL);
    INSERT INTO @LiveB
    SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, bs.Code, b.UserId, b.CustomerCode, b.TotalAmount
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = b.SpaceId
      JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND bs.Code IN (N'Pending', N'Confirmed');

    DECLARE @Inv TABLE (Id INT PRIMARY KEY, InvoiceNumber NVARCHAR(50), BookingId INT NULL, UserId INT NULL, IssuedOn DATETIME NULL, DueOn DATE NULL, GrandTotal DECIMAL(18,4), PaidTotal DECIMAL(18,4), StatusId INT, WhtAmount DECIMAL(18,4), Owed BIT, PeriodStart DATETIME NULL,
                         Deposit DECIMAL(18,4) NOT NULL DEFAULT 0);   -- the refundable security deposit on the invoice (not revenue; capped at the total)
    -- Owed = still owed, as the Invoices list works it out from the amounts: not Paid (nothing left after WHT, and
    -- something paid or a Paid status). A Paid status with nothing paid is still owed.
    INSERT INTO @Inv
    SELECT i.Id, i.InvoiceNumber, i.BookingId, i.UserId, i.IssuedOn, i.DueOn, ISNULL(i.GrandTotal, 0), ISNULL(i.PaidTotal, 0), i.StatusId, ISNULL(i.WHTAmount, 0),
           CASE WHEN ROUND(ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0), 2) <= 0.005
                     AND (ISNULL(i.PaidTotal, 0) > 0 OR i.StatusId IN (SELECT Id FROM @PaidT)) THEN 0 ELSE 1 END,
           COALESCE(i.BillingPeriodStart, b.StartOn, i.IssuedOn),  -- rent period the invoice is for (Invoiced / Paid / Owed cards of the period)
           CASE WHEN ISNULL(i.SecurityDepositAmount, 0) <= 0 OR ISNULL(i.GrandTotal, 0) <= 0 THEN 0
                WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END   -- as the CEO / Sales dashboards
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     WHERE i.StatusId NOT IN (SELECT Id FROM @VoidT)
        AND ISNULL(i.StatusId, 0) <> 40
        AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus = N'Approved')
       AND (@Locs IS NULL OR COALESCE(i.LocationId, s.LocationId) IN (SELECT Id FROM @L))
     OPTION (RECOMPILE);

    -- [0] headline numbers (Invoiced / Paid / Owed of the period: invoices whose rent period starts in it, not by issue date)
    SELECT
        (SELECT COUNT(*) FROM @Spaces) AS TotalSpaces,
        (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS OccupiedSpaces,
        (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS OccupiedSpacesLastMonth,
        (SELECT COUNT(DISTINCT Id) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS ActiveBookings,
        (SELECT COUNT(DISTINCT Id) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS ActiveBookingsLastMonth,
        (SELECT COUNT(DISTINCT Id) FROM @LiveB WHERE StatusCode = N'Pending' AND EndOn >= @Now) AS PendingConfirmations,
        (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1) AS Outstanding, -- WHT is withheld by the customer, not owed
        (SELECT COUNT(*) FROM @Inv WHERE Owed = 1) AS OutstandingCount,
        (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueAmount,
        (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueCount,
        -- Invoiced / Paid / still owed of the period: rent and charges only. Security deposits are refundable, not revenue, and
        -- have their own cards (Security deposits, Security collected), as on the CEO and Sales dashboards.
        (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS InvoicedThisMonth,
        (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PrevMonthStart AND PeriodStart < @PStart) AS InvoicedLastMonth,
        (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd AND StatusId IN (SELECT Id FROM @PaidT)) AS PaidThisPeriod,
        -- of the period's invoices, what is still owed (same rule as Outstanding: Owed, net of WHT and part payments), its rent share
        (SELECT ISNULL(SUM(CASE WHEN GrandTotal > 0 THEN (GrandTotal - WhtAmount - PaidTotal) * (GrandTotal - Deposit) / GrandTotal ELSE 0 END), 0)
           FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriod,
        (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriodCount,
        (SELECT COUNT(DISTINCT Id) FROM @LiveB WHERE StatusCode = N'Confirmed' AND EndOn >= @Now AND EndOn <= @SoonEnd) AS LeasesEndingSoon;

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
               AND nb.BookingStatusId NOT IN (SELECT bs_.Id FROM dbo.WN_BookingStatuses bs_ WITH (NOLOCK) WHERE bs_.Code IN (N'Rejected', N'NoShow', N'Cancelled'))) AS NewBookings,
           (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE IssuedOn >= m.MStart AND IssuedOn < DATEADD(MONTH, 1, m.MStart)
               AND (@PEnd IS NULL OR (IssuedOn >= @PStart AND IssuedOn < @PEnd))) AS Invoiced,   -- without security deposits
           (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE IssuedOn >= m.MStart AND IssuedOn < DATEADD(MONTH, 1, m.MStart)
               AND (@PEnd IS NULL OR (IssuedOn >= @PStart AND IssuedOn < @PEnd)) AND StatusId IN (SELECT Id FROM @PaidT)) AS Paid,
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
      FROM @LiveB l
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
      FROM @LiveB l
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
           (SELECT COUNT(*) FROM @LiveB l WHERE l.EndOn >= f.MStart AND l.EndOn < DATEADD(MONTH, 1, f.MStart) AND l.EndOn >= @Now) AS Leases,
           (SELECT ISNULL(SUM(l.TotalAmount), 0) FROM @LiveB l WHERE l.EndOn >= f.MStart AND l.EndOn < DATEADD(MONTH, 1, f.MStart) AND l.EndOn >= @Now) AS Value
      FROM f
     ORDER BY f.MStart;
END;
GO

-- The rooms behind the overview's Occupancy KPI (read-only), on the same rule: [0] TotalSpaces = active spaces in the locations,
-- [1] one row per active space with a live booking covering now. When a space has several (e.g. morning + evening shifts) the row
-- shows a confirmed one before a pending one, then the earliest start, and BookingCount says how many there are.
CREATE OR ALTER PROCEDURE dbo.WN_Dash_GetOccupiedSpaces
    @Locs   VARCHAR(MAX) = NULL,
    @BizNow DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    DECLARE @Now DATETIME2(0) = @BizNow;   -- business (Pakistan) wall-clock time from the app clock, as the overview

    -- [0] the card's "of Y": active spaces
    SELECT COUNT(*) AS TotalSpaces
      FROM dbo.WN_Spaces s WITH (NOLOCK)
     WHERE s.Status = 1 AND (@Locs IS NULL OR s.LocationId IN (SELECT Id FROM @L));

    -- [1] the card's "X": active spaces with a live booking right now, one row each
    ;WITH live AS (
        SELECT b.Id, rl.SpaceId, rl.RoomStartOn AS StartOn, rl.RoomEndOn AS EndOn, b.BookingStatusId, b.UserId, b.CustomerCode, COALESCE(rl.RoomSeats, b.Capacity) AS Capacity,
               ROW_NUMBER() OVER (PARTITION BY rl.SpaceId
                                  ORDER BY CASE WHEN lbs.Code = N'Confirmed' THEN 0 ELSE 1 END, rl.RoomStartOn, b.Id) AS rn,
               COUNT(*) OVER (PARTITION BY rl.SpaceId) AS BookingCount
          FROM dbo.WN_Bookings b WITH (NOLOCK)
          JOIN dbo.WN_BookingRoomLines(CAST(@Now AS DATE)) rl ON rl.BookingId = b.Id   -- every room of a multi-room booking (MRQ_61)
          JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = rl.SpaceId
          LEFT JOIN dbo.WN_BookingStatuses lbs WITH (NOLOCK) ON lbs.Id = b.BookingStatusId
         WHERE s.Status = 1 AND (@Locs IS NULL OR s.LocationId IN (SELECT Id FROM @L))
           AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (SELECT bs_.Id FROM dbo.WN_BookingStatuses bs_ WITH (NOLOCK) WHERE bs_.Code IN (N'Pending', N'Confirmed'))
           AND rl.RoomStartOn <= @Now AND rl.RoomEndOn >= @Now
    )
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
     ORDER BY loc.Name, Room, s.Code, s.Id
     OPTION (RECOMPILE);
END;
GO

-- Security-deposit money actually received (read-only; the dashboard's "Security collected" card and its list). Same rule as the CEO
-- dashboard's money received (dbo.WN_Ceo_Records_Receipts, RC_06), deposit part only. [@From, @To) and [@PrevFrom, @PrevEnd) are Pakistan days.
CREATE OR ALTER PROCEDURE dbo.WN_Dash_GetSecurityCollected
    @Locs     VARCHAR(MAX) = NULL,
    @From     DATE,
    @To       DATE = NULL,
    @PrevFrom DATE,
    @PrevEnd  DATE,
    @UtcShift INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    ;WITH rec AS (
        -- active fee receipts: the deposit inside the receipt, on the receipt date
        SELECT N'receipt' AS Kind, fr.Id AS RefId, fr.ReceiptDate AS ReceivedOn, CAST(fr.Code AS NVARCHAR(150)) AS ReceiptNumber,
               CAST(v.Code AS NVARCHAR(100)) AS VoucherNumber, i.Id AS InvoiceId, CAST(i.InvoiceNumber AS NVARCHAR(100)) AS InvoiceNumber,
               b.Id AS BookingId, CAST(b.ChallanNumber AS NVARCHAR(100)) AS ChallanNumber, COALESCE(NULLIF(s.Name, ''), s.Code) AS Space,
               COALESCE(i.LocationId, s.LocationId) AS LocationId, ISNULL(b.UserId, i.UserId) AS UserId, b.CustomerCode, fr.CustomerIdGUID AS CustomerGuid,
               CAST(CASE WHEN fr.SecurityDepositAmount > fr.TotalAmount THEN fr.TotalAmount ELSE fr.SecurityDepositAmount END AS DECIMAL(18,4)) AS Amount
          FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
          LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.PublicId = fr.InvoiceIdGUID
          LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
          LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
          LEFT JOIN dbo.Vouchers v WITH (NOLOCK) ON v.Id = fr.VoucherId
         WHERE fr.Status = 1 AND ISNULL(fr.SecurityDepositAmount, 0) > 0 AND ISNULL(fr.TotalAmount, 0) > 0
           AND (fr.ReceiptDate >= @PrevFrom AND fr.ReceiptDate < @PrevEnd OR fr.ReceiptDate >= @From AND (@To IS NULL OR fr.ReceiptDate < @To))
           AND (@Locs IS NULL OR COALESCE(i.LocationId, s.LocationId) IN (SELECT Id FROM @L))
        UNION ALL
        -- paid payments (Pakistan day = UTC + the zone's offset): their share of the invoice's deposit
        SELECT N'payment', p.Id, pd.PaidDay,
               CAST(COALESCE(NULLIF(LTRIM(RTRIM(p.TransactionRef)), N''), NULLIF(LTRIM(RTRIM(p.GatewayRef)), N''), CONCAT(N'Payment #', p.Id)) AS NVARCHAR(150)),
               NULL, i.Id, CAST(i.InvoiceNumber AS NVARCHAR(100)), b.Id, CAST(b.ChallanNumber AS NVARCHAR(100)), COALESCE(NULLIF(s.Name, ''), s.Code),
               COALESCE(i.LocationId, s.LocationId), COALESCE(b.UserId, i.UserId, p.UserIdInt), b.CustomerCode, NULL,
               CAST(ISNULL(p.Amount, 0) * (CASE WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END) / i.GrandTotal AS DECIMAL(18,4))
          FROM dbo.WN_Payments p WITH (NOLOCK)
          JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = p.InvoiceId
          LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = COALESCE(p.BookingIdInt, i.BookingId)
          LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
         CROSS APPLY (SELECT CAST(DATEADD(MINUTE, @UtcShift, COALESCE(p.PaidOn, p.CreatedOn)) AS DATE) AS PaidDay) pd
         WHERE p.StatusId = 2 AND ISNULL(p.Amount, 0) > 0 AND ISNULL(i.SecurityDepositAmount, 0) > 0 AND ISNULL(i.GrandTotal, 0) > 0
           AND (pd.PaidDay >= @PrevFrom AND pd.PaidDay < @PrevEnd OR pd.PaidDay >= @From AND (@To IS NULL OR pd.PaidDay < @To))
           AND (@Locs IS NULL OR COALESCE(i.LocationId, s.LocationId) IN (SELECT Id FROM @L))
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
     ORDER BY r.ReceivedOn DESC, r.Kind, r.RefId DESC
     OPTION (RECOMPILE);
END;
GO

-- Admin sidebar badges (read-only): one row per item waiting on staff (K = badge, ItemKey = what "read" remembers).
-- @Locs limits the counts that have a location (via the space); machines of other locations are left out (unassigned ones stay);
-- tour inquiries follow @BranchLocs (their branches + those without one, BR_01).
CREATE OR ALTER PROCEDURE dbo.WN_Nav_GetBadgeItems
    @Locs       VARCHAR(MAX) = NULL,
    @BranchLocs VARCHAR(MAX) = NULL,
    @Open       VARCHAR(MAX),
    @Today      DATE,
    @Now        DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    DECLARE @BL TABLE (Id INT PRIMARY KEY);
    INSERT INTO @BL (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@BranchLocs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    DECLARE @OpenT TABLE (Id INT PRIMARY KEY);
    INSERT INTO @OpenT (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Open, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    DECLARE @Items TABLE (K VARCHAR(20) NOT NULL, ItemKey NVARCHAR(100) NOT NULL);

    -- KYC: the documents table is read only by stored procedures elsewhere; skip it if it is not there.
    IF OBJECT_ID(N'dbo.WN_CustomerKYCDocuments', N'U') IS NOT NULL
        INSERT INTO @Items (K, ItemKey)
        SELECT 'Kyc', CONCAT(d.CustomerId, ':', COUNT(*))
          FROM dbo.WN_CustomerKYCDocuments d WITH (NOLOCK)
         WHERE d.IsActive = 1 AND d.Status = 0   -- KycDocumentStatus.Pending
           AND (@Locs IS NULL OR EXISTS (
                SELECT 1
                  FROM dbo.WN_Customers cu WITH (NOLOCK)
                  LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = cu.UserId
                 WHERE cu.Id = d.CustomerId
                   AND (u.LocationId IN (SELECT Id FROM @L) OR EXISTS (
                        SELECT 1
                          FROM dbo.WN_Bookings kb WITH (NOLOCK)
                          JOIN dbo.WN_Spaces ks WITH (NOLOCK) ON ks.Id = kb.SpaceId
                         WHERE ks.LocationId IN (SELECT Id FROM @L)
                           AND (kb.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND kb.UserId = cu.UserId))))))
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
       AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = q.SpaceId AND s.LocationId IN (SELECT Id FROM @L)))
    UNION ALL
    -- contact + book-tour messages still New (WN_Contacts_Insert writes StatusId 1), plus the old website bookings
    -- still only in WN_BookTour (no branch; status 0 / 1 / empty = New, as the list shows them): the same
    -- inquiries as the Tour Inquiries New filter and the dashboard figure. Their keys start with bt.
    SELECT 'Contacts', CAST(ct.Id AS NVARCHAR(20)) FROM dbo.WN_Contacts ct WITH (NOLOCK) WHERE ct.StatusId = 1 AND (@BranchLocs IS NULL OR ct.LocationId IS NULL OR ct.LocationId IN (SELECT Id FROM @BL)) AND ct.InquiryCategory = N'tour'
    UNION ALL
    -- Simple Inquiries (INQ_01): WhatsApp customers who typed free text, still New.
    SELECT 'ContactsGeneral', CAST(ct.Id AS NVARCHAR(20)) FROM dbo.WN_Contacts ct WITH (NOLOCK)
     WHERE ct.StatusId = 1 AND (@BranchLocs IS NULL OR ct.LocationId IS NULL OR ct.LocationId IN (SELECT Id FROM @BL)) AND ct.InquiryCategory = N'general'
    UNION ALL
    SELECT 'Contacts', CONCAT('bt', bt.Id) FROM dbo.WN_BookTour bt WITH (NOLOCK) WHERE ISNULL(bt.Status, 1) IN (0, 1) AND NOT EXISTS (SELECT 1 FROM dbo.WN_Contacts cbt WITH (NOLOCK) WHERE cbt.PublicId = bt.IdGUID)
    UNION ALL
    -- bookings waiting for confirmation (same rule as the dashboard's PendingConfirmations)
    SELECT 'Bookings', CAST(b.Id AS NVARCHAR(20))
      FROM dbo.WN_Bookings b WITH (NOLOCK)
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 5) AND b.EndOn >= @Now
       AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = b.SpaceId AND s.LocationId IN (SELECT Id FROM @L)))
    UNION ALL
    -- accepted by the customer (agreement not sent yet) + declined in the last 7 days
    SELECT 'Quotations', CONCAT(q.Id, ':', q.Status)
      FROM dbo.WN_Quotations q WITH (NOLOCK)
     WHERE (q.Status = 'Accepted'
            OR (q.Status = 'Declined' AND EXISTS (
                   SELECT 1 FROM dbo.WN_QuotationResponses qr WITH (NOLOCK)
                    WHERE qr.QuotationId = q.Id AND qr.ResponseType = 'Declined'
                      AND qr.RespondedDate >= DATEADD(DAY, -7, GETUTCDATE()))))   -- RespondedDate is written with GETUTCDATE()
       AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = q.SpaceId AND s.LocationId IN (SELECT Id FROM @L)))
    UNION ALL
    -- overdue: still owed (Unpaid / Partial / Challan Expire, legacy + OrderStatus) and past the due date
    SELECT 'Invoices', CAST(i.Id AS NVARCHAR(20))
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
     WHERE i.StatusId IN (SELECT Id FROM @OpenT) AND i.DueOn < @Today AND ISNULL(i.StatusId, 0) <> 40
       AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = b.SpaceId AND s.LocationId IN (SELECT Id FROM @L)))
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
       AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = b.SpaceId AND s.LocationId IN (SELECT Id FROM @L)))
    UNION ALL
    -- offline door machines; Last_seen makes a machine that drops off again count as new
    SELECT 'MachinesOffline', CONCAT(hd.Id, ':', CONVERT(VARCHAR(19), hd.Last_seen, 126))
      FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 0 AND (@Locs IS NULL OR hd.LocationId IS NULL OR hd.LocationId IN (SELECT Id FROM @L));

    SELECT K, ItemKey FROM @Items;
END;
GO
