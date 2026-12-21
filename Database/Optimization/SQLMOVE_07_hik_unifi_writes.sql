-- =====================================================================================================================
-- SQLMOVE_07: batch 7 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the door-device (HIK), mobile-access and UniFi writes of DbRepository.cs. 10 new procedures, each writing the same rows
-- the C# writes today:
--   dbo.WN_MobileAccessVerifications_Upsert     <- UpsertMobileAccessVerificationDbAsync   (update, else insert)
--   dbo.WN_MobileAccessVerifications_TouchUnlock <- TouchMobileAccessUnlockDbAsync
--   dbo.WN_HIK_SyncLog_InsertDoorLog            <- InsertHikDoorLogDbAsync                 (skipped when WN_HIK_SyncLog is missing)
--   dbo.WN_HIK_PersonMap_DeleteByPerson         <- ReallocateHikEmployeeNoDbAsync           (the delete; the new number is a procedure already)
--   dbo.WN_HIK_Users_DeleteStaff                <- DeleteHikStaffDbAsync
--   dbo.WN_HIK_Users_SaveCnic                   <- SaveHikUserCnicDbAsync                  (was MERGE; update, else insert)
--   dbo.WN_HIK_FpVault_Save                     <- SaveHikFingerprintTemplateDbAsync       (was MERGE; update, else insert)
--   dbo.WN_UNIFI_History_DeleteOlderThan        <- DeleteUnifiHistoryOlderThanDbAsync      (returns the rows deleted: NOCOUNT stays off)
--   dbo.WN_UNIFI_SsidDevices_Upsert             <- UpsertUnifiSsidDeviceDbAsync            (update, else insert)
--   dbo.WN_UNIFI_Settings_Set                   <- SetUnifiSettingDbAsync                  (update, else insert)
-- Upserts (plan, phase 4, rule 5): UPDATE ... WITH (UPDLOCK, HOLDLOCK), then IF @@ROWCOUNT = 0 INSERT, in one procedure,
--   never MERGE. The lock hint only makes two calls at the same moment wait for each other instead of both inserting.
--   The two former MERGE statements had one source row, so update-else-insert writes the same rows and fires the same
--   audit trigger rows (TR_WN_HIK_Users_Audit / TR_WN_HIK_FpVault_Audit: one 'U' or one 'I').
-- Existing procedure checked and not reused (rule 2): WN_HIK_Sync_FpVault_Save writes the same rows but has no
--   "table installed" check, so on a database without WN_HIK_FpVault it would fail where the C# skips today.
-- Not moved (rule 8): SetHikDeviceLocationDbAsync (DeviceLocationSql.HasColumnAsync; the column may be missing).
-- A missing table (WN_MobileAccessVerifications) still raises error 208 when the procedure runs, so the C# fallbacks that
-- catch 208 keep working. WN_HIK_SyncLog, WN_HIK_Users and WN_HIK_FpVault keep their IF OBJECT_ID checks.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_07_hik_unifi_writes.json.
--
-- RUN ORDER: after SQLMOVE_06, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 10 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
CREATE OR ALTER PROCEDURE dbo.WN_MobileAccessVerifications_Upsert
    @P INT,
    @Bd INT = NULL,
    @E NVARCHAR(256),
    @At DATETIME2,
    @Exp DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_MobileAccessVerifications WITH (UPDLOCK, HOLDLOCK)
       SET BookingDetailId = @Bd, VerifiedAt = @At, ExpiresAt = @Exp
     WHERE PersonId = @P AND AccountEmail = @E;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_MobileAccessVerifications (PersonId, BookingDetailId, AccountEmail, VerifiedAt, ExpiresAt)
        VALUES (@P, @Bd, @E, @At, @Exp);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_MobileAccessVerifications_TouchUnlock
    @P INT,
    @E NVARCHAR(256),
    @At DATETIME2
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_MobileAccessVerifications SET LastUnlockAt = @At, UnlockCount = UnlockCount + 1
     WHERE PersonId = @P AND AccountEmail = @E;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_SyncLog_InsertDoorLog
    @Device INT,
    @Action NVARCHAR(50),
    @Ok BIT,
    @Detail NVARCHAR(1000)
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID('dbo.WN_HIK_SyncLog', 'U') IS NOT NULL
        INSERT INTO dbo.WN_HIK_SyncLog (Employee_id, Device_id, Action, Ok, Detail) VALUES (NULL, @Device, @Action, @Ok, @Detail);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_HIK_PersonMap_DeleteByPerson
    @PersonId INT
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_HIK_PersonMap WHERE PersonId = @PersonId;
END;
GO
-- Removes a staff member (a machine user with a tag); untagged machine users are left alone.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_DeleteStaff
    @Emp NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_HIK_Users WHERE employee_no = @Emp AND tag_id IS NOT NULL;
