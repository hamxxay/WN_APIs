-- =====================================================================================================================
-- TRF_04 dbo.WN_Booking_TransferSpace: a space transfer after the 1st splits that month in two rows of the new booking's schedule.
--   (TRF_03 is an earlier change of this procedure: WHT is not owed. This is the next one.)
--   Before: row 1 started on the effective date (THROW 50116 otherwise), so the days before it (e.g. 1-14 Nov for a move on
--   15 Nov) were on no row of the new booking. When that month was not invoiced on the old booking, the plan's next billing date
--   was the effective date and the transfer was refused (THROW 50106).
--   Now (the API sends it, TransferPlanCalculator.FullFirstMonth): row 1 = the days before the effective date at the old row's
--   figures (old space), row 2 = the effective date to the month's end at the new rent. Month invoiced on the old booking: row 1
--   is settled (paid in full) and row 2 settles as before. Not invoiced: both rows are billed on the new booking (next billing
--   date = row 1's start; billing period left empty, as a new booking's).
--   Changes, on the lines marked TRF_04: 50106 is checked against row 1's start when a schedule is sent; 50116 also allows row 1
--   to start earlier in the effective date's month (not before the old booking's start) when a row starts on the effective date;
--   BillingPeriodStart / End of the new booking are NULL when a row on or before the effective date is still to bill.
--   Nothing else is changed. A room transfer is not changed (other procedure).
-- Base: the SAC400 text of 22 December 2026 (= CMB_61), saved in Database/Transfers/_undo_20261222/WN_Booking_TransferSpace_before_TRF_04.txt.
--   Before you run on live, compare that file with the live text
--   (SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Booking_TransferSpace'))). If they differ, rebuild this script from the live text.
-- Run order: before the API that sends the two rows (an older API still sends row 1 from the effective date, which stays valid).
--
-- BEFORE YOU RUN: test database (SAC400) first, then live. Run the whole file as ONE batch.
--   Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON: SSMS and DBeaver do this by default; sqlcmd needs -I.
-- Undo: run the undo file back, with its first word CREATE changed to CREATE OR ALTER.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Booking_TransferSpace
    @OldBookingId       INT,
    @NewSpaceId         INT,
    @EffectiveDate      DATE,
    @TransferFee        DECIMAL(18, 2)  = 0.00,
    @Notes              NVARCHAR(MAX),
    @UpdatedById        INT             = NULL,
    @UserEmail          NVARCHAR(256)   = NULL,
    @PerSeatPrice       DECIMAL(18, 2)  = NULL,  -- TRF_02: price per seat for the new space (NULL = the client's current price per seat)
    @NewDeposit         DECIMAL(18, 2)  = NULL,  -- new booking SecurityDepositRequired (NULL = the old booking's)
    @SettleRent         DECIMAL(18, 2)  = NULL,  -- plan settlement: rent after discount incl. service charge (NOT NULL = replaces the daily-rate settlement)
    @SettleServiceCharge DECIMAL(18, 2) = NULL,  -- plan settlement: the service-charge part of @SettleRent
    @SettleTax          DECIMAL(18, 2)  = NULL,  -- plan settlement: tax
    @CreditAmount       DECIMAL(18, 2)  = NULL,  -- plan: TransferCreditBalance of the new booking (replaces the computed one)
    @NextBillingDate    DATE            = NULL,  -- plan: NextBillingDate of the new booking (BillingPeriodEnd = the day before)
    @ScheduleJson       NVARCHAR(MAX)   = NULL,  -- plan: rent schedule rows of the new booking
    @TransferRequestId  INT             = NULL   -- plan: dbo.WN_SpaceTransferRequests row to mark Approved
AS
BEGIN
    -- TRF_02_REDESIGN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;
    BEGIN TRY
        -- 1. Lock and read Old Booking
        DECLARE @OldSpaceId INT, @OldLocationId INT, @OldStartOn DATETIME2, @OldEndOn DATETIME2;
        DECLARE @OldMonthlyRent DECIMAL(18, 2), @OldDiscountPct DECIMAL(5, 2), @OldDiscountAmt DECIMAL(18, 2), @OldDiscountType NVARCHAR(20);
        DECLARE @OldOfferingType NVARCHAR(50), @OldShiftType NVARCHAR(20), @OldStatusId TINYINT;
        DECLARE @OldSecReq DECIMAL(18, 2), @OldSecPaid DECIMAL(18, 2), @OldSecMonths INT;
        DECLARE @OldBPStart DATE, @OldBPEnd DATE, @BillingPeriodMonths INT;
        DECLARE @UserId INT, @CustomerCode NVARCHAR(50), @CustomerEmail NVARCHAR(256);
        DECLARE @SendWHTInvoice BIT, @WHTaxId INT;
        DECLARE @RentAccountId INT, @AccountReceivableId INT, @ServicesIncomeId INT, @SalesTaxId INT, @SecurityReceivedId INT;
        DECLARE @OldNotes NVARCHAR(MAX);

        SELECT 
            @OldSpaceId             = b.SpaceId,
            @OldStartOn             = b.StartOn,
            @OldEndOn               = b.EndOn,
            @OldMonthlyRent         = COALESCE(NULLIF(b.MonthlyRent, 0), NULLIF(b.MonthlyBasePrice, 0), 0.00),
            @OldDiscountPct         = ISNULL(b.DiscountPercentage, 0.00),
            @OldDiscountAmt         = ISNULL(b.DiscountAmount, 0.00),
            @OldDiscountType        = ISNULL(b.DiscountType, N'Percentage'),
            @OldOfferingType        = b.OfferingType,
            @OldShiftType           = ISNULL(b.ShiftType, N'24_7'),
            @OldStatusId            = b.BookingStatusId,
            @OldSecReq              = ISNULL(b.SecurityDepositRequired, 0.00),
            @OldSecPaid             = ISNULL(b.SecurityDepositPaid, 0.00),
            @OldSecMonths           = ISNULL(b.SecurityDepositMonths, 0),
            @OldBPStart             = CAST(b.BillingPeriodStart AS DATE),
            @OldBPEnd               = CAST(b.BillingPeriodEnd AS DATE),
            @BillingPeriodMonths    = ISNULL(b.BillingPeriodMonths, 1),
            @UserId                 = b.UserId,
            @CustomerCode           = b.CustomerCode,
            @SendWHTInvoice         = ISNULL(b.SendWHTInvoice, 0),
            @WHTaxId                = b.WHTaxId,
            @RentAccountId          = b.RentAccountId,
            @AccountReceivableId    = b.AccountReceivableId,
            @ServicesIncomeId       = b.ServicesIncomeId,
            @SalesTaxId             = b.SalesTaxId,
            @SecurityReceivedId     = b.SecurityReceivedId,
            @OldNotes               = b.Notes
        FROM dbo.WN_Bookings b WITH (UPDLOCK, HOLDLOCK)
        WHERE b.Id = @OldBookingId AND ISNULL(b.IsDeleted, 0) = 0;

        -- TRF_02: the client's current price per seat (base rent before discount / seats of the booking).
        DECLARE @OldPerSeat DECIMAL(18, 2) = (
            SELECT ROUND(COALESCE(NULLIF(b.PerSeatBasePrice, 0),
                                  COALESCE(NULLIF(b.MonthlyRent, 0), NULLIF(b.MonthlyBasePrice, 0), 0.00)
                                  / NULLIF(COALESCE(NULLIF(b.Capacity, 0), (SELECT NULLIF(os.Capacity, 0) FROM dbo.WN_Spaces os WITH (NOLOCK) WHERE os.Id = b.SpaceId), 1), 0)), 2)
            FROM dbo.WN_Bookings b WITH (NOLOCK) WHERE b.Id = @OldBookingId);

        IF @OldSpaceId IS NULL
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Old booking not found.', 16, 1);
            RETURN;
        END

        IF @OldStatusId NOT IN (1, 2, 5, 33)
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Booking is not in an active status.', 16, 1);
            RETURN;
        END

        -- Read old space location & company
        DECLARE @OldCompanyId INT;
        SELECT 
            @OldLocationId = s.LocationId,
            @OldCompanyId  = l.CompanyId
        FROM dbo.WN_Spaces s WITH (NOLOCK)
        LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
        WHERE s.Id = @OldSpaceId;

        -- 2. Lock and read New Space
        DECLARE @NewLocationId INT, @NewCompanyId INT, @NewMonthlyRate DECIMAL(18, 2), @NewFloorId INT, @NewCapacity INT, @NewSpaceName NVARCHAR(200);
        SELECT 
            @NewLocationId  = s.LocationId,
            @NewCompanyId   = l.CompanyId,
            @NewMonthlyRate = ISNULL(s.Price, 0.00),
            @NewFloorId     = s.FloorId,
            @NewCapacity    = ISNULL(s.Capacity, 1),
            @NewSpaceName   = s.Name
        FROM dbo.WN_Spaces s WITH (UPDLOCK, HOLDLOCK)
        LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
        WHERE s.Id = @NewSpaceId AND ISNULL(s.IsActive, 1) = 1;

        -- TRF_02: WN_Spaces.Price is per seat. The new monthly rent = price per seat x seats of the new space.
        DECLARE @ListPerSeat DECIMAL(18, 2) = @NewMonthlyRate;
        DECLARE @AppliedPerSeat DECIMAL(18, 2) = COALESCE(NULLIF(@PerSeatPrice, 0), NULLIF(@OldPerSeat, 0), @ListPerSeat);
        SET @NewMonthlyRate = ROUND(@AppliedPerSeat * ISNULL(@NewCapacity, 1), 2);

        IF @NewLocationId IS NULL
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Target space not found or is inactive.', 16, 1);
            RETURN;
        END

        IF @NewLocationId <> @OldLocationId
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('New space must be located in the same location as current booking.', 16, 1);
            RETURN;
        END

        IF @EffectiveDate IS NULL SET @EffectiveDate = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
        IF @EffectiveDate < CAST(@OldStartOn AS DATE) OR @EffectiveDate > CAST(@OldEndOn AS DATE)
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Effective date must fall between booking start and end date.', 16, 1);
            RETURN;
        END

        -- 3. Overlap check on target space
        DECLARE @NormalizedShift NVARCHAR(20) = CASE 
            WHEN @OldShiftType IN ('24_7', '24/7', '24-by-7', '1', '') OR @OldShiftType IS NULL THEN '24_7'
            WHEN LOWER(@OldShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
            WHEN LOWER(@OldShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
            ELSE LOWER(@OldShiftType)
        END;

        IF EXISTS (
            SELECT 1 FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK)
            WHERE bk.SpaceId = @NewSpaceId
              AND ISNULL(bk.IsDeleted, 0) = 0
              AND bk.BookingStatusId IN (1, 2, 5, 33)
              AND bk.Id <> @OldBookingId
              AND CAST(@EffectiveDate AS DATETIME2) < bk.EndOn
              AND @OldEndOn > bk.StartOn
              AND (
                  @NormalizedShift = '24_7'
                  OR ISNULL(bk.ShiftType, '24_7') = '24_7'
                  OR @NormalizedShift = ISNULL(bk.ShiftType, '24_7')
              )
        )
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Target space is not available for the remaining term.', 16, 1);
            RETURN;
        END

        -- 4. Unpaid invoices check
        IF EXISTS (
            SELECT 1 FROM dbo.WN_vw_InvoiceBookings i WITH (UPDLOCK, HOLDLOCK)   -- CMB_22: the booking covered (view)
            WHERE i.BookingId = @OldBookingId
              AND ISNULL(i.StatusId, 0) NOT IN (5, 40)
              AND (i.GrandTotal - i.PaidTotal - ISNULL(i.WHTAmount, 0) /* TRF_03: WHT is not owed */) > 0
              AND i.StatusId <> 2
              AND ISNULL(i.ApprovalStatus, N'Approved') = N'Approved'
        )
        BEGIN
            ROLLBACK TRANSACTION;
            DECLARE @CmbTrfMsg NVARCHAR(1000) = N'Booking has issued, unpaid invoices. All unpaid invoices must be collected before transfer.' + dbo.WN_CombinedInvoiceBlockNote(@OldBookingId);   -- CMB_61: names a combined invoice
            RAISERROR(N'%s', 16, 1, @CmbTrfMsg);
            RETURN;
        END

        -- 5. Discount Cap re-validation
        DECLARE @OfferingCap DECIMAL(5, 2) = 10.00;
        SELECT TOP 1 @OfferingCap = ISNULL(DiscountCap, 10.00)
        FROM dbo.WN_OfferingType WITH (NOLOCK)
        WHERE (Id = TRY_CAST(@OldOfferingType AS INT) OR Description = @OldOfferingType)
          AND (LocationId IS NULL OR LocationId = @NewLocationId);

        IF @OldDiscountPct > @OfferingCap
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Current booking discount exceeds the target space offering type cap.', 16, 1);
            RETURN;
        END

        -- 6. Settlement Calculation
        DECLARE @PeriodStart DATE = @OldBPStart;
        DECLARE @PeriodEnd DATE = @OldBPEnd;

        IF @PeriodStart IS NULL OR @PeriodEnd IS NULL OR @EffectiveDate < @PeriodStart OR @EffectiveDate > @PeriodEnd
        BEGIN
            SELECT TOP 1 @PeriodStart = CAST(i.BillingPeriodStart AS DATE), @PeriodEnd = CAST(i.BillingPeriodEnd AS DATE)
            FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)   -- CMB_22: the booking covered (view)
            WHERE i.BookingId = @OldBookingId
              AND i.BillingPeriodStart IS NOT NULL
              AND i.BillingPeriodEnd IS NOT NULL
              AND CAST(i.BillingPeriodStart AS DATE) <= @EffectiveDate
              AND CAST(i.BillingPeriodEnd AS DATE) >= @EffectiveDate
            ORDER BY i.Id DESC;
        END

        IF @PeriodStart IS NULL OR @PeriodEnd IS NULL
        BEGIN
            SET @PeriodStart = DATEFROMPARTS(YEAR(@EffectiveDate), MONTH(@EffectiveDate), 1);
            SET @PeriodEnd = EOMONTH(@EffectiveDate);
        END

        -- TRF_02: months already invoiced AHEAD on separate invoices (e.g. 6 months paid on 6 monthly invoices) are settled too:
        -- the period runs to the last day already invoiced, so those months move to the new rate (credit or charge) and the new
        -- booking's billing starts after them (no month is billed twice).
        DECLARE @InvoicedUntil DATE = (SELECT MAX(CAST(i.BillingPeriodEnd AS DATE)) FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)   -- CMB_22: the booking covered (view)
            WHERE i.BookingId = @OldBookingId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86) AND ISNULL(i.ApprovalStatus, N'Approved') = N'Approved' AND i.BillingPeriodEnd IS NOT NULL
              AND CAST(i.BillingPeriodEnd AS DATE) >= @EffectiveDate);
        IF @InvoicedUntil IS NOT NULL AND @InvoicedUntil > @PeriodEnd SET @PeriodEnd = @InvoicedUntil;

        /* OFFER_01 BEGIN */
        -- OFFER_01: a booking with an offer is settled on what was actually invoiced (offer and manual discount taken off),
        -- not on the list rate. A first-period offer counts only while the transfer date is inside an invoice that got the offer.
        DECLARE @OfrFinalRent DECIMAL(18, 2) = NULL;
        SELECT @OfrFinalRent = b.FinalMonthlyRent
          FROM dbo.WN_Bookings b WITH (NOLOCK)
         WHERE b.Id = @OldBookingId AND b.OfferId IS NOT NULL AND ISNULL(b.FinalMonthlyRent, 0) > 0
           AND (b.OfferApplyTo = 'WHOLE_TERM'
                OR EXISTS (SELECT 1 FROM dbo.WN_vw_BookingInvoiceShares i WITH (NOLOCK)   -- CMB_57: did THIS booking get the offer (a combined invoice: its share)
                            WHERE i.BookingId = b.Id AND i.HasOffer = 1 AND ISNULL(i.StatusId, 0) NOT IN (5, 40)
                              AND CAST(i.BillingPeriodStart AS DATE) <= @EffectiveDate AND CAST(i.BillingPeriodEnd AS DATE) >= @EffectiveDate));
        IF @OfrFinalRent IS NOT NULL SET @OldMonthlyRent = @OfrFinalRent;
        /* OFFER_01 END */
        DECLARE @DailyRateA DECIMAL(18, 4) = @OldMonthlyRent / 30.0000;
        DECLARE @DailyRateB DECIMAL(18, 4) = @NewMonthlyRate / 30.0000;
        DECLARE @DaysUsed INT = DATEDIFF(DAY, @PeriodStart, @EffectiveDate);
        IF @DaysUsed < 0 SET @DaysUsed = 0;
        DECLARE @RemainingDays INT = DATEDIFF(DAY, @EffectiveDate, @PeriodEnd) + 1;   -- TRF_01: the period end is a billed day too
        IF @RemainingDays < 0 SET @RemainingDays = 0;

        DECLARE @CreditAtA DECIMAL(18, 2) = ROUND(@RemainingDays * @DailyRateA, 2);
        DECLARE @RepricedAtB DECIMAL(18, 2) = ROUND(@RemainingDays * @DailyRateB, 2);
        DECLARE @Adjustment DECIMAL(18, 2) = @RepricedAtB - @CreditAtA;
        DECLARE @SettlementOutcome NVARCHAR(50) = CASE 
            WHEN @Adjustment > 0 THEN N'Billed'
            WHEN @Adjustment < 0 THEN N'CreditStored'
            ELSE N'NoAdjustment'
        END;
        DECLARE @TransferCreditBalance DECIMAL(18, 2) = CASE WHEN @Adjustment < 0 THEN ABS(@Adjustment) ELSE 0.00 END;

        -- TRF_02_REDESIGN: plan inputs (all NULL = the daily-rate settlement above)
        DECLARE @UsePlan BIT = CASE WHEN @SettleRent IS NOT NULL THEN 1 ELSE 0 END;
        DECLARE @SettleSC DECIMAL(18, 2) = ISNULL(@SettleServiceCharge, 0.00);
        DECLARE @SettleTx DECIMAL(18, 2) = ISNULL(@SettleTax, 0.00);
        IF @UsePlan = 1
        BEGIN
            IF @SettleRent < 0 OR @SettleSC < 0 OR @SettleTx < 0 OR ISNULL(@TransferFee, 0) < 0
                THROW 50101, N'Transfer: settlement rent, service charge, tax and transfer fee cannot be negative.', 1;
            IF @SettleSC > @SettleRent
                THROW 50102, N'Transfer: the settlement service charge cannot be more than the settlement rent.', 1;
            -- the plan replaces the daily-rate adjustment
            SET @Adjustment = CASE WHEN @SettleRent + @SettleTx > 0 THEN @SettleRent + @SettleTx ELSE -ISNULL(@CreditAmount, 0.00) END;
            SET @SettlementOutcome = CASE WHEN @SettleRent + @SettleTx + ISNULL(@TransferFee, 0) > 0 THEN N'Billed'
                                          WHEN ISNULL(@CreditAmount, 0) > 0 THEN N'CreditStored' ELSE N'NoAdjustment' END;
        END
        IF @CreditAmount IS NOT NULL
        BEGIN
            IF @CreditAmount < 0 THROW 50103, N'Transfer: the credit amount cannot be negative.', 1;
            SET @TransferCreditBalance = @CreditAmount;
        END
        IF @NewDeposit IS NOT NULL AND @NewDeposit < 0 THROW 50104, N'Transfer: the new security deposit cannot be negative.', 1;
        IF @PerSeatPrice IS NOT NULL AND @PerSeatPrice <= 0 THROW 50105, N'Transfer: the price per seat must be more than 0.', 1;
        -- TRF_04: with a schedule, the days before the effective date can be a row still to bill, so the next billing date can be
        -- on or before the effective date: it is checked against row 1's start once the schedule is read.
        IF @NextBillingDate IS NOT NULL AND @NextBillingDate <= @EffectiveDate AND @ScheduleJson IS NULL   -- TRF_04
            THROW 50106, N'Transfer: the next billing date must be after the effective date.', 1;

        DECLARE @Sched TABLE (
            RowNo INT NOT NULL, PeriodStart DATE NOT NULL, PeriodEnd DATE NOT NULL, MonthFraction DECIMAL(9, 6) NOT NULL,
            MonthlyRent DECIMAL(18, 2) NOT NULL, ServiceCharge DECIMAL(18, 2) NOT NULL, RoomRent DECIMAL(18, 2) NOT NULL,
            DiscountType NVARCHAR(40) NOT NULL, DiscountValue DECIMAL(18, 4) NOT NULL, DiscountAmount DECIMAL(18, 2) NOT NULL,
            RentAfterDiscount DECIMAL(18, 2) NOT NULL, Tax DECIMAL(18, 2) NOT NULL, SecurityDeposit DECIMAL(18, 2) NULL,
            Total DECIMAL(18, 2) NOT NULL, PaidRent DECIMAL(18, 2) NULL, PaidServiceCharge DECIMAL(18, 2) NULL,
            PaidTax DECIMAL(18, 2) NULL, TransferSettled BIT NOT NULL);
        IF @ScheduleJson IS NOT NULL
        BEGIN
            IF ISJSON(@ScheduleJson) <> 1
                THROW 50110, N'Transfer: the schedule is not valid JSON.', 1;
            IF OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NULL OR COL_LENGTH(N'dbo.WN_BookingSchedule', N'TransferSettled') IS NULL
                THROW 50111, N'Transfer: dbo.WN_BookingSchedule (with the TRF_02 columns) is missing: the rent schedule script has not been run on this database.', 1;
            INSERT INTO @Sched (RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
                                DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, PaidRent, PaidServiceCharge, PaidTax, TransferSettled)
            SELECT j.rowNo, j.periodStart, j.periodEnd, ISNULL(j.monthFraction, 1), ISNULL(j.monthlyRent, 0), ISNULL(j.serviceCharge, 0), ISNULL(j.roomRent, 0),
                   ISNULL(NULLIF(j.discountType, N''), N'Percentage'), ISNULL(j.discountValue, 0), ISNULL(j.discountAmount, 0),
                   ISNULL(j.rentAfterDiscount, 0), ISNULL(j.tax, 0), j.securityDeposit, ISNULL(j.total, 0),
                   j.paidRent, j.paidServiceCharge, j.paidTax, ISNULL(j.transferSettled, 0)
            FROM OPENJSON(@ScheduleJson) WITH (
                rowNo INT '$.rowNo', periodStart DATE '$.periodStart', periodEnd DATE '$.periodEnd', monthFraction DECIMAL(9, 6) '$.monthFraction',
                monthlyRent DECIMAL(18, 2) '$.monthlyRent', serviceCharge DECIMAL(18, 2) '$.serviceCharge', roomRent DECIMAL(18, 2) '$.roomRent',
                discountType NVARCHAR(40) '$.discountType', discountValue DECIMAL(18, 4) '$.discountValue', discountAmount DECIMAL(18, 2) '$.discountAmount',
                rentAfterDiscount DECIMAL(18, 2) '$.rentAfterDiscount', tax DECIMAL(18, 2) '$.tax', securityDeposit DECIMAL(18, 2) '$.securityDeposit',
                total DECIMAL(18, 2) '$.total', paidRent DECIMAL(18, 2) '$.paidRent', paidServiceCharge DECIMAL(18, 2) '$.paidServiceCharge',
                paidTax DECIMAL(18, 2) '$.paidTax', transferSettled BIT '$.transferSettled') j
            WHERE j.rowNo IS NOT NULL AND j.periodStart IS NOT NULL AND j.periodEnd IS NOT NULL;

            DECLARE @JsonRows INT = (SELECT COUNT(*) FROM OPENJSON(@ScheduleJson));
            IF @JsonRows = 0
                THROW 50112, N'Transfer: the schedule has no rows.', 1;
            IF (SELECT COUNT(*) FROM @Sched) <> @JsonRows
                THROW 50113, N'Transfer: every schedule row needs rowNo, periodStart and periodEnd.', 1;
            IF EXISTS (SELECT 1 FROM @Sched GROUP BY RowNo HAVING COUNT(*) > 1)
                THROW 50114, N'Transfer: the schedule has a repeated row number.', 1;
            IF EXISTS (SELECT 1 FROM @Sched WHERE PeriodEnd < PeriodStart)
                THROW 50115, N'Transfer: a schedule row ends before it starts.', 1;
            -- TRF_04: row 1 starts on the effective date, or earlier in the month that holds it (the old space's days before the
            -- transfer, not before the old booking's start); then a row starts on the effective date (the new space's first row).
            IF NOT EXISTS (SELECT 1 FROM (SELECT TOP 1 PeriodStart FROM @Sched ORDER BY RowNo) f
                           WHERE f.PeriodStart = @EffectiveDate
                              OR (f.PeriodStart < @EffectiveDate AND f.PeriodStart >= CAST(@OldStartOn AS DATE)
                                  AND f.PeriodStart > DATEADD(MONTH, -1, @EffectiveDate)))
               OR NOT EXISTS (SELECT 1 FROM @Sched WHERE PeriodStart = @EffectiveDate)
                THROW 50116, N'Transfer: the schedule must start on the effective date, or on the start of its month with a row that starts on the effective date.', 1;
            IF @NextBillingDate IS NOT NULL AND @NextBillingDate < (SELECT TOP 1 PeriodStart FROM @Sched ORDER BY RowNo)   -- TRF_04
                THROW 50106, N'Transfer: the next billing date cannot be before the first month of the schedule.', 1;
            IF EXISTS (SELECT 1 FROM (SELECT PeriodStart, LAG(PeriodEnd) OVER (ORDER BY RowNo) AS PrevEnd FROM @Sched) x
                       WHERE x.PrevEnd IS NOT NULL AND x.PeriodStart <> DATEADD(DAY, 1, x.PrevEnd))
                THROW 50117, N'Transfer: the schedule rows must be contiguous (each row starts the day after the previous one ends, no gaps or overlaps).', 1;
            IF (SELECT MAX(PeriodEnd) FROM @Sched) > CAST(@OldEndOn AS DATE)
                THROW 50118, N'Transfer: the schedule runs past the end of the booking.', 1;
        END

        -- 7. Get Status 'Transferred' Id
        DECLARE @TransferredStatusId TINYINT = (SELECT TOP 1 Id FROM dbo.WN_BookingStatuses WHERE Code = N'Transferred');
        IF @TransferredStatusId IS NULL SET @TransferredStatusId = 86; -- fallback to Cancelled if missing

        -- 8. Create New Booking (with staff note and linkage)
        DECLARE @NewBookingId INT;
        DECLARE @NewBookingGuid UNIQUEIDENTIFIER = NEWID();
        DECLARE @NewSubtotal DECIMAL(18, 2) = @NewMonthlyRate * @BillingPeriodMonths;
        DECLARE @NewTotalAmount DECIMAL(18, 2) = @NewSubtotal - (@OldDiscountAmt);
        IF @NewTotalAmount < 0 SET @NewTotalAmount = 0;

        DECLARE @NewBookingNote NVARCHAR(MAX) = CONCAT(@Notes, N' (Transferred from Booking #', @OldBookingId, N')');

        INSERT INTO dbo.WN_Bookings (
            IdGUID, BookingDate, CustomerCode, TotalAmount, Notes,
            CreatedOn, UpdatedOn, ValidityDate, UserId, SpaceId, PricingId,
            StartOn, EndOn, BookingStatusId, IsDeleted, CreatedById, UpdatedById,
            DiscountPercentage, SubtotalAmount, IsFree, DiscountType, DiscountAmount,
            FloorId, AdvanceRentMonths, SecurityDepositMonths, SecurityDepositRequired,
            SecurityDepositPaid, BillingPeriodMonths, SecurityDepositCharged,
            BillingPeriodStart, BillingPeriodEnd, NextBillingDate, MonthlyRent,
            MonthlyBasePrice, PerSeatBasePrice, Capacity, OfferingType, ShiftType, SendWHTInvoice, WHTaxId,
            RentAccountId, AccountReceivableId, ServicesIncomeId, SalesTaxId, SecurityReceivedId,
            TransferredFromBookingId, TransferCreditBalance
        )
        VALUES (
            @NewBookingGuid, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)), @CustomerCode, @NewTotalAmount, @NewBookingNote,
            SYSUTCDATETIME(), SYSUTCDATETIME(), @OldEndOn, @UserId, @NewSpaceId, 0,
            CAST(@EffectiveDate AS DATETIME2), @OldEndOn, 33, 0, @UpdatedById, @UpdatedById,
            @OldDiscountPct, @NewSubtotal, 0, @OldDiscountType, @OldDiscountAmt,
            @NewFloorId, 0, @OldSecMonths, ISNULL(@NewDeposit, @OldSecReq),
            @OldSecPaid, @BillingPeriodMonths, 1,
            -- TRF_04: a row still to bill on or before the effective date: no billing period yet, as a new booking
            CASE WHEN @NextBillingDate <= @EffectiveDate THEN NULL ELSE @EffectiveDate END,
            CASE WHEN @NextBillingDate <= @EffectiveDate THEN NULL ELSE ISNULL(DATEADD(DAY, -1, @NextBillingDate), @PeriodEnd) END,
            ISNULL(@NextBillingDate, @PeriodEnd), @NewMonthlyRate,
            @NewMonthlyRate, @AppliedPerSeat, @NewCapacity, @OldOfferingType, @OldShiftType, @SendWHTInvoice, @WHTaxId,
            @RentAccountId, @AccountReceivableId, @ServicesIncomeId, @SalesTaxId, @SecurityReceivedId,
            @OldBookingId, @TransferCreditBalance
        );
        SET @NewBookingId = SCOPE_IDENTITY();

        -- 9. End Old Booking (with staff note and linkage)
        DECLARE @UpdatedOldNote NVARCHAR(MAX) = CASE 
            WHEN NULLIF(@OldNotes, N'') IS NULL THEN CONCAT(N'[Transfer to #', @NewBookingId, N']: ', @Notes)
            ELSE CONCAT(@OldNotes, CHAR(13), CHAR(10), N'[Transfer to #', @NewBookingId, N']: ', @Notes)
        END;

        UPDATE dbo.WN_Bookings SET
            EndOn                   = CAST(@EffectiveDate AS DATETIME2),
            BookingStatusId         = @TransferredStatusId,
            TransferredToBookingId  = @NewBookingId,
            SecurityDepositRequired = 0.00,
            SecurityDepositPaid     = 0.00,
            Notes                   = @UpdatedOldNote,
            UpdatedOn               = SYSUTCDATETIME(),
            UpdatedById             = @UpdatedById
        WHERE Id = @OldBookingId;

        -- 10. Re-link existing WN_SecurityDeposits to New Booking
        UPDATE dbo.WN_SecurityDeposits SET
            BookingId   = @NewBookingId,
            UpdatedById = @UpdatedById
        WHERE BookingId = @OldBookingId;

        -- 11. Bill Settlement Adjustment and Transfer Fee if due
        DECLARE @SettlementInvoiceId INT = NULL;
        DECLARE @SettlementInvoiceNumber NVARCHAR(50) = NULL;
        DECLARE @InvoiceAmount DECIMAL(18, 2) = CASE WHEN @UsePlan = 1
            THEN @SettleRent + @SettleTx + ISNULL(@TransferFee, 0.00)   -- plan: rent + tax + transfer fee
            ELSE (CASE WHEN @Adjustment > 0 THEN @Adjustment ELSE 0.00 END) + ISNULL(@TransferFee, 0.00) END;

        -- plan: room rent (incl. the transfer fee) + service charge + tax = grand total; daily-rate: no tax, no breakdown
        DECLARE @InvTax DECIMAL(18, 2) = CASE WHEN @UsePlan = 1 THEN @SettleTx ELSE 0.00 END;
        DECLARE @InvSub DECIMAL(18, 2) = @InvoiceAmount - @InvTax;
        DECLARE @InvRoom DECIMAL(18, 2) = CASE WHEN @UsePlan = 1 THEN @SettleRent - @SettleSC + ISNULL(@TransferFee, 0.00) ELSE NULL END;
        DECLARE @InvSvc DECIMAL(18, 2) = CASE WHEN @UsePlan = 1 THEN @SettleSC ELSE NULL END;
        DECLARE @InvTaxSvc DECIMAL(18, 2) = CASE WHEN @UsePlan = 1 THEN @SettleTx ELSE NULL END;

        IF @InvoiceAmount > 0
        BEGIN
            DECLARE @TodayDate DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
            DECLARE @DueDate DATE = EOMONTH(@TodayDate);
            DECLARE @InvNotes NVARCHAR(MAX) = N'Space Transfer Settlement: moved from space #' + CAST(@OldSpaceId AS NVARCHAR(10)) 
                + N' to space #' + CAST(@NewSpaceId AS NVARCHAR(10)) 
                + CASE WHEN @TransferFee > 0 THEN N' (includes PKR ' + CAST(@TransferFee AS NVARCHAR(20)) + N' transfer fee)' ELSE N'' END;

            EXEC dbo.WN_Invoices_Insert
                @UserId                 = @UserId,
                @BookingId              = @NewBookingId,
                @IssuedOn               = @TodayDate,
                @DueOn                  = @DueDate,
                @SubTotal               = @InvSub,
                @DiscountTotal          = 0.00,
                @TaxTotal               = @InvTax,
                @GrandTotal             = @InvoiceAmount,
                @PaidTotal              = 0.00,
                @CurrencyCode           = N'PKR',
                @Notes                  = @InvNotes,
                @InvoiceTypeId          = 4, -- Custom / Settlement
                @SecurityDepositAmount  = 0.00,
                @AccountsCoaId          = @RentAccountId,
                @CreatedById            = @UpdatedById,
                @SyncCustomerVendor     = 1,
                @PostToLedger           = 1,
                @RoomRentExclTax        = @InvRoom,      -- NULL (daily-rate settlement) = WN_Invoices_Insert derives the breakdown
                @ServiceCharges         = @InvSvc,
                @TaxOnServiceCharges    = @InvTaxSvc,
                @InvoiceId              = @SettlementInvoiceId OUTPUT,
                @GeneratedInvoiceNumber = @SettlementInvoiceNumber OUTPUT;

            -- Add line item to WN_InvoiceLines
            INSERT INTO dbo.WN_InvoiceLines (
                InvoiceId, ChargeTypeId, Description, Quantity, UnitPrice, DiscountAmount, TaxRate, AccountId, SortOrder
            )
            VALUES (
                @SettlementInvoiceId, 1, @InvNotes, 1, @InvSub, 0.00,
                CASE WHEN @InvTax > 0 THEN CAST(ROUND(@InvTax / NULLIF(@InvSub, 0), 4) AS DECIMAL(6, 4)) ELSE 0.00 END,
                @RentAccountId, 1
            );
        END

        -- TRF_02_REDESIGN: rent schedule of the new booking (rows settled at transfer carry the settlement invoice)
        IF @ScheduleJson IS NOT NULL
            INSERT INTO dbo.WN_BookingSchedule (
                BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
                DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId, PaidRent, PaidServiceCharge, PaidTax, TransferSettled)
            SELECT @NewBookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue,
                   DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total,
                   CASE WHEN TransferSettled = 1 THEN @SettlementInvoiceId ELSE NULL END,
                   PaidRent, PaidServiceCharge, PaidTax, TransferSettled
            FROM @Sched ORDER BY RowNo;

        -- TRF_02_REDESIGN: credit ledger (+ added)
        IF @TransferCreditBalance > 0
            INSERT INTO dbo.WN_TransferCreditMovements (BookingId, InvoiceId, Amount, Reason)
            VALUES (@NewBookingId, NULL, @TransferCreditBalance, N'Space transfer from booking #' + CAST(@OldBookingId AS NVARCHAR(20)));

        -- 12. Insert Transfer Record in dbo.WN_BookingTransfers (with Company IDs)
        DECLARE @TransferId INT;
        INSERT INTO dbo.WN_BookingTransfers (
            OldBookingId, NewBookingId, OldSpaceId, NewSpaceId, LocationId,
            OldCompanyId, NewCompanyId,
            EffectiveDate, PeriodStartDate, PeriodEndDate, OldMonthlyRate, NewMonthlyRate,
            DaysUsed, RemainingDays, CreditAtOldRate, RepricedAtNewRate, Adjustment,
            SettlementOutcome, SettlementInvoiceId, TransferFee, Notes,
            InitiatedById, InitiatedByEmail, CreatedOn
        )
        VALUES (
            @OldBookingId, @NewBookingId, @OldSpaceId, @NewSpaceId, @NewLocationId,
            @OldCompanyId, @NewCompanyId,
            @EffectiveDate, @PeriodStart, @PeriodEnd, @OldMonthlyRent, @NewMonthlyRate,
            @DaysUsed, @RemainingDays, @CreditAtA, @RepricedAtB, @Adjustment,
            @SettlementOutcome, @SettlementInvoiceId, ISNULL(@TransferFee, 0.00), @Notes,
            @UpdatedById, @UserEmail, SYSUTCDATETIME()
        );
        SET @TransferId = SCOPE_IDENTITY();

        -- TRF_02_REDESIGN: the approved request (manager approval) is done
        IF @TransferRequestId IS NOT NULL
        BEGIN
            DECLARE @ReqBookingId INT, @ReqStatus VARCHAR(20);
            SELECT @ReqBookingId = r.BookingId, @ReqStatus = r.Status
            FROM dbo.WN_SpaceTransferRequests r WITH (UPDLOCK, HOLDLOCK) WHERE r.Id = @TransferRequestId;
            IF @ReqBookingId IS NULL
                THROW 50120, N'Transfer: the transfer request was not found.', 1;
            IF @ReqBookingId <> @OldBookingId
                THROW 50121, N'Transfer: the transfer request belongs to another booking.', 1;
            IF @ReqStatus <> 'Pending'
                THROW 50122, N'Transfer: the transfer request is not Pending (already decided).', 1;
            UPDATE dbo.WN_SpaceTransferRequests
               SET Status = 'Approved', NewBookingId = @NewBookingId, DecidedAt = SYSUTCDATETIME(),
                   DecidedById = ISNULL(@UpdatedById, DecidedById)
             WHERE Id = @TransferRequestId;
        END

        -- 13. Write Audit Log
        DECLARE @AuditJson NVARCHAR(MAX) = (
            SELECT 
                @TransferId AS TransferId,
                @OldBookingId AS OldBookingId,
                @NewBookingId AS NewBookingId,
                @OldSpaceId AS OldSpaceId,
                @NewSpaceId AS NewSpaceId,
                @EffectiveDate AS EffectiveDate,
                @Adjustment AS Adjustment,
                @SettlementOutcome AS Outcome,
                @SettlementInvoiceId AS SettlementInvoiceId
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        );

        INSERT INTO dbo.WN_AuditLog (
            EntityName, RecordId, Operation, OldValues, NewValues,
            ErrorMessage, ErrorSeverity, StackTrace, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
        )
        VALUES (
            N'WN_BookingTransfers', CAST(@TransferId AS NVARCHAR(64)), N'I',
            NULL, @AuditJson,
            NULL, NULL, NULL, @UpdatedById, @UserEmail, SYSUTCDATETIME(), N'SpaceTransfer'
        );

        COMMIT TRANSACTION;

        -- Return output
        SELECT 
            @TransferId AS TransferId,
            @OldBookingId AS OldBookingId,
            @NewBookingId AS NewBookingId,
            @SettlementInvoiceId AS SettlementInvoiceId,
            @SettlementInvoiceNumber AS SettlementInvoiceNumber,
            @TransferCreditBalance AS CreditBalance,
            @TransferCreditBalance AS CreditAmount,
            @Adjustment AS Adjustment,
            @SettlementOutcome AS Outcome;

    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO
