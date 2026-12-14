CREATE   PROCEDURE dbo.WN_Ceo_Records_Spaces
    @SpaceTypeId INT = NULL,            -- this space type (0 = spaces without a type)
    @LocationId  INT = NULL,            -- this location
    @NoLocation  BIT = 0,               -- 1 = only spaces not tied to a location (breakdown row 'none')
    @Occupied    BIT = NULL,            -- 1 = occupied right now, 0 = free right now
    @BizNow      DATETIME2(0) = NULL,
    @Top         INT = 200,
    @CategoryCode NVARCHAR(30) = NULL,  -- CP_02: only rooms of this category (PrivateOffice | SharedSpace)
    @RoomsOnly   BIT = 0                -- CP_02: 1 = only rooms (category PrivateOffice or SharedSpace), as the dashboard's occupancy
AS
BEGIN
    -- CEO dashboard drill-down level 3 (read-only): active spaces (WN_Spaces.Status = 1) and who is in them right now
    -- (CP_02: a confirmed booking: not deleted, status 2, 33, running now), as the dashboard's occupancy. CP_02: appended
    -- Category (label), CategoryCode and SeatsSold (seats of the confirmed bookings running now, as the dashboard).
    -- Result sets: [0] Total (all matching), [1] the first @Top rows by location and space.
    SET NOCOUNT ON;
    IF @LocationId <= 0 SET @LocationId = NULL;
    IF @Top IS NULL OR @Top < 1 SET @Top = 200;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, SYSDATETIME());
    DECLARE @Loc TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200));
    INSERT INTO @Loc
    SELECT l.Id, ISNULL(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CONCAT(N'Location ', l.Id))
      FROM dbo.WN_Locations l WITH (NOLOCK)
     WHERE l.IsActive = 1 OR EXISTS (SELECT 1 FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.LocationId = l.Id AND s.Status = 1);
    DECLARE @Rows TABLE (SpaceId INT PRIMARY KEY, Name NVARCHAR(400), SpaceTypeId INT NULL, LocationId INT NULL, Capacity INT NULL,
                         BookingId INT NULL, BookingEndOn DATETIME2(0) NULL,
                         CategoryCode NVARCHAR(30) NULL, Category NVARCHAR(200) NULL, SeatsSold INT NOT NULL);      -- CP_02
    INSERT INTO @Rows
    SELECT s.Id, CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(400)), s.SpaceTypeId, s.LocationId, s.Capacity,
           cb.Id, cb.EndOn,
           cat.Code, cat.Label, CASE WHEN ISNULL(cur.Seats, 0) > rs.Seats THEN rs.Seats ELSE ISNULL(cur.Seats, 0) END   -- CP_02
      FROM dbo.WN_Spaces s WITH (NOLOCK)
     OUTER APPLY (SELECT TOP 1 b.Id, b.EndOn FROM dbo.WN_Bookings b WITH (NOLOCK)
                   WHERE b.SpaceId = s.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)          -- CP_02
                     AND b.StartOn <= @Now AND b.EndOn >= @Now
                   ORDER BY b.EndOn DESC, b.Id DESC) cb
     OUTER APPLY (SELECT TOP 1 CAST(sc.Code AS NVARCHAR(30)) AS Code, CAST(COALESCE(NULLIF(sc.Label, N''), sc.Code) AS NVARCHAR(200)) AS Label
                    FROM dbo.WN_SpaceTypes st WITH (NOLOCK)
                    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                   WHERE st.Id = s.SpaceTypeId) cat                                                        -- CP_02
     CROSS APPLY (SELECT CASE WHEN ISNULL(s.Capacity, 0) > 0 THEN CAST(s.Capacity AS INT) ELSE 1 END AS Seats) rs   -- CP_02
     OUTER APPLY (SELECT COUNT(*) AS Bookings, SUM(bs.Seats) AS Seats
                    FROM dbo.WN_Bookings b WITH (NOLOCK)
                   OUTER APPLY (SELECT TOP 1 q.Capacity FROM dbo.WN_Quotations q WITH (NOLOCK)
                                 WHERE q.BookingId = b.Id AND q.Capacity > 0
                                 ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, q.Id DESC) qc
                   CROSS APPLY (SELECT CASE WHEN b.Capacity > 0 THEN b.Capacity WHEN qc.Capacity > 0 THEN qc.Capacity ELSE rs.Seats END AS Seats) b0
                   CROSS APPLY (SELECT CASE WHEN b0.Seats > rs.Seats THEN rs.Seats ELSE b0.Seats END AS Seats) bs
                   WHERE b.SpaceId = s.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33)
                     AND b.StartOn <= @Now AND b.EndOn >= @Now) cur                                        -- CP_02
     WHERE s.Status = 1
       AND (@LocationId IS NULL OR s.LocationId = @LocationId)
       AND (ISNULL(@NoLocation, 0) = 0 OR s.LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @Loc l WHERE l.Id = s.LocationId))
       AND (@SpaceTypeId IS NULL OR ISNULL(s.SpaceTypeId, 0) = @SpaceTypeId)
       AND (@CategoryCode IS NULL OR cat.Code = @CategoryCode)                                                     -- CP_02
       AND (ISNULL(@RoomsOnly, 0) = 0 OR cat.Code IN (N'PrivateOffice', N'SharedSpace'))                           -- CP_02
       AND (@Occupied IS NULL OR (@Occupied = 1 AND cb.Id IS NOT NULL) OR (@Occupied = 0 AND cb.Id IS NULL));
    SELECT COUNT(*) AS Total FROM @Rows;
    SELECT TOP (@Top)
           r.SpaceId, r.Name, COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''), N'Other') AS SpaceType,
           loc.Name AS Location, r.Capacity, CAST(CASE WHEN r.BookingId IS NULL THEN 0 ELSE 1 END AS BIT) AS Occupied,
           CASE WHEN r.BookingId IS NULL THEN NULL
                ELSE COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') END AS Customer,
           r.BookingEndOn,
           r.Category, r.CategoryCode, r.SeatsSold                                                                 -- CP_02
      FROM @Rows r
      LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = r.SpaceTypeId
      LEFT JOIN @Loc loc ON loc.Id = r.LocationId
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = r.BookingId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE b.Id IS NOT NULL
                     AND ((b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                          OR (b.UserId IS NOT NULL AND cu.UserId = b.UserId)
                          OR (u.Email IS NOT NULL AND cu.Email = u.Email))
                   ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0
                                 WHEN cu.UserId = b.UserId THEN 1 ELSE 2 END, cu.Id) cust
     ORDER BY loc.Name, TRY_CAST(r.Name AS INT), r.Name, r.SpaceId;
END;
