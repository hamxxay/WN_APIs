
-- --------------------------------------------------------------------------------------------
-- Notice-period settlement: the deposit to settle against, after adjustments. Use DepositHeld as the settlement dialog's
-- DepositHeld (WN_NoticeSettlement_Save takes it as a parameter). Unpaid top-ups are listed so the dialog shows them
-- as unpaid invoices (WN_NoticeSettlement_GetPreCheck already returns them in its unpaid-invoices list).
-- Result sets: [0] figures, [1] unpaid top-up invoices.
-- --------------------------------------------------------------------------------------------
CREATE   PROCEDURE dbo.WN_SDA_NoticeDeposit @NoticeId INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @BookingId INT, @ExitDate DATE;
    SELECT @BookingId = BookingId, @ExitDate = ExitDate FROM dbo.WN_NoticePeriods WITH (NOLOCK) WHERE Id = @NoticeId;
    IF @BookingId IS NULL RAISERROR('Notice record not found.', 16, 2);

    -- the deposit WN_NoticeSettlement_GetPreCheck reports (contract deposit), less what is still owed back by unpaid top-ups
    DECLARE @Contract DECIMAL(18,2) = ISNULL((SELECT TOP 1 sd.Amount FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK) WHERE sd.BookingId = @BookingId AND sd.StatusId = 1 ORDER BY sd.Id DESC),
                                             ISNULL((SELECT SecurityDepositPaid FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId), 0));
    DECLARE @PaidId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Paid' ORDER BY Id), 2);
    DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
    DECLARE @Unpaid DECIMAL(18,2) = ISNULL((SELECT SUM(ROUND(i.GrandTotal - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0), 2))
                                              FROM dbo.WN_SecurityDepositAdjustments a JOIN dbo.WN_Invoices i ON i.Id = a.TopUpInvoiceId
                                             WHERE a.BookingId = @BookingId AND a.Status = 'Approved' AND i.StatusId NOT IN (2, 5, 40, @PaidId, @CancelledId)), 0);
    SELECT @NoticeId AS NoticeId, @BookingId AS BookingId, @ExitDate AS NoticeEndDate, @Contract AS DepositOnRecord,
           @Unpaid AS UnpaidTopUps, CASE WHEN @Contract - @Unpaid < 0 THEN 0 ELSE @Contract - @Unpaid END AS DepositHeld;

    SELECT i.Id AS InvoiceId, i.InvoiceNumber, i.DueOn, i.GrandTotal, i.PaidTotal, ROUND(i.GrandTotal - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0), 2) AS BalanceDue, a.InvoiceNumber AS ForInvoiceNumber
      FROM dbo.WN_SecurityDepositAdjustments a JOIN dbo.WN_Invoices i ON i.Id = a.TopUpInvoiceId
     WHERE a.BookingId = @BookingId AND a.Status = 'Approved' AND i.StatusId NOT IN (2, 5, 40, @PaidId, @CancelledId);
END
