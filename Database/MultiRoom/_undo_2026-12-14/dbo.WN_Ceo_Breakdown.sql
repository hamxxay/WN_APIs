CREATE   PROCEDURE dbo.WN_Ceo_Breakdown
    @Metric        NVARCHAR(30),              -- revenue | aging | occupancy-type | occupancy-location | bookings-month | inquiries-type | staff
    @MonthStart    DATE = NULL,               -- revenue (CP_01: by billing period), bookings-month: first day of the month
    @Bucket        NVARCHAR(20) = NULL,       -- aging: not_due | 1_30 | 31_60 | 61_90 | 90_plus
    @SpaceTypeId   INT = NULL,                -- occupancy-type (0 = spaces without a type)
    @CategoryCode  NVARCHAR(30) = NULL,       -- CP_02, occupancy-category: PrivateOffice | SharedSpace (WN_SpaceCategories.Code)
    @LocationId    INT = NULL,                -- occupancy-location: the location; other metrics: narrow to one location
    @InquiryType   NVARCHAR(20) = NULL,       -- inquiries-type: Website | WhatsApp | WalkIn | Reference | NotSet
    @UserId        INT = NULL,                -- staff: the admin / sales executive
    @BizNow        DATETIME2(0) = NULL,
    @OpenStatusIds NVARCHAR(400) = NULL,
    @PaidStatusIds NVARCHAR(400) = NULL,
    @VoidStatusIds NVARCHAR(400) = NULL,
    @InquiriesByLocation BIT = NULL,          -- QA_07, inquiries-type: 1 = the inquiries of @LocationId by their branch
                                              -- (all locations = every inquiry); NULL / 0 = every location (as before)
    @From          DATE = NULL,               -- CS_01, revenue: invoices whose billing period starts (CP_01) from this day (with @To) instead of the month
    @To            DATE = NULL                -- CS_01, revenue: ... to this day (included)
