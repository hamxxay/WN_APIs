-- =====================================================================================================================
-- SQLMOVE_19: batch 19 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- The owner decided on 21 December 2026 that live gets every feature script before this API version, so the C#'s
-- "is the script installed" fallbacks go and the installed text becomes a procedure. This batch: DbRepository.cs, everything
-- except the dashboard and door-device (HIK) reads (batch 20).
-- 18 new procedures, each doing what the C# does today on a database with every feature script:
--   dbo.WN_Quotations_SetBreakdown              <- InsertQuotationAsync (the update after WN_Quotations_Insert; NULL = column untouched)
--   dbo.WN_Bookings_SyncFromQuotation           <- ConvertQuotationToBookingAsync (ConvertSyncSql; @MultiRoom 1 = deposit on the first room only)
--   dbo.WN_Bookings_SetFullDeposit              <- ConvertQuotationToBookingAsync (expired offer: the deposit records get the full deposit)
--   dbo.WN_Bookings_SetCreateBreakdown          <- InsertBookingAsync (the update after WN_Bookings_Insert; NULL = column untouched)
--   dbo.WN_Bookings_ReduceTotal                 <- InsertBookingAsync (the offer's cut of TotalAmount)
--   dbo.WN_Bookings_GetPendingWithPaidFirstInvoice <- GetPendingBookingsWithPaidFirstInvoiceDbAsync (through WN_vw_InvoiceBookings, CMB_02)
--   dbo.WN_Agreements_MarkEmailHeld             <- MarkAgreementEmailHeldDbAsync (with HeldEmailOutboxId, AGR_04)
--   dbo.WN_Bookings_GetCancelCheck              <- GetBookingCancelCheckDbAsync (paid amount through WN_vw_BookingInvoiceShares, CMB_56)
--   dbo.WN_Bookings_GetPaidAmounts              <- GetBookingPaidAmountsDbAsync (the same paid amount; @Ids = comma list)
--   dbo.WN_ContactFeedback_GetDueFollowUps      <- GetDueContactFollowUpsAsync (BR_01 branch, INQ_01 category; NULL = filter not used;
--                                                  rule 3, RECOMPILE)
--   dbo.WN_Customers_GetKeepInvoicesSeparate    <- ReadKeepInvoicesSeparateAsync (CMB_44 column)
--   dbo.WN_Quotations_GetSendWhtInvoice         <- GetQuotationSendWhtInvoiceAsync
--   dbo.WN_Bookings_GetWht                      <- GetBookingWhtAsync (WHTaxId)
--   dbo.WN_Bookings_SetWht                      <- SetBookingWhtAsync (@W NULL = WHT off)
--   dbo.WN_Customers_GetActiveSpaces            <- GetCustomerActiveSpacesDbAsync (the room's own space, MRQ_03)
--   dbo.WN_BookingDetails_GetSummary            <- GetBookingDetailSummaryDbAsync (the room's own space, MRQ_03)
--   dbo.WN_Invoices_GetByCustomer               <- GetCustomerInvoicesDbAsync (result 1 = total, result 2 = the page; combined invoices, CMB_01)
--   dbo.WN_Invoices_GetRevertState              <- GetInvoiceRevertStateDbAsync (OneBill columns, INV_REVERT_01)
-- WHT: the C# picked the WHT id column at run time (WhtIdColumnAsync); with every script it is WHTaxId on both tables.
-- Decimal parameters that the C# computes (discounts, deposits, totals) are DECIMAL(28, 10): the value reaches the arithmetic
-- unrounded, as it did as an inline parameter, and is rounded only where it is stored.
-- Not moved: GenerateBookingMeetingRoomEntitlementsIfPrivateAsync (names columns SAC400 does not have; the owner deferred it),
--   the unused methods (CheckBookingOwnershipAsync, GetCustomerQuotationsAsync, GetCustomerAttendantsPaginatedDbAsync).
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script, before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- The breakdown and cap fields written after WN_Quotations_Insert. A NULL parameter leaves its column as it is
-- (the C# left it out of the SET list); @SendWht 1 sets SendWhtInvoice (0 leaves it).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SetBreakdown
    @QID     INT,
    @DT      NVARCHAR(4000),
    @DA      DECIMAL(28, 10),
    @SD      DECIMAL(28, 10),
    @FID     INT             = NULL,
    @BPM     INT             = NULL,
    @SDM     INT             = NULL,
    @PSBP    DECIMAL(28, 10) = NULL,
    @CAP     INT             = NULL,
    @MBP     DECIMAL(28, 10) = NULL,
    @MDP     DECIMAL(28, 10) = NULL,
    @OT      NVARCHAR(4000)  = NULL,
    @WTR     DECIMAL(28, 10) = NULL,
    @SendWht BIT             = 0
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations
    SET DiscountType = @DT,
        DiscountAmount = @DA,
        SecurityDeposit = @SD,
        FloorId = CASE WHEN @FID IS NULL THEN FloorId ELSE @FID END,
        BillingPeriodMonths = CASE WHEN @BPM IS NULL THEN BillingPeriodMonths ELSE @BPM END,
        SecurityDepositMonths = CASE WHEN @SDM IS NULL THEN SecurityDepositMonths ELSE @SDM END,
        PerSeatBasePrice = CASE WHEN @PSBP IS NULL THEN PerSeatBasePrice ELSE @PSBP END,
        Capacity = CASE WHEN @CAP IS NULL THEN Capacity ELSE @CAP END,
        MonthlyBasePrice = CASE WHEN @MBP IS NULL THEN MonthlyBasePrice ELSE @MBP END,
        MaxDiscountPercent = CASE WHEN @MDP IS NULL THEN MaxDiscountPercent ELSE @MDP END,
        OfferingType = CASE WHEN @OT IS NULL THEN OfferingType ELSE @OT END,
        WHTaxId = CASE WHEN @WTR IS NULL THEN WHTaxId ELSE @WTR END,
        SendWhtInvoice = CASE WHEN @SendWht = 1 THEN 1 ELSE SendWhtInvoice END
    WHERE Id = @QID;
END;
GO

-- After WN_Quotations_ConvertToBooking: the booking's totals, deposit, discount, WHT id and WHT flag, its detail rows' deposit
-- (@MultiRoom 1: the first detail row only) and its invoices' months and deposit.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SyncFromQuotation
    @BookingId       INT,
    @QuotationId     INT,
    @MultiRoom       BIT,
    @MonthlyRent     DECIMAL(28, 10),
    @SubtotalAmount  DECIMAL(28, 10),
    @BPM             INT,
    @SecMonths       INT,
    @SecurityDeposit DECIMAL(28, 10),
    @DiscountType    NVARCHAR(4000),
    @DiscountPct     DECIMAL(28, 10),
    @DiscountVal     DECIMAL(28, 10),
    @WhtRate         DECIMAL(28, 10) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings
    SET MonthlyRent = @MonthlyRent,
        SubtotalAmount = @SubtotalAmount,
        BillingPeriodMonths = @BPM,
        AdvanceRentMonths = @BPM,
        SecurityDepositMonths = @SecMonths,
        SecurityDepositRequired = @SecurityDeposit,
        DiscountType = @DiscountType,
        DiscountPercentage = @DiscountPct,
        DiscountValue = @DiscountVal,
        DiscountAmount = @DiscountVal,
        WHTaxId = @WhtRate
    WHERE Id = @BookingId;

    -- WHT invoice flag travels with the quotation (rate already copied above as WHTaxId).
    UPDATE b SET SendWhtInvoice = ISNULL(q.SendWhtInvoice, 0)
      FROM dbo.WN_Bookings b JOIN dbo.WN_Quotations q ON q.Id = @QuotationId
     WHERE b.Id = @BookingId;

    UPDATE dbo.WN_BookingDetails
    SET SecurityDeposit = @SecurityDeposit
    WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId)
      AND (@MultiRoom = 0 OR Id = (SELECT MIN(d.Id) FROM dbo.WN_BookingDetails d WHERE d.BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BookingId)));

    UPDATE dbo.WN_Invoices
    SET AdvanceRentMonths = @BPM,
        BillingPeriodMonths = @BPM,
        SecurityDepositMonths = @SecMonths,
        SecurityDepositAmount = @SecurityDeposit
    WHERE BookingId = @BookingId;
END;
GO

-- An expired offer: the deposit record (not invoiced yet) and the deposit booking line get the full deposit.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetFullDeposit
    @BID INT,
    @SD  DECIMAL(28, 10),
    @SDM INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_SecurityDeposits SET Amount = @SD WHERE BookingId = @BID AND RefId IS NULL AND @SD > 0;
    UPDATE dbo.WN_BookingLines SET UnitPrice = CASE WHEN @SDM > 0 THEN @SD / @SDM ELSE @SD END, Quantity = CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END
    WHERE BookingId = @BID AND ChargeTypeId = 2 AND @SD > 0;
END;
GO

-- The breakdown written after WN_Bookings_Insert (runs in the caller's transaction). A NULL parameter leaves its column as it is
-- (the C# left it out of the SET list); @WHTR set = SendWhtInvoice 1 and that WHT id.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetCreateBreakdown
    @BID  INT,
    @DT   NVARCHAR(4000),
    @DA   DECIMAL(28, 10),
    @ARM  INT,
    @SDM  INT,
    @SDR  DECIMAL(28, 10),
    @BPM  INT             = NULL,
    @SDO  DECIMAL(28, 10) = NULL,
    @FID  INT             = NULL,
    @ST   NVARCHAR(4000)  = NULL,
    @WHTR DECIMAL(28, 10) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings
    SET DiscountType = @DT,
        DiscountAmount = @DA,
        AdvanceRentMonths = @ARM,
        SecurityDepositMonths = @SDM,
        SecurityDepositRequired = @SDR,
        SecurityDepositPaid = ISNULL(SecurityDepositPaid, 0.00),
        BillingPeriodMonths = CASE WHEN @BPM IS NULL THEN BillingPeriodMonths ELSE @BPM END,
        SecurityDepositOverride = CASE WHEN @SDO IS NULL THEN SecurityDepositOverride ELSE @SDO END,
        FloorId = CASE WHEN @FID IS NULL THEN FloorId ELSE @FID END,
        ShiftType = CASE WHEN @ST IS NULL THEN ShiftType ELSE @ST END,
        SendWhtInvoice = CASE WHEN @WHTR IS NULL THEN SendWhtInvoice ELSE 1 END,
        WHTaxId = CASE WHEN @WHTR IS NULL THEN WHTaxId ELSE @WHTR END,
        TotalAmount = CASE WHEN @SDR > 0 THEN SubtotalAmount - @DA + ISNULL((SELECT TOP 1 TaxTotal FROM dbo.WN_Invoices WHERE BookingId = @BID), 0) + @SDR ELSE TotalAmount END
    WHERE Id = @BID;

    UPDATE dbo.WN_BookingDetails
    SET SecurityDeposit = @SDR
    WHERE BookingGuid = (SELECT IdGUID FROM dbo.WN_Bookings WHERE Id = @BID);

    -- The deposit record WN_Bookings_Insert just made (not invoiced yet) gets the discounted amount too.
    UPDATE dbo.WN_SecurityDeposits
    SET Amount = @SDR
    WHERE BookingId = @BID AND RefId IS NULL AND @SDR > 0;

    UPDATE dbo.WN_BookingLines
    SET DiscountAmount = CASE WHEN ChargeTypeId = 1 THEN @DA ELSE 0 END,
        Quantity = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END) ELSE Quantity END,
        UnitPrice = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDR / @SDM ELSE @SDR END) ELSE UnitPrice END
    WHERE BookingId = @BID;

    UPDATE dbo.WN_Invoices
    SET SecurityDepositAmount = @SDR,
        SecurityDepositMonths = @SDM,
        DiscountTotal = @DA,
        GrandTotal = SubTotal - @DA + ISNULL(TaxTotal, 0) + @SDR,
        LocationId = COALESCE(LocationId, (SELECT COALESCE(s.LocationId, f.LocationId) FROM dbo.WN_Bookings b LEFT JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId LEFT JOIN dbo.WN_Floors f ON f.Id = b.FloorId WHERE b.Id = @BID))
    WHERE BookingId = @BID;

    UPDATE dbo.WN_InvoiceLines
    SET DiscountAmount = CASE WHEN ChargeTypeId = 1 THEN @DA ELSE 0 END,
        Quantity = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDM ELSE 1 END) ELSE Quantity END,
        UnitPrice = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 0 THEN @SDR / @SDM ELSE @SDR END) ELSE UnitPrice END,
        Description = CASE WHEN ChargeTypeId = 2 THEN (CASE WHEN @SDM > 1 THEN 'Security Deposit (' + CAST(@SDM AS NVARCHAR(5)) + ' Month(s) Refundable)' ELSE 'Security Deposit (Refundable)' END) ELSE Description END
    WHERE InvoiceId IN (SELECT Id FROM dbo.WN_Invoices WHERE BookingId = @BID);
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_ReduceTotal
    @BID INT,
    @Cut DECIMAL(28, 10)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET TotalAmount = CASE WHEN TotalAmount - @Cut < 0 THEN 0 ELSE TotalAmount - @Cut END WHERE Id = @BID AND TotalAmount IS NOT NULL;
