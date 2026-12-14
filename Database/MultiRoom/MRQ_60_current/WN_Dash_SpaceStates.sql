CREATE   FUNCTION dbo.WN_Dash_SpaceStates(
    @LocationIds  NVARCHAR(MAX),   -- comma-separated location ids; NULL = every location
    @Now          DATETIME2(0),    -- business (Pakistan) wall-clock time
    @ExpiringDays INT              -- the Expiring Soon window in days
)
RETURNS TABLE
AS
RETURN
    -- DASH_01. One row per space on the main admin dashboard, with the state the page worked out in the browser before
    -- DASH_01 (now for every space instead of the first 1,000 spaces / bookings / quotations):
    --   spaces = every WN_Spaces row with its location, space type and category (as GET api/space lists them, active or not).
    --   Booked = a live booking (dbo.WN_Dash_LiveBookings) covers now: EndOn on or after now and StartOn empty or not after now.
    --   The booking shown = the most recently created of them (the bookings list order).
    --   Quoted = no live booking now and an active quotation on the space: IsActive = 1, a customer, status not
    --   converted / expired / cancelled / rejected, ValidUntil (midnight) on or after now; the newest one (highest Id).
    --   Available = neither. ExpiringBookings = live bookings covering now that end within @ExpiringDays days (after now).
    --   DaysRemaining = whole days, rounded up, from now to the end of the booking shown (99999 when none).
    --   IsPrivate = the type name says private / office / suite / room, or the space has more than one seat.
    --   Next booking = the live booking that starts soonest after now.
    --   CodePrefix / CodeNumber: the code split at its first number, for the natural order (Office 9 before Office 10).
    SELECT s.Id AS SpaceId, cd.SpaceCode,
           COALESCE(NULLIF(s.Name, N''), CONCAT(N'Space ', s.Id)) AS SpaceName,
           CAST(CASE WHEN ISNULL(s.Capacity, 0) = 0 THEN 1 ELSE s.Capacity END AS INT) AS Capacity,
           s.SpaceTypeId, tn.SpaceTypeName, s.LocationId, l.Name AS LocationName,
           CASE WHEN pb.BookingId IS NOT NULL THEN N'Booked' WHEN aq.QuotationId IS NOT NULL THEN N'Quoted' ELSE N'Available' END AS Status,
           pb.BookingId, pb.StartOn AS BookingStart, pb.EndOn AS BookingEnd, pb.StatusLabel AS BookingStatus, pb.Shift AS ShiftType,
           pb.Customer AS BookingCustomer, pb.Company AS BookingCompany,
           ISNULL(ab.ActiveBookings, 0) AS ActiveBookings, ISNULL(ab.ExpiringBookings, 0) AS ExpiringBookings,
           CAST(ISNULL(ab.Has247, 0) AS BIT) AS Has247, CAST(ISNULL(ab.HasMorning, 0) AS BIT) AS HasMorning,
           CAST(ISNULL(ab.HasEvening, 0) AS BIT) AS HasEvening,
           aq.QuotationId, aq.QuotationNumber, aq.QuotationDate, aq.ValidUntil AS QuotationExpiry, aq.TotalAmount AS QuotationAmount,
           aq.QuotationStatus, aq.Customer AS QuotationCustomer, aq.Company AS QuotationCompany,
           fb.StartOn AS NextBookingStart, fb.Customer AS NextBookingCustomer,
           CASE WHEN pb.BookingId IS NULL THEN 99999
                ELSE CAST(CEILING(DATEDIFF_BIG(SECOND, @Now, pb.EndOn) / 86400.0) AS INT) END AS DaysRemaining,
           CAST(CASE WHEN pb.EndOn > @Now AND pb.EndOn <= DATEADD(DAY, @ExpiringDays, @Now) THEN 1 ELSE 0 END AS BIT) AS IsExpiringSoon,
           CAST(CASE WHEN LOWER(tn.SpaceTypeName) LIKE N'%private%' OR LOWER(tn.SpaceTypeName) LIKE N'%office%'
                       OR LOWER(tn.SpaceTypeName) LIKE N'%suite%' OR LOWER(tn.SpaceTypeName) LIKE N'%room%'
                       OR ISNULL(s.Capacity, 0) > 1 THEN 1 ELSE 0 END AS BIT) AS IsPrivate,
           CASE WHEN cp.P > 0 THEN LEFT(cd.SpaceCode, cp.P - 1) ELSE cd.SpaceCode END AS CodePrefix,
           CASE WHEN cp.P > 0 THEN TRY_CAST(LEFT(SUBSTRING(cd.SpaceCode, cp.P, 18), PATINDEX(N'%[^0-9]%', SUBSTRING(cd.SpaceCode, cp.P, 18) + N'x') - 1) AS BIGINT) END AS CodeNumber
      FROM dbo.WN_Spaces s WITH (NOLOCK)
      JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
      JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
     CROSS APPLY (SELECT COALESCE(NULLIF(s.Code, N''), CONCAT(N'Space-', s.Id)) AS SpaceCode) cd
     CROSS APPLY (SELECT COALESCE(NULLIF(st.Name, N''), NULLIF(st.Description, N''), N'Other') AS SpaceTypeName) tn
     CROSS APPLY (SELECT PATINDEX(N'%[0-9]%', cd.SpaceCode) AS P) cp
     OUTER APPLY (SELECT TOP 1 lb.BookingId, lb.StartOn, lb.EndOn, lb.StatusLabel, lb.Shift, lb.Customer, lb.Company
                    FROM dbo.WN_Dash_LiveBookings() lb
                   WHERE lb.SpaceId = s.Id AND lb.EndOn >= @Now AND (lb.StartOn IS NULL OR lb.StartOn <= @Now)
                   ORDER BY lb.CreatedOn DESC, lb.BookingId DESC) pb
     OUTER APPLY (SELECT COUNT(*) AS ActiveBookings,
                         SUM(CASE WHEN lb.EndOn > @Now AND lb.EndOn <= DATEADD(DAY, @ExpiringDays, @Now) THEN 1 ELSE 0 END) AS ExpiringBookings,
                         MAX(CASE WHEN lb.Shift = N'24/7' THEN 1 ELSE 0 END) AS Has247,
                         MAX(CASE WHEN lb.Shift = N'Morning' THEN 1 ELSE 0 END) AS HasMorning,
                         MAX(CASE WHEN lb.Shift = N'Evening' THEN 1 ELSE 0 END) AS HasEvening
                    FROM dbo.WN_Dash_LiveBookings() lb
                   WHERE lb.SpaceId = s.Id AND lb.EndOn >= @Now AND (lb.StartOn IS NULL OR lb.StartOn <= @Now)) ab
     OUTER APPLY (SELECT TOP 1 q.Id AS QuotationId,
                         COALESCE(NULLIF(q.QuotationNumber, N''), CONCAT(N'#Q-', q.Id)) AS QuotationNumber,
                         q.QuotationDate, q.ValidUntil, CAST(ISNULL(q.TotalAmount, 0) AS DECIMAL(18,2)) AS TotalAmount,
                         COALESCE(NULLIF(q.Status, N''), N'Pending') AS QuotationStatus,
                         COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(c.FirstName, N' ', c.LastName))), N''), N'Customer') AS Customer,
                         NULLIF(c.Company, N'') AS Company
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                    JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Id = q.CustomerId
                   WHERE q.SpaceId = s.Id AND q.IsActive = 1
                     AND LOWER(ISNULL(q.Status, N'')) NOT IN (N'converted', N'expired', N'cancelled', N'rejected')
                     AND q.ValidUntil IS NOT NULL AND CAST(q.ValidUntil AS DATETIME2(0)) >= @Now
                   ORDER BY q.Id DESC) aq
     OUTER APPLY (SELECT TOP 1 lb.StartOn, lb.Customer
                    FROM dbo.WN_Dash_LiveBookings() lb
                   WHERE lb.SpaceId = s.Id AND lb.StartOn > @Now
                   ORDER BY lb.StartOn, lb.CreatedOn DESC, lb.BookingId DESC) fb
     WHERE @LocationIds IS NULL
        OR s.LocationId IN (SELECT TRY_CAST(LTRIM(RTRIM(v.value)) AS INT) FROM STRING_SPLIT(@LocationIds, N',') v);