AS
BEGIN
    -- CEO dashboard drill-down level 2 (read-only). Same rules as dbo.WN_Ceo_Dashboard, so the rows of a breakdown add
    -- up to the dashboard figure it was opened from. Rows by location get an extra row Key ’none’ ("No location") for
    -- the part not tied to a location (e.g. invoices without a booking), only when there is any.
    -- CP_01: revenue by billing period (PeriodOn = BillingPeriodStart, else the date after Period in Notes, else
    -- IssuedOn); aging leaves out invoices billed in advance (open, PeriodOn after today, not due yet), as the dashboard.
    -- Result sets: [0] Subject (the name of the clicked item: location, space type, user) and InqByLocation (QA_07,
    -- 1: inquiries-type follows @LocationId by branch), [1] rows (Key, Label, Value, Value2, Count) in display order.
    SET NOCOUNT ON;
    SET @Metric = LOWER(LTRIM(RTRIM(ISNULL(@Metric, N''))));
    IF @LocationId <= 0 SET @LocationId = NULL;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, SYSDATETIME());
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @ThisMonth DATE = DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1);
    DECLARE @MonthEnd DATE = CASE WHEN @MonthStart IS NULL THEN NULL ELSE DATEADD(MONTH, 1, @MonthStart) END;
    -- CS_01, revenue: a custom range (@From - @To, both days included) instead of the month.
    IF @Metric = N'revenue' AND @From IS NOT NULL AND @To IS NOT NULL AND @From <= @To
    BEGIN
        SET @MonthStart = @From;
        SET @MonthEnd = DATEADD(DAY, 1, @To);
    END;
    DECLARE @Subject NVARCHAR(400) = NULL;
    DECLARE @InqByLoc BIT = CASE WHEN @InquiriesByLocation = 1 AND COL_LENGTH(N'dbo.WN_Contacts', N'LocationId') IS NOT NULL THEN 1 ELSE 0 END;
    DECLARE @Rows TABLE (SortOrder INT IDENTITY(1, 1), [Key] NVARCHAR(50), Label NVARCHAR(400), Value DECIMAL(18, 2),
                         Value2 DECIMAL(18, 2) NULL, [Count] INT NULL);
    DECLARE @Loc TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200));
    INSERT INTO @Loc
    SELECT l.Id, ISNULL(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CONCAT(N'Location ', l.Id))
      FROM dbo.WN_Locations l WITH (NOLOCK)
     WHERE l.IsActive = 1 OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.LocationId = l.Id AND s.Status = 1);
    -- Spaces in scope; occupied = a confirmed booking (not deleted, CP_02: status 2, 33; pending no longer counts) running
    -- right now. CP_02: CategoryCode / IsRoom (PrivateOffice or SharedSpace) as dbo.WN_Ceo_Dashboard.
    DECLARE @Spaces TABLE (Id INT PRIMARY KEY, LocationId INT NULL, SpaceTypeId INT NULL, IsOccupied INT NOT NULL,
                           CategoryCode NVARCHAR(30) NULL, IsRoom BIT NOT NULL);                                  -- CP_02
    INSERT INTO @Spaces (Id, LocationId, SpaceTypeId, IsOccupied, CategoryCode, IsRoom)                           -- CP_02
    SELECT s.Id, s.LocationId, s.SpaceTypeId,
           CASE WHEN @Metric IN (N'occupancy-type', N'occupancy-location', N'occupancy-category') AND EXISTS (   -- CP_02
                     SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                      WHERE b.SpaceId = s.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)   -- CP_02
                        AND b.StartOn <= @Now AND b.EndOn >= @Now) THEN 1 ELSE 0 END,
           cat.Code, CASE WHEN cat.Code IN (N'PrivateOffice', N'SharedSpace') THEN 1 ELSE 0 END                  -- CP_02
      FROM dbo.WN_Spaces s WITH (NOLOCK)
     OUTER APPLY (SELECT TOP 1 CAST(sc.Code AS NVARCHAR(30)) AS Code, CAST(COALESCE(NULLIF(sc.Label, N''), sc.Code) AS NVARCHAR(200)) AS Label
                    FROM dbo.WN_SpaceTypes st WITH (NOLOCK)
                    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                   WHERE st.Id = s.SpaceTypeId) cat                                                        -- CP_02
     WHERE s.Status = 1 AND (@LocationId IS NULL OR s.LocationId = @LocationId);
    -- ---------------------------------------------------------------- money: revenue (month) / aging (bucket)
    IF @Metric IN (N'revenue', N'aging')
    BEGIN
        DECLARE @Open TABLE (Id INT PRIMARY KEY);
        DECLARE @Paid TABLE (Id INT PRIMARY KEY);
        DECLARE @Void TABLE (Id INT PRIMARY KEY);
        INSERT INTO @Open (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@OpenStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
        INSERT INTO @Paid (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@PaidStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
        INSERT INTO @Void (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@VoidStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
        DECLARE @Inv TABLE (Id INT PRIMARY KEY, LocationId INT NULL, IssuedOn DATE NULL, GrandTotal DECIMAL(18,4) NOT NULL,
                            Balance DECIMAL(18,4) NOT NULL, IsOpen BIT NOT NULL, IsPaid BIT NOT NULL, AgeBucket INT NOT NULL,
                            PeriodOn DATE NULL, IsAdvance BIT NOT NULL,   -- CP_01: billing period start; billed in advance
                            Deposit DECIMAL(18,4) NOT NULL, Collected DECIMAL(18,4) NOT NULL);   -- CP_02: security deposit; paid so far without it
        INSERT INTO @Inv
        SELECT i.Id, sp.LocationId, i.IssuedOn, ISNULL(i.GrandTotal, 0),
               ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0),   -- WHT is withheld by the customer, not owed
               CASE WHEN o.Id IS NULL THEN 0 ELSE 1 END, CASE WHEN p.Id IS NULL THEN 0 ELSE 1 END,
               CASE WHEN i.DueOn IS NULL OR i.DueOn >= @Today THEN 0
                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 30 THEN 1
                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 60 THEN 2
                    WHEN DATEDIFF(DAY, i.DueOn, @Today) <= 90 THEN 3
                    ELSE 4 END,
               pd.PeriodOn, CASE WHEN o.Id IS NOT NULL AND pd.PeriodOn > @Today AND (i.DueOn IS NULL OR i.DueOn >= @Today) AND ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) > 0 THEN 1 ELSE 0 END,   -- CP_02
               cp.Deposit, cc.Collected   -- CP_02
          FROM dbo.WN_Invoices i WITH (NOLOCK)
          LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
          LEFT JOIN @Spaces sp ON sp.Id = b.SpaceId
          LEFT JOIN @Open o ON o.Id = i.StatusId
          LEFT JOIN @Paid p ON p.Id = i.StatusId
         CROSS APPLY (SELECT COALESCE(CAST(i.BillingPeriodStart AS DATE), TRY_CONVERT(DATE, SUBSTRING(i.Notes, NULLIF(PATINDEX(N'%Period [0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]%', i.Notes), 0) + 7, 10), 23), i.IssuedOn) AS PeriodOn) pd   -- CP_01
         CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(i.SecurityDepositAmount, 0) <= 0 OR ISNULL(i.GrandTotal, 0) <= 0 THEN 0 WHEN i.SecurityDepositAmount > i.GrandTotal THEN i.GrandTotal ELSE i.SecurityDepositAmount END AS DECIMAL(18,4)) AS Deposit,   -- CP_02: refundable security deposit (inside GrandTotal)
                             CAST(CASE WHEN p.Id IS NOT NULL THEN ISNULL(i.GrandTotal, 0) WHEN o.Id IS NOT NULL AND ISNULL(i.PaidTotal, 0) > 0 THEN CASE WHEN ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) <= 0 THEN ISNULL(i.GrandTotal, 0) ELSE ISNULL(i.PaidTotal, 0) END ELSE 0 END AS DECIMAL(18,4)) AS Settled) cp   -- CP_02: paid so far (Paid = in full; WHT left only = settled)
         CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(i.GrandTotal, 0) > 0 THEN cp.Settled * (ISNULL(i.GrandTotal, 0) - cp.Deposit) / i.GrandTotal ELSE 0 END AS DECIMAL(18,4)) AS Collected) cc   -- CP_02: collected without the deposit's share
         WHERE i.StatusId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @Void v WHERE v.Id = i.StatusId) AND ISNULL(i.StatusId, 0) <> 40
           AND (@LocationId IS NULL OR sp.Id IS NOT NULL);
        IF @Metric = N'revenue'
        BEGIN
            -- invoiced in the month / of which paid, per location
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CAST(l.Id AS NVARCHAR(50)), l.Name, ISNULL(SUM(i.GrandTotal - i.Deposit), 0),   -- CP_02: without deposits
                   ISNULL(SUM(i.Collected), 0), COUNT(i.Id)   -- CP_02: paid so far
              FROM @Loc l
              LEFT JOIN @Inv i ON i.LocationId = l.Id AND i.PeriodOn >= @MonthStart AND i.PeriodOn < @MonthEnd   -- CP_01
             WHERE @LocationId IS NULL OR l.Id = @LocationId
             GROUP BY l.Id, l.Name
             ORDER BY l.Name;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT N'none', N'No location', ISNULL(SUM(i.GrandTotal - i.Deposit), 0),   -- CP_02
                   ISNULL(SUM(i.Collected), 0), COUNT(*)   -- CP_02
              FROM @Inv i
             WHERE (i.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = i.LocationId))
               AND i.PeriodOn >= @MonthStart AND i.PeriodOn < @MonthEnd   -- CP_01
            HAVING COUNT(*) > 0;
        END
        ELSE
        BEGIN
            DECLARE @BucketNo INT = CASE @Bucket WHEN N'not_due' THEN 0 WHEN N'1_30' THEN 1 WHEN N'31_60' THEN 2
                                                 WHEN N'61_90' THEN 3 WHEN N'90_plus' THEN 4 ELSE -1 END;
            -- open balance in the bucket, per location
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CAST(l.Id AS NVARCHAR(50)), l.Name, ISNULL(SUM(i.Balance), 0), NULL, COUNT(i.Id)
              FROM @Loc l
              LEFT JOIN @Inv i ON i.LocationId = l.Id AND i.IsOpen = 1 AND i.IsAdvance = 0 AND i.AgeBucket = @BucketNo   -- CP_01
                   AND i.Balance > 0   -- CP_02: something left to pay
             WHERE @LocationId IS NULL OR l.Id = @LocationId
             GROUP BY l.Id, l.Name
             ORDER BY l.Name;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT N'none', N'No location', ISNULL(SUM(i.Balance), 0), NULL, COUNT(*)
              FROM @Inv i
             WHERE (i.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = i.LocationId))
               AND i.IsOpen = 1 AND i.IsAdvance = 0 AND i.AgeBucket = @BucketNo   -- CP_01
               AND i.Balance > 0   -- CP_02
            HAVING COUNT(*) > 0;
        END
    END
    -- ---------------------------------------------------------------- occupancy (right now)
    IF @Metric IN (N'occupancy-type', N'occupancy-location', N'occupancy-category')                               -- CP_02
    BEGIN
        IF @Metric = N'occupancy-type'
        BEGIN
            SELECT @Subject = COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''))
              FROM dbo.WN_SpaceTypes st WITH (NOLOCK) WHERE st.Id = @SpaceTypeId;
            SET @Subject = ISNULL(@Subject, N'Other');
            -- occupied / total spaces of the type, per location
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CAST(l.Id AS NVARCHAR(50)), l.Name, SUM(sp.IsOccupied), COUNT(*), NULL
              FROM @Spaces sp
              JOIN @Loc l ON l.Id = sp.LocationId
             WHERE ISNULL(sp.SpaceTypeId, 0) = ISNULL(@SpaceTypeId, 0)
             GROUP BY l.Id, l.Name
             ORDER BY l.Name;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT N'none', N'No location', SUM(sp.IsOccupied), COUNT(*), NULL
              FROM @Spaces sp
             WHERE ISNULL(sp.SpaceTypeId, 0) = ISNULL(@SpaceTypeId, 0)
               AND (sp.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = sp.LocationId))
            HAVING COUNT(*) > 0;
        END
        ELSE IF @Metric = N'occupancy-category'
        BEGIN
            -- CP_02: occupied / total rooms of the category (PrivateOffice | SharedSpace), per location
            SELECT @Subject = CAST(COALESCE(NULLIF(sc.Label, N''), sc.Code) AS NVARCHAR(400))
              FROM dbo.WN_SpaceCategories sc WITH (NOLOCK) WHERE sc.Code = @CategoryCode;
            SET @Subject = ISNULL(@Subject, @CategoryCode);
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CAST(l.Id AS NVARCHAR(50)), l.Name, SUM(sp.IsOccupied), COUNT(*), NULL
              FROM @Spaces sp
              JOIN @Loc l ON l.Id = sp.LocationId
             WHERE sp.IsRoom = 1 AND sp.CategoryCode = @CategoryCode
             GROUP BY l.Id, l.Name
             ORDER BY l.Name;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT N'none', N'No location', SUM(sp.IsOccupied), COUNT(*), NULL
              FROM @Spaces sp
             WHERE sp.IsRoom = 1 AND sp.CategoryCode = @CategoryCode
               AND (sp.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = sp.LocationId))
            HAVING COUNT(*) > 0;
        END
        ELSE
        BEGIN
            SELECT @Subject = Name FROM @Loc WHERE Id = @LocationId;
            -- CP_02: occupied / total rooms at the location, per room category (Key = the category code; Private Office,
            -- then Shared Space, always both), as the dashboard's [6] / [7] (was per space type, every space)
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT c.Code, c.Label, ISNULL(SUM(sp.IsOccupied), 0), COUNT(sp.Id), NULL
              FROM (SELECT CAST(sc.Id AS INT) AS Id, CAST(sc.Code AS NVARCHAR(30)) AS Code,
                   CAST(COALESCE(NULLIF(sc.Label, N''), sc.Code) AS NVARCHAR(200)) AS Label
              FROM dbo.WN_SpaceCategories sc WITH (NOLOCK)
             WHERE sc.Code IN (N'PrivateOffice', N'SharedSpace')) c
              LEFT JOIN @Spaces sp ON sp.CategoryCode = c.Code AND sp.IsRoom = 1
             WHERE @LocationId IS NOT NULL
             GROUP BY c.Id, c.Code, c.Label
             ORDER BY CASE c.Code WHEN N'PrivateOffice' THEN 0 ELSE 1 END, c.Id;
        END
    END
    -- ---------------------------------------------------------------- new bookings created in the month, per location
    IF @Metric = N'bookings-month'
    BEGIN
        DECLARE @New TABLE (Id INT PRIMARY KEY, LocationId INT NULL);
        INSERT INTO @New
        SELECT b.Id, sp.LocationId
          FROM dbo.WN_Bookings b WITH (NOLOCK)
          JOIN @Spaces sp ON sp.Id = b.SpaceId
         WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId NOT IN (3, 4, 6, 86)
           AND b.CreatedOn >= @MonthStart AND b.CreatedOn < @MonthEnd;
        INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
        SELECT CAST(l.Id AS NVARCHAR(50)), l.Name, COUNT(n.Id), NULL, NULL
          FROM @Loc l
          LEFT JOIN @New n ON n.LocationId = l.Id
         WHERE @LocationId IS NULL OR l.Id = @LocationId
         GROUP BY l.Id, l.Name
         ORDER BY l.Name;
        INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
        SELECT N'none', N'No location', COUNT(*), NULL, NULL
          FROM @New n
         WHERE n.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = n.LocationId)
        HAVING COUNT(*) > 0;
    END
    -- ---------------------------------------------------------------- months (last 6, oldest first)
    IF @Metric IN (N'inquiries-type', N'staff')
    BEGIN
        DECLARE @Months TABLE (MStart DATE PRIMARY KEY);
        INSERT INTO @Months SELECT DATEADD(MONTH, -n, @ThisMonth) FROM (VALUES (0),(1),(2),(3),(4),(5)) v(n);
        DECLARE @From6 DATE = DATEADD(MONTH, -5, @ThisMonth);
        IF @Metric = N'inquiries-type'
        BEGIN
            -- tour inquiries of the type created each month (QA_07: of @LocationId by branch when @InqByLoc = 1)
            SET @Subject = @InquiryType;
            DECLARE @Inq TABLE (Id INT, Name NVARCHAR(MAX), PhoneNumber NVARCHAR(MAX), InquiryType NVARCHAR(20), ReferenceName NVARCHAR(MAX),
                                StatusId INT, CreatedOn DATETIME2, FeedbackOutcome NVARCHAR(MAX), FeedbackReason NVARCHAR(MAX));
            DECLARE @InqFrom DATETIME2 = DATEADD(HOUR, -5, CAST(@From6 AS DATETIME2));   -- CP_02 (F7): from Pakistan midnight (UTC)
            DECLARE @InqLocationId INT = CASE WHEN @InqByLoc = 1 THEN @LocationId ELSE NULL END;
            INSERT INTO @Inq EXEC dbo.WN_Ceo_InquiryRows @From = @InqFrom, @To = NULL, @LocationId = @InqLocationId;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CONVERT(CHAR(7), m.MStart, 126), CONVERT(CHAR(7), m.MStart, 126),
                   (SELECT COUNT(*) FROM @Inq q
                     WHERE q.CreatedOn >= DATEADD(HOUR, -5, CAST(m.MStart AS DATETIME2))                     -- CP_02 (F7)
                       AND q.CreatedOn < DATEADD(HOUR, -5, CAST(DATEADD(MONTH, 1, m.MStart) AS DATETIME2))   -- CP_02 (F7)
                       AND COALESCE(NULLIF(LTRIM(RTRIM(q.InquiryType)), N''), N'NotSet') = @InquiryType), NULL, NULL
              FROM @Months m
             ORDER BY m.MStart;
        END
        ELSE
        BEGIN
            -- quotations the user created each month / of which converted (as the staff overview; with a location
            -- filter only quotations on that location’s spaces)
            SELECT @Subject = COALESCE(NULLIF(u.Name, N''), NULLIF(u.UserName, N''), u.Email)
              FROM dbo.WN_Users u WITH (NOLOCK) WHERE u.Id = @UserId;
            INSERT INTO @Rows ([Key], Label, Value, Value2, [Count])
            SELECT CONVERT(CHAR(7), m.MStart, 126), CONVERT(CHAR(7), m.MStart, 126), COUNT(q.Id),
                   ISNULL(SUM(CASE WHEN q.Status = 'Converted' AND bk.Id IS NOT NULL THEN 1 ELSE 0 END), 0), NULL   -- CP_02 (F1)
              FROM @Months m
              LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK)
                ON q.CreatedById = @UserId AND ISNULL(q.IsActive, 1) = 1
               AND q.CreatedDate >= DATEADD(HOUR, -5, CAST(m.MStart AS DATETIME2))                     -- CP_02 (F7)
               AND q.CreatedDate < DATEADD(HOUR, -5, CAST(DATEADD(MONTH, 1, m.MStart) AS DATETIME2))   -- CP_02 (F7)
               AND (@LocationId IS NULL OR q.SpaceId IN (SELECT Id FROM @Spaces))
              LEFT JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = q.BookingId AND ISNULL(bk.IsDeleted, 0) = 0 AND bk.BookingStatusId NOT IN (3, 4, 6, 86)   -- CP_02 (F1)
             GROUP BY m.MStart
             ORDER BY m.MStart;
        END
    END
    SELECT @Subject AS Subject, @InqByLoc AS InqByLocation;
    SELECT [Key], Label, Value, Value2, [Count] FROM @Rows ORDER BY SortOrder;
END;
