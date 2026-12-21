-- =====================================================================================================================
-- SQLMOVE_15: batch 15 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- WorkNest.Infrastructure/Repositories/InvoiceContentRepository.cs (invoice wording per location, INVC_01) and
-- QuotationApprovalRepository.cs (quotation discount approval, QAPR_01). 14 new procedures, each doing what the C# does today:
--   Invoice content (dbo.WN_InvoiceContentVersions):
--   dbo.WN_InvoiceContent_GetLocations               <- GetLocationsAsync (locations 1, 2, 3 and every real location; has it any version)
--   dbo.WN_InvoiceContentVersions_GetByLocation      <- GetVersionsAsync
--   dbo.WN_InvoiceContentVersions_GetById            <- GetVersionAsync
--   dbo.WN_InvoiceContentVersions_GetByNo            <- GetVersionByNoAsync
--   dbo.WN_InvoiceContentVersions_GetPublished       <- GetPublishedAsync
--   dbo.WN_InvoiceContentVersions_EnsureSeed         <- EnsureSeedAsync (version 1, only for a location with none; returns the rows written)
--   dbo.WN_InvoiceContentVersions_SaveDraft          <- SaveDraftAsync (update the draft, else insert it: rule 5, UPDLOCK / HOLDLOCK)
--   dbo.WN_InvoiceContentVersions_DeleteDraft        <- DeleteDraftAsync (returns the rows deleted)
--   dbo.WN_InvoiceContentVersions_PublishDraft       <- PublishDraftAsync
--   dbo.WN_Locations_GetAddress                      <- GetLocationAddressAsync
--   Quotation approval:
--   dbo.WN_QuotationHistory_Insert                   <- AddHistoryAsync
--   dbo.WN_QuotationHistory_GetByQuotation           <- GetHistoryAsync
--   dbo.WN_Quotations_UpdateDiscount                 <- UpdateDiscountAsync (the quotation's discount and totals)
--   dbo.WN_QuotationDetails_SetDepositAmount         <- UpdateDiscountAsync (the deposit line follows the deposit)
-- Not moved (rule 8): InvoiceContentRepository.GetInvoiceRefAsync and StampInvoiceAsync (they name WN_Invoices.InvoiceContentVersionId,
--   a column INVC_01 adds; the C# turns error 207 into "not set up"), GetOneBillSwitchAsync / SetOneBillEnabledAsync and their column
--   check (the optional OneBill* columns of WN_Locations). QuotationApprovalRepository: IsSetUpAsync and every statement that names the
--   columns QAPR_01 adds to WN_Quotations (DiscountReason, ApprovalStatus, ApprovalManagerUserId, ApprovalSubmittedAt, ApprovalDecidedAt,
--   ApprovalDecidedByUserId, ApprovalNote, LastReminderAt): GetInfoAsync, SetDiscountReasonAsync, MarkNotSubmittedAsync, SubmitAsync,
--   DecideAsync, ListAsync, GetDueRemindersAsync, MarkRemindedAsync, CopyReasonToNewVersionAsync.
-- The content and history tables are INVC_01's and QAPR_01's; a procedure naming a table that is not there yet is still created and
-- raises 208 when it runs, which the C# already turns into "not set up". The two discount updates run inside the caller's transaction.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_15_invoice_content_quotation_approval.json.
--
-- RUN ORDER: after SQLMOVE_14, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 14 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- ---- Invoice content --------------------------------------------------------------------------------------------------
-- Known locations (1, 2, 3: Location 3 may have no WN_Locations row yet) plus every real location; HasContent = has any version row.
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContent_GetLocations
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ids.LocationId, l.Name AS LocationName,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_InvoiceContentVersions v WHERE v.LocationId = ids.LocationId) THEN 1 ELSE 0 END AS HasContent
      FROM (SELECT LocationId FROM (VALUES (1), (2), (3)) k(LocationId)
            UNION SELECT Id FROM dbo.WN_Locations) ids
      LEFT JOIN dbo.WN_Locations l ON l.Id = ids.LocationId
     ORDER BY ids.LocationId;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_GetByLocation
    @loc INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
      FROM dbo.WN_InvoiceContentVersions WHERE LocationId = @loc ORDER BY ISNULL(VersionNo, 2147483647), Id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_GetById
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
      FROM dbo.WN_InvoiceContentVersions WHERE Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_GetByNo
    @loc INT,
    @no INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
      FROM dbo.WN_InvoiceContentVersions WHERE LocationId = @loc AND VersionNo = @no;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_GetPublished
    @loc INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
      FROM dbo.WN_InvoiceContentVersions WHERE LocationId = @loc AND Status = 'Published';
END;
GO
-- Version 1, published, for a location that has no version yet. Returns the rows written to the caller (ExecuteNonQuery), so
-- SET NOCOUNT stays off. A seed made at the same moment by another call still fails on the unique index (the C# answers false).
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_EnsureSeed
    @loc INT,
    @json NVARCHAR(MAX),
    @by NVARCHAR(4000) = NULL
AS
BEGIN
    INSERT INTO dbo.WN_InvoiceContentVersions (LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, PublishedAt, PublishedBy)
    SELECT @loc, 1, 'Published', @json, DATEADD(HOUR, 5, SYSUTCDATETIME()), @by, DATEADD(HOUR, 5, SYSUTCDATETIME()), @by
     WHERE NOT EXISTS (SELECT 1 FROM dbo.WN_InvoiceContentVersions WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @loc);
END;
GO
-- The location's draft: updated when there is one, else inserted (rule 5: the UPDATE holds its range lock, so two saves at the same
-- moment run one after the other). Returns the draft.
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_SaveDraft
    @loc INT,
    @json NVARCHAR(MAX),
    @by NVARCHAR(4000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    UPDATE dbo.WN_InvoiceContentVersions WITH (UPDLOCK, HOLDLOCK) SET ContentJson = @json, UpdatedAt = DATEADD(HOUR, 5, SYSUTCDATETIME()), UpdatedBy = @by
     WHERE LocationId = @loc AND Status = 'Draft';
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_InvoiceContentVersions (LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy)
        VALUES (@loc, NULL, 'Draft', @json, DATEADD(HOUR, 5, SYSUTCDATETIME()), @by);
    COMMIT TRANSACTION;
    SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
      FROM dbo.WN_InvoiceContentVersions WHERE LocationId = @loc AND Status = 'Draft';
END;
GO
-- Returns the rows deleted to the caller (ExecuteNonQuery), so SET NOCOUNT stays off.
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_DeleteDraft
    @loc INT
AS
BEGIN
    DELETE FROM dbo.WN_InvoiceContentVersions WHERE LocationId = @loc AND Status = 'Draft';
END;
GO
-- The draft becomes the next published version and the published one is superseded. No draft: no rows.
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceContentVersions_PublishDraft
    @loc INT,
    @by NVARCHAR(4000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    DECLARE @draft INT = (SELECT Id FROM dbo.WN_InvoiceContentVersions WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @loc AND Status = 'Draft');
    IF @draft IS NULL
    BEGIN
        ROLLBACK TRANSACTION;
        SELECT CAST(NULL AS INT) AS Id WHERE 1 = 0;
    END
    ELSE
    BEGIN
        DECLARE @next INT = ISNULL((SELECT MAX(VersionNo) FROM dbo.WN_InvoiceContentVersions WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @loc), 0) + 1;
        DECLARE @now DATETIME2(0) = DATEADD(HOUR, 5, SYSUTCDATETIME());
        UPDATE dbo.WN_InvoiceContentVersions SET Status = 'Superseded' WHERE LocationId = @loc AND Status = 'Published';
        UPDATE dbo.WN_InvoiceContentVersions SET Status = 'Published', VersionNo = @next, PublishedAt = @now, PublishedBy = @by WHERE Id = @draft;
        COMMIT TRANSACTION;
        SELECT Id, LocationId, VersionNo, Status, ContentJson, CreatedAt, CreatedBy, UpdatedAt, UpdatedBy, PublishedAt, PublishedBy
          FROM dbo.WN_InvoiceContentVersions WHERE Id = @draft;
    END
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Locations_GetAddress
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Address FROM dbo.WN_Locations WHERE Id = @id;
END;
GO
-- ---- Quotation approval -----------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_QuotationHistory_Insert
    @Q INT,
    @At DATETIME2,
    @By INT = NULL,
    @ByName NVARCHAR(200) = NULL,
    @Action VARCHAR(30),
    @From NVARCHAR(100) = NULL,
    @To NVARCHAR(100) = NULL,
    @Note NVARCHAR(1000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationHistory (QuotationId, At, ByUserId, ByName, Action, FromDiscount, ToDiscount, Note)
    VALUES (@Q, @At, @By, @ByName, @Action, @From, @To, @Note);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_QuotationHistory_GetByQuotation
    @Q INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT At, ByName, Action, FromDiscount, ToDiscount, Note FROM dbo.WN_QuotationHistory WITH (NOLOCK)
    WHERE QuotationId = @Q ORDER BY At, Id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_UpdateDiscount
    @T NVARCHAR(20),
    @P DECIMAL(5,2),
    @A DECIMAL(18,2),
    @Total DECIMAL(18,2),
    @Dep DECIMAL(18,2),
    @By INT = NULL,
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET DiscountType = @T, DiscountPercentage = @P, DiscountAmount = @A,
           TotalAmount = @Total, SecurityDeposit = @Dep, UpdatedDate = SYSUTCDATETIME(), UpdatedById = @By WHERE Id = @Id;
END;
GO
-- The quotation's deposit line follows the deposit (a quotation without one has no such line).
CREATE OR ALTER PROCEDURE dbo.WN_QuotationDetails_SetDepositAmount
    @Dep DECIMAL(18,2),
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_QuotationDetails SET Amount = @Dep, UnitPrice = ROUND(@Dep / NULLIF(Quantity, 0), 2)
    WHERE QuotationId = @Id AND FeeType = 'SecurityDeposit';
END;
GO
