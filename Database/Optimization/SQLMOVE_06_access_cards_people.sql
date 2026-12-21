-- =====================================================================================================================
-- SQLMOVE_06: batch 6 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the last reads of DbRepository.cs that need no "is the script installed" check. 3 new procedures, each holding the SQL
-- text the C# sends today, unchanged in meaning:
--   dbo.WN_BookingAttendants_GetPeopleOnOtherActive  <- GetPeopleOnOtherActiveBookingsDbAsync  (@PersonIds "1,2,3")
--   dbo.WN_AccessCards_GetListInLocations            <- GetAccessCardsInLocationsAsync         (@LocationIds "1,2,3")
--   dbo.WN_NAV_BadgeReads_GetByUser                  <- GetNavBadgeReadsDbAsync
-- Existing procedure checked and not reused (plan, phase 4, rule 2): WN_AccessCards_GetList has no location filter, a
--   shorter @Search (100, not 255) and no 'Customer' fallback for the name.
-- GetChallansWithDetailsAsync already calls dbo.WN_Challans_GetFullByBooking (one EXEC per booking in one round trip): it
--   gets no new procedure (rule 2).
-- Not moved (rule 8: their SQL depends on an "is the script installed" check): GetHikAccessOverviewDbAsync,
--   GetHikAccessStatsDbAsync, GetHikAccessEventsDbAsync, GetHikExpiringDbAsync, GetHikAccessAnalyticsDbAsync,
--   GetHikUserAnalyticsDbAsync (DeviceLocationSql.HasColumnAsync), GetBookingChallansByBookingDetailDbAsync
--   (InvoiceCoverageSql.SourceAsync), GetDashboardOverviewDbAsync, GetDashboardOccupiedSpacesDbAsync (HasRoomLinesAsync),
--   GetDashboardSecurityCollectedDbAsync (InvoicesHaveLocationColumnAsync), GetNavBadgeItemsDbAsync (BranchSql, device location).
-- WN_NAV_BadgeReads may be missing on a database (created by a separate script): the procedure keeps the IF OBJECT_ID check,
--   so it then returns no result set, as the inline batch did.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_06_access_cards_people.json.
--
-- RUN ORDER: after SQLMOVE_05, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 3 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- People of @PersonIds who are also on another running booking (not @BookingId; Pending, Confirmed, statuses 5 and 33;
-- booking and assignment not ended before today, Pakistan time). @PersonIds: "1,2,3".
CREATE OR ALTER PROCEDURE dbo.WN_BookingAttendants_GetPeopleOnOtherActive
    @BookingId INT,
    @PersonIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Ids TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Ids (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@PersonIds, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
    SELECT DISTINCT ba.PersonId
    FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
    JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = ba.BookingDetailId
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
    WHERE ba.PersonId IN (SELECT Id FROM @Ids)
      AND b.Id <> @BookingId AND b.IsDeleted = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
      AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) >= @Today)
      AND (ba.AssignedTo IS NULL OR ba.AssignedTo >= @Today);
END;
GO
-- Access cards of the given locations (the card's own location, else its space's, else its booking's space's), with the
-- optional filters of WN_AccessCards_GetList; one page, newest first, TotalCount on every row. @LocationIds: "1,2,3";
-- empty = no rows.
CREATE OR ALTER PROCEDURE dbo.WN_AccessCards_GetListInLocations
    @Page INT,
    @Limit INT,
    @Search NVARCHAR(255) = NULL,
    @BookingId INT = NULL,
    @CustomerId INT = NULL,
    @SpaceId INT = NULL,
    @Status INT = NULL,
    @LocationIds VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Loc TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Loc (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, ',') WHERE TRY_CAST(value AS INT) > 0;

    SELECT ac.Id, ac.IdGUID, ac.LocationId, l.Name AS LocationName, ac.CustomerId,
        COALESCE(NULLIF(RTRIM(LTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), ''), u.Name, 'Customer') AS CustomerName,
        cu.Email AS CustomerEmail,
        ac.BookingId, ac.SpaceId, s.Name AS SpaceName, s.Code AS SpaceCode, ac.CardNumber, ac.StartDate, ac.EndDate, ac.Status,
        CASE WHEN ac.Status = 1 THEN 'Active' WHEN ac.Status = 2 THEN 'Restricted' WHEN ac.Status = 3 THEN 'Inactive' ELSE 'Unknown' END AS StatusLabel,
        ac.CreatedOn, ac.UpdatedOn, COUNT(*) OVER() AS TotalCount
    FROM dbo.WN_AccessCards ac WITH (NOLOCK)
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ac.LocationId
    LEFT JOIN dbo.WN_Customers cu WITH (NOLOCK) ON cu.Id = ac.CustomerId
    LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = cu.UserId
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = ac.SpaceId
    LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = ac.BookingId
    LEFT JOIN dbo.WN_Spaces sb WITH (NOLOCK) ON sb.Id = b.SpaceId
    WHERE COALESCE(ac.LocationId, s.LocationId, sb.LocationId) IN (SELECT Id FROM @Loc)
      AND (@BookingId IS NULL OR ac.BookingId = @BookingId)
      AND (@CustomerId IS NULL OR ac.CustomerId = @CustomerId)
      AND (@SpaceId IS NULL OR ac.SpaceId = @SpaceId)
      AND (@Status IS NULL OR ac.Status = @Status)
      AND (@Search IS NULL OR @Search = ''
           OR ac.CardNumber LIKE '%' + @Search + '%' OR cu.FirstName LIKE '%' + @Search + '%'
           OR cu.LastName LIKE '%' + @Search + '%' OR cu.Email LIKE '%' + @Search + '%' OR s.Name LIKE '%' + @Search + '%')
    ORDER BY ac.Id DESC
    OFFSET (@Page - 1) * @Limit ROWS FETCH NEXT @Limit ROWS ONLY
    OPTION (RECOMPILE);
END;
GO
-- Sidebar items the user marked as read, per route. No result set when WN_NAV_BadgeReads is not installed.
CREATE OR ALTER PROCEDURE dbo.WN_NAV_BadgeReads_GetByUser
    @Email NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID(N'dbo.WN_NAV_BadgeReads', N'U') IS NOT NULL
        SELECT RouteKey, ReadItems FROM dbo.WN_NAV_BadgeReads WITH (NOLOCK) WHERE UserEmail = @Email;
END;
GO

-- After: the 3 procedures exist.
SELECT name AS ProcedureName, modify_date AS ChangedOn
FROM sys.procedures
WHERE name IN (N'WN_BookingAttendants_GetPeopleOnOtherActive', N'WN_AccessCards_GetListInLocations', N'WN_NAV_BadgeReads_GetByUser')
ORDER BY name;