END;
GO

-- Pending bookings whose first invoice (by booking, through WN_vw_InvoiceBookings) is paid. Status lists are comma lists of ints.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetPendingWithPaidFirstInvoice
    @PendingStatusIds VARCHAR(MAX),
    @PaidStatusIds    VARCHAR(MAX),
    @VoidStatusIds    VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    CROSS APPLY (SELECT TOP 1 i.StatusId
                   FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
                  WHERE i.BookingId = b.Id AND i.StatusId NOT IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@VoidStatusIds, ','))
                  ORDER BY i.IssuedOn, i.Id) fi
    WHERE ISNULL(b.IsDeleted, 0) = 0
      AND b.BookingStatusId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@PendingStatusIds, ','))
      AND fi.StatusId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@PaidStatusIds, ','));
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Agreements_MarkEmailHeld
    @Id     INT,
    @Outbox INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Agreements SET Status = 'EmailHeld', HeldEmailOutboxId = @Outbox WHERE Id = @Id AND BookingId IS NULL;
END;
GO

-- The booking's status and amount paid (the larger of its invoices' PaidTotal and its paid payments, each counted by the
-- booking's share of a combined invoice), when the booking's user has this e-mail. Same owner rule as WN_Bookings_Cancel.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetCancelCheck
    @Id    INT,
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.BookingStatusId, CAST(CASE WHEN paid_inv.InvoicePaid > paid_pay.PaymentsPaid THEN paid_inv.InvoicePaid ELSE paid_pay.PaymentsPaid END AS DECIMAL(18,2)) AS TotalPaid
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
      OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pi.PaidTotal, 0)), 0) AS InvoicePaid
                     FROM dbo.WN_vw_BookingInvoiceShares pi WITH (NOLOCK) WHERE pi.BookingId = b.Id AND ISNULL(pi.StatusId, 0) <> 40) paid_inv
      OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pp.Amount, 0) * ISNULL(ps.ShareRatio, 1)), 0) AS PaymentsPaid
                     FROM dbo.WN_Payments pp WITH (NOLOCK)
                     OUTER APPLY (SELECT TOP 1 s.ShareRatio FROM dbo.WN_vw_BookingInvoiceShares s WITH (NOLOCK)
                                   WHERE s.Id = pp.InvoiceId AND s.BookingId = b.Id AND s.IsCombined = 1 AND ISNULL(s.StatusId, 0) <> 40) ps
                    WHERE pp.StatusId = 2
                      AND (ps.ShareRatio IS NOT NULL
                           OR (NOT EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings cb WITH (NOLOCK) WHERE cb.InvoiceId = pp.InvoiceId)
                               AND (pp.BookingIdInt = b.Id
                                    OR pp.InvoiceId IN (SELECT pi2.Id FROM dbo.WN_Invoices pi2 WITH (NOLOCK) WHERE pi2.BookingId = b.Id AND ISNULL(pi2.StatusId, 0) <> 40))))) paid_pay
     WHERE b.Id = @Id AND b.IsDeleted = 0 AND u.Email = @Email;
