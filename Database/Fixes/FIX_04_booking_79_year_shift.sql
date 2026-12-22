-- =====================================================================================================================
-- FIX_04: booking 79 (Sungrow, WN00081, Office 327) was saved one year ahead: Sep 1, 2027 - Sep 1, 2028, meant 2026 - 2027.
-- Seen by CHK_03 on live (22 Dec 2026): no rent schedule, no entitlements, no quotation, no transfer / extension / end;
-- 4 live invoices billed for the wrong year (79 Sep 2027 paid, 99 Oct 2027 part paid, 222 Dec 2027, 275 Jan 2028);
-- invoice 130 (Nov 2027) is dead (status 40, rejected). Moving the dates back to 2026 - 2027 clashes with no booking.
-- Why the invoices move too: WN_Billing_GetDueBookings bills the month after the latest invoice's BillingPeriodEnd, and only
-- while that is before EndOn. With the booking moved but invoices left at Jan 2028, the booking would never be billed again.
-- Owner's choice (22 Dec 2026): move the invoice periods in place; amounts, payments, receipts and ledger stay as they are.
-- What this does, all moved back by one year, and only dates on or after @WrongFrom (2027-09-01; today is Dec 2026, so any
-- date that late on these rows came from the wrong year):
--   1. WN_Bookings 79: StartOn, EndOn, BillingPeriodStart, BillingPeriodEnd, NextBillingDate, ValidityDate.
--   2. WN_BookingDetails of booking 79: StartDateTime, EndDateTime.
--   3. WN_Invoices 79, 99, 222, 275: BillingPeriodStart, BillingPeriodEnd, DueOn.
-- Not changed: invoice numbers (INV-REC-79-20271001 etc. keep their date part), amounts, IssuedOn, payments, receipts, ledger,
-- the invoices' Notes and line Descriptions (any year written in them is listed in grid "text", not rewritten), and dead
-- invoice 130. Nov 2026 stays unbilled: owner will bill it later. The "Generate Recurring Invoice" button bills the month after
-- the latest invoice (Feb 2027), not Nov 2026.
-- Stops, changing nothing, when: the booking's dates are not the expected wrong ones (already fixed, or changed since CHK_03),
-- an invoice is not live / not booking 79's / already moved, booking 79 has a live invoice not in the list, an invoice's
-- IssuedOn is in the wrong year (its ledger dates would need a person), a rent schedule / entitlement / transfer row has
-- appeared, or the new dates clash with another active booking of the space.
-- DRY RUN by default (@Apply = 0): shows before and after, then rolls back. Set @Apply = 1 to save.
-- Undo: the "before" grids list every row with its old value; the UNDO block at the end moves the same rows forward again.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @BookingId  INT           = 79;
DECLARE @InvoiceIds NVARCHAR(400) = N'79,99,222,275';   -- the live invoices to move (comma separated); 130 is dead and stays
DECLARE @WrongStart DATETIME2     = '2027-09-01';        -- the booking's StartOn now
DECLARE @WrongEnd   DATETIME2     = '2028-09-01';        -- the booking's EndOn now
DECLARE @WrongFrom  DATETIME2     = '2027-09-01';        -- only dates on or after this are moved
DECLARE @Years      INT           = -1;
DECLARE @Apply      BIT           = 0;                   -- 0 = dry run (rolls back), 1 = save  (saved on live 22 Dec 2026: 1 / 1 / 4 rows; a second run stops at 50222)

DECLARE @Inv TABLE (Id INT PRIMARY KEY);
INSERT INTO @Inv SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@InvoiceIds, N',')
WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) IS NOT NULL;

DECLARE @Guid UNIQUEIDENTIFIER, @SpaceId INT, @Shift NVARCHAR(20);
SELECT @Guid = IdGUID, @SpaceId = SpaceId, @Shift = ISNULL(NULLIF(ShiftType, N''), N'24_7')
FROM dbo.WN_Bookings WHERE Id = @BookingId AND ISNULL(IsDeleted, 0) = 0;

