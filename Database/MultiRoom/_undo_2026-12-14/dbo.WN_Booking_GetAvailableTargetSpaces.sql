
-- =========================================================================================
-- Stored Procedure: dbo.WN_Booking_GetAvailableTargetSpaces
-- Returns available target spaces in a location for the remaining booking term
-- =========================================================================================
CREATE   PROCEDURE dbo.WN_Booking_GetAvailableTargetSpaces
    @LocationId         INT,
    @EffectiveDate      DATE,
    @EndDate            DATE,
    @ExcludeBookingId   INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT 
        s.Id AS SpaceId,
        s.Name AS SpaceName,
        s.Code AS SpaceCode,
        s.LocationId,
        l.Name AS LocationName,
        CAST(ISNULL(s.Capacity, 1) AS INT) AS Capacity,
        ISNULL(s.Price, 0.00) AS MonthlyRate,
        ISNULL(s.MaxDiscountPercent, 10.00) AS MaxDiscountPercent
    FROM dbo.WN_Spaces s WITH (NOLOCK)
    JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    WHERE s.LocationId = @LocationId
      AND ISNULL(s.IsActive, 1) = 1
      AND NOT EXISTS (
          SELECT 1 FROM dbo.WN_Bookings bk WITH (NOLOCK)
          WHERE bk.SpaceId = s.Id
            AND ISNULL(bk.IsDeleted, 0) = 0
            AND bk.BookingStatusId IN (1, 2, 5, 33)
            AND bk.Id <> @ExcludeBookingId
            AND CAST(@EffectiveDate AS DATETIME2) < bk.EndOn
            AND CAST(@EndDate AS DATETIME2) > bk.StartOn
      )
    ORDER BY s.Name ASC;
END;
