CREATE   PROCEDURE [dbo].[WN_Bookings_Reassign]
    @Id           INT,
    @NewSpaceId   INT,
    @NewPricingId INT,
    @UserEmail    NVARCHAR(256) = NULL,
    @UpdatedById  INT           = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    BEGIN TRY
        DECLARE @StartOn DATETIME2, @EndOn DATETIME2, @Affected INT;
        SELECT @StartOn = StartOn, @EndOn = EndOn
        FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id AND IsDeleted = 0;

        IF @StartOn IS NULL
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('Booking not found.', 16, 1); RETURN;
        END

        -- HOLDLOCK keeps the checked date range of the new space locked until COMMIT: a booking saved for that
        -- space at the same moment waits, then sees this one (without it both could pass the check).
        IF EXISTS (
            SELECT 1 FROM dbo.WN_Bookings WITH (UPDLOCK, HOLDLOCK)
            WHERE SpaceId         = @NewSpaceId
              AND IsDeleted       = 0
              AND BookingStatusId IN (1, 2, 5, 33)
              AND Id             <> @Id
              AND @StartOn        < EndOn
              AND @EndOn          > StartOn
        )
        BEGIN
            ROLLBACK TRANSACTION;
            RAISERROR('New space is not available for the booking period.', 16, 1); RETURN;
        END

        UPDATE dbo.WN_Bookings SET
            SpaceId     = @NewSpaceId,
            PricingId   = @NewPricingId,
            UpdatedOn   = SYSDATETIME(),
            UpdatedById = @UpdatedById
        WHERE Id = @Id;
        SET @Affected = @@ROWCOUNT;

        COMMIT TRANSACTION;
        SELECT @Affected AS AffectedRows;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
