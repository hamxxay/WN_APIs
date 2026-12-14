CREATE   PROCEDURE [dbo].[WN_SpaceConfig_DeleteSpaces]
    @ConfigId INT,
    @SpaceGuids NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @LocationId INT = 0, @SpaceTypeId INT = 0;

    SELECT 
        @LocationId = ISNULL(LocationId, 0),
        @SpaceTypeId = ISNULL(SpaceTypeId, 0)
    FROM dbo.WN_SpaceConfig
    WHERE Id = @ConfigId;

    IF @LocationId = 0 AND @SpaceTypeId = 0
    BEGIN
        SELECT CAST(NULL AS NVARCHAR(50)) AS DeletedCode WHERE 1 = 0;
        SELECT CAST(NULL AS NVARCHAR(50)) AS BlockedCode WHERE 1 = 0;
        RETURN;
    END

    CREATE TABLE #TargetGuids (GuidStr NVARCHAR(50) PRIMARY KEY);

    IF @SpaceGuids IS NOT NULL AND LTRIM(RTRIM(@SpaceGuids)) <> ''
    BEGIN
        INSERT INTO #TargetGuids (GuidStr)
        SELECT DISTINCT LTRIM(RTRIM(value))
        FROM STRING_SPLIT(@SpaceGuids, ',')
        WHERE LTRIM(RTRIM(value)) <> '';
    END

    SELECT 
        s.Id, 
        s.Code, 
        CAST(ISNULL(s.IdGUID, s.Id) AS NVARCHAR(50)) AS IdGuidStr
    INTO #TargetSpaces
    FROM dbo.WN_Spaces s
    WHERE s.LocationId = @LocationId 
      AND s.SpaceTypeId = @SpaceTypeId 
      AND (s.IsActive IS NULL OR s.IsActive = 1)
      AND (
          NOT EXISTS (SELECT 1 FROM #TargetGuids)
          OR CAST(ISNULL(s.IdGUID, s.Id) AS NVARCHAR(50)) IN (SELECT GuidStr FROM #TargetGuids)
          OR CAST(s.Id AS NVARCHAR(50)) IN (SELECT GuidStr FROM #TargetGuids)
      );

    CREATE TABLE #Deleted (Code NVARCHAR(50));
    CREATE TABLE #Blocked (Code NVARCHAR(50));

    INSERT INTO #Blocked (Code)
    SELECT ts.Code
    FROM #TargetSpaces ts
    WHERE EXISTS (
        SELECT 1 FROM dbo.WN_Bookings b
        WHERE b.SpaceId = ts.Id 
          AND b.IsDeleted = 0 
          AND b.BookingStatusId IN (1, 2, 5, 33) 
          AND b.EndOn > SYSDATETIME()
    );

    INSERT INTO #Deleted (Code)
    SELECT ts.Code
    FROM #TargetSpaces ts
    WHERE ts.Code NOT IN (SELECT Code FROM #Blocked);

    UPDATE s
    SET s.IsActive = 0, s.Status = 0
    FROM dbo.WN_Spaces s
    JOIN #TargetSpaces ts ON ts.Id = s.Id
    WHERE ts.Code IN (SELECT Code FROM #Deleted);

    SELECT Code AS DeletedCode FROM #Deleted;
    SELECT Code AS BlockedCode FROM #Blocked;

    DROP TABLE #TargetGuids;
    DROP TABLE #TargetSpaces;
    DROP TABLE #Deleted;
    DROP TABLE #Blocked;
END;
