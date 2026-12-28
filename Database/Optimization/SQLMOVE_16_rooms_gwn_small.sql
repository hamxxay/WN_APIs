-- =====================================================================================================================
-- SQLMOVE_16: batch 16 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- GwnRepository (Grandstream, GWN_01), QuotationRoomsRepository (MRQ_01), BookingRoomsRepository (MRQ_03 / MRQ_04),
-- CustomerOpeningBalanceRepository (reads), ListFilterRepository (two customer reads) and DiscountCapsRepository (locations).
-- 24 new procedures, each doing what the C# does today:
--   Grandstream:
--   dbo.WN_GWN_NetworkLocations_GetAll               <- GwnRepository.GetNetworkLocationsAsync
--   dbo.WN_GWN_NetworkLocations_DeleteByNetwork      <- SetNetworkLocationsAsync (the old rows of the network)
--   dbo.WN_GWN_NetworkLocations_Insert               <- SetNetworkLocationsAsync (one row per location)
--   dbo.WN_GWN_ClientAliases_GetAll                  <- GetAliasesAsync
--   dbo.WN_GWN_ClientAliases_Set                     <- SetAliasAsync (update, else insert: rule 5, UPDLOCK / HOLDLOCK)
--   dbo.WN_GWN_ClientAliases_Delete                  <- DeleteAliasAsync
--   dbo.WN_GWN_ActionLog_Insert                      <- AddActionAsync
--   dbo.WN_GWN_ActionLog_GetList                     <- GetActionsAsync (@NetworkId NULL = every network; rule 3, RECOMPILE)
--   Multi-room quotation:
--   dbo.WN_QuotationRooms_Insert                     <- QuotationRoomsRepository.SaveAsync (returns the new room's id)
--   dbo.WN_QuotationRooms_GetByQuotation             <- GetAsync
--   dbo.WN_QuotationRoomSchedule_GetByQuotation      <- GetRowsAsync
--   dbo.WN_QuotationRooms_SetDiscountBySpace         <- ReplaceRoomsAsync (returns the room's id; no row = not a room of the quotation)
--   dbo.WN_QuotationRoomSchedule_DeleteByRoom        <- ReplaceRoomsAsync
--   dbo.WN_QuotationRoomSchedule_Insert              <- SaveAsync, ReplaceRoomsAsync (InsertRowsAsync)
--   Multi-room booking:
--   dbo.WN_BookingRooms_IsHeldAsExtraRoom            <- BookingRoomsRepository.IsHeldAsExtraRoomAsync
--   dbo.WN_BookingRoomSchedule_GetRowsForOfferRemoval <- RemoveOfferFromRoomRowsAsync (the read)
--   dbo.WN_BookingRoomSchedule_RemoveOffer           <- RemoveOfferFromRoomRowsAsync (one row's figures without the offer)
--   Opening balances, lists, discount caps:
--   dbo.WN_CustomerOpening_GetCustomer               <- CustomerOpeningBalanceRepository.GetCustomerAsync
--   dbo.WN_CustomerOpening_GetLocations              <- GetLocationsAsync
--   dbo.WN_CustomerOpeningEntries_GetByCustomer      <- GetEntriesAsync
--   dbo.WN_CustomerOpeningEntries_GetOpenInvoices    <- GetOpenInvoicesAsync
--   dbo.WN_Customers_CountAll                        <- ListFilterRepository.CountAllCustomersAsync (rule 3, RECOMPILE)
--   dbo.WN_Customers_GetWithActiveBookings           <- GetCustomersWithActiveBookingsAsync (rule 3, RECOMPILE)
--   dbo.WN_Locations_GetActiveIdName                 <- DiscountCapsRepository.GetLocationsAsync
-- Reused, no new procedure (rule 2): the audit identity of DiscountCapsRepository, OffersRepository and ServiceSwitchRepository
--   (SetAuditContextAsync, the same statement in all three) is dbo.WN_SessionContext_Set (SQLMOVE_01) with
--   @UserIdOrGuid NULL; SET QUOTED_IDENTIFIER / ANSI_NULLS stay on the connection in the same command.
-- Not moved (rule 8): QuotationRoomsRepository.IsSetUpAsync, the DiscountMode update of SaveAsync and GetDiscountModeAsync
--   (WN_Quotations.DiscountMode, MRQ_01). BookingRoomsRepository: IsSetUpAsync, HasRoomColumnsAsync, IsMultiRoomAsync,
--   IsMultiRoomDetailAsync, RoomsOfBookingsSql and IsMultiRoomQuotationAsync (WN_Bookings.DiscountMode, WN_BookingDetails.RoomStatus /
--   RoomEndDate, WN_Quotations.DiscountMode). SpaceHoldCheck (its SQL is built for "WN_BookingRooms installed or not" and names
--   RoomEndDate). DiscountCapsRepository: the reads and the update (the optional UpdatedBy / UpdatedAt columns). ListFilterRepository:
--   the two OBJECT_DEFINITION checks. CustomerOpeningBalanceRepository.IsInstalledAsync. BookingEmployeeRepository.GetHistoryAsync
--   (each source catches 207 / 208, batch 10).
-- The writes run inside the caller's transaction, as before. The new tables and dbo.WN_BookingRooms are GWN_01's, MRQ_01's, MRQ_03's
-- and MRQ_04's; a procedure naming one that is not there yet is still created and raises 208 when it runs, as the text did.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_16_rooms_gwn_small.json.
--
-- RUN ORDER: after SQLMOVE_15, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 24 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- ---- Grandstream ------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_GWN_NetworkLocations_GetAll
AS
BEGIN
    SET NOCOUNT ON;
    SELECT NetworkId, LocationId, NetworkName FROM dbo.WN_GWN_NetworkLocations WITH (NOLOCK) ORDER BY NetworkId, LocationId;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_GWN_NetworkLocations_DeleteByNetwork
    @NetworkId BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_GWN_NetworkLocations WHERE NetworkId = @NetworkId;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_GWN_NetworkLocations_Insert
    @NetworkId BIGINT,
    @LocationId INT,
    @NetworkName NVARCHAR(200) = NULL,
    @UpdatedBy NVARCHAR(256) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_GWN_NetworkLocations (NetworkId, LocationId, NetworkName, UpdatedBy, UpdatedAt)
    VALUES (@NetworkId, @LocationId, @NetworkName, @UpdatedBy, SYSUTCDATETIME());
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_GWN_ClientAliases_GetAll
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Mac, Alias FROM dbo.WN_GWN_ClientAliases WITH (NOLOCK);
END;
GO
-- A client's name: updated when the MAC has one, else inserted (rule 5, as dbo.WN_EmailSenders_Save; no transaction around it, as
-- before: two first saves of one MAC at the same moment can still meet the primary key, as they did).
CREATE OR ALTER PROCEDURE dbo.WN_GWN_ClientAliases_Set
    @Mac CHAR(17),
    @Alias NVARCHAR(100),
    @By NVARCHAR(256) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_GWN_ClientAliases WITH (UPDLOCK, HOLDLOCK) SET Alias = @Alias, UpdatedBy = @By, UpdatedAt = SYSUTCDATETIME() WHERE Mac = @Mac;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.WN_GWN_ClientAliases (Mac, Alias, UpdatedBy, UpdatedAt) VALUES (@Mac, @Alias, @By, SYSUTCDATETIME());
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_GWN_ClientAliases_Delete
    @Mac CHAR(17)
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_GWN_ClientAliases WHERE Mac = @Mac;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_GWN_ActionLog_Insert
    @NetworkId BIGINT,
    @Action NVARCHAR(30),
    @Target NVARCHAR(64),
    @ByEmail NVARCHAR(256) = NULL,
    @ByUserId INT = NULL,
    @Ok BIT,
    @Message NVARCHAR(500) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_GWN_ActionLog (NetworkId, Action, Target, ByEmail, ByUserId, Ok, Message)
    VALUES (@NetworkId, @Action, @Target, @ByEmail, @ByUserId, @Ok, @Message);
END;
GO
-- The latest @Top actions, of one network or (@NetworkId NULL) of all.
CREATE OR ALTER PROCEDURE dbo.WN_GWN_ActionLog_GetList
    @Top INT,
    @NetworkId BIGINT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (@Top) Id, NetworkId, Action, Target, ByEmail, ByUserId, Ok, Message, CreatedAt
      FROM dbo.WN_GWN_ActionLog WITH (NOLOCK)
     WHERE @NetworkId IS NULL OR NetworkId = @NetworkId
     ORDER BY Id DESC
    OPTION (RECOMPILE);
END;
GO
-- ---- Multi-room quotation ---------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRooms_Insert
    @Q INT,
    @Sort INT,
    @Space INT,
    @Off INT = NULL,
    @Seats INT,
    @PSP DECIMAL(18,2),
    @MP DECIMAL(18,2),
    @Cap DECIMAL(9,4),
    @DT NVARCHAR(20) = NULL,
    @DV DECIMAL(18,4) = NULL,
    @SD DECIMAL(18,2)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationRooms (QuotationId, SortOrder, SpaceId, OfferingTypeId, Seats, PerSeatPrice, MonthlyPrice,
        MaxDiscountPercent, DiscountType, DiscountValue, SecurityDeposit)
    OUTPUT INSERTED.Id
    VALUES (@Q, @Sort, @Space, @Off, @Seats, @PSP, @MP, @Cap, @DT, @DV, @SD);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRooms_GetByQuotation
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT r.Id, r.SortOrder, r.SpaceId, s.Name, s.Code, r.OfferingTypeId, r.Seats, r.PerSeatPrice, r.MonthlyPrice,
           r.MaxDiscountPercent, r.DiscountType, r.DiscountValue, r.SecurityDeposit
    FROM dbo.WN_QuotationRooms r WITH (NOLOCK)
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = r.SpaceId
    WHERE r.QuotationId = @Id ORDER BY r.SortOrder;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRoomSchedule_GetByQuotation
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.QuotationRoomId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent,
           s.DiscountType, s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total
    FROM dbo.WN_QuotationRoomSchedule s WITH (NOLOCK)
    JOIN dbo.WN_QuotationRooms r WITH (NOLOCK) ON r.Id = s.QuotationRoomId
    WHERE r.QuotationId = @Id ORDER BY s.QuotationRoomId, s.RowNo;
END;
GO
-- The room of the quotation on @Space takes the new discount and deposit; returns its id (no row: not a room of the quotation).
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRooms_SetDiscountBySpace
    @DT NVARCHAR(20) = NULL,
    @DV DECIMAL(18,4) = NULL,
    @SD DECIMAL(18,2),
    @Q INT,
    @Space INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_QuotationRooms SET DiscountType = @DT, DiscountValue = @DV, SecurityDeposit = @SD
    OUTPUT INSERTED.Id WHERE QuotationId = @Q AND SpaceId = @Space;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRoomSchedule_DeleteByRoom
    @R INT
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_QuotationRoomSchedule WHERE QuotationRoomId = @R;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_QuotationRoomSchedule_Insert
    @R INT,
    @RowNo INT,
    @PS DATE,
    @PE DATE,
    @F DECIMAL(9,6),
    @MR DECIMAL(18,2),
    @SC DECIMAL(18,2),
    @RR DECIMAL(18,2),
    @DT NVARCHAR(20),
    @DV DECIMAL(18,4),
    @DA DECIMAL(18,2),
    @OD DECIMAL(18,2) = NULL,
    @RAD DECIMAL(18,2),
    @Tax DECIMAL(18,2),
    @SD DECIMAL(18,2) = NULL,
    @Tot DECIMAL(18,2)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationRoomSchedule (QuotationRoomId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent,
        ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, OfferDiscount, RentAfterDiscount, Tax, SecurityDeposit, Total)
    VALUES (@R, @RowNo, @PS, @PE, @F, @MR, @SC, @RR, @DT, @DV, @DA, @OD, @RAD, @Tax, @SD, @Tot);
END;
GO
-- ---- Multi-room booking -----------------------------------------------------------------------------------------------
-- 1 when @s is an extra room (not the main space) of another live booking overlapping @from..@to, else 0.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRooms_IsHeldAsExtraRoom
    @s INT,
    @from DATETIME2,
    @to DATETIME2,
    @except INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings b WITH (NOLOCK)
            JOIN dbo.WN_BookingRooms(NULL) br ON br.BookingId = b.Id
            WHERE br.SpaceId = @s AND br.SpaceId <> b.SpaceId AND b.IsDeleted = 0 AND b.BookingStatusId IN (1, 2, 5, 33)
              AND @from < br.EndDate AND @to > br.StartDate AND (@except IS NULL OR b.Id <> @except)) THEN 1 ELSE 0 END;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetRowsForOfferRemoval
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT BookingDetailId, RowNo, MonthlyRent, DiscountType, DiscountValue, Tax, ISNULL(SecurityDeposit, 0) AS SecurityDeposit FROM dbo.WN_BookingRoomSchedule
    WHERE BookingId = @b ORDER BY BookingDetailId, RowNo;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_RemoveOffer
    @d INT,
    @n INT,
    @DA DECIMAL(18,2),
    @RAD DECIMAL(18,2),
    @SD DECIMAL(18,2) = NULL,
    @Tot DECIMAL(18,2)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingRoomSchedule SET DiscountAmount = @DA, RentAfterDiscount = @RAD, OfferDiscount = NULL,
           SecurityDeposit = @SD, Total = @Tot WHERE BookingDetailId = @d AND RowNo = @n;
END;
GO
-- ---- Opening balances -------------------------------------------------------------------------------------------------
-- Default location: the customer's latest booking (by code or user account), else their user account's location.
CREATE OR ALTER PROCEDURE dbo.WN_CustomerOpening_GetCustomer
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT cu.Id, cu.Code, cu.UserId,
           COALESCE((SELECT TOP 1 s.LocationId
                       FROM dbo.WN_Bookings b WITH (NOLOCK)
                       JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
                      WHERE (b.CustomerCode = cu.Code OR (cu.UserId IS NOT NULL AND b.UserId = cu.UserId))
                        AND ISNULL(b.IsDeleted, 0) = 0
                      ORDER BY b.Id DESC),
                    (SELECT u.LocationId FROM dbo.WN_Users u WITH (NOLOCK) WHERE u.Id = cu.UserId)) AS DefaultLocationId
      FROM dbo.WN_Customers cu WITH (NOLOCK)
     WHERE cu.Id = @id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_CustomerOpening_GetLocations
AS
BEGIN
    SET NOCOUNT ON;
    SELECT l.Id, CAST(l.Name AS NVARCHAR(200)) AS Name, l.CompanyId
      FROM dbo.WN_Locations l WITH (NOLOCK)
     WHERE l.CompanyId IS NOT NULL AND l.BranchId IS NOT NULL AND ISNULL(l.IsActive, 1) = 1
     ORDER BY l.Name;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_CustomerOpeningEntries_GetByCustomer
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
    SELECT e.Id, e.EntryDate, e.Description, e.EntryType, e.Amount, e.LocationId, CAST(l.Name AS NVARCHAR(200)) AS LocationName,
           e.InvoiceId, i.InvoiceNumber, LTRIM(RTRIM(os.Description)) AS InvoiceStatus,
           ISNULL(i.GrandTotal, 0) AS InvoiceGrandTotal, ISNULL(i.PaidTotal, 0) AS InvoicePaidTotal,
           CAST(CASE WHEN i.Id IS NOT NULL AND ISNULL(i.StatusId, 0) IN (5, 40, @CancelledId) THEN 1 ELSE 0 END AS BIT) AS InvoiceCancelled,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_FeeReceipts fr WITH (NOLOCK) WHERE fr.InvoiceIdGUID = i.PublicId AND fr.Status = 1)
                     THEN 1 ELSE 0 END AS BIT) AS InvoiceHasActiveReceipts,
           (SELECT STRING_AGG(CAST(fr.Code AS NVARCHAR(MAX)), N', ') WITHIN GROUP (ORDER BY fr.Id)
              FROM dbo.WN_FeeReceipts fr WITH (NOLOCK)
             WHERE fr.Id IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(ISNULL(e.FeeReceiptIds, ''), ','))) AS ReceiptCodes,
           e.CashAccountId, LTRIM(RTRIM(a.Description)) AS CashAccountName,
           cb.Name AS CreatedBy, e.CreatedOn, e.ReversedOn, rb.Name AS ReversedBy, e.ReversalVoucherId
      FROM dbo.WN_CustomerOpeningEntries e WITH (NOLOCK)
      LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = e.LocationId
      LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = e.InvoiceId
      LEFT JOIN dbo.OrderStatus os WITH (NOLOCK) ON os.Id = i.StatusId
      LEFT JOIN dbo.AccountsCOA a WITH (NOLOCK) ON a.Id = e.CashAccountId
      LEFT JOIN dbo.WN_Users cb WITH (NOLOCK) ON cb.Id = e.CreatedById
      LEFT JOIN dbo.WN_Users rb WITH (NOLOCK) ON rb.Id = e.ReversedById
     WHERE e.CustomerId = @id
     ORDER BY e.EntryDate, e.Id;
