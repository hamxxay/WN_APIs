-- CHK_07: read-only look at dbo.WN_CustomersVendors_SyncOnInvoice and dbo.WN_BookingCustomerChange_Run before FIX_05.
-- The bug: SyncOnInvoice finds the customer with TOP 1 and no ORDER BY over four ORs (Id, login, login's email, the booking's
-- CURRENT code). It can pick the wrong customer: booking 107's customer change (23 Dec 2026) picked Worknest (WN00109, the
-- booking's old code) in place of Yasir (Id 170), found Worknest's party already there, and created nothing.
-- Changes nothing: SELECTs only.

-- 1. Both procedures on this database: dates, and whether the old lookup line / the FIX_05 order is in them
SELECT o.name AS ProcName, o.create_date, o.modify_date, LEN(m.definition) AS Chars,
       m.uses_quoted_identifier, m.uses_ansi_nulls,
       CASE WHEN m.definition LIKE N'%OR (c.Code IS NOT NULL AND c.Code = (SELECT TOP 1 CustomerCode FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId));%'
            THEN 1 ELSE 0 END AS HasOldLookupLine,
       CASE WHEN m.definition LIKE N'%FIX_05%' THEN 1 ELSE 0 END AS HasFix05,
       CASE WHEN m.definition LIKE N'%WN_CustomersVendors_SyncOnInvoice%' THEN 1 ELSE 0 END AS CallsSync
FROM sys.objects o
JOIN sys.sql_modules m ON m.object_id = o.object_id
WHERE o.name IN (N'WN_CustomersVendors_SyncOnInvoice', N'WN_BookingCustomerChange_Run');

-- 2. Full live text of both (save this grid: it is the undo copy). Right-click the cell, Copy.
SELECT N'WN_CustomersVendors_SyncOnInvoice' AS ProcName, OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_CustomersVendors_SyncOnInvoice')) AS LiveText
UNION ALL
SELECT N'WN_BookingCustomerChange_Run', OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_BookingCustomerChange_Run'));

-- 3. Every procedure that calls SyncOnInvoice (these get the fixed lookup too)
SELECT o.name AS Caller, o.modify_date
FROM sys.objects o
JOIN sys.sql_modules m ON m.object_id = o.object_id
WHERE m.definition LIKE N'%EXEC%WN_CustomersVendors_SyncOnInvoice%'
  AND o.name <> N'WN_CustomersVendors_SyncOnInvoice'
ORDER BY o.name;

-- 4. Live bookings where the invoice call (@CustomerId NULL, @UserId = booking login, @BookingId) can pick a customer that is
--    NOT the booking's own code. "PickedNow" = lowest Id among the matches (what an unordered TOP 1 usually returns);
--    "PickedAfterFix" = the booking's code first. A row here = a booking whose party may be made for the wrong customer.
SELECT b.Id AS BookingId, b.CustomerCode, b.UserId, u.Email AS LoginEmail,
       nowc.Code AS PickedNow, nowc.Id AS PickedNowId,
       fixc.Code AS PickedAfterFix, fixc.Id AS PickedAfterFixId,
       CASE WHEN EXISTS (SELECT 1 FROM dbo.CustomersVendors cv WHERE cv.Code = b.CustomerCode) THEN 1 ELSE 0 END AS OwnCodeHasParty
FROM dbo.WN_Bookings b
LEFT JOIN dbo.WN_Users u ON u.Id = b.UserId
OUTER APPLY (SELECT TOP 1 c.Id, c.Code FROM dbo.WN_Customers c
             WHERE (c.UserId IS NOT NULL AND c.UserId = b.UserId)
                OR (u.Email IS NOT NULL AND c.Email = u.Email)
                OR (c.Code IS NOT NULL AND c.Code = b.CustomerCode)
             ORDER BY c.Id) nowc
OUTER APPLY (SELECT TOP 1 c.Id, c.Code FROM dbo.WN_Customers c
             WHERE (c.UserId IS NOT NULL AND c.UserId = b.UserId)
                OR (u.Email IS NOT NULL AND c.Email = u.Email)
                OR (c.Code IS NOT NULL AND c.Code = b.CustomerCode)
             ORDER BY CASE WHEN c.Code IS NOT NULL AND c.Code = b.CustomerCode THEN 1
                           WHEN c.UserId IS NOT NULL AND c.UserId = b.UserId THEN 2 ELSE 3 END, c.Id) fixc
WHERE ISNULL(b.IsDeleted, 0) = 0
  AND b.BookingStatusId IN (1, 2, 5, 33)
  AND ISNULL(nowc.Code, N'') <> ISNULL(fixc.Code, N'')
ORDER BY b.Id;

-- 5. Customers with live bookings but no accounting party yet (their next invoice or customer change runs the sync)
SELECT c.Id, c.Code, c.FirstName, c.LastName, c.Email, c.UserId,
       (SELECT COUNT(*) FROM dbo.WN_Bookings b WHERE b.CustomerCode = c.Code AND ISNULL(b.IsDeleted, 0) = 0
                                                 AND b.BookingStatusId IN (1, 2, 5, 33)) AS LiveBookings
FROM dbo.WN_Customers c
WHERE NOT EXISTS (SELECT 1 FROM dbo.CustomersVendors cv WHERE cv.Code = c.Code)
  AND EXISTS (SELECT 1 FROM dbo.WN_Bookings b WHERE b.CustomerCode = c.Code AND ISNULL(b.IsDeleted, 0) = 0
                                              AND b.BookingStatusId IN (1, 2, 5, 33))
ORDER BY c.Id;

-- 6. Parties whose email belongs to one customer but whose code is another's (the duplicate check skips on email OR code)
SELECT cv.Id AS PartyId, cv.Code AS PartyCode, cv.Name, cv.Email, c.Code AS EmailOwnerCode
FROM dbo.CustomersVendors cv
JOIN dbo.WN_Customers c ON LOWER(LTRIM(RTRIM(c.Email))) = LOWER(LTRIM(RTRIM(cv.Email)))
WHERE ISNULL(cv.Code, N'') <> c.Code
ORDER BY cv.Id;
