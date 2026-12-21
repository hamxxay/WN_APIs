-- =====================================================================================================================
-- SQLMOVE_05: batch 5 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- door-device (HIK), mobile-access and UniFi reads of DbRepository.cs. 14 new procedures, each holding the SQL text the C#
-- sends today, unchanged in meaning:
--   dbo.WN_HIK_Devices_GetCachedRosters           <- GetHikDeviceSnapshotsAsync, 1st query  (@Location NULL = all machines)
--   dbo.WN_HIK_Devices_GetGrantRosters            <- GetHikDeviceSnapshotsAsync, 2nd query  (@Location NULL = all machines)
--   dbo.WN_MobileAccessVerifications_GetLatest    <- GetMobileAccessVerificationsDbAsync    (@PersonIds "1,2,3")
--   dbo.WN_HIK_Users_GetCnicMap                   <- GetHikCnicMapAsync
--   dbo.WN_HIK_PersonMap_GetBookedRooms           <- GetHikBookedRoomsDbAsync
--   dbo.WN_HIK_Users_GetTagMap                    <- GetHikStaffTagMapDbAsync
--   dbo.WN_HIK_Employees_GetMaxNumber             <- GetNextHikEmployeeNoAsync
--   dbo.WN_HIK_PendingOps_GetDeviceIdsByEmployee  <- GetHikPendingOpDeviceIdsForEmployeeDbAsync
--   dbo.WN_HIK_Devices_GetConnections             <- GetHikDeviceConnectionsDbAsync         (@DeviceIds "1,2,3")
--   dbo.WN_HIK_PendingOps_GetLatestPayload        <- GetHikPendingOpPayloadDbAsync
--   dbo.WN_HIK_Users_GetStaff                     <- GetHikStaffDbAsync                     (@Emp NULL = all staff)
--   dbo.WN_HIK_Devices_GetEntranceIds             <- GetHikEntranceDeviceIdsDbAsync
--   dbo.WN_UNIFI_History_GetSince                 <- GetUnifiHistoryDbAsync
--   dbo.WN_UNIFI_Settings_GetValue                <- GetUnifiSettingDbAsync
-- Existing procedures checked and not reused (plan, phase 4, rule 2), because their rows or columns differ:
--   WN_HIK_DevCache_GetSnapshots (no machine join, skips empty caches), WN_HIK_PendingOps_GetGrantDeviceIds (only op 'grant'),
--   WN_HIK_Employee_NextNumber (returns the next number, ignores numbers under 1000), WN_HIK_Sync_UserMeta_Get (other filter),
--   WN_HIK_Sync_Devices_Get (other columns and order).
-- Not moved (rule 8: their SQL depends on an "is the script installed" check):
--   GetHikDevicesAsync (DeviceLocationSql.HasColumnAsync), GetHikAttendantContextsDbAsync (room columns).
-- A missing table (WN_MobileAccessVerifications, WN_UNIFI_Settings) still raises error 208 when the procedure runs, so the
-- C# fallbacks that catch 208 keep working.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_05_hik_unifi.json.
--
-- RUN ORDER: after SQLMOVE_04, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 14 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- The machines' cached user lists. @Location NULL = every machine (the C# leaves the filter out).
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_GetCachedRosters
    @Location NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT d.Id, dc.Users_snapshot
    FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_DevCache dc WITH (NOLOCK) ON dc.Device_id = d.Id
    WHERE (@Location IS NULL OR d.Location = @Location)
    ORDER BY d.Id
    OPTION (RECOMPILE);
END;
GO
-- The access grants per machine, used when no machine has a cached list. @Location NULL = every machine.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_GetGrantRosters
    @Location NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        d.Id AS device_id,
        e.employee_no,
        e.name,
        e.card_no,
        e.valid_begin,
        e.valid_end,
        e.status,
        e.kind
    FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_AccessGrants g WITH (NOLOCK) ON g.device_id = d.Id
    LEFT JOIN dbo.WN_HIK_Employees e WITH (NOLOCK) ON e.id = g.employee_id
    WHERE (@Location IS NULL OR d.Location = @Location)
    ORDER BY d.Id, e.employee_no
    OPTION (RECOMPILE);
END;
GO
-- Newest mobile-access verification per person. @PersonIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_MobileAccessVerifications_GetLatest
    @PersonIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@PersonIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT PersonId, AccountEmail, VerifiedAt, ExpiresAt, LastUnlockAt, UnlockCount
      FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY PersonId ORDER BY VerifiedAt DESC) rn
              FROM dbo.WN_MobileAccessVerifications WITH (NOLOCK)
             WHERE PersonId IN (SELECT Id FROM @Ids)) x
     WHERE rn = 1;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_GetCnicMap
AS
BEGIN
    SET NOCOUNT ON;
    SELECT employee_no, name, cnic
    FROM dbo.WN_HIK_Users WITH (NOLOCK)
    WHERE employee_no IS NOT NULL AND cnic IS NOT NULL AND cnic <> '';