END;
GO
-- Same set as dbo.WN_CustomerOpeningEntries_Post applies a receipt to.
CREATE OR ALTER PROCEDURE dbo.WN_CustomerOpeningEntries_GetOpenInvoices
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @CancelledId INT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
    SELECT i.Id AS InvoiceId, i.InvoiceNumber, e.EntryDate, e.Id AS EntryId,
           ROUND(i.GrandTotal, 2) - ROUND(i.PaidTotal, 2) AS Balance
      FROM dbo.WN_CustomerOpeningEntries e WITH (NOLOCK)
      JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = e.InvoiceId
     WHERE e.CustomerId = @id AND e.ReversedOn IS NULL AND e.EntryType IN ('ServiceFee', 'Security')
       AND ISNULL(i.StatusId, 0) NOT IN (5, 40, @CancelledId)
       AND ROUND(i.GrandTotal, 2) - ROUND(i.PaidTotal, 2) > 0
     ORDER BY e.EntryDate, e.Id;
END;
GO
-- ---- Lists and discount caps ------------------------------------------------------------------------------------------
-- Every customer, or (@Search) those whose name, company, e-mail, code, phone or NTN contains it.
CREATE OR ALTER PROCEDURE dbo.WN_Customers_CountAll
    @Search NVARCHAR(255) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.WN_Customers c
    WHERE (@Search IS NULL OR
           c.FirstName LIKE '%' + @Search + '%' OR c.LastName LIKE '%' + @Search + '%' OR c.Company LIKE '%' + @Search + '%' OR
           c.Email LIKE '%' + @Search + '%' OR c.Code LIKE '%' + @Search + '%' OR c.PhoneNumber LIKE '%' + @Search + '%' OR
           c.NTN LIKE '%' + @Search + '%')
    OPTION (RECOMPILE);
