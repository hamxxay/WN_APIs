-- =====================================================================================================================
-- SQLMOVE_28: batch 28 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- SpaceHoldCheck.cs ("is the space still free?" for a cancelled end / room end and an extension, MRQ_04), TransferCreditStore.cs (TRF_02
-- transfer credit) and TransferRepository.ListTransferHistoryAsync (the transfer history list, with the transfer redesign's request table).
-- In their installed form. 8 new procedures:
--   dbo.WN_SpaceHold_ForBookingEnd               <- SpaceHoldCheck.ForBookingEndAsync (@TakeLock = 1 inside the caller's transaction)
--   dbo.WN_SpaceHold_ForRoomEnd                  <- SpaceHoldCheck.ForRoomEndAsync (@TakeLock as above)
--   dbo.WN_SpaceHold_ForExtension                <- SpaceHoldCheck.ForExtensionAsync
--   dbo.WN_Bookings_GetTransferCreditBalance     <- TransferCreditStore.GetBalanceAsync
--   dbo.WN_TransferCredit_Consume                <- TransferCreditStore.ConsumeAsync (returns the movement id, or NULL)
--   dbo.WN_TransferCredit_Release                <- TransferCreditStore.ReleaseAsync
--   dbo.WN_BookingSchedule_SetTransferCredit     <- TransferCreditStore.SetRowCreditsAsync (one row)
--   dbo.WN_BookingTransfers_GetHistory           <- TransferRepository.ListTransferHistoryAsync (count, then the page; optional filters, RECOMPILE)
-- Writes run in the caller's transaction. Money parameters are DECIMAL(38, 20). Kept in the C#: TransferCreditStore.IsAvailableAsync
-- (billing applies transfer credit only after TRF_02), TransferRepository.IsPerSeatPricingReadyAsync / IsRedesignReadyAsync.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (MRQ_*, TRF_02, the transfer redesign included), before the
-- API version that calls these. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- The name of a space of the booking that someone else holds in the period a cancelled "End booking" gives back; NULL when all are free.
-- Only the added period is checked, against every room of every other live booking, with the status and shift rule of WN_Bookings_Insert /
-- WN_Bookings_Update. A room that ended earlier is given back only up to its own end. @TakeLock = 1 (inside a transaction): the same
-- UPDLOCK, HOLDLOCK range as those procedures is taken first, so a new booking of the space waits.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceHold_ForBookingEnd
    @id       INT,
    @TakeLock BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @mine TABLE (BookingId INT, SpaceId INT, Shift NVARCHAR(20), FromOn DATETIME2, ToOn DATETIME2);
    INSERT INTO @mine (BookingId, SpaceId, Shift, FromOn, ToOn)
    SELECT b.Id AS BookingId, r.SpaceId AS SpaceId, ISNULL(NULLIF(b.ShiftType, N''), N'24_7') AS Shift, b.EndOn AS FromOn,
        CASE WHEN d.RoomEndDate IS NOT NULL AND DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) < ISNULL(e.PreviousEndOn, CAST('9999-12-31' AS DATETIME2)) THEN DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) ELSE ISNULL(e.PreviousEndOn, CAST('9999-12-31' AS DATETIME2)) END AS ToOn
    FROM dbo.WN_BookingEnds e JOIN dbo.WN_Bookings b ON b.Id = e.BookingId
    JOIN dbo.WN_BookingRooms(NULL) r ON r.BookingId = b.Id LEFT JOIN dbo.WN_BookingDetails d ON d.Id = r.BookingDetailId AND d.SpaceId IS NOT NULL
    WHERE e.Id = @id AND e.State = 'Scheduled' AND CAST(b.EndOn AS DATE) = e.EndDate;
    DELETE FROM @mine WHERE SpaceId IS NULL OR FromOn >= ToOn;
    IF @TakeLock = 1
    BEGIN
        DECLARE @lock INT; SELECT @lock = COUNT(*) FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK) WHERE bk.SpaceId IN (SELECT SpaceId FROM @mine);
    END
    SELECT TOP 1 COALESCE(NULLIF(s.Name, N''), s.Code, N'This space')
    FROM @mine m
    JOIN dbo.WN_BookingRooms(NULL) h ON h.SpaceId = m.SpaceId JOIN dbo.WN_Bookings bk ON bk.Id = h.BookingId
    LEFT JOIN dbo.WN_Spaces s ON s.Id = m.SpaceId
    WHERE bk.Id <> m.BookingId AND bk.IsDeleted = 0 AND bk.BookingStatusId IN (1, 2, 5, 33)
      AND h.StartDate < m.ToOn AND ISNULL(h.EndDate, CAST('9999-12-31' AS DATETIME2)) > m.FromOn
      AND (m.Shift = N'24_7' OR ISNULL(NULLIF(bk.ShiftType, N''), N'24_7') = N'24_7' OR m.Shift = ISNULL(NULLIF(bk.ShiftType, N''), N'24_7'))
    ORDER BY h.StartDate;
