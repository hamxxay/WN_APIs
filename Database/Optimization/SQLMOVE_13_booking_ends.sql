-- =====================================================================================================================
-- SQLMOVE_13: batch 13 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- WorkNest.Infrastructure/Repositories/BookingEndRepository.cs (End booking, BE_01) and BookingRoomEndRepository.cs (End room,
-- MRQ_51 to MRQ_57). 31 new procedures, each doing what the C# does today:
--   End booking (dbo.WN_BookingEnds):
--   dbo.WN_BookingEnds_GetOpen                    <- GetOpenEndAsync
--   dbo.WN_BookingEnds_GetDue                     <- GetDueEndsAsync
--   dbo.WN_BookingEnds_Insert                     <- ApplyStopAsync (the end row; a second Scheduled end still fails on UX_WN_BookingEnds_Open)
--   dbo.WN_Bookings_MoveEndOn                     <- ApplyStopAsync (EndOn to the end date, its time of day kept)
--   dbo.WN_BookingEnds_GetScheduledForUndo        <- UndoStopAsync (locks the end row)
--   dbo.WN_Bookings_RestoreEndOn                  <- UndoStopAsync (EndOn back, only while it is still the end date)
--   dbo.WN_BookingEnds_Cancel                     <- UndoStopAsync
--   dbo.WN_BookingEnds_SaveInvoiceResult          <- SaveInvoiceResultAsync
--   dbo.WN_BookingEnds_GetInvoiceResult           <- GetInvoiceResultAsync
--   dbo.WN_BookingEnds_GetScheduledEndDates       <- GetScheduledEndDatesAsync (the booking ids as "1,2,3"; no rows before BE_01)
--   dbo.WN_BookingEnds_Supersede                  <- SupersedeAsync
--   dbo.WN_BookingEnds_GetRequestedBy             <- MarkDoneAsync (whose name the audit carries)
--   dbo.WN_BookingEnds_MarkDone                   <- MarkDoneAsync
--   dbo.WN_Bookings_SetEndedIfActive              <- MarkDoneAsync (status 88, only for an active booking)
--   End room (dbo.WN_BookingRoomEnds, dbo.WN_BookingRoomSchedule):
--   dbo.WN_BookingRoomSchedule_GetRoomRows        <- GetRoomRowsAsync
--   dbo.WN_BookingRoomSchedule_GetRowForUpdate    <- ReadRoomRowAsync (locks the row)
--   dbo.WN_BookingRoomSchedule_DeleteById         <- DeleteRoomRowAsync
--   dbo.WN_BookingRoomSchedule_ReplaceRow         <- ReplaceRoomRowAsync; @ClearInvoice = 1 also clears InvoiceId (the undo)
--   dbo.WN_Bookings_LockById                      <- ApplyRoomStopAsync (LockBookingSql: two ends of one booking run one after the other)
--   dbo.WN_BookingRoomEnds_Insert                 <- ApplyRoomStopAsync (one live end per room still fails on UX_WN_BookingRoomEnds_Live)
--   dbo.WN_BookingRoomEnds_SetDepositAdjustment   <- ApplyRoomStopAsync
--   dbo.WN_BookingRoomEnds_GetScheduledForUndo    <- UndoRoomStopAsync (locks the end row)
--   dbo.WN_BookingRoomSchedule_Insert             <- UndoRoomStopAsync (a snapshot row that is missing comes back)
--   dbo.WN_BookingRoomEnds_Cancel                 <- UndoRoomStopAsync
--   dbo.WN_BookingRoomEnds_SaveInvoiceResult      <- SaveInvoiceResultAsync
--   dbo.WN_BookingRoomEnds_GetInvoiceResult       <- GetInvoiceResultAsync
--   dbo.WN_BookingRoomEnds_Get                    <- GetEndAsync, GetEndsAsync, GetDueEndsAsync: one procedure, the filter used is the
--                                                    one given (rule 3)
--   dbo.WN_BookingRoomEnds_MarkDone               <- MarkDoneAsync
--   dbo.WN_BookingRoomEnds_Supersede              <- SupersedeAsync
--   dbo.WN_SecurityDepositAdjustments_GetStatus   <- GetDepositRequestStatusAsync
--   dbo.WN_BookingRoomEnds_IsRoomEnded            <- IsRoomEndedAsync
-- Not moved (rule 8): the set-up checks; the reads and writes that name WN_Bookings.BookingKind (DP_01), WN_BookingDetails.RoomStatus
--   and RoomEndDate (MRQ_03), WN_SecurityDepositAdjustments.BookingRoomEndId (MRQ_52), WN_BookingAttendants.RemovedOn (ATT_03) or the
--   optional WN_BookingSchedule columns OfferDiscount and TransferSettled / Paid* (checked with HasOfferColumnAsync and
--   HasTransferColumnsAsync), and the invoice lists that read InvoiceCoverageSql's source.
-- The writes run inside the caller's transaction, as before. The end tables are BE_01's and MRQ_51's; a procedure naming a table that
-- is not there yet is still created, and the C# calls these only after its set-up check.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_13_booking_ends.json.
--
-- RUN ORDER: after SQLMOVE_12, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 31 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- ---- End booking ------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetOpen
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, BookingId, EndDate, State, RequestedOn, RequestedByUserId FROM dbo.WN_BookingEnds WITH (NOLOCK)
    WHERE BookingId = @b AND State = 'Scheduled' ORDER BY Id DESC;
