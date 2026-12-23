-- CHK_08: read-only. One run, three parts.
--   A. Arslan Puri (WN00148, login 214) - "Seat 1: invoice is not showing". CHK_07 found he has a live booking but NO
--      accounting party, which is made when the first invoice is made: so most likely no invoice was ever created.
--      This part shows which of these it is: month never billed / invoice exists but deleted or cancelled / exists but not
--      approved (hidden from the customer) / exists under another login or code.
--   B. Booking 107 after the customer change (23 Dec 2026): invoices, ledger party, mail queue, first-month dates.
--   C. Party 2 (WN00059) carries the email of customer WN00100, which blocks WN00100's own party.
-- Changes nothing: SELECTs only.

DECLARE @ArslanCode NVARCHAR(50) = N'WN00148';
DECLARE @ArslanUser INT          = 214;

-- ===== A. Arslan =====================================================================================================
IF OBJECT_ID('tempdb..#Bk') IS NOT NULL DROP TABLE #Bk;
SELECT b.Id INTO #Bk FROM dbo.WN_Bookings b WHERE b.CustomerCode = @ArslanCode OR b.UserId = @ArslanUser;

-- A1. Bookings, with the spaces each holds (multi-room aware)
SELECT b.Id AS BookingId, b.CustomerCode, b.UserId, b.BookingStatusId, bs.Label AS BookingStatus, b.IsDeleted,
       b.StartOn, b.EndOn, b.OfferingType, b.BillingPeriodMonths, b.BillingPeriodStart, b.BillingPeriodEnd, b.NextBillingDate,
       b.MonthlyRent, b.TotalAmount, b.IsFree, b.CreatedOn,
       (SELECT STRING_AGG(CONCAT(s.Code, N' ', s.Name, N' @', l.Name), N' | ')
          FROM dbo.WN_BookingRooms(NULL) br
          JOIN dbo.WN_Spaces s ON s.Id = br.SpaceId
          LEFT JOIN dbo.WN_Locations l ON l.Id = s.LocationId
         WHERE br.BookingId = b.Id) AS Spaces
FROM dbo.WN_Bookings b
JOIN #Bk k ON k.Id = b.Id
LEFT JOIN dbo.WN_BookingStatuses bs ON bs.Id = b.BookingStatusId
ORDER BY b.Id;

-- A2. Rent schedule: NULL InvoiceId on a past or current month = never billed
SELECT s.BookingId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.Total, s.InvoiceId, i.InvoiceNumber, i.StatusId, i.ApprovalStatus,
       CASE WHEN s.InvoiceId IS NULL AND s.PeriodStart <= CAST(GETDATE() AS DATE) THEN 'NOT BILLED (due)'
            WHEN s.InvoiceId IS NULL THEN 'not billed (future)'
            WHEN i.Id IS NULL THEN 'invoice missing'
            WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN 'DEAD invoice (deleted/cancelled)'
            WHEN ISNULL(i.ApprovalStatus, '') NOT IN ('', 'Approved') THEN 'invoice NOT APPROVED'
            ELSE 'live invoice' END AS RowState
FROM dbo.WN_BookingSchedule s
JOIN #Bk k ON k.Id = s.BookingId
LEFT JOIN dbo.WN_Invoices i ON i.Id = s.InvoiceId
ORDER BY s.BookingId, s.RowNo;

-- A3. Every invoice tied to him by booking, login or code, with the reason it could be hidden
SELECT i.Id, i.InvoiceNumber, i.BookingId, i.UserId, i.CustomerCode, i.StatusId, i.ApprovalStatus, i.IssuedOn,
       i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.InvoiceTypeId, i.IsCustom, i.CreatedOn,
       CASE WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN 1 ELSE 0 END AS IsDead,
       CASE WHEN ISNULL(i.ApprovalStatus, '') NOT IN ('', 'Approved') THEN 1 ELSE 0 END AS NotApproved,
       CASE WHEN i.UserId <> @ArslanUser THEN 1 ELSE 0 END AS OtherLogin,
       CASE WHEN ISNULL(i.CustomerCode, '') <> @ArslanCode THEN 1 ELSE 0 END AS OtherCode
