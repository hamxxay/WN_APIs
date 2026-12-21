-- =====================================================================================================================
-- SQLMOVE_23: batch 23 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- BookingEndRepository.cs (End booking, BE_01) and BookingRoomEndRepository.cs (End room, MRQ): the statements the C# built for
-- "installed or not" (DP_01 BookingKind, CMB_02 WN_vw_InvoiceBookings, TRF_02 transfer columns, OFFER_02 OfferDiscount,
-- MRQ room columns, WN_BookingAttendants.RemovedOn). The owner decided on 21 December 2026 that live gets every feature script first.
-- 15 new procedures, each doing what the C# does today on a database with every feature script:
--   dbo.WN_Bookings_GetEndTarget                   <- BookingEndRepository.GetTargetAsync
--   dbo.WN_Bookings_CustomerHasOtherActive         <- BookingEndRepository.CustomerHasOtherActiveBookingAsync
--   dbo.WN_BookingEnds_GetInvoices                 <- BookingEndRepository.GetInvoicesAsync
--   dbo.WN_BookingSchedule_DeleteUninvoicedRows    <- BookingEndRepository.ApplyStopAsync (rows after the end) and DeleteScheduleRowsAsync
--                                                     (the same DELETE; rule 4). Returns the rows deleted.
--   dbo.WN_BookingSchedule_CutRow                  <- BookingEndRepository.ApplyStopAsync (the row that holds the end date)
--   dbo.WN_BookingSchedule_RestoreRow              <- BookingEndRepository.UndoStopAsync (rule 5 upsert)
--   dbo.WN_Bookings_GetKinds                       <- BookingEndRepository.GetBookingKindsAsync (@Ids)
--   dbo.WN_Bookings_GetRoomEndTarget               <- BookingRoomEndRepository.GetTargetAsync
--   dbo.WN_BookingRoomEnds_GetInvoices             <- BookingRoomEndRepository.GetInvoicesAsync (two more columns than End booking's)
--   dbo.WN_BookingSchedule_AdjustCombinedRow       <- BookingRoomEndRepository.AdjustCombinedRowAsync (rule 5 upsert)
--   dbo.WN_BookingDetails_HasOtherLiveRoom         <- BookingRoomEndRepository.OtherLiveRoomSql
--   dbo.WN_BookingDetails_EndRoom                  <- BookingRoomEndRepository.ApplyRoomStopAsync (returns the rows changed)
--   dbo.WN_SecurityDepositAdjustments_GetByRoomEnd <- BookingRoomEndRepository.ApplyRoomStopAsync (the request just made)
--   dbo.WN_BookingDetails_ReopenRoom               <- BookingRoomEndRepository.UndoRoomStopAsync
--   dbo.WN_BookingAttendants_EndRoom               <- BookingRoomEndRepository.EndRoomAssignmentsAsync
-- Writes run in the caller's transaction. Money parameters are DECIMAL(38, 20): rounded only where they are stored, as before.
-- A live invoice: ISNULL(StatusId, 0) NOT IN (5, 40, 86); a row with a live invoice, or transfer-settled, is never deleted or changed.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script, before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetEndTarget
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, BookingStatusId, BookingKind, StartOn, EndOn, CustomerCode FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @b AND IsDeleted = 0;
END;
GO

-- 1 when the customer has another live booking (not a day pass) that has not ended by @today.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_CustomerHasOtherActive
    @b     INT,
    @today DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.WN_Bookings o WITH (NOLOCK)
        JOIN dbo.WN_Bookings me WITH (NOLOCK) ON me.Id = @b
        WHERE o.CustomerCode = me.CustomerCode AND o.Id <> me.Id AND o.IsDeleted = 0
          AND o.BookingStatusId IN (1, 2, 5, 33) AND ISNULL(o.BookingKind, N'') <> N'DayPass'
          AND (o.EndOn IS NULL OR CAST(o.EndOn AS DATE) >= @today)) THEN 1 ELSE 0 END;
END;
GO

-- Combined invoice (CMB_02): by booking through the view, so a combined invoice is listed with this booking's own months.
CREATE OR ALTER PROCEDURE dbo.WN_BookingEnds_GetInvoices
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.InvoiceNumber, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.ApprovalStatus, i.StatusId
    FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
    WHERE i.BookingId = @b AND i.BillingPeriodStart IS NOT NULL AND i.BillingPeriodEnd IS NOT NULL
      AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0
    ORDER BY i.BillingPeriodStart, i.Id;
END;
GO

-- Un-invoiced rows: no invoice, or one that is cancelled / deleted (as GetRowsAsync and CutSchedule see them); transfer-settled rows stay.
-- @RowNos: comma list of row numbers (ints from code). Returns the rows deleted.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_DeleteUninvoicedRows
    @b      INT,
    @RowNos VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DELETE s FROM dbo.WN_BookingSchedule s
    WHERE s.BookingId = @b AND s.RowNo IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@RowNos, ',')) AND ISNULL(s.TransferSettled, 0) = 0
      AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)));
    SELECT @@ROWCOUNT;
