-- =====================================================================================================================
-- SQLMOVE_03: batch 3 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- customer, attendant and agreement reads of DbRepository.cs. 14 new procedures, each holding the SQL text the C# sends
-- today, unchanged in meaning:
--   dbo.WN_Agreements_GetByCustomer                 <- GetCustomerAgreementsDbAsync
--   dbo.WN_Invoices_GetMine                         <- GetMyInvoicesDbAsync
--   dbo.WN_Customers_GetTaxIds                      <- GetCustomerByGuidAsync (its NTN / SECP read)
--   dbo.WN_CustomerAttendants_GetActiveByCustomer   <- GetCustomerAttendantsDbAsync
--   dbo.WN_BookingAttendants_GetCurrent             <- GetBookingAttendantsDbAsync
--   dbo.WN_BookingAttendants_FindCandidates         <- GetActiveAttendantAssignmentCandidatesDbAsync
--   dbo.WN_Agreements_GetLocations                  <- GetAgreementLocationsDbAsync
--   dbo.WN_Agreements_GetAwaitingSignature          <- GetAgreementsAwaitingSignatureDbAsync
--   dbo.WN_Agreements_GetReminderStats              <- GetAgreementReminderStatsDbAsync          (@AgreementIds "1,2,3")
--   dbo.WN_AgreementESignatures_GetLatest           <- GetAgreementESignatureDbAsync
--   dbo.WN_AgreementESignatures_GetStats            <- GetAgreementESignatureStatsDbAsync         (@AgreementIds "1,2,3")
--   dbo.WN_AgreementProviderSignatures_GetByAgreement <- GetAgreementProviderSignatureDbAsync
--   dbo.WN_AgreementProviderSignatures_GetStats     <- GetAgreementProviderSignatureStatsDbAsync  (@AgreementIds "1,2,3")
--   dbo.WN_LeaseTemplates_GetActive                 <- GetActiveLeaseTemplateByNameDbAsync
--      (dbo.WN_LeaseTemplates_GetActiveByName is not reused: its CreatedByName is u.Email, not ISNULL(u.Name, u.Email),
--       and its @Name is NVARCHAR(100).)
-- Not moved:
--   GetCustomerQuotationsAsync, GetCustomerAttendantsPaginatedDbAsync: no caller; listed for deletion (plan, section 7).
--   GetCustomerActiveSpacesDbAsync, GetCustomerInvoicesDbAsync: their SQL depends on an "is the script installed" check
--   (room column / WN_InvoiceBookings); they wait for the owner's list of scripts on live (plan, phase 4, rule 8).
-- Parameter types copy what the C# sends today. A missing table (AGR_02 not run) still raises error 208 when the procedure runs,
-- so the C# fallbacks that catch 208 keep working.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_03_customers_agreements.json.
--
-- RUN ORDER: after SQLMOVE_02, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 14 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- ---- Customers ------------------------------------------------------------------------------------------------------

-- GetCustomerAgreementsDbAsync: the customer's agreements (through their quotations), newest first.
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_GetByCustomer
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Id, a.QuotationId, q.QuotationNumber, a.BookingId, a.Status, a.SentDate, a.SignedDate,
           a.SignedPdfUploadedAt, CAST(CASE WHEN a.SignedPdfPath IS NULL OR a.SignedPdfPath = '' THEN 0 ELSE 1 END AS BIT) AS HasSignedCopy,
           a.FeeAmount, a.SecurityDeposit, a.CustomerName, a.CompanyName,
           COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
     WHERE q.CustomerId = @CustomerId
     ORDER BY a.Id DESC;
END;
GO

