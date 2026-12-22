-- =====================================================================================================================
-- FIX_02: link bookings, their invoices and their ledger entries to the bookings' real customer (FIX_01 for several bookings,
-- with the wrong accounting party found by the script).
-- Case (live, Dec 2026): customer WN00079 (Qasim Khan, login 99). Bookings 87 (Office 318, transferred) and 106 (Office 304,
-- the transfer of 87) have no CustomerCode and login 184, so nothing ties them to WN00079: a sales login of their location
-- (F-7, location 2) does not see him in KYC, and their invoices may have been posted to an accounting party with no code.
-- What this does, for the bookings in @BookingIds only:
--   1. WN_Bookings.CustomerCode and WN_Invoices.CustomerCode: filled with @CustomerCode where EMPTY (never overwritten).
--   2. CustomerLedger rows of the bookings' invoices (RefId/RefNo = the invoice) and of receipts of those invoices (RefId/RefNo =
--      the receipt) that sit on a party WITH NO CODE: moved to the customer's party (CustomersVendors.Code = @CustomerCode).
--      Amounts, dates and descriptions are not touched. Rows already on the customer's party stay.
--   3. WN_FeeReceipts.CustomerIdGUID of those receipts: filled with the customer's IdGUID where EMPTY.
--   Not changed: the bookings' login (UserId), the general ledger (Ledgers / Vouchers), the nameless parties themselves (anything
--   else on them stays and is listed).
-- Stops, changing nothing, when: a booking is missing or already has a code, the customer is missing or has no email, the customer
-- has no party, or a row of these invoices / receipts sits on ANOTHER CUSTOMER'S party (a party with a code): that needs a person.
-- DRY RUN by default (@Apply = 0): shows what would change, then rolls back. Set @Apply = 1 to save.
-- Undo: the "before" grids list every row with its old value.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @BookingIds   NVARCHAR(400) = N'87,106';   -- comma separated
DECLARE @CustomerCode NVARCHAR(50)  = N'WN00079';
DECLARE @Apply        BIT           = 0;           -- 0 = dry run (rolls back), 1 = save

DECLARE @Bk TABLE (Id INT PRIMARY KEY);
INSERT INTO @Bk SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@BookingIds, N',')
WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) IS NOT NULL;

-- ---- checks ----------------------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM @Bk)
    THROW 50211, N'FIX_02: @BookingIds has no booking id. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM @Bk k WHERE NOT EXISTS (SELECT 1 FROM dbo.WN_Bookings b WHERE b.Id = k.Id))
    THROW 50212, N'FIX_02: a booking is not on this database. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_Bookings b JOIN @Bk k ON k.Id = b.Id WHERE ISNULL(b.CustomerCode, N'') <> N'')
    THROW 50213, N'FIX_02: a booking already has a customer code. Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.WN_Customers WHERE Code = @CustomerCode AND LTRIM(RTRIM(ISNULL(Email, N''))) <> N'')
    THROW 50214, N'FIX_02: the customer is not there or has no email. Nothing was changed.', 1;

-- The customer's party: the one the invoice and receipt procedures pick for this code (TOP 1 ... ORDER BY Id DESC)
DECLARE @ToPartyId INT = (SELECT TOP 1 Id FROM dbo.CustomersVendors WHERE Code = @CustomerCode ORDER BY Id DESC);
IF @ToPartyId IS NULL
    THROW 50215, N'FIX_02: the customer has no accounting party (CustomersVendors). Nothing was changed.', 1;
DECLARE @CustomerGuid UNIQUEIDENTIFIER = (SELECT TOP 1 IdGUID FROM dbo.WN_Customers WHERE Code = @CustomerCode ORDER BY Id);

-- ---- what belongs to the bookings ------------------------------------------------------------------------------------
DECLARE @Inv TABLE (Id INT PRIMARY KEY, InvoiceNumber NVARCHAR(100), PublicId UNIQUEIDENTIFIER);
INSERT INTO @Inv SELECT i.Id, i.InvoiceNumber, i.PublicId FROM dbo.WN_Invoices i JOIN @Bk k ON k.Id = i.BookingId;

DECLARE @Rcp TABLE (Id INT PRIMARY KEY, Code NVARCHAR(100));
INSERT INTO @Rcp SELECT r.Id, r.Code FROM dbo.WN_FeeReceipts r JOIN @Inv i ON i.PublicId = r.InvoiceIdGUID;

-- Every ledger row of those invoices and receipts, with the party it is on now
DECLARE @Rows TABLE (Id INT PRIMARY KEY, PartyId INT, PartyCode NVARCHAR(50));
INSERT INTO @Rows
SELECT cl.Id, cl.CustomerVendorId, NULLIF(LTRIM(RTRIM(cv.Code)), N'')
FROM dbo.CustomerLedger cl
LEFT JOIN dbo.CustomersVendors cv ON cv.Id = cl.CustomerVendorId
WHERE EXISTS (SELECT 1 FROM @Inv i WHERE i.Id = cl.RefId AND i.InvoiceNumber = cl.RefNo)
   OR EXISTS (SELECT 1 FROM @Rcp r WHERE r.Id = cl.RefId AND r.Code = cl.RefNo);

