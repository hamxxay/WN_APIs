-- =====================================================================================================================
-- FIX_06: accounting party 2 (WN00059, Harrington GeoSciences Pakistan) gets its own customer's email.
-- Case (live, Dec 2026, found by CHK_07 / CHK_08): party 2 carries the email of customer WN00100 (Muhammad Hamza), not of
-- WN00059 (Muhammad Shahnawaz / Harrington). dbo.WN_CustomersVendors_SyncOnInvoice skips making a party when the email OR
-- the code is already on one, so WN00100 can never get a party of its own while party 2 holds his email.
-- What this does: CustomersVendors.Email of party 2 := WN_Customers.Email of WN00059. Nothing else.
-- Stops, changing nothing, when: party 2 is missing or no longer has code WN00059, its email is no longer WN00100's
-- (already fixed or changed by someone), WN00059 has no email, or another party already has WN00059's email.
-- DRY RUN by default (@Apply = 0): shows before / after, then rolls back. Set @Apply = 1 to save.
-- Run on SAC400 first, then live. Undo: the "before" grid has the old email.
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @PartyId   INT          = 2;
DECLARE @OwnCode   NVARCHAR(50) = N'WN00059';   -- the party's customer
DECLARE @OtherCode NVARCHAR(50) = N'WN00100';   -- the customer whose email the party has now
DECLARE @Apply     BIT          = 0;            -- 0 = dry run (rolls back), 1 = save

DECLARE @PartyCode NVARCHAR(50), @PartyEmail NVARCHAR(255);
SELECT @PartyCode = Code, @PartyEmail = Email FROM dbo.CustomersVendors WHERE Id = @PartyId;

DECLARE @OwnEmail   NVARCHAR(255) = (SELECT LTRIM(RTRIM(Email)) FROM dbo.WN_Customers WHERE Code = @OwnCode);
DECLARE @OtherEmail NVARCHAR(255) = (SELECT LTRIM(RTRIM(Email)) FROM dbo.WN_Customers WHERE Code = @OtherCode);

-- ---- checks ----------------------------------------------------------------------------------------------------------
IF @PartyCode IS NULL
    THROW 50601, N'FIX_06: party 2 is not on this database. Nothing was changed.', 1;
IF @PartyCode <> @OwnCode
    THROW 50602, N'FIX_06: party 2 no longer has code WN00059. Nothing was changed.', 1;
IF LOWER(LTRIM(RTRIM(ISNULL(@PartyEmail, N'')))) <> LOWER(ISNULL(@OtherEmail, N'#'))
    THROW 50603, N'FIX_06: party 2''s email is no longer WN00100''s (already fixed?). Nothing was changed.', 1;
IF ISNULL(@OwnEmail, N'') = N''
    THROW 50604, N'FIX_06: customer WN00059 has no email. Nothing was changed.', 1;
IF EXISTS (SELECT 1 FROM dbo.CustomersVendors WHERE Id <> @PartyId AND LOWER(LTRIM(RTRIM(Email))) = LOWER(@OwnEmail))
    THROW 50605, N'FIX_06: another party already has WN00059''s email. Nothing was changed.', 1;

-- ---- before (save: undo record) --------------------------------------------------------------------------------------
SELECT N'before' AS [When], cv.Id, cv.Code, cv.Name, cv.Email FROM dbo.CustomersVendors cv WHERE cv.Id = @PartyId;

-- ---- change ----------------------------------------------------------------------------------------------------------
BEGIN TRANSACTION;

UPDATE dbo.CustomersVendors SET Email = @OwnEmail WHERE Id = @PartyId AND Code = @OwnCode;
DECLARE @Rows INT = @@ROWCOUNT;

-- ---- after -----------------------------------------------------------------------------------------------------------
SELECT N'after' AS [When], cv.Id, cv.Code, cv.Name, cv.Email, @Rows AS RowsChanged,
       CASE WHEN @Apply = 1 THEN N'SAVED' ELSE N'DRY RUN: rolled back, set @Apply = 1 to save' END AS Result
FROM dbo.CustomersVendors cv WHERE cv.Id = @PartyId;

-- WN00100's email is now free: 0 = his next invoice (or a customer change) can make his own party
SELECT @OtherCode AS Customer, @OtherEmail AS Email,
       (SELECT COUNT(*) FROM dbo.CustomersVendors WHERE LOWER(LTRIM(RTRIM(Email))) = LOWER(@OtherEmail) OR Code = @OtherCode) AS PartiesBlockingHim;

IF @Apply = 1 COMMIT TRANSACTION; ELSE ROLLBACK TRANSACTION;
