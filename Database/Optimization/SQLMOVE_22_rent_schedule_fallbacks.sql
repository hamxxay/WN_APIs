-- =====================================================================================================================
-- SQLMOVE_22: batch 22 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- RentScheduleBookingRepository.cs (a booking's rent table, CQ_01) and RentScheduleInvoicing.cs: the statements the C# built for
-- "installed or not" (TRF_02 transfer columns, OFFER_02 OfferDiscount, CMB_02 WN_vw_InvoiceBookings, DP_01 BookingKind).
-- The owner decided on 21 December 2026 that live gets every feature script before this API version.
-- 8 new procedures, each doing what the C# does today on a database with every feature script:
--   dbo.WN_BookingSchedule_GetInvoicedPeriods  <- GetInvoicedPeriodsAsync (combined invoices give the booking's own share)
--   dbo.WN_BookingSchedule_GetRows             <- GetRowsAsync (transfer columns and OfferDiscount always read)
--   dbo.WN_Invoices_FindLiveForPeriod          <- RentScheduleBookingRepository.FindLiveInvoiceForPeriodAsync and
--                                                 RentScheduleInvoicing.FindInvoiceForPeriodAsync (the same statement; rule 4)
--   dbo.WN_BookingSchedule_SaveRow             <- SaveRowsAsync, one call per row in the caller's transaction (rule 5 upsert)
--   dbo.WN_QuotationSchedule_HasOfferRows      <- QuotationHasOfferRowsAsync
--   dbo.WN_BookingSchedule_RemoveOfferRow      <- RemoveOfferFromBookingRowsAsync (one call per row)
--   dbo.WN_BookingSchedule_CopyFromQuotation   <- CopyQuotationScheduleToBookingAsync (OfferDiscount copied)
--   dbo.WN_BookingSchedule_ListBookings        <- ListBookingsAsync (rule 3: NULL = filter not used; RECOMPILE)
-- Money parameters the C# computes are DECIMAL(38, 20), so a value reaches the column unrounded and is rounded only where it is stored.
-- A live invoice: ISNULL(StatusId, 0) NOT IN (5, 40, 86); a row whose invoice is cancelled / deleted is billable again.
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (CQ_01, TRF_02, OFFER_02, CMB_02, DP_01),
-- before the API version that calls these. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- The booking's invoiced periods. Combined invoice (CMB_02): by booking through the view; a combined invoice gives this booking's own
-- months and, from its share row, its own figures, never the whole invoice's.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_GetInvoicedPeriods
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Cancelled TINYINT = ISNULL((SELECT TOP 1 Id FROM dbo.OrderStatus WITH (NOLOCK) WHERE LTRIM(RTRIM(Description)) = 'Cancelled' ORDER BY Id), 5);
    SELECT i.Id, i.InvoiceNumber, i.BillingPeriodStart, i.BillingPeriodEnd,
           COALESCE(ib.Rent, i.SubTotal) AS SubTotal, COALESCE(ib.Discount, i.DiscountTotal) AS DiscountTotal, COALESCE(ib.Tax, i.TaxTotal) AS TaxTotal,
           COALESCE(ib.ServiceCharge, ISNULL(i.ServiceCharges, 0)) AS ServiceCharges,
           CASE WHEN ib.Id IS NULL THEN ISNULL(i.SecurityDepositAmount, 0) ELSE 0 END AS SecurityDepositAmount, COALESCE(ib.Total, i.GrandTotal) AS GrandTotal
    FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
    LEFT JOIN dbo.WN_InvoiceBookings ib WITH (NOLOCK) ON ib.InvoiceId = i.Id AND ib.BookingId = i.BookingId
    WHERE i.BookingId = @b AND i.BillingPeriodStart IS NOT NULL AND i.BillingPeriodEnd IS NOT NULL
      AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.StatusId, 0) <> 40
      AND (ISNULL(i.StatusId, 0) NOT IN (5, 86, @Cancelled)
           OR EXISTS (SELECT 1 FROM dbo.WN_CustomInvoices ci WITH (NOLOCK) WHERE ci.ReplacedInvoiceId = i.Id))
    ORDER BY i.BillingPeriodStart, i.Id;
END;
GO

-- The booking's rows; LiveInvoiceId is set while the row's invoice is live.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_GetRows
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT s.RowNo, s.PeriodStart, s.PeriodEnd, s.MonthFraction, s.MonthlyRent, s.ServiceCharge, s.RoomRent, s.DiscountType,
           s.DiscountValue, s.DiscountAmount, s.RentAfterDiscount, s.Tax, s.SecurityDeposit, s.Total, i.Id AS LiveInvoiceId, i.InvoiceNumber
           , s.PaidRent, s.PaidServiceCharge, s.PaidTax, s.TransferCredit, s.TransferSettled
           , s.OfferDiscount
    FROM dbo.WN_BookingSchedule s WITH (NOLOCK)
    LEFT JOIN dbo.WN_Invoices i WITH (NOLOCK) ON i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
    WHERE s.BookingId = @b ORDER BY s.RowNo;
END;
GO

-- The live invoice of a booking's rent period. Invoices made by CreateCustomInvoice have IsCustom = 0 (WN_Invoices_Insert never sets it),
-- so the same filter as the billing job's duplicate check finds them. Combined invoice (CMB_02): by booking through the view, so a
-- combined invoice counts for each booking's own months.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_FindLiveForPeriod
    @b INT,
    @s DATE,
    @e DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 i.Id FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
    WHERE i.BookingId = @b AND CAST(i.BillingPeriodStart AS DATE) = @s AND CAST(i.BillingPeriodEnd AS DATE) = @e
      AND ISNULL(i.InvoiceTypeId, 1) NOT IN (5, 7) AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)
    ORDER BY i.Id DESC;
