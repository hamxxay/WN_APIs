-- 3. dbo.WN_RoleDashboard_GetLocationComparison
CREATE   PROCEDURE dbo.WN_RoleDashboard_GetLocationComparison
    @PStart DATETIME2,
    @PEnd DATETIME2 = NULL,
    @Today DATE,
    @BizNow DATETIME2,
    @OpenInvoiceStatusIds NVARCHAR(MAX) = N'1,2,3',
    @VoidStatusIds NVARCHAR(MAX) = N'5,40'
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Now DATETIME2(0) = @BizNow;

    DECLARE @OpenStatuses TABLE (Id INT PRIMARY KEY);
    INSERT INTO @OpenStatuses SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@OpenInvoiceStatusIds, ',');

    DECLARE @VoidStatuses TABLE (Id INT PRIMARY KEY);
    INSERT INTO @VoidStatuses SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@VoidStatusIds, ',');

    SELECT l.Id, l.Name,
           (SELECT COUNT(*) FROM dbo.WN_Spaces s WITH (NOLOCK) WHERE s.Status = 1 AND s.LocationId = l.Id) AS TotalSpaces,
           (SELECT COUNT(DISTINCT b.SpaceId) FROM dbo.WN_Bookings b WITH (NOLOCK) JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
             WHERE s.LocationId = l.Id AND s.Status = 1 AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
               AND b.StartOn <= @Now AND b.EndOn >= @Now) AS OccupiedSpaces,
           (SELECT COUNT(*) FROM dbo.WN_Bookings b WITH (NOLOCK) JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
             WHERE s.LocationId = l.Id AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
               AND b.StartOn <= @Now AND b.EndOn >= @Now) AS ActiveBookings,
           inv.Invoiced, inv.Collected, inv.Outstanding, inv.Overdue
      FROM dbo.WN_Locations l WITH (NOLOCK)
     OUTER APPLY (
           SELECT ISNULL(SUM(CASE WHEN i.IssuedOn >= @PStart AND (@PEnd IS NULL OR i.IssuedOn < @PEnd) THEN i.GrandTotal ELSE 0 END), 0) AS Invoiced,
                  ISNULL(SUM(CASE WHEN i.IssuedOn >= @PStart AND (@PEnd IS NULL OR i.IssuedOn < @PEnd) THEN i.PaidTotal ELSE 0 END), 0) AS Collected,
                  ISNULL(SUM(CASE WHEN op.Id IS NOT NULL THEN ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) ELSE 0 END), 0) AS Outstanding,
                  ISNULL(SUM(CASE WHEN op.Id IS NOT NULL AND i.DueOn < @Today THEN ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) ELSE 0 END), 0) AS Overdue
             FROM dbo.WN_Invoices i WITH (NOLOCK)
             JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
             JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
             LEFT JOIN @OpenStatuses op ON op.Id = i.StatusId
             LEFT JOIN @VoidStatuses vd ON vd.Id = i.StatusId
            WHERE s.LocationId = l.Id 
              AND vd.Id IS NULL 
              AND ISNULL(i.StatusId, 0) <> 40) inv
     ORDER BY l.Name;
END;