END;
GO

-- The name of the room when someone else holds it in the period a cancelled "End room" gives back; NULL when it is free.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceHold_ForRoomEnd
    @id       INT,
    @TakeLock BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @mine TABLE (BookingId INT, SpaceId INT, Shift NVARCHAR(20), FromOn DATETIME2, ToOn DATETIME2);
    INSERT INTO @mine (BookingId, SpaceId, Shift, FromOn, ToOn)
    SELECT b.Id AS BookingId, d.SpaceId, ISNULL(NULLIF(b.ShiftType, N''), N'24_7') AS Shift,
        DATEADD(DAY, 1, CAST(d.RoomEndDate AS DATETIME2)) AS FromOn, ISNULL(b.EndOn, CAST('9999-12-31' AS DATETIME2)) AS ToOn
    FROM dbo.WN_BookingRoomEnds e JOIN dbo.WN_BookingDetails d ON d.Id = e.BookingDetailId JOIN dbo.WN_Bookings b ON b.Id = e.BookingId
    WHERE e.Id = @id AND e.State = 'Scheduled' AND d.RoomEndDate IS NOT NULL;
    DELETE FROM @mine WHERE SpaceId IS NULL OR FromOn >= ToOn;
    IF @TakeLock = 1
    BEGIN
        DECLARE @lock INT; SELECT @lock = COUNT(*) FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK) WHERE bk.SpaceId IN (SELECT SpaceId FROM @mine);
    END
    SELECT TOP 1 COALESCE(NULLIF(s.Name, N''), s.Code, N'This space')
    FROM @mine m
    JOIN dbo.WN_BookingRooms(NULL) h ON h.SpaceId = m.SpaceId JOIN dbo.WN_Bookings bk ON bk.Id = h.BookingId
    LEFT JOIN dbo.WN_Spaces s ON s.Id = m.SpaceId
    WHERE bk.Id <> m.BookingId AND bk.IsDeleted = 0 AND bk.BookingStatusId IN (1, 2, 5, 33)
      AND h.StartDate < m.ToOn AND ISNULL(h.EndDate, CAST('9999-12-31' AS DATETIME2)) > m.FromOn
      AND (m.Shift = N'24_7' OR ISNULL(NULLIF(bk.ShiftType, N''), N'24_7') = N'24_7' OR m.Shift = ISNULL(NULLIF(bk.ShiftType, N''), N'24_7'))
    ORDER BY h.StartDate;
END;
GO

