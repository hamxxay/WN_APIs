CREATE   PROCEDURE dbo.WN_DayPass_GetSpaceUsage
    @Date        DATE,
    @Window      VARCHAR(10),
    @LocationIds NVARCHAR(MAX) = NULL,   -- CSV of location ids (NULL = every location)
    @SpaceId     INT           = NULL    -- one space (the re-check inside the create transaction)
AS
BEGIN
    -- DP_01: every active office / shared space / meeting room (of the locations, or the one space) with what the window already has on it:
    -- the seats of the overlapping bookings (monthly bookings, meeting-room hourly bookings and other day passes are all WN_Bookings rows; no seats
    -- recorded = the whole space) and how many bookings overlap. The API turns that into seats free / whole space free.
    -- The window: full = the day; morning 06:00-18:00; evening 18:00 to midnight (booking rows are date based). Shifts as the booking procedures:
    -- 24 hours overlaps everything, morning and evening never each other.
    SET NOCOUNT ON;
    DECLARE @W VARCHAR(10) = LOWER(LTRIM(RTRIM(ISNULL(@Window, 'full'))));
    DECLARE @D DATETIME2(0) = CAST(@Date AS DATETIME2(0));
    DECLARE @S DATETIME2(0) = CASE @W WHEN 'morning' THEN DATEADD(HOUR, 6, @D) WHEN 'evening' THEN DATEADD(HOUR, 18, @D) ELSE @D END;
    DECLARE @E DATETIME2(0) = CASE @W WHEN 'morning' THEN DATEADD(HOUR, 18, @D) ELSE DATEADD(DAY, 1, @D) END;
    DECLARE @Shift VARCHAR(10) = CASE @W WHEN 'morning' THEN 'morning' WHEN 'evening' THEN 'evening' ELSE '24_7' END;
    DECLARE @Locs TABLE (Id INT PRIMARY KEY);
    IF @LocationIds IS NOT NULL
        INSERT INTO @Locs (Id)
        SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@LocationIds, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;

    SELECT s.Id AS SpaceId, s.Name AS SpaceName, sc.Code AS CategoryCode, s.LocationId, l.Name AS LocationName,
           cap.Capacity, ISNULL(u.SeatsInUse, 0) AS SeatsInUse, ISNULL(u.BookingCount, 0) AS BookingCount, price.ListPrice
    FROM dbo.WN_Spaces s WITH (NOLOCK)
    JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
    JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    CROSS APPLY (SELECT ISNULL(NULLIF(s.Capacity, 0), 1) AS Capacity) cap
    OUTER APPLY (
        SELECT SUM(x.Seats) AS SeatsInUse, COUNT(*) AS BookingCount
        FROM (
            SELECT CASE WHEN ISNULL(b.Capacity, 0) > 0 THEN CASE WHEN b.Capacity > cap.Capacity THEN cap.Capacity ELSE b.Capacity END ELSE cap.Capacity END AS Seats
            FROM dbo.WN_Bookings b WITH (NOLOCK)
            CROSS APPLY (SELECT CASE
                    WHEN ISNULL(b.ShiftType, '') IN ('', '24_7', '24/7', '24-by-7', '1') THEN '24_7'
                    WHEN LOWER(b.ShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
                    WHEN LOWER(b.ShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
                    ELSE LOWER(b.ShiftType) END AS Shift) bs
            WHERE b.SpaceId = s.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
              AND @S < b.EndOn AND @E > b.StartOn
              AND (@Shift = '24_7' OR bs.Shift = '24_7' OR bs.Shift = @Shift)
        ) x
    ) u
    OUTER APPLY (
        SELECT TOP 1 CASE WHEN pc.PricePerDay > 0 THEN pc.PricePerDay END AS ListPrice
        FROM dbo.WN_SpaceConfig pc WITH (NOLOCK)
        LEFT JOIN dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id = pc.SpaceTypeId
        WHERE pc.LocationId = s.LocationId AND pc.Status = 1 AND (pc.SpaceTypeId = s.SpaceTypeId OR pst.CategoryId = st.CategoryId)
        ORDER BY CASE WHEN pc.SpaceTypeId = s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC
    ) price
    WHERE s.IsActive = 1
      AND sc.Code IN ('PrivateOffice', 'Private', 'SharedSpace', 'Shared', 'MeetingRoom', 'Meeting', 'Conference')
      AND (@SpaceId IS NULL OR s.Id = @SpaceId)
      AND (@LocationIds IS NULL OR s.LocationId IN (SELECT Id FROM @Locs))
    ORDER BY l.Name, TRY_CAST(s.Code AS INT), s.Code;
END
