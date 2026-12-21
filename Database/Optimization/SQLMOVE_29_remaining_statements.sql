-- =====================================================================================================================
-- SQLMOVE_29: batch 29, the last of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- In their installed form. 12 new procedures:
--   dbo.WN_CombinedInvoice_CountPendingOneTimeDiscounts <- CombinedInvoicing.DatabaseProblemAsync (CMB_67)
--   dbo.WN_Invoice_GetResolvedAccounts             <- CombinedInvoicing.ResolveHeadsAsync (CMB_40 function), in the caller's transaction
--   dbo.WN_Invoices_GetPaymentAlertInfo            <- OnlinePaymentAlertService.LoadAsync (WN_Invoices.LocationId)
--   dbo.WN_NoticePeriods_GetIssuedExitDate         <- RecurringBillingRun (the issued notice's exit date)
--   dbo.WN_AuditLog_GetBookingAttendantInserts     <- AttendantAddedInfoRepository (staff assignments, from the audit log)
--   dbo.WN_BookingEmployeeRequests_GetAddedInfo    <- AttendantAddedInfoRepository (customer-added people)
--   dbo.WN_Bookings_IsDayPass                      <- DayPassSql.IsDayPassAsync (DP_01)
--   dbo.WN_OfferingType_GetDiscountCaps            <- DiscountCapsRepository.ReadAsync (all, or one by @Id; RECOMPILE)
--   dbo.WN_OfferingType_SetDiscountCap             <- DiscountCapsRepository.UpdateAsync
--   dbo.WN_Quotations_SetDiscountMode              <- QuotationRoomsRepository.SaveAsync, in the caller's transaction
--   dbo.WN_OneTimeDiscounts_GetBookingInvoiceMeta  <- OneTimeDiscountRepository (contract dates and invoices, by booking through the CMB_02 view)
--   dbo.WN_BookingRoomSchedule_GetTransferRows     <- RoomTransferRepository.GetRoomScheduleRowsAsync
-- Reused (rule 2): QuotationRoomsRepository.GetDiscountModeAsync calls dbo.WN_Quotations_GetDiscountMode (SQLMOVE_25).
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (CMB_*, DP_01, MRQ_*, TRF_02, the WN_Invoices.LocationId
-- script), before the API version that calls these. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- How many one-time discounts wait for the booking in @s..@e (one is claimed from its share; two or more bill it on its own).
CREATE OR ALTER PROCEDURE dbo.WN_CombinedInvoice_CountPendingOneTimeDiscounts
    @b INT,
    @s DATE,
    @e DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(*) FROM dbo.WN_CombinedInvoice_PendingOneTimeDiscounts(@b, @s, @e);
END;
GO

-- The ledger heads a booking's rent invoice posts to on @d (dbo.WN_Invoice_ResolveAccounts, CMB_40).
CREATE OR ALTER PROCEDURE dbo.WN_Invoice_GetResolvedAccounts
    @b INT,
    @d DATE
AS
BEGIN
    SET NOCOUNT ON;
    SELECT AccountReceivableId, RentAccountId, ServicesIncomeId, SalesTaxId, SecurityReceivedId
    FROM dbo.WN_Invoice_ResolveAccounts(@b, @d);
END;
GO

-- Customer, location, space and balance of a paid invoice, for the payment alert e-mail.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetPaymentAlertInfo
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 i.InvoiceNumber,
          ISNULL(i.CurrencyCode, 'PKR') AS CurrencyCode,
          ISNULL(i.GrandTotal, 0) - ISNULL(i.WHTAmount, 0) - ISNULL(i.PaidTotal, 0) AS Outstanding,
          l.Name AS LocationName,
          COALESCE(NULLIF(s.Name, ''), s.Code) AS SpaceName,
          COALESCE(cust.Name, NULLIF(u.Name, ''), NULLIF(u.Email, '')) AS CustomerName
     FROM dbo.WN_Invoices i WITH (NOLOCK)
     LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId
     LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = b.SpaceId
     LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = COALESCE(i.LocationId, s.LocationId)
     LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = ISNULL(b.UserId, i.UserId)
    OUTER APPLY (SELECT TOP 1 COALESCE(NULLIF(cu.Company, ''), NULLIF(LTRIM(RTRIM(CONCAT(cu.FirstName, ' ', cu.LastName))), ''), cu.Email) AS Name
                   FROM dbo.WN_Customers cu WITH (NOLOCK)
                  WHERE (b.CustomerCode IS NOT NULL AND cu.Code = b.CustomerCode)
                     OR (ISNULL(b.UserId, i.UserId) IS NOT NULL AND cu.UserId = ISNULL(b.UserId, i.UserId))
                     OR (u.Email IS NOT NULL AND cu.Email = u.Email)) cust
    WHERE i.Id = @Id;
END;
GO

-- The exit date of the booking's latest issued notice (no row: none issued).
CREATE OR ALTER PROCEDURE dbo.WN_NoticePeriods_GetIssuedExitDate
    @BookingId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 ExitDate FROM dbo.WN_NoticePeriods WITH (NOLOCK) WHERE BookingId = @BookingId AND Status = 'Issued' ORDER BY Id DESC;
END;
GO

-- Staff assignments of people to a booking room (@D = WN_BookingDetails.Id), newest first, from the audit log.
CREATE OR ALTER PROCEDURE dbo.WN_AuditLog_GetBookingAttendantInserts
    @D INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT a.ChangedAt, a.NewValues, a.ChangedByUserEmail
     FROM dbo.WN_AuditLog a WITH (NOLOCK)
    WHERE a.EntityName = N'WN_BookingAttendants' AND a.Operation = 'I'
      AND ISJSON(a.NewValues) = 1
      AND TRY_CAST(JSON_VALUE(a.NewValues, '$.BookingDetailId') AS INT) = @D
    ORDER BY a.ChangedAt DESC;
END;
GO

-- People the customer added to a booking room (@D = WN_BookingDetails.Id), newest first.
CREATE OR ALTER PROCEDURE dbo.WN_BookingEmployeeRequests_GetAddedInfo
    @D INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT r.PersonId, r.AddedAt, u.Email AS AddedByEmail
     FROM dbo.WN_BookingEmployeeRequests r WITH (NOLOCK)
     LEFT JOIN dbo.WN_Users u WITH (NOLOCK) ON u.Id = r.AddedByUserId
    WHERE r.BookingDetailId = @D AND r.Status IN (N'Pending', N'Verified')
    ORDER BY r.AddedAt DESC;
END;
GO

-- 1 when the booking is a day pass (DP_01).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_IsDayPass
    @b INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @b AND BookingKind = N'DayPass') THEN 1 ELSE 0 END;
