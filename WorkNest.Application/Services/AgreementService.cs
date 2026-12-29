using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WorkNest.Application.DTOs.Agreement;
using WorkNest.Application.Helpers;
using WorkNest.Application.Interfaces;

namespace WorkNest.Application.Services
{
    public class AgreementService : IAgreementService
    {
        private readonly IDbRepository _db;
        private readonly IQuotationService _quotations;
        private readonly IEmailService _email;
        private readonly IPdfService _pdf;
        private readonly ILeaseTemplateService _templateService;
        private readonly IHtmlToPdfService _htmlToPdfService;
        private readonly IPdfMergeService _pdfMergeService;
        private readonly IBusinessClock _clock;
        private readonly ILogger<AgreementService> _logger;
        private readonly IAgreementLinks? _links;

        public AgreementService(
            IDbRepository db,
            IQuotationService quotations,
            IEmailService email,
            IPdfService pdf,
            ILeaseTemplateService templateService,
            IHtmlToPdfService htmlToPdfService,
            IPdfMergeService pdfMergeService,
            IBusinessClock clock,
            ILogger<AgreementService> logger,
            IAgreementLinks? links = null)
        {
            _clock = clock;
            _logger = logger;
            _links = links;
            _db = db;
            _quotations = quotations;
            _email = email;
            _pdf = pdf;
            _templateService = templateService;
            _htmlToPdfService = htmlToPdfService;
            _pdfMergeService = pdfMergeService;
        }

