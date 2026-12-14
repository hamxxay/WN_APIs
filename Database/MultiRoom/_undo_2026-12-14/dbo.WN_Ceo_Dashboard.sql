-- 3. Alter dbo.WN_Ceo_Dashboard
CREATE   PROCEDURE [dbo].[WN_Ceo_Dashboard]
    @LocationId    INT = NULL,             -- NULL = all locations
    @PMonths       INT = 1,                -- 1 = this month, 3 = this quarter, 12 = this year (to date)
    @BizNow        DATETIME2(0) = NULL,    -- business (Pakistan) wall-clock time from the app clock
    @OpenStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds still owed (Unpaid / Partial / Challan Expire), CSV
    @PaidStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds paid, CSV
    @VoidStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds void / cancelled, CSV
    @ExpiringDays  INT = 90,               -- leases ending in the next N days
    @InquiriesByLocation BIT = NULL,       -- QA_07: 1 = tour inquiries follow @LocationId by their branch
    @From          DATE = NULL,            -- CS_01: first day of a custom range (with @To; replaces @PMonths)
    @To            DATE = NULL,            -- CS_01: last day of a custom range (included)
    @LocationIds   NVARCHAR(MAX) = NULL    -- Optional comma-separated location IDs for location-bound roles
AS
BEGIN
    SET NOCOUNT ON;
    IF @PMonths NOT IN (1, 3, 12) SET @PMonths = 1;
    IF @LocationId <= 0 SET @LocationId = NULL;

    DECLARE @Custom BIT = CASE WHEN @From IS NOT NULL AND @To IS NOT NULL AND @From <= @To THEN 1 ELSE 0 END;
    DECLARE @CustomDays INT = CASE WHEN @Custom = 1 THEN DATEDIFF(DAY, @From, @To) + 1 ELSE 0 END;
    DECLARE @InqByLoc BIT = CASE WHEN @InquiriesByLocation = 1 AND COL_LENGTH(N'dbo.WN_Contacts', N'LocationId') IS NOT NULL THEN 1 ELSE 0 END;
    DECLARE @InqLocationId INT = CASE WHEN @InqByLoc = 1 THEN @LocationId ELSE NULL END;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, SYSDATETIME());
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @MonthStart DATE = DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1);
    DECLARE @PStart DATE = CASE @PMonths
        WHEN 12 THEN DATEFROMPARTS(YEAR(@Today), 1, 1)
        WHEN 3  THEN DATEFROMPARTS(YEAR(@Today), ((MONTH(@Today) - 1) / 3) * 3 + 1, 1)
        ELSE @MonthStart END;
    IF @Custom = 1 SET @PStart = @From;
    DECLARE @PrevStart DATE = CASE WHEN @Custom = 1 THEN DATEADD(DAY, -@CustomDays, @PStart) ELSE DATEADD(MONTH, -@PMonths, @PStart) END;
    DECLARE @PrevEnd DATE = CASE WHEN @Custom = 1 THEN @PStart
                                 ELSE DATEADD(DAY, DATEDIFF(DAY, @PStart, @Today) + 1, @PrevStart) END;
    DECLARE @CEnd DATETIME2(0) = CASE WHEN @Custom = 1 THEN CAST(DATEADD(DAY, 1, @To) AS DATETIME2(0)) ELSE CAST(N'9999-12-31' AS DATETIME2(0)) END;
    DECLARE @UShift INT = CASE WHEN @Custom = 1 THEN -5 ELSE 0 END;
    DECLARE @UStart DATETIME2(0) = DATEADD(HOUR, @UShift, CAST(@PStart AS DATETIME2(0)));
    DECLARE @UEnd DATETIME2(0) = CASE WHEN @Custom = 1 THEN DATEADD(HOUR, -5, @CEnd) ELSE @CEnd END;
    DECLARE @UPrevStart DATETIME2(0) = DATEADD(HOUR, @UShift, CAST(@PrevStart AS DATETIME2(0)));
    DECLARE @UPrevEnd DATETIME2(0) = DATEADD(HOUR, @UShift, CAST(@PrevEnd AS DATETIME2(0)));
    DECLARE @PEnd DATE = CASE WHEN @Custom = 1 THEN DATEADD(DAY, 1, @To)
                              ELSE DATEADD(MONTH, @PMonths, @PStart) END;
    DECLARE @PeriodAgo DATETIME2(0) = CASE WHEN @Custom = 1 THEN DATEADD(DAY, -@CustomDays, @Now)
                                           ELSE DATEADD(MONTH, -@PMonths, @Now) END;
    DECLARE @SeriesStart DATE = DATEADD(MONTH, -11, @MonthStart);
    DECLARE @Earliest DATE = CASE WHEN @PrevStart < @SeriesStart THEN @PrevStart ELSE @SeriesStart END;
    DECLARE @ExpEnd DATETIME2(0) = DATEADD(DAY, ISNULL(@ExpiringDays, 90), @Now);
    DECLARE @Open TABLE (Id INT PRIMARY KEY);
    DECLARE @Paid TABLE (Id INT PRIMARY KEY);
    DECLARE @Void TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Open (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@OpenStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    INSERT INTO @Paid (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@PaidStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    INSERT INTO @Void (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@VoidStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    DECLARE @Spaces TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200), LocationId INT NULL, SpaceTypeId INT NULL, IsOccupied INT NOT NULL,
                           CategoryCode NVARCHAR(30) NULL, IsRoom BIT NOT NULL, CreatedOn DATETIME NULL,
                           Seats INT NOT NULL, SeatsSold INT NOT NULL);
    INSERT INTO @Spaces (Id, Name, LocationId, SpaceTypeId, IsOccupied, CategoryCode, IsRoom, CreatedOn, Seats, SeatsSold)
    SELECT s.Id, CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(200)), s.LocationId, s.SpaceTypeId,
           CASE WHEN ISNULL(cur.Bookings, 0) > 0 THEN 1 ELSE 0 END,
           cat.Code, CASE WHEN cat.Code IN (N'PrivateOffice', N'SharedSpace') THEN 1 ELSE 0 END, s.CreatedOn, rs.Seats,
           CASE WHEN ISNULL(cur.Seats, 0) > rs.Seats THEN rs.Seats ELSE ISNULL(cur.Seats, 0) END
      FROM dbo.WN_Spaces s WITH (NOLOCK)
     OUTER APPLY (SELECT TOP 1 CAST(sc.Code AS NVARCHAR(30)) AS Code, CAST(COALESCE(NULLIF(sc.Label, N''), sc.Code) AS NVARCHAR(200)) AS Label
                    FROM dbo.WN_SpaceTypes st WITH (NOLOCK)
                    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                   WHERE st.Id = s.SpaceTypeId) cat
     CROSS APPLY (SELECT CASE WHEN ISNULL(s.Capacity, 0) > 0 THEN CAST(s.Capacity AS INT) ELSE 1 END AS Seats) rs
     OUTER APPLY (SELECT COUNT(*) AS Bookings, SUM(bs.Seats) AS Seats
                    FROM dbo.WN_Bookings b WITH (NOLOCK)
                   OUTER APPLY (SELECT TOP 1 q.Capacity FROM dbo.WN_Quotations q WITH (NOLOCK)
                                 WHERE q.BookingId = b.Id AND q.Capacity > 0
                                 ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, q.Id DESC) qc
                   CROSS APPLY (SELECT CASE WHEN b.Capacity > 0 THEN b.Capacity WHEN qc.Capacity > 0 THEN qc.Capacity ELSE rs.Seats END AS Seats) b0
                   CROSS APPLY (SELECT CASE WHEN b0.Seats > rs.Seats THEN rs.Seats ELSE b0.Seats END AS Seats) bs
                   WHERE b.SpaceId = s.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)
                     AND b.StartOn <= @Now AND b.EndOn >= @Now) cur
     WHERE s.Status = 1
       AND (@LocationId IS NULL OR s.LocationId = @LocationId)
       AND (@LocationIds IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, N',') WHERE TRY_CAST(value AS INT) IS NOT NULL));

    DECLARE @Live TABLE (Id INT PRIMARY KEY, SpaceId INT, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT,
                         UserId INT NULL, CustomerCode NVARCHAR(50) NULL, MonthlyRent DECIMAL(18,2) NULL,
                         NetMonthly DECIMAL(18,2) NULL);
    INSERT INTO @Live (Id, SpaceId, StartOn, EndOn, StatusId, UserId, CustomerCode, MonthlyRent, NetMonthly)
    SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, b.UserId, b.CustomerCode, b.MonthlyRent,
           CASE WHEN b.EndOn >= @Now AND b.EndOn <= @ExpEnd
                THEN CAST(ROUND(mr.MonthlyRent * (1 - ISNULL(b.DiscountPercentage, 0) / 100.0) - fx.FixedMonthly, 2) AS DECIMAL(18,2)) END
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = b.SpaceId
     OUTER APPLY (SELECT TOP 1 v.MonthlyRent FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
                   WHERE ISNULL(b.MonthlyRent, 0) = 0 AND b.EndOn >= @Now AND b.EndOn <= @ExpEnd AND v.BookingId = b.Id) vr
     CROSS APPLY (SELECT CAST(COALESCE(NULLIF(b.MonthlyRent, 0), vr.MonthlyRent) AS DECIMAL(18,2)) AS MonthlyRent) mr
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(b.DiscountPercentage, 0) = 0
                                    AND LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, N'')))) IN (N'amount', N'fixed')
                                    AND ISNULL(mr.MonthlyRent, 0) > 0
                               THEN CASE WHEN COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) > mr.MonthlyRent THEN mr.MonthlyRent
                                         ELSE COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) END
                               ELSE 0 END AS DECIMAL(18,2)) AS FixedMonthly) fx
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33);

    DECLARE @New TABLE (Id INT PRIMARY KEY, LocationId INT NULL, CreatedOn DATETIME NULL, Amount DECIMAL(18,4) NOT NULL);
    INSERT INTO @New
    SELECT b.Id, sp.LocationId, b.CreatedOn, ISNULL(COALESCE(NULLIF(fi.GrandTotal, 0), b.TotalAmount), 0)
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = b.SpaceId
     OUTER APPLY (SELECT TOP 1 ISNULL(i.GrandTotal, 0) AS GrandTotal FROM dbo.WN_Invoices i WITH (NOLOCK)
                   WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40) ORDER BY i.Id) fi
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId NOT IN (3, 4, 6, 86) AND b.CreatedOn >= DATEADD(HOUR, @UShift, CAST(@Earliest AS DATETIME2(0)));

    DECLARE @Inv TABLE (Id INT PRIMARY KEY, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, LocationId INT NULL,
                        IssuedOn DATE NULL, DueOn DATE NULL, GrandTotal DECIMAL(18,4) NOT NULL, PaidTotal DECIMAL(18,4) NOT NULL,
                        WhtAmount DECIMAL(18,4) NOT NULL, IsOpen BIT NOT NULL, IsPaid BIT NOT NULL,
                        PeriodOn DATE NULL, IsAdvance BIT NOT NULL,
                        Deposit DECIMAL(18,4) NOT NULL, Collected DECIMAL(18,4) NOT NULL);
    INSERT INTO @Inv
    SELECT i.Id, ISNULL(b.UserId, i.UserId), b.CustomerCode, sp.LocationId, i.IssuedOn, i.DueOn,
           ISNULL(i.GrandTotal, 0), ISNULL(i.PaidTotal, 0), ISNULL(i.WHTAmount, 0),
           CASE WHEN o.Id IS NULL THEN 0 ELSE 1 END, CASE WHEN p.Id IS NULL THEN 0 ELSE 1 END,
           pd.PeriodOn, CASE WHEN o.Id IS NOT NULL AND pd.PeriodOn > @Today AND (i.DueOn IS NULL OR i.DueOn >= @Today) AND ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) > 0 THEN 1 ELSE 0 END,
           cp.Deposit, cc.Collected
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN @Spaces sp ON sp.Id = b.SpaceId
      LEFT JOIN @Open o ON o.Id = i.StatusId
      LEFT JOIN @Paid p ON p.Id = i.StatusId
     CROSS APPLY (SELECT COALESCE(CAST(i.BillingPeriodStart AS DATE), TRY_CONVERT(DATE, SUBSTRING(i.Notes, NULLIF(PATINDEX(N'%Period [0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]%', i.Notes), 0) + 7, 10), 23), i.IssuedOn) AS PeriodOn) pd
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(i.SecurityDepositAmount, 0) <= 0 OR ISNULL(i.GrandTotal, 0) <= 0 THEN 0 WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END AS DECIMAL(18,4)) AS Deposit,
                         CAST(CASE WHEN p.Id IS NOT NULL THEN ISNULL(i.GrandTotal, 0) WHEN o.Id IS NOT NULL AND ISNULL(i.PaidTotal, 0) > 0 THEN CASE WHEN ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) <= 0 THEN ISNULL(i.GrandTotal, 0) ELSE ISNULL(i.PaidTotal, 0) END ELSE 0 END AS DECIMAL(18,4)) AS Settled) cp
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(i.GrandTotal, 0) > 0 THEN cp.Settled * (ISNULL(i.GrandTotal, 0) - cp.Deposit) / i.GrandTotal ELSE 0 END AS DECIMAL(18,4)) AS Collected) cc
     WHERE i.StatusId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @Void v WHERE v.Id = i.StatusId) AND ISNULL(i.StatusId, 0) <> 40
       AND (@LocationId IS NULL AND @LocationIds IS NULL OR sp.Id IS NOT NULL);

    DECLARE @Loc TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200));
    INSERT INTO @Loc
    SELECT l.Id, ISNULL(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CONCAT(N'Location ', l.Id))
      FROM dbo.WN_Locations l WITH (NOLOCK)
     WHERE (l.IsActive = 1 OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.LocationId = l.Id AND s.Status = 1))
       AND (@LocationIds IS NULL OR l.Id IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, N',') WHERE TRY_CAST(value AS INT) IS NOT NULL));

    -- [0] locations
    SELECT Id AS LocationId, Name FROM @Loc ORDER BY Name;

    DECLARE @IPEnd DATE = CASE WHEN @Custom = 1 THEN @PEnd ELSE DATEADD(MONTH, 1, @MonthStart) END;
    DECLARE @IPrevStart DATE = @PrevStart;
    DECLARE @IPrevEnd DATE = CASE WHEN @Custom = 1 THEN @PrevEnd ELSE DATEADD(MONTH, -@PMonths, @IPEnd) END;

    -- [1] money
    SELECT
        (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodOn >= @PStart AND PeriodOn < @IPEnd) AS Invoiced,
        (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodOn >= @IPrevStart AND PeriodOn < @IPrevEnd) AS InvoicedPrev,
        (SELECT ISNULL(SUM(Collected), 0) FROM @Inv WHERE PeriodOn >= @PStart AND PeriodOn < @IPEnd) AS Collected,
        (SELECT ISNULL(SUM(Collected), 0) FROM @Inv WHERE PeriodOn >= @IPrevStart AND PeriodOn < @IPrevEnd) AS CollectedPrev,
        (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE IsOpen = 1 AND IsAdvance = 0 AND GrandTotal - WhtAmount - PaidTotal > 0) AS Outstanding,
        (SELECT COUNT(*) FROM @Inv WHERE IsOpen = 1 AND IsAdvance = 0 AND GrandTotal - WhtAmount - PaidTotal > 0) AS OutstandingCount,
        (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE IsOpen = 1 AND DueOn < @Today AND GrandTotal - WhtAmount - PaidTotal > 0) AS Overdue,
        (SELECT COUNT(*) FROM @Inv WHERE IsOpen = 1 AND DueOn < @Today AND GrandTotal - WhtAmount - PaidTotal > 0) AS OverdueCount,
        (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE IsAdvance = 1) AS BilledInAdvance,
        (SELECT COUNT(*) FROM @Inv WHERE IsAdvance = 1) AS BilledInAdvanceCount,
        (SELECT ISNULL(SUM(Deposit), 0) FROM @Inv WHERE PeriodOn >= @PStart AND PeriodOn < @IPEnd) AS SecurityDeposits,
        (SELECT ISNULL(SUM(Deposit), 0) FROM @Inv WHERE PeriodOn >= @IPrevStart AND PeriodOn < @IPrevEnd) AS SecurityDepositsPrev,
        (SELECT COUNT(*) FROM @Inv WHERE PeriodOn >= @PStart AND PeriodOn < @IPEnd AND Deposit > 0) AS SecurityDepositsCount,
        @IPrevStart AS InvoicePrevFrom, DATEADD(DAY, -1, @IPrevEnd) AS InvoicePrevTo;

    -- [2] last 12 months
    ;WITH m AS (
        SELECT n, DATEADD(MONTH, -n, @MonthStart) AS MStart
          FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11)) v(n)
    )
    SELECT CONVERT(CHAR(7), m.MStart, 126) AS [Month],
           (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodOn >= m.MStart AND PeriodOn < DATEADD(MONTH, 1, m.MStart)) AS Invoiced,
           (SELECT ISNULL(SUM(Collected), 0) FROM @Inv WHERE PeriodOn >= m.MStart AND PeriodOn < DATEADD(MONTH, 1, m.MStart)) AS Collected,
           (SELECT COUNT(*) FROM @New WHERE CreatedOn >= m.MStart AND CreatedOn < DATEADD(MONTH, 1, m.MStart)) AS NewBookings,
           (SELECT COUNT(DISTINCT lv.SpaceId) FROM @Live lv JOIN @Spaces t ON t.Id = lv.SpaceId
             WHERE t.IsRoom = 1 AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At) AND lv.StartOn <= x.At AND lv.EndOn >= x.At) AS Occupied,
           (SELECT COUNT(*) FROM @Spaces t WHERE t.IsRoom = 1 AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At)) AS TotalSpaces,
           (SELECT COUNT(DISTINCT lv.SpaceId) FROM @Live lv JOIN @Spaces t ON t.Id = lv.SpaceId
             WHERE t.CategoryCode = N'PrivateOffice' AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At) AND lv.StartOn <= x.At AND lv.EndOn >= x.At) AS PrivateOfficeOccupied,
           (SELECT COUNT(*) FROM @Spaces t WHERE t.CategoryCode = N'PrivateOffice' AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At)) AS PrivateOfficeTotal,
           (SELECT COUNT(DISTINCT lv.SpaceId) FROM @Live lv JOIN @Spaces t ON t.Id = lv.SpaceId
             WHERE t.CategoryCode = N'SharedSpace' AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At) AND lv.StartOn <= x.At AND lv.EndOn >= x.At) AS SharedSpaceOccupied,
           (SELECT COUNT(*) FROM @Spaces t WHERE t.CategoryCode = N'SharedSpace' AND (t.CreatedOn IS NULL OR t.CreatedOn <= x.At)) AS SharedSpaceTotal
      FROM m
     CROSS APPLY (SELECT CASE WHEN m.n = 0 THEN @Now ELSE DATEADD(SECOND, -1, CAST(DATEADD(MONTH, 1, m.MStart) AS DATETIME2(0))) END AS At) x;

    -- [3] aging
    SELECT b.BucketKey AS Bucket, b.Label,
           ISNULL(SUM(x.Balance), 0) AS Amount,
           COUNT(x.Id) AS [Count]
      FROM (VALUES ('not_due', N'Not due', 0), ('1_30', N'1-30 days', 1), ('31_60', N'31-60 days', 2),
                   ('61_90', N'61-90 days', 3), ('90_plus', N'90+ days', 4)) b(BucketKey, Label, SortOrder)
      LEFT JOIN (
            SELECT i.Id, (i.GrandTotal - i.WhtAmount - i.PaidTotal) AS Balance,
                   CASE WHEN i.DueOn IS NULL OR i.DueOn >= @Today THEN 0
                        WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 30 THEN 1
                        WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 60 THEN 2
                        WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 90 THEN 3
                        ELSE 4 END AS SortOrder
              FROM @Inv i WHERE i.IsOpen = 1 AND i.IsAdvance = 0
               AND i.GrandTotal - i.WhtAmount - i.PaidTotal > 0
      ) x ON x.SortOrder = b.SortOrder
     GROUP BY b.BucketKey, b.Label, b.SortOrder
     ORDER BY b.SortOrder;

    -- [4] top 5 customers
    SELECT TOP 5 t.CustomerId, MAX(t.Customer) AS Name, SUM(t.GrandTotal) AS Amount, COUNT(*) AS Invoices
      FROM (
            SELECT i.GrandTotal - i.Deposit AS GrandTotal, cust.Id AS CustomerId,
                   COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), CONCAT(N'Customer #', i.UserId)) AS Customer
              FROM @Inv i
              LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = i.UserId
             OUTER APPLY (SELECT TOP 1 cu.Id, COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                            FROM dbo.WN_Customers cu WITH (NOLOCK)
                           WHERE (i.CustomerCode IS NOT NULL AND cu.Code = i.CustomerCode)
                              OR (i.UserId IS NOT NULL AND cu.UserId = i.UserId)
                              OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                           ORDER BY CASE WHEN i.CustomerCode IS NOT NULL AND cu.Code = i.CustomerCode THEN 0
                                         WHEN cu.UserId = i.UserId THEN 1 ELSE 2 END, cu.Id) cust
             WHERE i.PeriodOn >= @SeriesStart AND i.PeriodOn < DATEADD(MONTH, 1, @MonthStart)
      ) t
     GROUP BY t.CustomerId, CASE WHEN t.CustomerId IS NULL THEN t.Customer END
     ORDER BY SUM(t.GrandTotal) DESC;

    -- [5] occupancy
    SELECT a.TotalSpaces, a.OccupiedSpaces, p.OccupiedSpacesPrev,
           (SELECT COUNT(*) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS ActiveBookings,
           (SELECT COUNT(*) FROM @New WHERE CreatedOn >= @UStart AND CreatedOn < @UEnd) AS NewBookings,
           (SELECT COUNT(*) FROM @New WHERE CreatedOn >= @UPrevStart AND CreatedOn < @UPrevEnd) AS NewBookingsPrev,
           a.TotalSpacesPrev, a.TotalSeats, a.SeatsSold,
           a.PrivateOfficeTotal, a.PrivateOfficeOccupied, p.PrivateOfficeOccupiedPrev, a.PrivateOfficeTotalPrev,
           a.PrivateOfficeSeats, a.PrivateOfficeSeatsSold,
           a.SharedSpaceTotal, a.SharedSpaceOccupied, p.SharedSpaceOccupiedPrev, a.SharedSpaceTotalPrev,
           a.SharedSpaceSeats, a.SharedSpaceSeatsSold
      FROM (SELECT COUNT(*) AS TotalSpaces, ISNULL(SUM(sp.IsOccupied), 0) AS OccupiedSpaces,
                   ISNULL(SUM(CASE WHEN (sp.CreatedOn IS NULL OR sp.CreatedOn <= @PeriodAgo) THEN 1 ELSE 0 END), 0) AS TotalSpacesPrev,
                   ISNULL(SUM(sp.Seats), 0) AS TotalSeats, ISNULL(SUM(sp.SeatsSold), 0) AS SeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN 1 ELSE 0 END), 0) AS PrivateOfficeTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.IsOccupied ELSE 0 END), 0) AS PrivateOfficeOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' AND (sp.CreatedOn IS NULL OR sp.CreatedOn <= @PeriodAgo) THEN 1 ELSE 0 END), 0) AS PrivateOfficeTotalPrev,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.Seats ELSE 0 END), 0) AS PrivateOfficeSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.SeatsSold ELSE 0 END), 0) AS PrivateOfficeSeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN 1 ELSE 0 END), 0) AS SharedSpaceTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.IsOccupied ELSE 0 END), 0) AS SharedSpaceOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' AND (sp.CreatedOn IS NULL OR sp.CreatedOn <= @PeriodAgo) THEN 1 ELSE 0 END), 0) AS SharedSpaceTotalPrev,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.Seats ELSE 0 END), 0) AS SharedSpaceSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.SeatsSold ELSE 0 END), 0) AS SharedSpaceSeatsSold
              FROM @Spaces sp WHERE sp.IsRoom = 1) a
     CROSS JOIN (SELECT COUNT(DISTINCT lv.SpaceId) AS OccupiedSpacesPrev,
                        COUNT(DISTINCT CASE WHEN t.CategoryCode = N'PrivateOffice' THEN lv.SpaceId END) AS PrivateOfficeOccupiedPrev,
                        COUNT(DISTINCT CASE WHEN t.CategoryCode = N'SharedSpace' THEN lv.SpaceId END) AS SharedSpaceOccupiedPrev
                   FROM dbo.WN_Bookings lv WITH (NOLOCK)
                   JOIN @Spaces t ON t.Id = lv.SpaceId
                  WHERE t.IsRoom = 1 AND ISNULL(lv.IsDeleted, 0) = 0 AND lv.BookingStatusId IN (2, 33)
                    AND lv.StartOn <= @PeriodAgo AND lv.EndOn >= @PeriodAgo) p;

    -- [6] occupancy by space type
    SELECT st.Id AS SpaceTypeId,
           CAST(COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''), sc.Label) AS NVARCHAR(200)) AS Name,
           COUNT(sp.Id) AS Total,
           ISNULL(SUM(sp.IsOccupied), 0) AS Occupied
      FROM dbo.WN_SpaceTypes st WITH (NOLOCK)
      JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
      JOIN @Spaces sp ON sp.SpaceTypeId = st.Id
     WHERE sp.IsRoom = 1
     GROUP BY st.Id, st.Name, st.Description, sc.Label
     ORDER BY COUNT(sp.Id) DESC, Name;

    -- [7] occupancy by location
    SELECT x.LocationId, x.Name, x.Total, x.Occupied,
           x.TotalSeats, x.SeatsSold,
           x.PrivateOfficeTotal, x.PrivateOfficeOccupied,
           x.PrivateOfficeSeats, x.PrivateOfficeSeatsSold,
           x.SharedSpaceTotal, x.SharedSpaceOccupied,
           x.SharedSpaceSeats, x.SharedSpaceSeatsSold
      FROM (SELECT l.Id AS LocationId, l.Name, 0 AS Sort,
                   COUNT(sp.Id) AS Total,
                   ISNULL(SUM(sp.IsOccupied), 0) AS Occupied,
                   ISNULL(SUM(sp.Seats), 0) AS TotalSeats,
                   ISNULL(SUM(sp.SeatsSold), 0) AS SeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN 1 ELSE 0 END), 0) AS PrivateOfficeTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.IsOccupied ELSE 0 END), 0) AS PrivateOfficeOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.Seats ELSE 0 END), 0) AS PrivateOfficeSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.SeatsSold ELSE 0 END), 0) AS PrivateOfficeSeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN 1 ELSE 0 END), 0) AS SharedSpaceTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.IsOccupied ELSE 0 END), 0) AS SharedSpaceOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.Seats ELSE 0 END), 0) AS SharedSpaceSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.SeatsSold ELSE 0 END), 0) AS SharedSpaceSeatsSold
              FROM @Loc l
              LEFT JOIN @Spaces sp ON sp.LocationId = l.Id AND sp.IsRoom = 1
             WHERE @LocationId IS NULL OR l.Id = @LocationId
             GROUP BY l.Id, l.Name
            UNION ALL
            SELECT NULL, N'No location', 1,
                   COUNT(sp.Id) AS Total,
                   ISNULL(SUM(sp.IsOccupied), 0) AS Occupied,
                   ISNULL(SUM(sp.Seats), 0) AS TotalSeats,
                   ISNULL(SUM(sp.SeatsSold), 0) AS SeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN 1 ELSE 0 END), 0) AS PrivateOfficeTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.IsOccupied ELSE 0 END), 0) AS PrivateOfficeOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.Seats ELSE 0 END), 0) AS PrivateOfficeSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'PrivateOffice' THEN sp.SeatsSold ELSE 0 END), 0) AS PrivateOfficeSeatsSold,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN 1 ELSE 0 END), 0) AS SharedSpaceTotal,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.IsOccupied ELSE 0 END), 0) AS SharedSpaceOccupied,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.Seats ELSE 0 END), 0) AS SharedSpaceSeats,
                   ISNULL(SUM(CASE WHEN sp.CategoryCode = N'SharedSpace' THEN sp.SeatsSold ELSE 0 END), 0) AS SharedSpaceSeatsSold
              FROM @Spaces sp
             WHERE sp.IsRoom = 1 AND (sp.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = sp.LocationId))
            HAVING COUNT(sp.Id) > 0) x
     ORDER BY x.Sort, x.Name;

    -- [8] leases expiring
    SELECT TOP 50 lv.Id AS BookingId,
           COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') AS Customer,
           sp.Name AS Space, loc.Name AS Location, lv.EndOn, ISNULL(lv.NetMonthly, 0) AS MonthlyAmount
      FROM @Live lv
      JOIN @Spaces sp ON sp.Id = lv.SpaceId
      LEFT JOIN @Loc loc ON loc.Id = sp.LocationId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = lv.UserId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE (lv.CustomerCode IS NOT NULL AND cu.Code = lv.CustomerCode)
                      OR (lv.UserId IS NOT NULL AND cu.UserId = lv.UserId)
                      OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                   ORDER BY CASE WHEN lv.CustomerCode IS NOT NULL AND cu.Code = lv.CustomerCode THEN 0
                                 WHEN cu.UserId = lv.UserId THEN 1 ELSE 2 END, cu.Id) cust
     WHERE lv.StatusId IN (2, 33) AND lv.EndOn >= @Now AND lv.EndOn <= @ExpEnd
     ORDER BY lv.EndOn, lv.Id;

    -- [9] sales funnel
    DECLARE @Inq TABLE (Id INT, Name NVARCHAR(MAX), PhoneNumber NVARCHAR(MAX), InquiryType NVARCHAR(20), ReferenceName NVARCHAR(MAX),
                        StatusId INT, CreatedOn DATETIME2, FeedbackOutcome NVARCHAR(MAX), FeedbackReason NVARCHAR(MAX));
    DECLARE @SStart DATETIME2(0) = DATEADD(HOUR, -5, CAST(@PStart AS DATETIME2(0)));
    DECLARE @SEnd DATETIME2(0) = @UEnd;
    DECLARE @InqFrom DATETIME2 = CAST(@SStart AS DATETIME2);
    DECLARE @InqTo DATETIME2 = CASE WHEN @Custom = 1 THEN CAST(@UEnd AS DATETIME2) END;
    INSERT INTO @Inq EXEC dbo.WN_Ceo_InquiryRows @From = @InqFrom, @To = @InqTo, @LocationId = @InqLocationId;

    DECLARE @InqNoBranch INT = NULL;
    DECLARE @InqNb TABLE (Id INT, Name NVARCHAR(MAX), PhoneNumber NVARCHAR(MAX), InquiryType NVARCHAR(20), ReferenceName NVARCHAR(MAX),
                          StatusId INT, CreatedOn DATETIME2, FeedbackOutcome NVARCHAR(MAX), FeedbackReason NVARCHAR(MAX));
    IF @InqLocationId IS NOT NULL
    BEGIN
        INSERT INTO @InqNb EXEC dbo.WN_Ceo_InquiryRows @From = @InqFrom, @To = @InqTo, @LocationId = NULL, @NoBranchOnly = 1;
        SET @InqNoBranch = (SELECT COUNT(*) FROM @InqNb);
    END
    DECLARE @Quotations INT, @Accepted INT, @QuotationValue DECIMAL(18,2), @QuotationsBooked INT;
    SELECT @Quotations = COUNT(q.Id),
           @Accepted = ISNULL(SUM(CASE WHEN q.Status IN ('Accepted', 'AgreementSent', 'Signed', 'Converted') THEN 1 ELSE 0 END), 0),
           @QuotationValue = ISNULL(SUM(q.TotalAmount), 0),
           @QuotationsBooked = ISNULL(SUM(CASE WHEN q.Status = 'Converted' AND bk.Id IS NOT NULL THEN 1 ELSE 0 END), 0)
      FROM dbo.WN_Quotations q WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = q.SpaceId
      LEFT JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = q.BookingId AND ISNULL(bk.IsDeleted, 0) = 0 AND bk.BookingStatusId NOT IN (3, 4, 6, 86)
     WHERE ISNULL(q.IsActive, 1) = 1 AND q.CreatedDate >= @SStart AND q.CreatedDate < @SEnd;

    DECLARE @Sold TABLE (Id INT PRIMARY KEY, SellerId INT NULL, Value DECIMAL(18,2) NOT NULL, FromQuotation BIT NOT NULL);
    INSERT INTO @Sold (Id, SellerId, Value, FromQuotation)
    SELECT n.Id, COALESCE(qs.CreatedById, b.CreatedById),
           ISNULL(COALESCE(cv.TotalContractAmount, b.TotalAmount), 0),
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Quotations qc WITH (NOLOCK) WHERE qc.BookingId = b.Id AND qc.Status = 'Converted') THEN 1 ELSE 0 END
      FROM @New n
      JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = n.Id
     OUTER APPLY (SELECT TOP 1 q.CreatedById
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                   WHERE q.BookingId = b.Id AND q.CreatedById IS NOT NULL
                   ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, CASE WHEN ISNULL(q.IsActive, 1) = 1 THEN 0 ELSE 1 END,
                            q.Version DESC, q.Id DESC) qs
     OUTER APPLY (SELECT TOP 1 v.TotalContractAmount FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK) WHERE v.BookingId = b.Id) cv
     WHERE n.CreatedOn >= @UStart AND n.CreatedOn < @UEnd;

    SELECT (SELECT COUNT(*) FROM @Inq) AS Inquiries,
           @Quotations AS Quotations, @Accepted AS Accepted, @QuotationValue AS QuotationValue,
           (SELECT COUNT(*) FROM @New WHERE CreatedOn >= @UStart AND CreatedOn < @UEnd) AS Bookings,
           (SELECT ISNULL(SUM(Amount), 0) FROM @New WHERE CreatedOn >= @UStart AND CreatedOn < @UEnd) AS BookingValue,
           @InqByLoc AS InqByLocation,
           @QuotationsBooked AS QuotationsBooked,
           (SELECT ISNULL(SUM(Value), 0) FROM @Sold) AS BookedValue,
           (SELECT COUNT(*) FROM @Sold WHERE FromQuotation = 1) AS BookingsFromQuotations,
           @InqNoBranch AS InquiriesNoBranch;

    -- [10] inquiries by type
    SELECT COALESCE(NULLIF(LTRIM(RTRIM(InquiryType)), N''), N'NotSet') AS InquiryType, COUNT(*) AS Inquiries
      FROM @Inq
     GROUP BY COALESCE(NULLIF(LTRIM(RTRIM(InquiryType)), N''), N'NotSet');

    -- Staff and locations
    DECLARE @UL TABLE (UserId INT, LocationId INT, PRIMARY KEY (UserId, LocationId));
    INSERT INTO @UL SELECT Id, LocationId FROM dbo.WN_Users WITH (NOLOCK) WHERE IsActive = 1 AND RoleId IN (2, 16) AND LocationId IS NOT NULL;
    IF OBJECT_ID(N'dbo.WN_UserLocations', N'U') IS NOT NULL
        INSERT INTO @UL SELECT DISTINCT ul.UserId, ul.LocationId FROM dbo.WN_UserLocations ul WITH (NOLOCK)
          JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ul.UserId
         WHERE u.IsActive = 1 AND u.RoleId IN (2, 16)
           AND NOT EXISTS (SELECT 1 FROM @UL x WHERE x.UserId = ul.UserId AND x.LocationId = ul.LocationId);

    -- [11] team per location
    SELECT l.Id AS LocationId, l.Name,
           (SELECT COUNT(*) FROM @UL ul JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ul.UserId WHERE ul.LocationId = l.Id AND u.RoleId = 2) AS Admins,
           (SELECT COUNT(*) FROM @UL ul JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ul.UserId WHERE ul.LocationId = l.Id AND u.RoleId = 16) AS SalesExecutives,
           (SELECT COUNT(*) FROM dbo.WN_Quotations q WITH (NOLOCK) JOIN @Spaces sp ON sp.Id = q.SpaceId
              JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = q.CreatedById AND cu.RoleId = 16
             WHERE sp.LocationId = l.Id AND ISNULL(q.IsActive, 1) = 1 AND q.CreatedDate >= @SStart AND q.CreatedDate < @SEnd) AS Quotations,
           (SELECT COUNT(*) FROM dbo.WN_Quotations q WITH (NOLOCK) JOIN @Spaces sp ON sp.Id = q.SpaceId
              JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = q.CreatedById AND cu.RoleId = 16
              JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = q.BookingId AND ISNULL(bk.IsDeleted, 0) = 0 AND bk.BookingStatusId NOT IN (3, 4, 6, 86)
             WHERE sp.LocationId = l.Id AND ISNULL(q.IsActive, 1) = 1 AND q.CreatedDate >= @SStart AND q.CreatedDate < @SEnd
               AND q.Status = 'Converted') AS Converted,
           CAST(1 AS BIT) AS SalesExecutivesOnly
      FROM @Loc l
     WHERE @LocationId IS NULL OR l.Id = @LocationId
     ORDER BY l.Name;

    -- [12] staff
    SELECT u.Id AS UserId, COALESCE(NULLIF(u.Name, N''), NULLIF(u.UserName, N''), u.Email) AS Name, u.RoleId,
           STUFF((SELECT N', ' + l.Name FROM @UL ul JOIN @Loc l ON l.Id = ul.LocationId
                   WHERE ul.UserId = u.Id ORDER BY l.Name FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS Locations,
           COUNT(q.Id) AS Quotations,
           ISNULL(SUM(CASE WHEN q.Status = 'Converted' AND bk.Id IS NOT NULL THEN 1 ELSE 0 END), 0) AS Converted,
           ISNULL(SUM(CASE WHEN q.Status = 'Converted' AND bk.Id IS NOT NULL THEN q.TotalAmount ELSE 0 END), 0) AS ConvertedValue,
           ISNULL(MAX(sb.Bookings), 0) AS SoldBookings, ISNULL(MAX(sb.Value), 0) AS SoldValue
      FROM dbo.WN_Users u WITH (NOLOCK)
      LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.CreatedById = u.Id AND q.CreatedDate >= @SStart AND q.CreatedDate < @SEnd
            AND ISNULL(q.IsActive, 1) = 1
            AND (@LocationId IS NULL OR q.SpaceId IN (SELECT Id FROM @Spaces))
      LEFT JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = q.BookingId AND ISNULL(bk.IsDeleted, 0) = 0 AND bk.BookingStatusId NOT IN (3, 4, 6, 86)
     OUTER APPLY (SELECT COUNT(*) AS Bookings, SUM(sd.Value) AS Value FROM @Sold sd WHERE sd.SellerId = u.Id) sb
     WHERE u.IsActive = 1 AND u.RoleId IN (2, 16)
       AND (@LocationId IS NULL OR EXISTS (SELECT 1 FROM @UL ul WHERE ul.UserId = u.Id AND ul.LocationId = @LocationId))
     GROUP BY u.Id, u.Name, u.UserName, u.Email, u.RoleId
     ORDER BY COUNT(q.Id) DESC, COALESCE(NULLIF(u.Name, N''), NULLIF(u.UserName, N''), u.Email);

    -- [13] all leases expiring
    SELECT COUNT(*) AS ExpiringCount, ISNULL(SUM(ISNULL(lv.NetMonthly, 0)), 0) AS ExpiringMonthly
      FROM @Live lv
     WHERE lv.StatusId IN (2, 33) AND lv.EndOn >= @Now AND lv.EndOn <= @ExpEnd;
END;