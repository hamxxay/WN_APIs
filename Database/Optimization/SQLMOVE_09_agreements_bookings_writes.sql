-- =====================================================================================================================
-- SQLMOVE_09: batch 9 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- agreement, booking, space-config, contact and sidebar writes of DbRepository.cs. 13 new procedures, each doing what the
-- C# does today:
--   dbo.WN_Agreements_SetStatus                          <- SetAgreementStatusDbAsync (agreements without a booking only)
--   dbo.WN_Agreements_ApplySignedDate                    <- ApplyAgreementSignedDateDbAsync (agreement, booking and challan dates)
--   dbo.WN_SpaceConfig_Deactivate                        <- DeleteSpaceConfigV2Async
--   dbo.WN_SpaceConfig_FindActiveId                      <- GenerateSpaceInventoryAsync (find the config)
--   dbo.WN_SpaceConfig_GetGenerateInfo                   <- GenerateSpaceInventoryAsync (read the config)
--   dbo.WN_Spaces_FillActiveDefaults                     <- GenerateSpaceInventoryAsync (after WN_SpaceConfig_GenerateSpaces)
--   dbo.WN_ContactFeedback_Insert                        <- InsertContactFeedbackAsync
--   dbo.WN_NAV_BadgeReads_EnsureTable                    <- SaveNavBadgeReadsDbAsync (creates the table once)
--   dbo.WN_NAV_BadgeReads_Save                           <- SaveNavBadgeReadsDbAsync (update, else insert; one call per route)
--   dbo.WN_AgreementESignatures_Insert                   <- InsertAgreementESignatureDbAsync
--   dbo.WN_AgreementProviderSignatures_Insert            <- InsertAgreementProviderSignatureDbAsync
--   dbo.WN_LeaseTemplates_PublishVersion                 <- PublishLeaseTemplateDbAsync
--   dbo.WN_Payments_EnsureBookingChallanRecord           <- InsertBookingAsync (the pending challan record after the booking:
--                                                           its 3 reads, the "none yet and amount above 0" check and the insert)
-- Existing procedures checked and not reused (plan, phase 4, rule 2): WN_SpaceConfig_Delete stamps GETDATE(), the C# GETUTCDATE();
--   WN_LeaseTemplates_Publish stamps SYSDATETIME(), the C# SYSUTCDATETIME(), and cuts the name to 100 characters (column: 200).
-- Not moved (rule 8: a column chosen by an "is it there" check, WhtIdColumnAsync / COL_LENGTH): InsertQuotationAsync (the
--   update after WN_Quotations_Insert), ConvertQuotationToBookingAsync (ConvertSyncSql and the deposit update), InsertBookingAsync
--   (the update after WN_Bookings_Insert, with the offer cut in the same transaction), MarkAgreementEmailHeldDbAsync,
--   SetBookingWhtAsync.
-- Not moved: GenerateBookingMeetingRoomEntitlementsIfPrivateAsync. Its SQL names WN_Spaces.SpaceTypeIdInt, WN_Spaces.CategoryCode
--   and WN_SpaceTypes.DisplayName, which SAC400 does not have, so CREATE PROCEDURE fails here; today the call fails with
--   "Invalid column name" and QuotationService swallows it (no entitlements are made on conversion). Left for a decision.
-- WN_NAV_BadgeReads_EnsureTable runs CREATE TABLE: before the API login is limited to EXECUTE (plan, phase 4 end), the table
--   must exist on live, or the procedure needs EXECUTE AS OWNER. Today the login is db_owner, so nothing changes.
-- A missing table (WN_ContactFeedback, WN_AgreementESignatures) still raises error 208 when the procedure runs, so the C#
-- fallbacks that catch 208 keep working; a second provider signature still fails with 2601 / 2627.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_09_agreements_bookings_writes.json.
--
-- RUN ORDER: after SQLMOVE_08, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 13 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- Status (and the signed date, when given) of an agreement that has no booking yet.
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_SetStatus
    @Id INT,
    @Status NVARCHAR(50),
    @Signed DATETIME2 = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Agreements
       SET Status = @Status, SignedDate = COALESCE(@Signed, SignedDate)
     WHERE Id = @Id AND BookingId IS NULL;
