-- CHK_06: read-only look at "Yasir - Room 318: booking shows WorkNest instead of the customer's name".
-- The name on a booking comes from WN_Bookings.UserId (WN_Users.Name) or WN_Bookings.CustomerCode (WN_Customers).
-- "WorkNest" usually means one of: UserId points to a staff / company user, CustomerCode is NULL or points to an
-- internal customer, or the room sits in a multi-room booking of another customer.
-- Changes nothing: SELECTs only.

DECLARE @Name NVARCHAR(100) = N'%Yasir%';
DECLARE @Room NVARCHAR(50)  = N'%318%';

-- 1. Customers / users that match the name
SELECT 'Customer' AS Src, c.Id, c.Code, c.FirstName, c.LastName, c.Company, c.Email, c.UserId, c.IsActive
FROM dbo.WN_Customers c WITH (NOLOCK)
WHERE c.FirstName LIKE @Name OR c.LastName LIKE @Name OR c.Company LIKE @Name;

SELECT 'User' AS Src, u.Id, u.Name, u.UserName, u.Email, u.RoleId, u.CompanyId, u.IsActive
FROM dbo.WN_Users u WITH (NOLOCK)
WHERE u.Name LIKE @Name OR u.UserName LIKE @Name;

-- 2. Every user / customer whose name is "WorkNest" (the name that shows by mistake)
SELECT 'User' AS Src, u.Id, u.Name, u.UserName, u.Email, u.RoleId, u.IsActive
FROM dbo.WN_Users u WITH (NOLOCK)
WHERE u.Name LIKE N'%WorkNest%' OR u.UserName LIKE N'%WorkNest%';

SELECT 'Customer' AS Src, c.Id, c.Code, c.FirstName, c.LastName, c.Company, c.Email, c.UserId
FROM dbo.WN_Customers c WITH (NOLOCK)
WHERE c.FirstName LIKE N'%WorkNest%' OR c.LastName LIKE N'%WorkNest%' OR c.Company LIKE N'%WorkNest%';

-- 3. Room 318 spaces (more than one = check which one the booking uses)
SELECT s.Id, s.Code, s.Name, s.LocationId, l.Name AS LocationName, s.FloorId, s.IsActive
FROM dbo.WN_Spaces s WITH (NOLOCK)
LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
WHERE s.Name LIKE @Room OR s.Code LIKE @Room;

-- 4. Bookings on 318 (main SpaceId or a room row) with every name source side by side
SELECT DISTINCT b.Id AS BookingId, b.BookingStatusId, b.IsDeleted, b.StartOn, b.EndOn,
       b.UserId, u.Name AS UserName, u.Email AS UserEmail, u.RoleId AS UserRoleId,
       b.CustomerCode, c.Id AS CustomerId, c.FirstName + ISNULL(' ' + c.LastName, '') AS CustomerName, c.Company,
       c.UserId AS CustomerUserId,
       CASE WHEN c.UserId IS NOT NULL AND c.UserId <> b.UserId THEN 1 ELSE 0 END AS UserIdMismatch,
       CASE WHEN b.CustomerCode IS NULL THEN 1 ELSE 0 END                         AS NoCustomerCode,
       b.CreatedById, cu.Name AS CreatedByName,
       b.SpaceId AS MainSpaceId, ms.Name AS MainSpaceName,
       b.TransferredFromBookingId, b.TransferredToBookingId
FROM dbo.WN_Bookings b WITH (NOLOCK)
LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
LEFT JOIN dbo.WN_Users cu WITH (NOLOCK) ON cu.Id = b.CreatedById
LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Code = b.CustomerCode
LEFT JOIN dbo.WN_Spaces ms WITH (NOLOCK) ON ms.Id = b.SpaceId
WHERE b.Id IN (SELECT br.BookingId
               FROM dbo.WN_BookingRooms(NULL) br
               JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = br.SpaceId
               WHERE s.Name LIKE @Room OR s.Code LIKE @Room)
ORDER BY b.Id;

-- 5. Detail rows of those bookings: CustomerName / CustomerCode saved at booking time
SELECT d.Id, b.Id AS BookingId, d.SpaceId, s.Name AS SpaceName, d.CustomerCode, d.CustomerName, d.CustomerEmail,
       d.FeeType, d.IsDeleted, d.CreatedOn, d.CreatedBy
FROM dbo.WN_BookingDetails d WITH (NOLOCK)
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = d.SpaceId
WHERE b.Id IN (SELECT br.BookingId
               FROM dbo.WN_BookingRooms(NULL) br
               JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = br.SpaceId
               WHERE sp.Name LIKE @Room OR sp.Code LIKE @Room)
ORDER BY b.Id, d.Id;

-- 6. Bookings of Yasir anywhere (maybe his booking is on another room, or 318 is under someone else)
SELECT b.Id AS BookingId, b.CustomerCode, b.UserId, b.SpaceId, s.Name AS SpaceName, b.BookingStatusId, b.IsDeleted, b.StartOn, b.EndOn
FROM dbo.WN_Bookings b WITH (NOLOCK)
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
WHERE b.CustomerCode IN (SELECT Code FROM dbo.WN_Customers WITH (NOLOCK) WHERE FirstName LIKE @Name OR LastName LIKE @Name OR Company LIKE @Name)
   OR b.UserId IN (SELECT Id FROM dbo.WN_Users WITH (NOLOCK) WHERE Name LIKE @Name)
   OR b.UserId IN (SELECT UserId FROM dbo.WN_Customers WITH (NOLOCK) WHERE FirstName LIKE @Name OR LastName LIKE @Name)
ORDER BY b.Id;

-- 7. Quotation the 318 booking came from (customer on the quote vs on the booking)
IF COL_LENGTH(N'dbo.WN_Quotations', N'BookingId') IS NOT NULL
    EXEC (N'
    SELECT q.*
    FROM dbo.WN_Quotations q WITH (NOLOCK)
    WHERE q.BookingId IN (SELECT br.BookingId FROM dbo.WN_BookingRooms(NULL) br
                          JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = br.SpaceId
                          WHERE s.Name LIKE N''%318%'' OR s.Code LIKE N''%318%'');');

-- 8. Audit trail on those bookings (customer changes, transfers)
SELECT a.*
FROM dbo.WN_AuditLog a WITH (NOLOCK)
WHERE a.EntityName LIKE N'%Booking%'
  AND a.RecordId IN (SELECT CAST(br.BookingId AS NVARCHAR(64)) FROM dbo.WN_BookingRooms(NULL) br
                     JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = br.SpaceId
                     WHERE s.Name LIKE @Room OR s.Code LIKE @Room)
ORDER BY a.ChangedAt DESC;
