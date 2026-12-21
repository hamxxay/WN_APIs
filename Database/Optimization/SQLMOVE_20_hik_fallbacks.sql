-- =====================================================================================================================
-- SQLMOVE_20: batch 20 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- DbRepository.cs: the door-device (HIK) reads and the machine location write, which the C# built for "WN_HIK_Devices.LocationId
-- installed or not" (DeviceLocationSql), and the challans of a booked space (combined invoice view, CMB_02).
-- The owner decided on 21 December 2026 that live gets every feature script before this API version.
-- 10 new procedures, each doing what the C# does today on a database with every feature script:
--   dbo.WN_HIK_Devices_GetList              <- GetHikDevicesAsync (@Location NULL = every place name; @Locs; rule 3, RECOMPILE)
--   dbo.WN_HIK_Devices_SetLocation          <- SetHikDeviceLocationDbAsync (NOCOUNT stays OFF: the C# reads the row count)
--   dbo.WN_HIK_AttendantContexts_Get        <- GetHikAttendantContextsDbAsync (the room's own space, MRQ_03; rule 3, RECOMPILE)
--   dbo.WN_HIK_GetAccessOverview            <- GetHikAccessOverviewDbAsync (2 result sets; @Locs)
--   dbo.WN_HIK_GetAccessStats               <- GetHikAccessStatsDbAsync (@Locs)
--   dbo.WN_HIK_Events_GetList               <- GetHikAccessEventsDbAsync (@Locs; rule 3, RECOMPILE)
--   dbo.WN_HIK_GetExpiring                  <- GetHikExpiringDbAsync (@Locs)
--   dbo.WN_HIK_GetAccessAnalytics           <- GetHikAccessAnalyticsDbAsync (5 result sets; @Locs)
--   dbo.WN_HIK_GetUserAnalytics             <- GetHikUserAnalyticsDbAsync (5 result sets; @Locs)
--   dbo.WN_Bookings_GetChallansByDetail     <- GetBookingChallansByBookingDetailDbAsync (3 result sets; invoices through WN_vw_InvoiceBookings)
-- @Locs: NULL = every location (the caller is not location-bound); else a comma list of location ids ('-1' = none). A machine with
-- no location is visible to everyone, as DeviceLocationSql.Filter did; scans, grants and members follow their machine.
-- Denied codes used when WN_HIK_EventCategories has no row for an event code: 9, 23, 39, 76, 112 (was HikDeniedFallbackSql in DbRepository.cs).
-- WN_HIK_Devices_SetLocation: the C# still checks the LocationId column first, because the controller asks for its script when it is missing.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script, before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_GetList
    @Location NVARCHAR(4000) = NULL,
    @Locs     VARCHAR(MAX)   = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        d.Id AS id,
        d.Device_Name AS name,
        g.Name AS grp,
        d.Code AS code,
        d.Location AS location,
        d.Online AS online,
        d.Last_seen AS last_seen,
        d.LocationId AS location_id, wl.Name AS location_name
    FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_Groups g WITH (NOLOCK) ON g.Id = d.Group_id
    LEFT JOIN dbo.WN_Locations wl WITH (NOLOCK) ON wl.Id = d.LocationId
    WHERE (@Locs IS NULL OR d.LocationId IS NULL OR d.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
      AND (@Location IS NULL OR d.Location = @Location)
    ORDER BY d.Device_Name
    OPTION (RECOMPILE);
END;
GO

-- NOCOUNT stays OFF: the C# answers "changed" from the row count.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_SetLocation
    @Id  INT,
    @Loc INT = NULL
AS
BEGIN
    UPDATE dbo.WN_HIK_Devices SET LocationId = @Loc WHERE Id = @Id;
END;
GO

-- Active attendants of a booking (or one person) with the booking window, room, current access flag (WN_AccessStatus) and
-- machine employee # (WN_HIK_PersonMap, null if never enrolled). NULL = filter not used.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_AttendantContexts_Get
    @BookingDetailId INT = NULL,
    @PersonId        INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        p.PersonId,
        ba.BookingDetailId,
        p.Name,
        p.Email,
        p.IdType,
        p.IdNumber,
        bd.StartDateTime,
        bd.EndDateTime,
        bd.SpaceCode,
        bd.SpaceName,
        bd.SpaceCategory,
        spt.SpaceTypeName,
        spt.SpaceTypeCategory,
        bd.BookingGuid,
        ISNULL(acc.IsEnabled, 1) AS IsEnabled,
        hpm.MachineID AS EmployeeNo,
        CASE WHEN EXISTS (
            SELECT 1 FROM dbo.WN_HIK_BookingAccessSuspensions sus WITH (NOLOCK)
            JOIN dbo.WN_Bookings bk WITH (NOLOCK) ON bk.Id = sus.BookingId
            WHERE bk.IdGUID = bd.BookingGuid AND sus.ResolvedAt IS NULL
              AND (sus.OverrideUntil IS NULL OR sus.OverrideUntil < CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
        ) THEN 1 ELSE 0 END AS IsSuspended
    FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
    JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ba.PersonId
    JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
    LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
    LEFT JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
    -- The booked space's type (a shared space has no room machine: enrolment uses the entrance machines). A room of a multi-room booking uses its own detail's space.
    OUTER APPLY (SELECT TOP 1 st.Name AS SpaceTypeName, sc.Label AS SpaceTypeCategory
                 FROM dbo.WN_Bookings b WITH (NOLOCK)
                 JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = COALESCE(bd.SpaceId, b.SpaceId)
                 JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = sp.SpaceTypeId
                 LEFT JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                 WHERE b.IdGUID = bd.BookingGuid) spt
    WHERE (@BookingDetailId IS NULL OR ba.BookingDetailId = @BookingDetailId)
      AND (@PersonId IS NULL OR ba.PersonId = @PersonId)
      AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
    OPTION (RECOMPILE);
END;
GO

-- Dashboard overview (read-only): [0] machine / queued-operation counts, [1] open suspensions of bookings that are still running.
-- Machines follow @Locs (a machine without a location counts for everyone); suspended bookings follow the location of their space.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_GetAccessOverview
    @Locs VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT
        (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE (@Locs IS NULL OR hd.LocationId IS NULL OR hd.LocationId IN (SELECT Id FROM @L))) AS Devices,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 1 AND (@Locs IS NULL OR hd.LocationId IS NULL OR hd.LocationId IN (SELECT Id FROM @L))) AS DevicesOnline,
        (SELECT COUNT(*) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) JOIN dbo.WN_HIK_Devices hd WITH (NOLOCK) ON hd.Id = po.device_id
          WHERE (@Locs IS NULL OR hd.LocationId IS NULL OR hd.LocationId IN (SELECT Id FROM @L))) AS PendingOps,
        (SELECT COUNT(DISTINCT po.device_id) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) JOIN dbo.WN_HIK_Devices hd WITH (NOLOCK) ON hd.Id = po.device_id
          WHERE (@Locs IS NULL OR hd.LocationId IS NULL OR hd.LocationId IN (SELECT Id FROM @L))) AS PendingOpsDevices;

    SELECT
        s.Id AS SuspensionId, s.BookingId, s.Reason, s.SuspendedAt, s.OverrideUntil,
        bd.BookingDetailId, bd.SpaceName, bd.SpaceCode, bd.SpaceCount, bd.BookingEnd,
        COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email, bd.CustomerEmail) AS Customer,
        ppl.EnrolledPeople,
        ovr.CreatedByEmail AS OverrideByEmail, ovr.Reason AS OverrideReason
    FROM dbo.WN_HIK_BookingAccessSuspensions s WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = s.BookingId
    CROSS APPLY (SELECT MIN(d.Id) AS BookingDetailId, MIN(d.SpaceName) AS SpaceName, MIN(d.SpaceCode) AS SpaceCode,
                        COUNT(*) AS SpaceCount, MAX(d.EndDateTime) AS BookingEnd,
                        MIN(d.CustomerCode) AS CustomerCode, MIN(d.CustomerEmail) AS CustomerEmail
                   FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                  WHERE d.BookingGuid = b.IdGUID AND d.IsDeleted = 0) bd
    OUTER APPLY (SELECT TOP 1 Company, FirstName, LastName, Email FROM dbo.WN_Customers WITH (NOLOCK)
                 WHERE Code = bd.CustomerCode OR Email = bd.CustomerEmail) cu
    OUTER APPLY (SELECT COUNT(DISTINCT ba.PersonId) AS EnrolledPeople
                   FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
                   JOIN dbo.WN_BookingDetails d2 WITH (NOLOCK) ON d2.Id = ba.BookingDetailId AND d2.IsDeleted = 0
                   JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
                  WHERE d2.BookingGuid = b.IdGUID
                    AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= @Today)) ppl
    OUTER APPLY (SELECT TOP 1 o.CreatedByEmail, o.Reason FROM dbo.WN_HIK_BookingAccessOverrides o WITH (NOLOCK)
                  WHERE o.SuspensionId = s.Id ORDER BY o.Id DESC) ovr
    WHERE s.ResolvedAt IS NULL
      AND ISNULL(b.IsDeleted, 0) = 0
      AND b.BookingStatusId NOT IN (3, 4, 6, 86) -- rejected / old cancelled / no show / cancelled
      AND bd.BookingDetailId IS NOT NULL
      AND bd.BookingEnd >= @Today   -- booking still running
      AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_Spaces sp WITH (NOLOCK) WHERE sp.Id = b.SpaceId AND sp.LocationId IN (SELECT Id FROM @L)))
    ORDER BY CASE WHEN s.OverrideUntil >= @Today THEN 1 ELSE 0 END, ppl.EnrolledPeople DESC, s.SuspendedAt DESC
    OPTION (RECOMPILE);