END;
GO
-- Scheduled ends due: before today, or today when requested today.
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetDue
    @today DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, BookingId, EndDate, State, RequestedOn, RequestedByUserId FROM dbo.WN_BookingEnds WITH (NOLOCK)
    WHERE State = 'Scheduled' AND (EndDate < @today OR (EndDate = @today AND CAST(RequestedOn AS DATE) = @today)) ORDER BY Id;
END;
GO
-- The end row; returns its id (no row when the booking does not exist).
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_Insert
    @b INT,
    @EndDate DATE,
    @Reason NVARCHAR(500) = NULL,
    @UserId INT = NULL,
    @Now DATETIME2,
    @Snapshot NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @ids TABLE (Id INT);
    INSERT INTO dbo.WN_BookingEnds (BookingId, EndDate, Reason, State, RequestedByUserId, RequestedOn, PreviousEndOn, ScheduleSnapshotJson)
    OUTPUT INSERTED.Id INTO @ids
    SELECT b.Id, @EndDate, @Reason, 'Scheduled', @UserId, @Now, b.EndOn, @Snapshot FROM dbo.WN_Bookings b WHERE b.Id = @b;
    SELECT TOP 1 Id FROM @ids;
END;
GO
-- EndOn moves to the end date and keeps its time of day; an open-ended booking gets the end date itself.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_MoveEndOn
    @b INT,
    @EndDate DATE,
    @UserId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET EndOn = COALESCE(DATEADD(DAY, DATEDIFF(DAY, CAST(EndOn AS DATE), @EndDate), EndOn), CAST(@EndDate AS DATETIME2)),
        UpdatedOn = SYSDATETIME(), UpdatedById = @UserId WHERE Id = @b;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetScheduledForUndo
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingId, EndDate, PreviousEndOn, ScheduleSnapshotJson FROM dbo.WN_BookingEnds WITH (UPDLOCK, HOLDLOCK) WHERE Id = @id AND State = 'Scheduled';
END;
GO
-- EndOn back to @e, only while it is still the end date. Returns the rows changed (0 or 1).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_RestoreEndOn
    @b INT,
    @e DATETIME2 = NULL,
    @EndDate DATE,
    @u INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET EndOn = @e, UpdatedOn = SYSDATETIME(), UpdatedById = @u
    WHERE Id = @b AND EndOn IS NOT NULL AND CAST(EndOn AS DATE) = @EndDate; SELECT @@ROWCOUNT;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_Cancel
    @id INT,
    @Now DATETIME2,
    @u INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingEnds SET State = 'Cancelled', CancelledOn = @Now, CancelledByUserId = @u WHERE Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_SaveInvoiceResult
    @id INT,
    @inv NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingEnds SET InvoiceResultJson = @inv WHERE Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetInvoiceResult
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT InvoiceResultJson FROM dbo.WN_BookingEnds WITH (NOLOCK) WHERE Id = @id;
END;
GO
-- The scheduled end date of each booking in @Ids ("1,2,3"). Before BE_01 the table does not exist: no row, no error.
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetScheduledEndDates
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @B TABLE (Id INT PRIMARY KEY);
    INSERT INTO @B (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) > 0;
    IF OBJECT_ID(N'dbo.WN_BookingEnds', N'U') IS NOT NULL
        SELECT BookingId, MAX(EndDate) AS EndDate FROM dbo.WN_BookingEnds WITH (NOLOCK)
        WHERE State = 'Scheduled' AND BookingId IN (SELECT Id FROM @B) GROUP BY BookingId;
