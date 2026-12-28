-- =====================================================================================================================
-- SQLMOVE_25: batch 25 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- BookingRoomsRepository.cs (multi-room bookings, MRQ), CombinedInvoiceRepository.cs (combined invoices, CMB) and
-- AccessOfficerRepository.Employees.cs (the Employees tab of the Access page). The statements the C# built for "installed or not"
-- (WN_vw_InvoiceBookings, WN_BookingRoomSchedule, WN_Invoice_ResolveAccounts, WN_Customers.KeepInvoicesSeparate, WN_BookingDetails.SpaceId,
-- WN_Quotations.DiscountMode) are written here in their installed form. 8 new procedures, each doing what the C# does today on a
-- database with every feature script:
--   dbo.WN_Bookings_IsMultiRoom              <- BookingRoomsRepository.IsMultiRoomAsync
--   dbo.WN_BookingDetails_IsMultiRoom        <- BookingRoomsRepository.IsMultiRoomDetailAsync
--   dbo.WN_Bookings_GetRooms                 <- BookingRoomsRepository.GetRoomsOfBookingsAsync (RoomsOfBookingsSql; @Ids: comma list of booking ids)
--   dbo.WN_Quotations_GetDiscountMode        <- BookingRoomsRepository.IsMultiRoomQuotationAsync
--   dbo.WN_Combine_GetSettings               <- CombinedInvoiceRepository.GetSettingsAsync (the switch and the customer's "keep separate")
--   dbo.WN_Combine_GetCandidates             <- CombinedInvoiceRepository.GetCandidatesAsync
--   dbo.WN_Combine_GetPreviewRows            <- CombinedInvoiceRepository.GetPreviewRowsAsync
--   dbo.WN_AccessOfficer_GetEmployees        <- AccessOfficerRepository.EmployeesAsync
-- The set-up checks that turn a feature on (BookingRoomsRepository.IsSetUpAsync, CombinedInvoiceRepository.IsSetUpAsync) stay in the C#.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (MRQ_*, CMB_* included), before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_IsMultiRoom
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @Id AND DiscountMode IS NOT NULL) THEN 1 ELSE 0 END
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_BookingDetails_IsMultiRoom
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                        JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = d.BookingGuid WHERE d.Id = @Id AND b.DiscountMode IS NOT NULL) THEN 1 ELSE 0 END
END;
GO

-- The rooms of the given bookings. A room's name and code fall back to the detail row's own.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetRooms
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT b.Id, b.DiscountMode, b.DiscountPercent, d.Id AS BookingDetailId, d.SpaceId, COALESCE(s.Name, d.SpaceName) AS SpaceName, COALESCE(s.Code, d.SpaceCode) AS SpaceCode, d.Seats, d.MonthlyRent,
                        d.DiscountType, d.DiscountValue, d.RoomStatus, d.RoomEndDate
                    FROM dbo.WN_Bookings b WITH (NOLOCK)
                    JOIN dbo.WN_BookingDetails d WITH (NOLOCK) ON d.BookingGuid = b.IdGUID
                    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = d.SpaceId
                    WHERE b.Id IN (SELECT Id FROM @L) AND b.DiscountMode IS NOT NULL AND d.SpaceId IS NOT NULL AND ISNULL(d.IsDeleted, 0) = 0
                    ORDER BY b.Id, d.Id
END;
GO

-- A quotation is multi-room when it has a DiscountMode (the C# reads "not NULL").
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetDiscountMode
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT DiscountMode FROM dbo.WN_Quotations WITH (NOLOCK) WHERE Id = @Id
END;
GO

-- 1st column: the CombineInvoices switch. 2nd: the customer keeps invoices separate (0 when @Code is blank).
CREATE OR ALTER PROCEDURE dbo.WN_Combine_GetSettings
    @Code NVARCHAR(50) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT (SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BillingSettings WITH (NOLOCK)
                    WHERE SettingKey = N'CombineInvoices' AND LOWER(LTRIM(RTRIM(SettingValue))) IN (N'true', N'1')) THEN 1 ELSE 0 END) AS CombineInvoices,
           CASE WHEN NULLIF(@Code, N'') IS NULL THEN 0 ELSE CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Customers WITH (NOLOCK) WHERE Code = @Code AND KeepInvoicesSeparate = 1) THEN 1 ELSE 0 END END AS KeepInvoicesSeparate
END;
GO