END;
GO

-- One row of a booking's rent table: update it, or add it when it is not there (rule 5: UPDLOCK, HOLDLOCK, then insert).
-- A transfer-settled row is never touched (nobody can unlock it); the transfer columns of an existing row are never overwritten by the UPDATE.
-- A row whose invoice is live is not touched either. The caller runs one call per row inside its own transaction.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_SaveRow
    @BookingId         INT,
    @RowNo             INT,
    @PeriodStart       DATE,
    @PeriodEnd         DATE,
    @MonthFraction     DECIMAL(38, 20),
    @MonthlyRent       DECIMAL(38, 20),
    @ServiceCharge     DECIMAL(38, 20),
    @RoomRent          DECIMAL(38, 20),
    @DiscountType      NVARCHAR(20),
    @DiscountValue     DECIMAL(38, 20),
    @DiscountAmount    DECIMAL(38, 20),
    @RentAfterDiscount DECIMAL(38, 20),
    @Tax               DECIMAL(38, 20),
    @SecurityDeposit   DECIMAL(38, 20) = NULL,
    @Total             DECIMAL(38, 20),
    @InvoiceId         INT = NULL,
    @OfferDiscount     DECIMAL(38, 20) = NULL,
    @PaidRent          DECIMAL(38, 20) = NULL,
    @PaidServiceCharge DECIMAL(38, 20) = NULL,
    @PaidTax           DECIMAL(38, 20) = NULL,
    @TransferCredit    DECIMAL(38, 20) = NULL,
    @TransferSettled   BIT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE s SET DiscountType = @DiscountType, DiscountValue = @DiscountValue, DiscountAmount = @DiscountAmount,
                 RentAfterDiscount = @RentAfterDiscount, Tax = @Tax, SecurityDeposit = @SecurityDeposit, Total = @Total, InvoiceId = NULL
    FROM dbo.WN_BookingSchedule s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.BookingId = @BookingId AND s.RowNo = @RowNo
      AND ISNULL(s.TransferSettled, 0) = 0
      AND (s.InvoiceId IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.WN_Invoices i WITH (NOLOCK) WHERE i.Id = s.InvoiceId AND ISNULL(i.StatusId, 0) NOT IN (5, 40, 86)));
    IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WHERE BookingId = @BookingId AND RowNo = @RowNo)
        INSERT INTO dbo.WN_BookingSchedule (BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent,
            DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId
            , PaidRent, PaidServiceCharge, PaidTax, TransferCredit, TransferSettled, OfferDiscount)
        VALUES (@BookingId, @RowNo, @PeriodStart, @PeriodEnd, @MonthFraction, @MonthlyRent, @ServiceCharge, @RoomRent,
            @DiscountType, @DiscountValue, @DiscountAmount, @RentAfterDiscount, @Tax, @SecurityDeposit, @Total, @InvoiceId
            , @PaidRent, @PaidServiceCharge, @PaidTax, @TransferCredit, @TransferSettled, @OfferDiscount);
END;
GO

-- OFFER_02: true when the quotation's table has a month with an offer part (a quotation past its validity gives no offer to its booking).
CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_HasOfferRows
    @q INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_QuotationSchedule WITH (NOLOCK) WHERE QuotationId = @q AND OfferDiscount > 0) THEN 1 ELSE 0 END;
END;
GO