END;
GO

-- Location-bound callers: machines of their locations (+ unassigned), scans on those machines, members / grants with access on those machines.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_GetAccessStats
    @Locs VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Today DATETIME2(0) = CAST(CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) AS DATETIME2(0));
    DECLARE @Tomorrow DATETIME2(0) = DATEADD(day, 1, @Today);
    DECLARE @Yesterday DATETIME2(0) = DATEADD(day, -1, @Today);
    DECLARE @Dev TABLE (Id INT PRIMARY KEY);   -- the caller's machines (+ unassigned); filled only for a location-bound caller
    IF @Locs IS NOT NULL
        INSERT INTO @Dev (Id) SELECT hdx.Id FROM dbo.WN_HIK_Devices hdx WITH (NOLOCK)
         WHERE hdx.LocationId IS NULL OR hdx.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ','));
    SELECT
        (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE (@Locs IS NULL OR hd.Id IN (SELECT Id FROM @Dev))) AS devices,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Devices hd WITH (NOLOCK) WHERE hd.Online = 1 AND (@Locs IS NULL OR hd.Id IN (SELECT Id FROM @Dev))) AS devicesOnline,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.status = 'active'
            AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_HIK_AccessGrants gx WITH (NOLOCK) WHERE gx.employee_id = em.id AND gx.device_id IN (SELECT Id FROM @Dev)))) AS activeMembers,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.status = 'expired'
            AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_HIK_AccessGrants gx WITH (NOLOCK) WHERE gx.employee_id = em.id AND gx.device_id IN (SELECT Id FROM @Dev)))) AS expiredMembers,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Employees em WITH (NOLOCK) WHERE em.kind = 'card'
            AND (@Locs IS NULL OR EXISTS (SELECT 1 FROM dbo.WN_HIK_AccessGrants gx WITH (NOLOCK) WHERE gx.employee_id = em.id AND gx.device_id IN (SELECT Id FROM @Dev)))) AS cards,
        (SELECT COUNT(*) FROM dbo.WN_HIK_AccessGrants WITH (NOLOCK) WHERE sync_state IN ('pending', 'error', 'removing') AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))) AS pendingSync,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Events WITH (NOLOCK) WHERE event_time >= @Today AND event_time < @Tomorrow AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))) AS todayScans,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Events WITH (NOLOCK) WHERE event_time >= @Yesterday AND event_time < @Today AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))) AS yesterdayScans,
        (SELECT COUNT(DISTINCT employee_no) FROM dbo.WN_HIK_Events WITH (NOLOCK)
            WHERE event_time >= @Today AND event_time < @Tomorrow AND employee_no IS NOT NULL AND employee_no <> '' AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))) AS uniqueToday,
        (SELECT COUNT(*) FROM dbo.WN_HIK_Events e WITH (NOLOCK)
            LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
            WHERE e.event_time >= @Today AND e.event_time < @Tomorrow AND (@Locs IS NULL OR e.device_id IN (SELECT Id FROM @Dev))
              AND COALESCE(CAST(ec.Is_denied AS INT), CASE WHEN e.access_event IN (9, 23, 39, 76, 112) THEN 1 ELSE 0 END) = 1) AS deniedToday
    OPTION (RECOMPILE);