END;
GO

-- The amount paid on each booking in @Ids (comma list), as WN_Bookings_GetCancelCheck counts it.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetPaidAmounts
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id, CAST(CASE WHEN paid_inv.InvoicePaid > paid_pay.PaymentsPaid THEN paid_inv.InvoicePaid ELSE paid_pay.PaymentsPaid END AS DECIMAL(18,2)) AS TotalPaid
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pi.PaidTotal, 0)), 0) AS InvoicePaid
                     FROM dbo.WN_vw_BookingInvoiceShares pi WITH (NOLOCK) WHERE pi.BookingId = b.Id AND ISNULL(pi.StatusId, 0) <> 40) paid_inv
      OUTER APPLY (SELECT ISNULL(SUM(ISNULL(pp.Amount, 0) * ISNULL(ps.ShareRatio, 1)), 0) AS PaymentsPaid
                     FROM dbo.WN_Payments pp WITH (NOLOCK)
                     OUTER APPLY (SELECT TOP 1 s.ShareRatio FROM dbo.WN_vw_BookingInvoiceShares s WITH (NOLOCK)
                                   WHERE s.Id = pp.InvoiceId AND s.BookingId = b.Id AND s.IsCombined = 1 AND ISNULL(s.StatusId, 0) <> 40) ps
                    WHERE pp.StatusId = 2
                      AND (ps.ShareRatio IS NOT NULL
                           OR (NOT EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings cb WITH (NOLOCK) WHERE cb.InvoiceId = pp.InvoiceId)
                               AND (pp.BookingIdInt = b.Id
                                    OR pp.InvoiceId IN (SELECT pi2.Id FROM dbo.WN_Invoices pi2 WITH (NOLOCK) WHERE pi2.BookingId = b.Id AND ISNULL(pi2.StatusId, 0) <> 40))))) paid_pay
     WHERE b.Id IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ','));