END;
GO
-- A scheduled end set aside (Cancelled, with the reason as its door result). Returns the rows changed (0 or 1).
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_Supersede
    @id INT,
    @Now DATETIME2,
    @json NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingEnds SET State = 'Cancelled', CancelledOn = @Now, DoorResultJson = @json
    WHERE Id = @id AND State = 'Scheduled'; SELECT @@ROWCOUNT;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetRequestedBy
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT RequestedByUserId FROM dbo.WN_BookingEnds WITH (NOLOCK) WHERE Id = @id;
END;
GO
-- A scheduled end carried out; returns its booking and who asked (no row when it was not Scheduled).
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_MarkDone
    @id INT,
    @Now DATETIME2,
    @inv NVARCHAR(MAX) = NULL,
    @door NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @t TABLE (BookingId INT, UserId INT);
    UPDATE dbo.WN_BookingEnds SET State = 'Done', DoneOn = @Now, InvoiceResultJson = COALESCE(@inv, InvoiceResultJson), DoorResultJson = @door
        OUTPUT INSERTED.BookingId, INSERTED.RequestedByUserId INTO @t
        WHERE Id = @id AND State = 'Scheduled';
    SELECT TOP 1 BookingId, UserId FROM @t;
END;
GO
-- Only an active booking becomes Ended (88); a transfer or cancellation made meanwhile keeps its status.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetEndedIfActive
    @b INT,
    @u INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET BookingStatusId = 88, UpdatedOn = SYSDATETIME(), UpdatedById = @u
    WHERE Id = @b AND IsDeleted = 0 AND BookingStatusId IN (1, 2, 5, 33);
END;
GO
-- ---- End room ---------------------------------------------------------------------------------------------------------
-- A room's rows, with the live invoice of each (an invoice that is not cancelled, rejected or deleted).
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetRoomRows
    @b INT,
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
                s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total, i.Id AS LiveInvoiceId, i.InvoiceNumber
    FROM dbo.WN_BookingRoomSchedule s WITH (NOLOCK)
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
    WHERE s.BookingId = @b AND s.BookingDetailId = @d ORDER BY s.RowNo;