END;
GO
-- The agreement's signed date; with a booking, the booking is dated on it and its challan is valid 7 days from it.
CREATE OR ALTER PROCEDURE dbo.WN_Agreements_ApplySignedDate
    @AgreementId INT,
    @BookingId INT = NULL,
    @Signed DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Agreements SET SignedDate = @Signed WHERE Id = @AgreementId;
    IF @BookingId IS NOT NULL
    BEGIN
        UPDATE dbo.WN_Bookings
           SET BookingDate = @Signed, TransactionDate = @Signed, ValidityDate = DATEADD(DAY, 7, @Signed)
         WHERE Id = @BookingId;
        UPDATE dbo.WN_Challans
           SET IssuedOn = @Signed, ValidUntil = DATEADD(DAY, 7, @Signed)
         WHERE BookingId = @BookingId;
    END
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_SpaceConfig_Deactivate
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_SpaceConfig SET Status = 0, UpdatedOn = GETUTCDATE() WHERE Id = @Id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_SpaceConfig_FindActiveId
    @L INT,
    @ST INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id FROM dbo.WN_SpaceConfig WHERE LocationId=@L AND SpaceTypeId=@ST AND Status=1;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_SpaceConfig_GetGenerateInfo
    @ConfigId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT sc.MinCode, sc.TotalSpaces, sc.LocationId, sc.SpaceTypeId FROM dbo.WN_SpaceConfig sc WHERE sc.Id = @ConfigId AND sc.Status = 1;
END;
GO
-- Rooms of a location and space type without an active flag or status get 1 (after WN_SpaceConfig_GenerateSpaces).
CREATE OR ALTER PROCEDURE dbo.WN_Spaces_FillActiveDefaults
    @LocationId INT,
    @SpaceTypeId INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s SET     IsActive = ISNULL(s.IsActive, 1),    Status   = ISNULL(s.Status, 1) FROM dbo.WN_Spaces s WHERE s.LocationId = @LocationId AND s.SpaceTypeId = @SpaceTypeId;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_ContactFeedback_Insert
    @ContactId INT,
    @Outcome NVARCHAR(MAX),
    @Reason NVARCHAR(MAX) = NULL,
    @FollowUpOn DATE = NULL,
    @QuotationId INT = NULL,
    @CreatedById INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_ContactFeedback (ContactId, Outcome, Reason, FollowUpOn, QuotationId, CreatedById)
    VALUES (@ContactId, @Outcome, @Reason, @FollowUpOn, @QuotationId, @CreatedById);
END;
GO
-- Creates the sidebar read-marks table the first time it is needed (see the note at the top about the EXECUTE-only login).
CREATE OR ALTER PROCEDURE dbo.WN_NAV_BadgeReads_EnsureTable
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID(N'dbo.WN_NAV_BadgeReads', N'U') IS NULL
    BEGIN
        CREATE TABLE dbo.WN_NAV_BadgeReads (
            UserEmail NVARCHAR(200) NOT NULL,
            RouteKey NVARCHAR(100) NOT NULL,
            ReadItems NVARCHAR(MAX) NULL,
            ReadAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
            CONSTRAINT PK_WN_NAV_BadgeReads PRIMARY KEY CLUSTERED (UserEmail, RouteKey)
        );
    END
