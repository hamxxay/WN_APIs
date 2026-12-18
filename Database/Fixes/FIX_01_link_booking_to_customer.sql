-- =====================================================================================================================
-- FIX_01: link a booking (and its invoices) to its customer record when the booking has no customer code.
-- Why: an invoice is emailed to the email of the customer record found by the booking's CustomerCode, else by the invoice's
-- login (dbo.WN_GetInvoiceEmailData). Booking 86 (INV-REC-86-20270101) has no CustomerCode and its login (183) is not the
-- login of customer WN00082 (102), so no customer record is found and approval says "has no email address".
-- What: fills the EMPTY CustomerCode of the booking and of its invoices with @CustomerCode. Nothing else: the booking's login
-- (UserId) is not changed, a code that is already there is never overwritten.
-- Safe: checks first (booking exists, has no code, the customer exists and has an email), one transaction.
-- DRY RUN by default (@Apply = 0): shows what would change, then rolls back. Set @Apply = 1 to save.
-- Undo: the first grid lists the rows before the change; set their CustomerCode back to NULL.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @BookingId    INT          = 86;
DECLARE @CustomerCode NVARCHAR(50) = N'WN00082';
DECLARE @Apply        BIT          = 0;    -- 0 = dry run (rolls back), 1 = save

-- Before
SELECT N'booking' AS [Row], b.Id, b.CustomerCode, b.UserId FROM dbo.WN_Bookings b WHERE b.Id = @BookingId
UNION ALL
SELECT N'invoice ' + i.InvoiceNumber, i.Id, i.CustomerCode, i.UserId FROM dbo.WN_Invoices i WHERE i.BookingId = @BookingId;

IF NOT EXISTS (SELECT 1 FROM dbo.WN_Bookings WHERE Id = @BookingId)
    THROW 50201, N'FIX_01: the booking is not on this database. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.WN_Bookings WHERE Id = @BookingId AND ISNULL(CustomerCode, N'') <> N'')
    THROW 50202, N'FIX_01: the booking already has a customer code. Nothing was changed.', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.WN_Customers WHERE Code = @CustomerCode AND LTRIM(RTRIM(ISNULL(Email, N''))) <> N'')
    THROW 50203, N'FIX_01: the customer is not there or has no email. Nothing was changed.', 1;

BEGIN TRANSACTION;

UPDATE dbo.WN_Bookings SET CustomerCode = @CustomerCode
WHERE Id = @BookingId AND ISNULL(CustomerCode, N'') = N'';
DECLARE @Bookings INT = @@ROWCOUNT;

UPDATE dbo.WN_Invoices SET CustomerCode = @CustomerCode
WHERE BookingId = @BookingId AND ISNULL(CustomerCode, N'') = N'';
DECLARE @Invoices INT = @@ROWCOUNT;

SELECT @Bookings AS BookingsLinked, @Invoices AS InvoicesLinked,
       CASE WHEN @Apply = 1 THEN N'SAVED' ELSE N'DRY RUN: rolled back, set @Apply = 1 to save' END AS Result;

-- After: the customer each invoice of the booking is now emailed to (same lookup as dbo.WN_GetInvoiceEmailData)
SELECT i.InvoiceNumber, c.Code AS EmailedCustomer,
       CASE WHEN LTRIM(RTRIM(ISNULL(c.Email, N''))) <> N'' THEN N'will be emailed' ELSE N'STILL NO EMAIL' END AS EmailCheck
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
