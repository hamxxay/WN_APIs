using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

/// <summary>
/// CMB_71 "persistflow": the whole staff path for an existing customer, KEPT in SAC400: quotation, agreement sent, signed for WorkNest,
/// the customer's signed copy uploaded (the booking is made), first invoice sent, approved and paid, then the next bill generated as one
/// combined invoice with the customer's other bookings, approved and paid; and every voucher's ledger lines printed.
/// The agreement carries the customer's own stored details (read here, never printed), so the customer record is written back unchanged.
/// </summary>
public sealed partial class Phase5
{
    /// <summary>A one-page PDF standing in for the customer's signed copy.</summary>
    static byte[] SignedCopyPdf(string quotationNumber)
    {
        string t = $"BT /F1 16 Tf 60 760 Td (Signed agreement for quotation {quotationNumber} - CMB_71 test upload) Tj ET";
        string[] objs = { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {t.Length} >>\nstream\n{t}\nendstream", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        var sb = new StringBuilder("%PDF-1.4\n"); var off = new List<int>();
        for (int i = 0; i < objs.Length; i++) { off.Add(sb.Length); sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
        int x = sb.Length;
        sb.Append($"xref\n0 {objs.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in off) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objs.Length + 1} /Root 1 0 R >>\nstartxref\n{x}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    /// <summary>A full payment by cash fee receipt today; returns the receipt's voucher id.</summary>
    async Task<int> PayInFull(int inv, string who)
    {
        string guid = await S("SELECT CAST(PublicId AS NVARCHAR(50)) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv));
        var (st, _, text) = await Call(HttpMethod.Post, "api/fee-receipts", new
        {
            InvoiceIdGUID = Guid.Parse(guid), CashInHandAccountId = 101, PaymentType = "Cash", PaymentMode = "Full",
            ReceiptDate = DateTime.Today, DepositorName = who, Remarks = "CMB_71 flow: full payment"
        });
        Check($"invoice {inv} paid in full", "True|62", $"{st is >= 200 and < 300}|{await S("SELECT StatusId FROM dbo.WN_Invoices WHERE Id = @i", ("@i", inv))}");
        return await I("SELECT ISNULL(MAX(VoucherId), 0) FROM dbo.WN_FeeReceipts WHERE InvoiceIdGUID = @g AND ISNULL(Status, 1) = 1", ("@g", Guid.Parse(guid)));
    }

    async Task<string> LedgerLines(int voucherId) => await S(@"SELECT STRING_AGG(CONCAT(CHAR(10), '        ', l.AccountId, CASE WHEN l.Debit > 0 THEN ' Dr ' ELSE ' Cr ' END,
        FORMAT(l.Debit + l.Credit, 'N2'), '  ', LEFT(l.Description, 110)), '') WITHIN GROUP (ORDER BY l.Id) FROM dbo.Ledgers l WHERE l.VoucherId = @v", ("@v", voucherId));

    public async Task PersistQuotationFlowAsync(int customerId, int partner, int spaceId, DateTime start, DateTime end, int bpm, DateTime combinedMonth, int? existingQuotationId = null)
    {
        Test("flow", $"quotation to ledgers for customer {customerId}, combining with #{partner} from {combinedMonth:MMMM yyyy}");
        string switchBefore = await S("SELECT SettingValue FROM dbo.WN_BillingSettings WHERE SettingKey = N'CombineInvoices'");

        // 1. Quotation (the staff form's fields), or the one a stopped run already made.
        int qId;
        if (existingQuotationId is int eq) qId = eq;
        else
        {
            var (stQ, bQ, tQ) = await Call(HttpMethod.Post, "api/quotation", new
            {
                CustomerId = customerId, SpaceId = spaceId, StartDateTime = start, EndDateTime = end, BillingPeriodMonths = bpm,
                SecurityDepositMonths = 2, ValidUntil = DateTime.Today.AddDays(7), OfferingTypeId = 1
            });
            if (stQ >= 300) throw new InvalidOperationException("quotation refused: " + tQ[..Math.Min(300, tQ.Length)]);
            qId = Data(bQ).GetProperty("id").GetInt32();
        }
        string qNo = await S("SELECT QuotationNumber FROM dbo.WN_Quotations WHERE Id = @q", ("@q", qId));
        Note($"1. quotation {qNo} (id {qId})");

        // 2. Agreement: sent with the customer's own stored details, signed for WorkNest, signed copy uploaded -> booking.
        string? Col(Dictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v is not null && v is not DBNull && v.ToString()!.Trim() != "" ? v.ToString()!.Trim() : null;
        Dictionary<string, object?> cust = new();
        await using (var c = new Microsoft.Data.SqlClient.SqlConnection(_cs))
        {
            await c.OpenAsync();
            await using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT FirstName, LastName, Company, NTN, CnicOrPassport, SecpRegistrationNo, PhoneNumber, Address FROM dbo.WN_Customers WHERE Id = @c", c);
            cmd.Parameters.AddWithValue("@c", customerId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) for (int i = 0; i < r.FieldCount; i++) cust[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        }
        string? company = Col(cust, "Company");
        string fullName = string.Join(" ", new[] { Col(cust, "FirstName"), Col(cust, "LastName") }.Where(s => s != null));
        var (stS, bS, tS) = await Call(HttpMethod.Post, "api/agreements/send", new
        {
            QuotationId = qId, EntityType = company != null ? "Company" : "Individual", FullName = fullName, CompanyName = company,
            Ntn = Col(cust, "NTN"), Cnic = Col(cust, "CnicOrPassport"), SecpRegistrationNo = Col(cust, "SecpRegistrationNo"),
            PhoneNumber = Col(cust, "PhoneNumber"), Address = Col(cust, "Address"), RefundDays = 30, OperatingHours = "24/7",
            ContractStartDate = start, ContractEndDate = end,
            BillingFrequency = bpm switch { 2 => "Bi-Monthly", 3 => "Quarterly", 6 => "Bi-Annual", 12 => "Annual", _ => "Monthly" }
        }, quiet: true);
        if (stS >= 300) throw new InvalidOperationException("agreement not sent: " + tS[..Math.Min(300, tS.Length)]);
        int agreementId = await I("SELECT ISNULL(MAX(Id), 0) FROM dbo.WN_Agreements WHERE QuotationId = @q", ("@q", qId));
        Note($"2a. agreement #{agreementId} sent");
        const string signaturePng = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
        var (stP, _, tP) = await Call(HttpMethod.Post, $"api/agreements/{agreementId}/provider-sign", new { SignatureImage = signaturePng });
        Check("2b. signed for WorkNest", true, stP is >= 200 and < 300);

        using var form = new MultipartFormDataContent();
        var pdf = new ByteArrayContent(SignedCopyPdf(qNo));
        pdf.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(pdf, "file", $"signed-{qNo}.pdf");
        form.Add(new StringContent(DateTime.Today.ToString("yyyy-MM-dd")), "signedDate");
        form.Add(new StringContent("CMB_71 flow: signed copy received"), "note");
        var resp = await _http.PostAsync($"api/agreements/{agreementId}/sign", form);
        string signText = await resp.Content.ReadAsStringAsync();
        Note($"2c. signed copy uploaded -> {(int)resp.StatusCode}");
        using var signDoc = JsonDocument.Parse(signText);
        var sd = signDoc.RootElement;
        int booking = sd.GetProperty("data").GetProperty("bookingId").GetInt32();
        string combinedNote = sd.TryGetProperty("combinedInvoiceMessage", out var cm) ? cm.GetString() ?? "" : "none";
        Note($"    booking #{booking}; Monthly invoice: {combinedNote}");
        Check($"booking #{booking} has its rent schedule from the quotation", true,
            await I("SELECT COUNT(*) FROM dbo.WN_BookingSchedule WHERE BookingId = @b", ("@b", booking)) > 0);

        // 3. First invoice: sent, approved, paid.
        var (stF, bF, tF) = await Call(HttpMethod.Post, $"api/booking/{booking}/send-initial-invoice", quiet: true);
        if (stF >= 300) throw new InvalidOperationException("first invoice refused: " + tF[..Math.Min(300, tF.Length)]);
        int first = bF.GetProperty("invoiceId").GetInt32();
        Check("3a. first invoice approved", 200, await Approve(first));
        Note($"3. first invoice {await Header(first)}");
        int firstReceiptVoucher = await PayInFull(first, "CMB_71 flow");

        // 4. The next bill: one combined invoice with the customer's other bookings; approved, paid.
        string mineNext = await S(@"SELECT MIN(CONVERT(CHAR(10), bs.PeriodStart, 23)) FROM dbo.WN_BookingSchedule bs LEFT JOIN dbo.WN_Invoices i ON i.Id = bs.InvoiceId
            WHERE bs.BookingId = @b AND (bs.InvoiceId IS NULL OR i.StatusId IN (5, 40, 86))", ("@b", booking));
        Check($"#{booking}'s next month is {combinedMonth:yyyy-MM-dd}", combinedMonth.ToString("yyyy-MM-dd"), mineNext);
        if (switchBefore != "true") await SetSwitch(true);
        long before = await MaxInvoice();
        var (stG, _, tG) = await Call(HttpMethod.Post, $"api/booking/{partner}/generate-recurring-invoice");
        int combined = await LiveInvoiceFor(booking, combinedMonth);
        Note($"    made: {await NewInvoices(before)}");
        if (switchBefore != "true") await SetSwitch(false);
        Check($"4a. #{booking} is on one combined invoice with #{partner}", true,
            (await OnInvoice(combined)).Split('+').Contains(booking.ToString()) && (await OnInvoice(combined)).Split('+').Contains(partner.ToString()));
        Check("4b. shares add up, voucher balances", "adds up|0.00", $"{await SharesAddUp(combined)}|{(await VoucherBalance(combined)).Split(' ').Last()}");
        Check("4c. one credit line per booking per head, each naming its booking", 0,
            await I(@"SELECT COUNT(*) FROM dbo.Ledgers l JOIN dbo.WN_Invoices i ON i.VoucherId = l.VoucherId WHERE i.Id = @i AND l.Credit > 0
                      AND l.Description NOT LIKE '% - Booking #%'", ("@i", combined)));
        Check("4d. approved", 200, await Approve(combined));
        Note($"4. combined invoice {await Header(combined)} shares {await Shares(combined)}");
        int combinedReceiptVoucher = await PayInFull(combined, "CMB_71 flow");
        Check("integrity checks 16-19", "16=0 17=0 18=0 19=0", await Integrity());

        // 5. The ledgers.
        int firstVoucher = await I("SELECT ISNULL(VoucherId, 0) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", first));
        int combinedVoucher = await I("SELECT ISNULL(VoucherId, 0) FROM dbo.WN_Invoices WHERE Id = @i", ("@i", combined));
        Note($"5. LEDGERS\n    first invoice voucher {firstVoucher}:{await LedgerLines(firstVoucher)}\n    first receipt voucher {firstReceiptVoucher}:{await LedgerLines(firstReceiptVoucher)}"
            + $"\n    combined invoice voucher {combinedVoucher}:{await LedgerLines(combinedVoucher)}\n    combined receipt voucher {combinedReceiptVoucher}:{await LedgerLines(combinedReceiptVoucher)}");
        foreach (var (k, v) in new (string, object)[] { ("quotation", qNo), ("agreement", agreementId), ("booking", booking), ("firstInvoice", first),
                 ("combinedInvoice", combined), ("vouchers", $"{firstVoucher},{firstReceiptVoucher},{combinedVoucher},{combinedReceiptVoucher}") }) Ids[k] = v;
    }
}