END;
GO

-- Inquiries whose latest feedback is "future prospect" with a follow-up date on or before @Today.
-- @Locs NULL = every inquiry; else inquiries with no branch or a branch in the comma list ('-1' = no branch only).
-- @Category NULL = every inquiry; else 'tour' or 'general'.
CREATE OR ALTER PROCEDURE dbo.WN_ContactFeedback_GetDueFollowUps
    @Today    DATE,
    @Locs     VARCHAR(MAX)  = NULL,
    @Category NVARCHAR(20)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT f.ContactId, f.FollowUpOn
    FROM (SELECT ContactId, Outcome, FollowUpOn, ROW_NUMBER() OVER (PARTITION BY ContactId ORDER BY Id DESC) AS rn
          FROM dbo.WN_ContactFeedback WITH (NOLOCK)) f
    JOIN dbo.WN_Contacts ct WITH (NOLOCK) ON ct.Id = f.ContactId
    WHERE f.rn = 1 AND f.Outcome = N'future_prospect' AND f.FollowUpOn <= @Today
      AND (@Locs IS NULL OR ct.LocationId IS NULL OR ct.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
      AND (@Category IS NULL OR ct.InquiryCategory = @Category)
    OPTION (RECOMPILE);
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Customers_GetKeepInvoicesSeparate
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CAST(KeepInvoicesSeparate AS BIT) FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetSendWhtInvoice
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT SendWhtInvoice FROM dbo.WN_Quotations WITH (NOLOCK) WHERE Id = @Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetWht
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SendWhtInvoice, 0) AS SendWhtInvoice, WHTaxId AS WhTaxId FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @Id;
END;
GO

