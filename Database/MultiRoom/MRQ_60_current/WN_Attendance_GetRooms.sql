CREATE   PROCEDURE [dbo].[WN_Attendance_GetRooms]
(
	 @CustomerId int
	,@From date = NULL
	,@To date = NULL
)
AS
BEGIN
	-- ATT_01: the customer's booked rooms (every booking, also ended / cancelled ones, not rejected or no show) whose
	-- dates overlap @From .. @To (NULL = no limit), with the space category and the location of the booked space.
	-- SpaceCode / SpaceName come from the booking detail, as the fingerprint enrolment matches room machines with them.
	SET NOCOUNT ON;
	SELECT
		 bd.Id AS BookingDetailId
		,b.Id AS BookingId
		,bd.SpaceName
		,bd.SpaceCode
		,COALESCE(sc.Code, bd.SpaceCategory) AS CategoryCode
		,s.LocationId
		,CAST(bd.StartDateTime AS date) AS StartDate
		,CAST(bd.EndDateTime AS date) AS EndDate
	FROM dbo.WN_Customers c WITH (NOLOCK) JOIN
		dbo.WN_Bookings b WITH (NOLOCK) ON (NULLIF(b.CustomerCode, N'') IS NOT NULL AND b.CustomerCode=c.Code)
			OR (NULLIF(b.CustomerCode, N'') IS NULL AND b.UserId=c.UserId) JOIN
		dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.BookingGuid=b.IdGUID AND bd.IsDeleted=0 LEFT JOIN
		dbo.WN_Spaces s WITH (NOLOCK) ON s.Id=b.SpaceId LEFT JOIN
		dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id=s.SpaceTypeId LEFT JOIN
		dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id=st.CategoryId
	WHERE c.Id=@CustomerId
		AND ISNULL(b.IsDeleted, 0)=0
		AND b.BookingStatusId NOT IN (3, 6) -- rejected / no show: never occupied
		AND (bd.FeeType IS NULL OR bd.FeeType LIKE N'%Rent%')
		AND (@From IS NULL OR bd.EndDateTime IS NULL OR bd.EndDateTime >= @From)
		AND (@To IS NULL OR bd.StartDateTime IS NULL OR bd.StartDateTime < DATEADD(DAY, 1, @To))
	ORDER BY bd.StartDateTime, bd.Id;
END;