
-- --------------------------------------------------------------------------------------------
-- A request (sales executive / admin). Posts nothing.
-- --------------------------------------------------------------------------------------------
CREATE   PROCEDURE dbo.WN_SDA_Request_Create
    @BookingId          INT,
    @InvoiceId          INT,
    @TopUpDueOn         DATE,
    @Remarks            NVARCHAR(500) = NULL,
    @RequestedById      INT,
    @AllowedLocationIds NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
        DECLARE @AllowedLocs TABLE (LocId INT PRIMARY KEY);
        IF @AllowedLocationIds IS NOT NULL
            INSERT INTO @AllowedLocs SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@AllowedLocationIds, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;

        DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
        DECLARE @UnPaidId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Un Paid' ORDER BY Id), 1);
        DECLARE @PartialId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Partial' ORDER BY Id), 3);
        DECLARE @OverdueId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Challan Expire' ORDER BY Id), 4);

        IF @TopUpDueOn IS NULL RAISERROR('The top-up due date is required.', 16, 1);
        IF @TopUpDueOn < @Today RAISERROR('The top-up due date cannot be in the past.', 16, 1);

        DECLARE @LocationId INT, @InvNo NVARCHAR(50), @Status INT, @Net DECIMAL(18,2), @Appr NVARCHAR(50), @InvBooking INT;
        SELECT @InvBooking = i.BookingId, @InvNo = i.InvoiceNumber, @Status = i.StatusId, @Appr = i.ApprovalStatus,
               @Net = ROUND(ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0), 2)
          FROM dbo.WN_Invoices i WITH (UPDLOCK, HOLDLOCK) WHERE i.Id = @InvoiceId;
        IF @InvNo IS NULL RAISERROR('Invoice not found.', 16, 2);
        IF @InvBooking IS NULL OR @InvBooking <> @BookingId RAISERROR('The invoice does not belong to this booking.', 16, 1);
        SELECT @LocationId = s.LocationId FROM dbo.WN_Bookings b WITH (NOLOCK) LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId WHERE b.Id = @BookingId;
        IF @AllowedLocationIds IS NOT NULL AND (@LocationId IS NULL OR NOT EXISTS (SELECT 1 FROM @AllowedLocs WHERE LocId = @LocationId))
            RAISERROR('You are not authorized for bookings outside your assigned location(s).', 16, 3);
        IF @Status NOT IN (1, 3, 4, @UnPaidId, @PartialId, @OverdueId) RAISERROR('Only an unpaid invoice can be paid from the security deposit.', 16, 1);
        IF ISNULL(@Appr, '') = 'PendingApproval' RAISERROR('This invoice is awaiting approval and cannot be paid yet.', 16, 1);
        IF EXISTS (SELECT 1 FROM dbo.WN_SecurityDepositAdjustments WHERE TopUpInvoiceId = @InvoiceId)
            RAISERROR('A security deposit top-up invoice must be paid in cash, not from the deposit.', 16, 1);
        IF @Net <= 0 RAISERROR('This invoice has nothing left to pay.', 16, 1);
        IF EXISTS (SELECT 1 FROM dbo.WN_SecurityDepositAdjustments WHERE InvoiceId = @InvoiceId AND Status IN ('Pending','Approved'))
            RAISERROR('There is already a security deposit adjustment for this invoice.', 16, 1);

        DECLARE @Free DECIMAL(18,2) = dbo.WN_SDA_Available(@BookingId)
            - ISNULL((SELECT SUM(Amount) FROM dbo.WN_SecurityDepositAdjustments WHERE BookingId = @BookingId AND Status = 'Pending'), 0);
        IF @Free < @Net
        BEGIN
            DECLARE @M NVARCHAR(400) = N'The deposit available is PKR ' + CONVERT(NVARCHAR(40), CAST(@Free AS MONEY), 1)
                + N', less than the invoice net amount of PKR ' + CONVERT(NVARCHAR(40), CAST(@Net AS MONEY), 1) + N'. Collect the rest with a normal cash receipt.';
            RAISERROR(@M, 16, 1);
        END;

        -- Exit: the top-up must fall due on or before the notice end date.
        DECLARE @ExitDate DATE = (SELECT TOP 1 np.ExitDate FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
                                   WHERE np.BookingId = @BookingId AND np.Status IN ('Requested', 'Issued') AND np.ExitDate IS NOT NULL ORDER BY np.Id DESC);
        IF @ExitDate IS NOT NULL AND @TopUpDueOn > @ExitDate
        BEGIN
            DECLARE @M2 NVARCHAR(300) = N'The booking is in its notice period: the top-up due date must be on or before the notice end date ' + CONVERT(NVARCHAR(10), @ExitDate, 23) + N'.';
            RAISERROR(@M2, 16, 1);
        END;

        INSERT INTO dbo.WN_SecurityDepositAdjustments (BookingId, InvoiceId, InvoiceNumber, Amount, TopUpDueOn, LocationId, Remarks, RequestedById)
        VALUES (@BookingId, @InvoiceId, @InvNo, @Net, @TopUpDueOn, @LocationId, NULLIF(LTRIM(RTRIM(@Remarks)), ''), @RequestedById);
        EXEC dbo.WN_SDA_Requests_List @BookingId = @BookingId, @Status = 'Pending', @AllowedLocationIds = NULL;
    END TRY
    BEGIN CATCH
        THROW;
    END CATCH;
END
