-- CHK_05: read-only look at "Room 311 - selecting Room 311 to send a notice selects another room".
-- Two suspects:
--   A. Room 311 is a room of a multi-room booking. Such rooms live in WN_BookingDetails.SpaceId, but WN_Bookings.SpaceId
--      holds only the first room. Anything that reads WN_Bookings.SpaceId (notice screens, WN_NoticePeriods_Submit's
--      SpaceName, WN_Announcements_Create scope 'Space') shows / targets the other room.
--   B. Two spaces are named or coded "311" (different location or floor), and the screen picks the wrong Id.
-- Changes nothing: SELECTs only.

DECLARE @Room NVARCHAR(50) = N'%311%';

-- 1. Spaces that look like 311. More than one row = suspect B.
SELECT s.Id, s.Code, s.Name, s.LocationId, l.Name AS LocationName, s.FloorId, s.SpaceTypeId, s.Capacity, s.IsActive, s.Status
FROM dbo.WN_Spaces s WITH (NOLOCK)
LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
WHERE s.Name LIKE @Room OR s.Code LIKE @Room;

IF OBJECT_ID('tempdb..#Sp') IS NOT NULL DROP TABLE #Sp;
SELECT s.Id INTO #Sp FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Name LIKE @Room OR s.Code LIKE @Room;

-- 2. Bookings that hold 311, by either path. MainSpaceName <> 311 = suspect A.
SELECT 'Main SpaceId' AS FoundBy, b.Id AS BookingId, b.CustomerCode, b.UserId, u.Name AS UserName,
       b.SpaceId AS MainSpaceId, ms.Name AS MainSpaceName, NULL AS DetailId, NULL AS DetailSpaceName,
       b.BookingStatusId, b.IsDeleted, b.StartOn, b.EndOn
FROM dbo.WN_Bookings b WITH (NOLOCK)
LEFT JOIN dbo.WN_Spaces ms WITH (NOLOCK) ON ms.Id = b.SpaceId
LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
WHERE b.SpaceId IN (SELECT Id FROM #Sp)
UNION ALL
SELECT 'Room row (multi-room)', b.Id, b.CustomerCode, b.UserId, u.Name,
       b.SpaceId, ms.Name, d.Id, ds.Name,
       b.BookingStatusId, b.IsDeleted, b.StartOn, b.EndOn
FROM dbo.WN_BookingDetails d WITH (NOLOCK)
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
LEFT JOIN dbo.WN_Spaces ms WITH (NOLOCK) ON ms.Id = b.SpaceId
LEFT JOIN dbo.WN_Spaces ds WITH (NOLOCK) ON ds.Id = d.SpaceId
LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
WHERE d.SpaceId IN (SELECT Id FROM #Sp) AND d.IsDeleted = 0
ORDER BY BookingId;

-- 3. All rooms of those bookings, as the shared room function lists them
SELECT br.*, s.Name AS SpaceName
FROM dbo.WN_BookingRooms(NULL) br
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = br.SpaceId
WHERE br.BookingId IN (SELECT BookingId FROM dbo.WN_BookingRooms(NULL) WHERE SpaceId IN (SELECT Id FROM #Sp))
ORDER BY br.BookingId, br.BookingDetailId;

-- 4. Notice periods on those bookings: SpaceName here is what the notice screen shows (from WN_Bookings.SpaceId)
SELECT np.Id, np.BookingId, np.CustomerId, np.CustomerCode, np.Source, np.Status, np.NoticeDate, np.ExitDate,
       b.SpaceId AS MainSpaceId, s.Name AS SpaceNameShown, np.CreatedOn
FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = np.BookingId
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
WHERE np.BookingId IN (SELECT BookingId FROM dbo.WN_BookingRooms(NULL) WHERE SpaceId IN (SELECT Id FROM #Sp))
ORDER BY np.Id DESC;

-- 5. Recent announcements (notices) sent to a single space: which SpaceId was saved, and to whom it went
SELECT TOP 30 a.Id, a.Title, a.TargetScope, a.SpaceId, s.Name AS SpaceName, a.LocationId, a.Status, a.CreatedAt,
       (SELECT COUNT(DISTINCT r.UserId) FROM dbo.WN_AnnouncementRecipient r WITH (NOLOCK) WHERE r.AnnouncementId = a.Id) AS Recipients
FROM dbo.WN_Announcement a WITH (NOLOCK)
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = a.SpaceId
WHERE a.TargetScope = 'Space'
ORDER BY a.CreatedAt DESC;

-- 6. Who a 'Space' notice for 311 reaches today (live WN_Announcements_Create text decides; compare both lists)
--    6a. Main SpaceId only (old rule)
SELECT DISTINCT 'Main SpaceId only' AS Rule_, sp.Id AS SpaceId, u.Id AS UserId, u.Name, u.Email
FROM #Sp sp
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.SpaceId = sp.Id AND ISNULL(b.IsDeleted, 0) = 0
JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId AND u.IsActive = 1;
--    6b. Every room of every booking (multi-room aware)
SELECT DISTINCT 'All room rows' AS Rule_, sp.Id AS SpaceId, u.Id AS UserId, u.Name, u.Email
FROM #Sp sp
JOIN dbo.WN_BookingRooms(NULL) br ON br.SpaceId = sp.Id AND br.IsActive = 1
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = br.BookingId AND ISNULL(b.IsDeleted, 0) = 0
JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId AND u.IsActive = 1;

-- 7. Live text of the procs involved (check which rule they use)
SELECT OBJECT_NAME(m.object_id) AS ProcName,
       CASE WHEN m.definition LIKE '%WN_BookingRooms%' THEN 1 ELSE 0 END AS UsesBookingRooms,
       CASE WHEN m.definition LIKE '%b.SpaceId%' THEN 1 ELSE 0 END       AS UsesMainSpaceId
FROM sys.sql_modules m
WHERE OBJECT_NAME(m.object_id) IN (N'WN_Announcements_Create', N'WN_NoticePeriods_Submit',
                                   N'WN_NoticePeriods_GetStaffList', N'WN_NoticePeriods_GetCustomerList');

DROP TABLE #Sp;
