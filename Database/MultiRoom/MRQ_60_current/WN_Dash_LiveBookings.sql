CREATE   FUNCTION dbo.WN_Dash_LiveBookings()
RETURNS TABLE
AS
RETURN
    -- DASH_01. Bookings that hold a space on the main admin dashboard (space type cards and Space Operations and
    -- Inventory), on the rules the page used in the browser before DASH_01: not deleted, on a space, status old 1 / 2,
    -- 5 Pending, 33 Confirmed (or none), and a status label that does not say cancelled / rejected / completed / no show.
    -- StatusLabel: WN_BookingStatuses.Label, else Confirmed (as the page showed it).
    -- Customer: first + last name of the customer whose e-mail is the booking e-mail (newest first), else the bookings
    -- list name (company, else first + last name, else the user name, else Customer). Company: that customer company.
    -- Shift: WN_Bookings.ShiftType read as the CEO room report (CEO_02) reads it: morning / shift_morning / 2 = Morning,
    -- evening / night / shift_evening / shift_night / 3 = Evening, anything else = 24/7.
    SELECT b.Id AS BookingId, b.SpaceId, b.StartOn, b.EndOn, b.CreatedOn,
           COALESCE(NULLIF(bs.Label, N''), N'Confirmed') AS StatusLabel,
           sh.Shift,
           COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(em.FirstName, N' ', em.LastName))), N''),
                    NULLIF(LTRIM(RTRIM(vc.Company)), N''),
                    NULLIF(LTRIM(RTRIM(CONCAT(vc.FirstName, N' ', vc.LastName))), N''),
                    NULLIF(u.Name, N''), N'Customer') AS Customer,
           NULLIF(em.Company, N'') AS Company
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
     OUTER APPLY (SELECT TOP 1 c.FirstName, c.LastName, c.Company, c.Email
                    FROM dbo.WN_Customers c WITH (NOLOCK)
                   WHERE c.Code = b.CustomerCode OR (b.CustomerCode IS NULL AND c.UserId = b.UserId)
                   ORDER BY c.Id) vc
     OUTER APPLY (SELECT TOP 1 c.FirstName, c.LastName, c.Company
                    FROM dbo.WN_Customers c WITH (NOLOCK)
                   WHERE c.Email = NULLIF(COALESCE(NULLIF(vc.Email, N''), u.Email), N'')
                   ORDER BY c.Id DESC) em
     CROSS APPLY (SELECT LOWER(LTRIM(RTRIM(ISNULL(b.ShiftType, N'')))) AS S) s0
     CROSS APPLY (SELECT CASE WHEN s0.S LIKE N'morning%' OR s0.S LIKE N'shift[_]morning%' OR s0.S = N'2' THEN N'Morning'
                              WHEN s0.S LIKE N'evening%' OR s0.S LIKE N'night%' OR s0.S LIKE N'shift[_]evening%'
                                OR s0.S LIKE N'shift[_]night%' OR s0.S = N'3' THEN N'Evening'
                              ELSE N'24/7' END AS Shift) sh
     WHERE ISNULL(b.IsDeleted, 0) = 0
       AND ISNULL(b.SpaceId, 0) > 0
       AND ISNULL(b.BookingStatusId, 0) IN (0, 1, 2, 5, 33)
       AND LOWER(ISNULL(bs.Label, N'')) NOT LIKE N'%cancel%'
       AND LOWER(ISNULL(bs.Label, N'')) NOT LIKE N'%reject%'
       AND LOWER(ISNULL(bs.Label, N'')) NOT LIKE N'%complete%'
       AND LOWER(ISNULL(bs.Label, N'')) NOT LIKE N'%no show%'
       AND LOWER(ISNULL(bs.Label, N'')) NOT LIKE N'%noshow%';