-- The rules' inputs (one row per booking) for the booking and the customer's other running monthly bookings.
-- A running monthly booking, as WN_Billing_GetDueBookings: not deleted, an active status, not a day pass, not ended by @Today.
-- A multi-room booking's rent rows may be per room only (WN_BookingRoomSchedule, MRQ stage 3).
-- The receivable account WN_Invoices_Insert would post to: dbo.WN_Invoice_ResolveAccounts (CMB_40, step h on the rent-schedule path).
CREATE OR ALTER PROCEDURE dbo.WN_Combine_GetCandidates
    @BookingId INT,
    @Today     DATE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Code NVARCHAR(50) = (SELECT NULLIF(LTRIM(RTRIM(CustomerCode)), N'') FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @BookingId);
    SELECT b.Id AS BookingId, b.CustomerCode, loc.LocationId, b.BookingStatusId, b.EndOn, b.BookingKind,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) OR EXISTS (SELECT 1 FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK) WHERE rs.BookingId = b.Id) THEN 1 ELSE 0 END AS HasRentSchedule,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
                              WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
                                AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7)) THEN 1 ELSE 0 END AS FirstInvoiceMade,
           CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodStart ELSE rnx.PeriodStart END AS NextPeriodStart,
           CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodEnd ELSE rnx.PeriodEnd END AS NextPeriodEnd,
           ISNULL(NULLIF(b.BillingPeriodMonths, 0), 3) AS BillingCycleMonths,
           CAST(ISNULL(b.SendWHTInvoice, 0) AS INT) AS SendsWhtInvoice, b.WHTaxId,
           ra.AccountReceivableId AS ReceivableAccountId,
           (SELECT TOP 1 np.ExitDate FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
             WHERE np.BookingId = b.Id AND np.Status = 'Issued' AND np.ExitDate IS NOT NULL ORDER BY np.Id DESC) AS NoticeExitDate
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    LEFT JOIN dbo.WN_Floors f WITH (NOLOCK) ON f.Id = b.FloorId
    CROSS APPLY (SELECT COALESCE(s.LocationId, f.LocationId) AS LocationId) loc
    OUTER APPLY (
        SELECT MAX(NULLIF(m.AccountReceivableId, 0)) AS AccountReceivableId
        FROM dbo.WN_ChargeTypeAccountMapping m WITH (NOLOCK)
        WHERE m.LocationId = loc.LocationId AND m.ChargeTypeId = 1
          AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today)) map
    OUTER APPLY (
        SELECT TOP 1 bs.PeriodStart, bs.PeriodEnd
        FROM dbo.WN_BookingSchedule bs WITH (NOLOCK)
        LEFT JOIN dbo.WN_Invoices si WITH (NOLOCK) ON si.Id = bs.InvoiceId
        WHERE bs.BookingId = b.Id AND (bs.InvoiceId IS NULL OR ISNULL(si.StatusId, 0) IN (5, 40, 86))
        ORDER BY bs.RowNo) bnx
    OUTER APPLY (
        SELECT TOP 1 rs.PeriodStart, rs.PeriodEnd
        FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
        LEFT JOIN dbo.WN_Invoices ri WITH (NOLOCK) ON ri.Id = rs.InvoiceId
        WHERE rs.BookingId = b.Id AND (rs.InvoiceId IS NULL OR ISNULL(ri.StatusId, 0) IN (5, 40, 86))
        ORDER BY rs.PeriodStart, rs.RowNo) rnx
    OUTER APPLY dbo.WN_Invoice_ResolveAccounts(b.Id, @Today) ra
    WHERE b.Id = @BookingId
       OR (@Code IS NOT NULL AND b.CustomerCode = @Code AND ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
           AND ISNULL(b.BookingKind, N'') <> N'DayPass'
           AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) > @Today))
    ORDER BY b.Id;
END;
GO

