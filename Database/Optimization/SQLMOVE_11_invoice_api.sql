-- =====================================================================================================================
-- SQLMOVE_11: batch 11 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4):
-- the statements in the API project (InvoiceController, RentScheduleInvoicing, CombinedInvoicing). 10 new procedures,
-- each doing what the C# does today:
--   dbo.WN_Invoices_GetNumber                     <- InvoiceController.SendInvoiceEmail (the "pending approval" message)
--   dbo.WN_Invoices_IsRejected                    <- InvoiceController.DeleteUnapprovedInvoice (deleted = rejected, StatusId 40)
--   dbo.WN_OneTimeDiscounts_GetPendingForPeriod   <- InvoiceController.SendInitialInvoiceCoreAsync (preview: the waiting discount)
--   dbo.WN_Invoices_GetCustomerCode               <- InvoiceController.FindMissingCustomerEmailAsync
--   dbo.WN_Invoices_SetPendingApproval            <- RentScheduleInvoicing.BillNextRowAsync and CombinedInvoicing.BillAsync send the
--                                                    same UPDATE (rule 4)
--   dbo.WN_Invoices_NumberExists                  <- RentScheduleInvoicing and CombinedInvoicing (the same InvoiceNumberExistsAsync,
--                                                    rule 4)
--   dbo.WN_OneTimeDiscounts_CountAppliedToInvoice <- CombinedInvoicing.BillAsync (0 when there is no one-time discount table)
--   dbo.WN_Invoices_GetTotalTypeWht               <- CombinedInvoicing.BillAsync (the header as WN_Invoices_Insert wrote it)
--   dbo.WN_Invoices_GetHeaderTotals               <- CombinedInvoicing.CheckHeaderAsync
--   dbo.WN_InvoiceBookings_Insert                 <- CombinedInvoicing.InsertShareAsync (one booking's share of a combined invoice)
-- Existing procedures checked and not reused (rule 2): WN_Invoices_GetApprovalStatus returns ApprovalStatus, not the number;
--   WN_Invoices_GetBalanceAndType reads by public id and returns the balance.
-- Not moved (rule 8): RentScheduleInvoicing.FindInvoiceForPeriodAsync (InvoiceCoverageSql.SourceAsync); CombinedInvoicing.
--   DatabaseProblemAsync and the claim step (they check that CMB_67's procedure is installed), ResolveHeadsAsync (reads
--   CMB_40's function WN_Invoice_ResolveAccounts, used only after ScriptsReadyAsync says it is there) and ScriptsReadyAsync.
--   CombinedInvoicing keeps "SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;" on its connection.
-- The writes run inside the caller's transaction, as before (the C# passes it).
-- Equivalence: Database/Optimization/OPT_00_equivalence_harness/cases/SQLMOVE_11_invoice_api.json.
--
-- RUN ORDER: after SQLMOVE_10, BEFORE the API version that calls these procedures. SAC400 first; live only with the owner's
--   permission. Safe to run again (CREATE OR ALTER). It changes no table and no existing procedure.
-- Run with QUOTED_IDENTIFIER ON and ANSI_NULLS ON (SSMS and DBeaver do by default; sqlcmd needs -I).
-- UNDO: put back the previous API version first, then DROP PROCEDURE the 10 procedures above.
-- =====================================================================================================================
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
-- An invoice's number.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetNumber
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @id;
END;
GO
-- 1 when the invoice is deleted as unapproved (StatusId 40, Rejected), else 0.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_IsRejected
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.WN_Invoices WITH (NOLOCK) WHERE Id = @Id AND StatusId = 40 AND ApprovalStatus = 'Rejected') THEN 1 ELSE 0 END;
END;
GO
-- The booking's waiting one-time discount for the first invoice (@PeriodStart .. @PeriodEnd): one for the first invoice
-- first, else one for a month inside the period.
CREATE OR ALTER PROCEDURE dbo.WN_OneTimeDiscounts_GetPendingForPeriod
    @BookingId INT,
    @PeriodStart DATETIME,
    @PeriodEnd DATETIME
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 AppliesTo, TargetInvoiceId, TargetMonth, DiscountType, DiscountValue, Reason
    FROM dbo.WN_OneTimeDiscounts WITH (NOLOCK)
    WHERE BookingId = @BookingId
      AND Status = 'Pending'
      AND (
          (AppliesTo = 'Invoice' AND (TargetInvoiceId IS NULL OR TargetInvoiceId = 1))
          OR
          (AppliesTo = 'Month' AND TargetMonth <= @PeriodEnd AND EOMONTH(TargetMonth) >= @PeriodStart)
      )
    ORDER BY CASE WHEN AppliesTo = 'Invoice' THEN 0 ELSE 1 END, Id ASC;
END;
GO
-- The customer code of an invoice: its booking's, else its own.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetCustomerCode
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP 1 COALESCE(NULLIF(b.CustomerCode, ''), NULLIF(i.CustomerCode, ''))
      FROM dbo.WN_Invoices i WITH (NOLOCK) LEFT JOIN dbo.WN_Bookings b WITH (NOLOCK) ON b.Id = i.BookingId WHERE i.Id = @id;
END;
GO
-- Puts a new invoice in the approval queue.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_SetPendingApproval
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Invoices SET ApprovalStatus = 'PendingApproval' WHERE Id = @id;
END;
GO
-- The number of invoices with this number (0 = free).
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_NumberExists
    @n NVARCHAR(4000)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COUNT(1) FROM dbo.WN_Invoices WITH (NOLOCK) WHERE InvoiceNumber = @n;
END;
GO
-- The one-time discounts applied to an invoice (0 when there is no one-time discount table).
CREATE OR ALTER PROCEDURE dbo.WN_OneTimeDiscounts_CountAppliedToInvoice
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    IF OBJECT_ID(N'dbo.WN_OneTimeDiscounts', N'U') IS NULL SELECT 0;
    ELSE SELECT COUNT(*) FROM dbo.WN_OneTimeDiscounts WHERE AppliedInvoiceId = @id;
END;
GO
-- An invoice's total, type and withholding-tax rate.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetTotalTypeWht
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT GrandTotal, InvoiceTypeId, WHTRate FROM dbo.WN_Invoices WHERE Id = @id;
END;
GO
-- An invoice's total, room rent, service charge, tax on it and security deposit (0 when empty).
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetHeaderTotals
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT ISNULL(GrandTotal, 0), ISNULL(RoomRentExclTax, 0), ISNULL(ServiceCharges, 0), ISNULL(TaxOnServiceCharges, 0),
        ISNULL(SecurityDepositAmount, 0) FROM dbo.WN_Invoices WHERE Id = @id;
END;
GO
-- One booking's share of a combined invoice.
CREATE OR ALTER PROCEDURE dbo.WN_InvoiceBookings_Insert
    @InvoiceId INT,
    @BookingId INT,
    @SortOrder INT,
    @PeriodStart DATE,
    @PeriodEnd DATE,
    @Rent DECIMAL(18, 2),
    @Discount DECIMAL(18, 2),
    @OfferDiscount DECIMAL(18, 2),
    @ServiceCharge DECIMAL(18, 2),
    @RoomRentExclTax DECIMAL(18, 2),
    @Tax DECIMAL(18, 2),
    @TransferCredit DECIMAL(18, 2),
    @Total DECIMAL(18, 2),
    @RentAccountId INT = NULL,
    @ServicesIncomeId INT = NULL,
    @SalesTaxId INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_InvoiceBookings
            (InvoiceId, BookingId, SortOrder, PeriodStart, PeriodEnd, Rent, Discount, OfferDiscount, ServiceCharge, RoomRentExclTax, Tax,
             TransferCredit, Total, RentAccountId, ServicesIncomeId, SalesTaxId)
        VALUES (@InvoiceId, @BookingId, @SortOrder, @PeriodStart, @PeriodEnd, @Rent, @Discount, @OfferDiscount, @ServiceCharge, @RoomRentExclTax, @Tax,
             @TransferCredit, @Total, @RentAccountId, @ServicesIncomeId, @SalesTaxId);
END;
GO
SELECT name, create_date, modify_date
FROM sys.procedures
WHERE name IN (N'WN_Invoices_GetNumber', N'WN_Invoices_IsRejected', N'WN_OneTimeDiscounts_GetPendingForPeriod',
               N'WN_Invoices_GetCustomerCode', N'WN_Invoices_SetPendingApproval', N'WN_Invoices_NumberExists',
               N'WN_OneTimeDiscounts_CountAppliedToInvoice', N'WN_Invoices_GetTotalTypeWht', N'WN_Invoices_GetHeaderTotals',
               N'WN_InvoiceBookings_Insert')
ORDER BY name;
