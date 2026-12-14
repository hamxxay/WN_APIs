
-- 3. Preview (@PreviewOnly = 1) or apply a customer change.
--    Preview: result 1 = one summary row (Error set when it cannot be done), result 2 = the invoices that move.
--    Apply:   THROW 50000 with the reason when it cannot be done; else one row (ChangeId, NewBookingId, VoucherId, ...).
CREATE   PROCEDURE dbo.WN_BookingCustomerChange_Run
    @BookingId             INT,
    @NewCustomerId         INT,
    @Mode                  VARCHAR(20),
    @Reason                NVARCHAR(1000) = NULL,
    @ActorId               INT            = NULL,
    @ActorEmail            NVARCHAR(256)  = NULL,
    @PreviewOnly           BIT            = 1,
    @RequestId             INT            = NULL,   -- the Pending request being approved
    @ExpectedEffectiveDate DATE           = NULL    -- the handover date the request was made for
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @NowPkt   DATETIME2(0) = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0));
    DECLARE @Error    NVARCHAR(600) = NULL;
    DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);

    ---------------------------------------------------------------------------
    -- Booking, location, customers
    ---------------------------------------------------------------------------
    DECLARE @Found BIT = 0, @BGuid UNIQUEIDENTIFIER, @StatusId INT, @SpaceId INT, @StartOn DATETIME2, @EndOn DATETIME2,
            @OldUserId INT, @OldCode NVARCHAR(50), @LocationId INT, @CompanyId INT, @BranchId INT, @SpaceName NVARCHAR(200),
            @SecReceivedAcc INT, @TransferCredit DECIMAL(18, 2), @OldNotes NVARCHAR(MAX), @IsMeetingRoom BIT = 0;

    SELECT @Found          = 1,
           @BGuid          = b.IdGUID,
           @StatusId       = b.BookingStatusId,
           @SpaceId        = b.SpaceId,
           @StartOn        = b.StartOn,
           @EndOn          = b.EndOn,
           @OldUserId      = b.UserId,
           @OldCode        = NULLIF(LTRIM(RTRIM(b.CustomerCode)), N''),
           @LocationId     = s.LocationId,
           @CompanyId      = l.CompanyId,
           @BranchId       = l.BranchId,
           @SpaceName      = s.Name,
           @SecReceivedAcc = COALESCE(NULLIF(b.SecurityReceivedId, 0), NULLIF(b.SecurityRecivedId, 0)),
           @TransferCredit = ISNULL(b.TransferCreditBalance, 0),
           @OldNotes       = b.Notes,
           @IsMeetingRoom  = CASE WHEN ISNULL(st.Name, N'') LIKE N'%Meeting%' OR ISNULL(st.Name, N'') LIKE N'%Conference%'
                                    OR ISNULL(s.Name, N'') LIKE N'%Meeting%' OR ISNULL(s.Name, N'') LIKE N'%Conference%' THEN 1 ELSE 0 END
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    LEFT JOIN dbo.WN_Spaces s      WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    LEFT JOIN dbo.WN_Locations l   WITH (NOLOCK) ON l.Id = s.LocationId
    WHERE b.Id = @BookingId AND ISNULL(b.IsDeleted, 0) = 0;

    DECLARE @OldCustomerId INT, @OldCustomerName NVARCHAR(250), @OldEmail NVARCHAR(255);
    SELECT TOP 1 @OldCustomerId = c.Id, @OldCode = ISNULL(@OldCode, c.Code), @OldEmail = c.Email,
           @OldCustomerName = COALESCE(NULLIF(LTRIM(RTRIM(c.Company)), N''), LTRIM(RTRIM(ISNULL(c.FirstName, N'') + N' ' + ISNULL(c.LastName, N''))))
    FROM dbo.WN_Customers c WITH (NOLOCK)
    WHERE (@OldCode IS NOT NULL AND c.Code = @OldCode)
       OR (@OldCode IS NULL AND @OldUserId IS NOT NULL AND c.UserId = @OldUserId)
    ORDER BY CASE WHEN c.Code = @OldCode THEN 0 ELSE 1 END, c.Id;

    DECLARE @NewFound BIT = 0, @NewCode NVARCHAR(50), @NewUserId INT, @NewGuid UNIQUEIDENTIFIER, @NewEmail NVARCHAR(255),
            @NewName NVARCHAR(250), @NewPersonName NVARCHAR(250), @NewActive BIT;
    SELECT @NewFound = 1, @NewCode = c.Code, @NewUserId = c.UserId, @NewGuid = c.IdGUID, @NewEmail = c.Email, @NewActive = c.IsActive,
           @NewPersonName = LTRIM(RTRIM(ISNULL(c.FirstName, N'') + N' ' + ISNULL(c.LastName, N''))),
           @NewName = COALESCE(NULLIF(LTRIM(RTRIM(c.Company)), N''), LTRIM(RTRIM(ISNULL(c.FirstName, N'') + N' ' + ISNULL(c.LastName, N''))))
    FROM dbo.WN_Customers c WITH (NOLOCK)
    WHERE c.Id = @NewCustomerId;

    ---------------------------------------------------------------------------
    -- Rules
    ---------------------------------------------------------------------------
    DECLARE @EffectiveDate DATE = NULL, @LastEnd DATE = NULL;

    IF @Found = 0
        SET @Error = N'Booking not found.';
    ELSE IF ISNULL(@StatusId, 0) NOT IN (1, 2, 5, 33)
        SET @Error = N'Only an active booking can change customer.';
    ELSE IF @IsMeetingRoom = 1
        SET @Error = N'A meeting room booking cannot change customer.';
    ELSE IF @Mode NOT IN ('Edit', 'NewCustomer')
        SET @Error = N'Choose how to change the customer: edit this booking or hand it over to a new customer.';
    ELSE IF @NewFound = 0
        SET @Error = N'The new customer was not found.';
    ELSE IF ISNULL(@NewActive, 1) = 0
        SET @Error = N'The new customer is inactive. Activate the customer first.';
    ELSE IF @NewUserId IS NULL
        SET @Error = N'The new customer has no login yet. Create their login on the Customers page first.';
    ELSE IF @NewCustomerId = @OldCustomerId OR (@OldCode IS NOT NULL AND @NewCode = @OldCode) OR @NewUserId = @OldUserId
        SET @Error = N'The booking already belongs to this customer.';
    ELSE IF EXISTS (SELECT 1 FROM dbo.WN_BookingCustomerChanges WITH (NOLOCK)
                    WHERE BookingId = @BookingId AND Status = 'Pending' AND Id <> ISNULL(@RequestId, 0))
        SET @Error = N'A customer change for this booking is already waiting for approval.';
    ELSE IF OBJECT_ID(N'dbo.WN_BookingEnds', N'U') IS NOT NULL
         AND EXISTS (SELECT 1 FROM dbo.WN_BookingEnds WITH (NOLOCK) WHERE BookingId = @BookingId AND State = 'Scheduled')
        SET @Error = N'This booking has a scheduled end. Cancel the scheduled end first.';
    ELSE IF OBJECT_ID(N'dbo.WN_SpaceTransferRequests', N'U') IS NOT NULL
         AND EXISTS (SELECT 1 FROM dbo.WN_SpaceTransferRequests WITH (NOLOCK) WHERE BookingId = @BookingId AND Status = 'Pending')
        SET @Error = N'This booking has a space transfer waiting for approval. Decide it first.';

    -- NewCustomer: the handover date is the day after the last invoiced period (as dbo.WN_GetBookingLastInvoicePeriodEnd).
    IF @Error IS NULL AND @Mode = 'NewCustomer'
    BEGIN
        SELECT TOP 1 @LastEnd = CAST(i.BillingPeriodEnd AS DATE)
        FROM dbo.WN_Invoices i WITH (NOLOCK)
        WHERE i.BookingId = @BookingId
          AND i.BillingPeriodEnd IS NOT NULL
          AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7)
          AND ISNULL(i.IsCustom, 0) = 0
          AND ISNULL(i.StatusId, 0) <> 40
          AND (@StartOn IS NULL OR CAST(i.BillingPeriodEnd AS DATE) >= CAST(@StartOn AS DATE))
          AND (ISNULL(i.StatusId, 0) NOT IN (5, 86, @CancelledId)
               OR EXISTS (SELECT 1 FROM dbo.WN_CustomInvoices ci WITH (NOLOCK) WHERE ci.ReplacedInvoiceId = i.Id))
        ORDER BY i.BillingPeriodEnd DESC, i.Id DESC;

        SET @EffectiveDate = COALESCE(DATEADD(DAY, 1, @LastEnd), CAST(@StartOn AS DATE));

        IF @EffectiveDate IS NULL
            SET @Error = N'This booking has no start date, so there is no billing period to hand over.';
        ELSE IF @EndOn IS NOT NULL AND @EffectiveDate > CAST(@EndOn AS DATE)
            SET @Error = N'This booking is invoiced up to its end date: there is no billing period left to hand over.';
        ELSE IF OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NOT NULL
             AND EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WITH (NOLOCK)
                         WHERE BookingId = @BookingId AND PeriodStart < @EffectiveDate AND PeriodEnd >= @EffectiveDate)
            SET @Error = CONCAT(N'The rent schedule has a period running across ', FORMAT(@EffectiveDate, 'd MMM yyyy', 'en-US'),
                                N'. The handover must start a schedule period.');
        ELSE IF OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NOT NULL
             AND EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WITH (NOLOCK)
                         WHERE BookingId = @BookingId AND PeriodStart >= @EffectiveDate AND InvoiceId IS NOT NULL)
            SET @Error = N'The rent schedule already has an invoice after the handover date. Check the booking''s invoices first.';
        ELSE IF @ExpectedEffectiveDate IS NOT NULL AND @ExpectedEffectiveDate <> @EffectiveDate
            SET @Error = CONCAT(N'The booking was invoiced since this request: the handover date is now ',
                                FORMAT(@EffectiveDate, 'd MMM yyyy', 'en-US'), N'. Decline it and ask again.');
    END

    ---------------------------------------------------------------------------
    -- Invoices that move, and what the old customer still owes on each in CustomerLedger
    ---------------------------------------------------------------------------
    DECLARE @Inv TABLE (
        Seq INT IDENTITY(1, 1) PRIMARY KEY, InvoiceId INT NOT NULL, InvoiceNumber NVARCHAR(100) NULL, PublicId UNIQUEIDENTIFIER NULL,
        PeriodStart DATE NULL, PeriodEnd DATE NULL, GrandTotal DECIMAL(18, 2) NOT NULL, PaidTotal DECIMAL(18, 2) NOT NULL,
        Balance DECIMAL(18, 2) NOT NULL, Cancelled BIT NOT NULL,
        LedgerAmount DECIMAL(18, 2) NOT NULL DEFAULT (0), OldVendorId INT NULL, ArAccountId INT NULL,
        ClCompanyId INT NULL, ClBranchId INT NULL);

    IF @Found = 1
    BEGIN
        INSERT INTO @Inv (InvoiceId, InvoiceNumber, PublicId, PeriodStart, PeriodEnd, GrandTotal, PaidTotal, Balance, Cancelled)
        SELECT i.Id, i.InvoiceNumber, i.PublicId, CAST(i.BillingPeriodStart AS DATE), CAST(i.BillingPeriodEnd AS DATE),
               ISNULL(i.GrandTotal, 0), ISNULL(i.PaidTotal, 0),
               CASE WHEN ISNULL(i.GrandTotal, 0) - ISNULL(i.PaidTotal, 0) - ISNULL(i.WHTAmount, 0) > 0
                    THEN ISNULL(i.GrandTotal, 0) - ISNULL(i.PaidTotal, 0) - ISNULL(i.WHTAmount, 0) ELSE 0 END,
               CASE WHEN ISNULL(i.StatusId, 0) IN (5, 40, 86, @CancelledId) THEN 1 ELSE 0 END
        FROM dbo.WN_Invoices i WITH (NOLOCK)
        WHERE i.BookingId = @BookingId
          AND (@Mode = 'Edit'
               OR (ISNULL(i.StatusId, 0) NOT IN (5, 40, 86, @CancelledId)
                   AND ISNULL(i.GrandTotal, 0) - ISNULL(i.PaidTotal, 0) - ISNULL(i.WHTAmount, 0) > 0))
        ORDER BY i.Id;

        -- The invoice's own customer-ledger rows (posted when the invoice was made): customer and A/R account.
        UPDATE t SET
            OldVendorId = cl.CustomerVendorId, ArAccountId = cl.AccountId, ClCompanyId = cl.CompanyId, ClBranchId = cl.BranchId
        FROM @Inv t
        CROSS APPLY (SELECT TOP 1 x.CustomerVendorId, x.AccountId, x.CompanyId, x.BranchId
                     FROM dbo.CustomerLedger x WITH (NOLOCK)
                     WHERE x.RefId = t.InvoiceId AND x.RefNo = LEFT(t.InvoiceNumber, 50) AND ISNULL(x.Debit, 0) > 0
                     ORDER BY x.Id) cl;

        -- Still owed in the customer ledger = the invoice's rows (debit - credit) less its receipts' rows (credit - debit),
        -- for that customer only.
        UPDATE t SET LedgerAmount =
            CASE WHEN t.Cancelled = 0 AND t.OldVendorId IS NOT NULL THEN
                (SELECT ISNULL(SUM(ISNULL(x.Debit, 0) - ISNULL(x.Credit, 0)), 0) FROM dbo.CustomerLedger x WITH (NOLOCK)
                  WHERE x.RefId = t.InvoiceId AND x.RefNo = LEFT(t.InvoiceNumber, 50) AND x.CustomerVendorId = t.OldVendorId)
              - (SELECT ISNULL(SUM(ISNULL(x.Credit, 0) - ISNULL(x.Debit, 0)), 0) FROM dbo.CustomerLedger x WITH (NOLOCK)
                  JOIN dbo.WN_FeeReceipts fr WITH (NOLOCK) ON fr.Id = x.RefId AND LEFT(fr.Code, 50) = x.RefNo
                  WHERE fr.InvoiceIdGUID = t.PublicId AND x.CustomerVendorId = t.OldVendorId)
            ELSE 0 END
        FROM @Inv t;
        UPDATE @Inv SET LedgerAmount = 0 WHERE LedgerAmount < 0;
    END

    DECLARE @InvoicesMoved INT = (SELECT COUNT(*) FROM @Inv);
    DECLARE @BalanceMoved DECIMAL(18, 2) = (SELECT ISNULL(SUM(Balance), 0) FROM @Inv WHERE Cancelled = 0);
    DECLARE @LedgerMoved DECIMAL(18, 2) = (SELECT ISNULL(SUM(LedgerAmount), 0) FROM @Inv);

    -- Deposit held for the booking (posted to Security Received when invoiced).
    DECLARE @DepositMoved DECIMAL(18, 2) = ISNULL((SELECT SUM(Amount) FROM dbo.WN_SecurityDeposits WITH (NOLOCK)
                                                    WHERE BookingId = @BookingId AND ReleasedOn IS NULL AND ForfeitedOn IS NULL), 0);
    SET @SecReceivedAcc = COALESCE((SELECT TOP 1 NULLIF(SecurityReceivedId, 0) FROM dbo.WN_SecurityDeposits WITH (NOLOCK)
                                     WHERE BookingId = @BookingId AND NULLIF(SecurityReceivedId, 0) IS NOT NULL ORDER BY Id), @SecReceivedAcc);

    DECLARE @EmployeeCount INT = (SELECT COUNT(*) FROM dbo.WN_BookingEmployeeRequests WITH (NOLOCK)
                                  WHERE BookingId = @BookingId AND RemovedAt IS NULL);
    DECLARE @AgreementCount INT = (SELECT COUNT(*) FROM dbo.WN_Agreements WITH (NOLOCK) WHERE BookingId = @BookingId);
    DECLARE @NewVendorId INT = (SELECT TOP 1 Id FROM dbo.CustomersVendors WITH (NOLOCK) WHERE Code = @NewCode ORDER BY Id DESC);

    ---------------------------------------------------------------------------
    -- Preview
    ---------------------------------------------------------------------------
    IF @PreviewOnly = 1
    BEGIN
        SELECT @Error AS Error, @BookingId AS BookingId, @SpaceName AS SpaceName, @LocationId AS LocationId, @Mode AS Mode,
               @EffectiveDate AS EffectiveDate, CAST(@StartOn AS DATE) AS BookingStartOn, CAST(@EndOn AS DATE) AS BookingEndOn,
               @OldCustomerId AS OldCustomerId, @OldCode AS OldCustomerCode, @OldCustomerName AS OldCustomerName, @OldEmail AS OldCustomerEmail,
               @NewCustomerId AS NewCustomerId, @NewCode AS NewCustomerCode, @NewName AS NewCustomerName, @NewEmail AS NewCustomerEmail,
               @InvoicesMoved AS InvoicesMoved, @BalanceMoved AS BalanceMoved, @LedgerMoved AS LedgerMoved,
               @DepositMoved AS DepositMoved, @TransferCredit AS TransferCreditMoved,
               @EmployeeCount AS EmployeeCount, @AgreementCount AS AgreementCount,
               CAST(CASE WHEN @NewVendorId IS NULL THEN 0 ELSE 1 END AS BIT) AS NewCustomerHasLedgerAccount;

        SELECT InvoiceId, InvoiceNumber, PeriodStart, PeriodEnd, GrandTotal, PaidTotal, Balance, LedgerAmount, Cancelled
        FROM @Inv ORDER BY PeriodStart, InvoiceId;
        RETURN;
    END

    IF @Error IS NOT NULL
        THROW 50000, @Error, 1;

    ---------------------------------------------------------------------------
    -- Apply
    ---------------------------------------------------------------------------
    DECLARE @ChangeId INT = @RequestId, @NewBookingId INT = NULL, @VoucherId INT = NULL, @VoucherCode VARCHAR(50) = NULL,
            @NewDetailId INT = NULL, @NewBookingGuid UNIQUEIDENTIFIER = NEWID();
    DECLARE @OldDetailIds TABLE (Id INT PRIMARY KEY);
    INSERT INTO @OldDetailIds (Id) SELECT Id FROM dbo.WN_BookingDetails WITH (NOLOCK) WHERE BookingGuid = @BGuid;

    BEGIN TRY
        BEGIN TRANSACTION;

        -- Lock the booking against a second change / transfer / end at the same time.
        DECLARE @Lock INT = (SELECT Id FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE Id = @BookingId);

        IF @RequestId IS NOT NULL
        BEGIN
            DECLARE @ReqStatus VARCHAR(20), @ReqBooking INT, @ReqCustomer INT, @ReqMode VARCHAR(20);
            SELECT @ReqStatus = Status, @ReqBooking = BookingId, @ReqCustomer = NewCustomerId, @ReqMode = Mode
            FROM dbo.WN_BookingCustomerChanges WITH (UPDLOCK, HOLDLOCK) WHERE Id = @RequestId;
            IF @ReqStatus IS NULL THROW 50000, N'The customer change request was not found.', 1;
            IF @ReqStatus <> 'Pending' THROW 50000, N'This request was already decided.', 1;
            IF @ReqBooking <> @BookingId OR @ReqCustomer <> @NewCustomerId OR @ReqMode <> @Mode
                THROW 50000, N'The request does not match this booking, customer and mode.', 1;
        END
        ELSE
        BEGIN
            INSERT INTO dbo.WN_BookingCustomerChanges (BookingId, Mode, OldCustomerId, NewCustomerId, LocationId, EffectiveDate,
                                                      Reason, Status, RequestedById, RequestedAt)
            VALUES (@BookingId, @Mode, @OldCustomerId, @NewCustomerId, @LocationId, @EffectiveDate,
                    @Reason, 'Pending', @ActorId, SYSUTCDATETIME());
            SET @ChangeId = SCOPE_IDENTITY();
        END

        -- The new customer's accounting record (ledger), made the way invoices make it.
        IF @NewVendorId IS NULL
        BEGIN
            DECLARE @Sink TABLE (v NVARCHAR(200) NULL);
            INSERT INTO @Sink (v)
            EXEC dbo.WN_CustomersVendors_SyncOnInvoice @CustomerId = @NewCustomerId, @UserId = @NewUserId,
                                                       @BookingId = @BookingId, @CreatedById = @ActorId;
            SET @NewVendorId = (SELECT TOP 1 Id FROM dbo.CustomersVendors WITH (NOLOCK) WHERE Code = @NewCode ORDER BY Id DESC);
        END
        IF @NewVendorId IS NULL AND @LedgerMoved > 0
            THROW 50000, N'The new customer''s accounting record could not be created, so the balance cannot be moved.', 1;

        DECLARE @Stamp NVARCHAR(400) = CONCAT(N'[Customer change #', @ChangeId, N' on ', FORMAT(@NowPkt, 'd MMM yyyy', 'en-US'), N']: ',
                                             ISNULL(@OldCode, N'?'), N' -> ', @NewCode,
                                             CASE WHEN NULLIF(@Reason, N'') IS NULL THEN N'' ELSE CONCAT(N' (', @Reason, N')') END);

        IF @Mode = 'Edit'
        BEGIN
            -- The booking and everything on it now belong to the new customer.
            UPDATE dbo.WN_Bookings SET
                UserId = @NewUserId, CustomerCode = @NewCode, UpdatedOn = SYSUTCDATETIME(), UpdatedById = @ActorId,
                Notes = CASE WHEN NULLIF(Notes, N'') IS NULL THEN @Stamp ELSE CONCAT(Notes, CHAR(13), CHAR(10), @Stamp) END
            WHERE Id = @BookingId;

            UPDATE dbo.WN_BookingDetails SET CustomerCode = @NewCode, CustomerName = @NewPersonName, CustomerEmail = @NewEmail
            WHERE BookingGuid = @BGuid;

            UPDATE dbo.WN_Invoices SET UserId = @NewUserId, CustomerCode = @NewCode, UpdatedOn = SYSDATETIME()
            WHERE BookingId = @BookingId;

            UPDATE fr SET CustomerIdGUID = @NewGuid
            FROM dbo.WN_FeeReceipts fr
            WHERE fr.InvoiceIdGUID IN (SELECT PublicId FROM @Inv WHERE PublicId IS NOT NULL);

            UPDATE dbo.WN_Payments SET UserIdInt = @NewUserId WHERE BookingIdInt = @BookingId;

            UPDATE dbo.WN_SecurityDeposits SET UserId = @NewUserId, CustomerId = @NewCode, UpdatedById = @ActorId
            WHERE BookingId = @BookingId;

            UPDATE dbo.WN_Agreements SET CustomerId = @NewCustomerId, UpdatedOn = SYSDATETIME() WHERE BookingId = @BookingId;
            UPDATE dbo.WN_Quotations SET CustomerId = @NewCustomerId WHERE BookingId = @BookingId;

            UPDATE dbo.WN_BookingEmployeeRequests SET CustomerId = @NewCustomerId WHERE BookingId = @BookingId;
            UPDATE dbo.WN_BookingAttendants SET CustomerId = @NewCustomerId WHERE BookingDetailId IN (SELECT Id FROM @OldDetailIds);
            UPDATE dbo.WN_BookingMeetingRoomEntitlements SET UserId = @NewUserId WHERE BookingId = @BookingId;

            UPDATE dbo.WN_InvoiceDeliveryQueue SET TargetEmail = @NewEmail
            WHERE BookingId = @BookingId AND Status NOT IN (N'Sent', N'Delivered');
        END
        ELSE
        BEGIN
            -- NewCustomer: a new booking for the same space and terms from the handover date.
            DECLARE @TransferredId INT = ISNULL((SELECT TOP 1 Id FROM dbo.WN_BookingStatuses WITH (NOLOCK) WHERE Code = N'Transferred'), 87);

            INSERT INTO dbo.WN_Bookings (
                IdGUID, BookingDate, CustomerCode, TotalAmount, Notes, CreatedOn, UpdatedOn, ValidityDate, UserId, SpaceId, PricingId,
                StartOn, EndOn, BookingStatusId, IsDeleted, CreatedById, UpdatedById, DiscountPercentage, SubtotalAmount, IsFree,
                DiscountType, DiscountAmount, SecurityDepositOverride, FloorId, AdvanceRentMonths, SecurityDepositMonths,
                SecurityDepositRequired, SecurityDepositPaid, BillingPeriodMonths, SecurityDepositCharged,
                BillingPeriodStart, BillingPeriodEnd, NextBillingDate, MonthlyRent, PerSeatBasePrice, Capacity, MonthlyBasePrice,
                MaxDiscountPercent, DiscountValue, OfferingType, ShiftType, AccountReceivableId, ServicesIncomeId, SalesTaxId,
                RentAccountId, SecurityReceivedId, ShiftTypeId, SecurityRecivedId, SendWHTInvoice, WHTaxId,
                TransferredFromBookingId, TransferCreditBalance, OfferId, OfferName, OfferDiscountType, OfferDiscountValue,
                OfferApplyTo, OfferApplyToDeposit, OfferDiscountAmount, ManualDiscountAmount, FinalMonthlyRent, FinalSecurityDeposit,
                BookingKind)
            SELECT
                @NewBookingGuid, @NowPkt, @NewCode, b.TotalAmount,
                CONCAT(@Stamp, N' Handed over from booking #', @BookingId, N'.'),
                SYSUTCDATETIME(), SYSUTCDATETIME(), b.ValidityDate, @NewUserId, b.SpaceId, b.PricingId,
                CAST(@EffectiveDate AS DATETIME2), b.EndOn, 33, 0, @ActorId, @ActorId, b.DiscountPercentage, b.SubtotalAmount, b.IsFree,
                b.DiscountType, b.DiscountAmount, b.SecurityDepositOverride, b.FloorId, 0, b.SecurityDepositMonths,
                b.SecurityDepositRequired, b.SecurityDepositPaid, b.BillingPeriodMonths, b.SecurityDepositCharged,
                @EffectiveDate, NULL, @EffectiveDate, b.MonthlyRent, b.PerSeatBasePrice, b.Capacity, b.MonthlyBasePrice,
                b.MaxDiscountPercent, b.DiscountValue, b.OfferingType, b.ShiftType, b.AccountReceivableId, b.ServicesIncomeId, b.SalesTaxId,
                b.RentAccountId, b.SecurityReceivedId, b.ShiftTypeId, b.SecurityRecivedId, b.SendWHTInvoice, b.WHTaxId,
                @BookingId, b.TransferCreditBalance, b.OfferId, b.OfferName, b.OfferDiscountType, b.OfferDiscountValue,
                b.OfferApplyTo, b.OfferApplyToDeposit, b.OfferDiscountAmount, b.ManualDiscountAmount, b.FinalMonthlyRent, b.FinalSecurityDeposit,
                b.BookingKind
            FROM dbo.WN_Bookings b WHERE b.Id = @BookingId;
            SET @NewBookingId = SCOPE_IDENTITY();

            -- The old booking ends the day before (paid periods stay with the old customer).
            UPDATE dbo.WN_Bookings SET
                EndOn                   = CAST(DATEADD(DAY, -1, @EffectiveDate) AS DATETIME2),
                BookingStatusId         = @TransferredId,
                TransferredToBookingId  = @NewBookingId,
                SecurityDepositRequired = 0,
                SecurityDepositPaid     = 0,
                TransferCreditBalance   = 0,
                NextBillingDate         = NULL,
                UpdatedOn               = SYSUTCDATETIME(),
                UpdatedById             = @ActorId,
                Notes = CONCAT(CASE WHEN NULLIF(Notes, N'') IS NULL THEN N'' ELSE CONCAT(Notes, CHAR(13), CHAR(10)) END,
                               @Stamp, N' Handed over to booking #', @NewBookingId, N'.')
            WHERE Id = @BookingId;

            -- Booking details row of the new booking (the old row's figures, the new customer).
            INSERT INTO dbo.WN_BookingDetails (
                IdGUID, BookingGuid, FeeType, Amount, AccountId, CreatedOn, CreatedBy, IsDeleted, CustomerCode, CustomerName, CustomerEmail,
                SpaceName, SpaceCode, SpaceCategory, StartDateTime, EndDateTime, RentAmount, SecurityDeposit, TotalAmount, RentAccountId,
                DepositAccountId, PaymentMethod, Notes, SupportChargesId, AppliedChargePercentage, AppliedTaxPercentage,
                SupportChargeAmount, TaxAmount, OfferingType, PerSeatSupportRate, AccountReceivableId, ServicesIncomeId, SalesTaxId,
                SecurityReceivedId)
            SELECT TOP 1
                NEWID(), @NewBookingGuid, d.FeeType, d.Amount, d.AccountId, SYSDATETIME(), LEFT(@ActorEmail, 100), 0, @NewCode, @NewPersonName, @NewEmail,
                d.SpaceName, d.SpaceCode, d.SpaceCategory, CAST(@EffectiveDate AS DATETIME), d.EndDateTime, d.RentAmount, d.SecurityDeposit,
                d.TotalAmount, d.RentAccountId, d.DepositAccountId, d.PaymentMethod,
                CONCAT(N'Handed over from booking #', @BookingId), d.SupportChargesId, d.AppliedChargePercentage, d.AppliedTaxPercentage,
                d.SupportChargeAmount, d.TaxAmount, d.OfferingType, d.PerSeatSupportRate, d.AccountReceivableId, d.ServicesIncomeId, d.SalesTaxId,
                d.SecurityReceivedId
            FROM dbo.WN_BookingDetails d WHERE d.BookingGuid = @BGuid AND ISNULL(d.IsDeleted, 0) = 0
            ORDER BY d.Id;
            IF @@ROWCOUNT > 0 SET @NewDetailId = SCOPE_IDENTITY();

            -- Unpaid invoices, and their access suspensions, go to the new customer's booking.
            UPDATE dbo.WN_Invoices SET BookingId = @NewBookingId, UserId = @NewUserId, CustomerCode = @NewCode, UpdatedOn = SYSDATETIME()
            WHERE Id IN (SELECT InvoiceId FROM @Inv);

            UPDATE dbo.WN_InvoiceDeliveryQueue SET BookingId = @NewBookingId, TargetEmail = @NewEmail
            WHERE InvoiceId IN (SELECT InvoiceId FROM @Inv) AND Status NOT IN (N'Sent', N'Delivered');

            IF OBJECT_ID(N'dbo.WN_HIK_BookingAccessSuspensions', N'U') IS NOT NULL
            BEGIN
                UPDATE o SET BookingId = @NewBookingId
                FROM dbo.WN_HIK_BookingAccessOverrides o
                JOIN dbo.WN_HIK_BookingAccessSuspensions s ON s.Id = o.SuspensionId
                WHERE s.BookingId = @BookingId AND s.ResolvedAt IS NULL AND s.InvoiceId IN (SELECT InvoiceId FROM @Inv);

                UPDATE dbo.WN_HIK_BookingAccessSuspensions SET BookingId = @NewBookingId
                WHERE BookingId = @BookingId AND ResolvedAt IS NULL AND InvoiceId IN (SELECT InvoiceId FROM @Inv);
            END

            -- Deposit, rent schedule from the handover date, transfer credit.
            UPDATE dbo.WN_SecurityDeposits SET BookingId = @NewBookingId, UserId = @NewUserId, CustomerId = @NewCode, UpdatedById = @ActorId
            WHERE BookingId = @BookingId;

            IF OBJECT_ID(N'dbo.WN_BookingSchedule', N'U') IS NOT NULL
                UPDATE dbo.WN_BookingSchedule SET BookingId = @NewBookingId
                WHERE BookingId = @BookingId AND PeriodStart >= @EffectiveDate;

            IF @TransferCredit > 0 AND OBJECT_ID(N'dbo.WN_TransferCreditMovements', N'U') IS NOT NULL
            BEGIN
                INSERT INTO dbo.WN_TransferCreditMovements (BookingId, InvoiceId, Amount, Reason)
                VALUES (@BookingId, NULL, -@TransferCredit, CONCAT(N'Customer change: credit moved to booking #', @NewBookingId)),
                       (@NewBookingId, NULL, @TransferCredit, CONCAT(N'Customer change: credit from booking #', @BookingId));
            END

            -- Employees (door access follows them: the API moves the booking's door access after this), meeting-room allowance.
            UPDATE dbo.WN_BookingEmployeeRequests
               SET BookingId = @NewBookingId, BookingDetailId = ISNULL(@NewDetailId, BookingDetailId), CustomerId = @NewCustomerId
            WHERE BookingId = @BookingId AND RemovedAt IS NULL;

            IF @NewDetailId IS NOT NULL
                UPDATE dbo.WN_BookingAttendants SET BookingDetailId = @NewDetailId, CustomerId = @NewCustomerId
                WHERE BookingDetailId IN (SELECT Id FROM @OldDetailIds) AND RemovedOn IS NULL;

            UPDATE dbo.WN_BookingMeetingRoomEntitlements SET BookingId = @NewBookingId, UserId = @NewUserId
            WHERE BookingId = @BookingId AND MonthStartDate >= @EffectiveDate;
        END

        -----------------------------------------------------------------------
        -- Journal voucher: the balance and the deposit move to the new customer.
        -----------------------------------------------------------------------
        DECLARE @JvDeposit DECIMAL(18, 2) = CASE WHEN @SecReceivedAcc IS NOT NULL THEN @DepositMoved ELSE 0 END;
        DECLARE @JvTotal DECIMAL(18, 2) = @LedgerMoved + @JvDeposit;

        IF @JvTotal > 0
        BEGIN
            DECLARE @VCompanyId INT = COALESCE(@CompanyId, (SELECT TOP 1 ClCompanyId FROM @Inv WHERE ClCompanyId IS NOT NULL));
            DECLARE @VBranchId  INT = COALESCE(@BranchId,  (SELECT TOP 1 ClBranchId  FROM @Inv WHERE ClBranchId  IS NOT NULL));
            DECLARE @VDate SMALLDATETIME = CAST(@NowPkt AS SMALLDATETIME);
            DECLARE @VShort VARCHAR(50) = CONVERT(VARCHAR(50), NEWID());
            DECLARE @VRef VARCHAR(50) = LEFT(CONCAT('CC-', @ChangeId), 50);
            DECLARE @Vt TABLE (Id INT, Code VARCHAR(50));

            INSERT INTO @Vt (Id, Code)
            EXEC dbo.Vouchers_Insert
                @TypeId = 1, @TransDate = @VDate, @TotalAmount = @JvTotal, @CompanyId = @VCompanyId, @CreatedById = @ActorId,
                @ShortGUID = @VShort, @RefNo = @VRef, @RefId = @ChangeId, @BranchId = @VBranchId, @FundMangId = NULL,
                @CreatedByBranchId = @VBranchId, @CreatedByCompanyId = @VCompanyId;
            SELECT TOP 1 @VoucherId = Id, @VoucherCode = Code FROM @Vt;
            IF @VoucherId IS NULL OR @VoucherId <= 0
                THROW 50000, N'The journal voucher could not be created.', 1;
            UPDATE dbo.Vouchers SET Status = 1 WHERE Id = @VoucherId;

            DECLARE @Seq INT = 1, @MaxSeq INT = (SELECT ISNULL(MAX(Seq), 0) FROM @Inv);
            DECLARE @LAmt DECIMAL(18, 4), @LAcc INT, @LOldVendor INT, @LNum NVARCHAR(100), @LText VARCHAR(500), @LShort VARCHAR(50),
                    @LCo INT, @LBr INT;
            WHILE @Seq <= @MaxSeq
            BEGIN
                SELECT @LAmt = LedgerAmount, @LAcc = ArAccountId, @LOldVendor = OldVendorId, @LNum = InvoiceNumber,
                       @LCo = COALESCE(ClCompanyId, @VCompanyId), @LBr = COALESCE(ClBranchId, @VBranchId)
                FROM @Inv WHERE Seq = @Seq;
                IF @LAmt > 0
                BEGIN
                    SET @LText = LEFT(CONCAT('Customer change: invoice ', @LNum, ' moved to ', @NewCode, ' - ', @NewName), 500);
                    EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @LAcc, @Description = @LText, @ProjectId = NULL,
                         @Debit = @LAmt, @Credit = 0, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;
                    SET @LText = LEFT(CONCAT('Customer change: invoice ', @LNum, ' moved from ', @OldCode, ' - ', @OldCustomerName), 500);
                    EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @LAcc, @Description = @LText, @ProjectId = NULL,
                         @Debit = 0, @Credit = @LAmt, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;

                    -- Customer ledger: the old customer no longer owes it, the new one does.
                    SET @LShort = CONVERT(VARCHAR(50), NEWID());
                    SET @LText = LEFT(CONCAT('Customer change: invoice ', @LNum, ' moved to ', @NewCode), 500);
                    EXEC dbo.CustomerLedger_Insert @Description = @LText, @Debit = 0, @Credit = @LAmt, @LedgerDate = @VDate,
                         @CustomerVendorId = @LOldVendor, @AccountId = @LAcc, @Status = 1, @CreatedById = @ActorId, @ShortGUID = @LShort,
                         @CompanyId = @LCo, @RefNo = @VoucherCode, @RefId = @VoucherId, @TypeId = 1,
                         @CreatedByBranchId = @LBr, @CreatedByCompanyId = @LCo, @BranchId = @LBr;
                    UPDATE dbo.CustomerLedger SET Status = 1 WHERE ShortGUID = @LShort;

                    SET @LShort = CONVERT(VARCHAR(50), NEWID());
                    SET @LText = LEFT(CONCAT('Customer change: invoice ', @LNum, ' moved from ', @OldCode), 500);
                    EXEC dbo.CustomerLedger_Insert @Description = @LText, @Debit = @LAmt, @Credit = 0, @LedgerDate = @VDate,
                         @CustomerVendorId = @NewVendorId, @AccountId = @LAcc, @Status = 1, @CreatedById = @ActorId, @ShortGUID = @LShort,
                         @CompanyId = @LCo, @RefNo = @VoucherCode, @RefId = @VoucherId, @TypeId = 1,
                         @CreatedByBranchId = @LBr, @CreatedByCompanyId = @LCo, @BranchId = @LBr;
                    UPDATE dbo.CustomerLedger SET Status = 1 WHERE ShortGUID = @LShort;
                END
                SET @Seq = @Seq + 1;
            END

            IF @JvDeposit > 0
            BEGIN
                SET @LText = LEFT(CONCAT('Customer change: security deposit of booking #', @BookingId, ' released from ', @OldCode, ' - ', @OldCustomerName), 500);
                EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @SecReceivedAcc, @Description = @LText, @ProjectId = NULL,
                     @Debit = @JvDeposit, @Credit = 0, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;
                SET @LText = LEFT(CONCAT('Customer change: security deposit of booking #', ISNULL(@NewBookingId, @BookingId), ' held for ', @NewCode, ' - ', @NewName), 500);
                EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @SecReceivedAcc, @Description = @LText, @ProjectId = NULL,
                     @Debit = 0, @Credit = @JvDeposit, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;
            END
        END

        -- The record.
        UPDATE dbo.WN_BookingCustomerChanges SET
            Status         = 'Applied',
            NewBookingId   = @NewBookingId,
            OldCustomerId  = @OldCustomerId,
            LocationId     = @LocationId,
            EffectiveDate  = @EffectiveDate,
            Reason         = COALESCE(Reason, @Reason),
            DecidedById    = CASE WHEN @RequestId IS NOT NULL THEN @ActorId ELSE DecidedById END,
            DecidedAt      = CASE WHEN @RequestId IS NOT NULL THEN SYSUTCDATETIME() ELSE DecidedAt END,
            AppliedAt      = SYSUTCDATETIME(),
            VoucherId      = @VoucherId,
            InvoicesMoved  = @InvoicesMoved,
            BalanceMoved   = @BalanceMoved,
            DepositMoved   = @DepositMoved,
            EmployeesMoved = @EmployeeCount
        WHERE Id = @ChangeId;

        INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ErrorMessage, ErrorSeverity, StackTrace,
                                     ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
        VALUES (N'WN_BookingCustomerChanges', CAST(@ChangeId AS NVARCHAR(64)), N'I',
                (SELECT @BookingId AS BookingId, @OldCustomerId AS CustomerId, @OldCode AS CustomerCode FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                (SELECT @Mode AS Mode, @NewBookingId AS NewBookingId, @NewCustomerId AS CustomerId, @NewCode AS CustomerCode,
                        @EffectiveDate AS EffectiveDate, @InvoicesMoved AS InvoicesMoved, @LedgerMoved AS LedgerMoved,
                        @DepositMoved AS DepositMoved, @VoucherId AS VoucherId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
                NULL, NULL, NULL, @ActorId, @ActorEmail, SYSUTCDATETIME(), N'CustomerChange');

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;

    SELECT @ChangeId AS ChangeId, @BookingId AS BookingId, @NewBookingId AS NewBookingId, @VoucherId AS VoucherId,
           @VoucherCode AS VoucherCode, @EffectiveDate AS EffectiveDate, @InvoicesMoved AS InvoicesMoved,
           @LedgerMoved AS LedgerMoved, @DepositMoved AS DepositMoved, @EmployeeCount AS EmployeesMoved;
END;