-- @W set: WHT on with that WN_WHTaxRate id. @W NULL: WHT off and no id (left as it is if the column does not allow NULL).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetWht
    @Id INT,
    @W  DECIMAL(28, 10) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @W IS NOT NULL
        UPDATE dbo.WN_Bookings SET SendWhtInvoice = 1, WHTaxId = @W WHERE Id = @Id;
    ELSE
        UPDATE dbo.WN_Bookings SET SendWhtInvoice = 0, WHTaxId = CASE WHEN COLUMNPROPERTY(OBJECT_ID(N'dbo.WN_Bookings'), 'WHTaxId', 'AllowsNull') = 1 THEN NULL ELSE WHTaxId END WHERE Id = @Id;
END;
GO

-- The customer's current spaces (one row per booking detail): a room of a multi-room booking uses its own detail's space.
CREATE OR ALTER PROCEDURE dbo.WN_Customers_GetActiveSpaces
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        bd.Id AS BookingDetailId,
        bd.BookingGuid,
        ISNULL(bd.SpaceName, N'Dedicated Space') AS SpaceName,
        ISNULL(bd.SpaceCode, N'') AS SpaceCode,
        ISNULL(bd.SpaceCategory, N'Private Office') AS SpaceCategory,
        bd.StartDateTime,
        bd.EndDateTime,
        ISNULL(s.Capacity, 1) AS Capacity,
        (SELECT COUNT(1) FROM dbo.WN_BookingAttendants ba WHERE ba.BookingDetailId = bd.Id AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))) AS ActiveAttendantsCount
    FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
    CROSS JOIN (SELECT Code, Email FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @CustomerId) cust
    -- The detail's own space (two spaces can share a name, e.g. Office 312 at I-8 and at F-7): one row, its capacity. A room of a multi-room booking uses its own detail's space.
    OUTER APPLY (SELECT TOP 1 sp.Capacity, sp.Price FROM dbo.WN_Spaces sp WITH (NOLOCK)
                  WHERE sp.Id = COALESCE(bd.SpaceId, b.SpaceId) OR (COALESCE(bd.SpaceId, b.SpaceId) IS NULL AND sp.Code = bd.SpaceCode)
                  ORDER BY CASE WHEN sp.Id = COALESCE(bd.SpaceId, b.SpaceId) THEN 0 ELSE 1 END, sp.Id) s
    WHERE (bd.CustomerCode = cust.Code OR (cust.Email IS NOT NULL AND bd.CustomerEmail = cust.Email))
      AND bd.IsDeleted = 0
      -- current bookings only (same rule as the door-access overview / suspensions):
      AND ISNULL(b.IsDeleted, 0) = 0
      AND b.BookingStatusId NOT IN (3, 4, 6, 86) -- rejected / old cancelled / no show / cancelled
      AND bd.EndDateTime >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) -- not ended
    ORDER BY bd.Id DESC;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_GetSummary
    @BookingDetailId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        bd.Id AS BookingDetailId,
        bd.BookingGuid,
        bd.SpaceName,
        bd.SpaceCode,
        bd.SpaceCategory,
        bd.RentAmount,
        bd.Amount,
        s.Price AS SpacePrice,
        ISNULL(s.Capacity, 1) AS Capacity,
        (SELECT COUNT(1) FROM dbo.WN_BookingAttendants ba WHERE ba.BookingDetailId = bd.Id AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))) AS CurrentActiveAttendants
    FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
    LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
    -- The detail's own space (two spaces can share a name, e.g. Office 312 at I-8 and at F-7): one row, its capacity. A room of a multi-room booking uses its own detail's space.
    OUTER APPLY (SELECT TOP 1 sp.Capacity, sp.Price FROM dbo.WN_Spaces sp WITH (NOLOCK)
                  WHERE sp.Id = COALESCE(bd.SpaceId, b.SpaceId) OR (COALESCE(bd.SpaceId, b.SpaceId) IS NULL AND sp.Code = bd.SpaceCode)
                  ORDER BY CASE WHEN sp.Id = COALESCE(bd.SpaceId, b.SpaceId) THEN 0 ELSE 1 END, sp.Id) s
    WHERE bd.Id = @BookingDetailId;