        private static string NormalizeOperatingHours(string? opHours)
        {
            if (string.IsNullOrWhiteSpace(opHours)) return "24/7";
            string raw = opHours.Trim();
            if (raw == "1" || raw.Equals("24-by-7", StringComparison.OrdinalIgnoreCase) || raw.Equals("24/7", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("24/7", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("24-by-7", StringComparison.OrdinalIgnoreCase))
                return "24/7";
            if (raw == "2" || raw.IndexOf("Morning", StringComparison.OrdinalIgnoreCase) >= 0)
                return "morning 6am to 6pm";
            if (raw == "3" || raw.IndexOf("Evening", StringComparison.OrdinalIgnoreCase) >= 0)
                return "evening 6pm to 6am";
            if (raw == "4" || raw.IndexOf("Shift", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Shift Access";
            return raw;
        }

        private const string RecurringFeeRequiredMessage = "Valid recurring fee amount is required.";

        private static void ValidateAgreementData(SendAgreementRequest request, bool feeRequired = true)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (request.QuotationId <= 0)
                throw new InvalidOperationException("Valid QuotationId is required.");

            if (string.IsNullOrWhiteSpace(request.FullName) && string.IsNullOrWhiteSpace(request.CompanyName))
                throw new InvalidOperationException("Customer Name / Company Name is required for agreement generation.");

            if (string.IsNullOrWhiteSpace(request.Cnic) && string.IsNullOrWhiteSpace(request.SecpRegistrationNo) && string.IsNullOrWhiteSpace(request.Ntn))
                throw new InvalidOperationException("Customer CNIC, NTN, or SECP Registration Number is required.");

            var cnicError = Cnic.Validate(request.Cnic);
            if (cnicError != null)
                throw new InvalidOperationException(cnicError);

            var phoneError = Phone.Validate(request.PhoneNumber);
            if (phoneError != null)
                throw new InvalidOperationException(phoneError);

            if (string.IsNullOrWhiteSpace(request.Address))
                throw new InvalidOperationException("Customer Address is required.");

            if (feeRequired && request.FeeAmount <= 0)
                throw new InvalidOperationException(RecurringFeeRequiredMessage);

            if (!request.ContractStartDate.HasValue || !request.ContractEndDate.HasValue)
                throw new InvalidOperationException("Contract start and end dates are required.");
        }

        public async Task<(byte[] PdfBytes, AgreementResponseDto Agreement)> GenerateLeaseAgreementAsync(GenerateLeaseAgreementRequest request, int? userId)
        {
            // The recurring fee is checked once the quotation is read: a quotation with a rent schedule has no fee box (the table is the fee).
            ValidateAgreementData(request, feeRequired: false);

            var q = await _quotations.GetQuotationByIdAsync(request.QuotationId)
                ?? throw new InvalidOperationException($"Quotation #{request.QuotationId} not found.");

            request.Schedule = q.Schedule;
            request.Premises = AgreementPremises.Of(q);
            SetSupportCharge(request, q);
            if (q.Schedule != null)
                request.FeeAmount = RentSchedule.MonthlyFeeOf(q.Schedule);   // a normal month's rent after discount + tax (not the whole term)
            else if (request.FeeAmount <= 0)
                throw new InvalidOperationException(RecurringFeeRequiredMessage);

            string templateName = !string.IsNullOrWhiteSpace(request.TemplateName) ? request.TemplateName : "StandardLeaseAgreement";
            var activeTemplate = await _templateService.GetActiveTemplateAsync(templateName)
                ?? throw new InvalidOperationException($"Active lease agreement template '{templateName}' not found.");

            // 1. Permanently update Customer details
            await _db.UpdateCustomerAgreementDetailsDbAsync(
                q.CustomerId,
                request.FullName,
                request.PhoneNumber,
                request.Cnic,
                request.Address,
                request.CompanyName,
                request.Ntn,
                request.SecpRegistrationNo
            );

            // Fetch dynamic location & company details from Quotation Space -> Location -> Branch -> Company
            var locComp = await _db.GetQuotationLocationAndCompanyDetailsDbAsync(q.Id);
            if (locComp != null)
            {
                if (string.IsNullOrWhiteSpace(request.CenterName) && locComp.TryGetValue("CenterName", out var cn) && cn != null)
                    request.CenterName = cn.ToString();
                if (string.IsNullOrWhiteSpace(request.VendorLegalName) && locComp.TryGetValue("VendorLegalName", out var vn) && vn != null)
                    request.VendorLegalName = vn.ToString();
                if (string.IsNullOrWhiteSpace(request.VendorAddress) && locComp.TryGetValue("VendorAddress", out var va) && va != null)
                    request.VendorAddress = va.ToString();
                if (string.IsNullOrWhiteSpace(request.VendorPhone) && locComp.TryGetValue("VendorPhone", out var vp) && vp != null)
                    request.VendorPhone = vp.ToString();
                if (string.IsNullOrWhiteSpace(request.VendorNtn) && locComp.TryGetValue("VendorNtn", out var vntn) && vntn != null)
                    request.VendorNtn = vntn.ToString();
            }

            string formattedOpHours = NormalizeOperatingHours(request.OperatingHours);
            request.OperatingHours = formattedOpHours;

            // Security deposit: the quotation's own (Security Deposit (Months) rule). The amount the send form posts is
            // ignored; 0 = no deposit row in the agreement.
            var (deposit, depositMonths) = QuotationDeposit.Of(q);
            request.SecurityDeposit = deposit;

            // Offer (snapshot on the quotation): the deposit above is already the final one. A whole-term offer also discounts the
            // recurring fee, so the fee is the snapshot's final monthly rent; a first-period offer leaves the recurring fee standard.
            // One line "Offer: <name>, <plain description>" is added to Schedule A.
            request.OfferNote = null;
            if (q.OfferId.HasValue)
            {
                request.OfferNote = $"{q.OfferName}, {OfferPricing.Describe(q.OfferDiscountType, q.OfferDiscountValue ?? 0m, q.OfferApplyTo, q.OfferApplyToDeposit == true)}";
                if (q.Schedule == null && string.Equals(q.OfferApplyTo, OfferPricing.WholeTerm, StringComparison.OrdinalIgnoreCase) && q.FinalMonthlyRent is > 0m)   // a table's fee is its own (set above)
                    request.FeeAmount = q.FinalMonthlyRent.Value;
            }

            // 2. Generate Page 1 (Dynamic Schedule & Preamble) via QuestPDF
            string qNum = q.QuotationNumber ?? $"QTN-{q.Id}";
            byte[] page1Pdf = _pdf.GenerateAgreementPdf(request, qNum, depositMonths);

            // 3. Pages 2+ from the active template via PuppeteerSharp: its typed signature places removed (signed on page 1),
            //    each annexure on a new page, and {{RENT_SCHEDULE}} filled with the rent schedule table
            byte[] staticPagesPdf = await _htmlToPdfService.ConvertHtmlToPdfAsync(
                AgreementTemplate.Compose(activeTemplate.ContentHtml, AgreementTemplate.RentScheduleFor(q, request.SecurityDeposit), q.Rooms));

            // 4. Merge Page 1 and the terms into one combined PDF
            byte[] mergedPdf = _pdfMergeService.MergePdfs(new[] { page1Pdf, staticPagesPdf });

            // 5. Save Agreement record in WN_Agreements with pinned TemplateVersionId
            int agreementId = await _db.InsertAgreementDbAsync(
                q.Id,
                q.CustomerId,
                request.EntityType,
                request.RefundDays,
                request.FeeAmount > 0 ? request.FeeAmount : q.TotalAmount,
                deposit,
                formattedOpHours,
                request.FullName ?? q.CustomerName,
                request.Cnic,
                request.PhoneNumber,
                request.Address,
                request.CompanyName,
                request.Ntn,
                request.SecpRegistrationNo,
                userId,
                activeTemplate.Id
            );

            // 6. Update Quotation Status to AgreementSent
            await _db.UpdateQuotationStatusAsync(q.Id, "AgreementSent");

            // 7. Add Activity log
            string msg = $"Lease Agreement (Template: {activeTemplate.Name} v{activeTemplate.Id}) sent to {request.FullName ?? q.CustomerName} ({request.EntityType}).";
            await _db.AddQuotationActivityAsync(q.Id, q.Version, "AgreementSent", msg, userId);

            // 8. Send Email with attached PDF asynchronously without blocking HTTP response
            string recipientEmail = !string.IsNullOrWhiteSpace(request.OverrideEmail) ? request.OverrideEmail : (q.CustomerEmail ?? "");
            if (!string.IsNullOrWhiteSpace(recipientEmail))
            {
                string customerDisplay = request.FullName ?? q.CustomerName ?? "Valued Customer";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // "View and sign your agreement" opens it for 2 days without a login.
                        string? signUrl = null;
                        try { signUrl = _links?.CreateUrl(agreementId, recipientEmail); }
                        catch (Exception linkEx) { _logger.LogWarning(linkEx, "Agreement {AgreementId}: no sign link; the e-mail points to My Agreements.", agreementId); }
                        await _email.SendAgreementEmailAsync(recipientEmail, customerDisplay, qNum, mergedPdf, signUrl);
                    }
                    catch (EmailHeldException held)
                    {
                        // Email Sending is off: the e-mail waits in Pending emails and goes out when it is switched on again.
                        // Not a failure (live 17 Nov: logged as failed by mistake): the agreement shows "Email switched off"
                        // (EmailHeld) until that e-mail goes out, then WN_EmailOutbox_Finish sets it back to AgreementSent; if the e-mail is
                        // discarded, WN_EmailOutbox_Discard sets it to EmailDiscarded ("Email discarded").
                        try
                        {
                            await _db.MarkAgreementEmailHeldDbAsync(agreementId, held.OutboxId);
                        }
                        catch (Exception markEx) { _logger.LogWarning(markEx, "Agreement {AgreementId}: could not mark it EmailHeld.", agreementId); }
                        try
                        {
                            await _db.AddQuotationActivityAsync(q.Id, q.Version, "AgreementEmailHeld",
                                $"Agreement email to {recipientEmail} is waiting in Pending emails (#{held.OutboxId}): Email Sending is off. It goes out when Email Sending is switched on, unless it is discarded.", userId);
                        }
                        catch { /* logging must never break the request */ }
                    }
                    catch (Exception ex)
                    {
                        // Make the failure visible: agreement shows "EmailFailed" in the admin list and the
                        // quotation's activity log records why. The customer can still get it from My Agreements.
                        try
                        {
                            await _db.SetAgreementStatusDbAsync(agreementId, "EmailFailed");
                            await _db.AddQuotationActivityAsync(q.Id, q.Version, "AgreementEmailFailed",
                                $"Agreement email to {recipientEmail} failed: {ex.Message}", userId);
                        }
                        catch { /* logging must never break the request */ }
                    }
                });
            }

            var dto = new AgreementResponseDto
            {
                Id = agreementId,
                QuotationId = q.Id,
                QuotationNumber = q.QuotationNumber,
                CustomerId = q.CustomerId,
                EntityType = request.EntityType,
                Status = "AgreementSent",
                SentDate = DateTime.UtcNow,
                RefundDays = request.RefundDays,
                FeeAmount = request.FeeAmount,
                SecurityDeposit = deposit,
                OperatingHours = request.OperatingHours,
                CustomerName = request.FullName ?? q.CustomerName,
                CustomerCnic = request.Cnic,
                CustomerPhone = request.PhoneNumber,
                CustomerAddress = request.Address,
                CompanyName = request.CompanyName,
                Ntn = request.Ntn,
                SecpRegistrationNo = request.SecpRegistrationNo,
                TemplateVersionId = activeTemplate.Id,
                TemplateName = activeTemplate.Name,
                CreatedOn = DateTime.UtcNow
            };

            return (mergedPdf, dto);
        }

