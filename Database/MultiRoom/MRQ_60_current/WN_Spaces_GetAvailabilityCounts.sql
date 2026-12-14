CREATE   PROCEDURE [dbo].[WN_Spaces_GetAvailabilityCounts]
    @ShiftType NVARCHAR(20) = '24_7'
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @NormalizedShift NVARCHAR(20) = CASE 
        WHEN @ShiftType IS NULL OR @ShiftType = '' OR @ShiftType IN ('24_7', '24/7', '24-by-7', '1') THEN '24_7'
        WHEN LOWER(@ShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
        WHEN LOWER(@ShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
        ELSE LOWER(@ShiftType)
    END;

    WITH SpaceAvail AS (
        SELECT
            s.Id,
            st.CategoryId,
            CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WN_Bookings bk
                WHERE bk.SpaceId = s.Id AND bk.IsDeleted = 0
                  AND bk.BookingStatusId IN (1, 2, 5, 33)
                  AND SYSDATETIME() < bk.EndOn
                  AND SYSDATETIME() >= bk.StartOn
                  AND (
                      @NormalizedShift = '24_7'
                      OR ISNULL(bk.ShiftType, '24_7') = '24_7'
                      OR @NormalizedShift = ISNULL(bk.ShiftType, '24_7')
                  )
            ) THEN 0 ELSE 1 END AS IsAvailable
        FROM dbo.WN_Spaces     s  WITH (NOLOCK)
        JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
        WHERE s.IsActive = 1
    )
    SELECT
        sc.Code  AS CategoryCode,
        sc.Label AS CategoryLabel,
        COUNT(a.Id)        AS TotalSpaces,
        SUM(a.IsAvailable) AS AvailableNow
    FROM SpaceAvail             a
    JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = a.CategoryId
    GROUP BY sc.Id, sc.Code, sc.Label
    ORDER BY sc.Label;
END
