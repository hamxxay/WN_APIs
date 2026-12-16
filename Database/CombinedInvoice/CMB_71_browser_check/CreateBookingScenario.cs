using System.Text.Json;

/// <summary>
/// "Create Booking" (api/booking/create-admin) stores the booking's rent schedule, so two such bookings are billed on one combined invoice;
/// and a first invoice is the same as before the change. Run by CMB_71 "serve ... createbooking", after the Phase 5 test data.
/// </summary>
public sealed partial class Phase5
{
    /// <summary>A staff "Create Booking" as the staff site sends it (customer by e-mail). Returns the booking id and the answer's data.</summary>
    async Task<(int Booking, JsonElement Data)> AdminBooking(string email, int spaceId, DateTime start, DateTime end, int? capacity, int bpm = 1)
    {
        var (st, body, text) = await Call(HttpMethod.Post, "api/booking/create-admin", new
        {
            SpaceId = spaceId, CustomerEmail = email, StartDateTime = start, EndDateTime = end, BillingPeriodMonths = bpm, SecurityDepositMonths = 2,
            OfferingTypeId = 1, OfferingType = "24/7", DiscountType = "Percentage", DiscountValue = 0m, Capacity = capacity
        }, quiet: true);
        if (st >= 300) throw new InvalidOperationException($"Create Booking refused: {text[..Math.Min(300, text.Length)]}");
        var data = Data(body);
        int id = data.TryGetProperty("BookingId", out var b) ? b.GetInt32() : data.GetProperty("bookingId").GetInt32();
        return (id, data);
    }

    /// <summary>The booking's first invoice sent and approved; returns its id.</summary>
    async Task<int> FirstInvoice(int bookingId)
    {
        var (st, body, text) = await Call(HttpMethod.Post, $"api/booking/{bookingId}/send-initial-invoice", quiet: true);
        if (st >= 300) throw new InvalidOperationException($"first invoice refused: {text[..Math.Min(300, text.Length)]}");
        int inv = body.GetProperty("invoiceId").GetInt32();
        Check($"#{bookingId}'s first invoice approved", 200, await Approve(inv));
        return inv;
    }

    /// <summary>What a first invoice bills: total, rent, tax, deposit and period.</summary>
    Task<string> FirstFigures(int inv) => S(@"SELECT CONCAT(CAST(GrandTotal AS DECIMAL(18,2)), ' | rent ', CAST(ISNULL(RoomRentExclTax, 0) AS DECIMAL(18,2)),
        ' | tax ', CAST(ISNULL(TaxTotal, 0) AS DECIMAL(18,2)), ' | deposit ', CAST(ISNULL(SecurityDepositAmount, 0) AS DECIMAL(18,2)),
        ' | ', CONVERT(CHAR(10), BillingPeriodStart, 23), '..', CONVERT(CHAR(10), BillingPeriodEnd, 23)) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));

    /// <summary>What the customer is asked for: total, deposit and period. (A part month's split between rent and service charge follows the
    /// rent schedule now, prorating both, as quotation bookings already are; the total stays the same.)</summary>
    Task<string> FirstTotals(int inv) => S(@"SELECT CONCAT(CAST(GrandTotal AS DECIMAL(18,2)), ' | deposit ', CAST(ISNULL(SecurityDepositAmount, 0) AS DECIMAL(18,2)),
        ' | ', CONVERT(CHAR(10), BillingPeriodStart, 23), '..', CONVERT(CHAR(10), BillingPeriodEnd, 23)) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));

    public async Task CreateBookingScenarioAsync()
    {
        var Dec1 = new DateTime(2026, 12, 1); var Nov30 = new DateTime(2027, 11, 30);
        var Dec16 = new DateTime(2026, 12, 16); var Dec15 = new DateTime(2027, 12, 15);
        Test("CB", "Create Booking stores a rent schedule; two such bookings are billed on one combined invoice");

        var F = await NewCustomer("F");
        var (f1, d1) = await AdminBooking("cmb70-f@example.invalid", 104, Dec1, Nov30, 7);   // Office 334, I-8
        var (f2, d2) = await AdminBooking("cmb70-f@example.invalid", 105, Dec1, Nov30, 7);   // Office 335, I-8
        int rows1 = await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", f1));
        int rows2 = await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", f2));
        Note($"#{f1}: {rows1} schedule rows; #{f2}: {rows2}");
        Check("both Create Booking bookings have a stored rent schedule (12 months)", "12|12", $"{rows1}|{rows2}");
        Check("the answer says how many rows were stored", "12", d2.TryGetProperty("rentScheduleRows", out var rr) ? rr.ToString() : "none");
        string note2 = d2.TryGetProperty("combinedInvoiceMessage", out var m2) ? m2.GetString() ?? "" : "none";
        Note($"#{f2} Create Booking answer: {note2}");
        Check($"#{f2}'s answer: combined with #{f1} from January 2027", true, note2.Contains($"#{f1}") && note2.Contains("January 2027"));

        int i1 = await FirstInvoice(f1), i2 = await FirstInvoice(f2);
        Note($"first invoices: #{f1} {await FirstFigures(i1)}; #{f2} {await FirstFigures(i2)}");

        // The first invoice is the same as before: a twin with the same terms, its stored schedule removed (as Create Booking left it).
        Test("CB-same", "a first invoice is the same as before the change (twin bookings, old and new path)");
        var G = await NewCustomer("G");
        var (g1, _) = await AdminBooking("cmb70-g@example.invalid", 90, Dec1, Nov30, 7);      // Office 320, I-8: same price and size as 334
        await Exec("DELETE FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", g1));
        int ig = await FirstInvoice(g1);
        string newFirst = await FirstFigures(i1), oldFirst = await FirstFigures(ig);
        Note($"new path #{f1}: {newFirst}; old path #{g1}: {oldFirst}");
        Check("starting on the 1st: same first invoice (total, rent, tax, deposit, period)", oldFirst, newFirst);

        var H = await NewCustomer("H");
        var K = await NewCustomer("K");
        var (h1, _) = await AdminBooking("cmb70-h@example.invalid", 10, Dec16, Dec15, null);  // co-working seats, mid-month start
        var (k1, _) = await AdminBooking("cmb70-k@example.invalid", 11, Dec16, Dec15, null);
        await Exec("DELETE FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", k1));
        int ih = await FirstInvoice(h1), ik = await FirstInvoice(k1);
        string newMid = await FirstFigures(ih), oldMid = await FirstFigures(ik);
        Note($"new path #{h1}: {newMid}; old path #{k1}: {oldMid}");
        Check("starting mid-month (16 Dec): same total, deposit and period (the part month's rent/service split follows the schedule)", await FirstTotals(ik), await FirstTotals(ih));

        // The combined invoice: generate the next invoice on one of F's bookings.
        Test("CB-combined", "F's January: one combined invoice for both Create Booking bookings");
        long before = await MaxInvoice();
        var (stG, _, tG) = await Call(HttpMethod.Post, $"api/booking/{f1}/generate-recurring-invoice");
        int invF = await LiveInvoiceFor(f1, new DateTime(2027, 1, 1));
        Note($"made: {await NewInvoices(before)}");
        Check("one January invoice for both bookings", $"{f1}+{f2}", await OnInvoice(invF));
        Check("shares add up, voucher balances", "adds up|0.00", $"{await SharesAddUp(invF)}|{(await VoucherBalance(invF)).Split(' ').Last()}");
        Check("integrity checks 16-19", "16=0 17=0 18=0 19=0", await Integrity());
        Note($"combined invoice {await Header(invF)} shares {await Shares(invF)}");
        foreach (var (k, v) in new (string, object)[] { ("f1", f1), ("f2", f2), ("invF", invF), ("customerF", F.Id), ("g1", g1), ("h1", h1), ("k1", k1) }) Ids[k] = v;
    }
}