END;
GO

-- The row that holds the end date gets its shorter period and money (a transfer-settled row stays).
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_CutRow
    @b                 INT,
    @RowNo             INT,
    @PeriodEnd         DATE,
    @MonthFraction     DECIMAL(38, 20),
    @MonthlyRent       DECIMAL(38, 20),
    @ServiceCharge     DECIMAL(38, 20),
    @RoomRent          DECIMAL(38, 20),
    @DiscountValue     DECIMAL(38, 20),
    @DiscountAmount    DECIMAL(38, 20),
    @RentAfterDiscount DECIMAL(38, 20),
    @Tax               DECIMAL(38, 20),
    @Total             DECIMAL(38, 20),
    @OfferDiscount     DECIMAL(38, 20) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingSchedule SET PeriodEnd = @PeriodEnd, MonthFraction = @MonthFraction, MonthlyRent = @MonthlyRent,
            ServiceCharge = @ServiceCharge, RoomRent = @RoomRent, DiscountValue = @DiscountValue, DiscountAmount = @DiscountAmount,
            RentAfterDiscount = @RentAfterDiscount, Tax = @Tax, Total = @Total, OfferDiscount = @OfferDiscount
        WHERE BookingId = @b AND RowNo = @RowNo AND ISNULL(TransferSettled, 0) = 0;
END;
GO

-- Undo of End booking: a snapshot row comes back over an un-invoiced row (InvoiceId cleared), or is added when missing (rule 5: UPDLOCK,
-- HOLDLOCK, then insert). Invoiced and transfer-settled rows stay.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_RestoreRow
    @b                 INT,
    @RowNo             INT,
    @PeriodStart       DATE,
    @PeriodEnd         DATE,
    @DiscountType      NVARCHAR(40),
    @SecurityDeposit   DECIMAL(38, 20) = NULL,
    @MonthFraction     DECIMAL(38, 20),
    @MonthlyRent       DECIMAL(38, 20),
    @ServiceCharge     DECIMAL(38, 20),
    @RoomRent          DECIMAL(38, 20),
    @DiscountValue     DECIMAL(38, 20),
    @DiscountAmount    DECIMAL(38, 20),
    @RentAfterDiscount DECIMAL(38, 20),
    @Tax               DECIMAL(38, 20),
    @Total             DECIMAL(38, 20),
    @OfferDiscount     DECIMAL(38, 20) = NULL,
    @PaidRent          DECIMAL(38, 20) = NULL,
    @PaidServiceCharge DECIMAL(38, 20) = NULL,
    @PaidTax           DECIMAL(38, 20) = NULL,
    @TransferCredit    DECIMAL(38, 20) = NULL,
    @TransferSettled   BIT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s SET PeriodStart = @PeriodStart, PeriodEnd = @PeriodEnd, MonthFraction = @MonthFraction, MonthlyRent = @MonthlyRent, ServiceCharge = @ServiceCharge,
           RoomRent = @RoomRent, DiscountType = @DiscountType, DiscountValue = @DiscountValue, DiscountAmount = @DiscountAmount, RentAfterDiscount = @RentAfterDiscount,
           Tax = @Tax, SecurityDeposit = @SecurityDeposit, Total = @Total, InvoiceId = NULL, OfferDiscount = @OfferDiscount
    FROM dbo.WN_BookingSchedule s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.BookingId = @b AND s.RowNo = @RowNo AND ISNULL(s.TransferSettled, 0) = 0
      AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)));
    IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND RowNo = @RowNo)
        INSERT INTO dbo.WN_BookingSchedule (BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
            DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId, OfferDiscount, PaidRent, PaidServiceCharge, PaidTax, TransferCredit, TransferSettled)
        VALUES (@b, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge, @RoomRent, @DiscountType, @DiscountValue,
            @DiscountAmount, @RentAfterDiscount, @Tax, @SecurityDeposit, @Total, NULL, @OfferDiscount, @PaidRent, @PaidServiceCharge, @PaidTax, @TransferCredit, @TransferSettled);
END;
GO

-- @Ids: comma list of booking ids (ints from code).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetKinds
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, BookingKind FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ','));
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetRoomEndTarget
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, BookingStatusId, BookingKind, StartOn, EndOn, SecurityDepositMonths
    FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @b AND IsDeleted = 0;
END;
GO

-- Combined invoice (CMB_02): by booking through the view, so a combined invoice is listed with this booking's own months.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomEnds_GetInvoices
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.InvoiceNumber, i.BillingPeriodStart, i.BillingPeriodEnd, i.GrandTotal, i.PaidTotal, i.ApprovalStatus, i.StatusId, i.SecurityDepositAmount, i.CreatedOn
    FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
    WHERE i.BookingId = @b AND i.BillingPeriodStart IS NOT NULL AND i.BillingPeriodEnd IS NOT NULL
      AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0
    ORDER BY i.BillingPeriodStart, i.Id;