-- The preview: the rules' inputs plus the customer, location and room, for every running monthly booking.
-- Only customers with two or more running monthly bookings: anyone else cannot be on a combined invoice.
CREATE OR ALTER PROCEDURE dbo.WN_Combine_GetPreviewRows
    @Today DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT b.Id AS BookingId, b.CustomerCode, loc.LocationId, b.BookingStatusId, b.EndOn, b.BookingKind,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) OR EXISTS (SELECT 1 FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK) WHERE rs.BookingId = b.Id) THEN 1 ELSE 0 END AS HasRentSchedule,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
                              WHERE i.BookingId = b.Id AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
                                AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7)) THEN 1 ELSE 0 END AS FirstInvoiceMade,
           CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodStart ELSE rnx.PeriodStart END AS NextPeriodStart,
           CASE WHEN bnx.PeriodStart IS NOT NULL THEN bnx.PeriodEnd ELSE rnx.PeriodEnd END AS NextPeriodEnd,
           ISNULL(NULLIF(b.BillingPeriodMonths, 0), 3) AS BillingCycleMonths,
           CAST(ISNULL(b.SendWHTInvoice, 0) AS INT) AS SendsWhtInvoice, b.WHTaxId,
           ra.AccountReceivableId AS ReceivableAccountId,
           (SELECT TOP 1 np.ExitDate FROM dbo.WN_NoticePeriods np WITH (NOLOCK)
             WHERE np.BookingId = b.Id AND np.Status = 'Issued' AND np.ExitDate IS NOT NULL ORDER BY np.Id DESC) AS NoticeExitDate,
           LTRIM(RTRIM(CONCAT(cu.FirstName, N' ', cu.LastName))) AS CustomerName, cu.Company AS CustomerCompany,
           l.Name AS LocationName, ISNULL(NULLIF(s.Name, N''), s.Code) AS SpaceName, CAST(ISNULL(cu.KeepInvoicesSeparate, 0) AS INT) AS KeepsSeparate
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    LEFT JOIN dbo.WN_Floors f WITH (NOLOCK) ON f.Id = b.FloorId
    CROSS APPLY (SELECT COALESCE(s.LocationId, f.LocationId) AS LocationId) loc
    OUTER APPLY (
        SELECT MAX(NULLIF(m.AccountReceivableId, 0)) AS AccountReceivableId
        FROM dbo.WN_ChargeTypeAccountMapping m WITH (NOLOCK)
        WHERE m.LocationId = loc.LocationId AND m.ChargeTypeId = 1
          AND m.EffectiveFrom <= @Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo >= @Today)) map
    OUTER APPLY (
        SELECT TOP 1 bs.PeriodStart, bs.PeriodEnd
        FROM dbo.WN_BookingSchedule bs WITH (NOLOCK)
        LEFT JOIN dbo.WN_Invoices si WITH (NOLOCK) ON si.Id = bs.InvoiceId
        WHERE bs.BookingId = b.Id AND (bs.InvoiceId IS NULL OR ISNULL(si.StatusId, 0) IN (5, 40, 86))
        ORDER BY bs.RowNo) bnx
    OUTER APPLY (
        SELECT TOP 1 rs.PeriodStart, rs.PeriodEnd
        FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
        LEFT JOIN dbo.WN_Invoices ri WITH (NOLOCK) ON ri.Id = rs.InvoiceId
        WHERE rs.BookingId = b.Id AND (rs.InvoiceId IS NULL OR ISNULL(ri.StatusId, 0) IN (5, 40, 86))
        ORDER BY rs.PeriodStart, rs.RowNo) rnx
    OUTER APPLY dbo.WN_Invoice_ResolveAccounts(b.Id, @Today) ra
    OUTER APPLY (SELECT TOP 1 c0.FirstName, c0.LastName, c0.Company, c0.KeepInvoicesSeparate
                 FROM dbo.WN_Customers c0 WITH (NOLOCK) WHERE c0.Code = b.CustomerCode ORDER BY c0.Id) cu
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = loc.LocationId
    WHERE ISNULL(b.IsDeleted, 0) = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
           AND ISNULL(b.BookingKind, N'') <> N'DayPass'
           AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) > @Today)
       AND b.CustomerCode IN (SELECT b2.CustomerCode FROM dbo.WN_Bookings b2 WITH (NOLOCK)
                              WHERE NULLIF(LTRIM(RTRIM(b2.CustomerCode)), N'') IS NOT NULL AND ISNULL(b2.IsDeleted, 0) = 0 AND b2.BookingStatusId IN (1, 2, 5, 33)
           AND ISNULL(b2.BookingKind, N'') <> N'DayPass'
           AND (b2.EndOn IS NULL OR CAST(b2.EndOn AS DATE) > @Today)
                              GROUP BY b2.CustomerCode HAVING COUNT(*) >= 2)
    ORDER BY b.Id;
END;
GO

