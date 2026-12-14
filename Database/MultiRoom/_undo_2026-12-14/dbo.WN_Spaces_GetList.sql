CREATE   PROCEDURE [dbo].[WN_Spaces_GetList]
    @Page        INT           = 1,
    @Limit       INT           = 20,
    @Search      NVARCHAR(255) = NULL,
    @LocationId  INT           = NULL,
    @SpaceTypeId INT           = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Offset INT = (@Page - 1) * @Limit;

    SELECT
        s.Id, s.IdGUID AS PublicId, s.Code, s.Name, s.Description,
        s.LocationId, l.Name AS LocationName,
        s.FloorId, f.Name AS FloorName, f.FloorNumber,
        s.SpaceTypeId, st.Name AS SpaceTypeName,
        sc.Code AS CategoryCode, sc.Label AS CategoryLabel,
        s.Capacity, s.ImageUrl, s.IsActive,
        CASE
            WHEN s.IsActive = 0 THEN 'Inactive'
            WHEN EXISTS (
                SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
                WHERE b.SpaceId = s.Id
                  AND b.BookingStatusId IN (1, 2, 5, 33)
                  AND b.EndOn >= SYSDATETIME()
                  AND (b.IsDeleted IS NULL OR b.IsDeleted = 0)
            ) THEN 'Booked'
            ELSE 'Available'
        END AS Status,
        (
            SELECT MAX(b.EndOn)
            FROM dbo.WN_Bookings b WITH (NOLOCK)
            WHERE b.SpaceId = s.Id
              AND b.BookingStatusId IN (1, 2, 5, 33)
              AND b.EndOn >= SYSDATETIME()
              AND (b.IsDeleted IS NULL OR b.IsDeleted = 0)
        ) AS BookedTill,
        s.Price, s.BillingPeriodId, bp.Code AS BillingPeriodCode, bp.Label AS BillingPeriodLabel,
        s.Price AS SeatPrice, s.Price AS RoomPrice,
        s.Amenities,
        COUNT(*) OVER() AS TotalCount
    FROM  dbo.WN_Spaces          s  WITH (NOLOCK)
    JOIN  dbo.WN_Locations       l  WITH (NOLOCK) ON l.Id  = s.LocationId
    JOIN  dbo.WN_SpaceTypes      st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    JOIN  dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
    LEFT JOIN dbo.WN_Floors      f  WITH (NOLOCK) ON f.Id  = s.FloorId
    LEFT JOIN dbo.WN_BillingPeriods bp WITH (NOLOCK) ON bp.Id = s.BillingPeriodId
    WHERE (@Search IS NULL
            OR s.Name LIKE '%' + @Search + '%'
            OR s.Code LIKE '%' + @Search + '%')
      AND (@LocationId  IS NULL OR s.LocationId  = @LocationId)
      AND (@SpaceTypeId IS NULL OR s.SpaceTypeId = @SpaceTypeId)
    ORDER BY s.Id DESC
    OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
END
