
-- =========================================================================================
-- Helper / Core Stored Procedure: dbo.WN_TransferRequest_FinalizeInternal
-- Executes booking creation, settlement, money movement, fee receipt, deposit & history
-- =========================================================================================
CREATE   PROCEDURE dbo.WN_TransferRequest_FinalizeInternal
    @RequestId          INT,
    @MatchedCVId        INT,
    @ActorId            INT,
    @ActorEmail         NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @OldBookingId INT, @ToLocationId INT, @ToCompanyId INT, @FromLocationId INT, @FromCompanyId INT;
    DECLARE @TargetSpaceId INT, @EffectiveDate DATE, @Notes NVARCHAR(MAX), @TransferFee DECIMAL(18, 2);

    SELECT 
        @OldBookingId     = tr.OldBookingId,
        @ToLocationId     = tr.ToLocationId,
        @ToCompanyId      = tr.ToCompanyId,
        @FromLocationId   = tr.FromLocationId,
        @FromCompanyId    = tr.FromCompanyId,
        @TargetSpaceId    = tr.TargetSpaceId,
        @EffectiveDate    = tr.EffectiveDate,
        @Notes            = tr.Notes,
        @TransferFee      = tr.TransferFee
    FROM dbo.WN_TransferRequests tr WITH (UPDLOCK, HOLDLOCK)
    WHERE tr.Id = @RequestId;

    IF @TargetSpaceId IS NULL
    BEGIN
        RAISERROR('No target space selected for this transfer.', 16, 1);
        RETURN;
    END

    -- Lock and re-validate old booking
    DECLARE @OldMonthlyRent DECIMAL(18, 2), @OldStartOn DATETIME2, @OldEndOn DATETIME2;
    DECLARE @OldCustomerCode NVARCHAR(50), @OldUserId INT, @OldOfferingType NVARCHAR(50);
    DECLARE @BillingPeriodStart DATETIME, @BillingPeriodEnd DATETIME;

    SELECT 
        @OldMonthlyRent     = b.MonthlyRent,
        @OldStartOn         = b.StartOn,
        @OldEndOn           = b.EndOn,
        @OldCustomerCode    = b.CustomerCode,
        @OldUserId          = b.UserId,
        @OldOfferingType    = b.OfferingType,
        @BillingPeriodStart = b.BillingPeriodStart,
        @BillingPeriodEnd   = b.BillingPeriodEnd
    FROM dbo.WN_Bookings b WITH (UPDLOCK, HOLDLOCK)
    WHERE b.Id = @OldBookingId;

    -- Re-check unpaid-invoice blocker
    IF EXISTS (
        SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK)
        WHERE i.BookingId = @OldBookingId
          AND ISNULL(i.StatusId, 0) NOT IN (5, 40)
          AND (i.GrandTotal - i.PaidTotal) > 0
          AND i.StatusId <> 2
          AND ISNULL(i.ApprovalStatus, N'Approved') = N'Approved'
    )
    BEGIN
        RAISERROR('Transfer blocked: booking has issued, unpaid invoices.', 16, 1);
        RETURN;
    END

    -- Lock and re-validate target space
    DECLARE @NewSpaceCapacity INT, @NewSpaceBasePrice DECIMAL(18, 2), @NewSpaceOfferingType NVARCHAR(50);
    SELECT 
        @NewSpaceCapacity     = CAST(ISNULL(s.Capacity, 1) AS INT),
        @NewSpaceBasePrice    = ISNULL(s.Price, 0.00),
        @NewSpaceOfferingType = @OldOfferingType
    FROM dbo.WN_Spaces s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.Id = @TargetSpaceId AND s.LocationId = @ToLocationId AND ISNULL(s.IsActive, 1) = 1;

    IF @NewSpaceCapacity IS NULL
    BEGIN
        RAISERROR('Target space not found or does not belong to destination location.', 16, 1);
        RETURN;
    END

    -- Check space overlap for remaining term
    IF EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b WITH (UPDLOCK, HOLDLOCK)
        WHERE b.SpaceId = @TargetSpaceId
          AND ISNULL(b.IsDeleted, 0) = 0
          AND b.BookingStatusId IN (1, 2, 5, 33)
          AND b.StartOn <= @OldEndOn
          AND b.EndOn >= CAST(@EffectiveDate AS DATETIME2)
    )
    BEGIN
        RAISERROR('The selected space is no longer available. Please select another space.', 16, 1);
        RETURN;
    END

    -- Resolve Matched Customer info at ToCompanyId
    DECLARE @MatchedCustomerCode NVARCHAR(50), @MatchedUserId INT, @CustGuid UNIQUEIDENTIFIER;
    SELECT 
        @MatchedCustomerCode = cv.Code
    FROM dbo.CustomersVendors cv WITH (NOLOCK)
    WHERE cv.Id = @MatchedCVId;

    SELECT TOP 1 
        @MatchedUserId = c.UserId,
        @CustGuid      = c.IdGUID
    FROM dbo.WN_Customers c WITH (NOLOCK)
    WHERE c.Code = @MatchedCustomerCode OR (c.UserId IS NOT NULL AND c.UserId = @OldUserId);

    IF @CustGuid IS NULL SET @CustGuid = NEWID();

    -- Calculate Settlement
    DECLARE @PeriodStart DATE = CAST(ISNULL(@BillingPeriodStart, @OldStartOn) AS DATE);
    DECLARE @PeriodEnd DATE   = CAST(ISNULL(@BillingPeriodEnd, @OldEndOn) AS DATE);

    IF @EffectiveDate < @PeriodStart SET @EffectiveDate = @PeriodStart;
    IF @EffectiveDate > @PeriodEnd SET @EffectiveDate = @PeriodEnd;

    DECLARE @DaysUsed INT = DATEDIFF(DAY, @PeriodStart, @EffectiveDate);
    IF @DaysUsed < 0 SET @DaysUsed = 0;

    DECLARE @RemainingDays INT = DATEDIFF(DAY, @EffectiveDate, @PeriodEnd);
    IF @RemainingDays < 0 SET @RemainingDays = 0;

    DECLARE @RateA DECIMAL(18, 4) = ISNULL(@OldMonthlyRent, 0.00) / 30.0;
    DECLARE @RateB DECIMAL(18, 4) = ISNULL(@NewSpaceBasePrice, 0.00) / 30.0;

    DECLARE @CreditAtA DECIMAL(18, 2)   = ROUND(@RemainingDays * @RateA, 2);
    DECLARE @RepricedAtB DECIMAL(18, 2) = ROUND(@RemainingDays * @RateB, 2);
    DECLARE @Adjustment DECIMAL(18, 2)  = @RepricedAtB - @CreditAtA;

    -- Retrieve old security deposit amount
    DECLARE @OldDepositAmount DECIMAL(18, 2) = 0.00;
    SELECT TOP 1 @OldDepositAmount = Amount
    FROM dbo.WN_SecurityDeposits WITH (NOLOCK)
    WHERE BookingId = @OldBookingId
    ORDER BY Id DESC;

    IF @OldDepositAmount IS NULL SET @OldDepositAmount = 0.00;

    -- 1. End Old Booking at Sending Company
    UPDATE dbo.WN_Bookings SET
        BookingStatusId = 33, -- Transferred
        CancelReason    = N'Transferred to branch: ' + CAST(@RequestId AS NVARCHAR(30)),
        UpdatedOn       = SYSUTCDATETIME(),
        UpdatedById     = @ActorId
    WHERE Id = @OldBookingId;

    -- 2. Create New Booking at Receiving Company
    DECLARE @NewBookingId INT;
    INSERT INTO dbo.WN_Bookings (
        IdGUID, BookingDate, CustomerCode, TotalAmount, Notes,
        CreatedOn, UserId, SpaceId, StartOn, EndOn, BookingStatusId,
        IsDeleted, CreatedById, MonthlyRent, Capacity, OfferingType,
        BillingPeriodStart, BillingPeriodEnd, TransferredFromBookingId,
        TransferCreditBalance
    )
    VALUES (
        NEWID(), SYSUTCDATETIME(), @MatchedCustomerCode, @NewSpaceBasePrice, @Notes,
        SYSUTCDATETIME(), @MatchedUserId, @TargetSpaceId, CAST(@EffectiveDate AS DATETIME2), @OldEndOn, 1,
        0, @ActorId, @NewSpaceBasePrice, @NewSpaceCapacity, @NewSpaceOfferingType,
        CAST(@EffectiveDate AS DATETIME), @BillingPeriodEnd, @OldBookingId,
        CASE WHEN @Adjustment < 0 THEN ABS(@Adjustment) ELSE 0.00 END
    );
    SET @NewBookingId = SCOPE_IDENTITY();

    -- Link old booking to new booking
    UPDATE dbo.WN_Bookings SET TransferredToBookingId = @NewBookingId WHERE Id = @OldBookingId;

    -- 3. Invoicing Adjustment if > 0
    DECLARE @SettlementInvoiceId INT = NULL;
    IF @Adjustment > 0
    BEGIN
        DECLARE @GrandTotal DECIMAL(18, 2) = @Adjustment + ISNULL(@TransferFee, 0.00);
        DECLARE @InvCode NVARCHAR(50) = N'INV-TR-' + CAST(@NewBookingId AS NVARCHAR(30));

        INSERT INTO dbo.WN_Invoices (
            PublicId, BookingId, InvoiceNumber, CustomerCode, LocationId,
            IssuedOn, DueOn, SubTotal, GrandTotal, PaidTotal,
            StatusId, ApprovalStatus, CreatedById, CreatedOn, Notes
        )
        VALUES (
            NEWID(), @NewBookingId, @InvCode, @MatchedCustomerCode, @ToLocationId,
            @EffectiveDate, DATEADD(DAY, 7, @EffectiveDate), @GrandTotal, @GrandTotal, 0.00,
            1, N'Approved', @ActorId, SYSUTCDATETIME(), N'Transfer settlement adjustment'
        );
        SET @SettlementInvoiceId = SCOPE_IDENTITY();
    END

    -- 4. Money Movement & Pending Payment Record
    DECLARE @FromBranchName NVARCHAR(150);
    SELECT @FromBranchName = Name FROM dbo.WN_Locations WITH (NOLOCK) WHERE Id = @FromLocationId;

    -- Create WN_FeeReceipts at Receiving Company (Marked Pending)
    DECLARE @ReceiptId INT = NULL;
    INSERT INTO dbo.WN_FeeReceipts (
        IdGUID, CustomerIdGUID, TotalAmount, RoomRentExclTax,
        ReceiptDate, CreatedOn, CreatedById, Remarks,
        CompanyId, BranchId, IsPendingTransferReceipt, Status
    )
    VALUES (
        NEWID(), @CustGuid, @CreditAtA, @CreditAtA,
        @EffectiveDate, SYSUTCDATETIME(), @ActorId,
        N'Paid by ' + ISNULL(@FromBranchName, N'Sending Branch') + N' on behalf of customer',
        @ToCompanyId, @ToLocationId, 1, 1
    );
    SET @ReceiptId = SCOPE_IDENTITY();

    -- Create new Security Deposit record at Receiving Company
    INSERT INTO dbo.WN_SecurityDeposits (
        PublicId, BookingId, UserId, Amount, StatusId, HeldOn,
        Notes, CreatedOn, UpdatedById, CustomerId
    )
    VALUES (
        NEWID(), @NewBookingId, ISNULL(@MatchedUserId, 0), @OldDepositAmount, 1, SYSUTCDATETIME(),
        N'Transferred from branch booking #' + CAST(@OldBookingId AS NVARCHAR(30)),
        SYSUTCDATETIME(), @ActorId, @MatchedCustomerCode
    );

    -- Insert into dbo.WN_TransferPendingPayments
    DECLARE @PendingPaymentId INT;
    INSERT INTO dbo.WN_TransferPendingPayments (
        TransferRequestId, FromCompanyId, FromLocationId, ToCompanyId, ToLocationId,
        OldBookingId, NewBookingId, RentAmount, DepositAmount, TotalAmount,
        ReceiptId, IsConfirmed, CreatedAt
    )
    VALUES (
        @RequestId, @FromCompanyId, @FromLocationId, @ToCompanyId, @ToLocationId,
        @OldBookingId, @NewBookingId, @CreditAtA, @OldDepositAmount, (@CreditAtA + @OldDepositAmount),
        @ReceiptId, 0, SYSUTCDATETIME()
    );
    SET @PendingPaymentId = SCOPE_IDENTITY();

    -- 5. History & Audit
    INSERT INTO dbo.WN_BookingTransfers (
        OldBookingId, NewBookingId, OldSpaceId, NewSpaceId, LocationId,
        OldCompanyId, NewCompanyId, EffectiveDate, PeriodStartDate, PeriodEndDate,
        OldMonthlyRate, NewMonthlyRate, DaysUsed, RemainingDays,
        CreditAtOldRate, RepricedAtNewRate, Adjustment, SettlementOutcome,
        SettlementInvoiceId, TransferFee, Notes,
        InitiatedById, InitiatedByEmail, CreatedOn, TransferRequestId
    )
    VALUES (
        @OldBookingId, @NewBookingId, (SELECT SpaceId FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @OldBookingId), @TargetSpaceId, @ToLocationId,
        @FromCompanyId, @ToCompanyId, @EffectiveDate, @PeriodStart, @PeriodEnd,
        @OldMonthlyRent, @NewSpaceBasePrice, @DaysUsed, @RemainingDays,
        @CreditAtA, @RepricedAtB, @Adjustment, 
        CASE WHEN @Adjustment > 0 THEN N'Invoiced' WHEN @Adjustment < 0 THEN N'CreditApplied' ELSE N'NoCharge' END,
        @SettlementInvoiceId, ISNULL(@TransferFee, 0.00), @Notes,
        @ActorId, @ActorEmail, SYSUTCDATETIME(), @RequestId
    );

    UPDATE dbo.WN_TransferRequests SET
        Status              = N'completed',
        MatchedCustomerId   = @MatchedCVId,
        NewBookingId        = @NewBookingId,
        SettlementInvoiceId = @SettlementInvoiceId,
        FinalizedAt         = SYSUTCDATETIME()
    WHERE Id = @RequestId;

    INSERT INTO dbo.WN_AuditLog (
        EntityName, RecordId, Operation, OldValues, NewValues, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp
    )
    VALUES (
        N'WN_TransferRequests', CAST(@RequestId AS NVARCHAR(64)), 'U',
        (SELECT N'pending' AS OldStatus FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
        (SELECT N'completed' AS Status, @NewBookingId AS NewBookingId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
        @ActorId, @ActorEmail, SYSUTCDATETIME(), N'BranchTransfer'
    );

    -- Return summary row
    SELECT 
        @RequestId AS RequestId,
        @NewBookingId AS NewBookingId,
        @PendingPaymentId AS PendingPaymentId,
        @CreditAtA AS CreditAtA,
        @RepricedAtB AS RepricedAtB,
        @Adjustment AS Adjustment,
        @SettlementInvoiceId AS SettlementInvoiceId,
        N'completed' AS Status;
END;