-- The Employees tab of the Access page: every person on a confirmed, running booking of the caller's locations.
-- Same people, bookings, location and customer rules as dbo.WN_AccessOfficer_Lookup (AO_01), for everyone at once.
-- Added on / by: the customer's request (WN_BookingEmployeeRequests) for this booking and person, if any.
-- Stage 6 (multi-room bookings): the Room column and its location come from the detail's own room (WN_BookingDetails.SpaceId, MRQ_03),
-- so rooms 2..n of a multi-room booking show their own name; a single-room detail has no SpaceId and keeps b.SpaceId.
CREATE OR ALTER PROCEDURE dbo.WN_AccessOfficer_GetEmployees
    @LocationIds NVARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Today DATE = CAST(SYSDATETIMEOFFSET() AT TIME ZONE 'Pakistan Standard Time' AS DATE);
    DECLARE @All BIT = CASE WHEN NULLIF(LTRIM(RTRIM(@LocationIds)), N'') IS NULL THEN 1 ELSE 0 END;
    DECLARE @Scope TABLE (Id INT PRIMARY KEY);
    INSERT INTO @Scope (Id)
    SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(@LocationIds, N''), N',') WHERE TRY_CAST(value AS INT) > 0;
    DECLARE @M TABLE (BookingDetailId INT NOT NULL, PersonId INT NOT NULL, OnRoom BIT NOT NULL, PRIMARY KEY (BookingDetailId, PersonId));
    INSERT INTO @M (BookingDetailId, PersonId, OnRoom)
    SELECT ba.BookingDetailId, ba.PersonId, 1
      FROM dbo.WN_BookingAttendants ba WITH (NOLOCK)
     WHERE ba.AssignedTo IS NULL OR ba.AssignedTo >= @Today
     GROUP BY ba.BookingDetailId, ba.PersonId;
    INSERT INTO @M (BookingDetailId, PersonId, OnRoom)
    SELECT x.BookingDetailId, x.PersonId, 0
      FROM (SELECT COALESCE(r.BookingDetailId, rl.Id) AS BookingDetailId, r.PersonId
              FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK)
              JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = r.BookingId
             OUTER APPLY (SELECT TOP 1 d.Id FROM dbo.WN_BookingDetails d WITH (NOLOCK)
                           WHERE d.BookingGuid = b.IdGUID AND ISNULL(d.IsDeleted, 0) = 0
                           ORDER BY CASE WHEN d.FeeType LIKE N'%Rent%' THEN 0 ELSE 1 END, d.Id DESC) rl
             WHERE r.Status = N'Pending') x
     WHERE x.BookingDetailId IS NOT NULL
       AND NOT EXISTS (SELECT 1 FROM @M m WHERE m.BookingDetailId = x.BookingDetailId AND m.PersonId = x.PersonId)
     GROUP BY x.BookingDetailId, x.PersonId;
    SELECT m.PersonId, p.Name, p.IdType, p.IdNumber, p.Phone, p.Email,
           COALESCE(cu.Customer, NULLIF(LTRIM(RTRIM(bd.CustomerName)), N''), bd.CustomerEmail) AS Customer,
           b.Id AS BookingId, m.BookingDetailId,
           COALESCE(NULLIF(LTRIM(RTRIM(s.Name)), N''), NULLIF(LTRIM(RTRIM(bd.SpaceName)), N''), bd.SpaceCode) AS Room,
           bd.SpaceCode, bd.SpaceName, s.LocationId, l.Name AS Location,
           COALESCE(bd.StartDateTime, b.StartOn) AS StartOn,
           req.AddedAt, req.AddedByEmail, CAST(CASE WHEN req.Id IS NULL THEN 0 ELSE 1 END AS BIT) AS AddedByCustomer,
           m.OnRoom,
           CAST(CASE WHEN m.OnRoom = 1 THEN ISNULL(acc.IsEnabled, 1) ELSE 0 END AS BIT) AS AccessEnabled,
           hpm.MachineID AS MachineId
      FROM @M m
      JOIN dbo.WN_BookingDetails bd WITH (NOLOCK) ON bd.Id = m.BookingDetailId
      JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.IdGUID = bd.BookingGuid
      JOIN dbo.WN_Persons p WITH (NOLOCK) ON p.PersonId = m.PersonId
      LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = COALESCE(bd.SpaceId, b.SpaceId)
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
      LEFT JOIN dbo.WN_HIK_PersonMap hpm WITH (NOLOCK) ON hpm.PersonId = m.PersonId
     OUTER APPLY (SELECT TOP 1 a.IsEnabled FROM dbo.WN_AccessStatus a WITH (NOLOCK)
                   WHERE a.BookingDetailId = m.BookingDetailId AND a.PersonId = m.PersonId ORDER BY a.Id DESC) acc
     OUTER APPLY (SELECT TOP 1 r.Id, r.AddedAt, u.Email AS AddedByEmail
                    FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK)
                    LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = r.AddedByUserId
                   WHERE r.BookingId = b.Id AND r.PersonId = m.PersonId
                   ORDER BY r.Id DESC) req
     OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(LTRIM(RTRIM(c.Company)), N''),
                                        NULLIF(LTRIM(RTRIM(CONCAT(c.FirstName, N' ', c.LastName))), N''), c.Email) AS Customer
                    FROM dbo.WN_Customers c WITH (NOLOCK)
                   WHERE (NULLIF(b.CustomerCode, N'') IS NOT NULL AND c.Code = b.CustomerCode)
                      OR (NULLIF(b.CustomerCode, N'') IS NULL AND c.UserId = b.UserId)
                   ORDER BY c.Id) cu
     WHERE b.BookingStatusId = 33 AND ISNULL(b.IsDeleted, 0) = 0 AND ISNULL(bd.IsDeleted, 0) = 0
       AND COALESCE(bd.EndDateTime, b.EndOn) >= @Today
       AND (@All = 1 OR s.LocationId IN (SELECT Id FROM @Scope))
     ORDER BY req.AddedAt DESC, COALESCE(bd.StartDateTime, b.StartOn) DESC, m.BookingDetailId DESC, m.PersonId;
END;
GO
