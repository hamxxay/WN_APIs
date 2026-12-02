-- =====================================================================================================================
-- WN_PartnerOffers_Seed_MOU: the 9 MOU partner offers (run AFTER WN_PartnerOffers_Setup.sql).
--
-- WHAT THIS SCRIPT DOES, in plain words
--   Adds the partner offers below through dbo.WN_PartnerOffers_Insert (the same procedure the CMS uses), as a super admin.
--   A partner whose company name is already in dbo.WN_PartnerOffers is skipped, so it is SAFE TO RUN AGAIN.
--   GritFit Fitness is only for customers of the WorkNest location named 'I-8' (found by name, not by id); every other
--   offer is for all locations. No end dates. Logos are NOT set here: upload them in the CMS (Partner Offers > Edit).
--
-- BEFORE YOU RUN
--   * Run Database/PartnerOffers/WN_PartnerOffers_Setup.sql first.
--   * Optional: put your own super admin email in @AuditEmail below (it is recorded as the creator in WN_AuditLog).
--     Left NULL, the first active super admin is used.
--   * Runs in one transaction: either every missing offer is added or nothing is.
-- =====================================================================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @AuditEmail NVARCHAR(256) = NULL;   -- e.g. N'you@worknest.pk'

IF OBJECT_ID(N'dbo.WN_PartnerOffers_Insert', N'P') IS NULL
    THROW 50030, N'WN_PartnerOffers_Seed_MOU: run WN_PartnerOffers_Setup.sql first. Nothing was changed.', 1;

IF @AuditEmail IS NULL
    SELECT TOP 1 @AuditEmail = Email FROM dbo.WN_Users WHERE RoleId = 1 AND IsActive = 1 AND Email IS NOT NULL ORDER BY Id;
IF @AuditEmail IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Users WHERE Email = @AuditEmail AND RoleId = 1)
    THROW 50031, N'WN_PartnerOffers_Seed_MOU: no super admin found for @AuditEmail. Nothing was changed.', 1;

DECLARE @I8Id INT = (SELECT TOP 1 Id FROM dbo.WN_Locations WHERE LTRIM(RTRIM(CAST(Name AS NVARCHAR(200)))) = N'I-8' ORDER BY Id);
IF @I8Id IS NULL
    THROW 50032, N'WN_PartnerOffers_Seed_MOU: no location named ''I-8'' (needed for GritFit Fitness). Nothing was changed.', 1;

DECLARE @Claim NVARCHAR(400) = N'Show your WorkNest membership card before paying.';

-- The offers, in the order customers see them. ValidAt = where the partner honours it (shown on the card).
-- I8Only = 1: only customers of WorkNest I-8 see it.
DECLARE @Seed TABLE (Seq INT PRIMARY KEY, CompanyName NVARCHAR(150), DiscountTag NVARCHAR(50), ShortDescription NVARCHAR(300),
                     FullDetails NVARCHAR(MAX), HowToClaim NVARCHAR(MAX), ValidAt NVARCHAR(150), I8Only BIT);
INSERT @Seed VALUES
 (1, N'Second Cup Coffee Company', N'15% OFF', N'15% off at Second Cup Coffee Company.', N'WorkNest members get 15% off at Second Cup Coffee Company.', @Claim, N'I-8 outlet', 0),
 (2, N'House of Shawaya',          N'15% OFF', N'15% off at House of Shawaya.',          N'WorkNest members get 15% off at House of Shawaya.', @Claim, N'I-8 outlet', 0),
 (3, N'GritFit Fitness',           N'15% OFF', N'15% off the GritFit Fitness monthly rolling membership.', N'WorkNest members get 15% off the GritFit Fitness monthly rolling membership.',
     N'Show your WorkNest membership card when you sign up or renew your monthly membership.', NULL, 1),
 (4, N'Ottoman',                   N'20% OFF', N'20% off at Ottoman.',                   N'WorkNest members get 20% off at Ottoman.', @Claim, N'I-8 outlet', 0),
 (5, N'Wild Wings',                N'10% OFF', N'10% off at Wild Wings.',                N'WorkNest members get 10% off at Wild Wings.', @Claim, N'I-8 outlet', 0),
 (6, N'14th Street Pizza',         N'20% OFF', N'20% off at 14th Street Pizza.',         N'WorkNest members get 20% off at 14th Street Pizza.', @Claim, N'I-8 outlet', 0),
 (7, N'Lambster',                  N'10% OFF', N'10% off at Lambster.',                  N'WorkNest members get 10% off at Lambster.', @Claim, N'I-8 outlet', 0),
 (8, N'HeatBox Pizza',             N'15% OFF', N'15% off at HeatBox Pizza.',             N'WorkNest members get 15% off at HeatBox Pizza.', @Claim, N'All branches', 0),
 (9, N'HBK',                       N'Up to 10% OFF', N'Up to 10% off at HBK.',           N'WorkNest members get up to 10% off at HBK.', @Claim, N'I-8 outlet', 0);