-- ---- checks ----------------------------------------------------------------------------------------------------------
IF @Guid IS NULL
    THROW 50221, N'FIX_04: the booking is not on this database or is deleted. Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.WN_Bookings WHERE Id = @BookingId AND StartOn = @WrongStart AND EndOn = @WrongEnd)
    THROW 50222, N'FIX_04: the booking''s start / end are not the expected wrong dates (already fixed, or changed since CHK_03). Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM @Inv)
    THROW 50223, N'FIX_04: @InvoiceIds has no invoice id. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM @Inv k LEFT JOIN dbo.WN_Invoices i ON i.Id = k.Id
           WHERE i.Id IS NULL OR ISNULL(i.BookingId, 0) <> @BookingId OR ISNULL(i.StatusId, 0) IN (5, 40, 86)
              OR i.BillingPeriodStart IS NULL OR i.BillingPeriodStart < @WrongFrom)
    THROW 50224, N'FIX_04: an invoice in @InvoiceIds is missing, not this booking''s, not live, or already moved. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_Invoices i
           WHERE i.BookingId = @BookingId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
             AND NOT EXISTS (SELECT 1 FROM @Inv k WHERE k.Id = i.Id))
    THROW 50225, N'FIX_04: the booking has a live invoice that is not in @InvoiceIds (one made since CHK_03?). Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_Invoices i JOIN @Inv k ON k.Id = i.Id WHERE i.IssuedOn >= @WrongFrom)
    THROW 50226, N'FIX_04: an invoice''s IssuedOn is in the wrong year: its ledger dates need a person. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WHERE BookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingRoomSchedule WHERE BookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingMeetingRoomEntitlements WHERE BookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingTransfers WHERE NewBookingId = @BookingId OR OldBookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingExtensionLog WHERE BookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingEnds WHERE BookingId = @BookingId)
   OR EXISTS (SELECT 1 FROM dbo.WN_BookingRoomEnds WHERE BookingId = @BookingId)
    THROW 50227, N'FIX_04: the booking now has a rent schedule, entitlement, transfer, extension or end: run CHK_03 again. Nothing was changed.', 1;
IF EXISTS (
    SELECT 1 FROM dbo.WN_Bookings o
    WHERE o.SpaceId = @SpaceId AND o.Id <> @BookingId AND ISNULL(o.IsDeleted, 0) = 0
      AND o.BookingStatusId IN (1, 2, 5, 33)
      AND DATEADD(YEAR, @Years, @WrongStart) < o.EndOn
      AND DATEADD(YEAR, @Years, @WrongEnd)   > o.StartOn
      AND (@Shift = N'24_7' OR ISNULL(NULLIF(o.ShiftType, N''), N'24_7') = N'24_7' OR @Shift = ISNULL(NULLIF(o.ShiftType, N''), N'24_7')))
    THROW 50228, N'FIX_04: the corrected dates clash with another active booking of the space. Nothing was changed.', 1;

-- ---- before ----------------------------------------------------------------------------------------------------------
SELECT N'before: booking' AS [Grid], Id, StartOn, EndOn, BillingPeriodStart, BillingPeriodEnd, NextBillingDate, ValidityDate
FROM dbo.WN_Bookings WHERE Id = @BookingId;
SELECT N'before: booking detail' AS [Grid], Id, StartDateTime, EndDateTime
FROM dbo.WN_BookingDetails WHERE BookingGuid = @Guid ORDER BY Id;
SELECT N'before: invoice' AS [Grid], i.Id, i.InvoiceNumber, i.StatusId, i.BillingPeriodStart, i.BillingPeriodEnd, i.IssuedOn, i.DueOn,
       i.GrandTotal, i.PaidTotal, i.BalanceDue
FROM dbo.WN_Invoices i JOIN @Inv k ON k.Id = i.Id ORDER BY i.BillingPeriodStart;
-- Years written in text: not rewritten (listed so they can be read)
SELECT N'text (not changed)' AS [Grid], i.Id AS InvoiceId, i.InvoiceNumber, N'Notes' AS Field, CAST(i.Notes AS NVARCHAR(400)) AS [Text]
FROM dbo.WN_Invoices i JOIN @Inv k ON k.Id = i.Id
WHERE i.Notes LIKE N'%2027%' OR i.Notes LIKE N'%2028%'
UNION ALL
SELECT N'text (not changed)', l.InvoiceId, i.InvoiceNumber, N'Line ' + CAST(l.Id AS NVARCHAR(20)), l.Description
FROM dbo.WN_InvoiceLines l JOIN @Inv k ON k.Id = l.InvoiceId JOIN dbo.WN_Invoices i ON i.Id = l.InvoiceId
WHERE l.Description LIKE N'%2027%' OR l.Description LIKE N'%2028%'
ORDER BY 2, 4;

