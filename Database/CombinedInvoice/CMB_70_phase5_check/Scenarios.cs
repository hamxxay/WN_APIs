using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The Phase 5 scenarios (Tasks/combined_invoice_build_plan.md, 5.3 to 5.6), through the real API on SAC400.
/// Business date: the real one (15 Dec 2026, the generation day). Bookings start 1 Dec 2026 (first invoice: December; next: January,
/// which the billing job bills today) unless the test needs otherwise.
/// </summary>
public sealed partial class Phase5
{
    static readonly DateTime Dec1 = new(2026, 12, 1), Nov30Next = new(2027, 11, 30), Jan1 = new(2027, 1, 1), Feb1 = new(2027, 2, 1);
    static readonly DateTime Today = new(2026, 12, 15);
    const int Wht = 1;   // WN_WHTaxRate 1 (4 %)

    public async Task SetupProbeAsync() => await Task.CompletedTask;

    // ---- helpers -------------------------------------------------------------------------------------------------------------
    async Task<int> LiveInvoiceFor(int booking, DateTime month) => await I(@"SELECT TOP 1 Id FROM dbo.WN_vw_InvoiceBookings
        WHERE BookingId = @b AND BillingPeriodStart <= @m AND ISNULL(BillingPeriodEnd, BillingPeriodStart) >= @m AND ISNULL(StatusId, 0) NOT IN (5, 40, 86)
          AND ISNULL(InvoiceTypeId, 1) NOT IN (5, 7) ORDER BY Id DESC", ("@b", booking), ("@m", month));
    async Task<string> Shares(int inv) => await S(@"SELECT ISNULL(STRING_AGG(CONCAT(BookingId, ':', CAST(Total AS DECIMAL(18,2))), ',') WITHIN GROUP (ORDER BY BookingId), 'none')
        FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", inv));
    async Task<string> OnInvoice(int inv) => await S(@"SELECT ISNULL(STRING_AGG(CAST(BookingId AS VARCHAR(10)), '+') WITHIN GROUP (ORDER BY BookingId), 'none') FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", inv));
    async Task<string> Header(int inv) => await S(@"SELECT CONCAT(Id, ' ', InvoiceNumber, '|', StatusId, '|', ApprovalStatus, '|', CAST(GrandTotal AS DECIMAL(18,2)), '|', CONVERT(CHAR(10), BillingPeriodStart, 23), '..', CONVERT(CHAR(10), BillingPeriodEnd, 23))
        FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));
    async Task<string> SharesAddUp(int inv) => await S(@"SELECT CASE WHEN ABS(i.GrandTotal - s.t) < 0.01 AND ABS(i.RoomRentExclTax - s.r) < 0.01 AND ABS(i.ServiceCharges - s.sv) < 0.01 AND ABS(i.TaxOnServiceCharges - s.x) < 0.01 THEN 'adds up' ELSE CONCAT('header ', i.GrandTotal, ' shares ', s.t) END
        FROM dbo.WN_Invoices i CROSS APPLY (SELECT SUM(Total) t, SUM(RoomRentExclTax) r, SUM(ServiceCharge) sv, SUM(Tax) x FROM dbo.WN_InvoiceBookings WHERE InvoiceId = i.Id) s WHERE i.Id = @i", ("@i", inv));
    async Task<string> VoucherBalance(int inv) => await S(@"SELECT CONCAT('lines ', COUNT(*), ', Dr-Cr ', CAST(SUM(l.Debit) - SUM(l.Credit) AS DECIMAL(18,2))) FROM dbo.Ledgers l WHERE l.VoucherId = (SELECT VoucherId FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", inv));
    async Task<string> RowsMarked(int inv) => await S(@"SELECT ISNULL(STRING_AGG(CONCAT(BookingId, ':', CONVERT(CHAR(7), PeriodStart, 23)), ',') WITHIN GROUP (ORDER BY BookingId, PeriodStart), 'none') FROM dbo.WN_BookingSchedule WHERE InvoiceId = @i", ("@i", inv));
    async Task<string> CustomerLedger(int inv) => await S(@"SELECT CONCAT(COUNT(*), ' row(s), debit ', CAST(SUM(Debit) AS DECIMAL(18,2))) FROM dbo.CustomerLedger WHERE RefId = @i AND RefNo = (SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i)", ("@i", inv));
    async Task<string> Integrity()
    {
        var lines = File.ReadAllLines("E:/WN_APIs/Database/Diagnostics_Invoice_Integrity.txt");
        int from = Array.FindIndex(lines, l => l.StartsWith("-- 16-19 summary"));
        int to = Array.FindIndex(lines, from, l => l.TrimEnd().EndsWith("<> 0;"));
        string sql = string.Join("\n", lines[from..(to + 1)]);
        await using var c = new Microsoft.Data.SqlClient.SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new Microsoft.Data.SqlClient.SqlCommand(sql, c);
        await using var r = await cmd.ExecuteReaderAsync();
        var n = new List<string>();
        while (await r.ReadAsync()) n.Add($"{r.GetString(0)[..2]}={r.GetInt32(1)}");
        return string.Join(" ", n);
    }
    async Task<int> Approve(int inv)
    {
        await Call(HttpMethod.Post, $"api/invoice/{inv}/view", quiet: true);
        var (st, _, _) = await Call(HttpMethod.Post, $"api/invoice/{inv}/approve");
        return st;
    }
    /// <summary>A cash fee receipt: "Full" (the database takes the whole balance) or "Partial" for one head (<paramref name="chargeTypeId"/>,
    /// 1 = Room Rent; <paramref name="amount"/>, when sent, must be the head's unpaid amount). ReceiptId: the invoice's active receipt, 0 when none.</summary>
    async Task<(int Status, int ReceiptId)> Pay(int inv, decimal? amount = null, string mode = "Full", int? chargeTypeId = null)
    {
        string guid = await S("SELECT CAST(PublicId AS NVARCHAR(50)) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));
        var (st, _, _) = await Call(HttpMethod.Post, "api/fee-receipts", new
        {
            InvoiceIdGUID = Guid.Parse(guid), CashInHandAccountId = 101, PaymentType = "Cash", ReceiptDate = Today, Remarks = "CMB70 test",
            DepositorName = "CMB70 Test", PaymentMode = mode, Amount = amount, ChargeTypeId = chargeTypeId
        });
        int rid = await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_FeeReceipts WHERE InvoiceIdGUID = @g AND ISNULL(Status, 1) = 1", ("@g", Guid.Parse(guid)));
        return (st, rid);
    }
    /// <summary>The door-access run (dbo.WN_HIK_AccessSuspension_Run) for a date, inside a transaction that is always rolled back:
    /// the bookings among <paramref name="bookings"/> it would suspend. No suspension row is ever kept.</summary>
    async Task<string> DoorRun(DateTime today, string bookings)
    {
        await using var c = new Microsoft.Data.SqlClient.SqlConnection(_cs);
        await c.OpenAsync();
        await using var tx = c.BeginTransaction();
        await using (var cmd = new Microsoft.Data.SqlClient.SqlCommand("SET QUOTED_IDENTIFIER ON; EXEC dbo.WN_HIK_AccessSuspension_Run @Today = @t", c, tx) { CommandTimeout = 300 })
        {
            cmd.Parameters.AddWithValue("@t", today.Date);
            await using var r = await cmd.ExecuteReaderAsync();
            do { while (await r.ReadAsync()) { } } while (await r.NextResultAsync());
        }
        await using var q = new Microsoft.Data.SqlClient.SqlCommand($@"SELECT ISNULL(STRING_AGG(CAST(BookingId AS VARCHAR(10)), ',') WITHIN GROUP (ORDER BY BookingId), 'none')
            FROM (SELECT DISTINCT BookingId FROM dbo.WN_HIK_BookingAccessSuspensions WHERE ResolvedAt IS NULL AND BookingId IN ({bookings})) x", c, tx);
        string res = Convert.ToString(await q.ExecuteScalarAsync()) ?? "none";
        await tx.RollbackAsync();
        return res;
    }
    async Task<string> Forecast(int booking)
    {
        var (_, b, _) = await Call(HttpMethod.Get, $"api/booking/{booking}", quiet: true);
        return P(Data(b), "combinedInvoiceMessage");
    }
    string Mails(int from) { lock (_api.Calls) return string.Join(" || ", _api.Calls.Skip(from).Where(c => c.StartsWith("IEmailService"))); }
    int MailMark() { lock (_api.Calls) return _api.Calls.Count; }
    async Task<string> Status(int inv) => await S("SELECT StatusId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));

    // ===========================================================================================================================
    // Pass 1: switch off. The billing job bills every due booking on its own, exactly as before (test 10; 5.7 "billing job, switch off").
    // ===========================================================================================================================
    public async Task PassOffAsync()
    {
        Test("10", "switch off: billing as today, nothing combined");
        var a = await NewCustomer("A");
        var a1 = (await NewBooking(a.Id, 73, Dec1, Nov30Next, 1)).Booking;
        var a2 = (await NewBooking(a.Id, 74, Dec1, Nov30Next, 1)).Booking;
        var a3 = (await NewBooking(a.Id, 76, Dec1, Nov30Next, 1)).Booking;
        Check("forecast with the switch off", "Combined invoices are switched off.", await Forecast(a1));
        long before = await MaxInvoice();
        int sharesBefore = await I("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings");
        await RunBillingJob();
        Note("made: " + await NewInvoices(before));
        int n = await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", before));
        int distinct = await I("SELECT COUNT(DISTINCT BookingId) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", before));
        Check("every invoice the job made is for one booking (as many invoices as bookings)", n, distinct);
        Check("no share rows written", sharesBefore, await I("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings"));
        foreach (var b in new[] { a1, a2, a3 })
        {
            int inv = await LiveInvoiceFor(b, Jan1);
            Check($"#{b}: its own January invoice", $"INV-REC-{b}-20270101|none", $"{await S("SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv))}|{await OnInvoice(inv)}");
        }
    }

