CREATE   PROCEDURE [dbo].[WN_Customers_GetKycList]
    @Page         INT           = 1,
    @Limit        INT           = 20,
    @Search       NVARCHAR(255) = NULL,
    @LocationId   INT           = NULL,
    @StatusFilter NVARCHAR(50)  = NULL,
    @IncludeAll   BIT           = 0     -- KYC_01: 1 = every customer (as before KYC_01)
AS
BEGIN
    SET NOCOUNT ON;

    IF @Page < 1 SET @Page = 1;
    IF @Limit < 1 SET @Limit = 20;
    DECLARE @Offset INT = (@Page - 1) * @Limit;

    -- CTE of distinct customers filtered by location scope
    WITH LocationCustomers AS (
        SELECT DISTINCT c.Id
        FROM dbo.WN_Customers c WITH (NOLOCK)
        LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = c.UserId
        LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON (b.CustomerCode = c.Code OR (c.UserId IS NOT NULL AND b.UserId = c.UserId))
              AND ISNULL(b.BookingKind, N'') <> N'DayPass'   -- DP_01_DAYPASS: a day pass is not a monthly booking
        LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId
        WHERE (
            @LocationId IS NULL
            OR sb.LocationId = @LocationId
            OR u.LocationId = @LocationId
        )
        -- KYC_01: only customers with an active booking (not deleted, not rejected / cancelled, contract not ended)
        -- or a signed agreement.
        AND (
            @IncludeAll = 1
            OR EXISTS (SELECT 1 FROM dbo.WN_Bookings ab WITH (NOLOCK)
                        WHERE (ab.CustomerCode = c.Code OR (c.UserId IS NOT NULL AND ab.UserId = c.UserId))
                          AND ISNULL(ab.IsDeleted, 0) = 0
                          AND ab.BookingStatusId NOT IN (3, 86)
                          AND ISNULL(ab.BookingKind, N'') <> N'DayPass'   -- DP_01_DAYPASS: a day pass is not a monthly booking
                          AND (ab.EndOn IS NULL OR CAST(ab.EndOn AS DATE) >= CAST(DATEADD(HOUR, 5, SYSUTCDATETIME()) AS DATE)))
            OR EXISTS (SELECT 1 FROM dbo.WN_Agreements ag WITH (NOLOCK)
                        WHERE ag.CustomerId = c.Id AND (ag.Status = N'Signed' OR ag.SignedDate IS NOT NULL))
        )
    ),
    CustomerSummaries AS (
        SELECT
            c.Id,
            c.IdGUID,
            c.Code,
            c.FirstName,
            c.LastName,
            LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))) AS FullName,
            c.Company,
            c.Email,
            c.PhoneNumber,
            c.CnicOrPassport,
            c.IsActive,
            c.CreatedAt,
            -- Document stats
            ISNULL(docStats.TotalDocs, 0) AS TotalActiveDocs,
            ISNULL(docStats.VerifiedDocs, 0) AS VerifiedDocsCount,
            ISNULL(docStats.PendingDocs, 0) AS PendingDocsCount,
            ISNULL(docStats.RejectedDocs, 0) AS RejectedDocsCount,
            ISNULL(docStats.FolderName, '') AS FolderName,
            -- KYC_01: the offices / spaces of the customer's active bookings, e.g. "Office 304, Office 306"
            (SELECT STRING_AGG(x.Name, ', ') WITHIN GROUP (ORDER BY x.Name)
               FROM (SELECT DISTINCT sp.Name
                       FROM dbo.WN_Bookings ob WITH (NOLOCK)
                       JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = ob.SpaceId
                      WHERE (ob.CustomerCode = c.Code OR (c.UserId IS NOT NULL AND ob.UserId = c.UserId))
                        AND ISNULL(ob.IsDeleted, 0) = 0
                        AND ob.BookingStatusId NOT IN (3, 86)
                        AND ISNULL(ob.BookingKind, N'') <> N'DayPass'   -- DP_01_DAYPASS: a day pass is not a monthly booking
                        AND (ob.EndOn IS NULL OR CAST(ob.EndOn AS DATE) >= CAST(DATEADD(HOUR, 5, SYSUTCDATETIME()) AS DATE))) x) AS Offices
        FROM dbo.WN_Customers c WITH (NOLOCK)
        INNER JOIN LocationCustomers lc ON lc.Id = c.Id
        OUTER APPLY (
            SELECT
                COUNT(1) AS TotalDocs,
                SUM(CASE WHEN d.Status = 1 THEN 1 ELSE 0 END) AS VerifiedDocs,
                SUM(CASE WHEN d.Status = 0 THEN 1 ELSE 0 END) AS PendingDocs,
                SUM(CASE WHEN d.Status = 2 THEN 1 ELSE 0 END) AS RejectedDocs,
                MAX(d.FolderName) AS FolderName
            FROM dbo.WN_CustomerKYCDocuments d WITH (NOLOCK)
            WHERE d.CustomerId = c.Id AND d.IsActive = 1
        ) docStats
        WHERE (
            @Search IS NULL OR @Search = ''
            OR c.Code LIKE '%' + @Search + '%'
            OR c.FirstName LIKE '%' + @Search + '%'
            OR c.LastName LIKE '%' + @Search + '%'
            OR c.Company LIKE '%' + @Search + '%'
            OR c.Email LIKE '%' + @Search + '%'
            OR c.PhoneNumber LIKE '%' + @Search + '%'
        )
    )
    SELECT
        *,
        COUNT(1) OVER() AS TotalRecords
    FROM CustomerSummaries
    ORDER BY Id DESC
    OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY;
END