-- The name of a space of the booking that someone else holds between its end and @end; NULL when all are free.
CREATE OR ALTER PROCEDURE dbo.WN_SpaceHold_ForExtension
    @id  INT,
    @end DATE
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @mine TABLE (BookingId INT, SpaceId INT, Shift NVARCHAR(20), FromOn DATETIME2, ToOn DATETIME2);
    INSERT INTO @mine (BookingId, SpaceId, Shift, FromOn, ToOn)
    SELECT b.Id AS BookingId, r.SpaceId AS SpaceId, ISNULL(NULLIF(b.ShiftType, N''), N'24_7') AS Shift, b.EndOn AS FromOn,
        DATEADD(DAY, DATEDIFF(DAY, b.EndOn, @end), b.EndOn) AS ToOn
    FROM dbo.WN_Bookings b JOIN dbo.WN_BookingRooms(NULL) r ON r.BookingId = b.Id AND r.EndDate = b.EndOn
    WHERE b.Id = @id;
    DELETE FROM @mine WHERE SpaceId IS NULL OR FromOn >= ToOn;

    SELECT TOP 1 COALESCE(NULLIF(s.Name, N''), s.Code, N'This space')
    FROM @mine m
    JOIN dbo.WN_BookingRooms(NULL) h ON h.SpaceId = m.SpaceId JOIN dbo.WN_Bookings bk ON bk.Id = h.BookingId
    LEFT JOIN dbo.WN_Spaces s ON s.Id = m.SpaceId
    WHERE bk.Id <> m.BookingId AND bk.IsDeleted = 0 AND bk.BookingStatusId IN (1, 2, 5, 33)
      AND h.StartDate < m.ToOn AND ISNULL(h.EndDate, CAST('9999-12-31' AS DATETIME2)) > m.FromOn
      AND (m.Shift = N'24_7' OR ISNULL(NULLIF(bk.ShiftType, N''), N'24_7') = N'24_7' OR m.Shift = ISNULL(NULLIF(bk.ShiftType, N''), N'24_7'))
    ORDER BY h.StartDate;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetTransferCreditBalance
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(TransferCreditBalance, 0) FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @b;
END;
GO

-- Takes @c off the balance (only while the balance still covers it) and logs the movement: its id, or NULL when the balance does not cover @c.
CREATE OR ALTER PROCEDURE dbo.WN_TransferCredit_Consume
    @b INT,
    @c DECIMAL(38, 20),
    @i INT,
    @r NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET TransferCreditBalance = TransferCreditBalance - @c WHERE Id = @b AND TransferCreditBalance >= @c;
    IF @@ROWCOUNT = 0 SELECT CAST(NULL AS INT);
    ELSE
    BEGIN
        INSERT INTO dbo.WN_TransferCreditMovements (BookingId, InvoiceId, Amount, Reason) VALUES (@b, @i, -@c, @r);
        SELECT CAST(SCOPE_IDENTITY() AS INT);
    END;
END;
GO

-- Undoes a Consume whose invoice was not created: gives the amount back and removes the movement.
CREATE OR ALTER PROCEDURE dbo.WN_TransferCredit_Release
    @m INT,
    @b INT,
    @c DECIMAL(38, 20)
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_TransferCreditMovements WHERE Id = @m AND BookingId = @b AND InvoiceId IS NULL;
    IF @@ROWCOUNT = 1 UPDATE dbo.WN_Bookings SET TransferCreditBalance = ISNULL(TransferCreditBalance, 0) + @c WHERE Id = @b;
END;
GO

-- The credit one rent row took (WN_BookingSchedule.TransferCredit).
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_SetTransferCredit
    @c DECIMAL(38, 20),
    @b INT,
    @r INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingSchedule SET TransferCredit = @c WHERE BookingId = @b AND RowNo = @r;
END;
GO

