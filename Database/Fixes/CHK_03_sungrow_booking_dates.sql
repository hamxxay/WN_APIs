-- =====================================================================================================================
-- CHK_03: a booking of Sungrow was saved with the wrong year on its start and end. READ ONLY: changes nothing.
-- Case (live, 22 Dec 2026): booking 79 (Sungrow, Office 327, confirmed) shows Sep 1, 2027 - Sep 1, 2028; meant 2026 - 2027.
-- Its screen also says "no rent schedule", next billing Feb 1, 2028, balance remaining PKR 1,357,878 of 12 x 150,081.
-- Shows everything that holds the booking's dates, so FIX_04 can shift them all together:
--   WN_Bookings (StartOn / EndOn), WN_BookingDetails (StartDateTime / EndDateTime; dbo.WN_BookingRooms() reads these), the rent schedule
--   (WN_BookingSchedule, WN_BookingRoomSchedule), meeting-room entitlements, the quotation and its schedule, and invoices.
-- The PUT api/booking/{id} screen (WN_Bookings_Update) changes WN_Bookings only: every other table keeps the old year.
-- Set @Search (matched against the customer's company, name, email and code, and the name saved on the booking).
-- Set @BookingId to look at one booking only (NULL = every booking @Search finds).
-- Optional: set @YearShift (e.g. -1 or 1) to see the corrected dates and whether they clash with another booking.
-- Invoice status: 40 = deleted, 5 / 86 = cancelled; any other status = live (issued invoices never change).
-- Read the first grid (Verdict) first.
-- =====================================================================================================================
SET NOCOUNT ON;

DECLARE @Search    NVARCHAR(200) = N'Sungrow';
DECLARE @BookingId INT           = 79;         -- NULL = every booking found by @Search
DECLARE @YearShift INT           = -1;         -- 0 = only look; -1 / 1 = also show the dates moved by that many years

DECLARE @Like NVARCHAR(210) = N'%' + LTRIM(RTRIM(@Search)) + N'%';

-- Customers that match
DECLARE @Cust TABLE (Id INT PRIMARY KEY, Code NVARCHAR(50), UserId INT);
INSERT INTO @Cust (Id, Code, UserId)
SELECT c.Id, c.Code, c.UserId
FROM dbo.WN_Customers c WITH (NOLOCK)
WHERE c.Company LIKE @Like OR c.FirstName LIKE @Like OR c.LastName LIKE @Like OR c.Email LIKE @Like OR c.Code LIKE @Like;

-- Bookings of those customers (customer code or same login), or with the name saved on the booking
DECLARE @Bk TABLE (Id INT PRIMARY KEY);
INSERT INTO @Bk (Id)
SELECT b.Id
FROM dbo.WN_Bookings b WITH (NOLOCK)
WHERE ISNULL(b.IsDeleted, 0) = 0
  AND (@BookingId IS NULL OR b.Id = @BookingId)
  AND (b.Id = @BookingId   -- the booking asked for is shown even if no name matches
       OR EXISTS (SELECT 1 FROM @Cust c WHERE c.Code = b.CustomerCode)
       OR EXISTS (SELECT 1 FROM @Cust c WHERE c.UserId IS NOT NULL AND c.UserId = b.UserId)
       OR EXISTS (SELECT 1 FROM dbo.WN_BookingDetails bd WITH (NOLOCK) WHERE bd.BookingGuid = b.IdGUID AND bd.CustomerName LIKE @Like)
       OR EXISTS (SELECT 1 FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK) WHERE v.BookingId = b.Id AND v.CustomerName LIKE @Like));

IF NOT EXISTS (SELECT 1 FROM @Bk)
    SELECT N'0. verdict' AS [Grid], N'No booking found: check @Search / @BookingId.' AS Verdict;

