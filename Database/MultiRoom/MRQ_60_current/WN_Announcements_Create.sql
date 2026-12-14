CREATE   PROCEDURE [dbo].[WN_Announcements_Create]
    @Title           NVARCHAR(200),
    @Body            NVARCHAR(MAX),
    @Type            NVARCHAR(20),
    @TargetScope     NVARCHAR(20),
    @LocationId      INT           = NULL,
    @SpaceId         INT           = NULL,
    @CustomUserIds   NVARCHAR(MAX) = NULL,
    @ScheduledAt     DATETIME2     = NULL,
    @CreatedBy       INT
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @NewId UNIQUEIDENTIFIER = NEWID();
    DECLARE @InitialStatus NVARCHAR(20);

    IF @ScheduledAt IS NOT NULL AND @ScheduledAt > SYSDATETIME()
        SET @InitialStatus = 'Draft';
    ELSE
        SET @InitialStatus = 'Queued';

    -- Insert Announcement Header
    INSERT INTO dbo.WN_Announcement (
        Id, Title, Body, Type, TargetScope, LocationId, SpaceId, ScheduledAt, Status, CreatedBy, CreatedAt
    )
    VALUES (
        @NewId, @Title, @Body, @Type, @TargetScope, @LocationId, @SpaceId, @ScheduledAt, @InitialStatus, @CreatedBy, SYSDATETIME()
    );

    -- Audience Resolution Table
    DECLARE @ResolvedUsers TABLE (UserId INT PRIMARY KEY);

    IF @TargetScope = 'All'
    BEGIN
        INSERT INTO @ResolvedUsers (UserId)
        SELECT DISTINCT u.Id
        FROM dbo.WN_Users u WITH (NOLOCK)
        WHERE u.IsActive = 1;
    END
    ELSE IF @TargetScope = 'Location' AND @LocationId IS NOT NULL
    BEGIN
        INSERT INTO @ResolvedUsers (UserId)
        SELECT DISTINCT u.Id
        FROM dbo.WN_Users u WITH (NOLOCK)
        WHERE u.IsActive = 1
          AND (
              u.LocationId = @LocationId
              OR
              u.Id IN (
                  SELECT b.UserId 
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  INNER JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                  WHERE b.UserId IS NOT NULL 
                    AND s.LocationId = @LocationId
                    AND ISNULL(b.IsDeleted, 0) = 0
              )
          );
    END
    ELSE IF @TargetScope = 'Space' AND @SpaceId IS NOT NULL
    BEGIN
        INSERT INTO @ResolvedUsers (UserId)
        SELECT DISTINCT u.Id
        FROM dbo.WN_Users u WITH (NOLOCK)
        WHERE u.IsActive = 1
          AND (
              u.Id IN (
                  SELECT b.UserId
                  FROM dbo.WN_Bookings b WITH (NOLOCK)
                  WHERE b.UserId IS NOT NULL 
                    AND b.SpaceId = @SpaceId
                    AND ISNULL(b.IsDeleted, 0) = 0
              )
          );
    END
    ELSE IF @TargetScope = 'CustomList' AND @CustomUserIds IS NOT NULL
    BEGIN
        INSERT INTO @ResolvedUsers (UserId)
        SELECT DISTINCT u.Id
        FROM dbo.WN_Users u WITH (NOLOCK)
        INNER JOIN (
            SELECT CAST(LTRIM(RTRIM(value)) AS INT) AS TargetUserId
            FROM STRING_SPLIT(@CustomUserIds, ',')
            WHERE LTRIM(RTRIM(value)) <> '' AND ISNUMERIC(LTRIM(RTRIM(value))) = 1
        ) parsed ON parsed.TargetUserId = u.Id
        WHERE u.IsActive = 1;
    END

    -- Bulk insert recipients at creation/queue time for both Push and Email channels
    INSERT INTO dbo.WN_AnnouncementRecipient (
        AnnouncementId, UserId, Channel, Status, RetryCount, SentAt
    )
    SELECT @NewId, ru.UserId, 'Push', 'Pending', 0, NULL
    FROM @ResolvedUsers ru;

    INSERT INTO dbo.WN_AnnouncementRecipient (
        AnnouncementId, UserId, Channel, Status, RetryCount, SentAt
    )
    SELECT @NewId, ru.UserId, 'Email', 'Pending', 0, NULL
    FROM @ResolvedUsers ru;

    -- Return Created Announcement with delivery stats
    EXEC dbo.WN_Announcements_GetById @AnnouncementId = @NewId;
END;