-- The transfer history: the count, then one page. @Locs: comma list (NULL = every location). @like / @term: the search (NULL = none);
-- @like is the LIKE pattern the C# builds, @term the text matched against the booking numbers.
CREATE OR ALTER PROCEDURE dbo.WN_BookingTransfers_GetHistory
    @Locs VARCHAR(MAX) = NULL,
    @from DATE = NULL,
    @to   DATE = NULL,
    @like NVARCHAR(4000) = NULL,
    @term NVARCHAR(4000) = NULL,
    @skip INT,
    @take INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    IF @Locs IS NOT NULL
        INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;

    SELECT COUNT(*) 
    FROM dbo.WN_BookingTransfers t WITH (NOLOCK)
    LEFT JOIN dbo.WN_Bookings ob WITH (NOLOCK) ON ob.Id = t.OldBookingId
    LEFT JOIN dbo.WN_Bookings nb WITH (NOLOCK) ON nb.Id = t.NewBookingId
    LEFT JOIN dbo.WN_Spaces os WITH (NOLOCK) ON os.Id = t.OldSpaceId
    LEFT JOIN dbo.WN_Spaces ns WITH (NOLOCK) ON ns.Id = t.NewSpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = t.LocationId
    LEFT JOIN dbo.WN_Invoices inv WITH (NOLOCK) ON inv.Id = t.SettlementInvoiceId
    LEFT JOIN dbo.WN_Users iu WITH (NOLOCK) ON iu.Id = t.InitiatedById
    LEFT JOIN dbo.WN_SpaceTransferRequests r WITH (NOLOCK) ON r.NewBookingId = t.NewBookingId
        LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = r.RequestedById
        LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = r.DecidedById
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (ob.CustomerCode IS NOT NULL AND ob.CustomerCode <> '' AND cu.Code = ob.CustomerCode) OR cu.UserId = ob.UserId
        ORDER BY CASE WHEN ob.CustomerCode IS NOT NULL AND cu.Code = ob.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust WHERE (@Locs IS NULL OR t.LocationId IN (SELECT Id FROM @L))
      AND (@from IS NULL OR t.EffectiveDate >= @from)
      AND (@to IS NULL OR t.EffectiveDate <= @to)
      AND (@like IS NULL OR (cust.CustomerName LIKE @like OR ob.CustomerCode LIKE @like OR os.Name LIKE @like OR ns.Name LIKE @like
                 OR CAST(t.OldBookingId AS varchar(20)) = @term OR CAST(t.NewBookingId AS varchar(20)) = @term))
    OPTION (RECOMPILE);

    SELECT t.Id, t.EffectiveDate, t.CreatedOn, t.OldBookingId, t.NewBookingId, cust.CustomerName, ob.CustomerCode,
           t.LocationId, l.Name AS LocationName, os.Name AS OldSpaceName, ns.Name AS NewSpaceName,
           t.OldMonthlyRate, t.NewMonthlyRate, t.Adjustment, t.SettlementOutcome, t.SettlementInvoiceId,
           inv.InvoiceNumber AS SettlementInvoiceNumber, inv.GrandTotal AS SettlementInvoiceAmount,
           t.TransferFee, t.Notes, iu.Name AS InitiatedByName, t.InitiatedByEmail, nb.TransferCreditBalance AS CreditBalance,
           r.Id AS RequestId, ru.Name AS RequestedByName, du.Name AS ApprovedByName, r.DecidedAt, r.OldPerSeatPrice, r.PerSeatPrice AS NewPerSeatPrice, r.OldDeposit, r.NewDeposit, r.PrepaidMode, 0 AS _x 
    FROM dbo.WN_BookingTransfers t WITH (NOLOCK)
    LEFT JOIN dbo.WN_Bookings ob WITH (NOLOCK) ON ob.Id = t.OldBookingId
    LEFT JOIN dbo.WN_Bookings nb WITH (NOLOCK) ON nb.Id = t.NewBookingId
    LEFT JOIN dbo.WN_Spaces os WITH (NOLOCK) ON os.Id = t.OldSpaceId
    LEFT JOIN dbo.WN_Spaces ns WITH (NOLOCK) ON ns.Id = t.NewSpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = t.LocationId
    LEFT JOIN dbo.WN_Invoices inv WITH (NOLOCK) ON inv.Id = t.SettlementInvoiceId
    LEFT JOIN dbo.WN_Users iu WITH (NOLOCK) ON iu.Id = t.InitiatedById
    LEFT JOIN dbo.WN_SpaceTransferRequests r WITH (NOLOCK) ON r.NewBookingId = t.NewBookingId
        LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = r.RequestedById
        LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = r.DecidedById
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (ob.CustomerCode IS NOT NULL AND ob.CustomerCode <> '' AND cu.Code = ob.CustomerCode) OR cu.UserId = ob.UserId
        ORDER BY CASE WHEN ob.CustomerCode IS NOT NULL AND cu.Code = ob.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust WHERE (@Locs IS NULL OR t.LocationId IN (SELECT Id FROM @L))
      AND (@from IS NULL OR t.EffectiveDate >= @from)
      AND (@to IS NULL OR t.EffectiveDate <= @to)
      AND (@like IS NULL OR (cust.CustomerName LIKE @like OR ob.CustomerCode LIKE @like OR os.Name LIKE @like OR ns.Name LIKE @like
                 OR CAST(t.OldBookingId AS varchar(20)) = @term OR CAST(t.NewBookingId AS varchar(20)) = @term))
    ORDER BY t.EffectiveDate DESC, t.Id DESC
    OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
    OPTION (RECOMPILE);
END;
GO