END;
GO

-- Scans, newest first. NULL = filter not used; @Emp wins over @Name.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Events_GetList
    @Limit    INT,
    @From     DATETIME2      = NULL,
    @To       DATETIME2      = NULL,
    @DeviceId INT            = NULL,
    @Emp      NVARCHAR(32)   = NULL,
    @Name     NVARCHAR(128)  = NULL,
    @Locs     VARCHAR(MAX)   = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Limit)
        e.id,
        e.device_id,
        e.device_name,
        e.employee_no,
        e.name,
        e.card_no,
        e.access_event,
        e.event_time,
        COALESCE(ec.Label, e.access_event_details) AS label,
        COALESCE(CAST(ec.Is_denied AS INT), CASE WHEN e.access_event IN (9, 23, 39, 76, 112) THEN 1 ELSE 0 END) AS is_denied
    FROM dbo.WN_HIK_Events e WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
    WHERE (@From IS NULL OR e.event_time >= @From)
      AND (@To IS NULL OR e.event_time < @To)
      AND (@DeviceId IS NULL OR e.device_id = @DeviceId)
      AND (@Locs IS NULL OR e.device_id IN (SELECT hdx.Id FROM dbo.WN_HIK_Devices hdx WITH (NOLOCK)
                                             WHERE hdx.LocationId IS NULL OR hdx.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ','))))
      AND ((@Emp IS NULL AND @Name IS NULL)
           OR (@Emp IS NOT NULL AND e.employee_no = @Emp)
           OR (@Emp IS NULL AND e.name = @Name))
    ORDER BY e.event_time DESC, e.id DESC
    OPTION (RECOMPILE);
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_HIK_GetExpiring
    @Days INT,
    @Locs VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT e.employee_no, e.name, e.valid_end, d.Device_Name AS device
    FROM dbo.WN_HIK_Employees e WITH (NOLOCK)
    JOIN dbo.WN_HIK_AccessGrants g WITH (NOLOCK) ON g.employee_id = e.id
    JOIN dbo.WN_HIK_Devices d WITH (NOLOCK) ON d.Id = g.device_id
    WHERE e.valid_end IS NOT NULL AND e.valid_end <= DATEADD(day, @Days, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)))
      AND (@Locs IS NULL OR d.LocationId IS NULL OR d.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
    ORDER BY e.valid_end ASC
    OPTION (RECOMPILE);
END;
GO

-- Result sets: [0] hourly, [1] doors, [2] top users, [3] totals + method split, [4] daily. Range is [from, to) on the terminal's local event_time.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_GetAccessAnalytics
    @From DATETIME2,
    @To   DATETIME2,
    @Locs VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Dev TABLE (Id INT PRIMARY KEY);
    IF @Locs IS NOT NULL
        INSERT INTO @Dev (Id) SELECT hdx.Id FROM dbo.WN_HIK_Devices hdx WITH (NOLOCK)
         WHERE hdx.LocationId IS NULL OR hdx.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ','));

    SELECT DATEPART(hour, event_time) AS hr, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE event_time >= @From AND event_time < @To AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
    GROUP BY DATEPART(hour, event_time)
    OPTION (RECOMPILE);

    SELECT device_name AS name, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE event_time >= @From AND event_time < @To AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev)) AND device_name IS NOT NULL
    GROUP BY device_name
    ORDER BY cnt DESC
    OPTION (RECOMPILE);

    SELECT TOP 10 employee_no, name, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE event_time >= @From AND event_time < @To AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
      AND ((employee_no IS NOT NULL AND employee_no <> '') OR (name IS NOT NULL AND name <> ''))
    GROUP BY employee_no, name
    ORDER BY cnt DESC
    OPTION (RECOMPILE);

    SELECT
        COUNT(*) AS total,
        COUNT(DISTINCT NULLIF(e.employee_no, '')) AS uniquePeople,
        SUM(CASE WHEN COALESCE(CAST(ec.Is_denied AS INT), CASE WHEN e.access_event IN (9, 23, 39, 76, 112) THEN 1 ELSE 0 END) = 1 THEN 1 ELSE 0 END) AS denied,
        SUM(CASE WHEN e.access_event IN (38, 39) THEN 1 ELSE 0 END) AS fingerprint,
        SUM(CASE WHEN e.access_event IN (75, 76, 104) THEN 1 ELSE 0 END) AS face,
        SUM(CASE WHEN e.access_event NOT IN (38, 39, 75, 76, 104) AND NULLIF(e.card_no, '') IS NOT NULL THEN 1 ELSE 0 END) AS card,
        SUM(CASE WHEN NULLIF(e.card_no, '') IS NULL AND (e.access_event BETWEEN 21 AND 26 OR e.access_event = 31) THEN 1 ELSE 0 END) AS door
    FROM dbo.WN_HIK_Events e WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_EventCategories ec WITH (NOLOCK) ON ec.Code = e.access_event
    WHERE e.event_time >= @From AND e.event_time < @To AND (@Locs IS NULL OR e.device_id IN (SELECT Id FROM @Dev))
    OPTION (RECOMPILE);

    SELECT CAST(event_time AS DATE) AS d, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE event_time >= @From AND event_time < @To AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
    GROUP BY CAST(event_time AS DATE)
    ORDER BY d
    OPTION (RECOMPILE);
