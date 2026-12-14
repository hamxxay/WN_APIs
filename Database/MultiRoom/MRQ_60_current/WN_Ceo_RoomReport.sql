-- 1. Alter dbo.WN_Ceo_RoomReport
CREATE   PROCEDURE [dbo].[WN_Ceo_RoomReport]
    @LocationId INT = NULL,           -- NULL = all locations (the CEO dashboardâ€™s location picker)
    @PMonths    INT = 1,              -- 1 = this month, 3 = this quarter, 12 = this year (to date)
    @BizNow     DATETIME2(0) = NULL,  -- business (Pakistan) wall-clock time from the app clock
    @From       DATE = NULL,          -- CS_01: first day of a custom range (with @To; replaces @PMonths)
    @To         DATE = NULL,          -- CS_01: last day of a custom range (included)
    @LocationIds NVARCHAR(MAX) = NULL -- Optional comma-separated location IDs for location-bound roles
AS
BEGIN
    SET NOCOUNT ON;
    IF @PMonths IS NULL OR @PMonths NOT IN (1, 3, 12) SET @PMonths = 1;
    IF @LocationId <= 0 SET @LocationId = NULL;

    DECLARE @Custom BIT = CASE WHEN @From IS NOT NULL AND @To IS NOT NULL AND @From <= @To THEN 1 ELSE 0 END;
    DECLARE @CustomDays INT = CASE WHEN @Custom = 1 THEN DATEDIFF(DAY, @From, @To) + 1 ELSE 0 END;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @PStart DATE = CASE @PMonths
        WHEN 12 THEN DATEFROMPARTS(YEAR(@Today), 1, 1)
        WHEN 3  THEN DATEFROMPARTS(YEAR(@Today), ((MONTH(@Today) - 1) / 3) * 3 + 1, 1)
        ELSE DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1) END;
    IF @Custom = 1 SET @PStart = @From;
    DECLARE @PFrom DATETIME2(0) = CAST(@PStart AS DATETIME2(0));
    DECLARE @PEndAt DATETIME2(0) = CASE WHEN @Custom = 1 THEN CAST(DATEADD(DAY, 1, @To) AS DATETIME2(0))
                                    ELSE CAST(DATEADD(MONTH, @PMonths, @PStart) AS DATETIME2(0)) END;
    DECLARE @PeriodDays INT = DATEDIFF(DAY, @PStart, CASE WHEN @Custom = 1 AND @To < @Today THEN @To ELSE @Today END) + 1;

    DECLARE @Rooms TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200) NULL, Code NVARCHAR(100) NULL, LocationId INT NULL,
                          Location NVARCHAR(200) NULL, SpaceType NVARCHAR(200) NULL, CategoryCode NVARCHAR(30) NOT NULL,
                          Capacity INT NOT NULL, ListSeatPrice DECIMAL(18,2) NULL, SpaceSeatPrice DECIMAL(18,2) NULL);
    INSERT INTO @Rooms (Id, Name, Code, LocationId, Location, SpaceType, CategoryCode, Capacity, ListSeatPrice, SpaceSeatPrice)
    SELECT s.Id, CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(200)), CAST(s.Code AS NVARCHAR(100)), s.LocationId,
           COALESCE(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CASE WHEN s.LocationId IS NOT NULL THEN CONCAT(N'Location ', s.LocationId) END),
           CAST(COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''), sc.Label) AS NVARCHAR(200)),
           sc.Code, ISNULL(s.Capacity, 0), COALESCE(sp.SeatPrice, lp.SeatPrice), sp.SeatPrice
      FROM dbo.WN_Spaces s WITH (NOLOCK)
      JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
      JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      LEFT JOIN dbo.WN_BillingPeriods sbp WITH (NOLOCK) ON sbp.Id = s.BillingPeriodId
     CROSS APPLY (SELECT CAST(CASE WHEN s.Price > 0 AND (s.BillingPeriodId IS NULL OR sbp.Code = N'Monthly')
                                   THEN s.Price END AS DECIMAL(18,2)) AS SeatPrice) sp
     OUTER APPLY (SELECT TOP 1 p.SeatPrice
                    FROM dbo.WN_SpacePricing p WITH (NOLOCK)
                    JOIN dbo.WN_BillingPeriods bp WITH (NOLOCK) ON bp.Id = p.BillingPeriodId
                   WHERE p.SpaceId = s.Id AND p.IsActive = 1 AND bp.Code = N'Monthly' AND p.SeatPrice > 0
                     AND (p.EffectiveFrom IS NULL OR p.EffectiveFrom <= @Today) AND (p.EffectiveTo IS NULL OR p.EffectiveTo > @Today)
                   ORDER BY p.EffectiveFrom DESC, p.Id DESC) lp
     WHERE s.Status = 1 AND sc.Code IN (N'PrivateOffice', N'SharedSpace')
       AND (@LocationId IS NULL OR s.LocationId = @LocationId)
       AND (@LocationIds IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, N',') WHERE TRY_CAST(value AS INT) IS NOT NULL));

    DECLARE @Conf TABLE (SpaceId INT NOT NULL, Id INT NOT NULL, StartOn DATETIME2(0) NULL, EndOn DATETIME2(0) NOT NULL, PRIMARY KEY (SpaceId, Id));
    INSERT INTO @Conf (SpaceId, Id, StartOn, EndOn)
    SELECT b.SpaceId, b.Id, b.StartOn, b.EndOn
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Rooms r ON r.Id = b.SpaceId
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33) AND b.EndOn > @PFrom
       AND (b.StartOn IS NULL OR b.StartOn < @PEndAt);

    DECLARE @Days TABLE (DayStart DATETIME2(0) PRIMARY KEY, DayEnd DATETIME2(0) NOT NULL);
    INSERT INTO @Days (DayStart, DayEnd)
    SELECT DATEADD(DAY, n.i, @PFrom), DATEADD(DAY, n.i + 1, @PFrom)
      FROM (SELECT a.d + b.d * 10 + c.d * 100 AS i
              FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) a(d)
             CROSS JOIN (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) b(d)
             CROSS JOIN (VALUES (0),(1),(2),(3)) c(d)) n
     WHERE n.i < @PeriodDays;

    -- [0] rooms
    SELECT r.Id AS SpaceId, r.Name, r.Code, r.LocationId, r.Location, r.SpaceType, r.CategoryCode, r.Capacity, r.ListSeatPrice,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                                   WHERE b.SpaceId = r.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)
                                     AND b.StartOn <= @Now AND b.EndOn >= @Now) THEN 1 ELSE 0 END AS BIT) AS OccupiedNow,
           (SELECT COUNT(*) FROM @Days d
             WHERE EXISTS (SELECT 1 FROM @Conf c WHERE c.SpaceId = r.Id AND c.StartOn < d.DayEnd AND c.EndOn > d.DayStart)) AS OccupiedDays,
           @PeriodDays AS PeriodDays,
           (SELECT MIN(nb.StartOn) FROM dbo.WN_Bookings nb WITH (NOLOCK)
             WHERE nb.SpaceId = r.Id AND ISNULL(nb.IsDeleted, 0) = 0 AND nb.BookingStatusId IN (2, 33)
               AND nb.StartOn >= @PEndAt AND nb.StartOn > @Now) AS UpcomingStartOn
      FROM @Rooms r
     ORDER BY r.Location, CASE WHEN TRY_CAST(r.Code AS INT) IS NULL THEN 1 ELSE 0 END, TRY_CAST(r.Code AS INT), r.Code, r.Name, r.Id;

    -- [1] sales
    SELECT b.Id AS BookingId, b.SpaceId,
           COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') AS Customer,
           b.ShiftType AS ShiftRaw, sh.Shift,
           CASE WHEN r.Capacity > 0 AND bs.Seats > r.Capacity THEN r.Capacity ELSE bs.Seats END AS SeatsSold,
           b.StartOn, b.EndOn,
           COALESCE(r.SpaceSeatPrice, bpr.SeatPrice, r.ListSeatPrice) AS ListSeatPriceAtSale,
           mr.MonthlyRent, ISNULL(b.DiscountPercentage, 0) AS DiscountPct,
           CAST(ROUND(mr.MonthlyRent * (1 - ISNULL(b.DiscountPercentage, 0) / 100.0) - fx.FixedMonthly, 2) AS DECIMAL(18,2)) AS SoldMonthly,
           ISNULL(cap.DiscountCap, 0) AS ShiftDiscountCapPct,
           fx.FixedMonthly,
           CAST(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, N'')))) IN (N'amount', N'fixed')
                      AND (ISNULL(b.DiscountAmount, 0) > 0 OR ISNULL(b.DiscountValue, 0) > 0)
                     THEN 1 ELSE 0 END AS BIT) AS FixedDiscount
      FROM @Conf c
      JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = c.Id
      JOIN @Rooms r ON r.Id = c.SpaceId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                      OR (b.UserId IS NOT NULL AND cu.UserId = b.UserId)
                      OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                   ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0
                                 WHEN cu.UserId = b.UserId THEN 1 ELSE 2 END, cu.Id) cust
     CROSS APPLY (SELECT LOWER(LTRIM(RTRIM(ISNULL(b.ShiftType, N'')))) AS S) s0
     CROSS APPLY (SELECT CASE WHEN s0.S LIKE N'morning%' OR s0.S LIKE N'shift[_]morning%' OR s0.S = N'2' THEN N'Morning'
                              WHEN s0.S LIKE N'evening%' OR s0.S LIKE N'night%' OR s0.S LIKE N'shift[_]evening%'
                                OR s0.S LIKE N'shift[_]night%' OR s0.S = N'3' THEN N'Evening'
                              ELSE N'24/7' END AS Shift) sh
     OUTER APPLY (SELECT TOP 1 p.SeatPrice
                    FROM dbo.WN_SpacePricing p WITH (NOLOCK)
                    JOIN dbo.WN_BillingPeriods bp WITH (NOLOCK) ON bp.Id = p.BillingPeriodId
                   WHERE p.Id = b.PricingId AND p.SeatPrice > 0 AND bp.Code = N'Monthly') bpr
     OUTER APPLY (SELECT TOP 1 v.MonthlyRent
                    FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
                   WHERE ISNULL(b.MonthlyRent, 0) = 0 AND v.BookingId = b.Id) vr
     CROSS APPLY (SELECT CAST(COALESCE(NULLIF(b.MonthlyRent, 0), vr.MonthlyRent) AS DECIMAL(18,2)) AS MonthlyRent) mr
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(b.DiscountPercentage, 0) = 0
                                    AND LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, N'')))) IN (N'amount', N'fixed')
                                    AND ISNULL(mr.MonthlyRent, 0) > 0
                               THEN CASE WHEN COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) > mr.MonthlyRent THEN mr.MonthlyRent
                                         ELSE COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) END
                               ELSE 0 END AS DECIMAL(18,2)) AS FixedMonthly) fx
     OUTER APPLY (SELECT TOP 1 q.Capacity
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                   WHERE q.BookingId = b.Id AND q.Capacity > 0
                   ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, CASE WHEN ISNULL(q.IsActive, 1) = 1 THEN 0 ELSE 1 END,
                            q.Version DESC, q.Id DESC) qc
     CROSS APPLY (SELECT CASE WHEN b.Capacity > 0 THEN b.Capacity WHEN qc.Capacity > 0 THEN qc.Capacity
                              ELSE r.Capacity END AS Seats) bs
     OUTER APPLY (SELECT TOP 1 o.DiscountCap
                    FROM dbo.WN_OfferingType o WITH (NOLOCK)
                   WHERE o.LocationId = r.LocationId
                     AND (   (sh.Shift = N'24/7' AND (LOWER(LTRIM(o.Description)) LIKE N'24/7%' OR LOWER(LTRIM(o.Description)) LIKE N'24[_]7%'))
                          OR (sh.Shift = N'Morning' AND LOWER(LTRIM(o.Description)) LIKE N'morning%')
                          OR (sh.Shift = N'Evening' AND (LOWER(LTRIM(o.Description)) LIKE N'evening%' OR LOWER(LTRIM(o.Description)) LIKE N'night%')))
                   ORDER BY CASE WHEN o.Status = 1 THEN 0 ELSE 1 END, o.Id) cap
     ORDER BY c.SpaceId, b.StartOn, b.Id;
END;