
-- --------------------------------------------------------------------------------------------
-- Decision (admin / super admin). Reject = status only. Approve = the whole posting, in one transaction.
-- --------------------------------------------------------------------------------------------
CREATE   PROCEDURE dbo.WN_SDA_Request_Decide
    @Id                 INT,
    @Approve            BIT,
    @DecidedById        INT,
    @Note               NVARCHAR(500) = NULL,
    @AllowedLocationIds NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @AllowedLocs TABLE (LocId INT PRIMARY KEY);
        IF @AllowedLocationIds IS NOT NULL
            INSERT INTO @AllowedLocs SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@AllowedLocationIds, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;

        DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
        DECLARE @Now DATETIME2(3) = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(3));
        DECLARE @PaidId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Paid' ORDER BY Id), 2);
        DECLARE @UnPaidId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Un Paid' ORDER BY Id), 1);
        DECLARE @PartialId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Partial' ORDER BY Id), 3);
        DECLARE @OverdueId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Challan Expire' ORDER BY Id), 4);

        DECLARE @BookingId INT, @InvoiceId INT, @Amount DECIMAL(18,2), @TopUpDueOn DATE, @ReqStatus NVARCHAR(20), @LocationId INT;
        SELECT @BookingId = BookingId, @InvoiceId = InvoiceId, @Amount = Amount, @TopUpDueOn = TopUpDueOn, @ReqStatus = Status, @LocationId = LocationId
          FROM dbo.WN_SecurityDepositAdjustments WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;
        IF @BookingId IS NULL RAISERROR('Request not found.', 16, 2);
        IF @AllowedLocationIds IS NOT NULL AND (@LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @AllowedLocs WHERE LocId = @LocationId))
            RAISERROR('You are not authorized for bookings outside your assigned location(s).', 16, 3);
        IF @ReqStatus <> 'Pending' RAISERROR('This request has already been decided.', 16, 1);

        DECLARE @DecidedByEmail NVARCHAR(256) = (SELECT Email FROM dbo.WN_Users WITH (NOLOCK) WHERE Id = @DecidedById);

        IF @Approve = 0
        BEGIN
            UPDATE dbo.WN_SecurityDepositAdjustments
               SET Status = 'Rejected', DecidedById = @DecidedById, DecidedOn = @Now, DecisionNote = NULLIF(LTRIM(RTRIM(@Note)), '')
             WHERE Id = @Id;
            INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
            VALUES (N'WN_SecurityDepositAdjustments', CAST(@Id AS NVARCHAR(64)), 'U', N'{"Status":"Pending"}',
                    CONCAT(N'{"Status":"Rejected","Note":"', REPLACE(ISNULL(@Note, N''), N'"', N''''), N'"}'), @DecidedById, @DecidedByEmail, @Now, N'WebAPI');
            COMMIT TRANSACTION;
            SELECT @Id AS Id, N'Rejected' AS Status;
            RETURN;
        END;

        -- ---- re-validate against today's figures ----
        DECLARE @InvGuid UNIQUEIDENTIFIER, @InvNo NVARCHAR(50), @InvStatus INT, @Grand DECIMAL(18,4), @Wht DECIMAL(18,4), @Paid DECIMAL(18,4),
                @InvType INT, @Rent DECIMAL(18,4), @Serv DECIMAL(18,4), @Tax DECIMAL(18,4), @SecAmt DECIMAL(18,2), @UserId INT, @InvCust NVARCHAR(50),
                @InvAR INT, @InvSec INT, @BillEnd DATETIME2, @Appr NVARCHAR(50);
        SELECT @InvGuid = i.PublicId, @InvNo = i.InvoiceNumber, @InvStatus = i.StatusId, @Grand = ISNULL(i.GrandTotal, 0), @Wht = ISNULL(i.WHTAmount, 0),
               @Paid = ISNULL(i.PaidTotal, 0), @InvType = ISNULL(i.InvoiceTypeId, 1), @Rent = ISNULL(i.RoomRentExclTax, 0), @Serv = ISNULL(i.ServiceCharges, 0),
               @Tax = ISNULL(i.TaxOnServiceCharges, 0), @SecAmt = ISNULL(i.SecurityDepositAmount, 0), @UserId = i.UserId,
               @InvCust = NULLIF(LTRIM(RTRIM(i.CustomerCode)), ''), @InvAR = i.AccountReceivableId, @InvSec = i.SecurityReceivedId,
               @BillEnd = i.BillingPeriodEnd, @Appr = i.ApprovalStatus
          FROM dbo.WN_Invoices i WITH (UPDLOCK, HOLDLOCK) WHERE i.Id = @InvoiceId;
        IF @InvGuid IS NULL RAISERROR('Invoice not found.', 16, 2);
        IF @InvStatus NOT IN (1, 3, 4, @UnPaidId, @PartialId, @OverdueId) RAISERROR('The invoice is no longer unpaid.', 16, 1);
        IF ISNULL(@Appr, '') = 'PendingApproval' RAISERROR('This invoice is awaiting approval and cannot be paid yet.', 16, 1);
        IF ROUND(@Grand - @Wht - @Paid, 2) <> @Amount
            RAISERROR('The invoice balance changed since the request was made. Reject this request and raise a new one.', 16, 1);
        DECLARE @Avail DECIMAL(18,2) = dbo.WN_SDA_Available(@BookingId);
        IF @Avail < @Amount
        BEGIN
            DECLARE @M NVARCHAR(300) = N'The deposit available is now PKR ' + CONVERT(NVARCHAR(40), CAST(@Avail AS MONEY), 1) + N', less than PKR ' + CONVERT(NVARCHAR(40), CAST(@Amount AS MONEY), 1) + N'.';
            RAISERROR(@M, 16, 1);
        END;
        IF @TopUpDueOn < @Today SET @TopUpDueOn = @Today;   -- approved late: the top-up cannot start overdue

        DECLARE @ExitDate DATE = (SELECT TOP 1 np.ExitDate FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
                                   WHERE np.BookingId = @BookingId AND np.Status IN ('Requested', 'Issued') AND np.ExitDate IS NOT NULL ORDER BY np.Id DESC);
        IF @ExitDate IS NOT NULL AND @TopUpDueOn > @ExitDate
            RAISERROR('The top-up due date is after the notice end date. Reject this request and raise a new one.', 16, 1);

        -- ---- booking / customer / location ----
        DECLARE @SpaceId INT, @SpaceTypeId INT, @BkCust NVARCHAR(50), @BkUser INT, @WhtTaxId INT, @CompanyId INT, @BranchId INT;
        SELECT @SpaceId = b.SpaceId, @BkCust = NULLIF(LTRIM(RTRIM(b.CustomerCode)), ''), @BkUser = b.UserId, @WhtTaxId = TRY_CAST(b.WHTaxId AS INT)
          FROM dbo.WN_Bookings b WITH (NOLOCK) WHERE b.Id = @BookingId;
        SELECT @SpaceTypeId = s.SpaceTypeId, @LocationId = COALESCE(s.LocationId, @LocationId) FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Id = @SpaceId;
        SELECT @CompanyId = l.CompanyId, @BranchId = l.BranchId FROM dbo.WN_Locations l WITH (NOLOCK) WHERE l.Id = @LocationId;
        IF @LocationId IS NULL OR @CompanyId IS NULL OR @BranchId IS NULL RAISERROR('Unable to resolve the location, company or branch of the booking.', 16, 1);
        DECLARE @CustomerCode NVARCHAR(50) = COALESCE(@BkCust, @InvCust);

        -- ---- GL accounts: space type -> space -> invoice -> WN_ChargeTypeAccountMapping of the booking's location ----
        DECLARE @ARAcc INT, @SecAcc INT, @WhtAcc INT;
        SELECT @ARAcc = COALESCE(NULLIF(st.AccountReceivableId, 0), NULLIF(s.AccountReceivableId, 0), NULLIF(@InvAR, 0)),
               @SecAcc = COALESCE(NULLIF(st.SecurityReceivedId, 0), NULLIF(s.SecurityReceivedId, 0), NULLIF(s.SecurityRecivedId, 0), NULLIF(@InvSec, 0))
          FROM dbo.WN_Spaces s WITH (NOLOCK) LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId WHERE s.Id = @SpaceId;
        IF @ARAcc IS NULL
            SELECT TOP 1 @ARAcc = NULLIF(m.AccountReceivableId, 0) FROM dbo.WN_ChargeTypeAccountMapping m WITH (NOLOCK)
             WHERE m.LocationId = @LocationId AND m.ChargeTypeId = 1 AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today) ORDER BY m.EffectiveFrom DESC;
        IF @SecAcc IS NULL
            SELECT TOP 1 @SecAcc = NULLIF(m.SecurityReceivedId, 0) FROM dbo.WN_ChargeTypeAccountMapping m WITH (NOLOCK)
             WHERE m.LocationId = @LocationId AND m.ChargeTypeId = 2 AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today) ORDER BY m.EffectiveFrom DESC;
        IF @ARAcc IS NULL RAISERROR('Cannot resolve the Accounts Receivable GL account for this booking''s location.', 16, 1);
        IF @SecAcc IS NULL RAISERROR('Cannot resolve the Security Received GL account for this booking''s location.', 16, 1);

        DECLARE @IsWht BIT = CASE WHEN @InvType = 6 OR @Wht > 0 THEN 1 ELSE 0 END;
        IF @IsWht = 1 AND @Wht > 0
        BEGIN
            IF @WhtTaxId > 0 SELECT TOP 1 @WhtAcc = NULLIF(WHAccountId, 0) FROM dbo.WN_WHTaxRate WITH (NOLOCK) WHERE Id = @WhtTaxId;
            IF @WhtAcc IS NULL SELECT TOP 1 @WhtAcc = NULLIF(WHAccountId, 0) FROM dbo.WN_WHTaxRate WITH (NOLOCK) WHERE WHAccountId > 0 ORDER BY Id;
            IF @WhtAcc IS NULL RAISERROR('No WHT GL account is mapped for this WHT invoice.', 16, 1);
        END;

        DECLARE @CustVendorId INT;
        IF @CustomerCode IS NOT NULL SELECT TOP 1 @CustVendorId = Id FROM dbo.CustomersVendors WITH (NOLOCK) WHERE Code = @CustomerCode ORDER BY Id DESC;
        IF @CustVendorId IS NULL AND COALESCE(@UserId, @BkUser) IS NOT NULL
            SELECT TOP 1 @CustVendorId = cv.Id FROM dbo.CustomersVendors cv WITH (NOLOCK) JOIN dbo.WN_Users u WITH (NOLOCK) ON cv.Email = u.Email
             WHERE u.Id = COALESCE(@UserId, @BkUser) AND cv.Email IS NOT NULL AND cv.Email <> '' ORDER BY cv.Id DESC;
        IF @CustVendorId IS NULL RAISERROR('The customer has no customer ledger account (CustomersVendors) to post to.', 16, 1);

        -- (a) negative movement, linked to the invoice
        INSERT INTO dbo.WN_SecurityDepositMovements (BookingId, AdjustmentId, InvoiceId, MovementType, Amount, Notes, CreatedById)
        VALUES (@BookingId, @Id, @InvoiceId, 'Adjustment', -@Amount, CONCAT('Invoice ', @InvNo, ' paid from the security deposit'), @DecidedById);

        -- (b) the invoice is Paid: a fee receipt of kind 'Security deposit adjustment'
        DECLARE @Prefix VARCHAR(40) = 'FR-' + CAST(@CompanyId AS VARCHAR(10)) + '-' + CAST(@BranchId AS VARCHAR(10)) + '-' + CAST(YEAR(@Today) AS VARCHAR(4)) + '-';
        DECLARE @NextSeq INT, @Code VARCHAR(50), @ReceiptId INT, @MonthNo INT;
        SELECT @NextSeq = ISNULL(MAX(TRY_CAST(SUBSTRING(fr.Code, LEN(@Prefix) + 1, 20) AS INT)), 0) + 1 FROM dbo.WN_FeeReceipts fr WITH (UPDLOCK, HOLDLOCK) WHERE fr.Code LIKE @Prefix + '%';
        SET @Code = @Prefix + RIGHT('00000' + CAST(@NextSeq AS VARCHAR(10)), CASE WHEN @NextSeq > 99999 THEN LEN(CAST(@NextSeq AS VARCHAR(10))) ELSE 5 END);
        SELECT @MonthNo = ISNULL(MAX(MonthNo), 0) + 1 FROM dbo.WN_FeeReceipts WITH (NOLOCK) WHERE InvoiceIdGUID = @InvGuid AND Status = 1;
        DECLARE @CustGuid UNIQUEIDENTIFIER;
        SELECT TOP 1 @CustGuid = c.IdGUID FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.Code = @CustomerCode ORDER BY c.Id;
        IF @CustGuid IS NULL SELECT TOP 1 @CustGuid = c.IdGUID FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.UserId = COALESCE(@UserId, @BkUser) ORDER BY c.Id;

        INSERT INTO dbo.WN_FeeReceipts (IdGUID, Code, CustomerIdGUID, InvoiceIdGUID, InvoiceTypeId, TotalAmount, RoomRentExclTax, ServiceCharges, TaxOnServiceCharges,
               WHTAmount, SecurityDepositAmount, MonthNo, MonthCount, CashInHandAccountId, PaymentType, BranchId, CompanyId, FeeStatus, Status, ReceiptDate, CreatedOn,
               CreatedById, Remarks, InvoiceTotal, PreviousPaid, BalanceAfter)
        VALUES (NEWID(), @Code, @CustGuid, @InvGuid, @InvType, @Amount, @Rent, @Serv, @Tax, @Wht, @SecAmt, @MonthNo, @MonthNo, @SecAcc,
                'Security deposit adjustment', @BranchId, @CompanyId, 1, 1, @Today, SYSDATETIME(), @DecidedById,
                CONCAT('Paid from the security deposit (adjustment #', @Id, ')'), @Amount + @Paid, @Paid, 0);
        SET @ReceiptId = CAST(SCOPE_IDENTITY() AS INT);

        UPDATE dbo.WN_Invoices SET PaidTotal = @Paid + @Amount, StatusId = @PaidId WHERE Id = @InvoiceId;
        UPDATE dbo.WN_AccessCards SET Status = 1, EndDate = ISNULL(@BillEnd, EndDate), UpdatedOn = SYSDATETIME() WHERE BookingId = @BookingId;

        -- (c) GL: Dr SecurityReceived (+ Dr WHT for WHT invoices), Cr AccountReceivable, Cr CustomerLedger
        DECLARE @Gross DECIMAL(18,4) = @Amount + CASE WHEN @IsWht = 1 THEN @Wht ELSE 0 END;
        DECLARE @DebitSum DECIMAL(18,4) = @Amount + CASE WHEN @IsWht = 1 THEN @Wht ELSE 0 END;
        IF ABS(@DebitSum - @Gross) > 0.005 RAISERROR('The adjustment voucher does not balance.', 16, 1);

        DECLARE @GLName NVARCHAR(255);
        SELECT TOP 1 @GLName = CASE WHEN c.Company IS NOT NULL AND LTRIM(RTRIM(c.Company)) <> '' THEN LTRIM(RTRIM(c.Company))
                                    ELSE NULLIF(LTRIM(RTRIM(CONCAT_WS(' ', NULLIF(LTRIM(RTRIM(c.FirstName)), ''), NULLIF(LTRIM(RTRIM(c.LastName)), '')))), '') END
          FROM dbo.WN_Customers c WITH (NOLOCK) WHERE c.Code = @CustomerCode;
        DECLARE @TAR NVARCHAR(150), @TSec NVARCHAR(150), @TWht NVARCHAR(150);
        SELECT @TAR = MAX(CASE WHEN Id = @ARAcc THEN NULLIF(LTRIM(RTRIM(Description)), '') END),
               @TSec = MAX(CASE WHEN Id = @SecAcc THEN NULLIF(LTRIM(RTRIM(Description)), '') END),
               @TWht = MAX(CASE WHEN Id = @WhtAcc THEN NULLIF(LTRIM(RTRIM(Description)), '') END)
          FROM dbo.AccountsCOA WITH (NOLOCK) WHERE Id IN (@ARAcc, @SecAcc, @WhtAcc);
        DECLARE @DescAR VARCHAR(500) = LEFT(CONCAT_WS(' - ', @TAR, 'Accounts Receivable', @InvNo, @Code, @CustomerCode, @GLName), 500);
        DECLARE @DescSec VARCHAR(500) = LEFT(CONCAT_WS(' - ', @TSec, 'Security Received (adjusted against invoice)', @InvNo, @Code, @CustomerCode, @GLName), 500);
        DECLARE @DescWht VARCHAR(500) = LEFT(CONCAT_WS(' - ', @TWht, 'Withholding Tax Deducted', @InvNo, @Code, @CustomerCode, @GLName), 500);
        DECLARE @DescCL VARCHAR(500) = LEFT(CONCAT_WS(' - ', @TAR, 'Accounts Receivable', @Code), 500);

        DECLARE @VT TABLE (Id INT, Code VARCHAR(50));
        DECLARE @VoucherId INT, @ShortGuid VARCHAR(50) = CONVERT(VARCHAR(50), NEWID());
        DECLARE @TransDate DATETIME = @Now;
        INSERT INTO @VT (Id, Code)
        EXEC dbo.Vouchers_Insert @TypeId = 27, @TransDate = @TransDate, @TotalAmount = @Gross, @CompanyId = @CompanyId, @CreatedById = @DecidedById,
             @ShortGUID = @ShortGuid, @RefNo = @Code, @RefId = @ReceiptId, @BranchId = @BranchId, @FundMangId = NULL,
             @CreatedByBranchId = @BranchId, @CreatedByCompanyId = @CompanyId;
        SELECT TOP 1 @VoucherId = Id FROM @VT;
        IF @VoucherId IS NULL OR @VoucherId <= 0 RAISERROR('Failed to create the voucher.', 16, 1);
        UPDATE dbo.Vouchers SET Status = 1 WHERE Id = @VoucherId;
        UPDATE dbo.WN_FeeReceipts SET VoucherId = @VoucherId WHERE Id = @ReceiptId;

        EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @SecAcc, @Description = @DescSec, @ProjectId = NULL, @Debit = @Amount, @Credit = 0.0000, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;
        IF @IsWht = 1 AND @Wht > 0
            EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @WhtAcc, @Description = @DescWht, @ProjectId = NULL, @Debit = @Wht, @Credit = 0.0000, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;
        EXEC dbo.Ledgers_Insert @VoucherId = @VoucherId, @AccountId = @ARAcc, @Description = @DescAR, @ProjectId = NULL, @Debit = 0.0000, @Credit = @Gross, @VehicleId = NULL, @ConstructionProjectActiveId = NULL;

        DECLARE @CLGuid VARCHAR(50) = CONVERT(VARCHAR(50), NEWID());
        EXEC dbo.CustomerLedger_Insert @Description = @DescCL, @Debit = 0.0000, @Credit = @Gross, @LedgerDate = @TransDate, @CustomerVendorId = @CustVendorId,
             @AccountId = @SecAcc, @Status = 1, @CreatedById = @DecidedById, @ShortGUID = @CLGuid, @CompanyId = @CompanyId, @RefNo = @Code, @RefId = @ReceiptId,
             @TypeId = 27, @CreatedByBranchId = @BranchId, @CreatedByCompanyId = @CompanyId, @BranchId = @BranchId;
        UPDATE dbo.CustomerLedger SET Status = 1 WHERE ShortGUID = @CLGuid;

        -- (d) top-up invoice: security deposit line only, no tax. WN_Invoices_Insert re-points / may raise the booking's
        --     WN_SecurityDeposits row, so that row is put back exactly as it was.
        DECLARE @Snap TABLE (Id INT PRIMARY KEY, Amount DECIMAL(18,4), RefId INT, RefNo VARCHAR(50), CustomerId VARCHAR(50));
        INSERT INTO @Snap SELECT Id, Amount, RefId, RefNo, CustomerId FROM dbo.WN_SecurityDeposits WHERE BookingId = @BookingId;

        DECLARE @TopId INT, @TopNo NVARCHAR(50), @TopPub UNIQUEIDENTIFIER, @TopVoucher INT;
        DECLARE @TopNotes NVARCHAR(MAX) = CONCAT(N'Security deposit top-up for invoice ', @InvNo, N' (adjustment #', @Id, N'). Restores the deposit used to pay that invoice.');
        DECLARE @Issued DATETIME = @Now;
        EXEC dbo.WN_Invoices_Insert
            @UserId = @UserId, @BookingId = @BookingId, @IssuedOn = @Issued, @DueOn = @TopUpDueOn,
            @SubTotal = 0, @DiscountTotal = 0, @TaxTotal = 0, @GrandTotal = @Amount, @Notes = @TopNotes, @InvoiceTypeId = 1,
            @SecurityDepositAmount = @Amount, @CreatedById = @DecidedById, @SyncCustomerVendor = 0,
            @RoomRentExclTax = 0, @ServiceCharges = 0, @TaxOnServiceCharges = 0, @LocationId = @LocationId,
            @InvoiceId = @TopId OUTPUT, @GeneratedInvoiceNumber = @TopNo OUTPUT, @GeneratedPublicId = @TopPub OUTPUT, @VoucherId = @TopVoucher OUTPUT;
        IF @TopId IS NULL OR @TopId <= 0 RAISERROR('The top-up invoice could not be created.', 16, 1);

        UPDATE d SET d.Amount = s.Amount, d.RefId = s.RefId, d.RefNo = s.RefNo, d.CustomerId = s.CustomerId
          FROM dbo.WN_SecurityDeposits d JOIN @Snap s ON s.Id = d.Id
         WHERE ISNULL(d.Amount, -1) <> ISNULL(s.Amount, -1) OR ISNULL(d.RefId, -1) <> ISNULL(s.RefId, -1) OR ISNULL(d.RefNo, '') <> ISNULL(s.RefNo, '') OR ISNULL(d.CustomerId, '') <> ISNULL(s.CustomerId, '');
        DELETE FROM dbo.WN_SecurityDeposits WHERE BookingId = @BookingId AND Id NOT IN (SELECT Id FROM @Snap);

        UPDATE dbo.WN_SecurityDepositAdjustments
           SET Status = 'Approved', DecidedById = @DecidedById, DecidedOn = @Now, DecisionNote = NULLIF(LTRIM(RTRIM(@Note)), ''),
               TopUpInvoiceId = @TopId, TopUpInvoiceNumber = @TopNo, FeeReceiptId = @ReceiptId, VoucherId = @VoucherId, TopUpDueOn = @TopUpDueOn
         WHERE Id = @Id;

        -- (e) audit
        INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
        VALUES (N'WN_SecurityDepositAdjustments', CAST(@Id AS NVARCHAR(64)), 'U', N'{"Status":"Pending"}',
                CONCAT(N'{"Status":"Approved","BookingId":', @BookingId, N',"Invoice":"', @InvNo, N'","Amount":', @Amount, N',"FeeReceipt":"', @Code,
                       N'","VoucherId":', @VoucherId, N',"TopUpInvoice":"', @TopNo, N'","TopUpDueOn":"', CONVERT(NVARCHAR(10), @TopUpDueOn, 23), N'"}'),
                @DecidedById, @DecidedByEmail, @Now, N'WebAPI'),
               (N'WN_Invoices', CAST(@TopId AS NVARCHAR(64)), 'I', NULL,
                CONCAT(N'{"InvoiceNumber":"', @TopNo, N'","Kind":"Security deposit top-up","SecurityDepositAmount":', @Amount, N',"DueOn":"', CONVERT(NVARCHAR(10), @TopUpDueOn, 23),
                       N'","Reason":"Deposit used to pay invoice ', @InvNo, N' (adjustment #', @Id, N')"}'),
                @DecidedById, @DecidedByEmail, @Now, N'WebAPI');

        COMMIT TRANSACTION;
        SELECT @Id AS Id, N'Approved' AS Status, @TopId AS TopUpInvoiceId, @TopNo AS TopUpInvoiceNumber, @ReceiptId AS FeeReceiptId, @Code AS FeeReceiptCode, @VoucherId AS VoucherId;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END