-- 0. Verdict, one row per booking
SELECT N'0. verdict' AS [Grid], b.Id AS BookingId, s.Name AS Space, l.Name AS Location, b.CustomerCode,
       b.BookingStatusId, b.BookingKind, ISNULL(NULLIF(b.ShiftType, N''), N'24_7') AS ShiftType,
       b.StartOn, b.EndOn, YEAR(b.StartOn) AS StartYear, YEAR(b.EndOn) AS EndYear,
       x.ScheduleRows, x.ScheduleMinStart, x.ScheduleMaxEnd, x.RowsOnLiveInvoice, x.LiveInvoices, x.Entitlements,
       x.Transfers, x.Extensions, x.OpenEnds, x.PendingScheduleChanges,
       CASE WHEN x.Transfers > 0 OR x.Extensions > 0 OR x.OpenEnds > 0 THEN N'transfer / extension / end on it: needs a person'
            WHEN x.LiveInvoices > 0 OR x.RowsOnLiveInvoice > 0 THEN N'invoiced: cancel the live invoice(s) first, then FIX_04'
            WHEN x.PendingScheduleChanges > 0 THEN N'pending schedule change: decide it first, then FIX_04'
            ELSE N'no live invoice: FIX_04 can shift every date' END AS Verdict
FROM @Bk k
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = k.Id
LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
CROSS APPLY (SELECT
    (SELECT COUNT(*) FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) AS ScheduleRows,
    (SELECT MIN(bs.PeriodStart) FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) AS ScheduleMinStart,
    (SELECT MAX(bs.PeriodEnd) FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) AS ScheduleMaxEnd,
    (SELECT COUNT(*) FROM dbo.WN_BookingSchedule bs WITH (NOLOCK)
       JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = bs.InvoiceId
      WHERE bs.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)) AS RowsOnLiveInvoice,
    (SELECT COUNT(*) FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)) AS LiveInvoices,
    (SELECT COUNT(*) FROM dbo.WN_BookingMeetingRoomEntitlements e WITH (NOLOCK) WHERE e.BookingId = b.Id) AS Entitlements,
    (SELECT COUNT(*) FROM dbo.WN_BookingTransfers t WITH (NOLOCK) WHERE t.NewBookingId = b.Id OR t.OldBookingId = b.Id) AS Transfers,
    (SELECT COUNT(*) FROM dbo.WN_BookingExtensionLog xl WITH (NOLOCK) WHERE xl.BookingId = b.Id) AS Extensions,
    (SELECT COUNT(*) FROM dbo.WN_BookingEnds be WITH (NOLOCK) WHERE be.BookingId = b.Id)
      + (SELECT COUNT(*) FROM dbo.WN_BookingRoomEnds re WITH (NOLOCK) WHERE re.BookingId = b.Id) AS OpenEnds,
    (SELECT COUNT(*) FROM dbo.WN_BookingScheduleChanges sc WITH (NOLOCK) WHERE sc.BookingId = b.Id AND sc.Status = N'Pending') AS PendingScheduleChanges
) x
ORDER BY b.Id;

-- 1. Customers that match @Search
SELECT N'1. customer' AS [Grid], c.Id, c.Code, c.Company, c.FirstName, c.LastName, c.Email, c.UserId AS LoginUserId
FROM dbo.WN_Customers c WITH (NOLOCK)
JOIN @Cust k ON k.Id = c.Id
ORDER BY c.Id;

-- 2. Room rows (WN_BookingDetails): each carries its own StartDateTime / EndDateTime
SELECT N'2. booking detail' AS [Grid], b.Id AS BookingId, bd.Id AS BookingDetailId, bd.SpaceName, bd.SpaceCode, bd.FeeType,
       bd.StartDateTime, bd.EndDateTime, bd.CustomerCode, bd.CustomerName, bd.RentAmount, bd.Amount
FROM @Bk k
JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = k.Id
JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.BookingGuid = b.IdGUID
ORDER BY b.Id, bd.Id;

