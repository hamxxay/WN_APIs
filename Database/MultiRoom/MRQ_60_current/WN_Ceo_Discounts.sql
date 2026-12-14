CREATE   PROCEDURE dbo.WN_Ceo_Discounts
    @LocationId    INT = NULL,             -- NULL = all locations (the CEO dashboard location picker)
    @PMonths       INT = 1,                -- 1 = this month, 3 = this quarter, 12 = this year (to date)
    @BizNow        DATETIME2(0) = NULL,    -- business (Pakistan) wall-clock time from the app clock
    @From          DATE = NULL,            -- first day of a custom range (with @To; replaces @PMonths)
    @To            DATE = NULL,            -- last day of a custom range (included)
    @VoidStatusIds NVARCHAR(400) = NULL    -- invoice StatusIds void / cancelled, CSV (as the CEO dashboard)
AS
BEGIN
    -- DD_01 CEO dashboard, Discounts (read-only). Same period rules and the same bookings as dbo.WN_Ceo_RoomReport
    -- (Rooms section) so the two sections agree:
    --   rooms = active spaces (WN_Spaces.Status = 1) sold monthly: category PrivateOffice or SharedSpace;
    --   bookings = confirmed (BookingStatusId 2, 33, not deleted) on those rooms, running in the period (ending after
    --   the period start and starting before its end; CP_02: calendar periods too);
    --   list price per seat = the room own price (WN_Spaces.Price when priced monthly and above 0, RM_01), else the
    --   booking own Monthly pricing row (PricingId), else the room active Monthly WN_SpacePricing.SeatPrice today;
    --   MonthlyRent = WN_Bookings.MonthlyRent, when NULL / 0 the one of dbo.WN_vw_BookingSummary;
    --   SoldMonthly = MonthlyRent x (1 - DiscountPercentage / 100) less the fixed PKR a month (the room report money, CP_02);
    --   Shift = WN_Bookings.ShiftType normalised (morning / evening / else 24/7) and ShiftDiscountCapPct =
    --   WN_OfferingType.DiscountCap of the room location for that shift (the API compares 24/7 with the full price,
    --   Morning / Evening with the price less this cap);
    --   DiscountType / DiscountAmount / DiscountValue = the booking fixed PKR discount (the API counts it a month when
    --   the booking has no DiscountPercentage);
    --   seller = who made the converted quotation of the booking (WN_Quotations.CreatedById, as the Team section), else
    --   who created the booking (WN_Bookings.CreatedById); role = WN_Roles.DisplayName.
    --   invoices = not void, CP_01: billing period starting in the period (period start <= PeriodOn < first day after
    --   it; PeriodOn = BillingPeriodStart, else the date after Period in Notes, else IssuedOn), with a discount
    --   (WN_Invoices.DiscountTotal > 0), located by booking -> space.
    -- Result sets: [0] bookings (by location, room, start), [1] invoices with a discount (newest first).
    SET NOCOUNT ON;
    IF @PMonths IS NULL OR @PMonths NOT IN (1, 3, 12) SET @PMonths = 1;
    IF @LocationId <= 0 SET @LocationId = NULL;
    DECLARE @Custom BIT = CASE WHEN @From IS NOT NULL AND @To IS NOT NULL AND @From <= @To THEN 1 ELSE 0 END;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    DECLARE @Today DATE = CAST(@Now AS DATE);
    DECLARE @PStart DATE = CASE @PMonths
        WHEN 12 THEN DATEFROMPARTS(YEAR(@Today), 1, 1)
        WHEN 3  THEN DATEFROMPARTS(YEAR(@Today), ((MONTH(@Today) - 1) / 3) * 3 + 1, 1)
        ELSE DATEFROMPARTS(YEAR(@Today), MONTH(@Today), 1) END;
    IF @Custom = 1 SET @PStart = @From;
    DECLARE @PEnd DATE = CASE WHEN @Custom = 1 THEN DATEADD(DAY, 1, @To) ELSE DATEADD(MONTH, @PMonths, @PStart) END;   -- first day after the period
    DECLARE @PFrom DATETIME2(0) = CAST(@PStart AS DATETIME2(0));
    DECLARE @PEndAt DATETIME2(0) = CASE WHEN @Custom = 1 THEN CAST(@PEnd AS DATETIME2(0)) END;                          -- custom range end, exclusive
    DECLARE @Void TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Void (Id)
    SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@VoidStatusIds, N''), N',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    -- Rooms in scope with their own price and today list price per seat (as the room report).
    DECLARE @Rooms TABLE (Id INT PRIMARY KEY, Name NVARCHAR(200) NULL, Code NVARCHAR(100) NULL, LocationId INT NULL,
                          Location NVARCHAR(200) NULL, SpaceType NVARCHAR(200) NULL, Capacity INT NOT NULL,
                          ListSeatPrice DECIMAL(18,2) NULL, SpaceSeatPrice DECIMAL(18,2) NULL);
    INSERT INTO @Rooms (Id, Name, Code, LocationId, Location, SpaceType, Capacity, ListSeatPrice, SpaceSeatPrice)
    SELECT s.Id, CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(200)), CAST(s.Code AS NVARCHAR(100)), s.LocationId,
           COALESCE(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CASE WHEN s.LocationId IS NOT NULL THEN CONCAT(N'Location ', s.LocationId) END),
           CAST(COALESCE(NULLIF(st.Name, N''), NULLIF(CAST(st.Description AS NVARCHAR(200)), N''), sc.Label) AS NVARCHAR(200)),
           ISNULL(s.Capacity, 0), COALESCE(sp.SeatPrice, lp.SeatPrice), sp.SeatPrice
      FROM dbo.WN_Spaces s WITH (NOLOCK)
      JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
      JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      LEFT JOIN dbo.WN_BillingPeriods sbp WITH (NOLOCK) ON sbp.Id = s.BillingPeriodId
     CROSS APPLY (SELECT CAST(CASE WHEN s.Price > 0 AND (s.BillingPeriodId IS NULL OR sbp.Code = N'Monthly')
                                   THEN s.Price END AS DECIMAL(18,2)) AS SeatPrice) sp
     OUTER APPLY (SELECT TOP 1 p.SeatPrice
                    FROM dbo.WN_SpacePricing p WITH (NOLOCK)
                    JOIN dbo.WN_BillingPeriods bp WITH (NOLOCK) ON bp.Id = p.BillingPeriodId
                   WHERE p.SpaceId = s.Id AND p.IsActive = 1 AND bp.Code = N'Monthly' AND p.SeatPrice > 0
                     AND (p.EffectiveFrom IS NULL OR p.EffectiveFrom <= @Today) AND (p.EffectiveTo IS NULL OR p.EffectiveTo > @Today)
                   ORDER BY p.EffectiveFrom DESC, p.Id DESC) lp
     WHERE s.Status = 1 AND sc.Code IN (N'PrivateOffice', N'SharedSpace')
       AND (@LocationId IS NULL OR s.LocationId = @LocationId);
    -- [0] bookings: confirmed, on those rooms, running in the period
    SELECT b.Id AS BookingId, b.SpaceId, r.Name AS Room, r.Code, r.LocationId, r.Location, r.SpaceType, r.Capacity AS RoomSeats,
           r.ListSeatPrice AS RoomListSeatPrice,
           COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') AS Customer,
           b.ShiftType AS ShiftRaw, sh.Shift,
           CASE WHEN r.Capacity > 0 AND bs.Seats > r.Capacity THEN r.Capacity ELSE bs.Seats END AS SeatsSold,   -- CP_02: booking, else quotation, else room seats; at most the room's
           b.StartOn, b.EndOn,
           COALESCE(r.SpaceSeatPrice, bpr.SeatPrice, r.ListSeatPrice) AS ListSeatPriceAtSale,
           mr.MonthlyRent,
           CAST(CASE
               WHEN ISNULL(b.DiscountPercentage, 0) > 0 THEN b.DiscountPercentage
               WHEN mr.MonthlyRent > 0 AND ISNULL(b.DiscountAmount, 0) > 0
                   THEN ROUND((ISNULL(b.DiscountAmount, 0) / mr.MonthlyRent) * 100.0, 2)
               WHEN mr.MonthlyRent > 0 AND b.DiscountType = 'Amount' AND ISNULL(b.DiscountValue, 0) > 0
                   THEN ROUND((ISNULL(b.DiscountValue, 0) / mr.MonthlyRent) * 100.0, 2)
               WHEN mr.MonthlyRent > 0 AND b.DiscountType = 'Percentage' AND ISNULL(b.DiscountValue, 0) > 0
                   THEN b.DiscountValue
               ELSE 0.00
           END AS DECIMAL(5,2)) AS DiscountPct,
           CAST(ROUND(mr.MonthlyRent * (1 - ISNULL(b.DiscountPercentage, 0) / 100.0) - fx.FixedMonthly, 2) AS DECIMAL(18,2)) AS SoldMonthly,   -- CP_02: as the room report (RM_02)
           ISNULL(cap.DiscountCap, 0) AS ShiftDiscountCapPct,
           b.DiscountType, ISNULL(b.DiscountAmount, 0) AS DiscountAmount, ISNULL(b.DiscountValue, 0) AS DiscountValue,
           sl.SellerId, COALESCE(NULLIF(su.Name, N''), NULLIF(su.UserName, N''), su.Email) AS Seller,
           su.RoleId AS SellerRoleId, COALESCE(NULLIF(sr.DisplayName, N''), sr.RoleName) AS SellerRole, sl.SellerSource,
           fx.FixedMonthly, ISNULL(b.DiscountPercentage, 0) AS BookingDiscountPercentage   -- CP_02: fixed PKR a month; the booking's own %
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @Rooms r ON r.Id = b.SpaceId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                      OR (b.UserId IS NOT NULL AND cu.UserId = b.UserId)
                      OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                   ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0
                                 WHEN cu.UserId = b.UserId THEN 1 ELSE 2 END, cu.Id) cust
     CROSS APPLY (SELECT LOWER(LTRIM(RTRIM(ISNULL(b.ShiftType, N'')))) AS S) s0
     CROSS APPLY (SELECT CASE WHEN s0.S LIKE N'morning%' OR s0.S LIKE N'shift[_]morning%' OR s0.S = N'2' THEN N'Morning'
                              WHEN s0.S LIKE N'evening%' OR s0.S LIKE N'night%' OR s0.S LIKE N'shift[_]evening%'
                                OR s0.S LIKE N'shift[_]night%' OR s0.S = N'3' THEN N'Evening'
                              ELSE N'24/7' END AS Shift) sh
     OUTER APPLY (SELECT TOP 1 p.SeatPrice
                    FROM dbo.WN_SpacePricing p WITH (NOLOCK)
                    JOIN dbo.WN_BillingPeriods bp WITH (NOLOCK) ON bp.Id = p.BillingPeriodId
                   WHERE p.Id = b.PricingId AND p.SeatPrice > 0 AND bp.Code = N'Monthly') bpr
     OUTER APPLY (SELECT TOP 1 v.MonthlyRent
                    FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
                   WHERE ISNULL(b.MonthlyRent, 0) = 0 AND v.BookingId = b.Id) vr
     CROSS APPLY (SELECT CAST(COALESCE(NULLIF(b.MonthlyRent, 0), vr.MonthlyRent) AS DECIMAL(18,2)) AS MonthlyRent) mr
     OUTER APPLY (SELECT TOP 1 o.DiscountCap
                    FROM dbo.WN_OfferingType o WITH (NOLOCK)
                   WHERE o.LocationId = r.LocationId
                     AND (   (sh.Shift = N'24/7' AND (LOWER(LTRIM(o.Description)) LIKE N'24/7%' OR LOWER(LTRIM(o.Description)) LIKE N'24[_]7%'))
                          OR (sh.Shift = N'Morning' AND LOWER(LTRIM(o.Description)) LIKE N'morning%')
                          OR (sh.Shift = N'Evening' AND (LOWER(LTRIM(o.Description)) LIKE N'evening%' OR LOWER(LTRIM(o.Description)) LIKE N'night%')))
                   ORDER BY CASE WHEN o.Status = 1 THEN 0 ELSE 1 END, o.Id) cap
     CROSS APPLY (SELECT CAST(CASE WHEN ISNULL(b.DiscountPercentage, 0) = 0                  -- CP_02: as dbo.WN_Ceo_RoomReport (RM_02)
                                    AND LOWER(LTRIM(RTRIM(ISNULL(b.DiscountType, N'')))) IN (N'amount', N'fixed')
                                    AND ISNULL(mr.MonthlyRent, 0) > 0
                               THEN CASE WHEN COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) > mr.MonthlyRent THEN mr.MonthlyRent
                                         ELSE COALESCE(NULLIF(b.DiscountValue, 0), b.DiscountAmount, 0) END
                               ELSE 0 END AS DECIMAL(18,2)) AS FixedMonthly) fx   -- fixed PKR discount a month
     OUTER APPLY (SELECT TOP 1 q.Capacity                                                  -- CP_02: seats of the booking's quotation
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                   WHERE q.BookingId = b.Id AND q.Capacity > 0
                   ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, CASE WHEN ISNULL(q.IsActive, 1) = 1 THEN 0 ELSE 1 END,
                            q.Version DESC, q.Id DESC) qc
     CROSS APPLY (SELECT CASE WHEN b.Capacity > 0 THEN b.Capacity WHEN qc.Capacity > 0 THEN qc.Capacity
                              ELSE r.Capacity END AS Seats) bs                                  -- CP_02: booking, else quotation, else room seats
     OUTER APPLY (SELECT TOP 1 q.CreatedById
                    FROM dbo.WN_Quotations q WITH (NOLOCK)
                   WHERE q.BookingId = b.Id AND q.CreatedById IS NOT NULL
                   ORDER BY CASE WHEN q.Status = N'Converted' THEN 0 ELSE 1 END, CASE WHEN ISNULL(q.IsActive, 1) = 1 THEN 0 ELSE 1 END,
                            q.Version DESC, q.Id DESC) qs
     CROSS APPLY (SELECT COALESCE(qs.CreatedById, b.CreatedById) AS SellerId,
                         CASE WHEN qs.CreatedById IS NOT NULL THEN N'quotation' WHEN b.CreatedById IS NOT NULL THEN N'booking' END AS SellerSource) sl
      LEFT JOIN dbo.WN_Users su WITH (NOLOCK) ON su.Id = sl.SellerId
      LEFT JOIN dbo.WN_Roles sr WITH (NOLOCK) ON sr.Id = su.RoleId
     WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (2, 33) AND b.EndOn > @PFrom
       AND (b.StartOn IS NULL OR b.StartOn < CAST(@PEnd AS DATETIME2(0)))   -- CP_02: starting before the period end (calendar periods too)
     ORDER BY r.Location, r.Code, r.Name, b.StartOn, b.Id;
    -- [1] invoices with a discount, billing period starting in the period (CP_01), not void
    SELECT i.Id AS InvoiceId, i.InvoiceNumber, i.BookingId, i.InvoiceTypeId,
           COALESCE(NULLIF(cust.Name, N''), NULLIF(u.Name, N''), NULLIF(u.UserName, N''), NULLIF(u.Email, N''), N'Customer') AS Customer,
           s.LocationId,
           COALESCE(NULLIF(LTRIM(RTRIM(CAST(l.Name AS NVARCHAR(200)))), N''), CASE WHEN s.LocationId IS NOT NULL THEN CONCAT(N'Location ', s.LocationId) END) AS Location,
           CAST(COALESCE(NULLIF(s.Name, N''), s.Code) AS NVARCHAR(200)) AS Room,
           i.IssuedOn, ISNULL(i.SubTotal, 0) AS SubTotal, ISNULL(i.DiscountTotal, 0) AS DiscountTotal, ISNULL(i.GrandTotal, 0) AS GrandTotal,
           i.StatusId, CAST(os.Description AS NVARCHAR(100)) AS Status,
           pd.PeriodOn AS PeriodStart, CAST(i.BillingPeriodEnd AS DATE) AS PeriodEnd   -- CP_02: the billing period
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(b.UserId, i.UserId)
      LEFT JOIN dbo.OrderStatus os WITH (NOLOCK) ON os.Id = i.StatusId
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, N''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))), N''), cu.Email) AS Name
                    FROM dbo.WN_Customers cu WITH (NOLOCK)
                   WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                      OR (u.Id IS NOT NULL AND cu.UserId = u.Id)
                      OR (u.Email IS NOT NULL AND cu.Email = u.Email)
                   ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0
                                 WHEN cu.UserId = u.Id THEN 1 ELSE 2 END, cu.Id) cust
     CROSS APPLY (SELECT COALESCE(CAST(i.BillingPeriodStart AS DATE), TRY_CONVERT(DATE, SUBSTRING(i.Notes, NULLIF(PATINDEX(N'%Period [0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]%', i.Notes), 0) + 7, 10), 23), i.IssuedOn) AS PeriodOn) pd   -- CP_01
     WHERE ISNULL(i.DiscountTotal, 0) > 0 AND i.StatusId IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM @Void v WHERE v.Id = i.StatusId) AND ISNULL(i.StatusId, 0) <> 40
       AND pd.PeriodOn >= @PStart AND pd.PeriodOn < @PEnd   -- CP_01: by billing period
       AND (@LocationId IS NULL OR s.LocationId = @LocationId)
     ORDER BY i.IssuedOn DESC, i.Id DESC;
END;