-- Takes the offer out of one copied row: the C# works out the manual discount again and spreads the deposits.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_RemoveOfferRow
    @b   INT,
    @n   INT,
    @DA  DECIMAL(38, 20),
    @RAD DECIMAL(38, 20),
    @SD  DECIMAL(38, 20) = NULL,
    @Tot DECIMAL(38, 20)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_BookingSchedule SET DiscountAmount = @DA, RentAfterDiscount = @RAD, OfferDiscount = NULL,
        SecurityDeposit = @SD, Total = @Tot WHERE BookingId = @b AND RowNo = @n;
END;
GO

-- Quotation -> booking: copies the quotation's rent table once (nothing when the booking already has rows). Returns the rows copied.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_CopyFromQuotation
    @q INT,
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM dbo.WN_QuotationSchedule WITH (NOLOCK) WHERE QuotationId = @q)
       AND NOT EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule WITH (NOLOCK) WHERE BookingId = @b)
    BEGIN
        INSERT INTO dbo.WN_BookingSchedule (BookingId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent,
            DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId, OfferDiscount)
        SELECT @b, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent,
            DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, NULL, OfferDiscount
        FROM dbo.WN_QuotationSchedule WHERE QuotationId = @q ORDER BY RowNo;
        SELECT @@ROWCOUNT;
    END
    ELSE SELECT 0;
END;
GO

-- The rent-table screen's booking list (at most 500). NULL = filter not used: @q / @id the search (the C# escapes the LIKE text),
-- @Locs the caller's locations (comma list). A day pass has no rent schedule; meeting and conference rooms are left out.
CREATE OR ALTER PROCEDURE dbo.WN_BookingSchedule_ListBookings
    @q          NVARCHAR(120) = NULL,
    @id         VARCHAR(12)   = NULL,
    @Locs       VARCHAR(MAX)  = NULL,
    @ActiveOnly BIT           = 0
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 500 b.Id, cust.CustomerName, b.CustomerCode, sp.Name AS SpaceName, st.Name AS SpaceTypeName, sp.LocationId, l.Name AS LocationName,
           b.StartOn, b.EndOn, LTRIM(RTRIM(os.Description)) AS StatusName,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingSchedule bs WITH (NOLOCK) WHERE bs.BookingId = b.Id) THEN 1 ELSE 0 END AS HasSchedule,
           CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_BookingScheduleChanges ch WITH (NOLOCK) WHERE ch.BookingId = b.Id AND ch.Status = 'Pending') THEN 1 ELSE 0 END AS HasPending
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    JOIN dbo.WN_Spaces sp WITH (NOLOCK) ON sp.Id = b.SpaceId
    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = sp.SpaceTypeId
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = sp.LocationId
    LEFT JOIN dbo.OrderStatus os WITH (NOLOCK) ON os.Id = b.BookingStatusId
    OUTER APPLY (
        SELECT TOP 1 ISNULL(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(ISNULL(cu.FirstName, '') + ' ' + ISNULL(cu.LastName, ''))), '')) AS CustomerName
        FROM dbo.WN_Customers cu WITH (NOLOCK)
        WHERE (b.CustomerCode IS NOT NULL AND b.CustomerCode <> '' AND cu.Code = b.CustomerCode) OR cu.UserId = b.UserId
        ORDER BY CASE WHEN b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode THEN 0 ELSE 1 END, cu.Id
    ) cust
    WHERE ISNULL(b.IsDeleted, 0) = 0
      AND b.StartOn IS NOT NULL AND b.EndOn IS NOT NULL
      AND ISNULL(LTRIM(RTRIM(os.Description)), '') NOT IN ('Rejected', 'Cancelled')
      AND ISNULL(st.Name, '') NOT LIKE '%Meeting%' AND ISNULL(st.Name, '') NOT LIKE '%Conference%'
      AND ISNULL(sp.Name, '') NOT LIKE '%Meeting%' AND ISNULL(sp.Name, '') NOT LIKE '%Conference%'
      AND (@ActiveOnly = 0 OR CAST(b.EndOn AS DATE) >= CAST(GETDATE() AS DATE))
      AND (@Locs IS NULL OR sp.LocationId IN (SELECT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Locs, ',')))
      AND (@q IS NULL OR (cust.CustomerName LIKE @q OR b.CustomerCode LIKE @q OR sp.Name LIKE @q OR l.Name LIKE @q OR CAST(b.Id AS VARCHAR(12)) = @id))
      AND ISNULL(b.BookingKind, N'') <> N'DayPass'   -- a day pass has no rent schedule
    ORDER BY CASE WHEN CAST(b.EndOn AS DATE) >= CAST(GETDATE() AS DATE) THEN 0 ELSE 1 END, b.StartOn DESC, b.Id DESC
    OPTION (RECOMPILE);
END;
GO