END;
GO
-- One room row as stored, locked for the transaction; Invoiced = its invoice is live.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetRowForUpdate
    @b INT,
    @d INT,
    @RowNo INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
                s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total,
            CAST(CASE WHEN s.InvoiceId IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)) THEN 1 ELSE 0 END AS BIT) AS Invoiced
    FROM dbo.WN_BookingRoomSchedule s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.BookingId = @b AND s.BookingDetailId = @d AND s.RowNo = @RowNo;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_DeleteById
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_BookingRoomSchedule WHERE Id = @id;
END;
GO
-- A room row written over; InvoiceId kept, or cleared when @ClearInvoice = 1 (the undo).
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_ReplaceRow
    @id INT,
    @ClearInvoice BIT,
    @PeriodStart DATE,
    @PeriodEnd DATE,
    @DiscountType NVARCHAR(40),
    @MonthFraction DECIMAL(9, 6),
    @MonthlyRent DECIMAL(18, 2),
    @ServiceCharge DECIMAL(18, 2),
    @RoomRent DECIMAL(18, 2),
    @DiscountValue DECIMAL(18, 4),
    @DiscountAmount DECIMAL(18, 2),
    @RentAfterDiscount DECIMAL(18, 2),
    @Tax DECIMAL(18, 2),
    @Total DECIMAL(18, 2),
    @OfferDiscount DECIMAL(18, 2) = NULL,
    @SecurityDeposit DECIMAL(18, 2) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @ClearInvoice = 1
        UPDATE dbo.WN_BookingRoomSchedule SET PeriodStart = @PeriodStart, PeriodEnd = @PeriodEnd, MonthFraction = @MonthFraction,
                MonthlyRent = @MonthlyRent, ServiceCharge = @ServiceCharge, RoomRent = @RoomRent, DiscountType = @DiscountType, DiscountValue = @DiscountValue,
                DiscountAmount = @DiscountAmount, OfferDiscount = @OfferDiscount, RentAfterDiscount = @RentAfterDiscount, Tax = @Tax,
                SecurityDeposit = @SecurityDeposit, Total = @Total, InvoiceId = NULL
        WHERE Id = @id;
    ELSE
        UPDATE dbo.WN_BookingRoomSchedule SET PeriodStart = @PeriodStart, PeriodEnd = @PeriodEnd, MonthFraction = @MonthFraction,
                MonthlyRent = @MonthlyRent, ServiceCharge = @ServiceCharge, RoomRent = @RoomRent, DiscountType = @DiscountType, DiscountValue = @DiscountValue,
                DiscountAmount = @DiscountAmount, OfferDiscount = @OfferDiscount, RentAfterDiscount = @RentAfterDiscount, Tax = @Tax,
                SecurityDeposit = @SecurityDeposit, Total = @Total
        WHERE Id = @id;
END;
GO
-- The booking row locked to the end of the transaction.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_LockById
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT 1 FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE Id = @b;
END;
GO
-- The room's end row; returns its id.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_Insert
    @b INT,
    @d INT,
    @EndDate DATE,
    @Reason NVARCHAR(500) = NULL,
    @Action VARCHAR(10),
    @Amount DECIMAL(18, 2),
    @InvoiceId INT = NULL,
    @Snapshot NVARCHAR(MAX),
    @UserId INT = NULL,
    @Now DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @ids TABLE (Id INT);
    INSERT INTO dbo.WN_BookingRoomEnds (BookingId, BookingDetailId, EndDate, Reason, DepositAction, DepositAmount, DepositInvoiceId, State, ScheduleSnapshotJson, CreatedBy, CreatedOn)
    OUTPUT INSERTED.Id INTO @ids
    VALUES (@b, @d, @EndDate, @Reason, @Action, @Amount, @InvoiceId, 'Scheduled', @Snapshot, @UserId, @Now);
    SELECT TOP 1 Id FROM @ids;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_SetDepositAdjustment
    @e INT,
    @a INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomEnds SET DepositAdjustmentId = @a WHERE Id = @e;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_GetScheduledForUndo
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingId, BookingDetailId, ScheduleSnapshotJson FROM dbo.WN_BookingRoomEnds WITH (UPDLOCK, HOLDLOCK) WHERE Id = @id AND State = 'Scheduled';
END;
GO
-- A room row put back (no invoice).
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_Insert
    @b INT,
    @d INT,
    @RowNo INT,
    @PeriodStart DATE,
    @PeriodEnd DATE,
    @DiscountType NVARCHAR(40),
    @MonthFraction DECIMAL(9, 6),
    @MonthlyRent DECIMAL(18, 2),
    @ServiceCharge DECIMAL(18, 2),
    @RoomRent DECIMAL(18, 2),
    @DiscountValue DECIMAL(18, 4),
    @DiscountAmount DECIMAL(18, 2),
    @RentAfterDiscount DECIMAL(18, 2),
    @Tax DECIMAL(18, 2),
    @Total DECIMAL(18, 2),
    @OfferDiscount DECIMAL(18, 2) = NULL,
    @SecurityDeposit DECIMAL(18, 2) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_BookingRoomSchedule (BookingId, BookingDetailId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge,
            RoomRent, DiscountType, DiscountValue, DiscountAmount, OfferDiscount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId)
    VALUES (@b, @d, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge,
            @RoomRent, @DiscountType, @DiscountValue, @DiscountAmount, @OfferDiscount, @RentAfterDiscount, @Tax, @SecurityDeposit, @Total, NULL);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_Cancel
    @id INT,
    @Now DATETIME2,
    @u INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomEnds SET State = 'Cancelled', CancelledOn = @Now, CancelledByUserId = @u WHERE Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_SaveInvoiceResult
    @id INT,
    @inv NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomEnds SET InvoiceResultJson = @inv WHERE Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_GetInvoiceResult
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT InvoiceResultJson FROM dbo.WN_BookingRoomEnds WITH (NOLOCK) WHERE Id = @id;
END;
GO
-- Room ends by id, by booking, or the scheduled ones due on @today (before it, or on it when created that day). The caller gives one.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_Get
    @id INT = NULL,
    @b INT = NULL,
    @today DATE = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, BookingId, BookingDetailId, EndDate, State, CreatedOn, DepositAction, DepositAmount, DepositAdjustmentId
    FROM dbo.WN_BookingRoomEnds WITH (NOLOCK)
    WHERE (@id IS NULL OR Id = @id)
      AND (@b IS NULL OR BookingId = @b)
      AND (@today IS NULL OR (State = 'Scheduled' AND (EndDate < @today OR (EndDate = @today AND CAST(CreatedOn AS DATE) = @today))))
    ORDER BY Id
    OPTION (RECOMPILE);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_MarkDone
    @id INT,
    @Now DATETIME2,
    @door NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomEnds SET State = 'Done', DoneOn = @Now, DoorResultJson = @door WHERE Id = @id AND State = 'Scheduled';
