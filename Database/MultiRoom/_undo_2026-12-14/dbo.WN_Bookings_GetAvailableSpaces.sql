CREATE   PROCEDURE [dbo].[WN_Bookings_GetAvailableSpaces]
(
	 @SpaceTypeId int
	,@StartOn datetime2
	,@EndOn datetime2
	,@Capacity int = NULL
	,@ShiftType nvarchar(20) = '24_7'
)
AS
BEGIN
	-- PRC_02: prices are WN_SpaceConfig's (the space's location + space type, else a space type of the same category
	-- there), as WN_Bookings_Insert charges them: PricePerMonth per seat (private office, shared space; a private office's
	-- RoomPrice = seat price x Capacity) or PricePerHour (meeting room); 0 / NULL = no price (SeatPrice / RoomPrice NULL).
	SET NOCOUNT ON;
	DECLARE @NormalizedShift nvarchar(20) = CASE
		WHEN @ShiftType IS NULL OR @ShiftType='' OR @ShiftType IN ('24_7', '24/7', '24-by-7', '1') THEN '24_7'
		WHEN LOWER(@ShiftType) IN ('morning', 'morning_shift', 'shift_morning', '2') THEN 'morning'
		WHEN LOWER(@ShiftType) IN ('evening', 'evening_shift', 'shift_evening', 'night', '3') THEN 'evening'
		ELSE LOWER(@ShiftType)
	END;

	SELECT
		 s.Id
		,s.IdGUID AS PublicId
		,s.Code
		,s.Name
		,s.LocationId AS LocationId
		,l.Name AS LocationName
		,s.Capacity
		,s.ImageUrl
		,vp.SeatPrice
		,vp.RoomPrice
		,vp.SecurityDeposit
		,vp.BillingPeriodCode
	FROM dbo.WN_Spaces s WITH (NOLOCK) JOIN
		dbo.WN_Locations l WITH (NOLOCK) ON l.Id=s.LocationId JOIN
		dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId LEFT JOIN
		dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id=st.CategoryId CROSS APPLY
		(SELECT CASE WHEN sc.Code IN ('PrivateOffice', 'SharedSpace') THEN 'Monthly' ELSE 'Hourly' END AS Code) bpc OUTER APPLY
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
				WHEN bpc.Code='Monthly' AND pc.PricePerMonth > 0 THEN pc.PricePerMonth
				WHEN bpc.Code='Hourly' AND pc.PricePerHour > 0 THEN pc.PricePerHour
			END AS SeatPrice
		) pp CROSS APPLY
		(
			SELECT
				 pp.SeatPrice
				,CASE WHEN sc.Code='PrivateOffice' THEN pp.SeatPrice * s.Capacity ELSE pp.SeatPrice END AS RoomPrice
				,pc.SecurityDeposit
				,bpc.Code AS BillingPeriodCode
		) vp
	WHERE s.IsActive=1
		AND s.SpaceTypeId=@SpaceTypeId
		AND (@Capacity IS NULL OR s.Capacity >= @Capacity)
		AND NOT EXISTS (
			SELECT 1
			FROM dbo.WN_Bookings bk
			WHERE bk.SpaceId=s.Id
				AND bk.IsDeleted=0
				AND bk.BookingStatusId IN (1, 2, 5, 33)
				AND @StartOn < bk.EndOn
				AND @EndOn > bk.StartOn
				AND (@NormalizedShift='24_7' OR ISNULL(bk.ShiftType, '24_7')='24_7' OR @NormalizedShift=ISNULL(bk.ShiftType, '24_7'))
		)
	ORDER BY TRY_CAST(s.Code AS int), s.Code;
END