DECLARE @None dbo.WN_PartnerOfferLocationIdList;
DECLARE @I8 dbo.WN_PartnerOfferLocationIdList; INSERT @I8 VALUES (@I8Id);
DECLARE @NewIds TABLE (Id INT);
DECLARE @Seq INT = 0, @Company NVARCHAR(150), @Tag NVARCHAR(50), @Short NVARCHAR(300), @Full NVARCHAR(MAX), @HowTo NVARCHAR(MAX), @ValidAt NVARCHAR(150), @I8Only BIT;
DECLARE @Added INT = 0, @Skipped INT = 0;

BEGIN TRY
    BEGIN TRANSACTION;

    WHILE 1 = 1
    BEGIN
        SELECT TOP 1 @Seq = Seq, @Company = CompanyName, @Tag = DiscountTag, @Short = ShortDescription, @Full = FullDetails,
                     @HowTo = HowToClaim, @ValidAt = ValidAt, @I8Only = I8Only
        FROM @Seed WHERE Seq > @Seq ORDER BY Seq;
        IF @@ROWCOUNT = 0 BREAK;

        IF EXISTS (SELECT 1 FROM dbo.WN_PartnerOffers WHERE CompanyName = @Company)
        BEGIN
            SET @Skipped += 1;
            PRINT N'Skipped (already there): ' + @Company;
            CONTINUE;
        END

        IF @I8Only = 1
            INSERT @NewIds EXEC dbo.WN_PartnerOffers_Insert @CompanyName = @Company, @DiscountTag = @Tag, @ShortDescription = @Short,
                 @FullDetails = @Full, @HowToClaim = @HowTo, @ValidAt = @ValidAt, @AppliesToAllLocations = 0, @Locations = @I8,
                 @UserRole = N'super_admin', @UserLocationIds = @None, @UserEmail = @AuditEmail;
        ELSE
            INSERT @NewIds EXEC dbo.WN_PartnerOffers_Insert @CompanyName = @Company, @DiscountTag = @Tag, @ShortDescription = @Short,
                 @FullDetails = @Full, @HowToClaim = @HowTo, @ValidAt = @ValidAt, @AppliesToAllLocations = 1, @Locations = @None,
                 @UserRole = N'super_admin', @UserLocationIds = @None, @UserEmail = @AuditEmail;

        SET @Added += 1;
        PRINT N'Added: ' + @Company;
    END

    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH

PRINT CONCAT(N'WN_PartnerOffers_Seed_MOU: ', @Added, N' added, ', @Skipped, N' skipped.');

-- What customers will see, in order.
SELECT o.Id, o.DisplayOrder, o.CompanyName, o.DiscountTag, o.ValidAt, o.IsActive,
       CASE WHEN o.AppliesToAllLocations = 1 THEN N'All locations'
            ELSE (SELECT STRING_AGG(CAST(l.Name AS NVARCHAR(200)), N', ') FROM dbo.WN_PartnerOfferLocations pl JOIN dbo.WN_Locations l ON l.Id = pl.LocationId WHERE pl.OfferId = o.Id) END AS Locations,
       CASE WHEN o.ImagePath IS NULL THEN N'(upload in CMS)' ELSE o.ImagePath END AS Logo
FROM dbo.WN_PartnerOffers o
ORDER BY o.DisplayOrder, o.Id;