        public async Task<IReadOnlyCollection<string>> GetQuotationCustomerEmailsAsync(int quotationId)
        {
            var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in await _db.GetQuotationCustomerEmailsAsync(quotationId) ?? new List<string>())
                if (!string.IsNullOrWhiteSpace(e)) emails.Add(e.Trim());
            var q = await _quotations.GetQuotationByIdAsync(quotationId);
            if (!string.IsNullOrWhiteSpace(q?.CustomerEmail)) emails.Add(q!.CustomerEmail!.Trim());
            return emails;
        }

        public async Task<AgreementResponseDto> SendAgreementAsync(SendAgreementRequest request, int? userId)
        {
            var genReq = new GenerateLeaseAgreementRequest
            {
                QuotationId = request.QuotationId,
                EntityType = request.EntityType,
                FullName = request.FullName,
                Cnic = request.Cnic,
                PhoneNumber = request.PhoneNumber,
                Address = request.Address,
                CompanyName = request.CompanyName,
                Ntn = request.Ntn,
                SecpRegistrationNo = request.SecpRegistrationNo,
                RefundDays = request.RefundDays,
                FeeAmount = request.FeeAmount,
                SecurityDeposit = request.SecurityDeposit,
                ContractStartDate = request.ContractStartDate,
                ContractEndDate = request.ContractEndDate,
                OperatingHours = request.OperatingHours,
                BillingFrequency = request.BillingFrequency,
                OverrideEmail = request.OverrideEmail,
                TemplateName = "StandardLeaseAgreement"
            };

            var (_, dto) = await GenerateLeaseAgreementAsync(genReq, userId);
            return dto;
        }

        public Task<byte[]> GetAgreementPdfAsync(int agreementId) => GetAgreementPdfAsync(agreementId, includeSignatures: true);

