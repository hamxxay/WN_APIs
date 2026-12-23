-- CHK_04: read-only look at "Arsalan - Seat 1: invoice is not showing".
-- Finds the customer, the Seat 1 booking(s) and every invoice that could belong to them, then shows why an invoice
-- would not appear: no invoice at all, schedule row never billed, invoice deleted/cancelled, not approved,
-- or invoice saved under a different UserId / CustomerCode / BookingId than the booking.
-- Changes nothing: SELECTs only. Edit the two search words if the names differ.

DECLARE @Name  NVARCHAR(100) = N'%Arsalan%';
DECLARE @Space NVARCHAR(100) = N'%Seat%1%';

-- 1. Customers and users that match the name
SELECT 'Customer' AS Src, c.Id, c.Code, c.FirstName, c.LastName, c.Company, c.Email, c.UserId, c.IsActive
FROM dbo.WN_Customers c WITH (NOLOCK)
WHERE c.FirstName LIKE @Name OR c.LastName LIKE @Name OR c.Company LIKE @Name;

SELECT 'User' AS Src, u.Id, u.Name, u.UserName, u.Email, u.RoleId, u.IsActive
FROM dbo.WN_Users u WITH (NOLOCK)
WHERE u.Name LIKE @Name OR u.UserName LIKE @Name;

-- 2. Spaces that look like "Seat 1" (watch for the same name at two locations / floors)
SELECT s.Id, s.Code, s.Name, s.LocationId, l.Name AS LocationName, s.FloorId, s.SpaceTypeId, s.IsActive
FROM dbo.WN_Spaces s WITH (NOLOCK)
LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
WHERE s.Name LIKE @Space OR s.Code LIKE @Space;

-- 3. Bookings of the customer, or on a Seat 1 space (main SpaceId or a room row of a multi-room booking)
IF OBJECT_ID('tempdb..#Bk') IS NOT NULL DROP TABLE #Bk;
SELECT DISTINCT b.Id
INTO #Bk
FROM dbo.WN_Bookings b WITH (NOLOCK)
LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Code = b.CustomerCode
LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
WHERE c.FirstName LIKE @Name OR c.LastName LIKE @Name OR c.Company LIKE @Name
   OR u.Name LIKE @Name
   OR ((s.Name LIKE @Space OR s.Code LIKE @Space)
       AND (c.FirstName LIKE @Name OR c.LastName LIKE @Name OR u.Name LIKE @Name))
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
              JOIN dbo.WN_Spaces ds WITH (NOLOCK) ON ds.Id = d.SpaceId
              WHERE d.BookingGuid = b.IdGUID AND d.IsDeleted = 0
                AND (ds.Name LIKE @Space OR ds.Code LIKE @Space)
                AND (d.CustomerName LIKE @Name OR c.FirstName LIKE @Name OR u.Name LIKE @Name));

SELECT b.Id, b.CustomerCode, b.UserId, u.Name AS UserName, c.FirstName + ISNULL(' ' + c.LastName, '') AS CustomerName,
       b.SpaceId, s.Name AS SpaceName, b.BookingStatusId, bs.Label AS BookingStatus, b.IsDeleted,
       b.StartOn, b.EndOn, b.OfferingType, b.BillingPeriodMonths, b.NextBillingDate, b.MonthlyRent,
       b.TransferredFromBookingId, b.TransferredToBookingId, b.CreatedOn
FROM dbo.WN_Bookings b WITH (NOLOCK)
JOIN #Bk k ON k.Id = b.Id
LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Code = b.CustomerCode
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
ORDER BY b.Id;

-- 4. Room rows of those bookings (multi-room bookings keep each seat/room here)
SELECT d.Id AS BookingDetailId, b.Id AS BookingId, d.SpaceId, s.Name AS SpaceName, d.Seats, d.MonthlyRent,
       d.RoomStatus, d.RoomEndDate, d.CustomerName, d.IsDeleted
FROM dbo.WN_Bookings b WITH (NOLOCK)
JOIN #Bk k ON k.Id = b.Id
JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.BookingGuid = b.IdGUID
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = d.SpaceId
ORDER BY b.Id, d.Id;