END;
GO
-- Returns the rows changed (0 or 1).
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_Supersede
    @id INT,
    @Now DATETIME2,
    @json NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomEnds SET State = 'Cancelled', CancelledOn = @Now, DoorResultJson = @json
    WHERE Id = @id AND State = 'Scheduled'; SELECT @@ROWCOUNT;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_SecurityDepositAdjustments_GetStatus
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Status FROM dbo.WN_SecurityDepositAdjustments WITH (NOLOCK) WHERE Id = @id;
END;
GO
-- 1 when the room's end is done, else 0.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_IsRoomEnded
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingRoomEnds WITH (NOLOCK) WHERE BookingDetailId = @d AND State = 'Done') THEN 1 ELSE 0 END;
END;
GO
SELECT name, create_date, modify_date
FROM sys.procedures
WHERE name IN (N'WN_BookingEnds_GetOpen', N'WN_BookingEnds_GetDue', N'WN_BookingEnds_Insert', N'WN_Bookings_MoveEndOn',
               N'WN_BookingEnds_GetScheduledForUndo', N'WN_Bookings_RestoreEndOn', N'WN_BookingEnds_Cancel', N'WN_BookingEnds_SaveInvoiceResult',
               N'WN_BookingEnds_GetInvoiceResult', N'WN_BookingEnds_GetScheduledEndDates', N'WN_BookingEnds_Supersede', N'WN_BookingEnds_GetRequestedBy',
               N'WN_BookingEnds_MarkDone', N'WN_Bookings_SetEndedIfActive', N'WN_BookingRoomSchedule_GetRoomRows', N'WN_BookingRoomSchedule_GetRowForUpdate',
               N'WN_BookingRoomSchedule_DeleteById', N'WN_BookingRoomSchedule_ReplaceRow', N'WN_Bookings_LockById', N'WN_BookingRoomEnds_Insert',
               N'WN_BookingRoomEnds_SetDepositAdjustment', N'WN_BookingRoomEnds_GetScheduledForUndo', N'WN_BookingRoomSchedule_Insert',
               N'WN_BookingRoomEnds_Cancel', N'WN_BookingRoomEnds_SaveInvoiceResult', N'WN_BookingRoomEnds_GetInvoiceResult', N'WN_BookingRoomEnds_Get',
               N'WN_BookingRoomEnds_MarkDone', N'WN_BookingRoomEnds_Supersede', N'WN_SecurityDepositAdjustments_GetStatus', N'WN_BookingRoomEnds_IsRoomEnded')
ORDER BY name;