-- ---- change ----------------------------------------------------------------------------------------------------------
BEGIN TRANSACTION;

UPDATE dbo.WN_Bookings SET
    StartOn            = CASE WHEN StartOn            >= @WrongFrom THEN DATEADD(YEAR, @Years, StartOn)            ELSE StartOn END,
    EndOn              = CASE WHEN EndOn              >= @WrongFrom THEN DATEADD(YEAR, @Years, EndOn)              ELSE EndOn END,
    BillingPeriodStart = CASE WHEN BillingPeriodStart >= @WrongFrom THEN DATEADD(YEAR, @Years, BillingPeriodStart) ELSE BillingPeriodStart END,
    BillingPeriodEnd   = CASE WHEN BillingPeriodEnd   >= @WrongFrom THEN DATEADD(YEAR, @Years, BillingPeriodEnd)   ELSE BillingPeriodEnd END,
    NextBillingDate    = CASE WHEN NextBillingDate    >= @WrongFrom THEN DATEADD(YEAR, @Years, NextBillingDate)    ELSE NextBillingDate END,
    ValidityDate       = CASE WHEN ValidityDate       >= @WrongFrom THEN DATEADD(YEAR, @Years, ValidityDate)       ELSE ValidityDate END,
    UpdatedOn          = SYSDATETIME()
WHERE Id = @BookingId;
DECLARE @BookingRows INT = @@ROWCOUNT;

UPDATE dbo.WN_BookingDetails SET
    StartDateTime = CASE WHEN StartDateTime >= @WrongFrom THEN DATEADD(YEAR, @Years, StartDateTime) ELSE StartDateTime END,
    EndDateTime   = CASE WHEN EndDateTime   >= @WrongFrom THEN DATEADD(YEAR, @Years, EndDateTime)   ELSE EndDateTime END
WHERE BookingGuid = @Guid;
DECLARE @DetailRows INT = @@ROWCOUNT;

UPDATE i SET
    BillingPeriodStart = CASE WHEN i.BillingPeriodStart >= @WrongFrom THEN DATEADD(YEAR, @Years, i.BillingPeriodStart) ELSE i.BillingPeriodStart END,
    BillingPeriodEnd   = CASE WHEN i.BillingPeriodEnd   >= @WrongFrom THEN DATEADD(YEAR, @Years, i.BillingPeriodEnd)   ELSE i.BillingPeriodEnd END,
    DueOn              = CASE WHEN i.DueOn              >= @WrongFrom THEN DATEADD(YEAR, @Years, i.DueOn)              ELSE i.DueOn END,
    UpdatedOn          = SYSDATETIME()
FROM dbo.WN_Invoices i JOIN @Inv k ON k.Id = i.Id;
DECLARE @InvoiceRows INT = @@ROWCOUNT;

-- Two live invoices of the booking must not now cover the same month
IF EXISTS (SELECT 1 FROM dbo.WN_Invoices a JOIN dbo.WN_Invoices b ON b.BookingId = a.BookingId AND b.Id > a.Id
           WHERE a.BookingId = @BookingId
             AND ISNULL(a.StatusId, 0) NOT IN (5, 40, 86) AND ISNULL(b.StatusId, 0) NOT IN (5, 40, 86)
             AND a.BillingPeriodStart <= b.BillingPeriodEnd AND b.BillingPeriodStart <= a.BillingPeriodEnd)
BEGIN
    ROLLBACK TRANSACTION;
    THROW 50229, N'FIX_04: after the move two live invoices of the booking cover the same month. Rolled back, nothing was changed.', 1;
END