    // ===========================================================================================================================
    // Pass 2: switch on.
    // ===========================================================================================================================
    public async Task PassOnAsync()
    {
        // ---- test data -----------------------------------------------------------------------------------------------------
        Test("setup", "test customers and bookings through the real path (quotation, signing's conversion, first invoice sent and approved)");
        var A = await NewCustomer("A");
        int a1 = (await NewBooking(A.Id, 73, Dec1, Nov30Next, 1)).Booking;
        int a2 = (await NewBooking(A.Id, 74, Dec1, Nov30Next, 1)).Booking;
        int a3 = (await NewBooking(A.Id, 76, Dec1, Nov30Next, 1)).Booking;
        int a4 = (await NewBooking(A.Id, 85, new DateTime(2026, 12, 16), new DateTime(2027, 12, 15), 1)).Booking;   // part month: first invoice to 31 Jan
        int a5 = (await NewBooking(A.Id, 226, Dec1, Nov30Next, 1)).Booking;                                         // location 2
        int a5b = (await NewBooking(A.Id, 227, Dec1, Nov30Next, 1)).Booking;                                        // location 2
        int a6 = (await NewBooking(A.Id, 86, Dec1, Nov30Next, 3)).Booking;                                          // every 3 months
        int a7 = (await NewBooking(A.Id, 87, Dec1, Nov30Next, 1, whtId: Wht)).Booking;                              // WHT
        int a8 = (await NewBooking(A.Id, 1, Dec1, Nov30Next, 1)).Booking;                                            // a co-working seat: receivable 2860 (offices: 2958)
        var B = await NewCustomer("B");
        int b1 = (await NewBooking(B.Id, 91, Dec1, Nov30Next, 1, whtId: Wht)).Booking;
        int b2 = (await NewBooking(B.Id, 93, Dec1, Nov30Next, 1, whtId: Wht)).Booking;
        var C = await NewCustomer("C");
        int c1 = (await NewBooking(C.Id, 94, Dec1, Nov30Next, 1, rooms: new object[] { new { SpaceId = 94 }, new { SpaceId = 95 } })).Booking;   // multi-room
        int c2 = (await NewBooking(C.Id, 96, Dec1, Nov30Next, 1)).Booking;
        var D = await NewCustomer("D");
        await Exec("UPDATE dbo.WN_Customers SET KeepInvoicesSeparate = 1 WHERE Id = @c", ("@c", D.Id));
        int d1 = (await NewBooking(D.Id, 97, Dec1, Nov30Next, 1)).Booking;
        int d2 = (await NewBooking(D.Id, 98, Dec1, Nov30Next, 1)).Booking;
        var E = await NewCustomer("E");
        var (stO, bO, _) = await Call(HttpMethod.Post, "api/admin/offers", new { Name = "CMB70 test offer", DiscountType = "PERCENT", DiscountValue = 10m, StartDate = new DateTime(2026, 12, 14), EndDate = new DateTime(2026, 12, 31), LocationId = 1, ApplyTo = "WHOLE_TERM", ApplyToDeposit = false, IsActive = true });
        int offerId = stO < 300 ? Data(bO).GetProperty("offerId").GetInt32() : 0;
        int e1 = (await NewBooking(E.Id, 100, Dec1, Nov30Next, 1)).Booking;
        await Exec("UPDATE dbo.WN_Offers SET IsActive = 0 WHERE OfferId = @o", ("@o", offerId));                     // ended before E2 is quoted
        int e2 = (await NewBooking(E.Id, 102, Dec1, Nov30Next, 1)).Booking;
        Check("offer on #E1 only", "1|0", $"{await I("SELECT CASE WHEN OfferId IS NOT NULL THEN 1 ELSE 0 END FROM dbo.WN_Bookings WHERE Id = @b", ("@b", e1))}|{await I("SELECT CASE WHEN OfferId IS NOT NULL THEN 1 ELSE 0 END FROM dbo.WN_Bookings WHERE Id = @b", ("@b", e2))}");
        var (stD, _, _) = await Call(HttpMethod.Post, $"api/booking/{e2}/one-time-discounts", new { BookingId = e2, AppliesTo = "Month", TargetMonth = Jan1, DiscountType = "Fixed", DiscountValue = 5000m, Reason = "CMB70 test one-time discount" });
        Check("one-time discount for #E2's January saved", true, stD < 300);
        await Call(HttpMethod.Post, "api/day-passes", new { CustomerCode = A.Code, LocationId = 1, SpaceId = 2, Date = "2026-12-15", Window = "full", AccessMode = "reception", Seats = 1, PriceMode = "PerSeat", Amount = 2000m, PaymentMethod = "Cash" });
        int dayPass = await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_Bookings WHERE BookingKind = N'DayPass' AND CustomerCode = @c", ("@c", A.Code));
        Note($"day pass booking: {dayPass}");
        await SetSwitch(true);

        // ---- 5.3 forecasts (the reason staff see) ---------------------------------------------------------------------------
        Test("3/4/6/7/8/9/12", "who is left out, and why (booking page forecast)");
        Note($"#{a1}: {await Forecast(a1)}");
        Check($"#{a4} part month: combined from February", true, (await Forecast(a4)).Contains("February 2027"));
        Check($"#{a5} location 2: with #{a5b} only", $"This booking's monthly invoice will be combined with #{a5b} from January 2027.", await Forecast(a5));
        Note($"#{a6}: {await Forecast(a6)}");
        Check($"#{a6} every 3 months: not combined, the cycle named", true, (await Forecast(a6)).Contains("every 3 months"));
        Note($"#{a7}: {await Forecast(a7)}");
        Check($"#{a7} WHT: not combined, the WHT setting named", true, (await Forecast(a7)).Contains("withholding tax"));
        Note($"#{a8}: {await Forecast(a8)}");
        Check($"#{a8} another receivable: not combined, the account named", true, (await Forecast(a8)).Contains("receivable account"));
        Check($"#{d1} customer keeps invoices separate", "The customer's invoices are kept separate.", await Forecast(d1));
        if (dayPass > 0) Note($"day pass #{dayPass}: {await Forecast(dayPass)}");

        // ---- 16 / 17: the billing job on the generation day -------------------------------------------------------------------
        Test("16", "billing job on the generation day (15 Dec 2026), every due booking on SAC400");
        long beforeJob = await MaxInvoice();
        await RunBillingJob();
        string all = $"{a1},{a2},{a3},{a4},{a5},{a5b},{a6},{a7},{a8},{b1},{b2},{c1},{c2},{d1},{d2},{e1},{e2}" + (dayPass > 0 ? $",{dayPass}" : "");
        Note("made for the test bookings: " + await NewInvoices(beforeJob, all));
        Note("made for other SAC400 bookings: " + await S("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a AND BookingId NOT IN (" + all + ")", ("@a", beforeJob)));
        int invA = await LiveInvoiceFor(a1, Jan1), invA5 = await LiveInvoiceFor(a5, Jan1), invB = await LiveInvoiceFor(b1, Jan1), invC = await LiveInvoiceFor(c1, Jan1), invE = await LiveInvoiceFor(e1, Jan1);
        Check("1/2: A's three bookings at location 1: one January invoice", $"{a1}+{a2}+{a3}", await OnInvoice(invA));
        Check("4: A's location-2 bookings: their own combined invoice", $"{a5}+{a5b}", await OnInvoice(invA5));
        Check("3: #A4 (part month) not billed by the job today (its first invoice runs to 31 Jan)", 0, await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a AND BookingId = @b", ("@a", beforeJob), ("@b", a4)) + await I("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings WHERE InvoiceId > @a AND BookingId = @b", ("@a", beforeJob), ("@b", a4)));
        Check("7: #A6 (every 3 months) not billed today", 0, await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a AND BookingId = @b", ("@a", beforeJob), ("@b", a6)));
        Check("6: #A7 (WHT) alone", "none", await OnInvoice(await LiveInvoiceFor(a7, Jan1)));
        Check("8: #A8 (other receivable) alone", "none", await OnInvoice(await LiveInvoiceFor(a8, Jan1)));
        Check("15: B's two WHT bookings: one invoice", $"{b1}+{b2}", await OnInvoice(invB));
        Check("11: C's multi-room booking and single room: one invoice", $"{c1}+{c2}", await OnInvoice(invC));
        Check("9: D keeps invoices separate: two invoices", "none|none|True", $"{await OnInvoice(await LiveInvoiceFor(d1, Jan1))}|{await OnInvoice(await LiveInvoiceFor(d2, Jan1))}|{await LiveInvoiceFor(d1, Jan1) != await LiveInvoiceFor(d2, Jan1)}");
        Check("13: E's two bookings: one invoice", $"{e1}+{e2}", await OnInvoice(invE));
        if (dayPass > 0) Check("12: the day pass is never billed by the job", 0, await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a AND BookingId = @b", ("@a", beforeJob), ("@b", dayPass)));
        Note("bookings on two live January rent invoices: " + await S(@"SELECT ISNULL(STRING_AGG(CONCAT(x.BookingId, ' on ', x.Ids), '; '), 'none') FROM (SELECT BookingId, STRING_AGG(CONCAT(Id, ' ', InvoiceNumber, ' type ', InvoiceTypeId, ' ', CONVERT(CHAR(10), BillingPeriodStart, 23), '..', CONVERT(CHAR(10), BillingPeriodEnd, 23)), ', ') Ids FROM dbo.WN_vw_InvoiceBookings
            WHERE BillingPeriodStart <= '2027-01-01' AND ISNULL(BillingPeriodEnd, BillingPeriodStart) >= '2027-01-01' AND ISNULL(StatusId,0) NOT IN (5,40,86)
              AND ISNULL(InvoiceTypeId,1) IN (1,2,3,6) AND ISNULL(IsCustom,0) = 0 GROUP BY BookingId HAVING COUNT(*) > 1) x"));
        Check("no booking the job billed is on two live January rent invoices", 0, await I(@"SELECT COUNT(*) FROM (SELECT BookingId FROM dbo.WN_vw_InvoiceBookings
            WHERE BillingPeriodStart <= '2027-01-01' AND ISNULL(BillingPeriodEnd, BillingPeriodStart) >= '2027-01-01' AND ISNULL(StatusId,0) NOT IN (5,40,86)
              AND ISNULL(InvoiceTypeId,1) IN (1,2,3,6) AND ISNULL(IsCustom,0) = 0 GROUP BY BookingId HAVING COUNT(*) > 1 AND MAX(Id) > @a) x", ("@a", beforeJob)));
        Check("no month billed early: nothing the job made starts after January", 0, await I("SELECT COUNT(*) FROM dbo.WN_vw_InvoiceBookings WHERE Id > @a AND BillingPeriodStart > '2027-01-31'", ("@a", beforeJob)));
        Check("integrity checks 16-19", "16=0 17=0 18=0 19=0", await Integrity());

        Test("17", "billing job run again");
        long beforeJob2 = await MaxInvoice();
        await RunBillingJob();
        Check("the second run makes nothing", "null", await NewInvoices(beforeJob2));

        // CMB_71 (browser check): stop here, with the test data and the January invoices made, and hand the ids to the browser script.
        if (StopAfterJob)
        {
            foreach (var (k, v) in new (string, object)[] { ("a1", a1), ("a2", a2), ("a3", a3), ("a4", a4), ("a5", a5), ("a5b", a5b), ("a6", a6), ("a7", a7), ("a8", a8),
                ("b1", b1), ("b2", b2), ("c1", c1), ("c2", c2), ("d1", d1), ("d2", d2), ("e1", e1), ("e2", e2),
                ("invA", invA), ("invA5", invA5), ("invB", invB), ("invC", invC), ("invE", invE),
                ("customerA", A.Id), ("customerB", B.Id), ("customerC", C.Id), ("customerD", D.Id), ("customerE", E.Id), ("codeA", A.Code) })
                Ids[k] = v;
            return;
        }

        // ---- 1, 2, 11, 13, 15: what each combined invoice holds ---------------------------------------------------------------
        Test("1/2", "A's combined January invoice");
        Note(await Header(invA) + " shares " + await Shares(invA));
        Check("three shares, adding up to the header", "adds up", await SharesAddUp(invA));
        Check("voucher balances", true, (await VoucherBalance(invA)).EndsWith("Dr-Cr 0.00"));
        Check("each booking's January marked on it", $"{a1}:2027-01,{a2}:2027-01,{a3}:2027-01", await RowsMarked(invA));
        Check("one customer-ledger debit for the whole invoice", true, (await CustomerLedger(invA)).StartsWith("1 row"));
        Check("every line tagged with its booking", "0", await S("SELECT COUNT(*) FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i AND BookingId IS NULL", ("@i", invA)));
        Test("11", "C: the multi-room share has its room lines");
        Note(await Header(invC) + " shares " + await Shares(invC));
        Check("C's shares add up, voucher balances", "adds up|0.00", $"{await SharesAddUp(invC)}|{(await VoucherBalance(invC)).Split(' ').Last()}");
        Note("lines per booking/room: " + await S(@"SELECT STRING_AGG(CONCAT(BookingId, '/', ISNULL(CAST(BookingDetailId AS VARCHAR(10)), '-'), '=', n), ', ') FROM (SELECT BookingId, BookingDetailId, COUNT(*) n FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i GROUP BY BookingId, BookingDetailId) x", ("@i", invC)));
        Check("the multi-room share's lines name both rooms", 2, await I("SELECT COUNT(DISTINCT BookingDetailId) FROM dbo.WN_InvoiceLines WHERE InvoiceId = @i AND BookingId = @b AND BookingDetailId IS NOT NULL", ("@i", invC), ("@b", c1)));
        Test("13", "E: offer and one-time discount each on their own share");
        Note(await Header(invE) + " shares " + await S("SELECT STRING_AGG(CONCAT(BookingId, ' disc ', CAST(Discount AS DECIMAL(18,2)), ' offer ', CAST(OfferDiscount AS DECIMAL(18,2))), ', ') FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i", ("@i", invE)));
        Check("#E1's share has the offer, #E2's none", "1|0", $"{await I("SELECT CASE WHEN OfferDiscount > 0 THEN 1 ELSE 0 END FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invE), ("@b", e1))}|{await I("SELECT CASE WHEN OfferDiscount > 0 THEN 1 ELSE 0 END FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invE), ("@b", e2))}");
        Check("#E2's one-time discount (5,000) on its share only (Discount less offer), applied to this invoice", $"5000.00|0.00|Applied|{invE}",
            $"{await S("SELECT CAST(Discount - ISNULL(OfferDiscount, 0) AS DECIMAL(18,2)) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invE), ("@b", e2))}|{await S("SELECT CAST(Discount - ISNULL(OfferDiscount, 0) AS DECIMAL(18,2)) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invE), ("@b", e1))}|{await S("SELECT CONCAT(Status, '|', AppliedInvoiceId) FROM dbo.WN_OneTimeDiscounts WHERE BookingId = @b", ("@b", e2))}");
        Check("E adds up, voucher balances", "adds up|0.00", $"{await SharesAddUp(invE)}|{(await VoucherBalance(invE)).Split(' ').Last()}");
        Test("15", "B: one WHT invoice; its voucher has the same shape as an ordinary WHT invoice (receivable Dr = total; revenue and tax Cr)");
        Note(await Header(invB) + " type " + await S("SELECT InvoiceTypeId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invB)) + " WHT " + await S("SELECT CONCAT(CAST(WHTRate AS DECIMAL(9,2)), '% ', CAST(WHTAmount AS DECIMAL(18,2))) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invB)) + " shares " + await Shares(invB) + "; " + await VoucherBalance(invB));
        Check("B is a WHT invoice (type 6), adds up, voucher balances", "6|adds up|0.00", $"{await S("SELECT InvoiceTypeId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invB))}|{await SharesAddUp(invB)}|{(await VoucherBalance(invB)).Split(' ').Last()}");
        Check("B's voucher: one debit line, equal to the invoice total (as ordinary WHT invoices post)", "1|1", await S(@"SELECT CONCAT(COUNT(*), '|', MAX(CASE WHEN ABS(l.Debit - i.GrandTotal) < 0.01 THEN 1 ELSE 0 END)) FROM dbo.Ledgers l JOIN dbo.WN_Invoices i ON i.VoucherId = l.VoucherId WHERE i.Id = @i AND l.Debit > 0", ("@i", invB)));

        // ---- 5.5 approval, payments, doors ----------------------------------------------------------------------------------
        Test("22", "approve, revert, reject a combined invoice");
        int mark = MailMark();
        Check("approve A's January", 200, await Approve(invA));
        string mail = Mails(mark);
        Note("e-mail: " + (mail.Length > 400 ? mail[..400] : mail));
        string sA1 = await S("SELECT s.Name FROM dbo.WN_Spaces s JOIN dbo.WN_Bookings b ON b.SpaceId = s.Id WHERE b.Id = @b", ("@b", a1));
        string sA3 = await S("SELECT s.Name FROM dbo.WN_Spaces s JOIN dbo.WN_Bookings b ON b.SpaceId = s.Id WHERE b.Id = @b", ("@b", a3));
        Check("the e-mail names every booking's space", true, mail.Contains($"{sA1} (#{a1})") && mail.Contains($"{sA3} (#{a3})"));
        var (stR, _, _) = await Call(HttpMethod.Post, $"api/invoice/{invA}/revert-approval", new { Reason = "CMB70 test revert" });
        Check("revert approval: back to approval, same invoice", $"200|{invA}|PendingApproval", $"{stR}|{await LiveInvoiceFor(a2, Jan1)}|{await S("SELECT ApprovalStatus FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invA))}");
        Check("approve again", 200, await Approve(invA));
        await Call(HttpMethod.Post, $"api/invoice/{invB}/reject");
        Check("reject B's (not approved): removed, both bookings' January free", "0|0", $"{await LiveInvoiceFor(b1, Jan1)}|{await LiveInvoiceFor(b2, Jan1)}");
        await Call(HttpMethod.Post, $"api/booking/{b2}/generate-next-invoice");
        invB = await LiveInvoiceFor(b1, Jan1);
        Check("20: generate-next-invoice on #B2 bills B's January as one invoice again, waiting for approval", $"{b1}+{b2}|PendingApproval", $"{await OnInvoice(invB)}|{await S("SELECT ApprovalStatus FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invB))}");

        Test("23/26/27", "full payment, doors, void");
        // The setup's December first invoices are unpaid and past due on the door-run dates: pay them first, so the doors answer only
        // to the combined January invoices.
        string firsts = await S("SELECT STRING_AGG(CAST(Id AS VARCHAR(10)), ',') FROM dbo.WN_Invoices WHERE BookingId IN (@a1, @a2, @a3, @c1, @c2) AND BillingPeriodStart < '2027-01-01' AND StatusId = 61",
            ("@a1", a1), ("@a2", a2), ("@a3", a3), ("@c1", c1), ("@c2", c2));
        foreach (var fi in firsts == "null" ? Array.Empty<string>() : firsts.Split(','))
            await Pay(int.Parse(fi));
        Check("the December first invoices of A1-A3, C1, C2 paid", 0, await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE BookingId IN (@a1, @a2, @a3, @c1, @c2) AND BillingPeriodStart < '2027-01-01' AND StatusId NOT IN (62, 5, 40, 86)",
            ("@a1", a1), ("@a2", a2), ("@a3", a3), ("@c1", c1), ("@c2", c2)));
        DateTime lateA = DateTime.Parse(await S("SELECT CONVERT(CHAR(10), DueOn, 23) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invA))).AddDays(8);
        Check($"26: unpaid past due + 7 days ({lateA:yyyy-MM-dd}): the door run would block all three", $"{a1},{a2},{a3}", await DoorRun(lateA, $"{a1},{a2},{a3}"));
        var (_, ridA) = await Pay(invA);
        Check("23: paid in full", "62", await Status(invA));
        Check("23: after payment nobody is blocked", "none", await DoorRun(lateA, $"{a1},{a2},{a3}"));

        Test("31", "end one booking whose combined invoice is paid");
        var (_, bE31, tE31) = await Call(HttpMethod.Post, $"api/booking/{a3}/end", new { EndDate = new DateTime(2027, 1, 20), Reason = "CMB70 test end (paid)" });
        Note("result: " + (tE31.Length > 700 ? tE31[..700] : tE31));
        Check("the paid invoice is left as it is", $"{invA}|62|{a1}+{a2}+{a3}", $"{await LiveInvoiceFor(a1, Jan1)}|{await Status(invA)}|{await OnInvoice(invA)}");
        Check("flagged for staff", true, tE31.Contains("paid", StringComparison.OrdinalIgnoreCase));
        var (stC31, _, _) = await Call(HttpMethod.Post, $"api/booking/{a3}/end/cancel");
        Check("the end is cancelled", true, stC31 < 300);

        Test("27", "void the receipt");
        await Call(HttpMethod.Post, "api/fee-receipts/void", new { Id = ridA, VoidReason = "CMB70 test void" });
        Check("invoice unpaid again", "61", await Status(invA));
        Check("doors follow: all three would be blocked again", $"{a1},{a2},{a3}", await DoorRun(lateA, $"{a1},{a2},{a3}"));

        // A part payment (FR_05) pays one head of the invoice in full: Room Rent (rent, tax, service charge, discount), Security Deposit
        // or Other Charges. A monthly invoice (combined or not) has only the Room Rent head, so it cannot be left part-paid through the
        // API: "Partial" for Room Rent pays all of it. What is checked here: a part-payment figure that is not the head's unpaid amount
        // is refused and changes nothing; the doors treat both bookings alike; paying the head pays the whole invoice.
        Test("24", "part payment on C's invoice");
        Check("approve C's January", 200, await Approve(invC));
        DateTime lateC = DateTime.Parse(await S("SELECT CONVERT(CHAR(10), DueOn, 23) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invC))).AddDays(8);
        Check("26: unpaid past due + 7: both blocked", $"{c1},{c2}", await DoorRun(lateC, $"{c1},{c2}"));
        var (stPart, ridPart) = await Pay(invC, 100000m, "Partial", 1);
        Check("a Room Rent part payment of 100,000 (not the head's unpaid amount) is refused; nothing recorded", "False|61|0",
            $"{stPart is >= 200 and < 300}|{await Status(invC)}|{ridPart}");
        string partDoors = await DoorRun(lateC, $"{c1},{c2}");
        Check("both bookings still treated alike", $"{c1},{c2}", partDoors);
        var (stRent, _) = await Pay(invC, null, "Partial", 1);
        Check("Room Rent paid as a part payment: the whole monthly invoice is paid, nobody blocked", "True|62|none",
            $"{stRent is >= 200 and < 300}|{await Status(invC)}|{await DoorRun(lateC, $"{c1},{c2}")}");

        Test("25", "1Bill");
        int ezMark = _api.EzPay.Count;
        Check("25a: approve A's location-2 combined invoice (1Bill on at location 2)", 200, await Approve(invA5));
        string ob = await S("SELECT ISNULL(NULLIF(MAX(OneBillNumber), ''), 'none') FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invA5));
        Note($"1Bill number: {ob}; EzPay calls: {string.Join(", ", _api.EzPay)}");
        Check("25a: one 1Bill number, EzPay asked once for the whole invoice", true, ob != "none" && _api.EzPay.Skip(ezMark).Count(x => x.StartsWith("add")) == 1);
        Check("25b: A's location-1 invoice (1Bill off) has no number", "none", await S("SELECT ISNULL(NULLIF(MAX(OneBillNumber), ''), 'none') FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invA)));
        await Call(HttpMethod.Put, "api/admin/invoice-content/2/onebill", new { Enabled = false });
        decimal totalA5 = Convert.ToDecimal(await Scalar("SELECT GrandTotal FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invA5)));
        var req = new HttpRequestMessage(HttpMethod.Post, "api/onebill/payment-notification") { Content = System.Net.Http.Json.JsonContent.Create(new { billno = ob, rcvdamount = totalA5.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), rcvddate = "2026-12-15", rcvdtime = "10:00:00", rcvdvia = "CMB70" }) };
        req.Headers.Add("api_key", "cmb70-notify-key");
        var resp = await _http.SendAsync(req);
        Note($"1Bill notice -> {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        Check("25/25c: paid through 1Bill after location 2 switched 1Bill off: the number still pays the one invoice", "62", await Status(invA5));
        await Call(HttpMethod.Put, "api/admin/invoice-content/2/onebill", new { Enabled = true });

        // ---- 5.4 buttons, race, failure / 5.6 ending -------------------------------------------------------------------------
        Test("19/3", "generate-recurring-invoice on one booking of a set; #A4 joins from February");
        long b19 = await MaxInvoice();
        await Call(HttpMethod.Post, $"api/booking/{a1}/generate-recurring-invoice");
        int invAFeb = await LiveInvoiceFor(a1, Feb1);
        Check("A's February: one invoice for A1, A2, A3 and A4", $"{a1}+{a2}+{a3}+{a4}", await OnInvoice(invAFeb));
        string a4Full = await S("SELECT CAST(Total AS DECIMAL(18,2)) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invAFeb), ("@b", a4));
        Note($"#A4's full February share: {a4Full}");
        // The existing rule for any booking with a rent schedule (RecurringInvoicer, build plan 2.7): the button bills the next unbilled row and
        // ignores a period in the request, so pressing again (even naming February) bills March. Checked: March as one combined invoice for
        // the same four bookings, February never billed twice.
        long b19b = await MaxInvoice();
        var (st19b, b19body, t19b) = await Call(HttpMethod.Post, $"api/booking/{a2}/generate-recurring-invoice", new { BillingPeriodStart = Feb1, BillingPeriodEnd = new DateTime(2027, 2, 28) });
        Check("pressing again on #A2: March as one invoice for the four; February still the one invoice", $"True|{a1}+{a2}+{a3}+{a4}|{invAFeb}|1",
            $"{st19b is >= 200 and < 300}|{await OnInvoice(await LiveInvoiceFor(a2, new DateTime(2027, 3, 1)))}|{await LiveInvoiceFor(a2, Feb1)}|{await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", b19b))}");
        Note("answer: " + (t19b.Length > 300 ? t19b[..300] : t19b));

        Test("29/32", "end one booking while the combined invoice waits for approval; then cancel the end");
        string febBefore = await Header(invAFeb);
        await Call(HttpMethod.Post, $"api/booking/{a4}/end", new { EndDate = new DateTime(2027, 2, 15), Reason = "CMB70 test end (pending)" });
        int invAFeb2 = await LiveInvoiceFor(a1, Feb1);
        Note($"before {febBefore}; after {await Header(invAFeb2)} shares {await Shares(invAFeb2)}");
        Check("29: rebuilt the same day as one invoice: the remaining bookings and #A4's part month", $"{a1}+{a2}+{a3}+{a4}|True", $"{await OnInvoice(invAFeb2)}|{invAFeb2 != invAFeb}");
        Check($"29: #A4's share is less than its full month ({a4Full})", true, Convert.ToDecimal(await Scalar("SELECT Total FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invAFeb2), ("@b", a4)) ?? 0m) < decimal.Parse(a4Full, System.Globalization.CultureInfo.InvariantCulture));
        await Call(HttpMethod.Post, $"api/booking/{a4}/end/cancel");
        int invAFeb3 = await LiveInvoiceFor(a4, Feb1);
        Note($"after cancel: {(invAFeb3 > 0 ? await Header(invAFeb3) + " " + await Shares(invAFeb3) : "February not billed")}");
        if (invAFeb3 == 0)
        {
            await Call(HttpMethod.Post, $"api/booking/{a1}/generate-next-invoice");
            invAFeb3 = await LiveInvoiceFor(a4, Feb1);
        }
        Check("32: February billed again as one invoice, #A4 in full", $"{a1}+{a2}+{a3}+{a4}|{a4Full}",
            $"{await OnInvoice(invAFeb3)}|{await S("SELECT CAST(Total AS DECIMAL(18,2)) FROM dbo.WN_InvoiceBookings WHERE InvoiceId = @i AND BookingId = @b", ("@i", invAFeb3), ("@b", a4))}");

        Test("30/38", "end one booking: invoice approved and unpaid; then the next month");
        Check("approve E's January", 200, await Approve(invE));
        string oldE = await Header(invE);
        await Call(HttpMethod.Post, $"api/booking/{e2}/end", new { EndDate = new DateTime(2027, 1, 10), Reason = "CMB70 test end (unpaid)" });
        int invE2 = await LiveInvoiceFor(e1, Jan1);
        Note($"before {oldE}; after {await Header(invE2)} shares {await Shares(invE2)}");
        Check("30: old invoice cancelled (status 40, as WN_Invoices_CancelById); a new number, back to approval", "40|True|PendingApproval",
            $"{await Status(invE)}|{await S("SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invE2)) != await S("SELECT InvoiceNumber FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invE))}|{await S("SELECT ApprovalStatus FROM dbo.WN_Invoices WHERE Id = @i", ("@i", invE2))}");
        Check("30: the new invoice has #E1 in full and #E2 to its end", $"{e1}+{e2}", await OnInvoice(invE2));
        await Call(HttpMethod.Post, $"api/booking/{e1}/generate-next-invoice");
        int invEFeb = await LiveInvoiceFor(e1, Feb1);
        Check("38: February for #E1 is an ordinary invoice (#E2 has ended)", $"True|none", $"{invEFeb > 0}|{await OnInvoice(invEFeb)}");

        Test("18", "billing job and the manual button at the same moment");
        Check("B's February not billed yet", 2, await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId IN (@x, @y) AND PeriodStart = '2027-02-01' AND InvoiceId IS NULL", ("@x", b1), ("@y", b2)));
        var due = new List<WorkNest.API.Services.DueBooking> { new() { BookingId = b1, ContractStart = Dec1, ContractEnd = Nov30Next, MonthlyRent = 1, BillingPeriodMonths = 1, SecurityDepositCharged = true, CurrentPeriodStart = Jan1, CurrentPeriodEnd = new DateTime(2027, 1, 31), NextBillingDate = Feb1 } };
        long b18 = await MaxInvoice();
        var t1 = Task.Run(async () =>
        {
            using var scope = _api.Services.CreateScope();
            var run = new WorkNest.API.Services.RecurringBillingRun(_cs, scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("job"),
                scope.ServiceProvider.GetService<WorkNest.Application.Interfaces.IBookingScheduleService>(), scope.ServiceProvider.GetService<WorkNest.Application.Interfaces.IBusinessClock>(),
                scope.ServiceProvider.GetService<WorkNest.API.Services.ICombinedInvoiceBuilder>());
            await using var conn = new Microsoft.Data.SqlClient.SqlConnection(_cs);
            await conn.OpenAsync();
            return await run.BillAsync(conn, due, CancellationToken.None);
        });
        var t2 = Call(HttpMethod.Post, $"api/booking/{b2}/generate-next-invoice");
        await Task.WhenAll(t1, t2);
        Note("job: " + string.Join(", ", t1.Result.Select(x => $"{x}")) + $"; button: {t2.Result.Status}");
        Check("one February invoice, for B1 and B2", $"{b1}+{b2}|1", $"{await OnInvoice(await LiveInvoiceFor(b1, Feb1))}|{await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", b18))}");

        // Forced on SAC400: a temporary CHECK constraint (WITH NOCHECK, so existing rows are not checked) refuses #C2's share row. The
        // builder has written the invoice header by then, so this proves the whole invoice is rolled back. Dropped straight after
        // (and by Program's clean-up if the run stops here). Rent and every other account always resolve (CMB_40 falls back), so no
        // data change can make the builder fail.
        // The agreed rule (build plan 2.x): a failed combined invoice is rolled back whole and logged, and the booking asked for is then
        // billed on its own as before, so billing never stops. Checked: no combined invoice, no shares, #C2's month untouched, and only
        // #C1's ordinary invoice (with its own one voucher) saved. That invoice is then rejected, so 33 can bill C's February combined.
        Test("21", "a failure inside the builder: the combined invoice leaves nothing; the booking is billed on its own");
        long b21 = await MaxInvoice();
        int vBefore = await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.Vouchers"), shBefore = await I("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings");
        await Exec($"ALTER TABLE dbo.WN_InvoiceBookings WITH NOCHECK ADD CONSTRAINT {FailConstraint} CHECK (BookingId <> {c2})");
        int st21;
        try { (st21, _, _) = await Call(HttpMethod.Post, $"api/booking/{c1}/generate-next-invoice"); }
        finally { await DropFailConstraint(); }
        Check("the temporary constraint is gone", 0, await I($"SELECT COUNT(*) FROM sys.check_constraints WHERE name = '{FailConstraint}'"));
        string made21 = await NewInvoices(b21);
        int inv21 = await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", b21));
        Note($"button -> {st21}; made: {made21}");
        Check("one new invoice: #C1 alone, no shares; no share rows added; one voucher (its own); #C2's February not marked",
            $"1|{c1}|-|{shBefore}|{vBefore + 1}|0",
            $"{await I("SELECT COUNT(*) FROM dbo.WN_Invoices WHERE Id > @a", ("@a", b21))}|{await S("SELECT BookingId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv21))}|{(await OnInvoice(inv21) == "none" ? "-" : "shares")}|{await I("SELECT COUNT(*) FROM dbo.WN_InvoiceBookings")}|{await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.Vouchers")}|{await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @y AND PeriodStart = '2027-02-01' AND InvoiceId > @a", ("@y", c2), ("@a", b21))}");
        var (st21r, _, _) = await Call(HttpMethod.Post, $"api/invoice/{inv21}/reject");
        Check("that ordinary invoice rejected (staff would): C's February free again", "True|0", $"{st21r is >= 200 and < 300}|{await LiveInvoiceFor(c1, Feb1)}");

        Test("33", "end one room of a multi-room booking on a combined invoice");
        await Call(HttpMethod.Post, $"api/booking/{c1}/generate-next-invoice");
        int invCFeb = await LiveInvoiceFor(c1, Feb1);
        Check("C's February: one invoice", $"{c1}+{c2}", await OnInvoice(invCFeb));
        var (_, ctx, ctxText) = await Call(HttpMethod.Get, $"api/booking/{c1}/rooms/end/context", quiet: true);
        int detail = 0;
        try { detail = Data(ctx).GetProperty("rooms").EnumerateArray().Last().GetProperty("bookingDetailId").GetInt32(); } catch { Note("room context: " + ctxText[..Math.Min(500, ctxText.Length)]); }
        var (_, _, t33) = await Call(HttpMethod.Post, $"api/booking/{c1}/rooms/{detail}/end", new { EndDate = new DateTime(2027, 2, 10), Reason = "CMB70 test room end", DepositAction = "Keep" });
        int invCFeb2 = await LiveInvoiceFor(c1, Feb1);
        Note($"result {(t33.Length > 500 ? t33[..500] : t33)}; after: {await Header(invCFeb2)} shares {await Shares(invCFeb2)}");
        Check("rebuilt as one invoice for both bookings; shares add up; voucher balances", $"{c1}+{c2}|True|adds up|0.00", $"{await OnInvoice(invCFeb2)}|{invCFeb2 != invCFeb}|{await SharesAddUp(invCFeb2)}|{(await VoucherBalance(invCFeb2)).Split(' ').Last()}");

        Test("34", "notice on one booking: it stops combining after its exit date");
        var (st34, _, _) = await Call(HttpMethod.Post, "api/staff/notice-periods/issue", new { BookingId = a2, NoticeDate = Today, NoticeDays = 30, StaffNote = "CMB70 test notice" });
        string exit34 = await S("SELECT CONVERT(CHAR(10), MAX(ExitDate), 23) FROM dbo.WN_NoticePeriods WHERE BookingId = @b AND Status = 'Issued'", ("@b", a2));
        Note($"notice -> {st34}; exit date {exit34}; A's next month is March 2027");
        string f34a2 = await Forecast(a2), f34a1 = await Forecast(a1);
        Note($"#{a2} after notice: {f34a2}");
        Note($"#{a1} after notice: {f34a1}");
        Check("the noticed booking's page says it is not combined, naming the notice", true, f34a2.Contains("under notice"));
        Check("the other bookings' page no longer lists it", false, f34a1.Contains($"#{a2}"));
        await Call(HttpMethod.Post, $"api/booking/{a1}/generate-next-invoice");
        int invAMar = await LiveInvoiceFor(a1, new DateTime(2027, 3, 1));
        Check("A's March: one invoice without the noticed booking (as the billing job, which does not bill it after its exit date)",
            $"{a1}+{a3}+{a4}|0", $"{await OnInvoice(invAMar)}|{await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b AND PeriodStart >= '2027-03-01' AND InvoiceId IN (SELECT Id FROM dbo.WN_Invoices WHERE StatusId NOT IN (5, 40, 86))", ("@b", a2))}");

        Test("35", "transfer with an unpaid combined invoice");
        var (_, _, t35) = await Call(HttpMethod.Post, "api/booking-transfers/preview", new { BookingId = a1, NewSpaceId = 104, EffectiveDate = new DateTime(2027, 2, 10) });
        Note(t35.Length > 500 ? t35[..500] : t35);
        Check("refused, naming the combined invoice", true, t35.Contains("one invoice for bookings"));
        Check("integrity checks 16-19 at the end", "16=0 17=0 18=0 19=0", await Integrity());
    }
}
