CREATE   PROCEDURE [dbo].[WN_InsertInvoiceLine]
    @InvoiceId INT,
    @ChargeTypeId TINYINT,
    @Description NVARCHAR(500),
    @Quantity DECIMAL(18,2) = 1,
    @UnitPrice DECIMAL(18,2),
    @DiscountAmount DECIMAL(18,2) = 0,
    @TaxRate DECIMAL(5,2) = 0,
    @SortOrder SMALLINT = 1
AS
BEGIN
    SET NOCOUNT ON;

    -- WHT invoices (InvoiceTypeId 6): gross up room rent lines (ChargeTypeId 1) like the invoice header; deposit,
    -- tax and support lines stay as given. Normal invoices unchanged.
    DECLARE @InvWhtRate DECIMAL(9,4) = NULL;
    SELECT @InvWhtRate = WHTRate FROM dbo.WN_Invoices WITH (NOLOCK) WHERE Id = @InvoiceId AND InvoiceTypeId = 6;
    IF @InvWhtRate > 0 AND @InvWhtRate < 100 AND @ChargeTypeId = 1
    BEGIN
        SET @UnitPrice      = ROUND(@UnitPrice / (1.0 - (@InvWhtRate / 100.0)), 2);
        SET @DiscountAmount = ROUND(ISNULL(@DiscountAmount, 0) / (1.0 - (@InvWhtRate / 100.0)), 2);
    END

    INSERT INTO dbo.WN_InvoiceLines (
        InvoiceId, ChargeTypeId, Description, Quantity,
        UnitPrice, DiscountAmount, TaxRate, SortOrder
    )
    VALUES (
        @InvoiceId, @ChargeTypeId, @Description, @Quantity,
        @UnitPrice, @DiscountAmount, @TaxRate, @SortOrder
    );
END;