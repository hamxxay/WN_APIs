CREATE   PROCEDURE [dbo].[WN_Bookings_GetCalendar]
    @SpaceId INT,
    @Year    INT,
    @Month   INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Start DATETIME2 = DATEFROMPARTS(@Year, @Month, 1);
    DECLARE @End   DATETIME2 = DATEADD(MONTH, 1, @Start);
    SELECT
        b.Id AS BookingId, b.IdGUID AS BookingPublicId,
        b.StartOn, b.EndOn,
        bs.Code  AS BookingStatusCode,
        bs.Label AS BookingStatusLabel,
        u.Name   AS UserName,
        u.Email  AS UserEmail
    FROM dbo.WN_Bookings        b  WITH (NOLOCK)
    JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
    JOIN dbo.WN_Users           u  WITH (NOLOCK) ON u.Id  = b.UserId
    WHERE b.SpaceId   = @SpaceId
      AND (b.IsDeleted = 0 OR b.IsDeleted IS NULL)
      AND b.StartOn   < @End
      AND b.EndOn     > @Start
    ORDER BY b.StartOn;
END