END;
GO

-- Result sets: [0] profile (WN_HIK_Employees + WN_HIK_Users), [1] doors, [2] hourly, [3] range totals, [4] all-time total.
-- The person is matched by employee # when given, otherwise by name.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_GetUserAnalytics
    @Emp  NVARCHAR(32)  = NULL,
    @Name NVARCHAR(128) = NULL,
    @From DATETIME2,
    @To   DATETIME2,
    @Locs VARCHAR(MAX)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Dev TABLE (Id INT PRIMARY KEY);
    IF @Locs IS NOT NULL
        INSERT INTO @Dev (Id) SELECT hdx.Id FROM dbo.WN_HIK_Devices hdx WITH (NOLOCK)
         WHERE hdx.LocationId IS NULL OR hdx.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ','));

    SELECT
        COALESCE(u.employee_no, emp.employee_no) AS employee_no,
        COALESCE(u.name, emp.name) AS name,
        emp.card_no, emp.status, emp.valid_end, u.room
    FROM (SELECT 1 AS x) one
    OUTER APPLY (SELECT TOP 1 employee_no, name, room FROM dbo.WN_HIK_Users WITH (NOLOCK) WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name))) u
    OUTER APPLY (SELECT TOP 1 employee_no, name, card_no, status, valid_end
                 FROM dbo.WN_HIK_Employees WITH (NOLOCK) WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name))
                 ORDER BY valid_end DESC) emp;

    SELECT device_name AS name, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name)) AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
      AND event_time >= @From AND event_time < @To AND device_name IS NOT NULL
    GROUP BY device_name
    ORDER BY cnt DESC
    OPTION (RECOMPILE);

    SELECT DATEPART(hour, event_time) AS hr, COUNT(*) AS cnt
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name)) AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
      AND event_time >= @From AND event_time < @To
    GROUP BY DATEPART(hour, event_time)
    OPTION (RECOMPILE);

    SELECT COUNT(*) AS total, MIN(event_time) AS firstScan, MAX(event_time) AS lastScan,
           MAX(NULLIF(card_no, '')) AS cardNo
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name)) AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
      AND event_time >= @From AND event_time < @To
    OPTION (RECOMPILE);

    SELECT COUNT(*) AS total
    FROM dbo.WN_HIK_Events WITH (NOLOCK)
    WHERE ((@Emp IS NOT NULL AND employee_no = @Emp) OR (@Emp IS NULL AND name = @Name)) AND (@Locs IS NULL OR device_id IN (SELECT Id FROM @Dev))
    OPTION (RECOMPILE);
