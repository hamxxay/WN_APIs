CREATE   PROCEDURE dbo.WN_Dash_OverviewSpaces
    @LocationIds NVARCHAR(MAX) = NULL,    -- comma-separated location ids; NULL = every location (as api/dashboard/overview)
    @BizNow      DATETIME2(0) = NULL,     -- business (Pakistan) wall-clock time from the app clock
    @List        NVARCHAR(20) = N'type',  -- type: every active space of @SpaceType, in use now or not | occupied: the spaces in use in @MonthStart
    @SpaceType   NVARCHAR(MAX) = NULL,    -- with type: the space type as the chart names it (WN_SpaceTypes.Description, else Other)
    @MonthStart  DATE = NULL,             -- with occupied: the month (first day); this month = now, an earlier month = its last second
    @Top         INT = 500
AS
BEGIN
    -- DASH_02. Main admin dashboard (/admin/dashboard) chart drill-down, read-only: the spaces behind one bar of
    -- Occupancy by space type (@List = type) or one point of the Occupancy line (@List = occupied).
    -- Which spaces count is exactly api/dashboard/overview (DbRepository.GetDashboardOverviewDbAsync):
    --   active spaces (WN_Spaces.Status = 1) of the locations; in use = a live booking on it (not deleted, status 1, 2,
    --   5, 33) with StartOn <= the moment <= EndOn, both to the second as the overview stores them; the moment is now
    --   (space types, and this month on the line) or the last second of an earlier month.
    -- The booking shown for a space in use: a confirmed one before a pending one, then the earliest start (as the
    -- Occupancy card list, api/dashboard/occupied-spaces); BookingCount = live bookings on it at that moment.
    -- Result sets: [0] Total (spaces listed), Occupied (of them in use) and TotalSpaces (active spaces of the locations);
    -- [1] the first @Top spaces, by location and name.
    SET NOCOUNT ON;
    IF @Top IS NULL OR @Top < 1 SET @Top = 500;
    SET @List = LOWER(LTRIM(RTRIM(ISNULL(@List, N''))));
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, SYSDATETIME());
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @ThisMonth DATE = DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1);
    DECLARE @At DATETIME2(0) = CASE WHEN @List = N'occupied' AND @MonthStart IS NOT NULL AND @MonthStart < @ThisMonth
                                    THEN DATEADD(SECOND, -1, CAST(DATEADD(MONTH, 1, @MonthStart) AS DATETIME2(0)))
                                    ELSE @Now END;
    DECLARE @Loc TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Loc (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@LocationIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    DECLARE @Spaces TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Spaces (Id)
    SELECT s.Id FROM dbo.WN_Spaces s WITH (NOLOCK)
     WHERE s.Status = 1 AND (@LocationIds IS NULL OR s.LocationId IN (SELECT l.Id FROM @Loc l));
    DECLARE @Live TABLE (Id INT PRIMARY KEY, SpaceId INT, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, UserId INT NULL, CustomerCode NVARCHAR(50) NULL);
    INSERT INTO @Live (Id, SpaceId, StartOn, EndOn, StatusId, UserId, CustomerCode)
    SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, b.UserId, b.CustomerCode
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = b.SpaceId
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33);
    DECLARE @Rows TABLE (SpaceId INT PRIMARY KEY, Occupied BIT);
    INSERT INTO @Rows (SpaceId, Occupied)
    SELECT s.Id, CASE WHEN EXISTS (SELECT 1 FROM @Live l WHERE l.SpaceId = s.Id AND l.StartOn <= @At AND l.EndOn >= @At) THEN 1 ELSE 0 END
      FROM dbo.WN_Spaces s WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = s.Id
      LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
     WHERE (@List = N'type' AND COALESCE(NULLIF(st.Description, N''), N'Other') = @SpaceType)
        OR (@List = N'occupied' AND EXISTS (SELECT 1 FROM @Live l WHERE l.SpaceId = s.Id AND l.StartOn <= @At AND l.EndOn >= @At));
    SELECT COUNT(*) AS Total,
           ISNULL(SUM(CAST(r.Occupied AS INT)), 0) AS Occupied,
           (SELECT COUNT(*) FROM @Spaces) AS TotalSpaces
      FROM @Rows r;
    WITH pick AS (
        SELECT l.Id, l.SpaceId, l.StartOn, l.EndOn, l.StatusId, l.UserId, l.CustomerCode,
               ROW_NUMBER() OVER (PARTITION BY l.SpaceId ORDER BY CASE WHEN l.StatusId IN (2, 33) THEN 0 ELSE 1 END, l.StartOn, l.Id) AS rn,
               COUNT(*) OVER (PARTITION BY l.SpaceId) AS BookingCount
          FROM @Live l
         WHERE l.StartOn <= @At AND l.EndOn >= @At
    )
    SELECT TOP (@Top)
           s.Id AS SpaceId, COALESCE(NULLIF(s.Name, N''), s.Code) AS Room, s.Code AS SpaceCode,
           COALESCE(NULLIF(st.Description, N''), N'Other') AS SpaceType,
           s.LocationId, CAST(loc.Name AS NVARCHAR(200)) AS Location,
           s.Capacity AS Seats, r.Occupied,
           p.Id AS BookingId, p.StartOn, p.EndOn, p.StatusId,
           CASE WHEN p.Id IS NULL THEN NULL
                ELSE COALESCE(NULLIF(bs.Label, N''), CASE p.StatusId WHEN 1 THEN N'Pending' WHEN 2 THEN N'Confirmed' END, CONCAT(N'Status ', p.StatusId)) END AS Status,
           ISNULL(p.BookingCount, 0) AS BookingCount,
           CASE WHEN p.Id IS NULL THEN NULL
                ELSE COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') END AS Customer
      FROM @Rows r
      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = r.SpaceId
      LEFT JOIN dbo.WN_Locations loc WITH (NOLOCK) ON loc.Id = s.LocationId
      LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
      LEFT JOIN pick p ON p.SpaceId = s.Id AND p.rn = 1
      LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = p.StatusId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = p.UserId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE p.Id IS NOT NULL
                     AND ((p.CustomerCode IS NOT NULL AND cu.Code = p.CustomerCode)
                       OR (p.UserId IS NOT NULL AND cu.UserId = p.UserId)
                       OR (u.Email IS NOT NULL AND cu.Email = u.Email))
                   ORDER BY CASE WHEN cu.Code = p.CustomerCode THEN 0 WHEN cu.UserId = p.UserId THEN 1 ELSE 2 END, cu.Id) cust
     ORDER BY CAST(loc.Name AS NVARCHAR(200)), COALESCE(NULLIF(s.Name, N''), s.Code), s.Code, s.Id;
END;