-- GetMyInvoicesDbAsync: the signed-in customer's invoices (owner rule = WN_Invoices_IsOwnedBy), newest first.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetMine
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.PublicId, i.InvoiceNumber, i.BookingId, i.LocationId, i.InvoiceTypeId,
           i.IssuedOn, i.DueOn,
           COALESCE(i.BillingPeriodStart, b.StartOn) AS PeriodStart,
           COALESCE(i.BillingPeriodEnd, b.EndOn) AS PeriodEnd,
           ISNULL(i.SubTotal, 0) AS SubTotal,
           ISNULL(i.DiscountTotal, 0) AS DiscountTotal,
           ISNULL(i.RoomRentExclTax, 0) AS RoomRentExclTax,
           ISNULL(i.ServiceCharges, 0) AS ServiceCharges,
           ISNULL(i.TaxTotal, 0) AS TaxTotal,
           ISNULL(i.GrandTotal, 0) AS GrandTotal, ISNULL(i.WHTAmount, 0) AS WHTAmount, ISNULL(i.PaidTotal, 0) AS PaidTotal,
           ISNULL(i.CurrencyCode, 'PKR') AS CurrencyCode,
           CAST(ISNULL(i.StatusId, 0) AS INT) AS StatusId, LTRIM(RTRIM(os.Description)) AS StatusDescription,
           CAST(b.BookingStatusId AS INT) AS BookingStatusId, bs.Code AS BookingStatusCode, bs.Label AS BookingStatusLabel,
           COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName, s.Code AS SpaceCode, l.Name AS LocationName,
           otd.AppliedDiscountAmount AS OneTimeDiscountAmount,
           otdLine.Description AS OneTimeDiscountDescription
      FROM dbo.WN_Invoices i WITH (NOLOCK)
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
      JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(i.UserId, b.UserId)
      LEFT JOIN dbo.OrderStatus os WITH (NOLOCK) ON os.Id = i.StatusId
      LEFT JOIN dbo.WN_BookingStatuses bs WITH (NOLOCK) ON bs.Id = b.BookingStatusId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = COALESCE(i.LocationId, s.LocationId)
      OUTER APPLY (   -- combined invoice step 4.6: one discount per booking on it, so their sum (one row as before)
          SELECT SUM(x.AppliedDiscountAmount) AS AppliedDiscountAmount
          FROM dbo.WN_OneTimeDiscounts x WITH (NOLOCK)
          WHERE x.AppliedInvoiceId = i.Id AND x.Status = 'Applied'
      ) otd
      OUTER APPLY (
          SELECT TOP 1 il.Description
          FROM dbo.WN_InvoiceLines il WITH (NOLOCK)
          WHERE il.InvoiceId = i.Id AND il.UnitPrice < 0
          ORDER BY il.Id DESC
      ) otdLine
     WHERE u.Email = @Email
       AND (b.Id IS NULL OR ISNULL(b.IsDeleted, 0) = 0)
       AND ISNULL(i.StatusId, 0) <> 40
       AND (i.ApprovalStatus IS NULL OR i.ApprovalStatus <> 'PendingApproval')
     ORDER BY i.Id DESC;
END;
GO

-- GetCustomerByGuidAsync: the customer's NTN and SECP number (WN_Customers_GetByGuid has no such columns).
CREATE OR ALTER PROCEDURE dbo.WN_Customers_GetTaxIds
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT NTN, SecpRegistrationNo FROM dbo.WN_Customers WITH (NOLOCK) WHERE Id = @Id;
END;
GO

-- ---- Attendants -----------------------------------------------------------------------------------------------------

-- GetCustomerAttendantsDbAsync: the customer's active attendants, by name.
CREATE OR ALTER PROCEDURE dbo.WN_CustomerAttendants_GetActiveByCustomer
    @CustomerId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ca.Id AS CustomerAttendantId, p.PersonId, p.PersonGuid, p.Name, p.Email, p.Phone, p.IdType, p.IdNumber, ca.CustomerId, ca.IsActive, ca.CreatedAt
    FROM dbo.WN_CustomerAttendants ca WITH (NOLOCK)
    JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ca.PersonId
    WHERE ca.CustomerId = @CustomerId AND ca.IsActive = 1
    ORDER BY p.Name ASC;
END;
GO

-- GetBookingAttendantsDbAsync: the booking line's current attendants (assignment not ended before today in Pakistan), by name.
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_GetCurrent
    @BookingDetailId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        ba.Id,
        ba.BookingDetailId,
        ba.PersonId,
        p.PersonGuid,
        ba.CustomerId,
        p.Name,
        p.Email,
        p.Phone,
        p.IdType,
        p.IdNumber,
        ba.AssignedFrom,
        ba.AssignedTo,
        ISNULL(acc.IsEnabled, 1) AS IsEnabled,
        ba.IsOverCapacity,
        ba.ExcessSeatCount,
        ba.SurchargeApplied,
        hpm.MachineID AS MachineId,
        (SELECT COUNT(1) FROM dbo.WN_HIK_PendingOps po WITH (NOLOCK) WHERE po.employee_no = hpm.MachineID) AS HikPendingOps
    FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
    JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = ba.PersonId
    LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
    LEFT JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = ba.PersonId
    WHERE ba.BookingDetailId = @BookingDetailId AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
    ORDER BY p.Name ASC;