FROM dbo.WN_Invoices i
WHERE i.BookingId IN (SELECT Id FROM #Bk) OR i.UserId = @ArslanUser OR i.CustomerCode = @ArslanCode
ORDER BY i.Id;

-- A4. Is his booking on the billing run's list today? (the procedure the recurring billing uses)
IF OBJECT_ID(N'dbo.WN_Billing_GetDueBookings', N'P') IS NOT NULL
    SELECT N'WN_Billing_GetDueBookings exists: run it by hand and look for the booking ids of A1' AS Note,
           (SELECT STRING_AGG(CAST(Id AS NVARCHAR(10)), N',') FROM #Bk) AS ArslanBookingIds;

-- A5. Audit trail on his bookings and invoices
SELECT a.AuditId, a.EntityName, a.RecordId, a.Operation, a.ChangedByUserId, a.ChangedByUserEmail, a.ChangedAt, a.SourceApp, a.ErrorMessage
FROM dbo.WN_AuditLog a
WHERE (a.EntityName = N'WN_Bookings' AND a.RecordId IN (SELECT CAST(Id AS NVARCHAR(64)) FROM #Bk))
   OR (a.EntityName LIKE N'%Invoice%' AND a.RecordId IN (SELECT CAST(i.Id AS NVARCHAR(64)) FROM dbo.WN_Invoices i
                                                         WHERE i.BookingId IN (SELECT Id FROM #Bk)))
ORDER BY a.ChangedAt DESC;

DROP TABLE #Bk;

-- ===== B. Booking 107 =================================================================================================
-- B1. Invoices: every row should be WN00160 / login 226 / ledger party 45
SELECT i.Id, i.InvoiceNumber, i.CustomerCode, i.UserId, i.StatusId, i.ApprovalStatus, i.BillingPeriodStart, i.BillingPeriodEnd,
       i.GrandTotal, i.PaidTotal,
       (SELECT STRING_AGG(CAST(x.CustomerVendorId AS NVARCHAR(10)), N',')
          FROM (SELECT DISTINCT cl.CustomerVendorId FROM dbo.CustomerLedger cl
                WHERE cl.RefId = i.Id AND cl.RefNo = i.InvoiceNumber) x) AS LedgerParty,
       CASE WHEN i.CustomerCode = N'WN00160' AND i.UserId = 226 THEN 'ok' ELSE 'CHECK' END AS State
FROM dbo.WN_Invoices i
WHERE i.BookingId = 107
ORDER BY i.Id;

-- B2. Mail queue: any invoice of 107 sent or waiting to go to the Worknest address must be resent to Yasir
SELECT q.* FROM dbo.WN_InvoiceDeliveryQueue q WHERE q.BookingId = 107;

-- B3. First month: booking starts 8 Dec 2026, INV-2026-00319 bills from 9 Dec. Compare booking, schedule and invoice dates.
SELECT N'booking' AS Src, CAST(b.StartOn AS DATE) AS FromDate, CAST(b.EndOn AS DATE) AS ToDate,
       CAST(NULL AS DECIMAL(18, 2)) AS Amount, b.CreatedOn AS Created
FROM dbo.WN_Bookings b WHERE b.Id = 107
UNION ALL
SELECT N'schedule row ' + CAST(s.RowNo AS NVARCHAR(10)), CAST(s.PeriodStart AS DATE), CAST(s.PeriodEnd AS DATE), s.Total, NULL
FROM dbo.WN_BookingSchedule s WHERE s.BookingId = 107 AND s.RowNo <= 2
UNION ALL
SELECT N'invoice ' + i.InvoiceNumber, CAST(i.BillingPeriodStart AS DATE), CAST(i.BillingPeriodEnd AS DATE),
       CAST(i.GrandTotal AS DECIMAL(18, 2)), CAST(i.CreatedOn AS DATETIME)
FROM dbo.WN_Invoices i WHERE i.BookingId = 107;

-- ===== C. Party 2 / WN00100 ==========================================================================================
SELECT N'party' AS Src, cv.Id, cv.Code, cv.Name, cv.Email, cv.CreatedTime AS Created
FROM dbo.CustomersVendors cv WHERE cv.Id = 2 OR cv.Code IN (N'WN00059', N'WN00100')
UNION ALL
SELECT N'customer', c.Id, c.Code, c.FirstName + ISNULL(N' ' + c.LastName, N'') + ISNULL(N' / ' + c.Company, N''), c.Email, c.CreatedAt
FROM dbo.WN_Customers c WHERE c.Code IN (N'WN00059', N'WN00100');