END;
GO

-- Challans of the booking behind a booked space - read only. Result sets: [0] booking (Id, ChallanNumber, ValidityDate),
-- [1] invoices (void = 5 excluded; by booking through WN_vw_InvoiceBookings, CMB_02), [2] booking challans (WN_Challans + amounts
-- from WN_vw_BookingSummary + voucher status from WN_Payments).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetChallansByDetail
    @BookingDetailId INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @BookingId INT = (
        SELECT TOP 1 b.Id
        FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
        JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
        WHERE bd.Id = @BookingDetailId);

    SELECT b.Id AS BookingId, b.ChallanNumber, b.ValidityDate
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    WHERE b.Id = @BookingId;

    SELECT i.Id, i.InvoiceNumber, i.InvoiceTypeId, i.IssuedOn, i.DueOn,
           i.BillingPeriodStart, i.BillingPeriodEnd,
           ISNULL(i.GrandTotal, 0) AS GrandTotal, ISNULL(i.PaidTotal, 0) AS PaidTotal, i.StatusId
    FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
    WHERE i.BookingId = @BookingId AND ISNULL(i.StatusId, 0) <> 5
      AND ISNULL(i.StatusId, 0) <> 40
      AND ISNULL(i.StatusId, 0) NOT IN (SELECT Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) IN ('Cancelled', 'Delete', 'Deleted'))
    ORDER BY i.IssuedOn DESC, i.Id DESC;

    SELECT c.Id, c.ChallanNumber, c.IssuedOn, c.ValidUntil, c.StatusId AS ChallanStatusId,
           (SELECT bk.ValidityDate FROM dbo.WN_Bookings bk WITH (NOLOCK) WHERE bk.Id = c.BookingId) AS BookingValidityDate,
           v.CurrentCycleAmount, v.TotalContractAmount, v.TotalPaidAmount, v.BalanceLeft,
           p.StatusId AS PaymentStatusId, p.Amount AS VoucherAmount
    FROM dbo.WN_Challans c WITH (NOLOCK)
    LEFT JOIN dbo.WN_vw_BookingSummary v WITH (NOLOCK) ON v.BookingId = c.BookingId
    OUTER APPLY (SELECT TOP 1 pay.StatusId, pay.Amount
                 FROM dbo.WN_Payments pay WITH (NOLOCK)
                 WHERE pay.TransactionRef = c.ChallanNumber -- the challan's own voucher only
                 ORDER BY pay.Id DESC) p
    WHERE c.BookingId = @BookingId
    ORDER BY c.CreatedOn DESC, c.Id DESC;
END;
GO