END;
GO

-- GetActiveAttendantAssignmentCandidatesDbAsync: current assignments of attendants matching ANY of the given values
-- (mobile access matching; '' = value not given). The C# lower-cases / normalises the values first.
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_FindCandidates
    @Email    NVARCHAR(MAX),
    @IdNumber NVARCHAR(MAX),
    @Phone    NVARCHAR(MAX),
    @Name     NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        p.PersonId, p.PersonGuid, p.Name, p.Email, p.Phone, p.IdType, p.IdNumber,
        ba.BookingDetailId,
        ISNULL(bd.SpaceName, '') AS SpaceName,
        ISNULL(acc.IsEnabled, 1) AS IsEnabled
    FROM dbo.WN_Persons p WITH (NOLOCK)
    JOIN dbo.WN_BookingAttendants ba WITH (NOLOCK) ON ba.PersonId = p.PersonId
    LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
    LEFT JOIN dbo.WN_AccessStatus acc WITH (NOLOCK) ON acc.BookingDetailId = ba.BookingDetailId AND acc.PersonId = ba.PersonId
    WHERE (ba.AssignedTo IS NULL OR ba.AssignedTo >= CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE))
      AND (
            (@Email <> '' AND LOWER(LTRIM(RTRIM(p.Email))) = @Email)
         OR (@IdNumber <> '' AND UPPER(REPLACE(REPLACE(p.IdNumber, '-', ''), ' ', '')) = @IdNumber)
         OR (@Phone <> '' AND REPLACE(REPLACE(REPLACE(p.Phone, '-', ''), ' ', ''), '+', '') LIKE '%' + @Phone)
         OR (@Name <> '' AND LOWER(LTRIM(RTRIM(p.Name))) = @Name)
      )
    OPTION (RECOMPILE);
END;
GO

-- ---- Agreements -----------------------------------------------------------------------------------------------------

-- GetAgreementLocationsDbAsync: each agreement's location (the booked space's, else the quoted space's).
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_GetLocations
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Id, COALESCE(sb.LocationId, sq.LocationId) AS LocationId
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      LEFT JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
      LEFT JOIN dbo.WN_Spaces sq WITH (NOLOCK) ON sq.Id = q.SpaceId
      LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
      LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId;
END;
GO

