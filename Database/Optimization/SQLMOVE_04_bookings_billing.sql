-- =====================================================================================================================
-- SQLMOVE_04: batch 4 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- booking, billing, contact and tax reads of DbRepository.cs. 8 new procedures, each holding the SQL text the C# sends
-- today, unchanged in meaning:
--   dbo.WN_HIK_AccessSuspensions_GetOpenByBookings  <- GetOpenAccessSuspensionsDbAsync   (@BookingIds "1,2,3")
--   dbo.WN_Bookings_GetSummaryRow                   <- GetBookingSummaryRowDbAsync       (dbo.WN_vw_BookingSummary)
--   dbo.WN_Invoices_GetOldestOpenByBooking          <- GetBookingOpenInvoiceDbAsync
--   dbo.WN_SpaceConfig_GetPriceForSpace             <- GetSpaceConfigPriceAsync
--   dbo.WN_BookingDetails_GetIdsByBooking           <- GetBookingDetailIdsForBookingDbAsync
--   dbo.WN_AccessStatus_GetExport                   <- GetAccessStatusExportDbAsync      (dbo.WN_vw_AccessStatusExport)
--   dbo.WN_ContactFeedback_GetLatest                <- GetLatestContactFeedbackAsync     (@ContactIds "1,2,3")
--   dbo.WN_Tax_GetSupportRate                       <- GetSupportTaxRateAsync
-- Not moved (plan, phase 4, rule 8: their SQL depends on an "is the script installed" check, or they catch "column missing",
-- which would make CREATE PROCEDURE fail on a database without the column):
--   GetPendingBookingsWithPaidFirstInvoiceDbAsync (combined invoice view), GetBookingCancelCheckDbAsync and
--   GetBookingPaidAmountsDbAsync (BookingPaidApplyAsync), GetBookingWhtAsync (WhtIdColumnAsync), GetBookingDetailSummaryDbAsync
--   (room column), GetQuotationSendWhtInvoiceAsync (catches 207), GetDueContactFollowUpsAsync (branch / category columns),
--   GetInvoiceRevertStateDbAsync (catches 207 / 208 / 2812).
-- A missing table (WN_HIK_BookingAccessSuspensions, WN_ContactFeedback) still raises error 208 when the procedure runs, so the
-- C# fallbacks that catch 208 keep working.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_04_bookings_billing.json.
--
-- RUN ORDER: after SQLMOVE_03, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 8 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- GetOpenAccessSuspensionsDbAsync: door suspensions in force (not resolved, no temporary access running today), newest first.
-- Same "in force" rule as WN_HIK_AccessSuspension_Run step 3. @BookingIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_HIK_AccessSuspensions_GetOpenByBookings
    @BookingIds VARCHAR(MAX),
    @Today      DATE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@BookingIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT s.BookingId, s.InvoiceId, i.InvoiceNumber, i.DueOn, s.SuspendedAt
      FROM dbo.WN_HIK_BookingAccessSuspensions s WITH (NOLOCK)
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId
     WHERE s.ResolvedAt IS NULL
       AND (s.OverrideUntil IS NULL OR s.OverrideUntil < @Today)
       AND s.BookingId IN (SELECT Id FROM @Ids)
     ORDER BY s.Id DESC;
END;
GO

-- GetBookingSummaryRowDbAsync: the booking's row of dbo.WN_vw_BookingSummary.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetSummaryRow
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT v.* FROM dbo.WN_vw_BookingSummary v WITH (NOLOCK) WHERE v.BookingId = @Id;
END;
GO

-- GetBookingOpenInvoiceDbAsync: the booking's oldest open invoice (paid first) and its net due: GrandTotal less WHT (WHTAmount,
-- or WHTRate% of a type 6 invoice without it) less what is paid. 40 = deleted, 86 = cancelled.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetOldestOpenByBooking
    @BookingId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 i.Id, i.InvoiceNumber, i.DueOn,
           ROUND(ISNULL(i.GrandTotal, 0), 2)
           - CASE WHEN ISNULL(i.WHTAmount, 0) > 0 THEN ROUND(i.WHTAmount, 2)
                  WHEN i.InvoiceTypeId = 6 THEN ROUND(ROUND(ISNULL(i.GrandTotal, 0), 2) * (ISNULL(i.WHTRate, 0) / 100.0), 2)
                  ELSE 0 END
           - ISNULL(i.PaidTotal, 0) AS AmountDue
    FROM dbo.WN_Invoices i WITH (NOLOCK)
    WHERE i.BookingId = @BookingId
      AND ISNULL(i.StatusId, 0) NOT IN (40, 86)
      AND ISNULL(NULLIF(i.ApprovalStatus, ''), 'Approved') = 'Approved'
      AND ROUND(ISNULL(i.GrandTotal, 0), 2)
          - CASE WHEN ISNULL(i.WHTAmount, 0) > 0 THEN ROUND(i.WHTAmount, 2)
                 WHEN i.InvoiceTypeId = 6 THEN ROUND(ROUND(ISNULL(i.GrandTotal, 0), 2) * (ISNULL(i.WHTRate, 0) / 100.0), 2)
                 ELSE 0 END
          - ISNULL(i.PaidTotal, 0) >= 1
    ORDER BY i.Id;
