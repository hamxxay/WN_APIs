CREATE   PROCEDURE dbo.WN_Dash_SpaceTypeSummary
    @LocationIds  NVARCHAR(MAX) = NULL,   -- comma-separated location ids; NULL = every location
    @ExpiringDays INT = 30,               -- the Expiring Soon window in days (1 to 365)
    @BizNow       DATETIME2(0) = NULL     -- business (Pakistan) wall-clock time from the app clock
AS
BEGIN
    -- DASH_01. Main admin dashboard, Space Types Capacity and Occupancy cards (GET api/dashboard/main-summary).
    -- One row per space type: the active types of the locations in scope (a type without a location counts everywhere)
    -- and every type with a space there; a type named Other only when it has spaces. Counts from dbo.WN_Dash_SpaceStates:
    -- TotalSpaces, BookedCount (a live booking now), VacantCount (the rest), QuotedCount (an active quotation, booked or
    -- not), ExpiringCount (live bookings now that end within @ExpiringDays days). Biggest types first.
    SET NOCOUNT ON;
    IF @ExpiringDays IS NULL OR @ExpiringDays < 1 SET @ExpiringDays = 30;
    IF @ExpiringDays > 365 SET @ExpiringDays = 365;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    ;WITH agg AS (
        SELECT x.SpaceTypeId, COUNT(*) AS TotalSpaces,
               SUM(CASE WHEN x.Status = N'Booked' THEN 1 ELSE 0 END) AS BookedCount,
               SUM(CASE WHEN x.Status = N'Booked' THEN 0 ELSE 1 END) AS VacantCount,
               SUM(CASE WHEN x.QuotationId IS NOT NULL THEN 1 ELSE 0 END) AS QuotedCount,
               SUM(x.ExpiringBookings) AS ExpiringCount
          FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
         GROUP BY x.SpaceTypeId
    )
    SELECT t.Id AS SpaceTypeId, tn.SpaceType, t.LocationId, l.Name AS LocationName,
           ISNULL(a.TotalSpaces, 0) AS TotalSpaces, ISNULL(a.BookedCount, 0) AS BookedCount,
           ISNULL(a.VacantCount, 0) AS VacantCount, ISNULL(a.QuotedCount, 0) AS QuotedCount,
           ISNULL(a.ExpiringCount, 0) AS ExpiringCount
      FROM dbo.WN_SpaceTypes t WITH (NOLOCK)
      LEFT JOIN agg a ON a.SpaceTypeId = t.Id
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = t.LocationId
      LEFT JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = t.CategoryId
     CROSS APPLY (SELECT COALESCE(NULLIF(t.Name, N''), NULLIF(t.Description, N''), N'Other') AS SpaceType) tn
     WHERE a.SpaceTypeId IS NOT NULL
        OR (t.IsActive = 1 AND tn.SpaceType <> N'Other'
            AND (@LocationIds IS NULL OR t.LocationId IS NULL
                 OR t.LocationId IN (SELECT TRY_CAST(LTRIM(RTRIM(v.value)) AS INT) FROM STRING_SPLIT(@LocationIds, N',') v)))
     ORDER BY ISNULL(a.TotalSpaces, 0) DESC, l.Name, sc.Label, tn.SpaceType, t.Id;
END;