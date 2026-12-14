-- =====================================================================================================================
-- MRQ_05 dbo.WN_Quotations_ConvertToBooking: one multi-room quotation becomes ONE booking that holds every room.
--   Only for a multi-room quotation (WN_Quotations.DiscountMode set). A single-room quotation has DiscountMode NULL, skips both
--   new blocks and runs exactly today's statements in today's order.
--   Changes (nothing else moves):
--     1. DECLARE @DiscountMode, read in the header SELECT.
--     2. Block A (after @QuotedPerSeat): blended per-seat price (@MonthlyPrice / @Capacity); refuses when the quotation has fewer
--        than 2 room rows; takes today's UPDLOCK, HOLDLOCK range on WN_Bookings for every room (lock only), then checks every room
--        through dbo.WN_BookingRooms (own space or another booking's extra room). A taken room: rollback, one error row
--        (BookingId, BookingPublicId, ChallanNumber, ChallanValidUntil, ErrorMessage = '<room> is already booked ...'), nothing created.
--     3. Block B (after the WHT update): WN_Bookings.DiscountMode / DiscountPercent (Total mode: the SortOrder-first room's %);
--        the first detail row gets the first room's SpaceId, Seats, MonthlyRent, discount, RoomStatus (its totals stay);
--        if that row is missing or the booking's space is not one of the rooms: rollback, the same error row, nothing created;
--        one detail row per other room (FeeType 'Room', money columns 0); each room's WN_QuotationRoomSchedule rows are copied
--        into WN_BookingRoomSchedule on that room's detail row (InvoiceId NULL).
-- Base: the CURRENT definition on SAC400 (OBJECT_DEFINITION, 2026-12-14). It is newer than Database/Wht/WHT_17_quotation_grossup_and_whtaxid.txt
--   (it has SD_01's deposit changes, SYSDATETIME and the customer UserId link), so WHT_17 is NOT the base.
-- Needs: MRQ_01 (quotation rooms), MRQ_03 (room columns, WN_BookingRoomSchedule), MRQ_04 (dbo.WN_BookingRooms).
-- Run order: MRQ_03, then MRQ_04, then the rest in any order.
--
-- BEFORE YOU RUN: test database (SAC400) first, then live. First save the undo copy:
--     SELECT OBJECT_DEFINITION(OBJECT_ID(N'dbo.WN_Quotations_ConvertToBooking'));
--   Live may differ from test: this file replaces the WHOLE procedure with the test text plus the changes above, so compare
--   live's text with this file's base before running it there.
-- Run the whole file as ONE batch. Afterwards: SELECT uses_quoted_identifier, uses_ansi_nulls FROM sys.sql_modules
--   WHERE object_id = OBJECT_ID(N'dbo.WN_Quotations_ConvertToBooking');   -- both 1
-- =====================================================================================================================
CREATE   PROCEDURE [dbo].[WN_Quotations_ConvertToBooking]
        @QuotationId INT,
        @CreatedById INT = NULL
    AS
    BEGIN
        SET NOCOUNT ON;
        BEGIN TRANSACTION;
        BEGIN TRY
            DECLARE @CustomerId INT, @SpaceId INT, @StartOn DATETIME2, @EndOn DATETIME2,
                    @Subtotal DECIMAL(18,2), @DiscountPct DECIMAL(5,2), @DiscountVal DECIMAL(18,2),
                    @DiscountType NVARCHAR(20), @SecDep DECIMAL(18,2), @FloorId INT,
                    @AdvRentMonths INT, @SecDepMonths INT, @BPM INT, @SupportChargesId TINYINT,
                    @PerSeatPrice DECIMAL(18,2), @Capacity INT, @MonthlyPrice DECIMAL(18,2),
                    @OfferingType NVARCHAR(50), @SendWhtInvoice BIT, @WHTaxId DECIMAL(9,4);
            DECLARE @DiscountMode NVARCHAR(10);   -- MRQ_05: NULL = single room (today's path)
            SELECT 
                @DiscountMode = DiscountMode,   -- MRQ_05
                @CustomerId = CustomerId,
                @SpaceId = SpaceId,
                @StartOn = StartDateTime,
                @EndOn = EndDateTime,
                @Subtotal = SubtotalAmount,
                @DiscountPct = DiscountPercentage,
                @DiscountVal = DiscountAmount,
                @DiscountType = DiscountType,
                @SecDep = SecurityDeposit,
                @FloorId = FloorId,
                @AdvRentMonths = AdvanceRentMonths,
                @SecDepMonths = SecurityDepositMonths,
                @BPM = BillingPeriodMonths,
                @SupportChargesId = SupportChargesId,
                @PerSeatPrice = PerSeatBasePrice,
                @Capacity = Capacity,
                @MonthlyPrice = MonthlyBasePrice,
                @OfferingType = OfferingType,
                @SendWhtInvoice = ISNULL(SendWhtInvoice, 0),
                @WHTaxId = WHTaxId
            FROM dbo.WN_Quotations
            WHERE Id = @QuotationId;
            IF @CustomerId IS NULL
                RAISERROR('Quotation not found.', 16, 1);
            -- Map quotation offering type to booking shift type
            DECLARE @ShiftType NVARCHAR(20) = CASE 
                WHEN @OfferingType IN ('2', 'morning', 'Morning', 'Morning Shift', 'shift_morning') THEN 'morning'
                WHEN @OfferingType IN ('3', 'evening', 'Evening', 'Evening Shift', 'night', 'shift_evening') THEN 'evening'
                ELSE '24_7'
            END;
            DECLARE @OverrideUnitPrice DECIMAL(18,2) = NULL;
            IF @PerSeatPrice IS NOT NULL AND @PerSeatPrice > 0
                SET @OverrideUnitPrice = @PerSeatPrice;
            ELSE IF @MonthlyPrice IS NOT NULL AND @MonthlyPrice > 0
                SET @OverrideUnitPrice = CASE WHEN ISNULL(@Capacity, 1) > 0 THEN @MonthlyPrice / ISNULL(@Capacity, 1) ELSE @MonthlyPrice END;
            ELSE IF @Subtotal > 0 AND ISNULL(@AdvRentMonths, 1) > 0
                SET @OverrideUnitPrice = CASE 
                    WHEN ISNULL(@Capacity, 1) > 0 THEN (@Subtotal / ISNULL(@AdvRentMonths, 1)) / ISNULL(@Capacity, 1) 
                    ELSE @Subtotal / ISNULL(@AdvRentMonths, 1) 
                END;
            DECLARE @QuotedPerSeat DECIMAL(18,2) = CASE
                WHEN @PerSeatPrice IS NOT NULL AND @PerSeatPrice > 0 THEN @PerSeatPrice
                WHEN @MonthlyPrice IS NOT NULL AND @MonthlyPrice > 0 THEN @MonthlyPrice / ISNULL(NULLIF(@Capacity, 0), 1)
                ELSE NULL
            END;
            -- MRQ_05 block A: a multi-room quotation (DiscountMode set). Blended per-seat price, so seats x price = the monthly total; every room must be free.
            IF @DiscountMode IS NOT NULL
            BEGIN
                SET @OverrideUnitPrice = @MonthlyPrice / NULLIF(@Capacity, 0);
                SET @QuotedPerSeat = @MonthlyPrice / NULLIF(@Capacity, 0);
                IF (SELECT COUNT(*) FROM dbo.WN_QuotationRooms WHERE QuotationId = @QuotationId) < 2
                BEGIN
                    ROLLBACK TRANSACTION;
                    SELECT NULL AS BookingId, NULL AS BookingPublicId, NULL AS ChallanNumber, NULL AS ChallanValidUntil,
                           N'This quotation''s rooms are missing. Make a new version from the form.' AS ErrorMessage;
                    RETURN;
                END
                -- Lock only: the same UPDLOCK, HOLDLOCK range WN_Bookings_Insert takes, for every room, so two bookings of one room serialise.
                DECLARE @SpaceLock INT;
                SELECT @SpaceLock = COUNT(*)
                FROM dbo.WN_Bookings bk WITH (UPDLOCK, HOLDLOCK)
                WHERE bk.SpaceId IN (SELECT qr.SpaceId FROM dbo.WN_QuotationRooms qr WHERE qr.QuotationId = @QuotationId)
                  AND bk.IsDeleted = 0
                  AND bk.BookingStatusId IN (1, 2, 5, 33)
                  AND @StartOn < bk.EndOn
                  AND @EndOn > bk.StartOn
                  AND (@ShiftType = '24_7' OR ISNULL(bk.ShiftType, '24_7') = '24_7' OR @ShiftType = ISNULL(bk.ShiftType, '24_7'));
                -- The first taken room (by SortOrder), as a booking's own space or another booking's extra room.
                DECLARE @TakenRoom NVARCHAR(MAX) = NULL;
                SELECT TOP 1 @TakenRoom = ISNULL(COALESCE(NULLIF(s.Name, N''), s.Code), N'A room')
                FROM dbo.WN_QuotationRooms qr
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = qr.SpaceId
                WHERE qr.QuotationId = @QuotationId
                  AND EXISTS (SELECT 1
                              FROM dbo.WN_Bookings bk
                              JOIN dbo.WN_BookingRooms(NULL) br ON br.BookingId = bk.Id
                              WHERE br.SpaceId = qr.SpaceId
                                AND bk.IsDeleted = 0
                                AND bk.BookingStatusId IN (1, 2, 5, 33)
                                AND (@ShiftType = '24_7' OR ISNULL(bk.ShiftType, '24_7') = '24_7' OR @ShiftType = ISNULL(bk.ShiftType, '24_7'))
                                AND @StartOn < br.EndDate AND @EndOn > br.StartDate)
                ORDER BY qr.SortOrder;
                IF @TakenRoom IS NOT NULL
                BEGIN
                    ROLLBACK TRANSACTION;
                    SELECT NULL AS BookingId, NULL AS BookingPublicId, NULL AS ChallanNumber, NULL AS ChallanValidUntil,
                           @TakenRoom + N' is already booked for the selected date range and shift.' AS ErrorMessage;
                    RETURN;
                END
            END
            DECLARE @UserId INT, @CustomerEmail NVARCHAR(255), @CustomerFirstName NVARCHAR(100),
                    @CustomerLastName NVARCHAR(100), @CustomerPhone NVARCHAR(50), @CustomerCnic NVARCHAR(50),
                    @CustomerAddress NVARCHAR(500), @CustomerCityId INT, @CustomerNotes NVARCHAR(1000),
                    @CustomerCode NVARCHAR(20);
            SELECT TOP 1 
                @UserId = UserId,
                @CustomerEmail = Email,
                @CustomerFirstName = FirstName,
                @CustomerLastName = LastName,
                @CustomerPhone = PhoneNumber,
                @CustomerCnic = CnicOrPassport,
                @CustomerAddress = Address,
                @CustomerCityId = CityId,
                @CustomerNotes = Notes,
                @CustomerCode = Code
            FROM dbo.WN_Customers
            WHERE Id = @CustomerId;
            IF @UserId IS NOT NULL AND NOT EXISTS (SELECT 1 FROM dbo.WN_Users WHERE Id = @UserId)
            BEGIN
                SET @UserId = NULL;
            END
            IF @UserId IS NULL AND @CustomerEmail IS NOT NULL AND @CustomerEmail <> ''
            BEGIN
                SELECT TOP 1 @UserId = Id FROM dbo.WN_Users WHERE Email = @CustomerEmail;
                IF @UserId IS NOT NULL
                BEGIN
                    UPDATE dbo.WN_Customers SET UserId = @UserId WHERE Id = @CustomerId AND (UserId IS NULL OR UserId <= 0);
                END
            END
            DECLARE @CustFullName NVARCHAR(200) = RTRIM(LTRIM(ISNULL(@CustomerFirstName, '') + ' ' + ISNULL(@CustomerLastName, '')));
            IF @CustFullName = '' SET @CustFullName = ISNULL(@CustomerFirstName, 'Customer');
            DECLARE @MaxBookingIdBefore INT;
            SELECT @MaxBookingIdBefore = ISNULL(MAX(Id), 0) FROM dbo.WN_Bookings;
            EXEC dbo.WN_Bookings_Insert
                @UserId = @UserId,
                @SpaceId = @SpaceId,
                @PricingId = 0,
                @StartOn = @StartOn,
                @EndOn = @EndOn,
                @Notes = 'Converted from Quotation',
                @CreatedById = @CreatedById,
                @UserEmail = @CustomerEmail,
                @CustomerEmail = @CustomerEmail,
                @CustomerFirstName = @CustFullName,
                @CustomerLastName = @CustomerLastName,
                @CustomerPhone = @CustomerPhone,
                @CustomerCnic = @CustomerCnic,
                @CustomerAddress = @CustomerAddress,
                @CustomerCityId = @CustomerCityId,
                @CustomerNotes = @CustomerNotes,
                @DiscountPercentage = @DiscountPct,
                @DiscountAmount = @DiscountVal,
                @DiscountType = @DiscountType,
                @BillingPeriodMonths = @BPM,
                @SecurityDepositMonths = @SecDepMonths,
                @AdvanceRentMonths = @AdvRentMonths,
                @SupportChargesId = @SupportChargesId,
                @Capacity = @Capacity,
                @OverrideSubtotal = @Subtotal,
                @OverrideUnitPrice = @OverrideUnitPrice,
                @CustomerCode = @CustomerCode,
                @ShiftType = @ShiftType,
                @PerSeatBasePrice = @QuotedPerSeat,
                @SecurityDepositAmount = @SecDep;   -- SD_01: the quotation saved amount (months are passed above)
            DECLARE @NewBookingId INT = NULL;
            DECLARE @NewBookingPublicId UNIQUEIDENTIFIER = NULL;
            SELECT TOP 1 
                @NewBookingId = Id,
                @NewBookingPublicId = IdGUID
            FROM dbo.WN_Bookings
            WHERE Id > @MaxBookingIdBefore
              AND SpaceId = @SpaceId
              AND BookingDate >= DATEADD(MINUTE, -1, SYSDATETIME())
            ORDER BY Id DESC;
            IF @NewBookingId IS NULL
            BEGIN
                SELECT TOP 1 
                    @NewBookingId = Id,
                    @NewBookingPublicId = IdGUID
                FROM dbo.WN_Bookings
                WHERE SpaceId = @SpaceId
                  AND BookingDate >= DATEADD(MINUTE, -1, SYSDATETIME())
                ORDER BY Id DESC;
            END
            UPDATE dbo.WN_Quotations
            SET Status = 'Converted', 
                BookingId = @NewBookingId,
                UpdatedDate = SYSDATETIME(),
                UpdatedById = @CreatedById
            WHERE Id = @QuotationId;
            -- Copy WHT settings to the new booking
            IF @NewBookingId IS NOT NULL
            BEGIN
                UPDATE dbo.WN_Bookings
                SET SendWhtInvoice = @SendWhtInvoice,
                    WHTaxId = @WHTaxId
                WHERE Id = @NewBookingId;
            END
            -- MRQ_05 block B: the booking holds every room. Totals stay on WN_Bookings and the first detail row, as WN_Bookings_Insert wrote them.
            IF @DiscountMode IS NOT NULL AND @NewBookingId IS NOT NULL
            BEGIN
                UPDATE dbo.WN_Bookings
                SET DiscountMode = @DiscountMode,
                    DiscountPercent = CASE WHEN @DiscountMode = N'Total'
                                           THEN (SELECT TOP 1 qr.DiscountValue FROM dbo.WN_QuotationRooms qr WHERE qr.QuotationId = @QuotationId ORDER BY qr.SortOrder)
                                           ELSE NULL END
                WHERE Id = @NewBookingId;
                DECLARE @FirstDetailId INT = NULL;
                SELECT @FirstDetailId = MIN(d.Id) FROM dbo.WN_BookingDetails d WHERE d.BookingGuid = @NewBookingPublicId;
                UPDATE d
                SET SpaceId       = qr.SpaceId,
                    Seats         = qr.Seats,
                    MonthlyRent   = qr.MonthlyPrice,
                    DiscountType  = CASE WHEN @DiscountMode = N'PerRoom' THEN qr.DiscountType END,
                    DiscountValue = CASE WHEN @DiscountMode = N'PerRoom' THEN qr.DiscountValue END,
                    RoomStatus    = N'Active'
                FROM dbo.WN_BookingDetails d
                JOIN dbo.WN_QuotationRooms qr ON qr.QuotationId = @QuotationId AND qr.SpaceId = @SpaceId
                WHERE d.Id = @FirstDetailId;
                IF @@ROWCOUNT <> 1   -- no first detail row, or the booking's space is not one of the quotation's rooms: create nothing
                BEGIN
                    ROLLBACK TRANSACTION;
                    SELECT NULL AS BookingId, NULL AS BookingPublicId, NULL AS ChallanNumber, NULL AS ChallanValidUntil,
                           N'This quotation''s rooms are missing. Make a new version from the form.' AS ErrorMessage;
                    RETURN;
                END
                -- One detail row per other room (SortOrder order): the first row's columns, no money (the totals are on the first row).
                INSERT INTO dbo.WN_BookingDetails (
                    IdGUID, BookingGuid, FeeType, Amount, AccountId, CreatedOn, CreatedBy, IsDeleted, CustomerCode, CustomerName, CustomerEmail,
                    SpaceName, SpaceCode, SpaceCategory, StartDateTime, EndDateTime, RentAmount, SecurityDeposit, TotalAmount, RentAccountId,
                    DepositAccountId, PaymentMethod, Notes, SupportChargesId, AppliedChargePercentage, AppliedTaxPercentage,
                    SupportChargeAmount, TaxAmount, OfferingType, PerSeatSupportRate, AccountReceivableId, ServicesIncomeId, SalesTaxId,
                    SecurityReceivedId,
                    SpaceId, Seats, MonthlyRent, DiscountType, DiscountValue, RoomStatus)
                SELECT
                    NEWID(), f.BookingGuid, N'Room', 0, f.AccountId, f.CreatedOn, f.CreatedBy, f.IsDeleted, f.CustomerCode, f.CustomerName, f.CustomerEmail,
                    LEFT(s.Name, 255), LEFT(s.Code, 50), LEFT(sc.Label, 50), f.StartDateTime, f.EndDateTime, 0, 0, 0, f.RentAccountId,
                    f.DepositAccountId, f.PaymentMethod, f.Notes, f.SupportChargesId, f.AppliedChargePercentage, f.AppliedTaxPercentage,
                    0, 0, f.OfferingType, f.PerSeatSupportRate, f.AccountReceivableId, f.ServicesIncomeId, f.SalesTaxId,
                    f.SecurityReceivedId,
                    qr.SpaceId, qr.Seats, qr.MonthlyPrice,
                    CASE WHEN @DiscountMode = N'PerRoom' THEN qr.DiscountType END,
                    CASE WHEN @DiscountMode = N'PerRoom' THEN qr.DiscountValue END,
                    N'Active'
                FROM dbo.WN_BookingDetails f
                JOIN dbo.WN_QuotationRooms qr ON qr.QuotationId = @QuotationId AND qr.SpaceId <> @SpaceId
                LEFT JOIN dbo.WN_Spaces s WITH (NOLOCK) ON s.Id = qr.SpaceId
                LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                LEFT JOIN dbo.WN_SpaceCategories sc WITH (NOLOCK) ON sc.Id = st.CategoryId
                WHERE f.Id = @FirstDetailId
                ORDER BY qr.SortOrder;
                -- Each room's month-by-month table, on that room's detail row.
                INSERT INTO dbo.WN_BookingRoomSchedule (
                    BookingId, BookingDetailId, RowNo, PeriodStart, PeriodEnd, MonthFraction, MonthlyRent, ServiceCharge, RoomRent,
                    DiscountType, DiscountValue, DiscountAmount, OfferDiscount, RentAfterDiscount, Tax, SecurityDeposit, Total, InvoiceId)
                SELECT
                    @NewBookingId, d.Id, rs.RowNo, rs.PeriodStart, rs.PeriodEnd, rs.MonthFraction, rs.MonthlyRent, rs.ServiceCharge, rs.RoomRent,
                    rs.DiscountType, rs.DiscountValue, rs.DiscountAmount, rs.OfferDiscount, rs.RentAfterDiscount, rs.Tax, rs.SecurityDeposit, rs.Total, NULL
                FROM dbo.WN_QuotationRoomSchedule rs
                JOIN dbo.WN_QuotationRooms qr ON qr.Id = rs.QuotationRoomId
                JOIN dbo.WN_BookingDetails d ON d.BookingGuid = @NewBookingPublicId AND d.SpaceId = qr.SpaceId AND d.IsDeleted = 0
                WHERE qr.QuotationId = @QuotationId;
            END
            -- Ensure Security Deposit record is inserted if not already handled by WN_Bookings_Insert
            -- SD_01: the new booking own deposit amount, and only when there is one
            DECLARE @NewSecDep DECIMAL(18,2) = 0;
            IF @NewBookingId IS NOT NULL
                SELECT @NewSecDep = ISNULL(SecurityDepositRequired, 0) FROM dbo.WN_Bookings WITH (NOLOCK) WHERE Id = @NewBookingId;
            IF @NewSecDep > 0 AND @NewBookingId IS NOT NULL
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM dbo.WN_SecurityDeposits WITH (UPDLOCK) WHERE BookingId = @NewBookingId)
                BEGIN
                    DECLARE @DepositAccId INT = NULL;
                    DECLARE @ARAccId INT = NULL;
                    DECLARE @RentAccId INT = NULL;
                    DECLARE @ServAccId INT = NULL;
                    DECLARE @TaxAccId INT = NULL;
                    SELECT TOP 1 
                        @DepositAccId = COALESCE(s.SecurityReceivedId, st.SecurityReceivedId, s.SecurityRecivedId),
                        @ARAccId      = COALESCE(s.AccountReceivableId, st.AccountReceivableId),
                        @RentAccId    = COALESCE(s.RentAccountId, st.RentAccountId),
                        @ServAccId    = COALESCE(s.ServicesIncomeId, st.ServicesIncomeId),
                        @TaxAccId     = COALESCE(s.SalesTaxId, st.SalesTaxId)
                    FROM dbo.WN_Spaces s WITH (NOLOCK)
                    LEFT JOIN dbo.WN_SpaceTypes st WITH (NOLOCK) ON st.Id = s.SpaceTypeId
                    WHERE s.Id = @SpaceId;
                    IF @DepositAccId IS NULL
                        SELECT TOP 1 @DepositAccId = SecurityReceivedId FROM dbo.WN_ChargeTypeAccountMapping WHERE ChargeTypeId = 2;
                    INSERT INTO dbo.WN_SecurityDeposits
                        (BookingId, UserId, Amount, AccountId, StatusId, Notes, UpdatedById, SecurityReceivedId,
                         AccountReceivableId, RentAccountId, ServicesIncomeId, SalesTaxId, CustomerId, RefId, RefNo)
                    VALUES   -- SD_01: amount = the booking deposit
                        (@NewBookingId, @UserId, @NewSecDep, @DepositAccId, 1, 'Initial security deposit for booking ' + CAST(@NewBookingId AS NVARCHAR(20)), @CreatedById, @DepositAccId,
                         @ARAccId, @RentAccId, @ServAccId, @TaxAccId, @CustomerCode, NULL, NULL);
                END
            END
            INSERT INTO dbo.WN_QuotationActivities (
                QuotationId, Version, ActivityType, Message, CustomerNote, CreatedByUserId, CreatedDate
            )
            VALUES (
                @QuotationId, 1, 'Converted', 'Quotation converted to booking (ID: ' + CAST(ISNULL(@NewBookingId, 0) AS NVARCHAR(20)) + ')', NULL, @CreatedById, SYSDATETIME()
            );
            COMMIT TRANSACTION;
            SELECT 
                @NewBookingId AS BookingId,
                @NewBookingPublicId AS BookingPublicId,
                'Quotation successfully converted to booking.' AS Message;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
            THROW;
        END CATCH
    END;
