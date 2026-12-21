-- =====================================================================================================================
-- SQLMOVE_27: batch 27 of the SQL moved out of the C# code (plan: Tasks/sp_api_optimization_plan.md, phase 4, "rule 8 lifted").
-- InvoiceContentRepository.cs (1Bill switch, invoice content stamp), OfferSnapshotStore.cs (the 10 offer snapshot columns, OFFER_01) and
-- RentScheduleRepository.cs (a quotation's rent table, OFFER_02 OfferDiscount), in their installed form. 16 new procedures:
--   dbo.WN_Locations_GetOneBillSwitch                <- InvoiceContentRepository.GetOneBillSwitchAsync (OB_08 columns)
--   dbo.WN_Locations_SetOneBillEnabled               <- InvoiceContentRepository.SetOneBillEnabledAsync (returns the rows changed)
--   dbo.WN_Invoices_GetContentRef                    <- InvoiceContentRepository.GetInvoiceRefAsync
--   dbo.WN_Invoices_StampContentVersion              <- InvoiceContentRepository.StampInvoiceAsync (returns the version kept)
--   dbo.WN_Quotations_GetOfferSnapshots              <- OfferSnapshotStore.ReadAsync (quotations; @Ids: comma list)
--   dbo.WN_Bookings_GetOfferSnapshots                <- OfferSnapshotStore.ReadAsync (bookings)
--   dbo.WN_Invoices_GetOfferSnapshots                <- OfferSnapshotStore.ReadAsync (invoices)
--   dbo.WN_Quotations_SetOfferSnapshot               <- OfferSnapshotStore.WriteAsync (quotations)
--   dbo.WN_Bookings_SetOfferSnapshot                 <- OfferSnapshotStore.WriteAsync (bookings)
--   dbo.WN_Invoices_SetOfferSnapshot                 <- OfferSnapshotStore.WriteAsync (invoices)
--   dbo.WN_Bookings_CopyOfferSnapshotFromQuotation   <- OfferSnapshotStore.CopyQuotationToBookingAsync
--   dbo.WN_Quotations_CopyOfferSnapshot              <- OfferSnapshotStore.CopyQuotationToQuotationAsync
--   dbo.WN_Bookings_ClearOfferSnapshot               <- OfferSnapshotStore.ClearAsync (bookings: the only table it is called for)
--   dbo.WN_QuotationSchedule_GetRows                 <- RentScheduleRepository.GetQuotationRowsAsync
--   dbo.WN_QuotationSchedule_InsertRow               <- RentScheduleRepository.ReplaceQuotationRowsAsync (one row; the caller's transaction)
--   dbo.WN_QuotationSchedule_CopyToQuotation         <- RentScheduleRepository.CopyQuotationRowsAsync
-- The C# built the OfferSnapshotStore SQL from the table name; here each table has its own procedure (no SQL built from names).
-- Kept in the C#: InvoiceContentRepository's OB_08 column check before SetOneBillEnabledAsync ("Run OB_08 ..."), RentScheduleRepository.IsSetUpAsync
-- and HasOfferColumnAsync (QuotationService applies offers to table quotations only after OFFER_02).
--
-- BEFORE YOU RUN: test database (SAC400) first. Live: after every feature script (OFFER_01, OFFER_02, INVC_01, OneBill/OB_08 included), before the
-- API version that calls these. Safe to run again (CREATE OR ALTER). Undo: DROP PROCEDURE each procedure named above.
-- =====================================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- The location's 1Bill switch; HasSetup = biller code and prefix are filled.
CREATE OR ALTER PROCEDURE dbo.WN_Locations_GetOneBillSwitch
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT CASE WHEN NULLIF(LTRIM(RTRIM(OneBillBillerCode)), '') IS NOT NULL AND NULLIF(LTRIM(RTRIM(OneBillPrefix)), '') IS NOT NULL THEN 1 ELSE 0 END AS HasSetup, CAST(OneBillEnabled AS INT) AS Enabled, OneBillChangedBy AS ChangedBy, OneBillChangedAt AS ChangedAt FROM dbo.WN_Locations WHERE Id = @id;
END;
GO

-- NOCOUNT stays OFF: the C# reads the rows changed (0 = no such location).
CREATE OR ALTER PROCEDURE dbo.WN_Locations_SetOneBillEnabled
    @id INT,
    @e  BIT,
    @by NVARCHAR(4000)
AS
BEGIN
    UPDATE dbo.WN_Locations SET OneBillEnabled = @e, OneBillChangedBy = @by, OneBillChangedAt = DATEADD(HOUR, 5, SYSUTCDATETIME()) WHERE Id = @id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetContentRef
    @id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT i.Id, i.LocationId, i.InvoiceContentVersionId, ISNULL((SELECT s.ActivatedFromInvoiceId FROM dbo.WN_InvoiceContentSettings s WHERE s.Id = 1), 0) AS ActivatedFromInvoiceId
    FROM dbo.WN_Invoices i WHERE i.Id = @id;
END;
GO

-- Stamps the version only once; returns the version the invoice keeps.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_StampContentVersion
    @id INT,
    @v  INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Invoices SET InvoiceContentVersionId = @v WHERE Id = @id AND InvoiceContentVersionId IS NULL;
    SELECT InvoiceContentVersionId FROM dbo.WN_Invoices WHERE Id = @id;
END;
GO

-- The offer snapshots of these quotations that carry an offer (OfferId not null).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_GetOfferSnapshots
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT Id, OfferId, OfferName, OfferDiscountType, OfferDiscountValue, OfferApplyTo, OfferApplyToDeposit, OfferDiscountAmount, ManualDiscountAmount, FinalMonthlyRent, FinalSecurityDeposit FROM dbo.WN_Quotations WITH (NOLOCK) WHERE OfferId IS NOT NULL AND Id IN (SELECT Id FROM @L);
END;
GO

-- The offer snapshots of these bookings that carry an offer (OfferId not null).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_GetOfferSnapshots
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT Id, OfferId, OfferName, OfferDiscountType, OfferDiscountValue, OfferApplyTo, OfferApplyToDeposit, OfferDiscountAmount, ManualDiscountAmount, FinalMonthlyRent, FinalSecurityDeposit FROM dbo.WN_Bookings WITH (NOLOCK) WHERE OfferId IS NOT NULL AND Id IN (SELECT Id FROM @L);
END;
GO

-- The offer snapshots of these invoices that carry an offer (OfferId not null).
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_GetOfferSnapshots
    @Ids VARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @L TABLE (Id INT PRIMARY KEY);
    INSERT INTO @L (Id) SELECT DISTINCT TRY_CAST(value AS INT) FROM STRING_SPLIT(@Ids, ',') WHERE TRY_CAST(value AS INT) IS NOT NULL;
    SELECT Id, OfferId, OfferName, OfferDiscountType, OfferDiscountValue, OfferApplyTo, OfferApplyToDeposit, OfferDiscountAmount, ManualDiscountAmount, FinalMonthlyRent, FinalSecurityDeposit FROM dbo.WN_Invoices WITH (NOLOCK) WHERE OfferId IS NOT NULL AND Id IN (SELECT Id FROM @L);
END;
GO

-- Writes the 10 offer snapshot columns of one quotation.
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_SetOfferSnapshot
    @OfferId              INT,
    @OfferName            NVARCHAR(100),
    @OfferDiscountType    VARCHAR(10),
    @OfferDiscountValue   DECIMAL(18, 2),
    @OfferApplyTo         VARCHAR(20),
    @OfferApplyToDeposit  BIT,
    @OfferDiscountAmount  DECIMAL(18, 2),
    @ManualDiscountAmount DECIMAL(18, 2),
    @FinalMonthlyRent     DECIMAL(18, 2),
    @FinalSecurityDeposit DECIMAL(18, 2),
    @Id                   INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Quotations SET OfferId = @OfferId, OfferName = @OfferName, OfferDiscountType = @OfferDiscountType,
    OfferDiscountValue = @OfferDiscountValue, OfferApplyTo = @OfferApplyTo, OfferApplyToDeposit = @OfferApplyToDeposit,
    OfferDiscountAmount = @OfferDiscountAmount, ManualDiscountAmount = @ManualDiscountAmount,
    FinalMonthlyRent = @FinalMonthlyRent, FinalSecurityDeposit = @FinalSecurityDeposit WHERE Id = @Id;
END;
GO

-- Writes the 10 offer snapshot columns of one booking.
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_SetOfferSnapshot
    @OfferId              INT,
    @OfferName            NVARCHAR(100),
    @OfferDiscountType    VARCHAR(10),
    @OfferDiscountValue   DECIMAL(18, 2),
    @OfferApplyTo         VARCHAR(20),
    @OfferApplyToDeposit  BIT,
    @OfferDiscountAmount  DECIMAL(18, 2),
    @ManualDiscountAmount DECIMAL(18, 2),
    @FinalMonthlyRent     DECIMAL(18, 2),
    @FinalSecurityDeposit DECIMAL(18, 2),
    @Id                   INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET OfferId = @OfferId, OfferName = @OfferName, OfferDiscountType = @OfferDiscountType,
    OfferDiscountValue = @OfferDiscountValue, OfferApplyTo = @OfferApplyTo, OfferApplyToDeposit = @OfferApplyToDeposit,
    OfferDiscountAmount = @OfferDiscountAmount, ManualDiscountAmount = @ManualDiscountAmount,
    FinalMonthlyRent = @FinalMonthlyRent, FinalSecurityDeposit = @FinalSecurityDeposit WHERE Id = @Id;
END;
GO

-- Writes the 10 offer snapshot columns of one invoice.
CREATE OR ALTER PROCEDURE dbo.WN_Invoices_SetOfferSnapshot
    @OfferId              INT,
    @OfferName            NVARCHAR(100),
    @OfferDiscountType    VARCHAR(10),
    @OfferDiscountValue   DECIMAL(18, 2),
    @OfferApplyTo         VARCHAR(20),
    @OfferApplyToDeposit  BIT,
    @OfferDiscountAmount  DECIMAL(18, 2),
    @ManualDiscountAmount DECIMAL(18, 2),
    @FinalMonthlyRent     DECIMAL(18, 2),
    @FinalSecurityDeposit DECIMAL(18, 2),
    @Id                   INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Invoices SET OfferId = @OfferId, OfferName = @OfferName, OfferDiscountType = @OfferDiscountType,
    OfferDiscountValue = @OfferDiscountValue, OfferApplyTo = @OfferApplyTo, OfferApplyToDeposit = @OfferApplyToDeposit,
    OfferDiscountAmount = @OfferDiscountAmount, ManualDiscountAmount = @ManualDiscountAmount,
    FinalMonthlyRent = @FinalMonthlyRent, FinalSecurityDeposit = @FinalSecurityDeposit WHERE Id = @Id;
END;
GO

-- Copies the 10 columns of a quotation onto a booking (the booking never re-evaluates WN_Offers).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_CopyOfferSnapshotFromQuotation
    @QuotationId INT,
    @BookingId   INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE b SET b.OfferId = q.OfferId, b.OfferName = q.OfferName, b.OfferDiscountType = q.OfferDiscountType,
    b.OfferDiscountValue = q.OfferDiscountValue, b.OfferApplyTo = q.OfferApplyTo, b.OfferApplyToDeposit = q.OfferApplyToDeposit,
    b.OfferDiscountAmount = q.OfferDiscountAmount, b.ManualDiscountAmount = q.ManualDiscountAmount,
    b.FinalMonthlyRent = q.FinalMonthlyRent, b.FinalSecurityDeposit = q.FinalSecurityDeposit
    FROM dbo.WN_Bookings b JOIN dbo.WN_Quotations q ON q.Id = @QuotationId WHERE b.Id = @BookingId;
END;
GO

-- Copies the 10 columns of a quotation onto another quotation (a new version keeps the offer snapshot).
CREATE OR ALTER PROCEDURE dbo.WN_Quotations_CopyOfferSnapshot
    @SourceId INT,
    @NewId    INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE n SET n.OfferId = q.OfferId, n.OfferName = q.OfferName, n.OfferDiscountType = q.OfferDiscountType,
    n.OfferDiscountValue = q.OfferDiscountValue, n.OfferApplyTo = q.OfferApplyTo, n.OfferApplyToDeposit = q.OfferApplyToDeposit,
    n.OfferDiscountAmount = q.OfferDiscountAmount, n.ManualDiscountAmount = q.ManualDiscountAmount,
    n.FinalMonthlyRent = q.FinalMonthlyRent, n.FinalSecurityDeposit = q.FinalSecurityDeposit
    FROM dbo.WN_Quotations n JOIN dbo.WN_Quotations q ON q.Id = @SourceId WHERE n.Id = @NewId;
END;
GO

-- Clears the 10 columns of a booking (a booking that must carry no offer).
CREATE OR ALTER PROCEDURE dbo.WN_Bookings_ClearOfferSnapshot
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE dbo.WN_Bookings SET OfferId = NULL, OfferName = NULL, OfferDiscountType = NULL, OfferDiscountValue = NULL,
    OfferApplyTo = NULL, OfferApplyToDeposit = NULL, OfferDiscountAmount = NULL, ManualDiscountAmount = NULL,
    FinalMonthlyRent = NULL, FinalSecurityDeposit = NULL WHERE Id = @Id;
END;
GO

CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_GetRows
    @Id INT
AS
BEGIN
    SET NOCOUNT ON;
    SELECT RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, OfferDiscount FROM dbo.WN_QuotationSchedule WITH (NOLOCK) WHERE QuotationId = @Id ORDER BY RowNo;
END;
GO

-- One row of a quotation's rent table. Money: DECIMAL(38, 20), rounded only where it is stored, as before.
CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_InsertRow
    @Q     INT,
    @RowNo INT,
    @PS    DATE,
    @PE    DATE,
    @F     DECIMAL(38, 20),
    @MR    DECIMAL(38, 20),
    @SC    DECIMAL(38, 20),
    @RR    DECIMAL(38, 20),
    @DT    NVARCHAR(20),
    @DV    DECIMAL(38, 20),
    @DA    DECIMAL(38, 20),
    @RAD   DECIMAL(38, 20),
    @Tax   DECIMAL(38, 20),
    @SD    DECIMAL(38, 20),
    @Tot   DECIMAL(38, 20),
    @OD    DECIMAL(38, 20)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationSchedule (QuotationId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, OfferDiscount)
    VALUES (@Q, @RowNo, @PS, @PE, @F, @MR, @SC, @RR, @DT, @DV, @DA, @RAD, @Tax, @SD, @Tot, @OD);
END;
GO

-- A new version of a quotation gets the rent table of the version it came from.
CREATE OR ALTER PROCEDURE dbo.WN_QuotationSchedule_CopyToQuotation
    @New INT,
    @Src INT
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.WN_QuotationSchedule (QuotationId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, OfferDiscount)
    SELECT @New, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent, DiscountType, DiscountValue, DiscountAmount, RentAfterDiscount, Tax, SecurityDeposit, Total, OfferDiscount FROM dbo.WN_QuotationSchedule WHERE QuotationId = @Src;
END;
GO