END;
GO
-- The items of one sidebar route the user marked as read (update, else insert).
CREATE OR ALTER PROCEDURE dbo.WN_NAV_BadgeReads_Save
    @Email NVARCHAR(200),
    @Route NVARCHAR(100),
    @Items NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_NAV_BadgeReads WITH (UPDLOCK, HOLDLOCK) SET ReadItems = @Items, ReadAt = SYSUTCDATETIME()
     WHERE UserEmail = @Email AND RouteKey = @Route;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_NAV_BadgeReads (UserEmail, RouteKey, ReadItems, ReadAt)
        VALUES (@Email, @Route, @Items, SYSUTCDATETIME());
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_AgreementESignatures_Insert
    @AgreementId INT,
    @SignerName NVARCHAR(100),
    @SignerEmail NVARCHAR(256) = NULL,
    @SignedAt DATETIME2,
    @IpAddress NVARCHAR(64) = NULL,
    @UserAgent NVARCHAR(400) = NULL,
    @DocumentSha256 CHAR(64),
    @SignatureImage VARBINARY(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_AgreementESignatures
        (AgreementId, SignerName, SignerEmail, SignedAt, IpAddress, UserAgent, DocumentSha256, SignatureImage)
    VALUES (@AgreementId, @SignerName, @SignerEmail, @SignedAt, @IpAddress, @UserAgent, @DocumentSha256, @SignatureImage);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_AgreementProviderSignatures_Insert
    @AgreementId INT,
    @UserId INT = NULL,
    @SignerName NVARCHAR(200) = NULL,
    @SignedAt DATETIME2,
    @IpAddress NVARCHAR(64) = NULL,
    @SignatureImage VARBINARY(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_AgreementProviderSignatures (AgreementId, SignedByUserId, SignerName, SignedAt, IpAddress, SignatureImage)
    VALUES (@AgreementId, @UserId, @SignerName, @SignedAt, @IpAddress, @SignatureImage);
END;
GO
-- A new active version of a lease template; the older active versions of that name are switched off. Returns the new row.
CREATE OR ALTER PROCEDURE dbo.WN_LeaseTemplates_PublishVersion
    @Name NVARCHAR(MAX),
    @ContentHtml NVARCHAR(MAX),
    @CreatedBy INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRANSACTION;
    BEGIN TRY
        UPDATE dbo.WN_LeaseTemplates
        SET IsActive = 0
        WHERE Name = @Name AND IsActive = 1;

        INSERT INTO dbo.WN_LeaseTemplates (
            Name, ContentHtml, IsActive, CreatedAt, CreatedBy
        )
        OUTPUT
            INSERTED.Id,
            INSERTED.Name,
            INSERTED.ContentHtml,
            INSERTED.IsActive,
            INSERTED.CreatedAt,
            INSERTED.CreatedBy
        VALUES (
            @Name, @ContentHtml, 1, SYSUTCDATETIME(), @CreatedBy
        );

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO
-- The pending challan record of a new booking (the Payments list), when the booking has none yet and its total is above 0.
-- @Ref = the challan number (NULL when the booking has none): matched as given, stored as 'WN-BK-<booking id>' when NULL.
CREATE OR ALTER PROCEDURE dbo.WN_Payments_EnsureBookingChallanRecord
    @BID INT,
    @Ref NVARCHAR(MAX) = NULL,
    @UID INT,
    @EXP DATETIME,
    @CBY INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @AMT DECIMAL(18, 2) = ISNULL((SELECT TotalAmount FROM dbo.WN_Bookings WHERE Id = @BID), 0);
    DECLARE @Existing INT = (SELECT COUNT(1) FROM dbo.WN_Payments WHERE (BookingIdInt = @BID OR TransactionRef = @Ref));

    IF @Existing = 0 AND @AMT > 0
    BEGIN
        DECLARE @INV INT = (SELECT TOP 1 Id FROM dbo.WN_Invoices WHERE BookingId = @BID ORDER BY Id DESC);
        DECLARE @StoredRef NVARCHAR(MAX) = COALESCE(@Ref, N'WN-BK-' + CAST(@BID AS NVARCHAR(12)));

        INSERT INTO dbo.WN_Payments (
            IdGUID, Amount, TransactionRef, InvoiceId, PaymentMethodId, CurrencyCode, GatewayRef,
            StatusId, ExpiresOn, CreatedById, CreatedOn, UserIdInt, BookingIdInt
        ) VALUES (
            NEWID(), @AMT, @StoredRef, @INV, 1, 'PKR', @StoredRef,
            1, @EXP, @CBY, SYSDATETIME(), @UID, @BID
        );
    END
END;
GO

-- After: the 13 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_Agreements_SetStatus', N'WN_Agreements_ApplySignedDate', N'WN_SpaceConfig_Deactivate', N'WN_SpaceConfig_FindActiveId',
               N'WN_SpaceConfig_GetGenerateInfo', N'WN_Spaces_FillActiveDefaults', N'WN_ContactFeedback_Insert',
               N'WN_NAV_BadgeReads_EnsureTable', N'WN_NAV_BadgeReads_Save', N'WN_AgreementESignatures_Insert',
               N'WN_AgreementProviderSignatures_Insert', N'WN_LeaseTemplates_PublishVersion',
               N'WN_Payments_EnsureBookingChallanRecord')
ORDER BY name;
