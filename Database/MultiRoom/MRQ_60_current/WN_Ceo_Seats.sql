CREATE   PROCEDURE dbo.WN_Ceo_Seats
    @LocationId INT = NULL,           -- NULL = all locations (the CEO dashboard location picker)
    @PMonths    INT = 1,              -- 1 = this month, 3 = this quarter, 12 = this year (to date)
    @BizNow     DATETIME2(0) = NULL,  -- business (Pakistan) wall-clock time from the app clock
    @From       DATE = NULL,          -- first day of a custom range (with @To; replaces @PMonths), as CS_01
    @To         DATE = NULL           -- last day of a custom range (included)
AS
BEGIN
    -- SEAT_01 CEO dashboard Seats section (read-only). Counts SEATS where the dashboard occupancy counts rooms.
    --   rooms = active spaces (WN_Spaces.Status = 1, as the CEO dashboard) sold monthly: space category PrivateOffice or
    --   SharedSpace (not MeetingRoom); seats of a room = WN_Spaces.Capacity (a room without a capacity counts as 1 seat).
    --   list price per seat = as dbo.WN_Ceo_RoomReport with RM_01: the space own price (WN_Spaces.Price, when the space is
    --   priced monthly and above 0), else its active Monthly WN_SpacePricing.SeatPrice today (latest EffectiveFrom); NULL
    --   when it has neither.
    --   confirmed bookings = BookingStatusId 2, 33, not deleted. Booking seats = booking Capacity when > 0, else the room
    --   seats (CP_02: else its quotation's seats; at most the room seats). Shift = WN_Bookings.ShiftType normalised as dbo.WN_Ceo_RoomReport: morning... / shift_morning... / 2 =
    --   Morning, evening... / night... / shift_evening... / 3 = Evening, anything else = 24/7.
    --   sold monthly = WN_Bookings.MonthlyRent (when NULL / 0 the one of dbo.WN_vw_BookingSummary) x (1 - discount / 100).
    --   The API applies the seat rule to the shift seats of result [0] (seats sold = 24/7 seats + the larger of Morning
    --   and Evening seats, at most the room seats); the period and the 12 months below use the same rule here.
    --   now = a confirmed booking covers @BizNow (StartOn <= now <= EndOn), as the room report.
    --   period (calendar to date, or the custom range up to today): per room and day, the seat rule over the bookings
    --   covering part of the day; FilledSeatDays = their sum, OccupiedDays = days with a booking (room report rule).
    --   12 months = at each month end (this month: now), seats sold and rooms with a booking, of the rooms in scope
--   that existed then (WN_Spaces.CreatedOn, CP_02).
    -- Result sets: [0] rooms with their shift seats and rent now and their period figures, [1] the last 12 months.
    SET NOCOUNT ON;
    IF @PMonths IS NULL OR @PMonths NOT IN (1, 3, 12) SET @PMonths = 1;
    IF @LocationId <= 0 SET @LocationId = NULL;
    DECLARE @Custom BIT = CASE WHEN @From IS NOT NULL AND @To IS NOT NULL AND @From <= @To THEN 1 ELSE 0 END;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @MonthStart DATE = DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1);
    DECLARE @PStart DATE = CASE @PMonths
        WHEN 12 THEN DATEFROMPARTS(YEAR(@Today), 1, 1)
        WHEN 3  THEN DATEFROMPARTS(YEAR(@Today), ((MONTH(@Today) - 1) / 3) * 3 + 1, 1)
        ELSE @MonthStart END;
    IF @Custom = 1 SET @PStart = @From;
    DECLARE @PFrom DATETIME2(0) = CAST(@PStart AS DATETIME2(0));
    -- days of the period: period start .. today (custom: .. @To when it is before today), at most 366
    DECLARE @PeriodDays INT = DATEDIFF(DAY, @PStart, CASE WHEN @Custom = 1 AND @To < @Today THEN @To ELSE @Today END) + 1;
    IF @PeriodDays < 0 SET @PeriodDays = 0;
    IF @PeriodDays > 366 SET @PeriodDays = 366;
    DECLARE @SeriesStart DATE = DATEADD(MONTH, -11, @MonthStart);
    DECLARE @Earliest DATETIME2(0) = CAST(CASE WHEN @PStart < @SeriesStart THEN @PStart ELSE @SeriesStart END AS DATETIME2(0));
    DECLARE @DayAfter DATETIME2(0) = CAST(DATEADD(DAY, 1, @Today) AS DATETIME2(0));
    -- Rooms in scope with their seats and list price per seat.
    DECLARE @Rooms TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200) NULL, Code NVARCHAR(100) NULL, LocationId INT NULL,
                          Location NVARCHAR(200) NULL, SpaceTypeId INT NULL, SpaceType NVARCHAR(200) NULL,
                          CategoryCode NVARCHAR(30) NOT NULL, Capacity INT NOT NULL, Seats INT NOT NULL, ListSeatPrice DECIMAL(18,2) NULL,
                          CreatedOn DATETIME2(0) NULL);   -- CP_02
    INSERT INTO @Rooms (Id, Name, Code, LocationId, Location, SpaceTypeId, SpaceType, CategoryCode, Capacity, Seats, ListSeatPrice, CreatedOn)   -- CP_02
    SELECT s.Id, CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(200)), CAST(s.Code AS NVARCHAR(100)), s.LocationId,
           COALESCE(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CASE WHEN s.LocationId IS NOT NULL THEN CONCAT(N'Location ', s.LocationId) END),
           s.SpaceTypeId,
           CAST(COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''), sc.Label) AS NVARCHAR(200)),
           sc.Code, ISNULL(s.Capacity, 0), CASE WHEN ISNULL(s.Capacity, 0) > 0 THEN s.Capacity ELSE 1 END,
           COALESCE(sp.SeatPrice, lp.SeatPrice), CAST(s.CreatedOn AS DATETIME2(0))   -- CP_02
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
       AND (@LocationId IS NULL OR s.LocationId = @LocationId);
    -- Confirmed bookings on those rooms that started by today and run on or after the earliest day needed.
    DECLARE @Conf TABLE (Id INT PRIMARY KEY, SpaceId INT NOT NULL, StartOn DATETIME2(0) NOT NULL, EndOn DATETIME2(0) NOT NULL,
                         Shift NVARCHAR(10) NOT NULL, Seats INT NOT NULL, SoldMonthly DECIMAL(18,2) NULL,
                         Expected DECIMAL(18,2) NULL);   -- CP_02: rent at list (shift: less the location cap)
    INSERT INTO @Conf (Id, SpaceId, StartOn, EndOn, Shift, Seats, SoldMonthly, Expected)   -- CP_02
    SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, sh.Shift,
           CASE WHEN bs.Seats > r.Seats THEN r.Seats ELSE bs.Seats END,   -- CP_02: booking, else quotation, else room seats; at most the room's
           CAST(ROUND(mr.MonthlyRent * (1 - ISNULL(b.DiscountPercentage, 0) / 100.0) - fx.FixedMonthly, 2) AS DECIMAL(18,2)),   -- CP_02: as the room report (RM_02)
           CAST(r.ListSeatPrice * CASE WHEN bs.Seats > r.Seats THEN r.Seats ELSE bs.Seats END
                * CASE WHEN sh.Shift = N'24/7' THEN 1.0 ELSE 1.0 - ISNULL(cap.DiscountCap, 0) / 100.0 END AS DECIMAL(18,2))   -- CP_02: expected at list
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Rooms r ON r.Id = b.SpaceId
     CROSS APPLY (SELECT LOWER(LTRIM(RTRIM(ISNULL(b.ShiftType, N'')))) AS S) s0
     CROSS APPLY (SELECT CASE WHEN s0.S LIKE N'morning%' OR s0.S LIKE N'shift[_]morning%' OR s0.S = N'2' THEN N'Morning'
                              WHEN s0.S LIKE N'evening%' OR s0.S LIKE N'night%' OR s0.S LIKE N'shift[_]evening%'
                                OR s0.S LIKE N'shift[_]night%' OR s0.S = N'3' THEN N'Evening'
                              ELSE N'24/7' END AS Shift) sh
     OUTER APPLY (SELECT TOP 1 v.MonthlyRent
                    FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
                   WHERE ISNULL(b.MonthlyRent, 0) = 0 AND v.BookingId = b.Id) vr
     CROSS APPLY (SELECT CAST(COALESCE(NULLIF(b.MonthlyRent, 0), vr.MonthlyRent) AS DECIMAL(18,2)) AS MonthlyRent) mr
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(b.DiscountPercentage, 0) = 0                  -- CP_02: as dbo.WN_Ceo_RoomReport (RM_02)
                                    AND LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, N'')))) IN (N'amount', N'fixed')
                                    AND ISNULL(mr.MonthlyRent, 0) > 0
                               THEN CASE WHEN COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) > mr.MonthlyRent THEN mr.MonthlyRent
                                         ELSE COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) END
                               ELSE 0 END AS DECIMAL(18,2)) AS FixedMonthly) fx   -- fixed PKR discount a month
     OUTER APPLY (SELECT TOP 1 q.Capacity                                                  -- CP_02: seats of the booking's quotation
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                   WHERE q.BookingId = b.Id AND q.Capacity > 0
                   ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, CASE WHEN ISNULL(q.IsActive, 1) = 1 THEN 0 ELSE 1 END,
                            q.Version DESC, q.Id DESC) qc
     CROSS APPLY (SELECT CASE WHEN b.Capacity > 0 THEN b.Capacity WHEN qc.Capacity > 0 THEN qc.Capacity
                              ELSE r.Seats END AS Seats) bs                                  -- CP_02: booking, else quotation, else room seats
     OUTER APPLY (SELECT TOP 1 o.DiscountCap                                                -- CP_02: shift cap, as dbo.WN_Ceo_RoomReport
                    FROM dbo.WN_OfferingType o WITH (NOLOCK)
                   WHERE o.LocationId = r.LocationId
                     AND (   (sh.Shift = N'24/7' AND (LOWER(LTRIM(o.Description)) LIKE N'24/7%' OR LOWER(LTRIM(o.Description)) LIKE N'24[_]7%'))
                          OR (sh.Shift = N'Morning' AND LOWER(LTRIM(o.Description)) LIKE N'morning%')
                          OR (sh.Shift = N'Evening' AND (LOWER(LTRIM(o.Description)) LIKE N'evening%' OR LOWER(LTRIM(o.Description)) LIKE N'night%')))
                   ORDER BY CASE WHEN o.Status = 1 THEN 0 ELSE 1 END, o.Id) cap
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)
       AND b.StartOn IS NOT NULL AND b.EndOn IS NOT NULL AND b.StartOn < @DayAfter AND b.EndOn > @Earliest;
    -- Days of the period so far.
    DECLARE @Days TABLE (DayStart DATETIME2(0) PRIMARY KEY, DayEnd DATETIME2(0) NOT NULL);
    INSERT INTO @Days (DayStart, DayEnd)
    SELECT DATEADD(DAY, n.i, @PFrom), DATEADD(DAY, n.i + 1, @PFrom)
      FROM (SELECT a.d + b.d * 10 + c.d * 100 AS i
              FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) a(d)
             CROSS JOIN (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) b(d)
             CROSS JOIN (VALUES (0),(1),(2),(3)) c(d)) n
     WHERE n.i < @PeriodDays;
    -- The last 12 months: month start and the moment counted (month end; this month: now).
    DECLARE @Months TABLE (MStart DATE PRIMARY KEY, At DATETIME2(0) NOT NULL);
    INSERT INTO @Months (MStart, At)
    SELECT DATEADD(MONTH, -v.n, @MonthStart),
           CASE WHEN v.n = 0 THEN @Now ELSE DATEADD(SECOND, -1, CAST(DATEADD(MONTH, 1 - v.n, @MonthStart) AS DATETIME2(0))) END
      FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11)) v(n);
    -- Shift seats per room and day of the period (only the days with a booking).
    DECLARE @RoomDays TABLE (SpaceId INT NOT NULL, DayStart DATETIME2(0) NOT NULL, S24 INT NOT NULL, SM INT NOT NULL, SE INT NOT NULL,
                             PRIMARY KEY (SpaceId, DayStart));
    INSERT INTO @RoomDays (SpaceId, DayStart, S24, SM, SE)
    SELECT c.SpaceId, d.DayStart,
           SUM(CASE WHEN c.Shift = N'24/7' THEN c.Seats ELSE 0 END),
           SUM(CASE WHEN c.Shift = N'Morning' THEN c.Seats ELSE 0 END),
           SUM(CASE WHEN c.Shift = N'Evening' THEN c.Seats ELSE 0 END)
      FROM @Conf c
      JOIN @Days d ON c.StartOn < d.DayEnd AND c.EndOn > d.DayStart
     GROUP BY c.SpaceId, d.DayStart;
    -- Shift seats per room at each month end (only the rooms with a booking then).
    DECLARE @RoomMonths TABLE (SpaceId INT NOT NULL, MStart DATE NOT NULL, S24 INT NOT NULL, SM INT NOT NULL, SE INT NOT NULL,
                               PRIMARY KEY (SpaceId, MStart));
    INSERT INTO @RoomMonths (SpaceId, MStart, S24, SM, SE)
    SELECT c.SpaceId, m.MStart,
           SUM(CASE WHEN c.Shift = N'24/7' THEN c.Seats ELSE 0 END),
           SUM(CASE WHEN c.Shift = N'Morning' THEN c.Seats ELSE 0 END),
           SUM(CASE WHEN c.Shift = N'Evening' THEN c.Seats ELSE 0 END)
      FROM @Conf c
      JOIN @Months m ON c.StartOn <= m.At AND c.EndOn >= m.At
     GROUP BY c.SpaceId, m.MStart;
    -- [0] rooms: shift seats, bookings (all and by shift) and sold monthly rent now; seat-days sold and days with a booking in the period
    SELECT r.Id AS SpaceId, r.Name, r.Code, r.LocationId, r.Location, r.SpaceTypeId, r.SpaceType, r.CategoryCode,
           r.Capacity, r.Seats, r.ListSeatPrice,
           ISNULL(n.Bookings, 0) AS BookingsNow, ISNULL(n.S24, 0) AS Seats247Now, ISNULL(n.SM, 0) AS SeatsMorningNow,
           ISNULL(n.SE, 0) AS SeatsEveningNow, ISNULL(n.B24, 0) AS Bookings247Now, ISNULL(n.BM, 0) AS BookingsMorningNow,
           ISNULL(n.BE, 0) AS BookingsEveningNow, ISNULL(n.Sold, 0) AS SoldMonthlyNow,
           ISNULL(p.FilledSeatDays, 0) AS FilledSeatDays, ISNULL(p.OccupiedDays, 0) AS OccupiedDays, @PeriodDays AS PeriodDays,
           n.Expected AS ExpectedMonthlyNow   -- CP_02: rent at list of the bookings now (shift: less the cap)
      FROM @Rooms r
     OUTER APPLY (SELECT COUNT(*) AS Bookings,
                         SUM(CASE WHEN c.Shift = N'24/7' THEN c.Seats ELSE 0 END) AS S24,
                         SUM(CASE WHEN c.Shift = N'Morning' THEN c.Seats ELSE 0 END) AS SM,
                         SUM(CASE WHEN c.Shift = N'Evening' THEN c.Seats ELSE 0 END) AS SE,
                         SUM(CASE WHEN c.Shift = N'24/7' THEN 1 ELSE 0 END) AS B24,
                         SUM(CASE WHEN c.Shift = N'Morning' THEN 1 ELSE 0 END) AS BM,
                         SUM(CASE WHEN c.Shift = N'Evening' THEN 1 ELSE 0 END) AS BE,
                         SUM(c.SoldMonthly) AS Sold, SUM(c.Expected) AS Expected   -- CP_02
                    FROM @Conf c
                   WHERE c.SpaceId = r.Id AND c.StartOn <= @Now AND c.EndOn >= @Now) n
     OUTER APPLY (SELECT SUM(f.Filled) AS FilledSeatDays, COUNT(*) AS OccupiedDays
                    FROM @RoomDays rd
                   CROSS APPLY (SELECT rd.S24 + CASE WHEN rd.SM > rd.SE THEN rd.SM ELSE rd.SE END AS Want) w
                   CROSS APPLY (SELECT CASE WHEN w.Want > r.Seats THEN r.Seats ELSE w.Want END AS Filled) f
                   WHERE rd.SpaceId = r.Id) p
     ORDER BY r.Location, CASE WHEN TRY_CAST(r.Code AS INT) IS NULL THEN 1 ELSE 0 END, TRY_CAST(r.Code AS INT), r.Code, r.Name, r.Id;
    -- [1] the last 12 months, oldest first: rooms and seats in scope, rooms with a booking and seats sold at month end
    SELECT CONVERT(CHAR(7), m.MStart, 126) AS [Month], t.Rooms, t.Seats,
           COUNT(rm.SpaceId) AS RoomsOccupied, ISNULL(SUM(f.Filled), 0) AS SeatsSold
      FROM @Months m
     CROSS APPLY (SELECT COUNT(*) AS Rooms, ISNULL(SUM(x.Seats), 0) AS Seats FROM @Rooms x
                   WHERE x.CreatedOn IS NULL OR x.CreatedOn <= m.At) t   -- CP_02: the rooms that existed then
      LEFT JOIN @RoomMonths rm ON rm.MStart = m.MStart
      LEFT JOIN @Rooms r ON r.Id = rm.SpaceId
     OUTER APPLY (SELECT rm.S24 + CASE WHEN rm.SM > rm.SE THEN rm.SM ELSE rm.SE END AS Want) w
     OUTER APPLY (SELECT CASE WHEN w.Want > r.Seats THEN r.Seats ELSE w.Want END AS Filled) f
     GROUP BY m.MStart, t.Rooms, t.Seats
     ORDER BY m.MStart;
END;