END;
GO

-- The discount caps of the offering types (@Id NULL = all of them).
CREATE OR ALTER PROCEDURE dbo.WN_OfferingType_GetDiscountCaps
    @Id INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.Id, o.Description, o.DiscountCap, ISNULL(o.Status, 1) AS Status, o.LocationId, l.Name AS LocationName,
           o.UpdatedBy AS UpdatedBy,
           o.UpdatedAt AS UpdatedAt
    FROM dbo.WN_OfferingType o WITH (NOLOCK)
    LEFT JOIN dbo.WN_Locations l WITH (NOLOCK) ON l.Id = o.LocationId
    WHERE (@Id IS NULL OR o.Id = @Id)
    ORDER BY o.LocationId, o.Id
    OPTION (RECOMPILE);
END;
GO

-- Sets an offering type's discount cap and who changed it.
CREATE OR ALTER PROCEDURE dbo.WN_OfferingType_SetDiscountCap
    @Cap DECIMAL(5, 2),
    @Id  INT,
    @By  NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_OfferingType SET DiscountCap = @Cap, UpdatedBy = @By, UpdatedAt = SYSUTCDATETIME() WHERE Id = @Id;
END;
GO

-- Sets a multi-room quotation's discount mode (MRQ_01).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SetDiscountMode
    @M  NVARCHAR(10),
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET DiscountMode = @M WHERE Id = @Id;
END;
GO

-- The booking's contract dates and billing months, its invoice count and the end of its latest invoiced period (combined invoices by
-- booking, through dbo.WN_vw_InvoiceBookings).
CREATE OR ALTER PROCEDURE dbo.WN_OneTimeDiscounts_GetBookingInvoiceMeta
    @BookingId INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1
        CAST(b.StartOn AS DATE) AS StartOn,
        CAST(b.EndOn AS DATE)   AS EndOn,
        ISNULL(NULLIF(b.BillingPeriodMonths, 0), 1) AS BillingPeriodMonths,
        (SELECT COUNT(*) FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
         WHERE i.BookingId = b.Id AND i.InvoiceTypeId <> 7 AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.StatusId, 0) NOT IN (5, 40)) AS ExistingInvCount,
        (SELECT MAX(CAST(ISNULL(i.BillingPeriodEnd, i.DueOn) AS DATE)) FROM dbo.WN_vw_InvoiceBookings i WITH (NOLOCK)
         WHERE i.BookingId = b.Id AND i.InvoiceTypeId <> 7 AND ISNULL(i.IsCustom, 0) = 0 AND ISNULL(i.StatusId, 0) NOT IN (5, 40)) AS LatestPeriodEnd
    FROM dbo.WN_Bookings b WITH (NOLOCK)
    WHERE b.Id = @BookingId;
END;
GO

-- A booking room's rent rows (@d = WN_BookingDetails.Id) with the live invoice of each month (the room's own, else the booking's) and
-- whether a transfer settled the month.
CREATE OR ALTER PROCEDURE dbo.WN_BookingRoomSchedule_GetTransferRows
    @d INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT rs.RowNo, rs.PeriodStart, rs.PeriodEnd, rs.MonthFraction, rs.MonthlyRent, rs.ServiceCharge, rs.RoomRent,
           rs.DiscountType, rs.DiscountValue, rs.DiscountAmount, rs.OfferDiscount, rs.RentAfterDiscount, rs.Tax, rs.SecurityDeposit, rs.Total,
           COALESCE(ri.Id, ci.Id) AS LiveInvoiceId, COALESCE(ri.InvoiceNumber, ci.InvoiceNumber) AS InvoiceNumber,
           CAST(CASE WHEN ISNULL(cs.TransferSettled, 0) = 1 THEN 1 ELSE 0 END AS BIT) AS MonthSettled
    FROM dbo.WN_BookingRoomSchedule rs WITH (NOLOCK)
    LEFT JOIN dbo.WN_Invoices ri WITH (NOLOCK) ON ri.Id = rs.InvoiceId AND ISNULL(ri.StatusId, 0) NOT IN (5, 40, 86)
    LEFT JOIN dbo.WN_BookingSchedule cs WITH (NOLOCK) ON cs.BookingId = rs.BookingId AND cs.RowNo = rs.RowNo
    LEFT JOIN dbo.WN_Invoices ci WITH (NOLOCK) ON ci.Id = cs.InvoiceId AND ISNULL(ci.StatusId, 0) NOT IN (5, 40, 86)
    WHERE rs.BookingDetailId = @d
    ORDER BY rs.RowNo;
END;
GO
