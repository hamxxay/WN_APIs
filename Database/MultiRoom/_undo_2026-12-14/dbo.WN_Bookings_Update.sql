CREATE   PROCEDURE [dbo].[WN_Bookings_Update]
    @Id          INT,
    @StartOn     DATETIME2     = NULL,
    @EndOn       DATETIME2     = NULL,
    @Notes       NVARCHAR(MAX) = NULL,
    @UpdatedById INT           = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @SpaceId INT, @CurStart DATETIME2, @CurEnd DATETIME2, @StatusId INT, @Shift NVARCHAR(20), @Affected INT;
        SELECT @SpaceId  = SpaceId,
               @CurStart = StartOn,
               @CurEnd   = EndOn,
               @StatusId = BookingStatusId,
               @Shift    = ISNULL(NULLIF(ShiftType, N''), N'24_7')
        FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK)
        WHERE Id = @Id AND IsDeleted = 0;

        DECLARE @NewStart DATETIME2 = ISNULL(@StartOn, @CurStart);
        DECLARE @NewEnd   DATETIME2 = ISNULL(@EndOn,   @CurEnd);

        -- New dates of an active booking must not overlap another active booking of the same space
        -- (same rule and locks as WN_Bookings_Insert).
        IF @SpaceId IS NOT NULL
           AND @StatusId IN (1, 2, 5, 33)
           AND (@NewStart <> @CurStart OR @NewEnd <> @CurEnd)
           AND EXISTS (
               SELECT 1 FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK)
               WHERE bk.SpaceId         = @SpaceId
                 AND bk.Id             <> @Id
                 AND bk.IsDeleted       = 0
                 AND bk.BookingStatusId IN (1, 2, 5, 33)
                 AND @NewStart          < bk.EndOn
                 AND @NewEnd            > bk.StartOn
                 AND (
                     @Shift = N'24_7'
                     OR ISNULL(bk.ShiftType, N'24_7') = N'24_7'
                     OR @Shift = ISNULL(bk.ShiftType, N'24_7')
                 )
           )
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Space is already booked for the selected date range and shift.', 16, 1); RETURN;
        END

        UPDATE dbo.WN_Bookings SET
            StartOn     = ISNULL(@StartOn, StartOn),
            EndOn       = ISNULL(@EndOn,   EndOn),
            Notes       = ISNULL(@Notes,   Notes),
            UpdatedOn   = SYSDATETIME(),
            UpdatedById = @UpdatedById
        WHERE Id = @Id AND IsDeleted = 0;
        SET @Affected = @@ROWCOUNT;

        COMMIT TRANSACTION;
        SELECT @Affected AS AffectedRows;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
