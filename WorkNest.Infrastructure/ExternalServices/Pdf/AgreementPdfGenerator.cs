using System;
using System.Collections.Generic;
using System.IO;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using WorkNest.Application.DTOs.Agreement;

namespace WorkNest.Infrastructure.ExternalServices.Pdf
{
    public static class AgreementPdfGenerator
    {
        static AgreementPdfGenerator()
        {
            QuestPDF.Settings.License = LicenseType.Community;
        }

        private static string GetLogoFilePath()
        {
            var searchPaths = new List<string>
            {
                @"F:\WorkNest_FE\public\images\Logo_black.png",
                @"F:\WN_APIs\WorkNest.API\wwwroot\images\Logo_black.png",
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot", "images", "Logo_black.png"),
                Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "images", "Logo_black.png"),
                @"F:\WorkNest_FE\public\images\Logo.png",
                @"F:\WorkNest_FE\src\assets\Logo.png",
                @"F:\WorkNest_FE\public\logo.png",
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "Logo.png"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "images", "Logo.png")
            };

            foreach (var path in searchPaths)
            {
                if (File.Exists(path)) return path;
            }

            return string.Empty;
        }

        public static string SanitizeCustomerName(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName)) return "The Customer";
            var tokens = rawName.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (tokens.Count >= 2)
            {
                if (string.Equals(tokens[tokens.Count - 1], tokens[tokens.Count - 2], StringComparison.OrdinalIgnoreCase))
                {
                    tokens.RemoveAt(tokens.Count - 1);
                }
            }
            return string.Join(" ", tokens);
        }

        /// <summary>One row of Schedule A: up to two label / value pairs side by side.</summary>
        public sealed record ScheduleRow(string Label1, string Value1, string Label2 = "", string Value2 = "", bool Highlight1 = false, bool Highlight2 = false);

        public const string SecurityDepositLabel = "Security Deposit (Refundable)";

        /// <summary>
        /// The Schedule A deposit value, e.g. "PKR 126,000 (2 months)" (months left out when 0 / unknown); null when there
        /// is no deposit, so the agreement has no deposit row at all (Security Deposit (Months) = 0).
        /// </summary>
        public static string? SecurityDepositText(decimal amount, int months)
        {
            if (amount <= 0m) return null;
            string text = $"PKR {amount:N0}";
            return months > 0 ? $"{text} ({months} month{(months == 1 ? "" : "s")})" : text;
        }

        /// <summary>
        /// The starred line under Schedule A explaining the recurring fee: support service charges of seats x per-seat rate
        /// are part of it and Sales Tax applies to them; the Recurring Fee Amount (or, with a rent schedule table, the Rent
        /// Schedule) value is starred. Null when no seats are known (e.g. a meeting room).
        /// </summary>
        public static string? SupportChargeNote(SendAgreementRequest req)
        {
            if (req.SupportSeats <= 0 || req.PerSeatSupportRate <= 0m) return null;
            decimal amount = req.SupportSeats * req.PerSeatSupportRate;
            string seats = req.SupportSeats == 1 ? "1 seat" : $"{req.SupportSeats} seats";
            return $"* The recurring fee amount includes support service charges of PKR {amount:N0} ({seats} x PKR {req.PerSeatSupportRate:N0}), and Sales Tax shall be applied on this amount.";
        }

        public const string PremisesNote = "Monthly rent before tax. Month-by-month amounts, yearly increases and any offer: see Annexure C \u2013 Rent Schedule.";

        /// <summary>Rows of the page-1 schedule of premises: each room, the discount (when any), then the total.</summary>
        public static IReadOnlyList<string[]> PremisesRows(WorkNest.Application.Helpers.AgreementPremises p)
        {
            var rows = p.Rooms.Select(r => new[] { r.Name, r.Seats.ToString(), $"PKR {r.MonthlyRent:N0}" }).ToList();
            if (p.Discount > 0m) rows.Add(new[] { p.DiscountLabel, "", $"- PKR {p.Discount:N0}" });
            rows.Add(new[] { "Total monthly rent", p.Seats.ToString(), $"PKR {p.Total:N0}" });
            return rows;
        }

        /// <summary>Schedule A (key commercial and occupancy terms) as printed on page 1.</summary>
        public static IReadOnlyList<ScheduleRow> BuildScheduleRows(SendAgreementRequest req, int securityDepositMonths = 0)
        {
            string startDateStr = req.ContractStartDate.HasValue ? req.ContractStartDate.Value.ToString("dd MMMM yyyy") : WorkNest.Application.Services.BusinessClock.Default.Now.ToString("dd MMMM yyyy");
            string endDateStr = req.ContractEndDate.HasValue ? req.ContractEndDate.Value.ToString("dd MMMM yyyy") : WorkNest.Application.Services.BusinessClock.Default.Now.AddYears(1).ToString("dd MMMM yyyy");
            string billingPeriodStr = !string.IsNullOrWhiteSpace(req.BillingFrequency) ? req.BillingFrequency : "Monthly";

            var rows = new List<ScheduleRow>
            {
                new("Customer Entity Type", req.EntityType, "Agreement Status", "Standard Issued"),
                new("Commencement Date", startDateStr, "Expiration Date", endDateStr, Highlight1: true),
                req.Schedule is { Rows.Count: > 0 } sched
                    ? new("Rent Schedule", $"Month-by-month, {sched.Rows.Count} month(s): see Annexure C – Rent Schedule{(SupportChargeNote(req) is null ? "" : " *")}", "Billing Frequency", billingPeriodStr, Highlight1: true)
                    : new("Recurring Fee Amount", SupportChargeNote(req) is null ? $"PKR {req.FeeAmount:N0}" : $"PKR {req.FeeAmount:N0} *", "Billing Frequency", billingPeriodStr, Highlight1: true)
            };
            string? deposit = SecurityDepositText(req.SecurityDeposit, securityDepositMonths);
            if (deposit != null) rows.Add(new(SecurityDepositLabel, deposit));
            if (!string.IsNullOrWhiteSpace(req.OfferNote)) rows.Add(new("Offer", req.OfferNote!));
            rows.Add(new("Designated Operating Hours", OperatingHoursText(req.OperatingHours), "Contact Number", req.PhoneNumber ?? "-"));
            return rows;
        }

        private static string OperatingHoursText(string? operatingHours)
        {
            string rawOp = (operatingHours ?? "").Trim();
            string opHoursStr;
            if (rawOp == "1" || rawOp.Equals("24-by-7", StringComparison.OrdinalIgnoreCase) || rawOp.Equals("24/7", StringComparison.OrdinalIgnoreCase) || rawOp.StartsWith("24/7", StringComparison.OrdinalIgnoreCase) || rawOp.StartsWith("24-by-7", StringComparison.OrdinalIgnoreCase))
            {
                opHoursStr = "24/7";
            }
            else if (rawOp == "2" || rawOp.IndexOf("Morning", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                opHoursStr = "morning 6am to 6pm";
            }
            else if (rawOp == "3" || rawOp.IndexOf("Evening", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                opHoursStr = "evening 6pm to 6am";
            }
            else if (rawOp == "4" || rawOp.IndexOf("Shift", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                opHoursStr = "Shift Access";
            }
            else if (!string.IsNullOrWhiteSpace(rawOp))
            {
                opHoursStr = rawOp;
            }
            else
            {
                opHoursStr = "24/7";
            }
            return opHoursStr;
        }

        /// <summary>
        /// Generates Page 1 (Dynamic Terms, Customer/Entity Details, Financial Schedule, Signatures)
        /// using QuestPDF Span-based composition. <paramref name="securityDepositMonths"/> (0 = not shown) only labels the
        /// deposit; a 0 deposit leaves the deposit row out.
        /// </summary>
        public static byte[] Generate(SendAgreementRequest req, string quotationNumber, int securityDepositMonths = 0)
        {
            string logoPath = GetLogoFilePath();

            string agreementDateStr = WorkNest.Application.Services.BusinessClock.Default.Now.ToString("dd MMMM yyyy");
            var scheduleRows = BuildScheduleRows(req, securityDepositMonths);

            int refundDays = req.RefundDays > 0 ? req.RefundDays : 30;

            string customerDisplayName = SanitizeCustomerName(req.FullName);
            string idOrRegNumber = !string.IsNullOrWhiteSpace(req.Cnic) ? req.Cnic : (!string.IsNullOrWhiteSpace(req.SecpRegistrationNo) ? req.SecpRegistrationNo : (!string.IsNullOrWhiteSpace(req.Ntn) ? req.Ntn : "N/A"));
            string address = !string.IsNullOrWhiteSpace(req.Address) ? req.Address : "Islamabad, Pakistan";
            string companyName = !string.IsNullOrWhiteSpace(req.CompanyName) ? req.CompanyName : customerDisplayName;

            string vendorLegalName = !string.IsNullOrWhiteSpace(req.VendorLegalName) ? req.VendorLegalName : "WorkNest (Pvt) Ltd";
            string vendorAddress = !string.IsNullOrWhiteSpace(req.VendorAddress) ? req.VendorAddress : "3rd Floor EOBI Building-II, I-8 Markaz, Islamabad";
            string vendorPhone = !string.IsNullOrWhiteSpace(req.VendorPhone) ? req.VendorPhone : "+92 328 0256000 / +92 320 1809696";
            string vendorNtn = !string.IsNullOrWhiteSpace(req.VendorNtn) ? req.VendorNtn : "7492018-3";
            string centerName = !string.IsNullOrWhiteSpace(req.CenterName) ? req.CenterName : "WorkNest";

            var doc = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(32);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9).FontFamily("Arial").FontColor("#1e293b").LineHeight(1.3f));

                    // Header
                    page.Header().Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().AlignMiddle().Column(c =>
                            {
                                if (!string.IsNullOrWhiteSpace(logoPath))
                                {
                                    c.Item().Row(r =>
                                    {
                                        r.AutoItem().Height(35).Image(logoPath).FitHeight();
                                        r.AutoItem().AlignMiddle().PaddingLeft(2).Text("orkNest").FontSize(22).Bold().FontColor("#0f172a");
                                    });
                                }
                                else
                                {
                                    c.Item().Text(centerName).FontSize(18).Bold().FontColor("#0f172a");
                                }
                            });

                            row.ConstantItem(280).Column(c =>
                            {
                                c.Item().AlignRight().Text(vendorLegalName).Bold().FontSize(9).FontColor("#0f172a");
                                if (!string.IsNullOrWhiteSpace(vendorAddress))
                                {
                                    c.Item().AlignRight().Text(vendorAddress).FontSize(8).FontColor("#475569");
                                }
                                if (!string.IsNullOrWhiteSpace(vendorPhone))
                                {
                                    c.Item().AlignRight().Text($"Phone: {vendorPhone}").FontSize(8).FontColor("#475569");
                                }
                                if (!string.IsNullOrWhiteSpace(vendorNtn))
                                {
                                    c.Item().AlignRight().Text($"NTN: {vendorNtn}").FontSize(8).FontColor("#475569");
                                }
                            });
                        });

                        col.Item().PaddingTop(6).PaddingBottom(10).LineHorizontal(1.5f).LineColor("#0f172a");
                    });

                    // Content: Dynamic Schedule & Preamble
                    page.Content().Column(col =>
                    {
                        col.Spacing(10);

                        // Document Title & Ref
                        col.Item().Row(r =>
                        {
                            r.RelativeItem().Column(c =>
                            {
                                c.Item().Text("AGREEMENT FOR COWORKING SPACE ").Bold().FontSize(13).FontColor("#0f172a");
                                c.Item().Text($"Ref / Quotation: {quotationNumber}").FontSize(8.5f).FontColor("#64748b");
                            });
                            r.ConstantItem(150).AlignRight().Column(c =>
                            {
                                c.Item().Text($"Execution Date: {agreementDateStr}").Bold().FontSize(8.5f).FontColor("#0f172a");
                            });
                        });

                        // Preamble using Span-based composition
                        col.Item().Background("#f8fafc").Border(1).BorderColor("#e2e8f0").Padding(10).Column(pc =>
                        {
                            pc.Spacing(6);
                            pc.Item().Text(text =>
                            {
                                text.Span("This Coworking Space Use Agreement (the ").FontColor("#334155");
                                text.Span("\"Agreement\"").Bold().FontColor("#0f172a");
                                text.Span(") is entered into on ");
                                text.Span($"{agreementDateStr}").Bold().FontColor("#0284c7");
                                text.Span(", by and between:");
                            });

                            pc.Item().Table(table =>
                            {
                                table.ColumnsDefinition(cols =>
                                {
                                    cols.RelativeColumn();
                                    cols.RelativeColumn();
                                });

                                table.Cell().Background("#f1f5f9").Border(0.5f).BorderColor("#cbd5e1").Padding(5)
                                    .Text("Provider").Bold().FontSize(8.5f).FontColor("#0f172a");

                                table.Cell().Background("#f1f5f9").Border(0.5f).BorderColor("#cbd5e1").Padding(5)
                                    .Text("Customer").Bold().FontSize(8.5f).FontColor("#0f172a");

                                table.Cell().Background("#ffffff").Border(0.5f).BorderColor("#cbd5e1").Padding(6).Text(text =>
                                {
                                    text.Span(vendorLegalName).Bold().FontColor("#0f172a");
                                    text.Span($", having its principal place of business at {vendorAddress} (hereinafter referred to as the ");
                                    text.Span("\"Provider\"").Bold().FontColor("#0f172a");
                                    text.Span(").");
                                });

                                table.Cell().Background("#ffffff").Border(0.5f).BorderColor("#cbd5e1").Padding(6).Text(text =>
                                {
                                    if (string.Equals(req.EntityType, "Company", StringComparison.OrdinalIgnoreCase))
                                    {
                                        text.Span($"{companyName}").Bold().FontColor("#0284c7");
                                        text.Span(" (Registration/CNIC: ");
                                        text.Span($"{idOrRegNumber}").Bold().FontColor("#0f172a");
                                        if (!string.IsNullOrWhiteSpace(req.Ntn))
                                        {
                                            text.Span($", NTN: {req.Ntn}").Bold().FontColor("#0f172a");
                                        }
                                        text.Span($"), located at ");
                                        text.Span($"{address}").Bold().FontColor("#0f172a");
                                        text.Span(" (hereinafter referred to as the ");
                                        text.Span("\"Customer\"").Bold().FontColor("#0f172a");
                                        text.Span(").");
                                    }
                                    else
                                    {
                                        text.Span($"{customerDisplayName}").Bold().FontColor("#0284c7");
                                        text.Span(" (CNIC: ");
                                        text.Span($"{idOrRegNumber}").Bold().FontColor("#0f172a");
                                        if (!string.IsNullOrWhiteSpace(req.Ntn))
                                        {
                                            text.Span($", NTN: {req.Ntn}").Bold().FontColor("#0f172a");
                                        }
                                        text.Span($"), residing at ");
                                        text.Span($"{address}").Bold().FontColor("#0f172a");
                                        text.Span(" (hereinafter referred to as the ");
                                        text.Span("\"Customer\"").Bold().FontColor("#0f172a");
                                        text.Span(").");
                                    }
                                });
                            });
                        });

                        // Dynamic Schedule Table
                        col.Item().Text("KEY COMMERCIAL & OCCUPANCY TERMS (SCHEDULE A)").Bold().FontSize(9.5f).FontColor("#0f172a");

                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(cols =>
                            {
                                cols.RelativeColumn(3);
                                cols.RelativeColumn(4);
                                cols.RelativeColumn(3);
                                cols.RelativeColumn(4);
                            });

                            void AddRow(string label1, string val1, string label2 = "", string val2 = "", bool highlight1 = false, bool highlight2 = false)
                            {
                                table.Cell().Background("#f1f5f9").Padding(5).Text(label1).Bold().FontSize(8.5f).FontColor("#475569");
                                var cell1 = table.Cell().Padding(5);
                                if (highlight1) cell1.Text(val1).Bold().FontSize(8.5f).FontColor("#0284c7");
                                else cell1.Text(val1).FontSize(8.5f).FontColor("#0f172a");

                                table.Cell().Background(string.IsNullOrWhiteSpace(label2) ? "#ffffff" : "#f1f5f9").Padding(5).Text(label2).Bold().FontSize(8.5f).FontColor("#475569");
                                var cell2 = table.Cell().Padding(5);
                                if (highlight2) cell2.Text(val2).Bold().FontSize(8.5f).FontColor("#d97706");
                                else cell2.Text(val2).FontSize(8.5f).FontColor("#0f172a");
                            }

                            // No deposit row when there is no deposit (BuildScheduleRows leaves it out).
                            foreach (var row in scheduleRows)
                                AddRow(row.Label1, row.Value1, row.Label2, row.Value2, row.Highlight1, row.Highlight2);
                        });

                        // "* The recurring fee amount includes support service charges ..." under the table
                        if (SupportChargeNote(req) is { } supportNote)
                            col.Item().Text(supportNote).Italic().FontSize(8f).FontColor("#334155");

                        // Multi-room agreements: the schedule of premises (rooms, seats, monthly rent, discount, total)
                        if (req.Premises is { } premises)
                        {
                            col.Item().Text("SCHEDULE OF PREMISES").Bold().FontSize(9.5f).FontColor("#0f172a");
                            var premRows = PremisesRows(premises);
                            col.Item().Table(table =>
                            {
                                table.ColumnsDefinition(cols =>
                                {
                                    cols.RelativeColumn(6);
                                    cols.RelativeColumn(2);
                                    cols.RelativeColumn(4);
                                });
                                foreach (var h in new[] { "Room", "Seats", "Monthly rent" })
                                    table.Cell().Background("#f1f5f9").Padding(5).Text(h).Bold().FontSize(8.5f).FontColor("#475569");
                                for (int i = 0; i < premRows.Count; i++)
                                {
                                    bool total = i == premRows.Count - 1;
                                    foreach (var c in premRows[i])
                                    {
                                        var t = table.Cell().Padding(5).Text(c).FontSize(8.5f).FontColor("#0f172a");
                                        if (total) t.Bold();
                                    }
                                }
                            });
                            col.Item().Text(PremisesNote).Italic().FontSize(8f).FontColor("#334155");
                        }

                        // Core Acknowledgement Note
                        col.Item().Background("#eff6ff").Border(1).BorderColor("#bfdbfe").Padding(8).Column(ac =>
                        {
                            ac.Item().Text("OPERATIONAL AND STATUTORY COMPLIANCE ACKNOWLEDGEMENT").Bold().FontSize(8.5f).FontColor("#1e40af");
                            ac.Item().Text("By signing below, the Customer expressly agrees to all general terms, house rules, AML/KYC policies, and statutory compliance clauses set forth in the attached Standard Terms & Conditions (Pages 2+) which form an integral and legally binding part of this Agreement.").FontSize(8f).FontColor("#1e3a8a");
                        });

                        // Signatures Block on Page 1 (the only signature places in the agreement; the terms pages have none).
                        // Kept whole: when a long schedule of premises pushes it past the page, both boxes move to the next page together.
                        col.Item().PaddingTop(6).ShowEntire().Table(table =>
                        {
                            table.ColumnsDefinition(columns =>
                            {
                                columns.RelativeColumn();
                                columns.ConstantColumn(16);
                                columns.RelativeColumn();
                            });

                            table.Cell().Column(1).Row(1).Border(1).BorderColor("#0f172a").Padding(8).Column(sc =>
                            {
                                sc.Item().Text($"FOR {vendorLegalName.ToUpperInvariant()} (PROVIDER)").Bold().FontSize(8.5f).FontColor("#0f172a");
                                if (req.ProviderSignatureImage is { Length: > 0 } providerSig)
                                {
                                    // Signed for WorkNest in the CMS (AGR_02) by the sales executive who sent the agreement
                                    sc.Item().PaddingTop(18).Text($"Authorized Signatory: {req.ProviderSignerName ?? "-"}").FontSize(8f);
                                    sc.Item().PaddingTop(5).Row(r =>
                                    {
                                        r.AutoItem().AlignBottom().Text("Signature: ").FontSize(8f);
                                        r.RelativeItem().Height(34).AlignLeft().AlignMiddle().Image(providerSig).FitArea();
                                    });
                                    string pOn = (req.ProviderSignedAt ?? WorkNest.Application.Services.BusinessClock.Default.Now).ToString("dd MMMM yyyy");
                                    sc.Item().PaddingTop(5).Text($"Date: {pOn}").FontSize(8f);
                                    if (req.ProviderSignedAt is { } pAt)
                                        sc.Item().PaddingTop(2).Text($"Signed electronically on {pAt:dd MMM yyyy, h:mm tt} (PKT)").Italic().FontSize(7f).FontColor("#475569");
                                }
                                else
                                {
                                    sc.Item().PaddingTop(18).Text("Authorized Signatory: ____________________________").FontSize(8f);
                                    sc.Item().PaddingTop(5).Text("Signature: _____________________________________").FontSize(8f);
                                    sc.Item().PaddingTop(5).Text($"Date: {agreementDateStr}").FontSize(8f);
                                }
                            });

                            table.Cell().Column(2).Row(1);

                            table.Cell().Column(3).Row(1).Border(1).BorderColor("#0f172a").Padding(8).Column(sc =>
                            {
                                sc.Item().Text($"FOR CUSTOMER ({req.EntityType.ToUpperInvariant()})").Bold().FontSize(8.5f).FontColor("#0f172a");
                                string namePlaceholder = !string.IsNullOrWhiteSpace(req.CompanyName) ? req.CompanyName : customerDisplayName;
                                sc.Item().PaddingTop(18).Text($"Name / Representative: {namePlaceholder}").FontSize(8f);
                                if (req.CustomerSignatureImage is { Length: > 0 } customerSig)
                                {
                                    // E-signed in the customer portal: the drawn signature and the signing date
                                    sc.Item().PaddingTop(5).Row(r =>
                                    {
                                        r.AutoItem().AlignBottom().Text("Signature: ").FontSize(8f);
                                        r.RelativeItem().Height(34).AlignLeft().AlignMiddle().Image(customerSig).FitArea();
                                    });
                                    string signedOn = (req.CustomerSignedAt ?? WorkNest.Application.Services.BusinessClock.Default.Now).ToString("dd MMMM yyyy");
                                    sc.Item().PaddingTop(5).Text($"Date: {signedOn}").FontSize(8f);
                                    if (req.CustomerSignedAt is { } at)
                                        sc.Item().PaddingTop(2).Text($"Signed electronically on {at:dd MMM yyyy, h:mm tt} (PKT)").Italic().FontSize(7f).FontColor("#475569");
                                }
                                else
                                {
                                    sc.Item().PaddingTop(5).Text("Signature: _____________________________________").FontSize(8f);
                                    sc.Item().PaddingTop(5).Text($"Date: {agreementDateStr}").FontSize(8f);
                                }
                            });
                        });

                    });

                    // Footer for Page 1
                    page.Footer().Column(fc =>
                    {
                        fc.Item().LineHorizontal(0.5f).LineColor("#cbd5e1");
                        fc.Item().PaddingTop(4).Row(r =>
                        {
                            r.RelativeItem().Text($"WorkNest Coworking Agreement • Ref #{quotationNumber}").FontSize(7.5f).FontColor("#94a3b8");
                            // Page 1 can run onto a second page (many rooms): that page says it continues page 1.
                            r.RelativeItem().AlignRight().Column(pc =>
                            {
                                pc.Item().ShowOnce().Text("Page 1 of Agreement").FontSize(7.5f).FontColor("#94a3b8");
                                pc.Item().SkipOnce().Text("Page 1 of Agreement (continued)").FontSize(7.5f).FontColor("#94a3b8");
                            });
                        });
                    });
                });
            });

            return doc.GeneratePdf();
        }
    }
}
