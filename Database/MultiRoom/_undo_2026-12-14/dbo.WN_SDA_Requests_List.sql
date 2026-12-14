
CREATE   PROCEDURE dbo.WN_SDA_Requests_List
    @BookingId          INT = NULL,
    @Status             NVARCHAR(20) = NULL,
    @AllowedLocationIds NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @AllowedLocs TABLE (LocId INT PRIMARY KEY);
    IF @AllowedLocationIds IS NOT NULL
        INSERT INTO @AllowedLocs SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(@AllowedLocationIds, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;
    SELECT a.Id, a.PublicId, a.BookingId, a.InvoiceId, a.InvoiceNumber, a.Amount, a.TopUpDueOn, a.Status, a.LocationId, a.Remarks,
           a.RequestedById, ru.Name AS RequestedByName, a.RequestedOn, a.DecidedById, du.Name AS DecidedByName, a.DecidedOn, a.DecisionNote,
           a.TopUpInvoiceId, a.TopUpInvoiceNumber, a.FeeReceiptId, a.VoucherId,
           b.CustomerCode, c.Company AS CustomerCompany
      FROM dbo.WN_SecurityDepositAdjustments a WITH (NOLOCK)
      LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = a.RequestedById
      LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = a.DecidedById
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
      LEFT JOIN dbo.WN_Customers c WITH (NOLOCK) ON c.Code = b.CustomerCode
     WHERE (@BookingId IS NULL OR a.BookingId = @BookingId)
       AND (@Status IS NULL OR a.Status = @Status)
       AND (@AllowedLocationIds IS NULL OR a.LocationId IN (SELECT LocId FROM @AllowedLocs))
     ORDER BY a.Id DESC;
END