END;
GO
-- CNIC typed by staff for a machine user (employee number + name); a NULL @Cnic keeps the one on file.
CREATE OR ALTER PROCEDURE dbo.WN_HIK_Users_SaveCnic
    @Emp NVARCHAR(32),
    @Name NVARCHAR(128),
    @Cnic NVARCHAR(20) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID('dbo.WN_HIK_Users') IS NOT NULL
    BEGIN
        UPDATE dbo.WN_HIK_Users WITH (UPDLOCK, HOLDLOCK)
           SET cnic = COALESCE(@Cnic, cnic)
         WHERE employee_no = @Emp AND name = @Name;
        IF @@ROWCOUNT = 0
            INSERT INTO dbo.WN_HIK_Users (employee_no, name, cnic) VALUES (@Emp, @Name, @Cnic);
    END
END;
GO
-- A fingerprint template kept for a machine user (employee number + name + finger).
CREATE OR ALTER PROCEDURE dbo.WN_HIK_FpVault_Save
    @Emp NVARCHAR(32),
    @Name NVARCHAR(128),
    @FingerNo INT,
    @Template NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID('dbo.WN_HIK_FpVault') IS NOT NULL
    BEGIN
        UPDATE dbo.WN_HIK_FpVault WITH (UPDLOCK, HOLDLOCK)
           SET template = @Template, updated_at = SYSDATETIME()
         WHERE employee_no = @Emp AND name = @Name AND finger_no = @FingerNo;
        IF @@ROWCOUNT = 0
            INSERT INTO dbo.WN_HIK_FpVault (employee_no, name, finger_no, template) VALUES (@Emp, @Name, @FingerNo, @Template);
    END
END;
GO
-- Returns the rows deleted to the caller (ExecuteNonQuery), so SET NOCOUNT stays off.
CREATE OR ALTER PROCEDURE dbo.WN_UNIFI_History_DeleteOlderThan
    @Days INT
AS
BEGIN
    DELETE FROM dbo.WN_UNIFI_History WHERE SampledAt < DATEADD(DAY, -@Days, SYSUTCDATETIME());
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_UNIFI_SsidDevices_Upsert
    @WlanId NVARCHAR(50),
    @Mac NVARCHAR(17),
    @Name NVARCHAR(100) = NULL,
    @RoomNo NVARCHAR(50) = NULL,
    @By NVARCHAR(200) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_UNIFI_SsidDevices WITH (UPDLOCK, HOLDLOCK)
       SET Name = @Name, RoomNo = @RoomNo, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @By
     WHERE WlanId = @WlanId AND Mac = @Mac;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_UNIFI_SsidDevices (WlanId, Mac, Name, RoomNo, UpdatedBy) VALUES (@WlanId, @Mac, @Name, @RoomNo, @By);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_UNIFI_Settings_Set
    @Key NVARCHAR(50),
    @Value NVARCHAR(1000) = NULL,
    @By NVARCHAR(200) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_UNIFI_Settings WITH (UPDLOCK, HOLDLOCK)
       SET SettingValue = @Value, UpdatedAt = SYSUTCDATETIME(), UpdatedBy = @By
     WHERE SettingKey = @Key;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_UNIFI_Settings (SettingKey, SettingValue, UpdatedBy) VALUES (@Key, @Value, @By);
END;
GO

-- After: the 10 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_MobileAccessVerifications_Upsert', N'WN_MobileAccessVerifications_TouchUnlock', N'WN_HIK_SyncLog_InsertDoorLog',
               N'WN_HIK_PersonMap_DeleteByPerson', N'WN_HIK_Users_DeleteStaff', N'WN_HIK_Users_SaveCnic', N'WN_HIK_FpVault_Save',
               N'WN_UNIFI_History_DeleteOlderThan', N'WN_UNIFI_SsidDevices_Upsert', N'WN_UNIFI_Settings_Set')
ORDER BY name;
