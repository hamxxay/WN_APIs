-- =====================================================================================================================
-- SQLMOVE_26: batch 26 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- MultiRoomInvoiceRepository.cs (invoices of multi-room bookings, MRQ_41 / MRQ_42) and ReceptionRepository.cs (front desk, ROLE_01_receptionist).
-- The statements the C# built for "installed or not" are written here in their installed form. 7 new procedures:
--   dbo.WN_InvoiceLines_GetRoomLines        <- MultiRoomInvoiceRepository.GetInvoiceRoomLinesAsync
--   dbo.WN_Reception_GetTours               <- ReceptionRepository.GetToursForDayAsync (@Locs: NULL = every location, '-1' = none)
--   dbo.WN_Reception_GetMeetingBookings     <- ReceptionRepository.GetMeetingBookingsAsync
--   dbo.WN_Reception_GetMeetingBooking      <- ReceptionRepository.GetMeetingBookingAsync
--   dbo.WN_Bookings_SetMeetingCheckIn       <- ReceptionRepository.SetCheckInAsync (returns the rows changed)
--   dbo.WN_Bookings_SetMeetingCheckOut      <- ReceptionRepository.SetCheckOutAsync (returns the rows changed)
--   dbo.WN_Contacts_SaveTourExtras          <- ReceptionRepository.SaveTourExtrasAsync (returns the rows changed)
-- MultiRoomInvoiceRepository.IsMultiRoomAsync calls dbo.WN_Bookings_IsMultiRoom (SQLMOVE_25): the same statement (rule 2).
-- The set-up checks that turn a feature on (MultiRoomInvoiceRepository.IsSetUpAsync, ReceptionRepository.HasCheckInColumnsAsync /
-- HasTourColumnsAsync) stay in the C#. The procedures that "return the rows changed" keep NOCOUNT OFF: the C# reads ExecuteNonQuery's count.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (MRQ_*, Users/ROLE_01_receptionist included), after
-- SQLMOVE_25, before the API version that calls these. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- The rent lines (ChargeTypeId 1, in SortOrder, Id) of a multi-room invoice: room lines and the "Discount on total" line.
-- Empty when no line of the invoice has a room (a single-room invoice).
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceLines_GetRoomLines
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT l.BookingDetailId, COALESCE(s.Name, bd.SpaceName) AS SpaceName, l.Description, l.Quantity, l.UnitPrice, l.DiscountAmount
    FROM dbo.WN_InvoiceLines l WITH (NOLOCK)
    LEFT JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = l.BookingDetailId
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = bd.SpaceId
    WHERE l.InvoiceId = @Id AND l.ChargeTypeId = 1
      AND EXISTS (SELECT 1 FROM dbo.WN_InvoiceLines x WITH (NOLOCK) WHERE x.InvoiceId = @Id AND x.BookingDetailId IS NOT NULL)
    ORDER BY l.SortOrder, l.Id;
END;
GO

-- Tours booked for the day. Own branches plus the inquiries without a branch, as the Tour Inquiries list.
CREATE OR ALTER PROCEDURE dbo.WN_Reception_GetTours
    @Day  DATETIME2,
    @Locs NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.PublicId, c.Name, c.PhoneNumber, c.Email, c.StatusId, l.Name AS LocationName,
          c.PreferredDate, c.PreferredTime
     FROM dbo.WN_Contacts c WITH (NOLOCK)
     LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = c.LocationId
    WHERE c.ContactType = N'book_tour'
      AND c.PreferredDate = @Day
      AND (@Locs IS NULL OR c.LocationId IS NULL OR c.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
    ORDER BY c.CreatedOn DESC;
END;
GO

-- Meeting-room bookings (space category 2) that overlap @From..@To.
CREATE OR ALTER PROCEDURE dbo.WN_Reception_GetMeetingBookings
    @From DATETIME2,
    @To   DATETIME2,
    @Locs NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id, b.SpaceId, s.Name AS SpaceName, s.LocationId, b.UserId, u.Name AS CustomerName,
          b.StartOn, b.EndOn, b.BookingStatusId, b.IsFree, cb.Name AS BookedBy,
          b.MeetingCheckedInAt AS CheckedInAt, b.MeetingCheckedOutAt AS CheckedOutAt
     FROM dbo.WN_Bookings b WITH (NOLOCK)
     JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
     LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
     LEFT JOIN dbo.WN_Users cb WITH (NOLOCK) ON cb.Id = b.CreatedById
    WHERE b.IsDeleted = 0 AND st.CategoryId = 2 AND b.BookingStatusId IN (1, 2, 5, 6, 33)
      AND b.StartOn < @To AND b.EndOn > @From AND (@Locs IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
    ORDER BY b.StartOn, b.Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Reception_GetMeetingBooking
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id, b.SpaceId, s.Name AS SpaceName, s.LocationId, b.UserId, u.Name AS CustomerName,
         b.StartOn, b.EndOn, b.BookingStatusId, b.IsFree, cb.Name AS BookedBy,
         b.MeetingCheckedInAt AS CheckedInAt, b.MeetingCheckedOutAt AS CheckedOutAt
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = b.UserId
    LEFT JOIN dbo.WN_Users cb WITH (NOLOCK) ON cb.Id = b.CreatedById WHERE b.Id = @Id AND b.IsDeleted = 0 AND st.CategoryId = 2;
END;
GO

-- Only a confirmed booking that is not checked in yet. NOCOUNT stays OFF: the C# reads the rows changed.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetMeetingCheckIn
    @At DATETIME2,
    @By INT,
    @Id INT
AS
BEGIN
    UPDATE dbo.WN_Bookings SET MeetingCheckedInAt = @At, MeetingCheckedInById = @By
    WHERE Id = @Id AND IsDeleted = 0 AND BookingStatusId = 33 AND MeetingCheckedInAt IS NULL;
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetMeetingCheckOut
    @At DATETIME2,
    @By INT,
    @Id INT
AS
BEGIN
    UPDATE dbo.WN_Bookings SET MeetingCheckedOutAt = @At, MeetingCheckedOutById = @By
    WHERE Id = @Id AND IsDeleted = 0 AND MeetingCheckedInAt IS NOT NULL AND MeetingCheckedOutAt IS NULL;
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed.
CREATE OR ALTER PROCEDURE dbo.WN_Contacts_SaveTourExtras
    @D  DATE,
    @T  NVARCHAR(20),
    @C  NVARCHAR(200),
    @S  NVARCHAR(100),
    @Id INT
AS
BEGIN
    UPDATE dbo.WN_Contacts SET PreferredDate = @D, PreferredTime = @T, Company = @C, SpaceType = @S WHERE Id = @Id;
END;
GO
