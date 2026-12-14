CREATE   PROCEDURE [dbo].[WN_Bookings_InsertSmart]
(
	 @UserEmail nvarchar(256)
	,@CategoryCode nvarchar(30)
	,@StartOn datetime2
	,@EndOn datetime2
	,@Capacity int = NULL
	,@Notes nvarchar(MAX) = NULL
	,@CreatedById int = NULL
	,@CustomerEmail nvarchar(255) = NULL
	,@CustomerFirstName nvarchar(100) = NULL
	,@CustomerLastName nvarchar(100) = NULL
	,@CustomerPhone nvarchar(50) = NULL
	,@CustomerCnic nvarchar(50) = NULL
	,@CustomerAddress nvarchar(500) = NULL
	,@CustomerCityId int = NULL
	,@CustomerNotes nvarchar(1000) = NULL
	,@ShiftType nvarchar(20) = '24_7'
	,@LocationId int = NULL
	,@SecurityDepositMonths int = NULL
)
AS
BEGIN
	SET NOCOUNT ON;
	BEGIN TRANSACTION;
	BEGIN TRY
		DECLARE @NormalizedShift nvarchar(20) = CASE
			WHEN @ShiftType IS NULL OR @ShiftType='' OR @ShiftType IN ('24_7', '24/7', '24-by-7', '1') THEN '24_7'
			WHEN LOWER(@ShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
			WHEN LOWER(@ShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
			ELSE LOWER(@ShiftType)
		END;
		DECLARE @UserId int;
		DECLARE @SpaceId int;
		DECLARE @PricingId int;
		DECLARE @DuplicateId int;
		DECLARE @ChargedSeats int = NULL;
		DECLARE @TodayPk date = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS date);
		DECLARE @BillingPeriodCode nvarchar(20) = CASE WHEN @CategoryCode IN ('PrivateOffice', 'SharedSpace') THEN 'Monthly' ELSE 'Hourly' END;

		-- Option B: Dynamic security deposit months rule: Private office defaults to 2 months; shared / meeting default to 0.
		DECLARE @ResolvedSecMonths int = ISNULL(@SecurityDepositMonths, CASE
			WHEN @CategoryCode IN ('PrivateOffice', 'Private') THEN 2
			ELSE 0
		END);

		SELECT @UserId = Id
		FROM dbo.WN_Users WITH (NOLOCK)
		WHERE Email=@UserEmail AND IsActive=1;
		IF @UserId IS NULL
		BEGIN
			ROLLBACK TRANSACTION;
			SELECT
				 NULL AS BookingId
				,NULL AS BookingPublicId
				,NULL AS ChallanNumber
				,NULL AS ChallanValidUntil
				,'User not found or inactive.' AS ErrorMessage;
			RETURN;
		END
		SELECT TOP 1 @DuplicateId = b.Id
		FROM dbo.WN_Bookings b JOIN
			dbo.WN_Spaces s WITH (NOLOCK) ON s.Id=b.SpaceId JOIN
			dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId JOIN
			dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id=st.CategoryId
		WHERE b.UserId=@UserId
			AND b.IsDeleted=0
			AND b.BookingStatusId IN (1, 2, 5, 33)
			AND b.StartOn=@StartOn
			AND b.EndOn=@EndOn
			AND sc.Code=@CategoryCode
			AND (@LocationId IS NULL OR s.LocationId=@LocationId)
			AND b.CreatedOn >= DATEADD(SECOND, -120, SYSUTCDATETIME())
		ORDER BY b.Id DESC;
		IF @DuplicateId IS NOT NULL
		BEGIN
			ROLLBACK TRANSACTION;
			SELECT
				 b.Id AS BookingId
				,b.IdGUID AS BookingPublicId
				,b.ChallanNumber
				,b.ValidityDate AS ChallanValidUntil
				,NULL AS ErrorMessage
				,b.SubtotalAmount
				,b.DiscountAmount
				,b.SecurityDepositRequired AS SecurityDeposit
				,b.TotalAmount
				,b.MonthlyRent
				,b.BillingPeriodMonths
				,b.ShiftType
				,CAST(1 AS bit) AS IsDuplicate
			FROM dbo.WN_Bookings b
			WHERE b.Id=@DuplicateId;
			RETURN;
		END
		SELECT TOP 1 @SpaceId = s.Id
		FROM dbo.WN_Spaces s WITH (UPDLOCK) JOIN
			dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId JOIN
			dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id=st.CategoryId
		WHERE s.IsActive=1
			AND sc.Code=@CategoryCode
			AND (@LocationId IS NULL OR s.LocationId=@LocationId)
			AND (@Capacity IS NULL OR s.Capacity >= @Capacity)
			AND NOT EXISTS (
				SELECT 1
				FROM dbo.WN_Bookings bk
				WHERE bk.SpaceId=s.Id
					AND bk.IsDeleted=0
					AND bk.BookingStatusId IN (1, 2, 5, 33)
					AND @StartOn < bk.EndOn
					AND @EndOn > bk.StartOn
					AND (@NormalizedShift='24_7'
						OR ISNULL(bk.ShiftType, '24_7')='24_7'
						OR @NormalizedShift=ISNULL(bk.ShiftType, '24_7'))
			)
		ORDER BY CASE
			WHEN ISNULL((
				SELECT TOP 1 CASE WHEN @BillingPeriodCode='Monthly' THEN pc.PricePerMonth ELSE pc.PricePerHour END
				FROM dbo.WN_SpaceConfig pc WITH (NOLOCK) LEFT JOIN
					dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id=pc.SpaceTypeId
				WHERE pc.LocationId=s.LocationId AND pc.Status=1
					AND (pc.SpaceTypeId=s.SpaceTypeId OR pst.CategoryId=st.CategoryId)
				ORDER BY CASE WHEN pc.SpaceTypeId=s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC
			), 0) > 0 THEN 0
			ELSE 1
		END, s.Capacity ASC, TRY_CAST(s.Code AS int), s.Code;
		IF @SpaceId IS NULL
		BEGIN
			ROLLBACK TRANSACTION;
			SELECT
				 NULL AS BookingId
				,NULL AS BookingPublicId
				,NULL AS ChallanNumber
				,NULL AS ChallanValidUntil
				,'No available space for the requested period.' AS ErrorMessage;
			RETURN;
		END
		SELECT TOP 1 @PricingId = sp.Id
		FROM dbo.WN_SpacePricing sp JOIN
			dbo.WN_BillingPeriods bp ON bp.Id=sp.BillingPeriodId
		WHERE sp.SpaceId=@SpaceId
			AND sp.IsActive=1
			AND bp.Code=@BillingPeriodCode
			AND sp.EffectiveFrom <= @TodayPk
			AND (sp.EffectiveTo IS NULL OR sp.EffectiveTo > @TodayPk)
		ORDER BY sp.EffectiveFrom DESC;
		SET @PricingId = ISNULL(@PricingId, 0);
		IF ISNULL((
			SELECT TOP 1 CASE WHEN @BillingPeriodCode='Monthly' THEN pc.PricePerMonth ELSE pc.PricePerHour END
			FROM dbo.WN_SpaceConfig pc WITH (NOLOCK) JOIN
				dbo.WN_Spaces s WITH (NOLOCK) ON s.Id=@SpaceId JOIN
				dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId LEFT JOIN
				dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id=pc.SpaceTypeId
			WHERE pc.LocationId=s.LocationId AND pc.Status=1
				AND (pc.SpaceTypeId=s.SpaceTypeId OR pst.CategoryId=st.CategoryId)
			ORDER BY CASE WHEN pc.SpaceTypeId=s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC
		), 0) <= 0
		BEGIN
			ROLLBACK TRANSACTION;
			SELECT
				 NULL AS BookingId
				,NULL AS BookingPublicId
				,NULL AS ChallanNumber
				,NULL AS ChallanValidUntil
				,'No ' + LOWER(@BillingPeriodCode) + ' price is set for the selected space in the space configuration.' AS ErrorMessage;
			RETURN;
		END
		IF @CategoryCode IN ('PrivateOffice', 'Private')
			SELECT @ChargedSeats = s.Capacity
			FROM dbo.WN_Spaces s WITH (NOLOCK)
			WHERE s.Id=@SpaceId;
		COMMIT TRANSACTION;
		EXEC dbo.WN_Bookings_Insert
			 @UserId = @UserId
			,@SpaceId = @SpaceId
			,@PricingId = @PricingId
			,@StartOn = @StartOn
			,@EndOn = @EndOn
			,@Notes = @Notes
			,@CreatedById = @CreatedById
			,@UserEmail = @UserEmail
			,@CustomerEmail = @CustomerEmail
			,@CustomerFirstName = @CustomerFirstName
			,@CustomerLastName = @CustomerLastName
			,@CustomerPhone = @CustomerPhone
			,@CustomerCnic = @CustomerCnic
			,@CustomerAddress = @CustomerAddress
			,@CustomerCityId = @CustomerCityId
			,@CustomerNotes = @CustomerNotes
			,@ShiftType = @NormalizedShift
			,@Capacity = @ChargedSeats
			,@SecurityDepositMonths = @ResolvedSecMonths;
	END TRY
	BEGIN CATCH
		IF @@TRANCOUNT > 0
			ROLLBACK TRANSACTION;
		SELECT
			 NULL AS BookingId
			,NULL AS BookingPublicId
			,NULL AS ChallanNumber
			,NULL AS ChallanValidUntil
			,ERROR_MESSAGE() AS ErrorMessage;
	END CATCH
END