-- ---- before ----------------------------------------------------------------------------------------------------------
SELECT N'booking' AS [Row], b.Id, b.CustomerCode, b.UserId FROM dbo.WN_Bookings b JOIN @Bk k ON k.Id = b.Id
UNION ALL
SELECT N'invoice ' + i.InvoiceNumber, i.Id, i.CustomerCode, i.UserId FROM dbo.WN_Invoices i JOIN @Bk k ON k.Id = i.BookingId
ORDER BY [Row];

SELECT CASE WHEN r.PartyId = @ToPartyId THEN N'ledger row already right'
            WHEN r.PartyCode IS NULL THEN N'ledger row to move'
            ELSE N'ON ANOTHER CUSTOMER''S PARTY' END AS [Row],
       cl.Id, cl.RefNo, r.PartyId AS PartyNow, r.PartyCode,
       CASE WHEN r.PartyId <> @ToPartyId AND r.PartyCode IS NULL THEN @ToPartyId END AS PartyAfter,
       cl.Debit, cl.Credit, cl.LedgerDate
FROM @Rows r JOIN dbo.CustomerLedger cl ON cl.Id = r.Id
ORDER BY cl.LedgerDate, cl.Id;

IF EXISTS (SELECT 1 FROM @Rows WHERE PartyId <> @ToPartyId AND PartyCode IS NOT NULL)
    THROW 50216, N'FIX_02: some of these ledger rows are on another customer''s party (see the grid). Nothing was changed.', 1;

SELECT N'left on a nameless party (not these bookings)' AS [Row], cl.Id, cl.CustomerVendorId AS PartyId, cl.RefNo, cl.Debit, cl.Credit, cl.LedgerDate
FROM dbo.CustomerLedger cl
WHERE cl.CustomerVendorId IN (SELECT PartyId FROM @Rows WHERE PartyId <> @ToPartyId)
  AND NOT EXISTS (SELECT 1 FROM @Rows r WHERE r.Id = cl.Id)
ORDER BY cl.LedgerDate, cl.Id;

SELECT N'receipt' AS [Row], r.Id, r.Code, fr.CustomerIdGUID AS CustomerGuidNow
FROM @Rcp r JOIN dbo.WN_FeeReceipts fr ON fr.Id = r.Id ORDER BY r.Id;

-- ---- change ----------------------------------------------------------------------------------------------------------
BEGIN TRANSACTION;

UPDATE b SET b.CustomerCode = @CustomerCode FROM dbo.WN_Bookings b JOIN @Bk k ON k.Id = b.Id WHERE ISNULL(b.CustomerCode, N'') = N'';
DECLARE @Bookings INT = @@ROWCOUNT;

UPDATE i SET i.CustomerCode = @CustomerCode FROM dbo.WN_Invoices i JOIN @Bk k ON k.Id = i.BookingId WHERE ISNULL(i.CustomerCode, N'') = N'';
DECLARE @Invoices INT = @@ROWCOUNT;

UPDATE cl SET cl.CustomerVendorId = @ToPartyId
FROM dbo.CustomerLedger cl JOIN @Rows r ON r.Id = cl.Id
WHERE r.PartyId <> @ToPartyId AND r.PartyCode IS NULL AND cl.CustomerVendorId = r.PartyId;
DECLARE @Ledger INT = @@ROWCOUNT;

UPDATE fr SET fr.CustomerIdGUID = @CustomerGuid
FROM dbo.WN_FeeReceipts fr JOIN @Rcp r ON r.Id = fr.Id
WHERE fr.CustomerIdGUID IS NULL AND @CustomerGuid IS NOT NULL;
DECLARE @Receipts INT = @@ROWCOUNT;

-- ---- after -----------------------------------------------------------------------------------------------------------
SELECT @Bookings AS BookingsLinked, @Invoices AS InvoicesLinked, @Ledger AS LedgerRowsMoved, @Receipts AS ReceiptsLinked,
       @ToPartyId AS CustomerParty,
       CASE WHEN @Apply = 1 THEN N'SAVED' ELSE N'DRY RUN: rolled back, set @Apply = 1 to save' END AS Result;

-- Where each invoice is emailed now (same lookup as dbo.WN_GetInvoiceEmailData) and which party holds it
SELECT i.BookingId, i.InvoiceNumber, c.Code AS EmailedCustomer,
       CASE WHEN LTRIM(RTRIM(ISNULL(c.Email, N''))) <> N'' THEN N'will be emailed' ELSE N'STILL NO EMAIL' END AS EmailCheck,
       (SELECT STRING_AGG(CAST(x.CustomerVendorId AS NVARCHAR(10)), N',') FROM (SELECT DISTINCT cl.CustomerVendorId FROM dbo.CustomerLedger cl
         WHERE cl.RefId = i.Id AND cl.RefNo = i.InvoiceNumber) x) AS LedgerParty
FROM dbo.WN_Invoices i
JOIN @Bk k ON k.Id = i.BookingId
LEFT JOIN dbo.WN_Bookings b ON b.Id = i.BookingId
OUTER APPLY (
    SELECT TOP 1 cu.Code, cu.Email FROM dbo.WN_Customers cu
    WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> N'' AND cu.Code = b.CustomerCode) OR cu.UserId = i.UserId
    ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
) c
ORDER BY i.BookingId, i.Id;

IF @Apply = 1 COMMIT TRANSACTION; ELSE ROLLBACK TRANSACTION;