END;
GO
-- Machine users with a running room booking (assignment not ended before today, Pakistan time).
CREATE OR ALTER PROCEDURE dbo.WN_HIK_PersonMap_GetBookedRooms
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT
        hpm.MachineID AS employee_no,
        ISNULL(bd.SpaceName, N'') AS space,
        bd.SpaceCode AS space_code,
        bd.EndDateTime AS booking_end,
        COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email, bd.CustomerEmail) AS customer
    FROM dbo.WN_HIK_PersonMap hpm WITH (NOLOCK)
    JOIN dbo.WN_BookingAttendants ba WITH (NOLOCK) ON ba.PersonId = hpm.PersonId
    JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId AND bd.IsDeleted = 0
    OUTER APPLY (SELECT TOP 1 Company, FirstName, LastName, Email FROM dbo.WN_Customers WITH (NOLOCK)
                 WHERE Code = bd.CustomerCode OR Email = bd.CustomerEmail) cu
    WHERE ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_GetTagMap
AS
BEGIN
    SET NOCOUNT ON;
    SELECT u.employee_no, t.Name
    FROM dbo.WN_HIK_Users u WITH (NOLOCK)
    JOIN dbo.WN_HIK_Tags t WITH (NOLOCK) ON t.Id = u.tag_id;
END;
GO
-- The highest numeric employee number under 8500 (the C# adds 1, or starts at 1000). The column has no name, as before.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Employees_GetMaxNumber
AS
BEGIN
    SET NOCOUNT ON;
    SELECT MAX(n) FROM (
        SELECT TRY_CAST(employee_no AS INT) AS n FROM dbo.WN_HIK_Employees WITH (NOLOCK)
    ) t WHERE n IS NOT NULL AND n < 8500;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_PendingOps_GetDeviceIdsByEmployee
    @Emp NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DISTINCT device_id FROM dbo.WN_HIK_PendingOps WITH (NOLOCK) WHERE employee_no = @Emp;
END;
GO
-- Connection details of the given machines. @DeviceIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_GetConnections
    @DeviceIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@DeviceIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT Id, Device_Name, Host, Host2, Port, Use_https, Username, Password, Online, Code
    FROM dbo.WN_HIK_Devices WITH (NOLOCK)
    WHERE Id IN (SELECT Id FROM @Ids);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_PendingOps_GetLatestPayload
    @DeviceId INT,
    @Op NVARCHAR(MAX),
    @Emp NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 payload FROM dbo.WN_HIK_PendingOps WITH (NOLOCK)
    WHERE device_id = @DeviceId AND op = @Op AND ISNULL(employee_no, '') = @Emp
    ORDER BY id DESC;
END;
GO
-- Tagged staff on the machines with their queued operations. @Emp NULL = all staff.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_GetStaff
    @Emp NVARCHAR(32) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT u.employee_no, u.name, u.cnic, u.tag_id, t.Name AS tag,
           (SELECT COUNT(1) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) WHERE po.employee_no = u.employee_no) AS pending_ops
    FROM dbo.WN_HIK_Users u WITH (NOLOCK)
    LEFT JOIN dbo.WN_HIK_Tags t WITH (NOLOCK) ON t.Id = u.tag_id
    WHERE u.tag_id IS NOT NULL AND (@Emp IS NULL OR u.employee_no = @Emp)
    ORDER BY u.name
    OPTION (RECOMPILE);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Devices_GetEntranceIds
AS
BEGIN
    SET NOCOUNT ON;
    SELECT d.Id
    FROM dbo.WN_HIK_Devices d WITH (NOLOCK)
    JOIN dbo.WN_HIK_Groups g WITH (NOLOCK) ON g.Id = d.Group_id
    WHERE g.Name LIKE N'Entrance%';
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_UNIFI_History_GetSince
    @Days INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT SampledAt, Wifi, Wired, Guest, Online, Offline, SitesJson
    FROM dbo.WN_UNIFI_History WITH (NOLOCK)
    WHERE SampledAt >= DATEADD(DAY, -@Days, SYSUTCDATETIME())
    ORDER BY SampledAt;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_UNIFI_Settings_GetValue
    @Key NVARCHAR(50)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT SettingValue FROM dbo.WN_UNIFI_Settings WITH (NOLOCK) WHERE SettingKey = @Key;
END;
GO

-- After: the 14 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_HIK_Devices_GetCachedRosters', N'WN_HIK_Devices_GetGrantRosters', N'WN_MobileAccessVerifications_GetLatest',
               N'WN_HIK_Users_GetCnicMap', N'WN_HIK_PersonMap_GetBookedRooms', N'WN_HIK_Users_GetTagMap',
               N'WN_HIK_Employees_GetMaxNumber', N'WN_HIK_PendingOps_GetDeviceIdsByEmployee', N'WN_HIK_Devices_GetConnections',
               N'WN_HIK_PendingOps_GetLatestPayload', N'WN_HIK_Users_GetStaff', N'WN_HIK_Devices_GetEntranceIds',
               N'WN_UNIFI_History_GetSince', N'WN_UNIFI_Settings_GetValue')
ORDER BY name;
