-- =========================================================================================
-- SECTION 2: Reports (dbo.WN_Reports_*)
-- =========================================================================================

-- 6. dbo.WN_Reports_GetForecast
CREATE   PROCEDURE dbo.WN_Reports_GetForecast
    @LocationIds NVARCHAR(MAX) = NULL,
    @FirstMonth DATE,
    @Months INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @First DATE = @FirstMonth;
    DECLARE @Last DATE = DATEADD(MONTH, @Months, @First);

    DECLARE @Spaces TABLE (Id INT PRIMARY KEY, LocationId INT NOT NULL);
    INSERT INTO @Spaces (Id, LocationId)
    SELECT s.Id, ISNULL(s.LocationId, 0)
      FROM dbo.WN_Spaces s WITH (NOLOCK)
     WHERE s.Status = 1 
       AND (@LocationIds IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, ',')));

    DECLARE @Live TABLE (Id INT PRIMARY KEY, SpaceId INT, LocationId INT, StartOn DATE, EndOn DATE, StatusId INT, Rent DECIMAL(18,2));
    INSERT INTO @Live
    SELECT b.Id, b.SpaceId, sp.LocationId, CAST(b.StartOn AS DATE), CAST(b.EndOn AS DATE), b.BookingStatusId,
           mr.MonthlyRent * (100 - d.Pct) / 100 - fx.FixedMonthly
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Spaces sp ON sp.Id = b.SpaceId
     OUTER APPLY (SELECT TOP 1 v.MonthlyRent FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
                   WHERE ISNULL(b.MonthlyRent, 0) = 0 AND v.BookingId = b.Id) vr
     CROSS APPLY (SELECT CAST(ISNULL(COALESCE(NULLIF(b.MonthlyRent, 0), vr.MonthlyRent), 0) AS DECIMAL(18,2)) AS MonthlyRent) mr
     CROSS APPLY (SELECT CASE WHEN ISNULL(b.DiscountPercentage, 0) BETWEEN 0.01 AND 100 THEN b.DiscountPercentage
                              ELSE 0 END AS Pct) d
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(b.DiscountPercentage, 0) = 0
                                    AND LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, '')))) IN ('amount', 'fixed')
                                    AND mr.MonthlyRent > 0
                               THEN CASE WHEN COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) > mr.MonthlyRent THEN mr.MonthlyRent
                                         ELSE COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) END
                               ELSE 0 END AS DECIMAL(18,2)) AS FixedMonthly) fx
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
       AND b.StartOn < @Last AND b.EndOn >= @First;

    ;WITH m AS (
        SELECT n, DATEADD(MONTH, n, @First) AS MStart, EOMONTH(DATEADD(MONTH, n, @First)) AS MEnd
          FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11)) v(n)
         WHERE n < @Months
    ), loc AS (
        SELECT LocationId, COUNT(*) AS TotalSpaces FROM @Spaces GROUP BY LocationId
    )
    SELECT m.n, CONVERT(VARCHAR(7), m.MStart, 126) AS Month, loc.LocationId, l.Name AS LocationName, loc.TotalSpaces,
           (SELECT COUNT(DISTINCT x.SpaceId) FROM @Live x
             WHERE x.LocationId = loc.LocationId AND x.StartOn <= m.MEnd AND x.EndOn >= m.MEnd) AS OccupiedSpaces,
           ISNULL(r.ExpectedRent, 0) AS ExpectedRent, ISNULL(r.ConfirmedRent, 0) AS ConfirmedRent,
           (SELECT COUNT(*) FROM @Live x
             WHERE x.LocationId = loc.LocationId AND x.StatusId IN (2, 33) AND x.EndOn BETWEEN m.MStart AND m.MEnd) AS LeasesEnding,
           (SELECT COUNT(*) FROM @Live x
             WHERE x.LocationId = loc.LocationId AND x.StartOn BETWEEN m.MStart AND m.MEnd) AS LeasesStarting,
           (SELECT COUNT(*) FROM @Live x
             WHERE x.LocationId = loc.LocationId AND x.StatusId IN (1, 5) AND x.StartOn BETWEEN m.MStart AND m.MEnd) AS PendingStarting
      FROM m
     CROSS JOIN loc
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = loc.LocationId
     OUTER APPLY (
           SELECT SUM(x.Rent * dd.Days / 30) AS ExpectedRent,
                  SUM(CASE WHEN x.StatusId IN (2, 33) THEN x.Rent * dd.Days / 30 ELSE 0 END) AS ConfirmedRent
             FROM @Live x
            CROSS APPLY (SELECT CASE WHEN x.StartOn <= m.MStart THEN 1 WHEN DAY(x.StartOn) > 30 THEN 30 ELSE DAY(x.StartOn) END AS FromDay,
                                CASE WHEN x.EndOn >= m.MEnd THEN 30 WHEN DAY(x.EndOn) > 30 THEN 30 ELSE DAY(x.EndOn) END AS ToDay) fd
            CROSS APPLY (SELECT CASE WHEN fd.ToDay >= fd.FromDay THEN fd.ToDay - fd.FromDay + 1 ELSE 0 END AS Days) dd
            WHERE x.LocationId = loc.LocationId AND x.StartOn <= m.MEnd AND x.EndOn >= m.MStart) r
     ORDER BY m.n, l.Name;
END;