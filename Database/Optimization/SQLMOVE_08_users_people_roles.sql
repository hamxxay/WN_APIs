-- =====================================================================================================================
-- SQLMOVE_08: batch 8 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the user, person and role writes of DbRepository.cs. 5 new procedures, each writing the same rows the C# writes today:
--   dbo.WN_Users_FillDefaults            <- SyncUserAsync (both statements: existing user and new user; rule 4)
--   dbo.WN_Users_ClearManagerOfReports   <- DeleteUserAsync and SetUserStatusAsync (the same statement; rule 4)
--   dbo.WN_UserLocations_Set             <- SetUserLocationsAsync (its 6 statements, in the same order; one transaction)
--   dbo.WN_Persons_UpdateContact         <- UpdatePersonAsync
--   dbo.WN_Roles_EnsureNetworkEngineer   <- GetRolesAsync (the "network engineer role exists and is active" step)
-- The C# keeps its transactions (DeleteUserAsync, SetUserStatusAsync, SetUserLocationsAsync) and calls these inside them.
-- Existing procedures checked and not reused (plan, phase 4, rule 2): WN_Roles_GetList / WN_Roles_GetAll add the role
--   with SYSDATETIME() and never re-activate it; the C# step uses SYSUTCDATETIME() and re-activates an inactive role.
-- Audit triggers TR_WN_Users_Audit, TR_WN_Persons_Audit and TR_WN_Roles_Audit fire the same way (same statements).
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_08_users_people_roles.json.
--
-- RUN ORDER: after SQLMOVE_07, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 5 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- Fills a user's empty role and user name, and sets the company when one is given.
CREATE OR ALTER PROCEDURE dbo.WN_Users_FillDefaults
    @Id INT,
    @RoleId INT = NULL,
    @UserName NVARCHAR(MAX) = NULL,
    @CompanyId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Users SET RoleId = ISNULL(RoleId, @RoleId), UserName = ISNULL(UserName, @UserName), CompanyId = COALESCE(@CompanyId, CompanyId) WHERE Id = @Id;
END;
GO
-- A removed or deactivated user is no longer anyone's manager.
CREATE OR ALTER PROCEDURE dbo.WN_Users_ClearManagerOfReports
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Users SET ManagerId = NULL WHERE ManagerId = @Id;
END;
GO
-- Replaces a user's locations (@LocationIds "1,2,3"; "" = none), then drops manager links that no longer share a location.
-- Called inside the caller's transaction.
CREATE OR ALTER PROCEDURE dbo.WN_UserLocations_Set
    @UserId INT,
    @LocationIds VARCHAR(MAX),
    @CreatedById INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Lock INT;
    SELECT @Lock = Id FROM dbo.WN_Users WITH (UPDLOCK, HOLDLOCK) WHERE Id = @UserId;

    DELETE FROM dbo.WN_UserLocations WHERE UserId = @UserId;

    INSERT INTO dbo.WN_UserLocations (UserId, LocationId, CreatedById)
    SELECT @UserId, l.LocationId, @CreatedById
    FROM (SELECT DISTINCT TRY_CAST(value AS INT) AS LocationId FROM STRING_SPLIT(@LocationIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL) l;

    UPDATE dbo.WN_Users SET ManagerId = NULL WHERE Id = @UserId AND RoleId <> 16;

    UPDATE executive
    SET ManagerId = NULL
    FROM dbo.WN_Users executive
    WHERE executive.Id = @UserId
      AND executive.ManagerId IS NOT NULL
      AND NOT EXISTS (
        SELECT 1
        FROM dbo.WN_Users manager
        WHERE manager.Id = executive.ManagerId AND manager.IsActive = 1 AND manager.RoleId = 18
          AND (
            (manager.LocationId IS NOT NULL AND manager.LocationId = executive.LocationId)
            OR (manager.LocationId IS NOT NULL AND EXISTS (
                SELECT 1 FROM dbo.WN_UserLocations executiveLocation
                WHERE executiveLocation.UserId = executive.Id AND executiveLocation.LocationId = manager.LocationId))
            OR (executive.LocationId IS NOT NULL AND EXISTS (
                SELECT 1 FROM dbo.WN_UserLocations managerLocation
                WHERE managerLocation.UserId = manager.Id AND managerLocation.LocationId = executive.LocationId))
            OR EXISTS (
                SELECT 1
                FROM dbo.WN_UserLocations executiveLocation
                JOIN dbo.WN_UserLocations managerLocation ON managerLocation.LocationId = executiveLocation.LocationId
                WHERE executiveLocation.UserId = executive.Id AND managerLocation.UserId = manager.Id)
          )
      );

    UPDATE report
    SET ManagerId = NULL
    FROM dbo.WN_Users report
    WHERE report.ManagerId = @UserId
      AND (
        NOT EXISTS (SELECT 1 FROM dbo.WN_Users manager
                    WHERE manager.Id = @UserId AND manager.IsActive = 1 AND manager.RoleId = 18)
        OR NOT EXISTS (
            SELECT 1
            FROM dbo.WN_Users manager
            WHERE manager.Id = @UserId
              AND (
                (manager.LocationId IS NOT NULL AND manager.LocationId = report.LocationId)
                OR (manager.LocationId IS NOT NULL AND EXISTS (
                    SELECT 1 FROM dbo.WN_UserLocations reportLocation
                    WHERE reportLocation.UserId = report.Id AND reportLocation.LocationId = manager.LocationId))
                OR (report.LocationId IS NOT NULL AND EXISTS (
                    SELECT 1 FROM dbo.WN_UserLocations managerLocation
                    WHERE managerLocation.UserId = @UserId AND managerLocation.LocationId = report.LocationId))
                OR EXISTS (
                    SELECT 1
                    FROM dbo.WN_UserLocations reportLocation
                    JOIN dbo.WN_UserLocations managerLocation ON managerLocation.LocationId = reportLocation.LocationId
                    WHERE reportLocation.UserId = report.Id AND managerLocation.UserId = @UserId)
              )
        )
      );
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Persons_UpdateContact
    @PersonId INT,
    @Name NVARCHAR(MAX),
    @Email NVARCHAR(MAX),
    @Phone NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Persons SET Name = @Name, Email = @Email, Phone = @Phone WHERE PersonId = @PersonId;
END;
GO
-- The "network engineer" role (Id 20) exists and is active.
CREATE OR ALTER PROCEDURE dbo.WN_Roles_EnsureNetworkEngineer
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID(N'dbo.WN_Roles', N'U') IS NOT NULL
    BEGIN
        IF NOT EXISTS (SELECT 1 FROM dbo.WN_Roles WHERE Id = 20 OR RoleName = N'network_engineer')
            INSERT INTO dbo.WN_Roles (Id, RoleName, DisplayName, IsActive, CreatedAt)
            VALUES (20, N'network_engineer', N'Network Engineer', 1, SYSUTCDATETIME());
        ELSE
            UPDATE dbo.WN_Roles SET IsActive = 1 WHERE (Id = 20 OR RoleName = N'network_engineer') AND IsActive = 0;
    END
END;
GO

-- After: the 5 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_Users_FillDefaults', N'WN_Users_ClearManagerOfReports', N'WN_UserLocations_Set', N'WN_Persons_UpdateContact',
               N'WN_Roles_EnsureNetworkEngineer')
ORDER BY name;