END;
GO

-- A customer's (or a user's) invoices: result 1 = the total, result 2 = the page, newest first. @BookingId NULL = every booking;
-- else that booking's invoices, a combined invoice that includes it too.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetByCustomer
    @CustomerId INT,
    @UserId     INT,
    @StatusId   INT = NULL,
    @BookingId  INT = NULL,
    @Offset     INT,
    @Limit      INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(1) FROM dbo.WN_Invoices i WITH (NOLOCK)
    WHERE (
        (@CustomerId > 0 AND (
            -- Never compare i.UserId with @CustomerId: user and customer ids are different sequences,
            -- so customer #50 would get user #50's invoices (another person's).
            i.UserId IN (SELECT UserId FROM dbo.WN_Customers WHERE Id = @CustomerId AND UserId IS NOT NULL)
            -- WN_Bookings has no CustomerId: a booking belongs to the customer by CustomerCode or UserId.
            OR i.BookingId IN (
                SELECT bk.Id FROM dbo.WN_Bookings bk WITH (NOLOCK)
                JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = @CustomerId
                WHERE bk.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND bk.UserId = cu.UserId)
            )
            OR i.UserId IN (
                SELECT u.Id FROM dbo.WN_Users u WITH (NOLOCK)
                INNER JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Email = u.Email
                WHERE c.Id = @CustomerId
                  AND LTRIM(RTRIM(ISNULL(c.Email, ''))) <> ''  -- a blank email must not match other blank-email accounts
            )
        ))
        OR (@UserId > 0 AND i.UserId = @UserId)
    )
    AND (@StatusId IS NULL OR @StatusId <= 0 OR i.StatusId = @StatusId)
    AND (@BookingId IS NULL OR i.BookingId = @BookingId OR EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings ib WITH (NOLOCK) WHERE ib.InvoiceId = i.Id AND ib.BookingId = @BookingId))   -- one booking of the customer (customer page filter)
    AND ISNULL(i.StatusId, 0) <> 40
    AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus <> 'PendingApproval');

    SELECT
        i.Id,
        i.PublicId,
        i.InvoiceNumber,
        i.UserId,
        i.BookingId,
        i.IssuedOn,
        i.DueOn,
        COALESCE(i.BillingPeriodStart, b.StartOn) AS BillingPeriodStart,
        COALESCE(i.BillingPeriodEnd, b.EndOn) AS BillingPeriodEnd,
        ISNULL(i.SubTotal, 0) AS SubTotal,
        ISNULL(i.DiscountTotal, 0) AS DiscountTotal,
        ISNULL(i.TaxTotal, 0) AS TaxTotal,
        ISNULL(i.GrandTotal, 0) AS GrandTotal,
        ISNULL(i.PaidTotal, 0) AS PaidTotal,
        ISNULL(i.GrandTotal - ISNULL(i.WHTAmount, 0) - i.PaidTotal, 0) AS BalanceDue,
        i.CurrencyCode,
        i.StatusId,
        i.InvoiceTypeId,
        i.Notes,
        i.CreatedOn,
        CASE
            WHEN bs.BaseStatus IN ('Paid', 'Cancelled') THEN bs.BaseStatus
            WHEN ISNULL(i.GrandTotal - ISNULL(i.WHTAmount, 0) - i.PaidTotal, 0) <= 0 THEN 'Paid'
            WHEN bs.BaseStatus IN ('Unpaid', 'Partial') AND i.DueOn IS NOT NULL AND CAST(i.DueOn AS DATE) < CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE) THEN 'Overdue'
            WHEN ISNULL(i.PaidTotal, 0) > 0 THEN 'Partial'
            ELSE bs.BaseStatus
        END AS StatusLabel
    FROM dbo.WN_Invoices i WITH (NOLOCK)
    LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
    CROSS APPLY (
        SELECT COALESCE(
            -- legacy values on older rows
            CASE i.StatusId WHEN 1 THEN 'Unpaid' WHEN 2 THEN 'Paid' WHEN 3 THEN 'Partial' WHEN 4 THEN 'Overdue' WHEN 5 THEN 'Cancelled' END,
            -- OrderStatus IDs (looked up, not hard-coded)
            (SELECT CASE LTRIM(RTRIM(os.Description)) WHEN 'Un Paid' THEN 'Unpaid' WHEN 'Challan Expire' THEN 'Overdue' ELSE LTRIM(RTRIM(os.Description)) END
               FROM dbo.OrderStatus os WITH (NOLOCK) WHERE os.Id = i.StatusId),
            'Unknown') AS BaseStatus
    ) bs
    WHERE (
        (@CustomerId > 0 AND (
            -- Never compare i.UserId with @CustomerId: user and customer ids are different sequences,
            -- so customer #50 would get user #50's invoices (another person's).
            i.UserId IN (SELECT UserId FROM dbo.WN_Customers WHERE Id = @CustomerId AND UserId IS NOT NULL)
            -- WN_Bookings has no CustomerId: a booking belongs to the customer by CustomerCode or UserId.
            OR i.BookingId IN (
                SELECT bk.Id FROM dbo.WN_Bookings bk WITH (NOLOCK)
                JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = @CustomerId
                WHERE bk.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND bk.UserId = cu.UserId)
            )
            OR i.UserId IN (
                SELECT u.Id FROM dbo.WN_Users u WITH (NOLOCK)
                INNER JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Email = u.Email
                WHERE c.Id = @CustomerId
                  AND LTRIM(RTRIM(ISNULL(c.Email, ''))) <> ''  -- a blank email must not match other blank-email accounts
            )
        ))
        OR (@UserId > 0 AND i.UserId = @UserId)
    )
    AND (@StatusId IS NULL OR @StatusId <= 0 OR i.StatusId = @StatusId)
    AND (@BookingId IS NULL OR i.BookingId = @BookingId OR EXISTS (SELECT 1 FROM dbo.WN_InvoiceBookings ib WITH (NOLOCK) WHERE ib.InvoiceId = i.Id AND ib.BookingId = @BookingId))   -- one booking of the customer (customer page filter)
    AND ISNULL(i.StatusId, 0) <> 40
    AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus <> 'PendingApproval')
    ORDER BY i.Id DESC
    OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
