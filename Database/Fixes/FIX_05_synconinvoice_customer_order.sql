-- =====================================================================================================================
-- FIX_05: dbo.WN_CustomersVendors_SyncOnInvoice picks the right customer.
-- Bug: the customer lookup is TOP 1 with no ORDER BY over four ORs: Id = @CustomerId, login = @UserId, the login's email,
-- and the booking's CURRENT code. When they point at two customers, the one returned is left to chance (usually the lowest Id).
-- Case (live, 23 Dec 2026): customer change of booking 107 to Yasir (WN00160, Id 170) picked Worknest (WN00109, Id 109, the
-- booking's old code). Worknest already had a party, so no party was made for Yasir and the change failed with
-- "The new customer's accounting record could not be created". Party 45 was then made by hand.
-- Change: the same WHERE, plus an ORDER BY on that one statement:
--   1. Id = @CustomerId          (customer change passes the NEW customer here: it now always wins)
--   2. the booking's own code     (invoice procedures pass @CustomerId NULL: the booking's customer wins, as on the invoice email)
--   3. login = @UserId
--   4. the login's email
--   then the lowest Id.
-- Nothing else in the procedure changes. The script patches the LIVE text: it finds the one lookup line, adds the ORDER BY,
-- and runs the result as ALTER. So it is safe when live differs from the repository elsewhere in the procedure.
-- Stops, changing nothing, when the procedure is missing, the lookup line is not there exactly once, or FIX_05 is already in.
--
-- Run CHK_07 first: grid 2 is the undo copy of the live text, grid 4 lists the bookings whose pick changes.
-- DRY RUN by default (@Apply = 0): shows the patched lines, then rolls back. Set @Apply = 1 to save.
-- Run on SAC400 first, then live. Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS default).
-- Undo: run CHK_07 grid 2's SyncOnInvoice text with its first CREATE changed to CREATE OR ALTER.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Apply BIT = 0;   -- 0 = dry run (rolls back), 1 = save

DECLARE @Old NVARCHAR(MAX) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_CustomersVendors_SyncOnInvoice'));
DECLARE @Anchor NVARCHAR(400) =
    N'OR (c.Code IS NOT NULL AND c.Code = (SELECT TOP 1 CustomerCode FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId));';
DECLARE @NewLines NVARCHAR(MAX) =
    N'OR (c.Code IS NOT NULL AND c.Code = (SELECT TOP 1 CustomerCode FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId))' + NCHAR(13) + NCHAR(10) +
    N'    -- FIX_05: a fixed order. The customer asked for first, then the booking''s own customer, then the login, then the email.' + NCHAR(13) + NCHAR(10) +
    N'    ORDER BY CASE WHEN @CustomerId IS NOT NULL AND c.Id = @CustomerId THEN 0' + NCHAR(13) + NCHAR(10) +
    N'                  WHEN c.Code IS NOT NULL AND c.Code = (SELECT TOP 1 CustomerCode FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId) THEN 1' + NCHAR(13) + NCHAR(10) +
    N'                  WHEN c.UserId IS NOT NULL AND c.UserId = @UserId THEN 2' + NCHAR(13) + NCHAR(10) +
    N'                  ELSE 3 END,' + NCHAR(13) + NCHAR(10) +
    N'             c.Id;';

-- ---- checks ----------------------------------------------------------------------------------------------------------
IF @Old IS NULL
    THROW 50551, N'FIX_05: dbo.WN_CustomersVendors_SyncOnInvoice is not on this database. Nothing was changed.', 1;
IF @Old LIKE N'%FIX_05%'
    THROW 50552, N'FIX_05: the procedure already has FIX_05. Nothing was changed.', 1;

DECLARE @Pos INT = CHARINDEX(@Anchor, @Old);
IF @Pos = 0
    THROW 50553, N'FIX_05: the lookup line is not in the live text (live differs from the repository). Nothing was changed.', 1;
IF CHARINDEX(@Anchor, @Old, @Pos + 1) > 0
    THROW 50554, N'FIX_05: the lookup line is in the live text more than once. Nothing was changed.', 1;

-- The header: from the first CREATE ... PROCEDURE, written as ALTER PROCEDURE (works for CREATE and CREATE OR ALTER)
DECLARE @CreatePos INT = PATINDEX(N'%CREATE%PROCEDURE%', @Old);
DECLARE @ProcPos   INT = CHARINDEX(N'PROCEDURE', @Old, @CreatePos);
IF @CreatePos = 0 OR @ProcPos = 0 OR @ProcPos > @Pos
    THROW 50555, N'FIX_05: could not find CREATE PROCEDURE in the live text. Nothing was changed.', 1;

DECLARE @New NVARCHAR(MAX) = STUFF(@Old, @Pos, LEN(@Anchor), @NewLines);
SET @New = N'ALTER ' + SUBSTRING(@New, @ProcPos, LEN(@New));

-- ---- before ----------------------------------------------------------------------------------------------------------
SELECT N'before' AS [When], SUBSTRING(@Old, @Pos - 700, 900) AS LookupStatement;

-- ---- change ----------------------------------------------------------------------------------------------------------
BEGIN TRANSACTION;

EXEC sys.sp_executesql @New;

-- ---- after -----------------------------------------------------------------------------------------------------------
DECLARE @Now NVARCHAR(MAX) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_CustomersVendors_SyncOnInvoice'));
SELECT N'after' AS [When], SUBSTRING(@Now, CHARINDEX(N'FIX_05: a fixed order', @Now) - 900, 1500) AS LookupStatement;

SELECT CASE WHEN @Now LIKE N'%FIX_05: a fixed order%' THEN 1 ELSE 0 END AS HasFix05,
       LEN(@Old) AS CharsBefore, LEN(@Now) AS CharsAfter,
       CASE WHEN @Apply = 1 THEN N'SAVED' ELSE N'DRY RUN: rolled back, set @Apply = 1 to save' END AS Result;

IF @Apply = 1 COMMIT TRANSACTION; ELSE ROLLBACK TRANSACTION;
