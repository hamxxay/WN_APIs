-- =====================================================================================================================
-- SQLMOVE_17: batch 17 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- TransferRepository (space transfer requests, meeting rooms, deposit months), TransferCreditStore (TRF_02),
-- MultiRoomInvoiceRepository (MRQ_41 / MRQ_42) and CombinedInvoiceRepository (the CombineInvoices switch).
-- 11 new procedures, each doing what the C# does today:
--   dbo.WN_Bookings_GetSecurityDepositMonths          <- TransferRepository.GetSecurityDepositMonthsAsync
--   dbo.WN_Spaces_GetMeetingRoomIds                    <- TransferRepository.MeetingRoomIdsAsync (IsMeetingRoomAsync, GetAvailableTargetSpacesAsync)
--   dbo.WN_SpaceTransferRequests_Insert                <- InsertTransferRequestAsync (NULL when the booking already has a Pending request)
--   dbo.WN_SpaceTransferRequests_GetById               <- GetTransferRequestAsync
--   dbo.WN_SpaceTransferRequests_GetList               <- ListTransferRequestsAsync (@PendingOnly, @RequestedById, @Locs; NULL = filter not used;
--                                                         rule 3, RECOMPILE)
--   dbo.WN_SpaceTransferRequests_SendBack              <- SendBackTransferRequestAsync (NOCOUNT stays OFF: the C# reads the row count)
--   dbo.WN_SpaceTransferRequests_FinalizeApproval      <- FinalizeApprovalAsync
--   dbo.WN_TransferCreditMovements_SetInvoice          <- TransferCreditStore.LinkMovementAsync (runs in the caller's transaction)
--   dbo.WN_BookingRoomSchedule_GetByBooking            <- MultiRoomInvoiceRepository.GetRoomRowsAsync (the table check stays in the C#)
--   dbo.WN_BookingRoomSchedule_MarkRowsInvoiced        <- MultiRoomInvoiceRepository.MarkRoomRowsInvoicedAsync (@RowNos = comma list)
--   dbo.WN_BillingSettings_IsCombineInvoicesOn         <- CombinedInvoiceRepository.IsSwitchOnAsync
-- Id lists (@Ids, @Locs, @RowNos) are comma text of ints, split with STRING_SPLIT (compatibility level 130).
-- Not moved (rule 8): the catalog checks (IsPerSeatPricingReadyAsync, IsRedesignReadyAsync, RequestTableExistsAsync,
--   TransferCreditStore.IsAvailableAsync, MultiRoomInvoiceRepository.IsSetUpAsync / HasLineColumnAsync / the table check of
--   GetRoomRowsAsync / the DiscountMode check of IsMultiRoomAsync, CombinedInvoiceRepository.CatalogAsync, RoomTransferRepository.SetUpSql);
--   ListTransferHistoryAsync (built for "WN_SpaceTransferRequests installed or not"; names WN_Bookings.TransferCreditBalance);
--   TransferCreditStore.GetBalanceAsync / ConsumeAsync / ReleaseAsync (WN_Bookings.TransferCreditBalance) and SetRowCreditsAsync
--   (WN_BookingSchedule.TransferCredit); MultiRoomInvoiceRepository.IsMultiRoomAsync (WN_Bookings.DiscountMode) and
--   GetInvoiceRoomLinesAsync (WN_InvoiceLines.BookingDetailId); CombinedInvoiceRepository.GetSettingsAsync, GetCandidatesAsync and
--   GetPreviewRowsAsync (built from the catalog: KeepInvoicesSeparate, the view, WN_BookingRoomSchedule, the resolver; BookingKind);
--   RoomTransferRepository.RoomRowsSql (WN_BookingSchedule.TransferSettled).
-- Unused (rule 1, listed, not deleted): CombinedInvoiceRepository.GetSharesAsync and IsCombinedAsync (only the one-off check
--   programs CMB_35 / CMB_47 under Database/CombinedInvoice call them).
--
-- BEFORE YOU RUN: test database (SAC400) first; live only with the owner's permission, before the API version that calls these.
-- Safe to run again (CREATE OR ALTER). WN_SpaceTransferRequests and WN_TransferCreditMovements may be missing on a database:
-- the procedures still create, and fail at run time just as the inline SQL does.
-- Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetSecurityDepositMonths
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(SecurityDepositMonths, 0) FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @id;
END;
GO

-- The spaces among @Ids that are meeting / conference rooms (by space type name or space name).
CREATE OR ALTER PROCEDURE dbo.WN_Spaces_GetMeetingRoomIds
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.Id FROM dbo.WN_Spaces s WITH (NOLOCK)
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
    WHERE s.Id IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ','))
      AND (ISNULL(st.Name, '') LIKE '%Meeting%' OR ISNULL(st.Name, '') LIKE '%Conference%'
           OR ISNULL(s.Name, '') LIKE '%Meeting%' OR ISNULL(s.Name, '') LIKE '%Conference%');
END;
GO

-- Adds a Pending request and returns its id; returns NULL when the booking already has one waiting.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceTransferRequests_Insert
    @b    INT,
    @s    INT,
    @d    DATE,
    @loc  INT,
    @json NVARCHAR(MAX),
    @p    DECIMAL(18, 2),
    @op   DECIMAL(18, 2),
    @nd   DECIMAL(18, 2),
    @od   DECIMAL(18, 2),
    @pm   NVARCHAR(4000),
    @dm   NVARCHAR(4000),
    @fee  DECIMAL(18, 2),
    @note NVARCHAR(4000),
    @by   INT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM dbo.WN_SpaceTransferRequests WITH (UPDLOCK, HOLDLOCK) WHERE BookingId = @b AND Status = 'Pending')
        SELECT CAST(NULL AS INT);
    ELSE
    BEGIN
        INSERT INTO dbo.WN_SpaceTransferRequests (BookingId, NewSpaceId, EffectiveDate, LocationId, PlanJson, PerSeatPrice, OldPerSeatPrice,
            NewDeposit, OldDeposit, PrepaidMode, DepositDecreaseMode, TransferFee, Note, Status, RequestedById)
        VALUES (@b, @s, @d, @loc, @json, @p, @op, @nd, @od, @pm, @dm, @fee, @note, 'Pending', @by);
        SELECT CAST(SCOPE_IDENTITY() AS INT);
    END
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_SpaceTransferRequests_GetById
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Id, a.BookingId, a.NewSpaceId, a.EffectiveDate, a.LocationId AS ReqLocationId, a.PlanJson, a.PerSeatPrice, a.OldPerSeatPrice,
           a.NewDeposit, a.OldDeposit, a.PrepaidMode, a.DepositDecreaseMode, a.TransferFee, a.Note, a.Status,
           a.RequestedById, ru.Name AS RequestedByName, a.RequestedAt, du.Name AS DecidedByName, a.DecidedAt, a.DecisionNote, a.NewBookingId,
           os.Name AS OldSpaceName, os.LocationId AS SpaceLocationId, ns.Name AS NewSpaceName, l.Name AS LocationName, cust.CustomerName
    FROM dbo.WN_SpaceTransferRequests a WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
    LEFT JOIN dbo.WN_Spaces os WITH (NOLOCK) ON os.Id = b.SpaceId
    LEFT JOIN dbo.WN_Spaces ns WITH (NOLOCK) ON ns.Id = a.NewSpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ISNULL(a.LocationId, os.LocationId)
    LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = a.RequestedById
    LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = a.DecidedById
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE a.Id = @id;
END;
GO

