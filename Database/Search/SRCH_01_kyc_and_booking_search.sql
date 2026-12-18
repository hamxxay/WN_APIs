-- =====================================================================================================================
-- SRCH_01: better search on the KYC list and the booking lists.
--   dbo.WN_Customers_GetKycList     + full name ("Ali Khan"), + CNIC / passport (with or without dashes)
--   dbo.WN_Bookings_GetList         + company, + customer code, + booking number ("123" or "#123")
--   dbo.WN_Bookings_GetListFiltered + the same as WN_Bookings_GetList (the two keep the same search)
--   All three: the search text is trimmed first, so a trailing space no longer finds nothing.
-- Who sees it: the KYC portal (web and mobile), the admin Bookings list, and every booking picker that searches
-- (Adjust Security Deposit, ...).
-- How: each procedure is patched IN PLACE: the new lines are added after an anchor line in the code that is on the
-- server, so any other change made on that server is kept. A procedure already patched (marker SRCH_01) is left alone.
-- An anchor that is not found exactly once stops the script: one transaction, nothing is changed.
-- Safe to run again. Run as ONE statement in DBeaver / SSMS: test database (SAC400) first, live only with permission.
-- The first grid is every procedure as it was: save it as your backup. Undo: run the copies in _undo_2026-12-18
-- (change CREATE PROCEDURE to CREATE OR ALTER PROCEDURE).
-- =====================================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

-- Backup: save this result before going on
SELECT p.name AS [Procedure], OBJECT_DEFINITION(OBJECT_ID(N'dbo.' + p.name)) AS CurrentDefinition
FROM (VALUES (N'WN_Customers_GetKycList'), (N'WN_Bookings_GetList'), (N'WN_Bookings_GetListFiltered')) p(name);

DECLARE @NL NVARCHAR(2) = NCHAR(13) + NCHAR(10);

-- What is added, after which anchor, in order
DECLARE @Patch TABLE (Seq INT IDENTITY(1, 1), Name SYSNAME, Anchor NVARCHAR(400), AddText NVARCHAR(MAX));

DECLARE @Trim NVARCHAR(MAX) = @NL + N'    SET @Search = NULLIF(LTRIM(RTRIM(@Search)), N'''');   -- SRCH_01: trim the search text';

INSERT INTO @Patch (Name, Anchor, AddText) VALUES
(N'WN_Customers_GetKycList', N'SET NOCOUNT ON;', @Trim),
(N'WN_Customers_GetKycList', N'OR c.PhoneNumber LIKE ''%'' + @Search + ''%''',
    @NL + N'            -- SRCH_01: full name ("Ali Khan") and CNIC / passport, with or without dashes'
  + @NL + N'            OR (ISNULL(c.FirstName, N'''') + N'' '' + ISNULL(c.LastName, N'''')) LIKE N''%'' + @Search + N''%'''
  + @NL + N'            OR (REPLACE(@Search, N''-'', N'''') <> N'''' AND REPLACE(c.CnicOrPassport, N''-'', N'''') LIKE N''%'' + REPLACE(@Search, N''-'', N'''') + N''%'')');

DECLARE @BookingSearch NVARCHAR(MAX) =
    @NL + N'           -- SRCH_01: company, customer code and booking number ("123" or "#123")'
  + @NL + N'           OR v.CustomerCompany LIKE ''%'' + @Search + ''%'''
  + @NL + N'           OR v.CustomerCode    LIKE ''%'' + @Search + ''%'''
  + @NL + N'           OR v.BookingId = TRY_CONVERT(INT, REPLACE(@Search, N''#'', N''''))';

INSERT INTO @Patch (Name, Anchor, AddText) VALUES
(N'WN_Bookings_GetList',         N'SET NOCOUNT ON;', @Trim),
(N'WN_Bookings_GetList',         N'OR v.ChallanNumber LIKE ''%'' + @Search + ''%''', @BookingSearch),
(N'WN_Bookings_GetListFiltered', N'SET NOCOUNT ON;', @Trim),
(N'WN_Bookings_GetListFiltered', N'OR v.ChallanNumber LIKE ''%'' + @Search + ''%''', @BookingSearch);

IF EXISTS (SELECT 1 FROM (SELECT DISTINCT Name FROM @Patch) p WHERE OBJECT_ID(N'dbo.' + p.Name, N'P') IS NULL)
    THROW 50190, N'SRCH_01: a procedure to patch is not on this database: wrong database? Nothing was changed.', 1;

DECLARE @Result TABLE (Name SYSNAME, Action NVARCHAR(200));
DECLARE @Name SYSNAME, @Def NVARCHAR(MAX), @Seq INT, @Anchor NVARCHAR(400), @Add NVARCHAR(MAX), @Pos INT, @Count INT, @Proc INT;

BEGIN TRANSACTION;

DECLARE procs CURSOR LOCAL FAST_FORWARD FOR SELECT DISTINCT Name FROM @Patch;
OPEN procs;
FETCH NEXT FROM procs INTO @Name;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @Def = OBJECT_DEFINITION(OBJECT_ID(N'dbo.' + @Name));
    IF CHARINDEX(N'SRCH_01', @Def) > 0
        INSERT INTO @Result VALUES (@Name, N'already patched: left alone');
    ELSE
    BEGIN
        SET @Seq = 0;
        WHILE 1 = 1
        BEGIN
            SELECT TOP 1 @Seq = Seq, @Anchor = Anchor, @Add = AddText FROM @Patch WHERE Name = @Name AND Seq > @Seq ORDER BY Seq;
            IF @@ROWCOUNT = 0 BREAK;
            SET @Count = (DATALENGTH(@Def) - DATALENGTH(REPLACE(@Def, @Anchor, N''))) / DATALENGTH(@Anchor);
            IF @Count <> 1
            BEGIN
                DECLARE @Msg NVARCHAR(400) = N'SRCH_01: in dbo.' + @Name + N' the line "' + @Anchor + N'" is there '
                    + CAST(@Count AS NVARCHAR(10)) + N' times (1 expected). Nothing was changed.';
                THROW 50191, @Msg, 1;
            END;
            SET @Pos = CHARINDEX(@Anchor, @Def);
            SET @Def = STUFF(@Def, @Pos + DATALENGTH(@Anchor) / 2, 0, @Add);
        END;

        -- CREATE [OR ALTER] PROCEDURE ... -> ALTER PROCEDURE ...
        SET @Proc = PATINDEX(N'%PROCEDURE%', @Def);
        IF @Proc = 0 OR @Proc > 40 OR LTRIM(REPLACE(REPLACE(LEFT(@Def, 6), NCHAR(13), N''), NCHAR(10), N'')) NOT LIKE N'CREATE%'
            THROW 50192, N'SRCH_01: a procedure does not start with CREATE PROCEDURE. Nothing was changed.', 1;
        SET @Def = N'ALTER ' + SUBSTRING(@Def, @Proc, LEN(@Def));

        EXEC sys.sp_executesql @Def;
        INSERT INTO @Result VALUES (@Name, N'patched');
    END;
    FETCH NEXT FROM procs INTO @Name;
END;
CLOSE procs;
DEALLOCATE procs;

COMMIT TRANSACTION;

SELECT Name AS [Procedure], Action FROM @Result ORDER BY Name;
