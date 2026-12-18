CREATE PROCEDURE [dbo].[WN_Bookings_GetList]
    @Page        INT           = 1,
    @Limit       INT           = 20,
    @Search      NVARCHAR(255) = NULL,
    @LocationId  INT           = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @Page < 1 SET @Page = 1;
    IF @Limit < 1 SET @Limit = 20;
    DECLARE @Offset INT = (@Page - 1) * @Limit;

    SELECT
        v.*,
        fi.GrandTotal AS InitialPayable,
        COUNT(*) OVER () AS TotalCount
    FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK)
    OUTER APPLY (
        SELECT TOP 1 ISNULL(i.GrandTotal, 0) AS GrandTotal
        FROM dbo.WN_Invoices i WITH (NOLOCK)
        WHERE i.BookingId = v.BookingId AND ISNULL(i.StatusId, 0) NOT IN (5, 40)
        ORDER BY i.Id ASC
    ) fi
    WHERE (@LocationId IS NULL OR v.LocationId = @LocationId)
      AND (@Search IS NULL OR @Search = ''
           OR v.UserName      LIKE '%' + @Search + '%'
           OR v.CustomerName  LIKE '%' + @Search + '%'
           OR v.UserEmail     LIKE '%' + @Search + '%'
           OR v.CustomerEmail LIKE '%' + @Search + '%'
           OR v.SpaceCode     LIKE '%' + @Search + '%'
           OR v.SpaceName     LIKE '%' + @Search + '%'
           OR v.ChallanNumber LIKE '%' + @Search + '%')
    ORDER BY v.BookedOn DESC
    OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
END;