-- GetAgreementsAwaitingSignatureDbAsync: the newest agreement of each quotation that is sent and not signed yet, with its
-- reminders since it was sent. @AgreementId NULL = all of them.
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_GetAwaitingSignature
    @AgreementId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Id AS AgreementId, a.QuotationId, q.QuotationNumber, q.Version, a.Status, a.SentDate,
           COALESCE(NULLIF(LTRIM(RTRIM(a.CustomerName)), ''), NULLIF(LTRIM(RTRIM(a.CompanyName)), ''),
                    NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', ISNULL(cu.LastName, '')))), '')) AS CustomerName,
           cu.Email AS CustomerEmail,
           COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName,
           ISNULL(rem.ReminderCount, 0) AS ReminderCount, rem.LastReminderAt
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      JOIN dbo.WN_Quotations q WITH (NOLOCK) ON q.Id = a.QuotationId
      LEFT JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = q.CustomerId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = q.SpaceId
     OUTER APPLY (SELECT COUNT(1) AS ReminderCount, MAX(qa.CreatedDate) AS LastReminderAt
                    FROM dbo.WN_QuotationActivities qa WITH (NOLOCK)
                   WHERE qa.QuotationId = a.QuotationId
                     AND qa.ActivityType = 'AgreementReminder'
                     AND qa.CreatedDate >= a.SentDate) rem
     WHERE a.Status IN ('AgreementSent', 'EmailFailed', 'EmailHeld', 'EmailDiscarded')
       AND a.BookingId IS NULL
       AND (a.SignedPdfPath IS NULL OR a.SignedPdfPath = '')
       AND a.SentDate IS NOT NULL
       AND ISNULL(q.Status, '') NOT IN ('Declined', 'Rejected', 'Cancelled', 'Expired', 'Signed', 'Converted')
       AND NOT EXISTS (SELECT 1 FROM dbo.WN_Agreements a2 WITH (NOLOCK)
                        WHERE a2.QuotationId = a.QuotationId AND a2.Id > a.Id)
       AND (@AgreementId IS NULL OR a.Id = @AgreementId)
     ORDER BY a.SentDate, a.Id
    OPTION (RECOMPILE);
END;
GO

-- GetAgreementReminderStatsDbAsync: reminders sent since each agreement was sent. @AgreementIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_GetReminderStats
    @AgreementIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@AgreementIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT a.Id, COUNT(qa.Id) AS ReminderCount, MAX(qa.CreatedDate) AS LastReminderAt
      FROM dbo.WN_Agreements a WITH (NOLOCK)
      JOIN dbo.WN_QuotationActivities qa WITH (NOLOCK)
        ON qa.QuotationId = a.QuotationId
       AND qa.ActivityType = 'AgreementReminder'
       AND qa.CreatedDate >= a.SentDate
     WHERE a.Id IN (SELECT Id FROM @Ids)
     GROUP BY a.Id;
END;
GO

-- GetAgreementESignatureDbAsync: the newest customer e-signature of the agreement.
CREATE OR ALTER PROCEDURE dbo.WN_AgreementESignatures_GetLatest
    @AgreementId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, AgreementId, SignerName, SignerEmail, SignedAt, IpAddress, UserAgent, DocumentSha256, SignatureImage, CreatedOn
      FROM dbo.WN_AgreementESignatures WITH (NOLOCK)
     WHERE AgreementId = @AgreementId
     ORDER BY Id DESC;
END;
GO

-- GetAgreementESignatureStatsDbAsync: the newest customer e-signature of each agreement. @AgreementIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_AgreementESignatures_GetStats
    @AgreementIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@AgreementIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT e.AgreementId, e.SignerName, e.SignedAt
      FROM (SELECT AgreementId, SignerName, SignedAt,
                   ROW_NUMBER() OVER (PARTITION BY AgreementId ORDER BY Id DESC) AS rn
              FROM dbo.WN_AgreementESignatures WITH (NOLOCK)
             WHERE AgreementId IN (SELECT Id FROM @Ids)) e
     WHERE e.rn = 1;
END;
GO

-- GetAgreementProviderSignatureDbAsync: the provider's signature of the agreement (one per agreement).
CREATE OR ALTER PROCEDURE dbo.WN_AgreementProviderSignatures_GetByAgreement
    @AgreementId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 Id, AgreementId, SignedByUserId, SignerName, SignedAt, IpAddress, SignatureImage, CreatedOn
      FROM dbo.WN_AgreementProviderSignatures WITH (NOLOCK)
     WHERE AgreementId = @AgreementId;
END;
GO

-- GetAgreementProviderSignatureStatsDbAsync: the provider's signature of each agreement. @AgreementIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_AgreementProviderSignatures_GetStats
    @AgreementIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@AgreementIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT AgreementId, SignerName, SignedAt
      FROM dbo.WN_AgreementProviderSignatures WITH (NOLOCK)
     WHERE AgreementId IN (SELECT Id FROM @Ids);
END;
GO

-- GetActiveLeaseTemplateByNameDbAsync: the newest active lease template of that name, with its author's name.
CREATE OR ALTER PROCEDURE dbo.WN_LeaseTemplates_GetActive
    @Name NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1
        t.Id,
        t.Name,
        t.ContentHtml,
        t.IsActive,
        t.CreatedAt,
        t.CreatedBy,
        ISNULL(u.Name, u.Email) AS CreatedByName
    FROM dbo.WN_LeaseTemplates t WITH (NOLOCK)
    LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = t.CreatedBy
    WHERE t.Name = @Name AND t.IsActive = 1
    ORDER BY t.Id DESC;
END;
GO

-- After: the 14 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_Agreements_GetByCustomer', N'WN_Invoices_GetMine', N'WN_Customers_GetTaxIds', N'WN_CustomerAttendants_GetActiveByCustomer',
               N'WN_BookingAttendants_GetCurrent', N'WN_BookingAttendants_FindCandidates', N'WN_Agreements_GetLocations',
               N'WN_Agreements_GetAwaitingSignature', N'WN_Agreements_GetReminderStats', N'WN_AgreementESignatures_GetLatest',
               N'WN_AgreementESignatures_GetStats', N'WN_AgreementProviderSignatures_GetByAgreement', N'WN_AgreementProviderSignatures_GetStats',
               N'WN_LeaseTemplates_GetActive')
ORDER BY name;
