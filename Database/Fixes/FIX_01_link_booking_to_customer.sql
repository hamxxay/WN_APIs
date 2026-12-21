-- =====================================================================================================================
-- FIX_01: link a booking, its invoices and their ledger entries to the booking's real customer.
-- Case (live, Dec 2026): booking 86 was saved with no CustomerCode under login 183; customer WN00082 is login 102.
--   * Its first invoice (INV-2026-00133) was posted to WN00082's accounting party (CustomersVendors 31).
--   * Its monthly invoices (INV-REC-86-...) found no customer: they went to a party with no code (32), and approval says the
--     customer "has no email address" (dbo.WN_GetInvoiceEmailData finds no customer record). Every next month would do the same.
-- What this does, for @BookingId only:
--   1. WN_Bookings.CustomerCode and WN_Invoices.CustomerCode: filled with @CustomerCode where EMPTY (never overwritten).
--   2. CustomerLedger rows on @FromPartyId that belong to the booking's invoices (RefId/RefNo = the invoice) or to receipts of
--      those invoices (RefId/RefNo = the receipt): moved to the customer's party (CustomersVendors.Code = @CustomerCode).
--      Amounts, dates and descriptions are not touched; rows on @FromPartyId for anything else stay where they are (listed).
--   3. WN_FeeReceipts.CustomerIdGUID of those receipts: filled with the customer's IdGUID where EMPTY.
--   Not changed: the booking's login (UserId), the general ledger (Ledgers / Vouchers), party @FromPartyId itself.
-- Checks first: booking exists and has no code, the customer exists and has an email, its party exists, @FromPartyId exists,
-- has no code and is not the customer's party. One transaction.
-- DRY RUN by default (@Apply = 0): shows what would change, then rolls back. Set @Apply = 1 to save.
-- Undo: the "before" grids list every row with its old value.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @BookingId    INT          = 86;
DECLARE @CustomerCode NVARCHAR(50) = N'WN00082';
DECLARE @FromPartyId  INT          = 32;     -- the party with no code the monthly invoices went to
DECLARE @Apply        BIT          = 1;      -- 0 = dry run (rolls back), 1 = save

-- ---- checks ----------------------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM dbo.WN_Bookings WHERE Id = @BookingId)
    THROW 50201, N'FIX_01: the booking is not on this database. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_Bookings WHERE Id = @BookingId AND ISNULL(CustomerCode, N'') <> N'')
    THROW 50202, N'FIX_01: the booking already has a customer code. Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.WN_Customers WHERE Code = @CustomerCode AND LTRIM(RTRIM(ISNULL(Email, N''))) <> N'')
    THROW 50203, N'FIX_01: the customer is not there or has no email. Nothing was changed.', 1;

-- The customer's party: the one the invoice and receipt procedures pick for this code (TOP 1 ... ORDER BY Id DESC)
DECLARE @ToPartyId INT = (SELECT TOP 1 Id FROM dbo.CustomersVendors WHERE Code = @CustomerCode ORDER BY Id DESC);
IF @ToPartyId IS NULL
    THROW 50204, N'FIX_01: the customer has no accounting party (CustomersVendors). Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.CustomersVendors WHERE Id = @FromPartyId AND ISNULL(Code, N'') = N'')
    THROW 50205, N'FIX_01: @FromPartyId is not there or has a code (only a party with no code is moved from). Nothing was changed.', 1;
IF @FromPartyId = @ToPartyId
    THROW 50206, N'FIX_01: @FromPartyId is the customer''s own party. Nothing was changed.', 1;

DECLARE @CustomerGuid UNIQUEIDENTIFIER = (SELECT TOP 1 IdGUID FROM dbo.WN_Customers WHERE Code = @CustomerCode ORDER BY Id);

-- ---- what belongs to the booking --------------------------------------------------------------------------------------
DECLARE @Inv TABLE (Id INT PRIMARY KEY, InvoiceNumber NVARCHAR(100), PublicId UNIQUEIDENTIFIER);
INSERT INTO @Inv SELECT Id, InvoiceNumber, PublicId FROM dbo.WN_Invoices WHERE BookingId = @BookingId;

DECLARE @Rcp TABLE (Id INT PRIMARY KEY, Code NVARCHAR(100));
INSERT INTO @Rcp SELECT r.Id, r.Code FROM dbo.WN_FeeReceipts r JOIN @Inv i ON i.PublicId = r.InvoiceIdGUID;

DECLARE @Move TABLE (Id INT PRIMARY KEY);
INSERT INTO @Move
SELECT cl.Id FROM dbo.CustomerLedger cl
WHERE cl.CustomerVendorId = @FromPartyId
  AND (EXISTS (SELECT 1 FROM @Inv i WHERE i.Id = cl.RefId AND i.InvoiceNumber = cl.RefNo)
    OR EXISTS (SELECT 1 FROM @Rcp r WHERE r.Id = cl.RefId AND r.Code = cl.RefNo));