END;
GO

-- GetSpaceConfigPriceAsync: the price row WN_Bookings_Insert charges from (PRC_02): the space's location + space type, else a
-- space type of the same category at that location.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceConfig_GetPriceForSpace
    @SpaceId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 pc.PricePerHour, pc.PricePerDay, pc.PricePerMonth, pc.SecurityDeposit
    FROM dbo.WN_SpaceConfig pc WITH (NOLOCK)
    JOIN dbo.WN_Spaces      s   WITH (NOLOCK) ON s.Id   = @SpaceId
    JOIN dbo.WN_SpaceTypes  st  WITH (NOLOCK) ON st.Id  = s.SpaceTypeId
    LEFT JOIN dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id = pc.SpaceTypeId
    WHERE pc.LocationId = s.LocationId AND pc.Status = 1
      AND (pc.SpaceTypeId = s.SpaceTypeId OR pst.CategoryId = st.CategoryId)
    ORDER BY CASE WHEN pc.SpaceTypeId = s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC;
END;
GO

-- GetBookingDetailIdsForBookingDbAsync: the booking's lines.
CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_GetIdsByBooking
    @BookingId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT bd.Id
    FROM dbo.WN_BookingDetails bd WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
    WHERE b.Id = @BookingId;
END;
GO

-- GetAccessStatusExportDbAsync: the door-access export (dbo.WN_vw_AccessStatusExport).
CREATE OR ALTER PROCEDURE dbo.WN_AccessStatus_GetExport
AS
BEGIN
    SET NOCOUNT ON;
    SELECT PersonGuid, Name, Phone, Email, IsEnabled, BookingDetailId, CustomerId FROM dbo.WN_vw_AccessStatusExport;
END;
GO

-- GetLatestContactFeedbackAsync: the newest feedback of each inquiry. @ContactIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_ContactFeedback_GetLatest
    @ContactIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@ContactIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT f.ContactId, f.Outcome, f.Reason, f.FollowUpOn, f.QuotationId, f.CreatedOn
    FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY ContactId ORDER BY Id DESC) AS rn
          FROM dbo.WN_ContactFeedback WITH (NOLOCK)
          WHERE ContactId IN (SELECT Id FROM @Ids)) f
    WHERE f.rn = 1;
END;
GO

-- GetSupportTaxRateAsync: the support-service tax rate (charge type 4) of the space's / location's province (default 4).
CREATE OR ALTER PROCEDURE dbo.WN_Tax_GetSupportRate
    @LocationId INT = NULL,
    @SpaceId    INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @ProvinceId INT = 4;
    IF @SpaceId IS NOT NULL
    BEGIN
        SELECT @ProvinceId = loc.ProvinceId
        FROM dbo.WN_Spaces s
        JOIN dbo.WN_Locations loc ON loc.Id = s.LocationId
        WHERE s.Id = @SpaceId;
    END
    ELSE IF @LocationId IS NOT NULL
    BEGIN
        SELECT @ProvinceId = loc.ProvinceId
        FROM dbo.WN_Locations loc
        WHERE loc.Id = @LocationId;
    END

    IF @ProvinceId IS NULL SET @ProvinceId = 4;

    DECLARE @TaxApplicable BIT = 1;
    SELECT TOP 1 @TaxApplicable = pct.TaxApplicable
    FROM dbo.WN_ProvinceChargeTypeTax pct
    WHERE pct.ProvinceId = @ProvinceId AND pct.ChargeTypeId = 4;

    DECLARE @TaxPercentage DECIMAL(18,2) = 0.00;
    IF @TaxApplicable = 1
    BEGIN
        SELECT TOP 1 @TaxPercentage = ISNULL(t.TaxPercentage, 0.00)
        FROM dbo.WN_Tax t
        WHERE t.ProvinceId = @ProvinceId
          AND (t.StartDate IS NULL OR t.StartDate <= CAST(GETDATE() AS DATE))
          AND (t.EndDate IS NULL OR t.EndDate >= CAST(GETDATE() AS DATE))
        ORDER BY t.Id DESC;
    END

    SELECT ISNULL(@TaxPercentage, 0.00) AS TaxPercentage, ISNULL(@TaxApplicable, 1) AS TaxApplicable;
END;
GO

-- After: the 8 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_HIK_AccessSuspensions_GetOpenByBookings', N'WN_Bookings_GetSummaryRow', N'WN_Invoices_GetOldestOpenByBooking',
               N'WN_SpaceConfig_GetPriceForSpace', N'WN_BookingDetails_GetIdsByBooking', N'WN_AccessStatus_GetExport',
               N'WN_ContactFeedback_GetLatest', N'WN_Tax_GetSupportRate')
ORDER BY name;
