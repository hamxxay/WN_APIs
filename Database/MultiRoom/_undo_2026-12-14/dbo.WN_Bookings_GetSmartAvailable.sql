CREATE   PROCEDURE [dbo].[WN_Bookings_GetSmartAvailable]
(
	 @CategoryCode nvarchar(30)
	,@StartOn datetime2
	,@EndOn datetime2
	,@Capacity int = NULL
	,@ShiftType nvarchar(20) = N'24_7'
	,@LocationId int = NULL
)
AS
BEGIN
	SET NOCOUNT ON;
	DECLARE @NormalizedShift nvarchar(20) = CASE
		WHEN @ShiftType IS NULL OR @ShiftType='' OR @ShiftType IN ('24_7', '24/7', '24-by-7', '1') THEN '24_7'
		WHEN LOWER(@ShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
		WHEN LOWER(@ShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
		ELSE LOWER(@ShiftType)
	END;
	DECLARE @TodayPk date = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS date);
	DECLARE @BookingPeriodCode nvarchar(20) = CASE WHEN @CategoryCode IN ('PrivateOffice', 'SharedSpace') THEN 'Monthly' ELSE 'Hourly' END;
	SELECT
		 s.Id
		,s.IdGUID AS PublicId
		,s.Code
		,s.Name
		,s.LocationId AS LocationId
		,l.Name AS LocationName
		,s.SpaceTypeId AS SpaceTypeId
		,st.Name AS SpaceTypeName
		,sc.Code AS CategoryCode
		,sc.Label AS CategoryLabel
		,s.Capacity
		,s.ImageUrl
		,vp.SeatPrice
		,vp.RoomPrice
		,vp.SecurityDeposit
		,vp.BillingPeriodCode
		,CAST(CASE WHEN vp.SeatPrice > 0 THEN 1 ELSE 0 END AS bit) AS Bookable
	FROM dbo.WN_Spaces s WITH (NOLOCK) JOIN
		dbo.WN_Locations l WITH (NOLOCK) ON l.Id=s.LocationId JOIN
		dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId JOIN
		dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id=st.CategoryId OUTER APPLY
		(
			SELECT TOP 1
				 pc.PricePerHour
				,pc.PricePerMonth
				,pc.SecurityDeposit
			FROM dbo.WN_SpaceConfig pc WITH (NOLOCK) LEFT JOIN
				dbo.WN_SpaceTypes pst WITH (NOLOCK) ON pst.Id=pc.SpaceTypeId
			WHERE pc.LocationId=s.LocationId AND pc.Status=1
				AND (pc.SpaceTypeId=s.SpaceTypeId OR pst.CategoryId=st.CategoryId)
			ORDER BY CASE WHEN pc.SpaceTypeId=s.SpaceTypeId THEN 0 ELSE 1 END, pc.Id DESC
		) pc CROSS APPLY
		(
			SELECT CASE
				WHEN @BookingPeriodCode='Monthly' AND pc.PricePerMonth > 0 THEN pc.PricePerMonth
				WHEN @BookingPeriodCode='Hourly' AND pc.PricePerHour > 0 THEN pc.PricePerHour
			END AS SeatPrice
		) pp CROSS APPLY
		(
			SELECT
				 pp.SeatPrice
				,CASE WHEN sc.Code='PrivateOffice' THEN pp.SeatPrice * s.Capacity ELSE pp.SeatPrice END AS RoomPrice
				,CASE
					WHEN pc.SecurityDeposit > 0 THEN pc.SecurityDeposit
					WHEN sc.Code IN ('PrivateOffice', 'Private') AND pp.SeatPrice > 0 THEN pp.SeatPrice * s.Capacity * 2
					ELSE 0
				 END AS SecurityDeposit
				,@BookingPeriodCode AS BillingPeriodCode
		) vp
	WHERE s.IsActive=1
		AND sc.Code=@CategoryCode
		AND (@LocationId IS NULL OR s.LocationId=@LocationId)
		AND (@Capacity IS NULL OR s.Capacity >= @Capacity)
		AND NOT EXISTS (
			SELECT 1
			FROM dbo.WN_Bookings bk WITH (NOLOCK)
			WHERE bk.SpaceId=s.Id
				AND bk.IsDeleted=0
				AND bk.BookingStatusId IN (1, 2, 5, 33)
				AND @StartOn < bk.EndOn
				AND @EndOn > bk.StartOn
				AND (@NormalizedShift='24_7' OR ISNULL(bk.ShiftType, '24_7')='24_7' OR @NormalizedShift=ISNULL(bk.ShiftType, '24_7'))
		)
	ORDER BY CASE WHEN vp.SeatPrice > 0 THEN 0 ELSE 1 END, s.Capacity ASC, TRY_CAST(s.Code AS int), s.Code;
END