        /// <param name="includeSignatures">
        /// False only while the customer is e-signing: the document they sign (and whose SHA-256 is recorded) is the
        /// unsigned agreement. Every other download prints the stored e-signature in the customer box.
        /// </param>
        private async Task<byte[]> GetAgreementPdfAsync(int agreementId, bool includeSignatures)
        {
            var row = await _db.GetAgreementByIdDbAsync(agreementId);
            if (row == null) throw new InvalidOperationException($"Agreement #{agreementId} not found.");

            var req = new SendAgreementRequest
            {
                QuotationId = Convert.ToInt32(row["QuotationId"]),
                EntityType = row["EntityType"]?.ToString() ?? "Individual",
                FullName = row["CustomerName"]?.ToString(),
                Cnic = row["CustomerCnic"]?.ToString(),
                PhoneNumber = row["CustomerPhone"]?.ToString(),
                Address = row["CustomerAddress"]?.ToString(),
                CompanyName = row["CompanyName"]?.ToString(),
                Ntn = row["Ntn"]?.ToString(),
                SecpRegistrationNo = row["SecpRegistrationNo"]?.ToString(),
                RefundDays = row.TryGetValue("RefundDays", out var rd) && rd != null ? Convert.ToInt32(rd) : 30,
                FeeAmount = row.TryGetValue("FeeAmount", out var fa) && fa != null ? Convert.ToDecimal(fa) : 0,
                SecurityDeposit = row.TryGetValue("SecurityDeposit", out var sd) && sd != null ? Convert.ToDecimal(sd) : 0,
                OperatingHours = NormalizeOperatingHours(row.TryGetValue("OperatingHours", out var oh) && oh != null ? oh.ToString() : "24/7"),
                ContractStartDate = row.TryGetValue("StartDateTime", out var sdt) && sdt != null ? Convert.ToDateTime(sdt) : null,
                ContractEndDate = row.TryGetValue("EndDateTime", out var edt) && edt != null ? Convert.ToDateTime(edt) : null,
                CenterName = row.TryGetValue("CenterName", out var cn) && cn != null ? cn.ToString() : null,
                VendorLegalName = row.TryGetValue("VendorLegalName", out var vn) && vn != null ? vn.ToString() : null,
                VendorAddress = row.TryGetValue("VendorAddress", out var va) && va != null ? va.ToString() : null,
                VendorPhone = row.TryGetValue("VendorPhone", out var vp) && vp != null ? vp.ToString() : null,
                VendorNtn = row.TryGetValue("VendorNtn", out var vntn) && vntn != null ? vntn.ToString() : null
            };

            if (string.IsNullOrWhiteSpace(req.VendorLegalName) || string.IsNullOrWhiteSpace(req.VendorAddress))
            {
                var locComp = await _db.GetQuotationLocationAndCompanyDetailsDbAsync(req.QuotationId);
                if (locComp != null)
                {
                    if (string.IsNullOrWhiteSpace(req.CenterName) && locComp.TryGetValue("CenterName", out var locCn) && locCn != null)
                        req.CenterName = locCn.ToString();
                    if (string.IsNullOrWhiteSpace(req.VendorLegalName) && locComp.TryGetValue("VendorLegalName", out var locVn) && locVn != null)
                        req.VendorLegalName = locVn.ToString();
                    if (string.IsNullOrWhiteSpace(req.VendorAddress) && locComp.TryGetValue("VendorAddress", out var locVa) && locVa != null)
                        req.VendorAddress = locVa.ToString();
                    if (string.IsNullOrWhiteSpace(req.VendorPhone) && locComp.TryGetValue("VendorPhone", out var locVp) && locVp != null)
                        req.VendorPhone = locVp.ToString();
                    if (string.IsNullOrWhiteSpace(req.VendorNtn) && locComp.TryGetValue("VendorNtn", out var locVntn) && locVntn != null)
                        req.VendorNtn = locVntn.ToString();
                }
            }

            string qNum = row["QuotationNumber"]?.ToString() ?? $"QTN-{req.QuotationId}";

            if (includeSignatures)
            {
                try
                {
                    var es = await _db.GetAgreementESignatureDbAsync(agreementId);
                    if (es != null && es.TryGetValue("SignatureImage", out var img) && img is byte[] sig && sig.Length > 0)
                    {
                        req.CustomerSignatureImage = sig;
                        var signedAt = GetDateTime(es, "SignedAt");
                        req.CustomerSignedAt = signedAt == default ? null : signedAt;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read the e-signature of agreement {AgreementId}; the PDF is printed without it.", agreementId);
                }
                try
                {
                    var (_, ps) = await _db.GetAgreementProviderSignatureDbAsync(agreementId);
                    if (ps != null && ps.TryGetValue("SignatureImage", out var pimg) && pimg is byte[] psig && psig.Length > 0)
                    {
                        req.ProviderSignatureImage = psig;
                        req.ProviderSignerName = GetString(ps, "SignerName");
                        var pAt = GetDateTime(ps, "SignedAt");
                        req.ProviderSignedAt = pAt == default ? null : pAt;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read the WorkNest signature of agreement {AgreementId}; the PDF is printed without it.", agreementId);
                }
            }

            // Support service charge note (seats x rate) and Annexure C from the quotation; the agreement is still printed without them if the quotation cannot be read.
            WorkNest.Application.DTOs.Quotation.QuotationResponse? sq = null;
            try
            {
                sq = await _quotations.GetQuotationByIdAsync(req.QuotationId);
                if (sq != null)
                {
                    SetSupportCharge(req, sq);
                    req.Premises = AgreementPremises.Of(sq);
                    req.Schedule = sq.Schedule;   // page 1 says "see Annexure C" for a table quotation, as in the emailed copy
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read quotation {QuotationId} for the agreement support charge note.", req.QuotationId);
            }

            // 1. Generate Page 1 (Dynamic): the deposit saved with the agreement (0 = no deposit row)
            byte[] page1Pdf = _pdf.GenerateAgreementPdf(req, qNum, await SavedDepositMonthsAsync(req.QuotationId, req.SecurityDeposit));

            // 2. Load stored template HTML
            string? templateHtml = row.TryGetValue("TemplateHtml", out var th) && th != null ? th.ToString() : null;
            if (string.IsNullOrWhiteSpace(templateHtml))
            {
                var activeTemplate = await _templateService.GetActiveTemplateAsync("StandardLeaseAgreement");
                templateHtml = activeTemplate?.ContentHtml ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(templateHtml)) return page1Pdf;
            byte[] terms = await _htmlToPdfService.ConvertHtmlToPdfAsync(
                AgreementTemplate.Compose(templateHtml, sq == null ? null : AgreementTemplate.RentScheduleFor(sq, req.SecurityDeposit), sq?.Rooms));
            return _pdfMergeService.MergePdfs(new[] { page1Pdf, terms });
        }

        /// <summary>
        /// Months to print next to a saved agreement's deposit (WN_Agreements keeps the amount only): the quotation's
        /// Security Deposit (Months) when its deposit is still that amount, so a re-download matches the emailed copy;
        /// otherwise 0 (amount only).
        /// </summary>
        private async Task<int> SavedDepositMonthsAsync(int quotationId, decimal savedDeposit)
        {
            if (savedDeposit <= 0m) return 0;
            try
            {
                var q = await _quotations.GetQuotationByIdAsync(quotationId);
                if (q == null) return 0;
                var (amount, months) = QuotationDeposit.Of(q);
                return Math.Abs(amount - savedDeposit) <= 1m ? months : 0;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read quotation {QuotationId} for the agreement deposit months.", quotationId);
                return 0;
            }
        }

        /// <summary>
        /// Seats and per-seat rate for the "recurring fee includes support service charges" note on page 1. Meeting rooms are
        /// charged a percentage, not per seat, so they get no note (SupportSeats = 0).
        /// </summary>
        private static void SetSupportCharge(SendAgreementRequest req, WorkNest.Application.DTOs.Quotation.QuotationResponse q)
        {
            bool meetingRoom = (q.SpaceType ?? "").Contains("Meeting", StringComparison.OrdinalIgnoreCase)
                || (q.SpaceTypeName ?? "").Contains("Meeting", StringComparison.OrdinalIgnoreCase);
            req.SupportSeats = meetingRoom ? 0 : Math.Max(0, q.Capacity ?? 0);
            req.PerSeatSupportRate = q.PerSeatSupportRate is > 0m ? q.PerSeatSupportRate.Value : 2000.00m;
        }

        private static string? GetString(IDictionary<string, object?> r, string key)
        {
            return r.TryGetValue(key, out var val) && val != null && val != DBNull.Value ? val.ToString() : null;
        }

        private static int GetInt(IDictionary<string, object?> r, string key, int defaultVal = 0)
        {
            if (r.TryGetValue(key, out var val) && val != null && val != DBNull.Value && int.TryParse(val.ToString(), out var i))
                return i;
            return defaultVal;
        }

        private static int? GetNullableInt(IDictionary<string, object?> r, string key)
        {
            if (r.TryGetValue(key, out var val) && val != null && val != DBNull.Value && int.TryParse(val.ToString(), out var i))
                return i;
            return null;
        }

        private static decimal GetDecimal(IDictionary<string, object?> r, string key, decimal defaultVal = 0)
        {
            if (r.TryGetValue(key, out var val) && val != null && val != DBNull.Value && decimal.TryParse(val.ToString(), out var d))
                return d;
            return defaultVal;
        }

        private static DateTime GetDateTime(IDictionary<string, object?> r, string key, DateTime defaultVal = default)
        {
            if (r.TryGetValue(key, out var val) && val != null && val != DBNull.Value && DateTime.TryParse(val.ToString(), out var dt))
                return dt;
            return defaultVal;
        }

        private static DateTime? GetNullableDateTime(IDictionary<string, object?> r, string key)
        {
            if (r.TryGetValue(key, out var val) && val != null && val != DBNull.Value && DateTime.TryParse(val.ToString(), out var dt))
                return dt;
            return null;
        }

        private static AgreementResponseDto MapToAgreementDto(IDictionary<string, object?> r)
        {
            return new AgreementResponseDto
            {
                Id = GetInt(r, "Id"),
                Guid = GetString(r, "Guid"),
                QuotationId = GetInt(r, "QuotationId"),
                QuotationNumber = GetString(r, "QuotationNumber") ?? "",
                BookingId = GetNullableInt(r, "BookingId"),
                CustomerId = GetInt(r, "CustomerId"),
                EntityType = GetString(r, "EntityType") ?? "Individual",
                Status = GetString(r, "Status") ?? "AgreementSent",
                SentDate = GetDateTime(r, "SentDate", DateTime.UtcNow),
                SignedDate = GetNullableDateTime(r, "SignedDate"),
                RefundDays = GetInt(r, "RefundDays", 30),
                FeeAmount = GetDecimal(r, "FeeAmount"),
                SecurityDeposit = GetDecimal(r, "SecurityDeposit"),
                OperatingHours = GetString(r, "OperatingHours"),
                CustomerName = GetString(r, "CustomerName"),
                CustomerCnic = GetString(r, "CustomerCnic"),
                CustomerPhone = GetString(r, "CustomerPhone"),
                CustomerAddress = GetString(r, "CustomerAddress"),
                CompanyName = GetString(r, "CompanyName"),
                Ntn = GetString(r, "Ntn"),
                SecpRegistrationNo = GetString(r, "SecpRegistrationNo"),
                TemplateVersionId = GetNullableInt(r, "TemplateVersionId"),
                TemplateName = GetString(r, "TemplateName"),
                SignedPdfPath = GetString(r, "SignedPdfPath"),
                SignedPdfUploadedAt = GetNullableDateTime(r, "SignedPdfUploadedAt"),
                CreatedOn = GetDateTime(r, "CreatedOn", DateTime.UtcNow)
            };
        }

        public async Task<(IEnumerable<AgreementResponseDto> Rows, int Total)> GetAgreementsListAsync(int page, int limit, string? search, string? status,
            IReadOnlyCollection<int>? locationIds = null)
        {
            var (rows, total) = await _db.GetAgreementsListDbAsync(page, limit, search, status, locationIds);
            var list = new List<AgreementResponseDto>();

            foreach (var r in rows)
            {
                list.Add(MapToAgreementDto(r));
            }

            // Signature reminders sent (one extra query for the page); the list still loads if it fails.
            if (list.Count > 0)
            {
                try
                {
                    var stats = await _db.GetAgreementReminderStatsDbAsync(list.Select(a => a.Id));
                    foreach (var a in list)
                    {
                        if (stats.TryGetValue(a.Id, out var st))
                        {
                            a.ReminderCount = st.Count;
                            a.LastReminderAt = st.LastReminderAt;
                        }
                    }
                }
                catch { /* reminder info is optional */ }

                // How it was signed: e-signed in the portal (WN_AgreementESignatures) vs an uploaded scan. Optional too.
                try
                {
                    var esigned = await _db.GetAgreementESignatureStatsDbAsync(list.Select(a => a.Id));
                    foreach (var a in list)
                    {
                        if (esigned.TryGetValue(a.Id, out var es))
                        {
                            a.ESignedBy = es.SignerName;
                            a.ESignedAt = es.SignedAt;
                        }
                    }
                }
                catch { /* e-signature info is optional */ }

                // AGR_02: WorkNest signature (optional too)
                try
                {
                    var (installed, _) = await _db.GetAgreementProviderSignatureDbAsync(0);
                    if (installed)
                    {
                        var provider = await _db.GetAgreementProviderSignatureStatsDbAsync(list.Select(a => a.Id));
                        foreach (var a in list)
                        {
                            a.ProviderSignatureRequired = true;
                            if (provider.TryGetValue(a.Id, out var ps)) { a.ProviderSignedBy = ps.SignerName; a.ProviderSignedAt = ps.SignedAt; }
                        }
                    }
                }
                catch { /* WorkNest signature info is optional */ }
            }

            return (list, total);
        }

        public async Task<AgreementResponseDto?> GetAgreementByIdAsync(int agreementId)
        {
            var r = await _db.GetAgreementByIdDbAsync(agreementId);
            if (r == null) return null;

            return MapToAgreementDto(r);
        }

        public async Task AddSignedCopyAsync(int agreementId, string path, DateTime uploadedAtUtc, SignedCopyInfo info)
        {
            if (await _db.AddAgreementSignedCopyDbAsync(agreementId, path, uploadedAtUtc, info.Source, info.UploadedById, info.UploadedByEmail, info.Reason))
                return;
            _logger.LogWarning("Signed-copy history is not set up (script AUD_04): agreement {AgreementId} now points to {File} ({Source}, reason: {Reason}); no history row.",
                agreementId, Path.GetFileName(path), info.Source, info.Reason);
            await _db.UpdateAgreementSignedPdfDbAsync(agreementId, path, uploadedAtUtc);
        }

        public async Task<IReadOnlyList<AgreementSignedCopyDto>> GetSignedCopiesAsync(int agreementId)
        {
            var rows = await _db.GetAgreementSignedCopiesDbAsync(agreementId);
            if (rows == null) return Array.Empty<AgreementSignedCopyDto>();
            return rows.Select(r => new AgreementSignedCopyDto
            {
                Id = GetInt(r, "Id"),
                UploadedAt = DateTime.SpecifyKind(GetDateTime(r, "UploadedAt"), DateTimeKind.Utc),
                UploadedByName = GetString(r, "UploadedByName"),
                UploadedByEmail = GetString(r, "UploadedByEmail"),
                Source = GetString(r, "Source") ?? "",
                Reason = GetString(r, "Reason"),
                IsCurrent = r.TryGetValue("IsCurrent", out var cur) && cur is true,
                ReplacedAt = GetNullableDateTime(r, "ReplacedAt") is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                VoidedAt = GetNullableDateTime(r, "VoidedAt") is { } vat ? DateTime.SpecifyKind(vat, DateTimeKind.Utc) : null,
                VoidedByName = GetString(r, "VoidedByName"),
                VoidReason = GetString(r, "VoidReason"),
                FilePath = GetString(r, "FilePath") ?? ""
            }).ToList();
        }

        /// <summary>
        /// Signed agreement came back: mark it signed, create the booking from its quotation, and date the
        /// agreement, booking and challan on <paramref name="signedDate"/> (the date on the signed agreement).
        /// </summary>
        private async Task<int> ResolveCustomerIdAsync(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return 0;
            var user = await _db.GetUserByEmailAsync(email);
            if (user == null) return 0;
            int customerId = user.TryGetValue("CustomerId", out var cid) && cid != null ? Convert.ToInt32(cid) : 0;
            int userId = user.TryGetValue("Id", out var uid) && uid != null ? Convert.ToInt32(uid) : 0;
            if (customerId <= 0 && userId > 0)
            {
                var cust = await _db.GetCustomerByUserIdAsync(userId);
                if (cust != null && cust.TryGetValue("Id", out var custId) && custId != null) customerId = Convert.ToInt32(custId);
            }
            return customerId;
        }

        public async Task<IEnumerable<IDictionary<string, object?>>> GetMyAgreementsAsync(string email)
        {
            int customerId = await ResolveCustomerIdAsync(email);
            if (customerId <= 0) return Enumerable.Empty<IDictionary<string, object?>>();
            var rows = (await _db.GetCustomerAgreementsDbAsync(customerId)).ToList();
            // "Email switched off" / "Email discarded" are for staff: to the customer (website / app) the agreement is simply
            // sent and can be signed.
            foreach (var r in rows)
                if (r.TryGetValue("Status", out var st) && (string.Equals(st?.ToString(), "EmailHeld", StringComparison.OrdinalIgnoreCase)
                                                            || string.Equals(st?.ToString(), "EmailDiscarded", StringComparison.OrdinalIgnoreCase)))
                    r["Status"] = "AgreementSent";
            // A multi-room agreement names every room, not just the first.
            foreach (var r in rows)
            {
                try
                {
                    if (r.TryGetValue("QuotationId", out var qid) && qid != null
                        && await _quotations.GetRoomsLabelAsync(Convert.ToInt32(qid)) is string label)
                        r["SpaceName"] = label;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read the rooms of an agreement's quotation; My Agreements shows the first room.");
                }
            }
            return rows;
        }

        /// <summary>A newer agreement was sent for the same quotation (only the latest one can be signed).</summary>
        public async Task<bool> HasNewerAgreementAsync(AgreementResponseDto agreement)
        {
            if (agreement.CustomerId <= 0) return false;
            var rows = await _db.GetCustomerAgreementsDbAsync(agreement.CustomerId);
            return rows.Any(r => r.TryGetValue("QuotationId", out var q) && q != null && Convert.ToInt32(q) == agreement.QuotationId
                              && r.TryGetValue("Id", out var id) && id != null && Convert.ToInt32(id) > agreement.Id);
        }

        public async Task<bool> IsOwnAgreementAsync(string email, int agreementId)
        {
            int customerId = await ResolveCustomerIdAsync(email);
            if (customerId <= 0) return false;
            return (await _db.GetCustomerAgreementsDbAsync(customerId)).Any(r => r.TryGetValue("Id", out var id) && id != null && Convert.ToInt32(id) == agreementId);
        }

        public async Task MarkCustomerSignedUploadAsync(int agreementId, DateTime signedDate)
        {
            await _db.SetAgreementStatusDbAsync(agreementId, "SignedUploaded", signedDate);
        }

        // One conversion at a time per quotation: a double click, or a customer upload racing an admin "mark signed",
        // used to create two bookings (each with its own deposit and invoices).
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Threading.SemaphoreSlim> ConvertLocks = new();

        public Task EnsureQuotationBookableAsync(int quotationId) => _quotations.EnsureMultiRoomBookableAsync(quotationId);

        public async Task<AgreementResponseDto> MarkAgreementSignedAsync(int agreementId, int? userId, string? note, DateTime? signedDate = null)
        {
            var row = await _db.GetAgreementByIdDbAsync(agreementId);
            if (row == null) throw new InvalidOperationException("Agreement record not found.");
            int quotationId = Convert.ToInt32(row["QuotationId"]);

            var gate = ConvertLocks.GetOrAdd(quotationId, _ => new System.Threading.SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                return await MarkAgreementSignedLockedAsync(agreementId, quotationId, userId, signedDate);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<AgreementResponseDto> MarkAgreementSignedLockedAsync(int agreementId, int quotationId, int? userId, DateTime? signedDate)
        {
            // Re-read under the lock: a request that waited must not convert a second time.
            var current = await GetAgreementByIdAsync(agreementId)
                          ?? throw new InvalidOperationException("Agreement record not found.");
            if (current.BookingId is > 0) return current; // already converted (e.g. the first of two clicks)
            await _quotations.EnsureMultiRoomBookableAsync(quotationId);   // a multi-room quotation: nothing is marked signed until MRQ_03 to MRQ_14 have run
            await EnsureProviderSignedAsync(agreementId);   // AGR_02: WorkNest signs before the booking exists
            var quotation = await _db.GetQuotationByIdAsync(quotationId);
            if (quotation != null && quotation.TryGetValue("Status", out var qs) && string.Equals(qs?.ToString(), "Converted", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This quotation has already been converted to a booking. Open the booking from Bookings instead of signing it again.");

            // 1. Update Agreement to Signed
            await _db.MarkAgreementSignedDbAsync(agreementId, userId);

            // 2. Update Quotation Status to Signed
            await _db.UpdateQuotationStatusAsync(quotationId, "Signed");

            // 3. Convert Quotation to Booking
            var convertRes = await _quotations.ConvertQuotationToBookingAsync(quotationId, userId);
            int? bookingId = null;
            if (convertRes.TryGetValue("BookingId", out var bVal) && bVal != null)
            {
                bookingId = Convert.ToInt32(bVal);
                await _db.SetAgreementBookingIdAsync(agreementId, bookingId.Value);
            }
            if (bookingId == null)
                throw new InvalidOperationException("The agreement was marked signed but no booking was created. Check the quotation's space and dates.");

            // 4. Date everything on the agreement's signed date
            await _db.ApplyAgreementSignedDateDbAsync(agreementId, bookingId, (signedDate ?? _clock.Today).Date);

            // Re-read this agreement (the old code read only the newest one and failed for older agreements)
            return await GetAgreementByIdAsync(agreementId)
                   ?? throw new InvalidOperationException("Failed to retrieve updated agreement.");
        }

        // ---------------- Electronic signature (customer portal) ----------------

        /// <summary>
        /// The e-signed agreement: the agreement exactly as the customer downloads it (my/{id}/pdf) followed by the
        /// "Electronic signature certificate" page. Sets <see cref="AgreementESignatureEvidence.DocumentSha256"/> to the
        /// SHA-256 of the agreement as presented for signing (before the certificate is added).
        /// </summary>
        public async Task<byte[]> BuildESignedPdfAsync(AgreementESignatureEvidence evidence)
        {
            byte[] original = await GetAgreementPdfAsync(evidence.AgreementId, includeSignatures: false);
            evidence.DocumentSha256 = Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant();
            byte[] certificate = _pdf.GenerateESignatureCertificatePdf(evidence);
            return _pdfMergeService.MergePdfs(new[] { original, certificate });
        }

        /// <summary>
        /// "Download Signed Agreement" for an e-signed agreement, built when downloaded: the agreement with the customer's
        /// e-signature (and WorkNest's, once signed) on page 1, followed by the e-signature certificate. The certificate keeps
        /// the SHA-256 recorded at signing, i.e. of the agreement as presented for signing (without the signatures).
        /// Null when there is no e-signature, or a file uploaded by hand has since replaced the e-signed copy (it is served as uploaded).
        /// </summary>
        public async Task<byte[]?> GetESignedAgreementPdfAsync(int agreementId)
        {
            var es = await _db.GetAgreementESignatureDbAsync(agreementId);
            if (es == null || !(es.TryGetValue("SignatureImage", out var img) && img is byte[] sig && sig.Length > 0)) return null;
            var agreement = await GetAgreementByIdAsync(agreementId);
            if (agreement == null) return null;
            var current = (await GetSignedCopiesAsync(agreementId)).FirstOrDefault(c => c.IsCurrent);
            if (current?.Source is SignedCopySource.StaffUpload or SignedCopySource.CustomerUpload or SignedCopySource.Amendment) return null;

            var evidence = new AgreementESignatureEvidence
            {
                AgreementId = agreementId,
                QuotationNumber = agreement.QuotationNumber,
                CustomerName = !string.IsNullOrWhiteSpace(agreement.CompanyName) ? $"{agreement.CompanyName} ({agreement.CustomerName})" : agreement.CustomerName,
                SignerName = GetString(es, "SignerName") ?? agreement.CustomerName ?? "",
                SignerEmail = GetString(es, "SignerEmail"),
                SignedAt = GetDateTime(es, "SignedAt"),
                IpAddress = GetString(es, "IpAddress"),
                UserAgent = GetString(es, "UserAgent"),
                DocumentSha256 = GetString(es, "DocumentSha256") ?? "",
                SignatureImage = sig
            };
            byte[] signedAgreement = await GetAgreementPdfAsync(agreementId, includeSignatures: true);
            return _pdfMergeService.MergePdfs(new[] { signedAgreement, _pdf.GenerateESignatureCertificatePdf(evidence) });
        }

        /// <summary>
        /// The e-signed PDF is stored: hold the agreement as "SignedUploaded" (signed today), record the evidence and the
        /// activity, then create the booking exactly like an admin "mark signed". When the booking can't be created
        /// (e.g. the quotation's space or dates need attention) the agreement stays "SignedUploaded" with the signed copy
        /// on file, so staff finish it with the existing "mark signed".
        /// </summary>
        public async Task<ESignAgreementResult> CompleteESignatureAsync(AgreementESignatureEvidence evidence, int? userId)
        {
            int agreementId = evidence.AgreementId;
            DateTime signedDate = evidence.SignedAt.Date;

            // A multi-room quotation is not signed until MRQ_03 to MRQ_14 have run (refused before anything about the agreement changes).
            var target = await GetAgreementByIdAsync(agreementId) ?? throw new InvalidOperationException("Agreement record not found.");
            await _quotations.EnsureMultiRoomBookableAsync(target.QuotationId);

            // 1. Same state as a portal upload until the booking exists
            await _db.SetAgreementStatusDbAsync(agreementId, "SignedUploaded", signedDate);

            // 2. Evidence row; the certificate page in the signed PDF is the primary evidence, so this never blocks signing
            try
            {
                if (!await _db.InsertAgreementESignatureDbAsync(evidence))
                    _logger.LogWarning("WN_AgreementESignatures is missing (run Database/Agreements/WN_AgreementESignatures.txt); e-signature of agreement {AgreementId} is recorded only in its signed PDF.", agreementId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not record the e-signature evidence of agreement {AgreementId}.", agreementId);
            }

            // 3. Quotation activity (like AgreementSent / AgreementEmailFailed)
            var agreement = await GetAgreementByIdAsync(agreementId)
                            ?? throw new InvalidOperationException("Agreement record not found.");
            int quotationVersion = 0;
            try
            {
                var q = await _quotations.GetQuotationByIdAsync(agreement.QuotationId);
                quotationVersion = q?.Version ?? 0;
                await _db.AddQuotationActivityAsync(agreement.QuotationId, quotationVersion, "AgreementESigned",
                    $"Lease Agreement #{agreementId} signed electronically by {evidence.SignerName} ({evidence.SignerEmail}) on {evidence.SignedAt:dd MMM yyyy HH:mm} PKT from {evidence.IpAddress ?? "unknown IP"}.", userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not log the AgreementESigned activity of agreement {AgreementId}.", agreementId);
            }

            // 4. Create the booking like admin "mark signed" (serialised per quotation and idempotent)
            try
            {
                var signed = await MarkAgreementSignedAsync(agreementId, userId, "Signed electronically", signedDate);
                return new ESignAgreementResult { AgreementId = agreementId, Completed = signed.BookingId is > 0, BookingId = signed.BookingId, Status = signed.Status };
            }
            catch (ProviderSignatureRequiredException)
            {
                // The customer has signed; the booking is created as soon as the sales executive signs for WorkNest (SignForProviderAsync).
                try
                {
                    await _db.SetAgreementStatusDbAsync(agreementId, "SignedUploaded", signedDate);
                    await _db.AddQuotationActivityAsync(agreement.QuotationId, quotationVersion, "AgreementWaitingProviderSignature",
                        $"Lease Agreement #{agreementId} was signed electronically by the customer. The booking is created when WorkNest signs it (Agreement Details > Sign for WorkNest).", userId);
                }
                catch (Exception logEx)
                {
                    _logger.LogWarning(logEx, "Could not record that e-signed agreement {AgreementId} waits for the WorkNest signature.", agreementId);
                }
                return new ESignAgreementResult { AgreementId = agreementId, Completed = false, Status = "SignedUploaded" };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "E-signed agreement {AgreementId}: the booking was not created; left for staff to confirm.", agreementId);

                var after = await GetAgreementByIdAsync(agreementId);
                if (after?.BookingId is > 0) // converted after all (failure after the booking was created)
                    return new ESignAgreementResult { AgreementId = agreementId, Completed = true, BookingId = after.BookingId, Status = after.Status };

                // MarkAgreementSigned may have set the agreement to Signed before the conversion failed: put it back
                // (no-op once a booking exists) so it shows as "Signed copy received — verify" for staff.
                try
                {
                    await _db.SetAgreementStatusDbAsync(agreementId, "SignedUploaded", signedDate);
                    await _db.AddQuotationActivityAsync(agreement.QuotationId, quotationVersion, "AgreementESignPending",
                        $"Lease Agreement #{agreementId} was signed electronically but the booking could not be created automatically: {ClientError.Message(ex)} Confirm it with \"Mark signed\".", userId);
                }
                catch (Exception logEx)
                {
                    _logger.LogWarning(logEx, "Could not flag e-signed agreement {AgreementId} for staff.", agreementId);
                }
                return new ESignAgreementResult { AgreementId = agreementId, Completed = false, Status = "SignedUploaded" };
            }
        }

        // ---------------- WorkNest (provider) signature, AGR_02 ----------------

        /// <summary>The sender of an agreement (WN_Agreements.CreatedById) and their name; (null, null) when none is recorded.</summary>
        private async Task<(int? Id, string? Name)> AgreementSenderAsync(int agreementId)
        {
            var row = await _db.GetAgreementByIdDbAsync(agreementId);
            int? id = row != null && row.TryGetValue("CreatedById", out var c) && c is not null && c is not DBNull && Convert.ToInt32(c) > 0 ? Convert.ToInt32(c) : null;
            return (id, id is { } uid ? await UserNameAsync(uid) : null);
        }

        private async Task<string?> UserNameAsync(int userId)
        {
            try
            {
                var u = await _db.GetUserByIdAsync(userId);
                return u == null ? null : GetString(u, "Name") ?? GetString(u, "UserName") ?? GetString(u, "Email");
            }
            catch (Exception) { return null; }
        }

        /// <summary>Throws <see cref="ProviderSignatureRequiredException"/> when AGR_02 is set up and WorkNest has not signed yet.</summary>
        private async Task EnsureProviderSignedAsync(int agreementId)
        {
            var (installed, row) = await _db.GetAgreementProviderSignatureDbAsync(agreementId);
            if (!installed || row != null) return;
            var (_, sender) = await AgreementSenderAsync(agreementId);
            throw new ProviderSignatureRequiredException(
                $"WorkNest has not signed this agreement yet. {(string.IsNullOrWhiteSpace(sender) ? "The sales executive who sent it" : sender)} must sign it for WorkNest " +
                "(Agreement Details > Sign for WorkNest) before the booking is created.");
        }

        public async Task<ProviderSignatureDto> GetProviderSignatureAsync(int agreementId, int? actorId)
        {
            if (await _db.GetAgreementByIdDbAsync(agreementId) == null)
                throw new KeyNotFoundException($"Agreement #{agreementId} not found.");
            var (installed, row) = await _db.GetAgreementProviderSignatureDbAsync(agreementId);
            var (senderId, senderName) = await AgreementSenderAsync(agreementId);
            var dto = new ProviderSignatureDto { AgreementId = agreementId, Required = installed, SentByName = senderName };
            if (!installed) return dto;
            if (row != null)
            {
                dto.Signed = true;
                dto.SignerName = GetString(row, "SignerName");
                var at = GetDateTime(row, "SignedAt");
                dto.SignedAt = at == default ? null : at;
                dto.SignatureImage = row.TryGetValue("SignatureImage", out var img) && img is byte[] bytes && bytes.Length > 0
                    ? "data:image/png;base64," + Convert.ToBase64String(bytes) : null;
            }
            else
            {
                // The sales executive who sent it; when no sender is recorded (agreements sent before the sender was saved), any staff member.
                dto.CanSign = senderId == null || (actorId is { } a && a == senderId);
            }
            return dto;
        }

        public async Task<ProviderSignatureDto> SignForProviderAsync(int agreementId, int? actorId, byte[] signaturePng, string? ipAddress)
        {
            var before = await GetProviderSignatureAsync(agreementId, actorId);
            if (!before.Required)
                throw new InvalidOperationException("WorkNest signing is not set up on this server yet (database script AGR_02).");
            if (before.Signed)
                throw new ProviderAlreadySignedException($"This agreement was already signed for WorkNest by {before.SignerName ?? "a staff member"}.");
            if (!before.CanSign)
                throw new UnauthorizedAccessException($"Only {before.SentByName ?? "the sales executive who sent this agreement"}, who sent this agreement, can sign it for WorkNest.");

            DateTime now = _clock.Now;
            string? name = actorId is { } uid ? await UserNameAsync(uid) : null;
            if (!await _db.InsertAgreementProviderSignatureDbAsync(agreementId, actorId, name, now, ipAddress, signaturePng))
                throw new ProviderAlreadySignedException("This agreement was already signed for WorkNest.");

            var agreement = await GetAgreementByIdAsync(agreementId)
                            ?? throw new InvalidOperationException("Agreement record not found.");
            try
            {
                var q = await _quotations.GetQuotationByIdAsync(agreement.QuotationId);
                await _db.AddQuotationActivityAsync(agreement.QuotationId, q?.Version ?? 0, "AgreementProviderSigned",
                    $"Lease Agreement #{agreementId} signed for WorkNest by {name ?? "a staff member"} on {now:dd MMM yyyy HH:mm} PKT.", actorId);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not log the WorkNest signature of agreement {AgreementId}.", agreementId); }

            var result = await GetProviderSignatureAsync(agreementId, actorId);

            // The customer already e-signed: create the booking now (an uploaded scan still waits for staff to verify it with "Mark signed").
            if (agreement.BookingId is null && string.Equals(agreement.Status, "SignedUploaded", StringComparison.OrdinalIgnoreCase))
            {
                var es = await _db.GetAgreementESignatureDbAsync(agreementId);
                if (es != null)
                {
                    try
                    {
                        var esAt = GetDateTime(es, "SignedAt");
                        var signed = await MarkAgreementSignedAsync(agreementId, actorId, "Signed electronically", esAt == default ? _clock.Today : esAt.Date);
                        result.BookingCreated = signed.BookingId is > 0;
                        result.BookingId = signed.BookingId;
                        result.AgreementStatus = signed.Status;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Agreement {AgreementId} signed for WorkNest, but the booking could not be created.", agreementId);
                        result.Note = $"Signed for WorkNest, but the booking could not be created automatically: {ClientError.Message(ex)} Confirm it with \"Mark signed\".";
                    }
                }
            }
            result.AgreementStatus ??= agreement.Status;
            return result;
        }

        /// <summary>Staff: the latest e-signature of an agreement (null when it was not e-signed).</summary>
        public async Task<AgreementESignatureDto?> GetAgreementESignatureAsync(int agreementId)
        {
            var r = await _db.GetAgreementESignatureDbAsync(agreementId);
            if (r == null) return null;
            return new AgreementESignatureDto
            {
                AgreementId = GetInt(r, "AgreementId"),
                SignerName = GetString(r, "SignerName"),
                SignerEmail = GetString(r, "SignerEmail"),
                SignedAt = GetDateTime(r, "SignedAt"),
                IpAddress = GetString(r, "IpAddress"),
                UserAgent = GetString(r, "UserAgent"),
                DocumentSha256 = GetString(r, "DocumentSha256")?.Trim(),
                SignatureImage = r.TryGetValue("SignatureImage", out var img) && img is byte[] bytes && bytes.Length > 0
                    ? "data:image/png;base64," + Convert.ToBase64String(bytes)
                    : null
            };
        }

        public async Task<bool> DeleteAgreementAsync(int agreementId)
        {
            var agreement = await GetAgreementByIdAsync(agreementId);
            if (agreement == null) return false;

            return await _db.DeleteAgreementDbAsync(agreementId);
        }

        /// <summary>Voids the agreement's signed copy: the slot is emptied; the file stays on disk and in the history, marked voided.</summary>
        public async Task<bool> DeleteSignedPdfAsync(int agreementId, int? actorId, string? reason)
        {
            var agreement = await GetAgreementByIdAsync(agreementId);
            if (agreement == null) return false;

            if (!await _db.RemoveAgreementSignedCopyDbAsync(agreementId, actorId, reason))
                await _db.ClearAgreementSignedPdfDbAsync(agreementId);
            return true;
        }
    }
}