-- ---- before ----------------------------------------------------------------------------------------------------------
SELECT N'booking' AS [Row], b.Id, b.CustomerCode, b.UserId FROM dbo.WN_Bookings b WHERE b.Id = @BookingId
UNION ALL
SELECT N'invoice ' + i.InvoiceNumber, i.Id, i.CustomerCode, i.UserId FROM dbo.WN_Invoices i WHERE i.BookingId = @BookingId;

SELECT N'ledger row to move' AS [Row], cl.Id, cl.RefNo, cl.CustomerVendorId AS PartyNow, @ToPartyId AS PartyAfter, cl.Debit, cl.Credit, cl.LedgerDate
FROM dbo.CustomerLedger cl JOIN @Move m ON m.Id = cl.Id ORDER BY cl.LedgerDate, cl.Id;

SELECT N'left on party ' + CAST(@FromPartyId AS NVARCHAR(10)) + N' (not this booking)' AS [Row], cl.Id, cl.RefNo, cl.Debit, cl.Credit, cl.LedgerDate
FROM dbo.CustomerLedger cl
WHERE cl.CustomerVendorId = @FromPartyId AND NOT EXISTS (SELECT 1 FROM @Move m WHERE m.Id = cl.Id)
ORDER BY cl.LedgerDate, cl.Id;

SELECT N'receipt' AS [Row], r.Id, r.Code, fr.CustomerIdGUID AS CustomerGuidNow
FROM @Rcp r JOIN dbo.WN_FeeReceipts fr ON fr.Id = r.Id ORDER BY r.Id;

-- ---- change ----------------------------------------------------------------------------------------------------------
BEGIN TRANSACTION;

UPDATE dbo.WN_Bookings SET CustomerCode = @CustomerCode WHERE Id = @BookingId AND ISNULL(CustomerCode, N'') = N'';
DECLARE @Bookings INT = @@ROWCOUNT;

UPDATE dbo.WN_Invoices SET CustomerCode = @CustomerCode WHERE BookingId = @BookingId AND ISNULL(CustomerCode, N'') = N'';
DECLARE @Invoices INT = @@ROWCOUNT;

UPDATE cl SET cl.CustomerVendorId = @ToPartyId
FROM dbo.CustomerLedger cl JOIN @Move m ON m.Id = cl.Id
WHERE cl.CustomerVendorId = @FromPartyId;
DECLARE @Ledger INT = @@ROWCOUNT;

UPDATE fr SET fr.CustomerIdGUID = @CustomerGuid
FROM dbo.WN_FeeReceipts fr JOIN @Rcp r ON r.Id = fr.Id
WHERE fr.CustomerIdGUID IS NULL AND @CustomerGuid IS NOT NULL;
DECLARE @Receipts INT = @@ROWCOUNT;

-- ---- after -----------------------------------------------------------------------------------------------------------
SELECT @Bookings AS BookingsLinked, @Invoices AS InvoicesLinked, @Ledger AS LedgerRowsMoved, @Receipts AS ReceiptsLinked,
       @ToPartyId AS CustomerParty,
       CASE WHEN @Apply = 1 THEN N'SAVED' ELSE N'DRY RUN: rolled back, set @Apply = 1 to save' END AS Result;

-- Where each invoice of the booking is emailed now (same lookup as dbo.WN_GetInvoiceEmailData) and which party holds it
SELECT i.InvoiceNumber, c.Code AS EmailedCustomer,
       CASE WHEN LTRIM(RTRIM(ISNULL(c.Email, N''))) <> N'' THEN N'will be emailed' ELSE N'STILL NO EMAIL' END AS EmailCheck,
       (SELECT STRING_AGG(CAST(x.CustomerVendorId AS NVARCHAR(10)), N',') FROM (SELECT DISTINCT cl.CustomerVendorId FROM dbo.CustomerLedger cl
         WHERE cl.RefId = i.Id AND cl.RefNo = i.InvoiceNumber) x) AS LedgerParty
FROM dbo.WN_Invoices i
LEFT JOIN dbo.WN_Bookings b ON b.Id = i.BookingId
OUTER APPLY (
    SELECT TOP 1 cu.Code, cu.Email FROM dbo.WN_Customers cu
    WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> N'' AND cu.Code = b.CustomerCode) OR cu.UserId = i.UserId
    ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
) c
WHERE i.BookingId = @BookingId
ORDER BY i.Id;

IF @Apply = 1 COMMIT TRANSACTION; ELSE ROLLBACK TRANSACTION;
