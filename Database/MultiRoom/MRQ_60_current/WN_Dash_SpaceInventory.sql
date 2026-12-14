CREATE   PROCEDURE dbo.WN_Dash_SpaceInventory
    @LocationIds  NVARCHAR(MAX) = NULL,   -- comma-separated location ids in scope; NULL = every location
    @LocationId   INT = NULL,             -- the table Location filter (within the scope); NULL = all
    @Search       NVARCHAR(200) = NULL,   -- space code or name contains
    @Customer     NVARCHAR(200) = NULL,   -- customer or company contains
    @SpaceType    NVARCHAR(200) = NULL,   -- space type name (as on the cards)
    @Status       NVARCHAR(20) = NULL,    -- Booked | Quoted | Available; NULL = all
    @PrivateOnly  BIT = 0,
    @ExpiringDays INT = 30,               -- the Expiring Soon window in days (1 to 365)
    @SortBy       NVARCHAR(20) = N'urgency', -- urgency | spaceCode | customer | bookingStart | bookingEnd | remainingTime | status
    @SortDesc     BIT = 0,
    @Page         INT = 1,
    @PageSize     INT = 10,               -- 1 to 200
    @BizNow       DATETIME2(0) = NULL     -- business (Pakistan) wall-clock time from the app clock
AS
BEGIN
    -- DASH_01. Space Operations and Inventory table of the main admin dashboard (GET api/dashboard/inventory): every
    -- space in scope with its state (dbo.WN_Dash_SpaceStates), filtered, sorted and paged here instead of in the browser.
    -- The customer of a Booked space is its booking customer; of a Quoted space its quotation customer; the quotation
    -- columns are filled for Quoted spaces only (as the page showed them). Sort urgency (the page default, ascending
    -- only): booked and expiring soon (fewest days first), booked, quoted, available, then natural code order. Ties keep
    -- the newest space first. [0] Total (all matching rows), [1] the rows of the page.
    SET NOCOUNT ON;
    IF @ExpiringDays IS NULL OR @ExpiringDays < 1 SET @ExpiringDays = 30;
    IF @ExpiringDays > 365 SET @ExpiringDays = 365;
    IF @Page IS NULL OR @Page < 1 SET @Page = 1;
    IF @PageSize IS NULL OR @PageSize < 1 SET @PageSize = 10;
    IF @PageSize > 200 SET @PageSize = 200;
    IF @LocationId <= 0 SET @LocationId = NULL;
    SET @SortBy = ISNULL(NULLIF(LTRIM(RTRIM(@SortBy)), N''), N'urgency');
    SET @SortDesc = ISNULL(@SortDesc, 0);
    SET @PrivateOnly = ISNULL(@PrivateOnly, 0);
    SET @Status = NULLIF(LTRIM(RTRIM(@Status)), N'');
    SET @SpaceType = NULLIF(LTRIM(RTRIM(@SpaceType)), N'');
    -- LIKE patterns: the typed text as it is (wildcards [ % _ taken literally).
    DECLARE @SearchLike NVARCHAR(700) = CASE WHEN NULLIF(LTRIM(RTRIM(@Search)), N'') IS NULL THEN NULL
        ELSE N'%' + REPLACE(REPLACE(REPLACE(LTRIM(RTRIM(@Search)), N'[', N'[[]'), N'%', N'[%]'), N'_', N'[_]') + N'%' END;
    DECLARE @CustomerLike NVARCHAR(700) = CASE WHEN NULLIF(LTRIM(RTRIM(@Customer)), N'') IS NULL THEN NULL
        ELSE N'%' + REPLACE(REPLACE(REPLACE(LTRIM(RTRIM(@Customer)), N'[', N'[[]'), N'%', N'[%]'), N'_', N'[_]') + N'%' END;
    DECLARE @Now DATETIME2(0) = ISNULL(@BizNow, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0)));
    DECLARE @Skip INT = (@Page - 1) * @PageSize;
    SELECT x.SpaceId, x.SpaceCode, x.SpaceName, x.Capacity, x.SpaceTypeId, x.SpaceTypeName, x.LocationId, x.LocationName, x.Status,
           x.BookingId, x.BookingCustomer AS CustomerName, x.BookingCompany AS CompanyName, x.BookingStart, x.BookingEnd,
           x.BookingStatus, x.ShiftType, q.QuotationId, q.QuotationNumber, q.QuotationCustomer AS QuotationCustomerName,
           q.QuotationDate, q.QuotationExpiry AS QuotationExpiryDate, q.QuotationAmount, q.QuotationStatus,
           x.DaysRemaining, x.IsExpiringSoon, x.IsPrivate, x.CodePrefix, x.CodeNumber,
           CASE WHEN x.Status = N'Booked' AND x.IsExpiringSoon = 1 THEN 1 WHEN x.Status = N'Booked' THEN 2
                WHEN x.Status = N'Quoted' THEN 3 ELSE 4 END AS Urgency,
           COALESCE(x.BookingCustomer, q.QuotationCustomer) AS CustomerSort
      INTO #Rows
      FROM dbo.WN_Dash_SpaceStates(@LocationIds, @Now, @ExpiringDays) x
     CROSS APPLY (SELECT CASE WHEN x.Status = N'Quoted' THEN x.QuotationId END AS QuotationId,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationNumber END AS QuotationNumber,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationCustomer END AS QuotationCustomer,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationDate END AS QuotationDate,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationExpiry END AS QuotationExpiry,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationAmount END AS QuotationAmount,
                         CASE WHEN x.Status = N'Quoted' THEN x.QuotationStatus END AS QuotationStatus) q
     WHERE (@LocationId IS NULL OR x.LocationId = @LocationId)
       AND (@SearchLike IS NULL OR x.SpaceCode LIKE @SearchLike OR x.SpaceName LIKE @SearchLike)
       AND (@CustomerLike IS NULL OR ISNULL(COALESCE(x.BookingCustomer, q.QuotationCustomer), N'') LIKE @CustomerLike
            OR ISNULL(x.BookingCompany, N'') LIKE @CustomerLike)
       AND (@SpaceType IS NULL OR x.SpaceTypeName = @SpaceType)
       AND (@Status IS NULL OR x.Status = @Status)
       AND (@PrivateOnly = 0 OR x.IsPrivate = 1);
    SELECT COUNT(*) AS Total FROM #Rows;
    SELECT SpaceId, SpaceCode, SpaceName, Capacity, SpaceTypeId, SpaceTypeName, LocationId, LocationName, Status,
           BookingId, CustomerName, CompanyName, BookingStart, BookingEnd, BookingStatus, ShiftType,
           QuotationId, QuotationNumber, QuotationCustomerName, QuotationDate, QuotationExpiryDate, QuotationAmount, QuotationStatus,
           DaysRemaining, IsExpiringSoon, IsPrivate
      FROM #Rows
     ORDER BY
           CASE WHEN @SortBy = N'urgency' THEN Urgency END,
           CASE WHEN @SortBy = N'urgency' AND Urgency = 1 THEN DaysRemaining END,
           CASE WHEN @SortBy = N'customer' AND @SortDesc = 0 THEN CASE WHEN CustomerSort IS NULL THEN 1 ELSE 0 END END,
           CASE WHEN @SortBy = N'customer' AND @SortDesc = 0 THEN CustomerSort END,
           CASE WHEN @SortBy = N'customer' AND @SortDesc = 1 THEN CASE WHEN CustomerSort IS NULL THEN 1 ELSE 0 END END DESC,
           CASE WHEN @SortBy = N'customer' AND @SortDesc = 1 THEN CustomerSort END DESC,
           CASE WHEN @SortBy = N'bookingStart' AND @SortDesc = 0 THEN ISNULL(BookingStart, '19000101') END,
           CASE WHEN @SortBy = N'bookingStart' AND @SortDesc = 1 THEN ISNULL(BookingStart, '19000101') END DESC,
           CASE WHEN @SortBy = N'bookingEnd' AND @SortDesc = 0 THEN ISNULL(BookingEnd, '19000101') END,
           CASE WHEN @SortBy = N'bookingEnd' AND @SortDesc = 1 THEN ISNULL(BookingEnd, '19000101') END DESC,
           CASE WHEN @SortBy = N'remainingTime' AND @SortDesc = 0 THEN DaysRemaining END,
           CASE WHEN @SortBy = N'remainingTime' AND @SortDesc = 1 THEN DaysRemaining END DESC,
           CASE WHEN @SortBy = N'status' AND @SortDesc = 0 THEN Status END,
           CASE WHEN @SortBy = N'status' AND @SortDesc = 1 THEN Status END DESC,
           CASE WHEN @SortBy IN (N'urgency', N'spaceCode') AND (@SortBy = N'urgency' OR @SortDesc = 0) THEN CodePrefix END,
           CASE WHEN @SortBy IN (N'urgency', N'spaceCode') AND (@SortBy = N'urgency' OR @SortDesc = 0) THEN CodeNumber END,
           CASE WHEN @SortBy IN (N'urgency', N'spaceCode') AND (@SortBy = N'urgency' OR @SortDesc = 0) THEN SpaceCode END,
           CASE WHEN @SortBy = N'spaceCode' AND @SortDesc = 1 THEN CodePrefix END DESC,
           CASE WHEN @SortBy = N'spaceCode' AND @SortDesc = 1 THEN CodeNumber END DESC,
           CASE WHEN @SortBy = N'spaceCode' AND @SortDesc = 1 THEN SpaceCode END DESC,
           SpaceId DESC
    OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY;
END;