
-- =========================================================================================
-- 3. CREATE OR ALTER PROCEDURE: dbo.WN_GetBookingLastInvoicePeriodEnd
-- =========================================================================================
CREATE   PROCEDURE [dbo].[WN_GetBookingLastInvoicePeriodEnd]
    @BookingId INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @CancelledStatusId TINYINT = ISNULL(
        (SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id),
        5
    );

    -- CI_01: custom invoices (InvoiceTypeId 7 / IsCustom = 1) and surcharge invoices (InvoiceTypeId 5)
    -- never decide the next billing period. Soft-deleted (40) and cancelled (5, 86) invoices are excluded
    -- unless a cancelled invoice was replaced by a custom invoice.
    SELECT TOP 1 i.BillingPeriodEnd
    FROM dbo.WN_Invoices i WITH (NOLOCK)
    WHERE i.BookingId = @BookingId
      AND i.BillingPeriodEnd IS NOT NULL
      AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7)
      AND ISNULL(i.IsCustom, 0) = 0
      AND ISNULL(i.StatusId, 0) <> 40
      AND (
          ISNULL(i.StatusId, 0) NOT IN (5, 86, @CancelledStatusId)
          OR EXISTS (SELECT 1 FROM dbo.WN_CustomInvoices ci WITH (NOLOCK) WHERE ci.ReplacedInvoiceId = i.Id)
      )
    ORDER BY i.BillingPeriodEnd DESC, i.Id DESC;
END;
