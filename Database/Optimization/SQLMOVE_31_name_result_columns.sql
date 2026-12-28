-- =====================================================================================================================
-- SQLMOVE_31: names for the unnamed result columns of five SQLMOVE procedures. Entity Framework's "Update Model from Database"
-- (SACModel.edmx) stopped on them with "Identifier is null or empty!". Only column names change: same columns, order, types and rows.
-- The API reads these results by position, so it needs no change.
--   dbo.WN_BillingSettings_Set, dbo.WN_BookingSchedule_GetRowsForOfferRemoval, dbo.WN_BookingRoomSchedule_GetRowsForOfferRemoval,
--   dbo.WN_Bookings_GetRooms (its second Id is now BookingDetailId), dbo.WN_Combine_GetSettings
-- Not here: dbo.WN_Invoices_GetHeaderTotals had the same problem and was changed by hand on SAC400 (28 Dec 2026).
-- BEFORE YOU RUN: test database (SAC400) first. Live: after SQLMOVE_01..30 (LIVE_2026-12-21_from_18_Dec.txt).
-- Safe to run again (CREATE OR ALTER).
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BillingSettings_Set
    @Key NVARCHAR(100),
    @Value NVARCHAR(MAX),
    @UserId INT = NULL,
    @UserEmail NVARCHAR(512) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRAN;
    DECLARE @old TABLE (SettingKey NVARCHAR(100), SettingValue NVARCHAR(MAX), Description NVARCHAR(MAX), UpdatedOn DATETIME2);
    UPDATE dbo.WN_BillingSettings SET SettingValue = @Value, UpdatedOn = SYSDATETIME()
        OUTPUT deleted.SettingKey, deleted.SettingValue, deleted.Description, deleted.UpdatedOn INTO @old
        WHERE SettingKey = @Key;
    IF EXISTS (SELECT 1 FROM @old)
        INSERT INTO dbo.WN_AuditLog (EntityName, RecordId, Operation, OldValues, NewValues, ErrorMessage, ErrorSeverity, StackTrace,
                                     ChangedByUserId, ChangedByUserEmail, ChangedAt, SourceApp)
        SELECT N'WN_BillingSettings', @Key, 'U',
               (SELECT o.SettingKey, o.SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
               (SELECT @Key AS SettingKey, @Value AS SettingValue FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
               NULL, NULL, NULL, ISNULL(@UserId, -1), @UserEmail, SYSUTCDATETIME(), N'WorkNest.API'
        FROM @old o;
    COMMIT;
    SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM @old) THEN 1 ELSE 0 END AS INT) AS Found, (SELECT TOP 1 SettingValue FROM @old) AS OldValue;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_GetRowsForOfferRemoval
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT RowNo, MonthlyRent, DiscountType, DiscountValue, Tax, ISNULL(SecurityDeposit, 0) AS SecurityDeposit FROM dbo.WN_BookingSchedule WHERE BookingId = @b ORDER BY RowNo;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetRowsForOfferRemoval
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingDetailId, RowNo, MonthlyRent, DiscountType, DiscountValue, Tax, ISNULL(SecurityDeposit, 0) AS SecurityDeposit FROM dbo.WN_BookingRoomSchedule
    WHERE BookingId = @b ORDER BY BookingDetailId, RowNo;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetRooms
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT b.Id, b.DiscountMode, b.DiscountPercent, d.Id AS BookingDetailId, d.SpaceId, COALESCE(s.Name, d.SpaceName) AS SpaceName, COALESCE(s.Code, d.SpaceCode) AS SpaceCode, d.Seats, d.MonthlyRent,
                        d.DiscountType, d.DiscountValue, d.RoomStatus, d.RoomEndDate
                    FROM dbo.WN_Bookings b WITH (NOLOCK)
                    JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.BookingGuid = b.IdGUID
                    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = d.SpaceId
                    WHERE b.Id IN (SELECT Id FROM @L) AND b.DiscountMode IS NOT NULL AND d.SpaceId IS NOT NULL AND ISNULL(d.IsDeleted, 0) = 0
                    ORDER BY b.Id, d.Id
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Combine_GetSettings
    @Code NVARCHAR(50) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT (SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BillingSettings WITH (NOLOCK)
                    WHERE SettingKey = N'CombineInvoices' AND LOWER(LTRIM(RTRIM(SettingValue))) IN (N'true', N'1')) THEN 1 ELSE 0 END) AS CombineInvoices,
           CASE WHEN NULLIF(@Code, N'') IS NULL THEN 0 ELSE CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Customers WITH (NOLOCK) WHERE Code = @Code AND KeepInvoicesSeparate = 1) THEN 1 ELSE 0 END END AS KeepInvoicesSeparate
END;
GO
-- Check: must return no rows (a row = a column that still has no name).
SELECT p.name, c.column_ordinal, c.error_message
FROM sys.procedures p CROSS APPLY sys.dm_exec_describe_first_result_set_for_object(p.object_id, 0) c
WHERE p.name IN (N'WN_BillingSettings_Set', N'WN_BookingSchedule_GetRowsForOfferRemoval', N'WN_BookingRoomSchedule_GetRowsForOfferRemoval', N'WN_Bookings_GetRooms', N'WN_Combine_GetSettings')
  AND NULLIF(c.name, N'') IS NULL;