-- @PendingOnly 1 = only Pending; @RequestedById NULL = every requester; @Locs NULL = every location (else a comma list of location ids).
CREATE OR ALTER PROCEDURE dbo.WN_SpaceTransferRequests_GetList
    @PendingOnly   BIT,
    @RequestedById INT          = NULL,
    @Locs          VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.Id, a.BookingId, a.NewSpaceId, a.EffectiveDate, a.LocationId AS ReqLocationId, a.PlanJson, a.PerSeatPrice, a.OldPerSeatPrice,
           a.NewDeposit, a.OldDeposit, a.PrepaidMode, a.DepositDecreaseMode, a.TransferFee, a.Note, a.Status,
           a.RequestedById, ru.Name AS RequestedByName, a.RequestedAt, du.Name AS DecidedByName, a.DecidedAt, a.DecisionNote, a.NewBookingId,
           os.Name AS OldSpaceName, os.LocationId AS SpaceLocationId, ns.Name AS NewSpaceName, l.Name AS LocationName, cust.CustomerName
    FROM dbo.WN_SpaceTransferRequests a WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = a.BookingId
    LEFT JOIN dbo.WN_Spaces os WITH (NOLOCK) ON os.Id = b.SpaceId
    LEFT JOIN dbo.WN_Spaces ns WITH (NOLOCK) ON ns.Id = a.NewSpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = ISNULL(a.LocationId, os.LocationId)
    LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = a.RequestedById
    LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = a.DecidedById
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE (@PendingOnly = 0 OR a.Status = 'Pending')
      AND (@RequestedById IS NULL OR a.RequestedById = @RequestedById)
      AND (@Locs IS NULL OR ISNULL(a.LocationId, os.LocationId) IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
    ORDER BY CASE WHEN a.Status = 'Pending' THEN 0 ELSE 1 END, a.RequestedAt DESC
    OPTION (RECOMPILE);
END;
GO

-- NOCOUNT stays OFF: the C# checks that exactly one row changed.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceTransferRequests_SendBack
    @id   INT,
    @by   INT,
    @note NVARCHAR(4000)
AS
BEGIN
    UPDATE dbo.WN_SpaceTransferRequests
    SET Status = 'SentBack', DecidedById = @by, DecidedAt = SYSUTCDATETIME(), DecisionNote = @note
    WHERE Id = @id AND Status = 'Pending';
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_SpaceTransferRequests_FinalizeApproval
    @id   INT,
    @json NVARCHAR(MAX),
    @p    DECIMAL(18, 2),
    @nd   DECIMAL(18, 2),
    @pm   NVARCHAR(4000),
    @dm   NVARCHAR(4000),
    @by   INT,
    @note NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_SpaceTransferRequests
    SET PlanJson = @json, PerSeatPrice = @p, NewDeposit = @nd, PrepaidMode = @pm, DepositDecreaseMode = @dm,
        DecidedById = ISNULL(DecidedById, @by), DecidedAt = ISNULL(DecidedAt, SYSUTCDATETIME()), DecisionNote = ISNULL(@note, DecisionNote)
    WHERE Id = @id AND Status = 'Approved';
END;
GO

-- Stores the invoice on a reserved credit movement (TRF_02). Runs in the caller's transaction.
CREATE OR ALTER PROCEDURE dbo.WN_TransferCreditMovements_SetInvoice
    @m INT,
    @i INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_TransferCreditMovements SET InvoiceId = @i WHERE Id = @m;
END;
GO

-- Every room rent row of a multi-room booking, with the live invoice of each (not cancelled / deleted: StatusId 5, 40, 86).
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetByBooking
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.BookingDetailId, s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
           s.DiscountValue, s.DiscountAmount, s.OfferDiscount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total, i.Id AS LiveInvoiceId, i.InvoiceNumber
    FROM dbo.WN_BookingRoomSchedule s WITH (NOLOCK)
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
    WHERE s.BookingId = @b ORDER BY s.BookingDetailId, s.RowNo;
END;
GO

-- Stores the invoice on the booking's room rows with these RowNos (comma list) that are not on a live invoice.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_MarkRowsInvoiced
    @BookingId INT,
    @InvoiceId INT,
    @RowNos    VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s SET InvoiceId = @InvoiceId
    FROM dbo.WN_BookingRoomSchedule s
    WHERE s.BookingId = @BookingId AND s.RowNo IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@RowNos, ','))
      AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)));
END;
GO

-- 1 when the billing setting CombineInvoices is 'true' or '1' (any case, spaces trimmed), else 0.
CREATE OR ALTER PROCEDURE dbo.WN_BillingSettings_IsCombineInvoicesOn
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BillingSettings WITH (NOLOCK)
                WHERE SettingKey = N'CombineInvoices' AND LOWER(LTRIM(RTRIM(SettingValue))) IN (N'true', N'1')) THEN 1 ELSE 0 END;
END;
GO
