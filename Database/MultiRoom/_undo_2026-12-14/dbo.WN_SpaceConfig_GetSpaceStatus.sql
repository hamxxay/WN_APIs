CREATE   PROCEDURE [dbo].[WN_SpaceConfig_GetSpaceStatus]
    @ConfigId INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @LocationId    INT;
    DECLARE @SpaceTypeId   INT;

    SELECT 
        @LocationId  = LocationId,
        @SpaceTypeId = SpaceTypeId
    FROM dbo.WN_SpaceConfig WHERE Id = @ConfigId;

    SELECT
        s.Id,
        COALESCE(CAST(s.IdGUID AS NVARCHAR(50)), CAST(s.Id AS NVARCHAR(50))) AS IdGuid,
        COALESCE(CAST(s.IdGUID AS NVARCHAR(50)), CAST(s.Id AS NVARCHAR(50))) AS PublicId,
        s.Code,
        s.Name,
        ISNULL(s.Status, 1) AS Status,
        ISNULL(s.IsActive, 1) AS IsActive,
        CASE WHEN EXISTS (
            SELECT 1 FROM dbo.WN_Bookings b
            WHERE b.SpaceId = s.Id
              AND (b.IsDeleted = 0 OR b.IsDeleted IS NULL)
              AND b.BookingStatusId IN (1, 2, 5, 33)
              AND b.StartOn <= SYSDATETIME()
              AND b.EndOn >= SYSDATETIME()
        ) THEN 1 ELSE 0 END AS HasBookings
    FROM dbo.WN_Spaces s
    WHERE (s.IsActive IS NULL OR s.IsActive = 1)
      AND s.LocationId = @LocationId
      AND s.SpaceTypeId = @SpaceTypeId
    ORDER BY s.Id ASC;
END
