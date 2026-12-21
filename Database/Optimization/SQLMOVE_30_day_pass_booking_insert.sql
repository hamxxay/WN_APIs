-- =====================================================================================================================
-- SQLMOVE_30: the day-pass booking row (DayPassRepository, "3. The booking row"), the last inline statement, moved AND FIXED.
-- The C# ran INSERT INTO dbo.WN_Bookings ... OUTPUT inserted.Id, inserted.IdGUID (no INTO). WN_Bookings has the enabled trigger
-- TR_WN_Bookings_Audit, and SQL Server refuses such an OUTPUT on a table with an enabled trigger:
--   Msg 334: The target table 'dbo.WN_Bookings' of the DML statement cannot have any enabled triggers if the statement contains an
--   OUTPUT clause without INTO clause.
-- So every day-pass sale failed on SAC400 (checked 21 Dec 2026 with a 0-row insert). The procedure writes the same row, OUTPUT ... INTO a
-- table variable, then returns the same two columns (Id, IdGUID). The trigger runs as for any other booking. Fix approved by the owner
-- on 21 Dec 2026.
--   dbo.WN_Bookings_InsertDayPass   <- DayPassRepository.CreateAsync step 3, in the caller's transaction
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after DP_01 and the other feature scripts, with SQLMOVE_01..29, before the API version
-- that calls it. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE dbo.WN_Bookings_InsertDayPass;
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- A day pass's booking row (BookingKind 'DayPass', status 33), its ledger heads from the space or its type. Returns the new Id and IdGUID.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_InsertDayPass
    @cc    NVARCHAR(4000),
    @u     INT,
    @bs    DATETIME2,
    @be    DATETIME2,
    @by    INT,
    @sub   DECIMAL(38, 20),
    @tot   DECIMAL(38, 20),
    @shift NVARCHAR(4000),
    @seats INT,
    @note  NVARCHAR(MAX),
    @s     INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @new TABLE (Id INT, IdGUID UNIQUEIDENTIFIER);

    INSERT INTO dbo.WN_Bookings (BookingDate, CustomerCode, UserId, SpaceId, StartOn, EndOn, BookingStatusId, IsDeleted, CreatedById, CreatedOn,
        SubtotalAmount, TotalAmount, BillingPeriodMonths, ShiftType, Capacity, BookingKind, Notes,
        AccountReceivableId, RentAccountId, ServicesIncomeId, SalesTaxId, SecurityReceivedId, SecurityRecivedId)
    OUTPUT inserted.Id, inserted.IdGUID INTO @new
    SELECT SYSUTCDATETIME(), @cc, @u, s.Id, @bs, @be, 33, 0, @by, SYSDATETIME(),
        @sub, @tot, 1, @shift, @seats, N'DayPass', @note,
        COALESCE(s.AccountReceivableId, st.AccountReceivableId), COALESCE(s.RentAccountId, st.RentAccountId), COALESCE(s.ServicesIncomeId, st.ServicesIncomeId),
        COALESCE(s.SalesTaxId, st.SalesTaxId), COALESCE(s.SecurityReceivedId, st.SecurityReceivedId, s.SecurityRecivedId), COALESCE(s.SecurityReceivedId, st.SecurityReceivedId, s.SecurityRecivedId)
    FROM dbo.WN_Spaces s JOIN dbo.WN_SpaceTypes st ON st.Id = s.SpaceTypeId WHERE s.Id = @s;

    SELECT Id, IdGUID FROM @new;
END;
GO
