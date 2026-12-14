CREATE PROCEDURE dbo.WN_Customers_GetOverview
    @CustomerId    INT,                    -- WN_Customers.Id
    @BizNow        DATETIME2(0) = NULL,    -- business (Pakistan) wall-clock time from the app clock
    @OpenStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds still owed (Unpaid / Partial / Challan Expire), CSV
    @PaidStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds paid, CSV
    @VoidStatusIds NVARCHAR(400) = NULL,   -- invoice StatusIds void / cancelled, CSV
    @Top           INT = 100               -- rows per list (1 to 500)
AS
BEGIN
    -- CD_01 customer detail page (CMS /admin/customers/:id), read-only. One customer with everything around them.
    -- A customer owns: bookings by CustomerCode or by their user account (same rule as the bookings list and the
    -- location check of the API); invoices by the same rule as GET api/customer/{id}/invoices (their user, their
    -- bookings, or a user with their email); quotations by WN_Quotations.CustomerId; agreements by CustomerId, by
    -- their quotations or their bookings; fee receipts by customer or by their invoices; payments by their bookings,
    -- invoices or user; security deposits as the security deposit report (CustomerId = code or id).
    -- Money uses the CEO dashboard rules: invoiced = GrandTotal of invoices not void; paid = GrandTotal of paid
    -- invoices plus PaidTotal of the others; outstanding = GrandTotal - WHT - PaidTotal of open invoices; overdue =
    -- open and past DueOn; active bookings = not deleted, BookingStatusId 1, 2, 5, 33, running now.
    -- Deleted bookings are left out of the bookings list and counts.
    -- Times: CreatedOn columns hold UTC instants (the API marks them UTC); EventDate / SignedDate / ReceiptDate are
    -- dates; StartOn / EndOn are Pakistan wall-clock.
    -- Result sets: [0] summary (no row = no such customer), [1] bookings, [2] fee receipts, [3] payments,
    -- [4] agreements, [5] security deposits, [6] activity timeline (newest first).
    SET NOCOUNT ON;
    IF @BizNow IS NULL SET @BizNow = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2(0));
    IF @Top IS NULL OR @Top < 1 SET @Top = 100;
    IF @Top > 500 SET @Top = 500;
    DECLARE @Today DATE = CAST(@BizNow AS DATE);
    DECLARE @Open TABLE (Id INT PRIMARY KEY);
    DECLARE @Paid TABLE (Id INT PRIMARY KEY);
    DECLARE @Void TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Open (Id) SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(ISNULL(@OpenStatusIds, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;
    INSERT INTO @Paid (Id) SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(ISNULL(@PaidStatusIds, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;
    INSERT INTO @Void (Id) SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS INT) FROM STRING_SPLIT(ISNULL(@VoidStatusIds, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS INT) > 0;
    DECLARE @C TABLE (Id INT PRIMARY KEY, IdGUID UNIQUEIDENTIFIER NULL, Code NVARCHAR(50) NULL, UserId INT NULL,
                      Email NVARCHAR(400) NULL, CreatedAt DATETIME NULL, CreatedBy NVARCHAR(400) NULL);
    INSERT INTO @C (Id, IdGUID, Code, UserId, Email, CreatedAt, CreatedBy)
    SELECT c.Id, c.IdGUID, c.Code, c.UserId, c.Email, c.CreatedAt, c.CreatedBy
      FROM dbo.WN_Customers c WITH (NOLOCK)
     WHERE c.Id = @CustomerId;
    -- Bookings of the customer (deleted ones too: their invoices still belong to the customer).
    DECLARE @B TABLE (Id INT PRIMARY KEY, IsDeleted BIT NOT NULL, SpaceId INT NULL, StatusId INT NULL,
                      StartOn DATETIME2(0) NULL, EndOn DATETIME2(0) NULL, CreatedOn DATETIME NULL, CreatedById INT NULL);
    INSERT INTO @B (Id, IsDeleted, SpaceId, StatusId, StartOn, EndOn, CreatedOn, CreatedById)
    SELECT b.Id, ISNULL(b.IsDeleted, 0), b.SpaceId, b.BookingStatusId, b.StartOn, b.EndOn, b.CreatedOn, b.CreatedById
      FROM dbo.WN_Bookings b WITH (NOLOCK)
      JOIN @C c ON b.CustomerCode = c.Code OR (c.UserId IS NOT NULL AND b.UserId = c.UserId);
    -- Invoices of the customer (same rule as GET api/customer/{id}/invoices).
    DECLARE @I TABLE (Id INT PRIMARY KEY, PublicId UNIQUEIDENTIFIER NULL, InvoiceNumber NVARCHAR(100) NULL,
                      BookingId INT NULL, StatusId INT NULL, GrandTotal DECIMAL(18,2) NOT NULL, PaidTotal DECIMAL(18,2) NOT NULL,
                      WhtAmount DECIMAL(18,2) NOT NULL, IssuedOn DATE NULL, DueOn DATE NULL, CreatedOn DATETIME2 NULL,
                      CreatedById INT NULL, IsVoid BIT NOT NULL, IsOpen BIT NOT NULL, IsPaid BIT NOT NULL);
    INSERT INTO @I (Id, PublicId, InvoiceNumber, BookingId, StatusId, GrandTotal, PaidTotal, WhtAmount, IssuedOn, DueOn,
                    CreatedOn, CreatedById, IsVoid, IsOpen, IsPaid)
    SELECT i.Id, i.PublicId, i.InvoiceNumber, i.BookingId, i.StatusId, ISNULL(i.GrandTotal, 0), ISNULL(i.PaidTotal, 0),
           ISNULL(i.WHTAmount, 0), i.IssuedOn, i.DueOn, i.CreatedOn, i.CreatedById,
           CASE WHEN i.StatusId IN (5, 40) OR EXISTS (SELECT 1 FROM @Void v WHERE v.Id = i.StatusId) THEN 1 ELSE 0 END,
           CASE WHEN i.StatusId NOT IN (5, 40) AND EXISTS (SELECT 1 FROM @Open o WHERE o.Id = i.StatusId) THEN 1 ELSE 0 END,
           CASE WHEN i.StatusId NOT IN (5, 40) AND EXISTS (SELECT 1 FROM @Paid p WHERE p.Id = i.StatusId) THEN 1 ELSE 0 END
      FROM dbo.WN_Invoices i WITH (NOLOCK)
     WHERE (i.UserId IN (SELECT c.UserId FROM @C c WHERE c.UserId IS NOT NULL)
        OR i.BookingId IN (SELECT x.Id FROM @B x)
        OR i.UserId IN (SELECT u.Id FROM dbo.WN_Users u WITH (NOLOCK) JOIN @C c ON c.Email = u.Email
                         WHERE LTRIM(RTRIM(ISNULL(c.Email, ''))) <> ''))
       AND ISNULL(i.StatusId, 0) <> 40;
    DECLARE @Q TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Q (Id) SELECT q.Id FROM dbo.WN_Quotations q WITH (NOLOCK) WHERE q.CustomerId = @CustomerId;
    -- [0] summary
    SELECT c.Id AS CustomerId,
           c.Code AS CustomerCode,
           (SELECT COUNT(*) FROM @B x WHERE x.IsDeleted = 0) AS TotalBookings,
           (SELECT COUNT(*) FROM @B x WHERE x.IsDeleted = 0 AND x.StatusId IN (1, 2, 5, 33)
                AND x.StartOn <= @BizNow AND x.EndOn >= @BizNow) AS ActiveBookings,
           (SELECT COUNT(*) FROM @I x WHERE x.IsVoid = 0) AS InvoiceCount,
           (SELECT ISNULL(SUM(x.GrandTotal), 0) FROM @I x WHERE x.IsVoid = 0) AS TotalInvoiced,
           (SELECT ISNULL(SUM(CASE WHEN x.IsPaid = 1 THEN x.GrandTotal ELSE x.PaidTotal END), 0) FROM @I x WHERE x.IsVoid = 0) AS TotalPaid,
           (SELECT ISNULL(SUM(CASE WHEN x.GrandTotal - x.WhtAmount - x.PaidTotal > 0 THEN x.GrandTotal - x.WhtAmount - x.PaidTotal ELSE 0 END), 0)
              FROM @I x WHERE x.IsVoid = 0 AND x.IsOpen = 1) AS Outstanding,
           (SELECT COUNT(*) FROM @I x WHERE x.IsVoid = 0 AND x.IsOpen = 1 AND x.GrandTotal - x.WhtAmount - x.PaidTotal > 0) AS OutstandingCount,
           (SELECT ISNULL(SUM(CASE WHEN x.GrandTotal - x.WhtAmount - x.PaidTotal > 0 THEN x.GrandTotal - x.WhtAmount - x.PaidTotal ELSE 0 END), 0)
              FROM @I x WHERE x.IsVoid = 0 AND x.IsOpen = 1 AND x.DueOn < @Today) AS Overdue,
           (SELECT COUNT(*) FROM @I x WHERE x.IsVoid = 0 AND x.IsOpen = 1 AND x.DueOn < @Today
                AND x.GrandTotal - x.WhtAmount - x.PaidTotal > 0) AS OverdueCount,
           (SELECT ISNULL(SUM(sd.Amount), 0) FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK)
             WHERE (sd.CustomerId = c.Code OR sd.CustomerId = CAST(c.Id AS VARCHAR(50)))
               AND sd.ReleasedOn IS NULL AND sd.ForfeitedOn IS NULL) AS DepositHeld,
           (SELECT COUNT(*) FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK)
             WHERE (sd.CustomerId = c.Code OR sd.CustomerId = CAST(c.Id AS VARCHAR(50)))
               AND sd.ReleasedOn IS NULL AND sd.ForfeitedOn IS NULL) AS DepositCount,
           (SELECT COUNT(*) FROM @Q) AS QuotationCount,
           (SELECT STRING_AGG(n.Name, ', ') WITHIN GROUP (ORDER BY n.Name)
              FROM (SELECT DISTINCT CAST(l.Name AS NVARCHAR(400)) AS Name
                      FROM dbo.WN_Locations l WITH (NOLOCK)
                     WHERE l.Id IN (SELECT s.LocationId FROM dbo.WN_Spaces s WITH (NOLOCK)
                                      JOIN @B x ON x.SpaceId = s.Id WHERE x.IsDeleted = 0)
                        OR l.Id IN (SELECT u.LocationId FROM dbo.WN_Users u WITH (NOLOCK)
                                      JOIN @C cc ON cc.UserId = u.Id)) n) AS Locations
      FROM @C c;
    -- [1] bookings (the bookings list view, so the figures match the Bookings page)
    SELECT TOP (@Top)
           v.BookingId,
           v.BookingStatusId,
           COALESCE(v.BookingStatusLabel,
                    (SELECT TOP 1 bs.Label FROM dbo.WN_BookingStatuses bs WITH (NOLOCK)
                      WHERE bs.Code = 'Pending' AND v.BookingStatusId = 1)) AS BookingStatusLabel,
           v.SpaceId, v.SpaceName, v.SpaceCode, v.SpaceTypeName, v.SpaceCapacity,
           v.LocationId, v.LocationName,
           v.StartOn, v.EndOn, x.CreatedOn,
           v.MonthlyRent, v.BillingPeriodLabel, v.TotalContractAmount, v.TotalPaidAmount, v.BalanceLeft,
           v.NextBillingDate, v.SecurityDeposit, v.ChallanNumber,
           CAST(CASE WHEN x.StatusId IN (1, 2, 5, 33) AND x.StartOn <= @BizNow AND x.EndOn >= @BizNow THEN 1 ELSE 0 END AS BIT) AS IsActive,
           u.Name AS CreatedByName
      FROM @B x
      JOIN dbo.WN_vw_BookingSummary v WITH (NOLOCK) ON v.BookingId = x.Id
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = x.CreatedById
     WHERE x.IsDeleted = 0
     ORDER BY x.CreatedOn DESC, x.Id DESC;
    -- [2] fee receipts (status labels as dbo.WN_FeeReceipts_GetList)
    SELECT TOP (@Top)
           fr.Id, fr.IdGUID, fr.Code, fr.ReceiptDate, fr.TotalAmount, fr.WHTAmount, fr.SecurityDepositAmount,
           fr.PaymentType, fr.Status,
           CASE fr.Status WHEN 1 THEN 'Active' WHEN 0 THEN 'Void' ELSE 'Unknown' END AS StatusLabel,
           fr.VoidReason, fr.Remarks, fr.CreatedOn,
           creator.Name AS CreatedByName,
           i.Id AS InvoiceId, i.InvoiceNumber,
           coa.Description AS CashInHandAccountName,
           loc.Name AS LocationName
      FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.PublicId = fr.InvoiceIdGUID
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
      LEFT JOIN dbo.WN_Users iu WITH (NOLOCK) ON iu.Id = i.UserId
      LEFT JOIN dbo.WN_Locations loc WITH (NOLOCK) ON loc.Id = ISNULL(s.LocationId, iu.LocationId)
      LEFT JOIN dbo.AccountsCOA coa WITH (NOLOCK) ON coa.Id = fr.CashInHandAccountId
      LEFT JOIN dbo.WN_Users creator WITH (NOLOCK) ON creator.Id = fr.CreatedById
     WHERE fr.CustomerIdGUID IN (SELECT c.IdGUID FROM @C c WHERE c.IdGUID IS NOT NULL)
        OR fr.InvoiceIdGUID IN (SELECT x.PublicId FROM @I x WHERE x.PublicId IS NOT NULL)
     ORDER BY fr.Id DESC;
    -- [3] payments (method and status labels as dbo.WN_Payments_GetList)
    SELECT TOP (@Top)
           p.Id, p.IdGUID, p.Amount, ISNULL(p.CurrencyCode, 'PKR') AS CurrencyCode,
           p.PaymentMethodId, ISNULL(pm.Label, 'Bank Transfer / Challan') AS PaymentMethodLabel,
           ISNULL(p.StatusId, 1) AS StatusId,
           CASE WHEN ISNULL(p.StatusId, 1) = 2 THEN 'Paid' WHEN ISNULL(p.StatusId, 1) = 3 THEN 'Failed'
                WHEN ISNULL(p.StatusId, 1) = 4 THEN 'Refunded' WHEN ISNULL(p.StatusId, 1) = 5 THEN 'Cancelled'
                ELSE 'Pending' END AS PaymentStatus,
           p.PaidOn, p.CreatedOn, p.TransactionRef, p.InvoiceId, i.InvoiceNumber, p.BookingIdInt AS BookingId
      FROM dbo.WN_Payments p WITH (NOLOCK)
      LEFT JOIN dbo.WN_PaymentMethods pm WITH (NOLOCK) ON pm.Id = p.PaymentMethodId
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = p.InvoiceId
     WHERE p.BookingIdInt IN (SELECT x.Id FROM @B x)
        OR p.InvoiceId IN (SELECT x.Id FROM @I x)
        OR p.UserIdInt IN (SELECT c.UserId FROM @C c WHERE c.UserId IS NOT NULL)
     ORDER BY COALESCE(p.PaidOn, p.CreatedOn) DESC, p.Id DESC;
    -- [4] agreements (location: the booking space, else the quoted space; the signed copy itself is not sent)
    SELECT TOP (@Top)
           a.Id, a.Status, a.SentDate AS SentAt, a.SignedDate, a.CreatedOn, a.FeeAmount, a.SecurityDeposit,
           a.QuotationId, q.QuotationNumber, q.Version AS QuotationVersion, a.BookingId,
           COALESCE(sb.Name, sq.Name) AS SpaceName,
           COALESCE(lb.Name, lq.Name) AS LocationName,
           CAST(CASE WHEN NULLIF(LTRIM(RTRIM(ISNULL(a.SignedPdfPath, ''))), '') IS NULL THEN 0 ELSE 1 END AS BIT) AS HasSignedPdf,
           creator.Name AS CreatedByName
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
      LEFT JOIN dbo.WN_Spaces sq WITH (NOLOCK) ON sq.Id = q.SpaceId
      LEFT JOIN dbo.WN_Locations lq WITH (NOLOCK) ON lq.Id = sq.LocationId
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
      LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId
      LEFT JOIN dbo.WN_Locations lb WITH (NOLOCK) ON lb.Id = sb.LocationId
      LEFT JOIN dbo.WN_Users creator WITH (NOLOCK) ON creator.Id = a.CreatedById
     WHERE a.CustomerId = @CustomerId
        OR a.QuotationId IN (SELECT x.Id FROM @Q x)
        OR a.BookingId IN (SELECT x.Id FROM @B x)
     ORDER BY a.Id DESC;
    -- [5] security deposits (states as dbo.WN_SecurityDeposit_CustomerDetail)
    SELECT TOP (@Top)
           sd.Id, sd.BookingId, sd.RefNo, sd.Amount,
           CASE WHEN sd.ReleasedOn IS NOT NULL THEN 'Released' WHEN sd.ForfeitedOn IS NOT NULL THEN 'Forfeited' ELSE 'Held' END AS [State],
           COALESCE(sd.CreatedOn, sd.HeldOn) AS CreatedOn, sd.ReleasedOn, sd.ForfeitedOn, sd.ForfeitReason
      FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK)
      JOIN @C c ON (sd.CustomerId = c.Code OR sd.CustomerId = CAST(c.Id AS VARCHAR(50)))
     ORDER BY sd.HeldOn DESC, sd.Id DESC;
    -- [6] activity timeline. Kind: customer, quotation, booking, invoice, receipt, payment, agreement, deposit.
    -- Title NULL = a quotation activity: the page words it from Action (WN_QuotationActivities.ActivityType).
    -- Agreements sent are not repeated here: the quotation activity AgreementSent records them.
    DECLARE @T TABLE (Kind NVARCHAR(20) NOT NULL, [Action] NVARCHAR(100) NULL, Title NVARCHAR(100) NULL,
                      Reference NVARCHAR(200) NULL, Detail NVARCHAR(2000) NULL, Note NVARCHAR(2000) NULL,
                      Amount DECIMAL(18,2) NULL, ActorName NVARCHAR(400) NULL, RefId INT NULL,
                      CreatedOn DATETIME2 NULL, EventDate DATE NULL, SortOn DATETIME2 NULL);
    INSERT INTO @T (Kind, [Action], Title, Reference, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'customer', 'Created', 'Customer added', c.Code,
           (SELECT TOP 1 u.Name FROM dbo.WN_Users u WITH (NOLOCK) WHERE u.Email = c.CreatedBy AND NULLIF(LTRIM(RTRIM(c.CreatedBy)), '') IS NOT NULL),
           c.Id, c.CreatedAt, CAST(CAST(c.CreatedAt AS DATETIME2) AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM @C c WHERE c.CreatedAt IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'quotation', 'Created', 'Quotation created', q.QuotationNumber, s.Name, q.TotalAmount, u.Name, q.Id, q.CreatedDate,
           CAST(q.CreatedDate AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_Quotations q WITH (NOLOCK)
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = q.CreatedById
     WHERE q.Id IN (SELECT x.Id FROM @Q x) AND ISNULL(q.Version, 1) = 1 AND q.CreatedDate IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Reference, Detail, Note, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'quotation', qa.ActivityType,
           CASE WHEN qa.Version IS NULL THEN q.QuotationNumber ELSE CONCAT(q.QuotationNumber, ' v', qa.Version) END,
           qa.Message, NULLIF(LTRIM(RTRIM(qa.CustomerNote)), ''), u.Name, q.Id, qa.CreatedDate,
           CAST(qa.CreatedDate AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_QuotationActivities qa WITH (NOLOCK)
      JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = qa.QuotationId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = qa.CreatedByUserId
     WHERE qa.QuotationId IN (SELECT x.Id FROM @Q x) AND qa.CreatedDate IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'booking', 'Created', 'Booking created', s.Name, l.Name, u.Name, x.Id, x.CreatedOn,
           CAST(CAST(x.CreatedOn AS DATETIME2) AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM @B x
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = x.SpaceId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = x.CreatedById
     WHERE x.IsDeleted = 0 AND x.CreatedOn IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Amount, ActorName, RefId, CreatedOn, EventDate, SortOn)
    SELECT 'invoice', 'Issued', 'Invoice issued', x.InvoiceNumber, x.GrandTotal, u.Name, x.Id, x.CreatedOn,
           CASE WHEN x.CreatedOn IS NULL THEN x.IssuedOn END,
           COALESCE(CAST(x.CreatedOn AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2), CAST(x.IssuedOn AS DATETIME2))
      FROM @I x
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = x.CreatedById
     WHERE x.IsVoid = 0 AND (x.CreatedOn IS NOT NULL OR x.IssuedOn IS NOT NULL);
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, ActorName, RefId, CreatedOn, EventDate, SortOn)
    SELECT 'receipt', 'Recorded', 'Receipt recorded', fr.Code,
           CASE WHEN i.InvoiceNumber IS NOT NULL THEN CONCAT('For invoice ', i.InvoiceNumber) END, fr.TotalAmount, u.Name, fr.Id, fr.CreatedOn,
           CASE WHEN fr.CreatedOn IS NULL THEN fr.ReceiptDate END,
           COALESCE(CAST(fr.CreatedOn AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2), CAST(fr.ReceiptDate AS DATETIME2))
      FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.PublicId = fr.InvoiceIdGUID
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = fr.CreatedById
     WHERE (fr.CustomerIdGUID IN (SELECT c.IdGUID FROM @C c WHERE c.IdGUID IS NOT NULL)
            OR fr.InvoiceIdGUID IN (SELECT x.PublicId FROM @I x WHERE x.PublicId IS NOT NULL))
       AND (fr.CreatedOn IS NOT NULL OR fr.ReceiptDate IS NOT NULL);
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'receipt', 'Voided', 'Receipt voided', fr.Code, fr.VoidReason, fr.TotalAmount, u.Name, fr.Id, fr.UpdatedOn,
           CAST(fr.UpdatedOn AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = fr.UpdatedById
     WHERE (fr.CustomerIdGUID IN (SELECT c.IdGUID FROM @C c WHERE c.IdGUID IS NOT NULL)
            OR fr.InvoiceIdGUID IN (SELECT x.PublicId FROM @I x WHERE x.PublicId IS NOT NULL))
       AND fr.Status = 0 AND fr.UpdatedOn IS NOT NULL;
    -- Payments that happened (pending ones are only in the payments list).
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, ActorName, RefId, CreatedOn, SortOn)
    SELECT 'payment',
           CASE WHEN ISNULL(p.StatusId, 1) = 2 THEN 'Paid' WHEN ISNULL(p.StatusId, 1) = 3 THEN 'Failed'
                WHEN ISNULL(p.StatusId, 1) = 4 THEN 'Refunded' ELSE 'Cancelled' END,
           CASE WHEN ISNULL(p.StatusId, 1) = 2 THEN 'Payment received' WHEN ISNULL(p.StatusId, 1) = 3 THEN 'Payment failed'
                WHEN ISNULL(p.StatusId, 1) = 4 THEN 'Payment refunded' ELSE 'Payment cancelled' END,
           i.InvoiceNumber, ISNULL(pm.Label, 'Bank Transfer / Challan'), p.Amount, u.Name, p.Id,
           COALESCE(p.PaidOn, p.UpdatedOn, p.CreatedOn),
           CAST(COALESCE(p.PaidOn, p.UpdatedOn, p.CreatedOn) AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_Payments p WITH (NOLOCK)
      LEFT JOIN dbo.WN_PaymentMethods pm WITH (NOLOCK) ON pm.Id = p.PaymentMethodId
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = p.InvoiceId
      LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = p.CreatedById
     WHERE (p.BookingIdInt IN (SELECT x.Id FROM @B x)
            OR p.InvoiceId IN (SELECT x.Id FROM @I x)
            OR p.UserIdInt IN (SELECT c.UserId FROM @C c WHERE c.UserId IS NOT NULL))
       AND ISNULL(p.StatusId, 1) <> 1
       AND COALESCE(p.PaidOn, p.UpdatedOn, p.CreatedOn) IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, RefId, EventDate, SortOn)
    SELECT 'agreement', 'Signed', 'Agreement signed', q.QuotationNumber, COALESCE(sb.Name, sq.Name), a.FeeAmount, a.Id,
           CAST(a.SignedDate AS DATE), CAST(a.SignedDate AS DATETIME2)
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
      LEFT JOIN dbo.WN_Spaces sq WITH (NOLOCK) ON sq.Id = q.SpaceId
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
      LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId
     WHERE (a.CustomerId = @CustomerId OR a.QuotationId IN (SELECT x.Id FROM @Q x) OR a.BookingId IN (SELECT x.Id FROM @B x))
       AND a.SignedDate IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Amount, RefId, CreatedOn, SortOn)
    SELECT 'deposit', 'Held', 'Security deposit held', sd.RefNo, sd.Amount, sd.Id, COALESCE(sd.CreatedOn, sd.HeldOn),
           CAST(COALESCE(sd.CreatedOn, sd.HeldOn) AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK)
      JOIN @C c ON (sd.CustomerId = c.Code OR sd.CustomerId = CAST(c.Id AS VARCHAR(50)))
     WHERE COALESCE(sd.CreatedOn, sd.HeldOn) IS NOT NULL;
    INSERT INTO @T (Kind, [Action], Title, Reference, Detail, Amount, RefId, CreatedOn, SortOn)
    SELECT 'deposit', CASE WHEN sd.ReleasedOn IS NOT NULL THEN 'Released' ELSE 'Forfeited' END,
           CASE WHEN sd.ReleasedOn IS NOT NULL THEN 'Security deposit released' ELSE 'Security deposit forfeited' END,
           sd.RefNo, CASE WHEN sd.ReleasedOn IS NULL THEN sd.ForfeitReason END, sd.Amount, sd.Id,
           COALESCE(sd.ReleasedOn, sd.ForfeitedOn),
           CAST(COALESCE(sd.ReleasedOn, sd.ForfeitedOn) AT TIME ZONE 'UTC' AT TIME ZONE 'Pakistan Standard Time' AS DATETIME2)
      FROM dbo.WN_SecurityDeposits sd WITH (NOLOCK)
      JOIN @C c ON (sd.CustomerId = c.Code OR sd.CustomerId = CAST(c.Id AS VARCHAR(50)))
     WHERE sd.ReleasedOn IS NOT NULL OR sd.ForfeitedOn IS NOT NULL;
    SELECT TOP (@Top) t.Kind, t.[Action], t.Title, t.Reference, t.Detail, t.Note, t.Amount, t.ActorName, t.RefId,
           t.CreatedOn, t.EventDate
      FROM @T t
     ORDER BY t.SortOn DESC;
END;