-- 5. Rent schedule rows and the invoice each row points to (NULL InvoiceId = month never billed)
SELECT s.BookingId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.Total, s.InvoiceId, i.InvoiceNumber,
       i.StatusId AS InvoiceStatusId, i.ApprovalStatus,
       CASE WHEN s.InvoiceId IS NULL THEN 'not billed'
            WHEN i.Id IS NULL THEN 'invoice missing'
            WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN 'DEAD invoice (deleted/cancelled)'
            ELSE 'live invoice' END AS RowState
FROM dbo.WN_BookingSchedule s WITH (NOLOCK)
JOIN #Bk k ON k.Id = s.BookingId
LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId
ORDER BY s.BookingId, s.RowNo;

IF OBJECT_ID(N'dbo.WN_BookingRoomSchedule', N'U') IS NOT NULL
    EXEC (N'
    SELECT r.BookingId, r.BookingDetailId, r.RowNo, r.PeriodStart, r.PeriodEnd, r.Total, r.InvoiceId, i.InvoiceNumber,
           i.StatusId AS InvoiceStatusId, i.ApprovalStatus
    FROM dbo.WN_BookingRoomSchedule r WITH (NOLOCK)
    JOIN #Bk k ON k.Id = r.BookingId
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = r.InvoiceId
    ORDER BY r.BookingId, r.BookingDetailId, r.RowNo;');

-- 6. Every invoice linked by booking, user or customer code, with the reason it may be hidden.
--    Mismatch columns = 1 mean the invoice is saved under another user / code / booking than the booking itself.
SELECT i.Id, i.InvoiceNumber, i.BookingId, i.UserId, i.CustomerCode, i.StatusId, i.ApprovalStatus,
       i.IssuedOn, i.DueOn, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.BalanceDue,
       i.InvoiceTypeId, i.IsCustom, i.LocationId, i.CreatedOn,
       CASE WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN 1 ELSE 0 END                          AS IsDeadStatus,
       CASE WHEN ISNULL(i.ApprovalStatus, '') NOT IN ('Approved', '') THEN 1 ELSE 0 END           AS NotApproved,
       CASE WHEN b.Id IS NOT NULL AND i.UserId <> b.UserId THEN 1 ELSE 0 END                      AS UserMismatch,
       CASE WHEN b.Id IS NOT NULL AND ISNULL(i.CustomerCode, '') <> ISNULL(b.CustomerCode, '') THEN 1 ELSE 0 END AS CodeMismatch,
       CASE WHEN i.BookingId IS NULL THEN 1 ELSE 0 END                                            AS NoBookingId
FROM dbo.WN_Invoices i WITH (NOLOCK)
LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
WHERE i.BookingId IN (SELECT Id FROM #Bk)
   OR i.UserId IN (SELECT b2.UserId FROM dbo.WN_Bookings b2 WITH (NOLOCK) JOIN #Bk k ON k.Id = b2.Id)
   OR i.CustomerCode IN (SELECT b3.CustomerCode FROM dbo.WN_Bookings b3 WITH (NOLOCK) JOIN #Bk k ON k.Id = b3.Id)
ORDER BY i.Id;

-- 7. Invoice lines (BookingDetailId tells which seat/room a multi-room rent line belongs to)
SELECT l.InvoiceId, l.Id AS LineId, l.ChargeTypeId, l.Description, l.Quantity, l.UnitPrice, l.LineTotal, l.*
FROM dbo.WN_InvoiceLines l WITH (NOLOCK)
WHERE l.InvoiceId IN (SELECT i.Id FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.BookingId IN (SELECT Id FROM #Bk))
ORDER BY l.InvoiceId, l.SortOrder;

-- 8. Audit trail on the invoices of these bookings (who deleted / changed them)
SELECT a.*
FROM dbo.WN_AuditLog a WITH (NOLOCK)
WHERE a.EntityName LIKE N'%Invoice%'
  AND a.RecordId IN (SELECT CAST(i.Id AS NVARCHAR(64)) FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.BookingId IN (SELECT Id FROM #Bk))
ORDER BY a.ChangedAt DESC;

DROP TABLE #Bk;