-- ---- after -----------------------------------------------------------------------------------------------------------
SELECT N'after: counts' AS [Grid], @BookingRows AS BookingRows, @DetailRows AS DetailRows, @InvoiceRows AS InvoiceRows;
SELECT N'after: booking' AS [Grid], Id, StartOn, EndOn, BillingPeriodStart, BillingPeriodEnd, NextBillingDate, ValidityDate
FROM dbo.WN_Bookings WHERE Id = @BookingId;
SELECT N'after: booking detail' AS [Grid], Id, StartDateTime, EndDateTime
FROM dbo.WN_BookingDetails WHERE BookingGuid = @Guid ORDER BY Id;
SELECT N'after: invoice' AS [Grid], i.Id, i.InvoiceNumber, i.StatusId, i.BillingPeriodStart, i.BillingPeriodEnd, i.IssuedOn, i.DueOn,
       CASE WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86) THEN N'dead' ELSE N'LIVE' END AS InvoiceState
FROM dbo.WN_Invoices i WHERE i.BookingId = @BookingId ORDER BY i.BillingPeriodStart;
-- The month recurring billing picks next (same rule as WN_Billing_GetDueBookings: the day after the latest live invoice)
SELECT TOP 1 N'after: next billed month' AS [Grid], DATEADD(DAY, 1, i.BillingPeriodEnd) AS NextPeriodStart, i.InvoiceNumber AS AfterInvoice
FROM dbo.WN_Invoices i
WHERE i.BookingId = @BookingId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86) AND i.BillingPeriodEnd IS NOT NULL
ORDER BY i.BillingPeriodEnd DESC, i.Id DESC;

IF @Apply = 1
BEGIN
    COMMIT TRANSACTION;
    SELECT N'FIX_04: SAVED.' AS Result;
END
ELSE
BEGIN
    ROLLBACK TRANSACTION;
    SELECT N'FIX_04: DRY RUN, rolled back. Set @Apply = 1 to save.' AS Result;
END
GO

/* ---- UNDO (run only after FIX_04 was saved): moves the same rows forward one year again --------------------------------
-- Compare with the "before" grids first: a booking date that was already in 2026 before FIX_04 (so not moved) must be
-- left out of this undo, or it is moved forward by mistake.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @Guid UNIQUEIDENTIFIER = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = 79);
DECLARE @From DATETIME2 = '2026-09-01';   -- the moved dates start here
UPDATE dbo.WN_Bookings SET
    StartOn            = CASE WHEN StartOn            >= @From THEN DATEADD(YEAR, 1, StartOn)            ELSE StartOn END,
    EndOn              = CASE WHEN EndOn              >= @From THEN DATEADD(YEAR, 1, EndOn)              ELSE EndOn END,
    BillingPeriodStart = CASE WHEN BillingPeriodStart >= @From THEN DATEADD(YEAR, 1, BillingPeriodStart) ELSE BillingPeriodStart END,
    BillingPeriodEnd   = CASE WHEN BillingPeriodEnd   >= @From THEN DATEADD(YEAR, 1, BillingPeriodEnd)   ELSE BillingPeriodEnd END,
    NextBillingDate    = CASE WHEN NextBillingDate    >= @From THEN DATEADD(YEAR, 1, NextBillingDate)    ELSE NextBillingDate END,
    ValidityDate       = CASE WHEN ValidityDate       >= @From THEN DATEADD(YEAR, 1, ValidityDate)       ELSE ValidityDate END
WHERE Id = 79;
UPDATE dbo.WN_BookingDetails SET
    StartDateTime = CASE WHEN StartDateTime >= @From THEN DATEADD(YEAR, 1, StartDateTime) ELSE StartDateTime END,
    EndDateTime   = CASE WHEN EndDateTime   >= @From THEN DATEADD(YEAR, 1, EndDateTime)   ELSE EndDateTime END
WHERE BookingGuid = @Guid;
-- Check DueOn against the "before: invoice" grid: put back only the DueOn values that were moved.
UPDATE dbo.WN_Invoices SET
    BillingPeriodStart = DATEADD(YEAR, 1, BillingPeriodStart),
    BillingPeriodEnd   = DATEADD(YEAR, 1, BillingPeriodEnd)
WHERE Id IN (79, 99, 222, 275);
COMMIT TRANSACTION;
---------------------------------------------------------------------------------------------------------------------- */
