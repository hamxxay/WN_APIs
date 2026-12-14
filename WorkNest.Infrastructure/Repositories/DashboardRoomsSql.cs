namespace WorkNest.Infrastructure.Repositories
{
    /// <summary>
    /// Stage 6 (multi-room bookings): the admin dashboard's inline SQL that measures rooms (DbRepository.GetDashboardOverviewDbAsync and
    /// GetDashboardOccupiedSpacesDbAsync). <c>rooms: false</c> (dbo.WN_BookingRoomLines, MRQ_61, not on the server yet) gives today's text,
    /// character for character. <c>rooms: true</c> reads every room of a booking for occupancy (Rule F: the room's space and dates) and keys
    /// @Live by (Id, SpaceId) (Rule K); booking counts over it are COUNT(DISTINCT Id). Booking-level figures (pending, leases ending, lease
    /// expiries and their money) read @LiveB, one row per booking exactly as the old @Live, so nothing is counted twice, and a single-room
    /// booking gives the same numbers either way (Rule I).
    /// </summary>
    public static class DashboardRoomsSql
    {
        /// <summary>The overview's live-bookings table(s): @Live (and, with rooms, @LiveB). Needs @Spaces and @Today declared before.</summary>
        public static string OverviewLive(bool rooms) => rooms ? LiveRooms : LiveToday;

        /// <summary>The table the overview's booking-level lists read ([3] leases ending, [4] pending, [8] lease expiries).</summary>
        public static string OverviewBookings(bool rooms) => rooms ? "@LiveB" : "@Live";

        /// <summary>The overview's [0] headline numbers. <paramref name="paid"/>: the paid invoice status ids, comma separated (ints from code).</summary>
        public static string OverviewCounts(bool rooms, string paid) => rooms
            ? $@"                -- [0] headline numbers (Invoiced / Paid / Owed of the period: invoices whose rent period starts in it, not by issue date)
                SELECT
                    (SELECT COUNT(*) FROM @Spaces) AS TotalSpaces,
                    (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS OccupiedSpaces,
                    (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS OccupiedSpacesLastMonth,
                    (SELECT COUNT(DISTINCT Id) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS ActiveBookings,
                    (SELECT COUNT(DISTINCT Id) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS ActiveBookingsLastMonth,
                    (SELECT COUNT(DISTINCT Id) FROM @LiveB WHERE StatusCode = N'Pending' AND EndOn >= @Now) AS PendingConfirmations,
                    (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1) AS Outstanding, -- WHT is withheld by the customer, not owed
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1) AS OutstandingCount,
                    (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueAmount,
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueCount,
                    -- Invoiced / Paid / still owed of the period: rent and charges only. Security deposits are refundable, not revenue, and
                    -- have their own cards (Security deposits, Security collected), as on the CEO and Sales dashboards.
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS InvoicedThisMonth,
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PrevMonthStart AND PeriodStart < @PStart) AS InvoicedLastMonth,
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd AND StatusId IN ({paid})) AS PaidThisPeriod,
                    -- of the period's invoices, what is still owed (same rule as Outstanding: Owed, net of WHT and part payments), its rent share
                    (SELECT ISNULL(SUM(CASE WHEN GrandTotal > 0 THEN (GrandTotal - WhtAmount - PaidTotal) * (GrandTotal - Deposit) / GrandTotal ELSE 0 END), 0)
                       FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriod,
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriodCount,
                    (SELECT COUNT(DISTINCT Id) FROM @LiveB WHERE StatusCode = N'Confirmed' AND EndOn >= @Now AND EndOn <= @SoonEnd) AS LeasesEndingSoon;"
            : $@"                -- [0] headline numbers (Invoiced / Paid / Owed of the period: invoices whose rent period starts in it, not by issue date)
                SELECT
                    (SELECT COUNT(*) FROM @Spaces) AS TotalSpaces,
                    (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS OccupiedSpaces,
                    (SELECT COUNT(DISTINCT SpaceId) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS OccupiedSpacesLastMonth,
                    (SELECT COUNT(*) FROM @Live WHERE StartOn <= @Now AND EndOn >= @Now) AS ActiveBookings,
                    (SELECT COUNT(*) FROM @Live WHERE StartOn <= @MonthAgo AND EndOn >= @MonthAgo) AS ActiveBookingsLastMonth,
                    (SELECT COUNT(*) FROM @Live WHERE StatusCode = N'Pending' AND EndOn >= @Now) AS PendingConfirmations,
                    (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1) AS Outstanding, -- WHT is withheld by the customer, not owed
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1) AS OutstandingCount,
                    (SELECT ISNULL(SUM(GrandTotal - WhtAmount - PaidTotal), 0) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueAmount,
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND DueOn < @Today) AS OverdueCount,
                    -- Invoiced / Paid / still owed of the period: rent and charges only. Security deposits are refundable, not revenue, and
                    -- have their own cards (Security deposits, Security collected), as on the CEO and Sales dashboards.
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS InvoicedThisMonth,
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PrevMonthStart AND PeriodStart < @PStart) AS InvoicedLastMonth,
                    (SELECT ISNULL(SUM(GrandTotal - Deposit), 0) FROM @Inv WHERE PeriodStart >= @PStart AND PeriodStart < @PBillEnd AND StatusId IN ({paid})) AS PaidThisPeriod,
                    -- of the period's invoices, what is still owed (same rule as Outstanding: Owed, net of WHT and part payments), its rent share
                    (SELECT ISNULL(SUM(CASE WHEN GrandTotal > 0 THEN (GrandTotal - WhtAmount - PaidTotal) * (GrandTotal - Deposit) / GrandTotal ELSE 0 END), 0)
                       FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriod,
                    (SELECT COUNT(*) FROM @Inv WHERE Owed = 1 AND PeriodStart >= @PStart AND PeriodStart < @PBillEnd) AS OutstandingThisPeriodCount,
                    (SELECT COUNT(*) FROM @Live WHERE StatusCode = N'Confirmed' AND EndOn >= @Now AND EndOn <= @SoonEnd) AS LeasesEndingSoon;";

        /// <summary>The occupied-spaces list's live CTE ([1] of GetDashboardOccupiedSpacesDbAsync). <paramref name="spaceLocFilter"/> and
        /// <paramref name="liveStatuses"/> are built in code from ints and constants, never user text.</summary>
        public static string OccupiedSpacesLive(bool rooms, string spaceLocFilter, string liveStatuses) => rooms
            ? $@"                ;WITH live AS (
                    SELECT b.Id, rl.SpaceId, rl.RoomStartOn AS StartOn, rl.RoomEndOn AS EndOn, b.BookingStatusId, b.UserId, b.CustomerCode, COALESCE(rl.RoomSeats, b.Capacity) AS Capacity,
                           ROW_NUMBER() OVER (PARTITION BY rl.SpaceId
                                              ORDER BY CASE WHEN lbs.Code = N'Confirmed' THEN 0 ELSE 1 END, rl.RoomStartOn, b.Id) AS rn,
                           COUNT(*) OVER (PARTITION BY rl.SpaceId) AS BookingCount
                      FROM dbo.WN_Bookings b WITH (NOLOCK)
                      JOIN dbo.WN_BookingRoomLines(CAST(@Now AS DATE)) rl ON rl.BookingId = b.Id   -- every room of a multi-room booking (MRQ_61)
                      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = rl.SpaceId
                      LEFT JOIN dbo.WN_BookingStatuses lbs WITH (NOLOCK) ON lbs.Id = b.BookingStatusId
                     WHERE s.Status = 1 AND {spaceLocFilter}
                       AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN ({liveStatuses})
                       AND rl.RoomStartOn <= @Now AND rl.RoomEndOn >= @Now
                )"
            : $@"                ;WITH live AS (
                    SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, b.UserId, b.CustomerCode, b.Capacity,
                           ROW_NUMBER() OVER (PARTITION BY b.SpaceId
                                              ORDER BY CASE WHEN lbs.Code = N'Confirmed' THEN 0 ELSE 1 END, b.StartOn, b.Id) AS rn,
                           COUNT(*) OVER (PARTITION BY b.SpaceId) AS BookingCount
                      FROM dbo.WN_Bookings b WITH (NOLOCK)
                      JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                      LEFT JOIN dbo.WN_BookingStatuses lbs WITH (NOLOCK) ON lbs.Id = b.BookingStatusId
                     WHERE s.Status = 1 AND {spaceLocFilter}
                       AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN ({liveStatuses})
                       AND b.StartOn <= @Now AND b.EndOn >= @Now
                )";

        private const string LiveToday = @"                DECLARE @Live TABLE (Id INT PRIMARY KEY, SpaceId INT, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, StatusCode NVARCHAR(50) NULL, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, TotalAmount DECIMAL(18,2) NULL);
                INSERT INTO @Live
                SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, bs.Code, b.UserId, b.CustomerCode, b.TotalAmount
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  JOIN @Spaces sp ON sp.Id = b.SpaceId
                  JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
                 WHERE ISNULL(b.IsDeleted, 0) = 0 AND bs.Code IN (N'Pending', N'Confirmed');";

        private const string LiveRooms = @"                -- one row per room (MRQ_61 dbo.WN_BookingRoomLines, rooms 2..n of a multi-room booking included): occupancy counts every room
                DECLARE @Live TABLE (Id INT NOT NULL, SpaceId INT NOT NULL, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, StatusCode NVARCHAR(50) NULL, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, TotalAmount DECIMAL(18,2) NULL, PRIMARY KEY (Id, SpaceId));
                INSERT INTO @Live
                SELECT b.Id, rl.SpaceId, rl.RoomStartOn, rl.RoomEndOn, b.BookingStatusId, bs.Code, b.UserId, b.CustomerCode, b.TotalAmount
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  JOIN dbo.WN_BookingRoomLines(@Today) rl ON rl.BookingId = b.Id
                  JOIN @Spaces sp ON sp.Id = rl.SpaceId
                  JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
                 WHERE ISNULL(b.IsDeleted, 0) = 0 AND bs.Code IN (N'Pending', N'Confirmed');

                -- one row per booking (its own dates and money, labelled by its first room): pending / leases-ending cards, their lists and lease expiries
                DECLARE @LiveB TABLE (Id INT PRIMARY KEY, SpaceId INT, StartOn DATETIME2(0), EndOn DATETIME2(0), StatusId INT, StatusCode NVARCHAR(50) NULL, UserId INT NULL, CustomerCode NVARCHAR(50) NULL, TotalAmount DECIMAL(18,2) NULL);
                INSERT INTO @LiveB
                SELECT b.Id, b.SpaceId, b.StartOn, b.EndOn, b.BookingStatusId, bs.Code, b.UserId, b.CustomerCode, b.TotalAmount
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  JOIN @Spaces sp ON sp.Id = b.SpaceId
                  JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
                 WHERE ISNULL(b.IsDeleted, 0) = 0 AND bs.Code IN (N'Pending', N'Confirmed');";
    }
}
