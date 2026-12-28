-- =====================================================================================================================
-- SQLMOVE_14: batch 14 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- WorkNest.Infrastructure/Repositories/RentScheduleRepository.cs (a quotation's rent table) and RentScheduleBookingRepository.cs
-- (a booking's rent table and its change requests, CQ_01). 12 new procedures, each doing what the C# does today:
--   Quotation (dbo.WN_QuotationSchedule, dbo.WN_Quotations):
--   dbo.WN_QuotationSchedule_DeleteByQuotation       <- ReplaceQuotationRowsAsync (the old rows go before the new ones are written)
--   dbo.WN_Quotations_SetScheduleTotals              <- ReplaceQuotationRowsAsync (the header follows the edited table)
--   dbo.WN_Quotations_Void                           <- VoidQuotationAsync
--   Booking (dbo.WN_BookingSchedule):
--   dbo.WN_Bookings_GetLocation                      <- GetBillingInfoAsync (the booking's location id and name)
--   dbo.WN_QuotationSchedule_GetLatestQuotationByBooking <- EnsureBookingScheduleFromQuotationAsync
--   dbo.WN_BookingSchedule_MarkRowsInvoiced          <- MarkRowsInvoicedAsync (the row numbers as "1,2,3"; returns the rows marked)
--   dbo.WN_BookingSchedule_GetRowsForOfferRemoval    <- RemoveOfferFromBookingRowsAsync (the read; the write names OfferDiscount)
--   Change requests (dbo.WN_BookingScheduleChanges):
--   dbo.WN_BookingScheduleChanges_GetPendingByBooking <- GetPendingChangeAsync
--   dbo.WN_BookingScheduleChanges_GetById            <- GetChangeAsync
--   dbo.WN_BookingScheduleChanges_GetList            <- ListChangesAsync: one procedure, the filters used are the ones given (rule 3)
--   dbo.WN_BookingScheduleChanges_InsertIfNoPending  <- InsertChangeAsync (NULL when the booking already has a pending request)
--   dbo.WN_BookingScheduleChanges_Decide             <- DecideChangeAsync (returns the rows changed: NOCOUNT stays off)
-- Not moved (rule 8): the set-up checks (IsSetUpAsync, TablesExistAsync, HasOfferColumnAsync, HasTransferColumnsAsync); the reads and
--   writes that name the optional WN_QuotationSchedule / WN_BookingSchedule columns OfferDiscount (OFFER_02) or PaidRent, PaidServiceCharge,
--   PaidTax, TransferCredit and TransferSettled (TRF_02): GetQuotationRowsAsync, the row inserts of ReplaceQuotationRowsAsync,
--   CopyQuotationRowsAsync, GetRowsAsync, SaveRowsAsync, QuotationHasOfferRowsAsync, the update of RemoveOfferFromBookingRowsAsync and
--   CopyQuotationScheduleToBookingAsync; the invoice reads that use InvoiceCoverageSql (GetInvoicedPeriodsAsync,
--   FindLiveInvoiceForPeriodAsync); and ListBookingsAsync, which names WN_Bookings.BookingKind (DP_01).
-- Unused (rule 1, listed for deletion, not moved): RentScheduleBookingRepository.HasRowsAsync.
-- The writes run inside the caller's transaction, as before. The rent tables are CQ_01's; the C# calls these only after its set-up check.
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_14_rent_schedule.json.
--
-- RUN ORDER: after SQLMOVE_13, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 12 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- ---- Quotation --------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_DeleteByQuotation
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    DELETE FROM dbo.WN_QuotationSchedule WHERE QuotationId = @Id;
END;
GO
-- The quotation's totals after its table was edited; the discount becomes one amount.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SetScheduleTotals
    @Sub DECIMAL(18,2),
    @Disc DECIMAL(18,2),
    @Dep DECIMAL(18,2),
    @Tot DECIMAL(18,2),
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET SubtotalAmount = @Sub, DiscountType = N'Amount', DiscountPercentage = 0,
           DiscountAmount = @Disc, SecurityDeposit = @Dep, TotalAmount = @Tot WHERE Id = @Id;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_Void
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET IsActive = 0, Status = N'Inactive' WHERE Id = @Id;
END;
GO
-- ---- Booking ----------------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetLocation
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.LocationId, l.Name FROM dbo.WN_Bookings b WITH (NOLOCK)
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId WHERE b.Id = @b;
END;
GO
-- The booking's latest quotation that has a rent table.
CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_GetLatestQuotationByBooking
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 q.Id FROM dbo.WN_Quotations q WITH (NOLOCK)
    WHERE q.BookingId = @b AND EXISTS (SELECT 1 FROM dbo.WN_QuotationSchedule s WITH (NOLOCK) WHERE s.QuotationId = q.Id)
    ORDER BY q.Id DESC;
END;
GO
-- Only rows that are not invoiced (or whose invoice no longer counts) take the invoice. Returns the rows marked.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_MarkRowsInvoiced
    @BookingId INT,
    @InvoiceId INT,
    @RowNos VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s SET InvoiceId = @InvoiceId
    FROM dbo.WN_BookingSchedule s
    WHERE s.BookingId = @BookingId AND s.RowNo IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@RowNos, ','))
      AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)));
    SELECT @@ROWCOUNT;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_GetRowsForOfferRemoval
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT RowNo, MonthlyRent, DiscountType, DiscountValue, Tax, ISNULL(SecurityDeposit, 0) AS SecurityDeposit FROM dbo.WN_BookingSchedule WHERE BookingId = @b ORDER BY RowNo;
END;
GO
-- ---- Change requests --------------------------------------------------------------------------------------------------
CREATE OR ALTER PROCEDURE dbo.WN_BookingScheduleChanges_GetPendingByBooking
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.BookingId, c.RequestedById, ru.Name AS RequestedByName, ru.ManagerId AS RequestedByManagerId, c.RequestedAt, c.Status, c.RowsJson,
           c.DecidedById, du.Name AS DecidedByName, c.DecidedAt, c.Note,
           cust.CustomerName, s.Name AS SpaceName, s.LocationId, l.Name AS LocationName
    FROM dbo.WN_BookingScheduleChanges c WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = c.BookingId
    LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = c.RequestedById
    LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = c.DecidedById
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE c.BookingId = @b AND c.Status = 'Pending' ORDER BY c.Id DESC;
END;
GO
CREATE OR ALTER PROCEDURE dbo.WN_BookingScheduleChanges_GetById
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.BookingId, c.RequestedById, ru.Name AS RequestedByName, ru.ManagerId AS RequestedByManagerId, c.RequestedAt, c.Status, c.RowsJson,
           c.DecidedById, du.Name AS DecidedByName, c.DecidedAt, c.Note,
           cust.CustomerName, s.Name AS SpaceName, s.LocationId, l.Name AS LocationName
    FROM dbo.WN_BookingScheduleChanges c WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = c.BookingId
    LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = c.RequestedById
    LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = c.DecidedById
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE c.Id = @id;
END;
GO
-- @PendingOnly = 1: pending requests only. @mgr NULL: every request (super admin); else the requests of @mgr's team, plus those of
-- bookings in @Locs ("1,2,3"; NULL = none).
CREATE OR ALTER PROCEDURE dbo.WN_BookingScheduleChanges_GetList
    @PendingOnly BIT,
    @mgr INT = NULL,
    @Locs VARCHAR(MAX) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT c.Id, c.BookingId, c.RequestedById, ru.Name AS RequestedByName, ru.ManagerId AS RequestedByManagerId, c.RequestedAt, c.Status, c.RowsJson,
           c.DecidedById, du.Name AS DecidedByName, c.DecidedAt, c.Note,
           cust.CustomerName, s.Name AS SpaceName, s.LocationId, l.Name AS LocationName
    FROM dbo.WN_BookingScheduleChanges c WITH (NOLOCK)
    JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = c.BookingId
    LEFT JOIN dbo.WN_Users ru WITH (NOLOCK) ON ru.Id = c.RequestedById
    LEFT JOIN dbo.WN_Users du WITH (NOLOCK) ON du.Id = c.DecidedById
    LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = s.LocationId
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE (@PendingOnly = 0 OR c.Status = 'Pending')
      AND (@mgr IS NULL OR ru.ManagerId = @mgr OR s.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
    ORDER BY CASE WHEN c.Status = 'Pending' THEN 0 ELSE 1 END, c.RequestedAt DESC
    OPTION (RECOMPILE);
END;
GO
-- A new request, unless the booking already has a pending one (then NULL). The lock holds the check until the insert.
CREATE OR ALTER PROCEDURE dbo.WN_BookingScheduleChanges_InsertIfNoPending
    @b INT,
    @u INT,
    @at DATETIME2,
    @rows NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM dbo.WN_BookingScheduleChanges WITH (UPDLOCK, HOLDLOCK) WHERE BookingId = @b AND Status = 'Pending')
        SELECT CAST(NULL AS INT);
    ELSE
    BEGIN
        INSERT INTO dbo.WN_BookingScheduleChanges (BookingId, RequestedById, RequestedAt, Status, RowsJson)
        VALUES (@b, @u, @at, 'Pending', @rows);
        SELECT CAST(SCOPE_IDENTITY() AS INT);
    END
END;
GO
-- Approves or sends back a pending request. Returns the rows changed to the caller (ExecuteNonQuery), so SET NOCOUNT stays off.
CREATE OR ALTER PROCEDURE dbo.WN_BookingScheduleChanges_Decide
    @id INT,
    @s NVARCHAR(4000),
    @u INT,
    @at DATETIME2,
    @n NVARCHAR(MAX) = NULL,
    @rows NVARCHAR(MAX) = NULL
AS
BEGIN
    UPDATE dbo.WN_BookingScheduleChanges
    SET Status = @s, DecidedById = @u, DecidedAt = @at, Note = @n, RowsJson = ISNULL(@rows, RowsJson)
    WHERE Id = @id AND Status = 'Pending';
END;
GO
