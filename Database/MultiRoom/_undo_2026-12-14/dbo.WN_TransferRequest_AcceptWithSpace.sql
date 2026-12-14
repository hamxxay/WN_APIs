
-- =========================================================================================
-- Stored Procedure: dbo.WN_TransferRequest_AcceptWithSpace
-- Receiving staff picks space & accepts.
-- Evaluates customer matching rules:
--   - 1 CNIC match: reuse customer, finalize immediately
--   - 0 match: auto-create customer, finalize immediately
--   - conflict / phone-only / multiple: hold transfer, set awaiting_match
-- =========================================================================================
CREATE   PROCEDURE dbo.WN_TransferRequest_AcceptWithSpace
    @RequestId          INT,
    @SpaceId            INT,
    @ActorId            INT,
    @ActorEmail         NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @CurrentStatus NVARCHAR(30), @OldBookingId INT, @ToLocationId INT, @ToCompanyId INT;
    DECLARE @RequestedCapacity INT, @EffectiveDate DATE;

    SELECT 
        @CurrentStatus     = Status,
        @OldBookingId      = OldBookingId,
        @ToLocationId      = ToLocationId,
        @ToCompanyId       = ToCompanyId,
        @RequestedCapacity = RequestedCapacity,
        @EffectiveDate     = EffectiveDate
    FROM dbo.WN_TransferRequests WITH (UPDLOCK, HOLDLOCK)
    WHERE Id = @RequestId;

    IF @CurrentStatus IS NULL
    BEGIN
        RAISERROR('Transfer request not found.', 16, 1);
        RETURN;
    END

    IF @CurrentStatus <> N'pending'
    BEGIN
        RAISERROR('Only pending requests can be accepted.', 16, 1);
        RETURN;
    END

    -- Validate Space
    DECLARE @SpaceCapacity INT;
    SELECT @SpaceCapacity = Capacity
    FROM dbo.WN_Spaces WITH (NOLOCK)
    WHERE Id = @SpaceId AND LocationId = @ToLocationId AND ISNULL(IsActive, 1) = 1;

    IF @SpaceCapacity IS NULL
    BEGIN
        RAISERROR('Space does not belong to destination location.', 16, 1);
        RETURN;
    END

    IF @SpaceCapacity < @RequestedCapacity
    BEGIN
        RAISERROR('Selected space capacity is less than requested capacity.', 16, 1);
        RETURN;
    END

    -- Check availability for remaining term
    DECLARE @OldEndOn DATETIME2;
    SELECT @OldEndOn = EndOn FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @OldBookingId;

    IF EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
        WHERE b.SpaceId = @SpaceId
          AND ISNULL(b.IsDeleted, 0) = 0
          AND b.BookingStatusId IN (1, 2, 5, 33)
          AND b.StartOn <= @OldEndOn
          AND b.EndOn >= CAST(@EffectiveDate AS DATETIME2)
    )
    BEGIN
        RAISERROR('The selected space is not available for the remaining term.', 16, 1);
        RETURN;
    END

    -- Re-check unpaid invoices blocker on old booking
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

    -- Save Target Space & Accepted By
    UPDATE dbo.WN_TransferRequests SET
        TargetSpaceId   = @SpaceId,
        AcceptedById    = @ActorId,
        AcceptedByEmail = @ActorEmail,
        AcceptedAt      = SYSUTCDATETIME()
    WHERE Id = @RequestId;

    -- Evaluate Customer Matching Rules
    DECLARE @OldCustName NVARCHAR(200), @OldCustCNIC NVARCHAR(50), @OldCustPhone NVARCHAR(50), @OldCustEmail NVARCHAR(255);
    DECLARE @OldCustAddress NVARCHAR(500), @OldCustCode NVARCHAR(50), @OldUserId INT;

    SELECT 
        @OldCustName    = LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))),
        @OldCustCNIC    = c.CnicOrPassport,
        @OldCustPhone   = c.PhoneNumber,
        @OldCustEmail   = c.Email,
        @OldCustAddress = c.Address,
        @OldCustCode    = b.CustomerCode,
        @OldUserId      = b.UserId
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Code = b.CustomerCode OR c.UserId = b.UserId
    WHERE b.Id = @OldBookingId;

    DECLARE @CleanCNIC NVARCHAR(50)  = REPLACE(REPLACE(ISNULL(@OldCustCNIC, ''), '-', ''), ' ', '');
    DECLARE @CleanPhone NVARCHAR(50) = REPLACE(REPLACE(ISNULL(@OldCustPhone, ''), '-', ''), ' ', '');

    DECLARE @CnicMatchCount INT = 0;
    DECLARE @PhoneMatchCount INT = 0;
    DECLARE @MatchedCVId INT = NULL;

    IF @CleanCNIC <> ''
    BEGIN
        SELECT @CnicMatchCount = COUNT(Id)
        FROM dbo.CustomersVendors WITH (NOLOCK)
        WHERE CompanyId = @ToCompanyId
          AND REPLACE(REPLACE(ISNULL(CNIC, ''), '-', ''), ' ', '') = @CleanCNIC;
    END

    IF @CleanPhone <> ''
    BEGIN
        SELECT @PhoneMatchCount = COUNT(Id)
        FROM dbo.CustomersVendors WITH (NOLOCK)
        WHERE CompanyId = @ToCompanyId
          AND REPLACE(REPLACE(ISNULL(Phone, ''), '-', ''), ' ', '') = @CleanPhone;
    END

    -- Check Conflict / Resolution Cases:
    -- Case 1: Exactly 1 CNIC match -> reuse that customer
    IF @CleanCNIC <> '' AND @CnicMatchCount = 1
    BEGIN
        SELECT TOP 1 @MatchedCVId = Id
        FROM dbo.CustomersVendors WITH (NOLOCK)
        WHERE CompanyId = @ToCompanyId
          AND REPLACE(REPLACE(ISNULL(CNIC, ''), '-', ''), ' ', '') = @CleanCNIC;

        EXEC dbo.WN_TransferRequest_FinalizeInternal
            @RequestId   = @RequestId,
            @MatchedCVId = @MatchedCVId,
            @ActorId     = @ActorId,
            @ActorEmail  = @ActorEmail;
        RETURN;
    END

    -- Case 2: No CNIC match, but CNIC exists and Phone match exists -> conflict!
    IF @CleanCNIC <> '' AND @CnicMatchCount = 0 AND @PhoneMatchCount > 0
    BEGIN
        UPDATE dbo.WN_TransferRequests SET
            Status              = N'awaiting_match',
            MatchResolutionNote = N'Conflict: Customer has CNIC, but destination has a different record matching phone.'
        WHERE Id = @RequestId;

        SELECT @RequestId AS RequestId, N'awaiting_match' AS Status, N'CNIC and Phone conflict detected. Awaiting receiving admin resolution.' AS Message;
        RETURN;
    END

    -- Case 3: Multiple CNIC matches -> conflict!
    IF @CleanCNIC <> '' AND @CnicMatchCount > 1
    BEGIN
        UPDATE dbo.WN_TransferRequests SET
            Status              = N'awaiting_match',
            MatchResolutionNote = N'Multiple customers found with matching CNIC at receiving company.'
        WHERE Id = @RequestId;

        SELECT @RequestId AS RequestId, N'awaiting_match' AS Status, N'Multiple CNIC matches detected. Awaiting receiving admin resolution.' AS Message;
        RETURN;
    END

    -- Case 4: No CNIC exists, but Phone match exists -> "phone-only match is never applied silently"
    IF @CleanCNIC = '' AND @PhoneMatchCount > 0
    BEGIN
        UPDATE dbo.WN_TransferRequests SET
            Status              = N'awaiting_match',
            MatchResolutionNote = N'Phone-only match found. Phone-only match cannot be applied silently; awaiting admin resolution.'
        WHERE Id = @RequestId;

        SELECT @RequestId AS RequestId, N'awaiting_match' AS Status, N'Phone-only match requires admin resolution.' AS Message;
        RETURN;
    END

    -- Case 5: 0 Matches -> Auto-create new customer at ToCompanyId copied from sending record, linked back
    DECLARE @NewCVCode VARCHAR(50);
    DECLARE @MaxSeq INT;
    SELECT @MaxSeq = ISNULL(MAX(TRY_CAST(SUBSTRING(Code, 3, 20) AS INT)), 0) + 1
    FROM dbo.CustomersVendors WITH (UPDLOCK, HOLDLOCK)
    WHERE CompanyId = @ToCompanyId AND Code LIKE 'WN%';

    SET @NewCVCode = 'WN' + RIGHT('00000' + CAST(@MaxSeq AS VARCHAR(10)), 5);

    INSERT INTO dbo.CustomersVendors (
        Name, Code, Type, AddressLine1, CNIC, Phone, Email,
        CompanyId, CreatedById, CreatedTime, ShortGUID, HashGUID
    )
    VALUES (
        ISNULL(@OldCustName, N'Transferred Customer'),
        @NewCVCode,
        1,
        @OldCustAddress,
        @OldCustCNIC,
        @OldCustPhone,
        @OldCustEmail,
        @ToCompanyId,
        @ActorId,
        SYSUTCDATETIME(),
        CONVERT(VARCHAR(50), NEWID()),
        CAST(NEWID() AS VARBINARY(50))
    );
    SET @MatchedCVId = SCOPE_IDENTITY();

    EXEC dbo.WN_TransferRequest_FinalizeInternal
        @RequestId   = @RequestId,
        @MatchedCVId = @MatchedCVId,
        @ActorId     = @ActorId,
        @ActorEmail  = @ActorEmail;
END;
