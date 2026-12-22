-- =====================================================================================================================
-- CHK_01: why can a sales login not see a customer in the KYC Portal? READ ONLY: changes nothing.
-- KYC rule for a location-bound login (sales executive, admin): the customer shows when the location of the customer's login,
-- or the space location of one of the customer's (non day pass) bookings, is one of the sales user's locations. A booking
-- counts as the customer's only when it has the customer's code, or the same login (UserId) as the customer.
-- Set the two values, run, read the last grid (Verdict).
-- =====================================================================================================================
SET NOCOUNT ON;

DECLARE @CustomerCode NVARCHAR(50)  = N'WN00079';
DECLARE @SalesEmail   NVARCHAR(256) = N'Talha@worknest.com';

DECLARE @CustId INT, @CustUserId INT, @First NVARCHAR(200), @Last NVARCHAR(200);
SELECT @CustId = Id, @CustUserId = UserId,
       @First = LTRIM(RTRIM(ISNULL(FirstName, N''))), @Last = LTRIM(RTRIM(ISNULL(LastName, N'')))
FROM dbo.WN_Customers WHERE Code = @CustomerCode;

-- The sales user's locations (primary + WN_UserLocations), as the login token gets them
DECLARE @SalesLoc TABLE (UserId INT, LocationId INT);
INSERT INTO @SalesLoc
SELECT u.Id, u.LocationId FROM dbo.WN_Users u WHERE u.Email = @SalesEmail AND u.LocationId IS NOT NULL
UNION
SELECT u.Id, ul.LocationId FROM dbo.WN_Users u JOIN dbo.WN_UserLocations ul ON ul.UserId = u.Id WHERE u.Email = @SalesEmail;

-- 1. The customer
SELECT N'1. customer' AS [Grid], c.Id, c.Code, c.FirstName, c.LastName, c.UserId AS LoginUserId, u.LocationId AS LoginLocation
FROM dbo.WN_Customers c LEFT JOIN dbo.WN_Users u ON u.Id = c.UserId
WHERE c.Code = @CustomerCode;

-- 2. The sales user(s) with this email and their locations
SELECT N'2. sales user' AS [Grid], u.Id, u.Name, r.RoleName, u.IsActive,
       (SELECT STRING_AGG(CAST(sl.LocationId AS NVARCHAR(10)), N',') FROM @SalesLoc sl WHERE sl.UserId = u.Id) AS Locations
FROM dbo.WN_Users u LEFT JOIN dbo.WN_Roles r ON r.Id = u.RoleId
WHERE u.Email = @SalesEmail;

-- 3. Bookings that are the customer's, or that carry the customer's name but are not linked
SELECT N'3. booking' AS [Grid], b.Id AS BookingId, s.Name AS Space, s.LocationId, l.Name AS Location,
       b.CustomerCode AS BookingCode, b.UserId AS BookingUserId, b.BookingStatusId, b.BookingKind,
       CASE WHEN b.CustomerCode = @CustomerCode THEN N'customer code'
            WHEN @CustUserId IS NOT NULL AND b.UserId = @CustUserId THEN N'same login'
            ELSE N'NOT LINKED' END AS LinkedBy,
       CASE WHEN EXISTS (SELECT 1 FROM @SalesLoc sl WHERE sl.LocationId = s.LocationId) THEN N'yes' ELSE N'no' END AS InSalesUserLocations
FROM dbo.WN_Bookings b
LEFT JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId
LEFT JOIN dbo.WN_Locations l ON l.Id = s.LocationId
LEFT JOIN dbo.WN_vw_BookingSummary v ON v.BookingId = b.Id
WHERE ISNULL(b.IsDeleted, 0) = 0
  AND (b.CustomerCode = @CustomerCode
       OR (@CustUserId IS NOT NULL AND b.UserId = @CustUserId)
       OR (@First <> N'' AND (v.CustomerName LIKE N'%' + @First + N'%' OR v.UserName LIKE N'%' + @First + N'%')
                         AND (@Last = N'' OR v.CustomerName LIKE N'%' + @Last + N'%' OR v.UserName LIKE N'%' + @Last + N'%')))
ORDER BY b.Id;

-- 4. Verdict
DECLARE @Linked TABLE (BookingId INT, LocationId INT);
INSERT INTO @Linked
SELECT b.Id, s.LocationId FROM dbo.WN_Bookings b LEFT JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId
WHERE (b.CustomerCode = @CustomerCode OR (@CustUserId IS NOT NULL AND b.UserId = @CustUserId))
  AND ISNULL(b.BookingKind, N'') <> N'DayPass';

SELECT N'4. verdict' AS [Grid], CASE
    WHEN @CustId IS NULL THEN N'Customer code not found.'
    WHEN NOT EXISTS (SELECT 1 FROM dbo.WN_Users WHERE Email = @SalesEmail) THEN N'No user with this email.'
    WHEN NOT EXISTS (SELECT 1 FROM @SalesLoc) THEN N'The sales user has no location: sees nobody in KYC.'
    WHEN EXISTS (SELECT 1 FROM dbo.WN_Users u JOIN @SalesLoc sl ON sl.LocationId = u.LocationId WHERE u.Id = @CustUserId)
      OR EXISTS (SELECT 1 FROM @Linked k JOIN @SalesLoc sl ON sl.LocationId = k.LocationId)
        THEN N'VISIBLE: the database gives this customer to the sales user. If the screen does not show it, log out and log in.'
    WHEN EXISTS (SELECT 1 FROM @Linked)
        THEN N'HIDDEN (correct): the customer''s bookings are all in locations the sales user does not have.'
    WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings b LEFT JOIN dbo.WN_vw_BookingSummary v ON v.BookingId = b.Id
                 WHERE ISNULL(b.IsDeleted, 0) = 0 AND @First <> N''
                   AND (v.CustomerName LIKE N'%' + @First + N'%' OR v.UserName LIKE N'%' + @First + N'%')
                   AND (@Last = N'' OR v.CustomerName LIKE N'%' + @Last + N'%' OR v.UserName LIKE N'%' + @Last + N'%'))
        THEN N'HIDDEN (data problem): bookings with this name exist but are NOT LINKED to the customer (no customer code, other login). See grid 3.'
    ELSE N'HIDDEN: the customer has no booking and no location on the login.'
  END AS Verdict;
