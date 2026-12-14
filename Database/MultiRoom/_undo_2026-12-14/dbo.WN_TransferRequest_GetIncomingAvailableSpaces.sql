
-- =========================================================================================
-- Stored Procedure: dbo.WN_TransferRequest_GetIncomingAvailableSpaces
-- Returns available spaces at destination location meeting requested capacity and dates
-- =========================================================================================
CREATE   PROCEDURE dbo.WN_TransferRequest_GetIncomingAvailableSpaces
    @RequestId INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @ToLocationId INT, @RequestedCapacity INT, @EffectiveDate DATE, @OldBookingId INT;
    SELECT 
        @ToLocationId = ToLocationId, 
        @RequestedCapacity = RequestedCapacity, 
        @EffectiveDate = EffectiveDate, 
        @OldBookingId = OldBookingId
    FROM dbo.WN_TransferRequests WITH (NOLOCK)
    WHERE Id = @RequestId;

    DECLARE @OldEndOn DATETIME2, @OldOfferingType NVARCHAR(50);
    SELECT 
        @OldEndOn = EndOn,
        @OldOfferingType = OfferingType
    FROM dbo.WN_Bookings WITH (NOLOCK)
    WHERE Id = @OldBookingId;

    DECLARE @OfferingCap DECIMAL(5, 2) = 10.00;
    SELECT TOP 1 @OfferingCap = ISNULL(DiscountCap, 10.00)
    FROM dbo.WN_OfferingType WITH (NOLOCK)
    WHERE (Id = TRY_CAST(@OldOfferingType AS INT) OR Description = @OldOfferingType)
      AND (LocationId IS NULL OR LocationId = @ToLocationId);

    SELECT 
        s.Id AS SpaceId,
        s.Code AS SpaceCode,
        s.Name AS SpaceName,
        s.LocationId,
        l.Name AS LocationName,
        CAST(ISNULL(s.Capacity, 1) AS INT) AS Capacity,
        ISNULL(s.Price, 0.00) AS MonthlyRate,
        ISNULL(s.MaxDiscountPercent, 10.00) AS MaxDiscountPercent,
        COALESCE(@OldOfferingType, st.Name) AS OfferingType,
        @OfferingCap AS OfferingTypeDiscountCap
    FROM dbo.WN_Spaces s WITH (NOLOCK)
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    WHERE s.LocationId = @ToLocationId
      AND ISNULL(s.IsActive, 1) = 1
      AND ISNULL(s.Capacity, 1) >= @RequestedCapacity
      AND NOT EXISTS (
          SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
          WHERE b.SpaceId = s.Id
            AND ISNULL(b.IsDeleted, 0) = 0
            AND b.BookingStatusId IN (1, 2, 5, 33)
            AND b.StartOn <= @OldEndOn
            AND b.EndOn >= CAST(@EffectiveDate AS DATETIME2)
      )
    ORDER BY s.Capacity ASC, s.Price ASC;
END;