/// <summary>CMB_71 "persist": one combined invoice kept in SAC400 (nothing restored), for an existing customer.</summary>
public sealed partial class Phase5
{
    /// <summary>
    /// A new "Create Booking" booking for the customer (by e-mail) that lines up with their running booking <paramref name="partner"/>, its
    /// first invoice sent and approved, then the partner's next invoice generated with the switch on: one combined invoice for both, left
    /// waiting for approval. The switch is put back as it was.
    /// </summary>
    public async Task PersistCombinedAsync(string email, int partner, int spaceId, DateTime start, DateTime end, int bpm, int capacity)
    {
        Test("persist", $"a Create Booking booking that combines with #{partner}, kept in SAC400");
        string switchBefore = await S("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'");
        var (b, d) = await AdminBooking(email, spaceId, start, end, capacity, bpm);
        Note($"new booking #{b} (space {spaceId}), schedule rows {(d.TryGetProperty("rentScheduleRows", out var r) ? r.ToString() : "?")}");
        int first = await FirstInvoice(b);
        Note($"#{b}'s first invoice {first}: {await FirstFigures(first)}");
        string partnerNext = await S(@"SELECT MIN(CONVERT(CHAR(10), bs.PeriodStart, 23)) FROM dbo.WN_BookingSchedule bs LEFT JOIN dbo.WN_Invoices i ON i.Id = bs.InvoiceId
            WHERE bs.BookingId = @b AND (bs.InvoiceId IS NULL OR i.StatusId IN (5, 40, 86))", ("@b", partner));
        string mineNext = await S(@"SELECT MIN(CONVERT(CHAR(10), bs.PeriodStart, 23)) FROM dbo.WN_BookingSchedule bs LEFT JOIN dbo.WN_Invoices i ON i.Id = bs.InvoiceId
            WHERE bs.BookingId = @b AND (bs.InvoiceId IS NULL OR i.StatusId IN (5, 40, 86))", ("@b", b));
        Check($"#{b}'s next period lines up with #{partner}'s", partnerNext, mineNext);

        if (switchBefore != "true") await SetSwitch(true);
        Note($"#{b}: {await Forecast(b)}");
        long before = await MaxInvoice();
        var (st, _, text) = await Call(HttpMethod.Post, $"api/booking/{partner}/generate-recurring-invoice");
        int inv = await LiveInvoiceFor(partner, DateTime.Parse(partnerNext));
        Note($"made: {await NewInvoices(before)}");
        Check($"one invoice for #{partner} and #{b}", $"{Math.Min(partner, b)}+{Math.Max(partner, b)}", await OnInvoice(inv));
        Check("shares add up, voucher balances", "adds up|0.00", $"{await SharesAddUp(inv)}|{(await VoucherBalance(inv)).Split(' ').Last()}");
        Check("integrity checks 16-19", "16=0 17=0 18=0 19=0", await Integrity());
        Note($"combined invoice {await Header(inv)} shares {await Shares(inv)}");
        if (switchBefore != "true") await SetSwitch(false);
        Ids["booking"] = b; Ids["firstInvoice"] = first; Ids["combinedInvoice"] = inv;
    }
}