END;
GO

-- The same rules and status lookups as dbo.WN_Invoices_RevertApproval (which checks them again under a lock).
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetRevertState
    @InvoiceId INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @PaidId      INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Paid' ORDER BY Id), 2);
    DECLARE @PartialId   INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Partial' ORDER BY Id), 3);
    DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
    DECLARE @DeletedId   INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) IN ('Delete', 'Deleted') ORDER BY Id), 40);
    SELECT i.Id, i.InvoiceNumber, i.ApprovalStatus,
           CAST(CASE WHEN ISNULL(i.StatusId, 0) IN (40, @DeletedId) THEN 1 ELSE 0 END AS BIT) AS IsDeleted,
           CAST(CASE WHEN ISNULL(i.StatusId, 0) IN (5, @CancelledId) THEN 1 ELSE 0 END AS BIT) AS IsCancelled,
           CAST(CASE WHEN ISNULL(i.OneBillStatus, 0) IN (1, 2) OR i.OneBillNumber IS NOT NULL OR i.EzPayInvoiceId IS NOT NULL
                     THEN 1 ELSE 0 END AS BIT) AS OnOneBill,
           CAST(CASE WHEN ISNULL(i.PaidTotal, 0) > 0
                       OR ISNULL(i.StatusId, 0) IN (2, @PaidId, 3, @PartialId)
                       OR EXISTS (SELECT 1 FROM dbo.WN_FeeReceipts fr WITH (NOLOCK) WHERE fr.InvoiceIdGUID = i.PublicId AND ISNULL(fr.Status, 1) <> 0)
                       OR EXISTS (SELECT 1 FROM dbo.WN_Payments p WITH (NOLOCK) WHERE p.InvoiceId = i.Id AND p.StatusId = 2)
                       OR EXISTS (SELECT 1 FROM dbo.WN_OneBill_Payments op WITH (NOLOCK) WHERE op.InvoiceId = i.Id AND op.Outcome = 'Applied')
                     THEN 1 ELSE 0 END AS BIT) AS HasMoney
      FROM dbo.WN_Invoices i WITH (NOLOCK)
     WHERE i.Id = @InvoiceId;
END;
GO