END;
GO
-- Customers with a live booking that has not ended by @Today, in @LocationIds ("1,2,3"; NULL = every location).
CREATE OR ALTER PROCEDURE dbo.WN_Customers_GetWithActiveBookings
    @Today DATE,
    @LocationIds NVARCHAR(4000) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.Code, c.Company, LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))) AS Name, c.Email
    FROM dbo.WN_Customers c
    WHERE EXISTS (
        SELECT 1
        FROM dbo.WN_Bookings b
        LEFT JOIN dbo.WN_Spaces s ON s.Id = b.SpaceId
        WHERE b.CustomerCode = c.Code
          AND ISNULL(b.IsDeleted, 0) = 0
          AND b.BookingStatusId IN (1, 2, 5, 33)
          AND (b.EndOn IS NULL OR CAST(b.EndOn AS DATE) >= @Today)
          AND (@LocationIds IS NULL OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@LocationIds, ','))))
    ORDER BY COALESCE(NULLIF(LTRIM(RTRIM(c.Company)), ''), NULLIF(LTRIM(RTRIM(ISNULL(c.FirstName, '') + ' ' + ISNULL(c.LastName, ''))), ''), c.Email)
    OPTION (RECOMPILE);
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Locations_GetActiveIdName
AS
BEGIN
    SET NOCOUNT ON;
    SELECT Id, Name FROM dbo.WN_Locations WITH (NOLOCK) WHERE ISNULL(IsActive, 1) = 1 ORDER BY Id;
END;
GO
