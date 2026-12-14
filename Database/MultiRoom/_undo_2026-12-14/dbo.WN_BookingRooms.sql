-- =====================================================================================================================
-- MRQ_04 dbo.WN_BookingRooms(@AsOf): the one place that lists the rooms of every booking (inline table function).
--   Room rows: every non-deleted WN_BookingDetails row with a SpaceId (a room of a multi-room booking).
--              StartDate = booking start; EndDate = the earlier of booking end and the day after RoomEndDate (RoomEndDate = last day held).
--              IsActive = 1 when RoomEndDate is empty or not before @AsOf (NULL @AsOf = today, Pakistan time).
--   Fallback:  a booking with no such detail row gives one row from WN_Bookings itself (SpaceId, StartOn, EndOn, IsActive = 1),
--              so a single-room booking lists exactly as before. A booking with no SpaceId is left out.
--   No filter on booking status or IsDeleted: callers keep filtering WN_Bookings as they do today.
-- Needs MRQ_03 (the room columns on WN_BookingDetails). Run order: MRQ_03, then MRQ_04, then the rest in any order.
-- New function, nothing existing is changed.
--
-- BEFORE YOU RUN: test database (SAC400) first, then live. Run the whole file as ONE batch.
-- Undo: DROP FUNCTION dbo.WN_BookingRooms;   (the function is new, so there is no earlier text to save. If it exists already,
--       first save SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_BookingRooms')) as the undo copy; live may differ from test, because this file replaces the whole function.)
-- =====================================================================================================================
CREATE   FUNCTION dbo.WN_BookingRooms (@AsOf DATE)
RETURNS TABLE
AS
RETURN
    SELECT b.Id AS BookingId,
           d.Id AS BookingDetailId,
           d.SpaceId AS SpaceId,
           b.StartOn AS StartDate,
           CASE WHEN d.RoomEndDate IS NULL THEN b.EndOn
                WHEN b.EndOn IS NULL OR DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) < b.EndOn THEN DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2))
                ELSE b.EndOn END AS EndDate,
           CASE WHEN d.RoomEndDate IS NULL OR d.RoomEndDate >= ISNULL(@AsOf, CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE)) THEN 1 ELSE 0 END AS IsActive
    FROM dbo.WN_Bookings b
    JOIN dbo.WN_BookingDetails d ON d.BookingGuid = b.IdGUID
    WHERE d.IsDeleted = 0 AND d.SpaceId IS NOT NULL
    UNION ALL
    SELECT b.Id,
           f.Id,
           b.SpaceId,
           b.StartOn,
           b.EndOn,
           1
    FROM dbo.WN_Bookings b
    OUTER APPLY (SELECT MIN(d.Id) AS Id FROM dbo.WN_BookingDetails d WHERE d.BookingGuid = b.IdGUID AND d.IsDeleted = 0) f
    WHERE b.SpaceId IS NOT NULL
      AND NOT EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d2 WHERE d2.BookingGuid = b.IdGUID AND d2.IsDeleted = 0 AND d2.SpaceId IS NOT NULL);