-- 3. Rooms of the booking (dbo.WN_BookingRooms is a function over the booking's rows, called with NULL as elsewhere)
SELECT N'3. booking room' AS [Grid], r.*
FROM dbo.WN_BookingRooms(NULL) r
JOIN @Bk k ON k.Id = r.BookingId
ORDER BY r.BookingId;

-- 4. Rent schedule rows, with the status of the invoice each row points to
SELECT N'4. rent schedule' AS [Grid], bs.BookingId, bs.RowNo, bs.PeriodStart, bs.PeriodEnd, bs.MonthFraction,
       bs.RentAfterDiscount, bs.Tax, bs.Total, bs.InvoiceId, i.InvoiceNumber, i.StatusId AS InvoiceStatusId,
       CASE WHEN bs.InvoiceId IS NULL THEN N'open'
            WHEN i.Id IS NULL THEN N'invoice missing'
            WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN N'dead invoice'
            ELSE N'LIVE invoice' END AS RowState,
       bs.TransferSettled
FROM dbo.WN_BookingSchedule bs WITH (NOLOCK)
JOIN @Bk k ON k.Id = bs.BookingId
LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = bs.InvoiceId
ORDER BY bs.BookingId, bs.RowNo;

-- 5. Per-room rent schedule rows (multi-room bookings)
SELECT N'5. room schedule' AS [Grid], rs.*
FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
JOIN @Bk k ON k.Id = rs.BookingId
ORDER BY rs.BookingId, rs.PeriodStart;

-- 6. Every invoice of the bookings, deleted and cancelled ones too
SELECT N'6. invoice' AS [Grid], i.BookingId, i.Id, i.InvoiceNumber, i.StatusId, i.ApprovalStatus,
       i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.BalanceDue, i.CreatedOn,
       CASE WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN N'dead' ELSE N'LIVE' END AS InvoiceState
FROM dbo.WN_Invoices i WITH (NOLOCK)
JOIN @Bk k ON k.Id = i.BookingId
ORDER BY i.BookingId, i.Id;

-- 7. Meeting-room entitlements (one row per month, made from the booking's dates)
SELECT N'7. entitlement' AS [Grid], e.*
FROM dbo.WN_BookingMeetingRoomEntitlements e WITH (NOLOCK)
JOIN @Bk k ON k.Id = e.BookingId
ORDER BY e.BookingId, e.MonthStartDate;

-- 8. Quotations of the bookings, with the dates of their schedule
SELECT N'8. quotation' AS [Grid], q.BookingId, q.Id AS QuotationId, q.QuotationNumber, q.Version, q.Status,
       (SELECT COUNT(*) FROM dbo.WN_QuotationSchedule qs WITH (NOLOCK) WHERE qs.QuotationId = q.Id) AS ScheduleRows,
       (SELECT MIN(qs.PeriodStart) FROM dbo.WN_QuotationSchedule qs WITH (NOLOCK) WHERE qs.QuotationId = q.Id) AS ScheduleMinStart,
       (SELECT MAX(qs.PeriodEnd) FROM dbo.WN_QuotationSchedule qs WITH (NOLOCK) WHERE qs.QuotationId = q.Id) AS ScheduleMaxEnd
FROM dbo.WN_Quotations q WITH (NOLOCK)
JOIN @Bk k ON k.Id = q.BookingId
ORDER BY q.BookingId, q.Id;

-- 9. Only when @YearShift <> 0: the corrected dates, and any active booking of the same space they would clash with
--    (same overlap and shift rule as WN_Bookings_Update). Checks the main space only; extra rooms are in grid 3.
IF @YearShift <> 0
BEGIN
    SELECT N'9. after shift' AS [Grid], b.Id AS BookingId, b.StartOn AS OldStart, b.EndOn AS OldEnd,
           DATEADD(YEAR, @YearShift, b.StartOn) AS NewStart, DATEADD(YEAR, @YearShift, b.EndOn) AS NewEnd,
           ISNULL(c.ClashIds, N'none') AS ClashesWithBookings
    FROM @Bk k
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = k.Id
    OUTER APPLY (
        SELECT STRING_AGG(CAST(o.Id AS NVARCHAR(20)), N',') AS ClashIds
        FROM dbo.WN_Bookings o WITH (NOLOCK)
        WHERE o.SpaceId = b.SpaceId
          AND o.Id <> b.Id
          AND ISNULL(o.IsDeleted, 0) = 0
          AND o.BookingStatusId IN (1, 2, 5, 33)
          AND DATEADD(YEAR, @YearShift, b.StartOn) < o.EndOn
          AND DATEADD(YEAR, @YearShift, b.EndOn)   > o.StartOn
          AND (ISNULL(NULLIF(b.ShiftType, N''), N'24_7') = N'24_7'
               OR ISNULL(NULLIF(o.ShiftType, N''), N'24_7') = N'24_7'
               OR ISNULL(NULLIF(b.ShiftType, N''), N'24_7') = ISNULL(NULLIF(o.ShiftType, N''), N'24_7'))
    ) c
    ORDER BY b.Id;
END
