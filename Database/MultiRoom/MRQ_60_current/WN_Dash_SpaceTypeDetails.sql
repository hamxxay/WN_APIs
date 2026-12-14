CREATE   PROCEDURE dbo.WN_Dash_SpaceTypeDetails
    @LocationIds  NVARCHAR(MAX) = NULL,   -- comma-separated location ids; NULL = every location
    @SpaceTypeId  INT,                    -- the card
    @Tag          NVARCHAR(20) = N'booked', -- booked | vacant | quoted | expiring
    @ExpiringDays INT = 30,               -- the Expiring Soon window in days (1 to 365)
    @BizNow       DATETIME2(0) = NULL,    -- business (Pakistan) wall-clock time from the app clock
    @Page         INT = 1,
    @PageSize     INT = 25                -- 1 to 200
AS
BEGIN
    -- DASH_01. The list behind one tag of a space type card (GET api/dashboard/main-summary/details), one page at a time.
    -- booked: the booked spaces (the booking shown, its customer, and which shifts the live bookings now take).
    -- vacant: the spaces with no live booking now, with the next live booking that starts later.
    -- quoted: the spaces with an active quotation (also when booked). expiring: every live booking now that ends within
    -- @ExpiringDays days (soonest first), each with its own customer. Spaces in natural code order.
    -- [0] Total (all rows of the tag), [1] the rows of the page.
    SET NOCOUNT ON;
    IF @ExpiringDays IS NULL OR @ExpiringDays < 1 SET @ExpiringDays = 30;
    IF @ExpiringDays > 365 SET @ExpiringDays = 365;
    IF @Page IS NULL OR @Page < 1 SET @Page = 1;
    IF @PageSize IS NULL OR @PageSize < 1 SET @PageSize = 25;
    IF @PageSize > 200 SET @PageSize = 200;
    SET @Tag = LOWER(LTRIM(RTRIM(ISNULL(@Tag, N'booked'))));
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    DECLARE @Skip INT = (@Page - 1) * @PageSize;
    IF @Tag = N'expiring'
    BEGIN
        SELECT COUNT(*) AS Total
          FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
          JOIN dbo.WN_Dash_LiveBookings() lb ON lb.SpaceId = x.SpaceId
         WHERE x.SpaceTypeId = @SpaceTypeId
           AND lb.EndOn > @Now AND lb.EndOn <= DATEADD(DAY, @ExpiringDays, @Now)
           AND (lb.StartOn IS NULL OR lb.StartOn <= @Now);
        SELECT x.SpaceId, x.SpaceCode, x.SpaceName, x.Capacity, x.LocationName,
               lb.BookingId, lb.StartOn AS BookingStart, lb.EndOn AS BookingEnd, lb.StatusLabel AS BookingStatus,
               lb.Customer AS CustomerName, lb.Company AS CompanyName,
               CAST(CEILING(DATEDIFF_BIG(SECOND, @Now, lb.EndOn) / 86400.0) AS INT) AS DaysRemaining
          FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
          JOIN dbo.WN_Dash_LiveBookings() lb ON lb.SpaceId = x.SpaceId
         WHERE x.SpaceTypeId = @SpaceTypeId
           AND lb.EndOn > @Now AND lb.EndOn <= DATEADD(DAY, @ExpiringDays, @Now)
           AND (lb.StartOn IS NULL OR lb.StartOn <= @Now)
         ORDER BY lb.EndOn, x.CodePrefix, x.CodeNumber, x.SpaceCode, lb.BookingId
        OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY;
        RETURN;
    END;
    SELECT COUNT(*) AS Total
      FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
     WHERE x.SpaceTypeId = @SpaceTypeId
       AND (   (@Tag = N'booked' AND x.Status = N'Booked')
            OR (@Tag = N'vacant' AND x.Status <> N'Booked')
            OR (@Tag = N'quoted' AND x.QuotationId IS NOT NULL));
    SELECT x.SpaceId, x.SpaceCode, x.SpaceName, x.Capacity, x.LocationName, x.Status,
           x.BookingId, x.BookingStart, x.BookingEnd, x.BookingStatus,
           x.BookingCustomer AS CustomerName, x.BookingCompany AS CompanyName,
           x.Has247, x.HasMorning, x.HasEvening,
           x.NextBookingStart, x.NextBookingCustomer,
           x.QuotationId, x.QuotationNumber, x.QuotationStatus, x.QuotationDate, x.QuotationExpiry, x.QuotationAmount,
           x.QuotationCustomer, x.QuotationCompany,
           CAST(CASE WHEN x.Status = N'Booked' THEN 1 ELSE 0 END AS BIT) AS IsBooked
      FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
     WHERE x.SpaceTypeId = @SpaceTypeId
       AND (   (@Tag = N'booked' AND x.Status = N'Booked')
            OR (@Tag = N'vacant' AND x.Status <> N'Booked')
            OR (@Tag = N'quoted' AND x.QuotationId IS NOT NULL))
     ORDER BY x.CodePrefix, x.CodeNumber, x.SpaceCode, x.SpaceId
    OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY;
END;