END;
GO

-- Adds @s x the room row's money to the WN_BookingSchedule row with the same BookingId and RowNo. Its period stays as it is (the other
-- rooms continue). When adding and that row is missing, it is inserted from the room row (rule 5: UPDLOCK, HOLDLOCK, then insert).
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_AdjustCombinedRow
    @b                 INT,
    @RowNo             INT,
    @s                 INT,
    @PeriodStart       DATE,
    @PeriodEnd         DATE,
    @DiscountType      NVARCHAR(40),
    @MonthFraction     DECIMAL(38, 20),
    @MonthlyRent       DECIMAL(38, 20),
    @ServiceCharge     DECIMAL(38, 20),
    @RoomRent          DECIMAL(38, 20),
    @DiscountValue     DECIMAL(38, 20),
    @DiscountAmount    DECIMAL(38, 20),
    @RentAfterDiscount DECIMAL(38, 20),
    @Tax               DECIMAL(38, 20),
    @Total             DECIMAL(38, 20),
    @SecurityDeposit   DECIMAL(38, 20),
    @OfferDiscount     DECIMAL(38, 20)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingSchedule WITH (UPDLOCK, HOLDLOCK) SET
            MonthlyRent = MonthlyRent + @s * @MonthlyRent, ServiceCharge = ServiceCharge + @s * @ServiceCharge, RoomRent = RoomRent + @s * @RoomRent,
            DiscountAmount = DiscountAmount + @s * @DiscountAmount, RentAfterDiscount = RentAfterDiscount + @s * @RentAfterDiscount, Tax = Tax + @s * @Tax,
            SecurityDeposit = CASE WHEN SecurityDeposit IS NULL AND @SecurityDeposit = 0 THEN NULL ELSE ISNULL(SecurityDeposit, 0) + @s * @SecurityDeposit END,
            Total = Total + @s * @Total, OfferDiscount = CASE WHEN OfferDiscount IS NULL AND @OfferDiscount = 0 THEN NULL ELSE ISNULL(OfferDiscount, 0) + @s * @OfferDiscount END
        WHERE BookingId = @b AND RowNo = @RowNo;
    IF @@ROWCOUNT = 0 AND @s > 0
        INSERT INTO dbo.WN_BookingSchedule (BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
            DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId, OfferDiscount)
        VALUES (@b, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge, @RoomRent, @DiscountType, @DiscountValue,
            @DiscountAmount, @RentAfterDiscount, @Tax, NULLIF(@SecurityDeposit, 0), @Total, NULL, NULLIF(@OfferDiscount, 0));
END;
GO

-- 1 when another room of the booking is not Ended (the last-room rule, as BookingRoomEndRules.Validate), else 0.
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_HasOtherLiveRoom
    @b INT,
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d JOIN dbo.WN_Bookings b ON b.IdGUID = d.BookingGuid
        WHERE b.Id = @b AND d.Id <> @d AND d.SpaceId IS NOT NULL AND ISNULL(d.IsDeleted, 0) = 0 AND ISNULL(d.RoomStatus, N'Active') <> N'Ended')
        SELECT 1 ELSE SELECT 0;
END;
GO

-- The room is Ended; it stays held through RoomEndDate (WN_BookingRooms frees it from the next day). Returns the rows changed (0 = already ended).
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_EndRoom
    @d       INT,
    @EndDate DATE
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingDetails SET RoomStatus = N'Ended', RoomEndDate = @EndDate
        WHERE Id = @d AND ISNULL(RoomStatus, N'Active') = N'Active'; SELECT @@ROWCOUNT;
END;
GO

-- The deposit request WN_SDA_Request_Create just made for this room end.
CREATE OR ALTER PROCEDURE dbo.WN_SecurityDepositAdjustments_GetByRoomEnd
    @e INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id FROM dbo.WN_SecurityDepositAdjustments WHERE BookingRoomEndId = @e ORDER BY Id DESC;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_ReopenRoom
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingDetails SET RoomStatus = N'Active', RoomEndDate = NULL WHERE Id = @d;
END;
GO

-- As SoftRemoveAttendantFromBookingDbAsync, keyed to the end date: the removal day is remembered, the last day on the room is the day before.
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_EndRoom
    @d       INT,
    @EndDate DATE
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingAttendants SET RemovedOn = @EndDate
        WHERE BookingDetailId = @d AND (AssignedTo IS NULL OR AssignedTo >= @EndDate);
    UPDATE dbo.WN_BookingAttendants SET AssignedTo = DATEADD(day, -1, @EndDate)
        WHERE BookingDetailId = @d AND (AssignedTo IS NULL OR AssignedTo >= @EndDate);
    UPDATE dbo.WN_AccessStatus SET IsEnabled = 0, RevokedAt = SYSUTCDATETIME() WHERE BookingDetailId = @d;
END;
GO
