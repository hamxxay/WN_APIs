using System;
using System.Collections.Generic;
using System.Linq;
using WorkNest.Application.DTOs.Booking;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Services
{
        public class BookingFinancialSnapshot
    {
        public string BookingGuid { get; set; } = string.Empty;
        public string ChallanNumber { get; set; } = string.Empty;
        public DateTime StartDateTime { get; set; }
        public DateTime EndDateTime { get; set; }
        public string CalculatedDuration { get; set; } = string.Empty;
        public decimal Quantity { get; set; }
        public decimal UnitPrice { get; set; }
        public decimal BaseAmount { get; set; }
        public decimal SupportServiceAmount { get; set; }
        public decimal TaxableAmount { get; set; }
        public decimal PstRate { get; set; } = 16.00m;
        public decimal PstAmount { get; set; }
        public decimal SecurityDeposit { get; set; }
        public decimal DiscountAmount { get; set; }
        public decimal TotalAmount { get; set; }
        public string BillingUnit { get; set; } = "Per Day";
        public string SpaceType { get; set; } = "MeetingRoom";
    }

    public class ChallanCalculationInput
    {
        public int SpaceTypeId { get; set; }
        public int Capacity { get; set; } = 1;
        public decimal Price { get; set; } = 0m;
        public string? CategoryCode { get; set; }
        public string? SpaceTypeName { get; set; }
        public string? SpaceCode { get; set; }
        public string? SpaceName { get; set; }
        public DateTime? StartOn { get; set; }
        public DateTime? EndOn { get; set; }
        public decimal SubtotalAmount { get; set; }
        public decimal TotalContractAmount { get; set; }
        public decimal MonthlyRent { get; set; }
        public decimal CurrentCycleAmount { get; set; }
        public int ContractPeriodMonths { get; set; } = 12;
        public int BillingPeriodMonths { get; set; } = 3;
        /// <summary>The stored deposit amount (see SecurityDepositRules).</summary>
        public decimal SecurityDeposit { get; set; }
        /// <summary>The stored Security Deposit (Months); only used when SecurityDeposit is 0 (older rows). 0 = none.</summary>
        public int SecurityDepositMonths { get; set; }
        public decimal PerSeatSupportRate { get; set; } = 2000.00m;
        public decimal AppliedChargePercentage { get; set; } = 10.00m;
        public decimal AppliedTaxPercentage { get; set; } = 16.00m;
        public string DiscountType { get; set; } = "Percentage";
        public decimal DiscountPercentage { get; set; } = 0m;
        public decimal DiscountValue { get; set; } = 0m;
        public decimal DiscountAmount { get; set; } = 0m;
        public decimal HourlyRate { get; set; } = 0m;
        public decimal DailyRate { get; set; } = 0m;
        public decimal SeatPrice { get; set; } = 0m;
        public decimal RoomPrice { get; set; } = 0m;
        public string? ExplicitBillingType { get; set; }
        public List<ChallanLineDto>? Details { get; set; }
        public List<QuotationDetailDto>? QuotationDetails { get; set; }
        public bool IsQuotation { get; set; } = false;
        public bool DisableProration { get; set; } = false;
        public bool SendWhtInvoice { get; set; } = false;
        public decimal WhtRatePercent { get; set; } = 0m;
        /// <summary>Offer snapshot (WN_Offers) of the quotation / booking; see <see cref="InvoiceCalculationRequest.OfferDiscountType"/>.</summary>
        public string? OfferName { get; set; }
        public string? OfferDiscountType { get; set; }
        public decimal OfferDiscountValue { get; set; }
        public bool SecurityDepositIsFinal { get; set; }
    }

    public class ChallanCalculationResult
    {
        public string SpaceType { get; set; } = "MeetingRoom";
        public string BillingType { get; set; } = "Hourly";
        public string BillingBasis { get; set; } = "Per Hour";
        public decimal BaseRent { get; set; }
        public decimal TotalContractRent { get; set; }
        public decimal MonthlyRent { get; set; }
        public decimal FirstCycleRent { get; set; }
        public int ContractPeriodMonths { get; set; }
        public int BillingPeriodMonths { get; set; }
        public decimal SecurityDeposit { get; set; }
        public decimal PerSeatSupportRate { get; set; } = 2000.00m;
        public decimal AppliedChargePercentage { get; set; } = 10.00m;
        public decimal SupportChargeAmount { get; set; }
        public decimal AppliedTaxPercentage { get; set; } = 16.00m;
        public decimal TaxAmount { get; set; }
        public decimal TaxAmountOnAdvanceRent { get; set; }
        public decimal TaxAmountOnContract { get; set; }
        /// <summary>Total discount on the first cycle (manual + offer).</summary>
        public decimal DiscountAmount { get; set; }
        /// <summary>The offer's part of <see cref="DiscountAmount"/> (0 without an offer) and the manual part.</summary>
        public decimal OfferDiscountAmount { get; set; }
        public decimal ManualDiscountAmount { get; set; }
        public decimal TotalPayable { get; set; }
        public decimal WhtAmount { get; set; }
        public bool IsWhtInvoice { get; set; }
        public decimal WhtRatePercent { get; set; }
        public bool IsProrated { get; set; }
        public decimal ProratedCurrentMonthAmount { get; set; }
        /// <summary>Prorated first-month days in the advance rent (0 when not prorated).</summary>
        public int ProratedDays { get; set; }
        /// <summary>Whole months in the advance rent besides the prorated days (= BillingPeriodMonths when not prorated).</summary>
        public int AdvanceWholeMonths { get; set; }
        public List<ChallanFieldDto> Fields { get; set; } = new();
    }

    public static class ChallanCalculationService
    {
        public static ChallanCalculationResult Calculate(ChallanCalculationInput input)
        {
            var req = new InvoiceCalculationRequest
            {
                SpaceTypeName = input.SpaceTypeName,
                CategoryCode = input.CategoryCode,
                SpaceTypeId = input.SpaceTypeId,
                Capacity = input.Capacity,
                MonthlyRent = input.MonthlyRent,
                SeatPrice = input.SeatPrice,
                RoomPrice = input.RoomPrice,
                SubtotalAmount = input.SubtotalAmount,
                CurrentCycleAmount = input.CurrentCycleAmount,
                BillingPeriodMonths = input.BillingPeriodMonths,
                ContractPeriodMonths = input.ContractPeriodMonths,
                SecurityDeposit = input.SecurityDeposit,
                SecurityDepositMonths = input.SecurityDepositMonths,
                PerSeatSupportRate = input.PerSeatSupportRate,
                AppliedTaxPercentage = input.AppliedTaxPercentage,
                DiscountType = input.DiscountType,
                DiscountPercentage = input.DiscountPercentage,
                DiscountAmount = input.DiscountAmount,
                DiscountValue = input.DiscountValue,
                StartOn = input.StartOn,
                EndOn = input.EndOn,
                ExplicitBillingType = input.ExplicitBillingType,
                IsQuotation = input.IsQuotation,
                DisableProration = input.DisableProration,
                OfferDiscountType = input.OfferDiscountType,
                OfferDiscountValue = input.OfferDiscountValue,
                SecurityDepositIsFinal = input.SecurityDepositIsFinal
            };

            var engineResult = InvoiceCalculationEngine.CalculateInvoice(req);

            decimal firstCycleRent = engineResult.Rent;
            decimal monthlyRent = engineResult.MonthlyRent;
            decimal totalContractRent = engineResult.MonthlyRent * engineResult.ContractPeriodMonths;
            decimal discountAmount = engineResult.Discount;
            decimal offerDiscountAmount = engineResult.OfferDiscount;
            decimal manualDiscountAmount = engineResult.ManualDiscount;
            decimal whtAmount = 0m;
            bool isWht = input.SendWhtInvoice && input.WhtRatePercent > 0m && input.WhtRatePercent < 100m;

            if (isWht)
            {
                decimal divisor = 1m - (input.WhtRatePercent / 100.0m);
                firstCycleRent = Math.Round(engineResult.Rent / divisor, 2, MidpointRounding.AwayFromZero);
                monthlyRent = Math.Round(engineResult.MonthlyRent / divisor, 2, MidpointRounding.AwayFromZero);
                totalContractRent = Math.Round((engineResult.MonthlyRent * engineResult.ContractPeriodMonths) / divisor, 2, MidpointRounding.AwayFromZero);
                if (engineResult.Discount > 0)
                {
                    discountAmount = Math.Round(engineResult.Discount / divisor, 2, MidpointRounding.AwayFromZero);
                    offerDiscountAmount = Math.Round(engineResult.OfferDiscount / divisor, 2, MidpointRounding.AwayFromZero);
                    manualDiscountAmount = discountAmount - offerDiscountAmount;
                }
                whtAmount = Math.Round((firstCycleRent - discountAmount) - (engineResult.Rent - engineResult.Discount), 2, MidpointRounding.AwayFromZero);
            }

            decimal totalPayable = Math.Round(firstCycleRent - discountAmount + engineResult.Tax + engineResult.DepositAfterDiscount, 2, MidpointRounding.AwayFromZero);

            var res = new ChallanCalculationResult
            {
                SpaceType = engineResult.SpaceType,
                BillingType = engineResult.BillingType,
                BillingBasis = engineResult.BillingBasis,
                BaseRent = firstCycleRent,
                FirstCycleRent = firstCycleRent,
                TotalContractRent = totalContractRent,
                MonthlyRent = monthlyRent,
                ContractPeriodMonths = engineResult.ContractPeriodMonths,
                BillingPeriodMonths = engineResult.BillingPeriodMonths,
                SecurityDeposit = engineResult.DepositAfterDiscount,
                PerSeatSupportRate = req.PerSeatSupportRate,
                AppliedChargePercentage = input.AppliedChargePercentage > 0 ? input.AppliedChargePercentage : 10.00m,
                SupportChargeAmount = engineResult.ServiceCharge,
                AppliedTaxPercentage = req.AppliedTaxPercentage,
                TaxAmount = engineResult.Tax,
                TaxAmountOnAdvanceRent = engineResult.Tax,
                TaxAmountOnContract = Math.Round(req.PerSeatSupportRate * (req.Capacity > 0 ? req.Capacity : 1) * engineResult.ContractPeriodMonths * (req.AppliedTaxPercentage / 100.0m), 2, MidpointRounding.AwayFromZero),
                DiscountAmount = discountAmount,
                OfferDiscountAmount = offerDiscountAmount,
                ManualDiscountAmount = manualDiscountAmount,
                TotalPayable = totalPayable,
                WhtAmount = whtAmount,
                IsWhtInvoice = isWht,
                WhtRatePercent = isWht ? input.WhtRatePercent : 0m,
                IsProrated = engineResult.IsProrated,
                ProratedCurrentMonthAmount = engineResult.ProratedCurrentMonthAmount,
                ProratedDays = engineResult.IsProrated ? engineResult.ProratedDays : 0,
                AdvanceWholeMonths = AdvanceWholeMonthsOf(engineResult.IsProrated, engineResult.BillingPeriodMonths, input.StartOn)
            };

            BuildFields(res, input);
            return res;
        }

        private static void BuildFields(ChallanCalculationResult res, ChallanCalculationInput input)
        {
            var fields = new List<ChallanFieldDto>();

            string spaceNo = !string.IsNullOrWhiteSpace(input.SpaceCode) ? input.SpaceCode : (!string.IsNullOrWhiteSpace(input.SpaceName) ? input.SpaceName : "");
            fields.Add(new ChallanFieldDto { Key = "spaceNo", Label = "Space No.", Value = spaceNo, IsHeader = true });

            if (!string.IsNullOrWhiteSpace(input.SpaceName))
            {
                fields.Add(new ChallanFieldDto { Key = "spaceName", Label = "Space Name", Value = input.SpaceName, IsHeader = true });
            }

            if (res.SpaceType == "MeetingRoom")
            {
                string periodStr = "";
                if (input.StartOn.HasValue && input.EndOn.HasValue)
                {
                    periodStr = $"{input.StartOn.Value:dd MMM yyyy hh:mm tt} - {input.EndOn.Value:dd MMM yyyy hh:mm tt}";
                }
                if (!string.IsNullOrWhiteSpace(periodStr))
                {
                    fields.Add(new ChallanFieldDto { Key = "contractPeriod", Label = "Contract/Booking Period", Value = periodStr });
                }

                if (input.StartOn.HasValue)
                {
                    fields.Add(new ChallanFieldDto { Key = "startDateTime", Label = "Start Date & Time", Value = input.StartOn.Value.ToString("dd MMM yyyy hh:mm tt") });
                }

                if (input.EndOn.HasValue)
                {
                    fields.Add(new ChallanFieldDto { Key = "endDateTime", Label = "End Date & Time", Value = input.EndOn.Value.ToString("dd MMM yyyy hh:mm tt") });
                }

                if (input.StartOn.HasValue && input.EndOn.HasValue)
                {
                    var timeSpan = input.EndOn.Value - input.StartOn.Value;
                    if (res.BillingType == "Daily")
                    {
                        int days = (int)Math.Max(1, Math.Round(timeSpan.TotalDays));
                        fields.Add(new ChallanFieldDto { Key = "duration", Label = "Duration", Value = $"{days} Day{(days > 1 ? "s" : "")}" });
                    }
                    else if (res.BillingType == "Hourly")
                    {
                        double totalHours = Math.Ceiling(timeSpan.TotalHours);
                        int hours = (int)Math.Max(1, totalHours);
                        fields.Add(new ChallanFieldDto { Key = "duration", Label = "Duration", Value = $"{hours} Hour{(hours > 1 ? "s" : "")}" });
                    }
                }

                fields.Add(new ChallanFieldDto { Key = "billingBasis", Label = "Billing Basis", Value = res.BillingBasis });
                fields.Add(new ChallanFieldDto { Key = "rentAmount", Label = "Rent/Booking Amount", Value = FormatCurrency(res.BaseRent) });

                if (res.SupportChargeAmount > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "supportCharge", Label = "Support & Service Charges", Value = FormatCurrency(res.SupportChargeAmount) });
                }

                if (res.TaxAmount > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "tax", Label = $"Provincial Sales Tax ({res.AppliedTaxPercentage:G29}% on Support)", Value = FormatCurrency(res.TaxAmount) });
                }

                if (res.DiscountAmount > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "discount", Label = "Discount", Value = FormatCurrency(res.DiscountAmount) });
                }

                fields.Add(new ChallanFieldDto { Key = "totalAmount", Label = "TOTAL INITIAL AMOUNT PAYABLE", Value = FormatCurrency(res.TotalPayable) });
            }
            else
            {
                string contractPeriodStr = "";
                if (input.StartOn.HasValue && input.EndOn.HasValue)
                {
                    contractPeriodStr = $"{input.StartOn.Value:dd MMM yyyy} - {input.EndOn.Value:dd MMM yyyy}";
                }
                else if (res.ContractPeriodMonths > 0)
                {
                    contractPeriodStr = $"{res.ContractPeriodMonths} Month{(res.ContractPeriodMonths > 1 ? "s" : "")}";
                }
                if (!string.IsNullOrWhiteSpace(contractPeriodStr))
                {
                    fields.Add(new ChallanFieldDto { Key = "contractPeriod", Label = "Contract Period", Value = contractPeriodStr });
                }

                string bPeriodLabel = $"{res.BillingPeriodMonths} Month{(res.BillingPeriodMonths > 1 ? "s" : "")}";
                // A booking that starts after the 1st also pays the rest of its first month in advance (e.g. "15 days + 3 Months").
                string advanceLabel = AdvancePeriodLabel(res);
                fields.Add(new ChallanFieldDto { Key = "billingPeriod", Label = "Billing Period", Value = bPeriodLabel });
                fields.Add(new ChallanFieldDto { Key = "advanceRentPeriod", Label = "Advance Rent Period", Value = advanceLabel });

                fields.Add(new ChallanFieldDto { Key = "advanceRent", Label = $"Advance Rent ({advanceLabel})", Value = FormatCurrency(res.FirstCycleRent) });
                fields.Add(new ChallanFieldDto { Key = "monthlyRent", Label = "Monthly Rent", Value = FormatCurrency(res.MonthlyRent) });

                // No deposit row when there is no deposit (0 months); a stored deposit is shown whatever the space kind,
                // since it is in the total.
                if (res.SecurityDeposit > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "securityDeposit", Label = "Security Deposit (Refundable)", Value = FormatCurrency(res.SecurityDeposit) });
                }

                if (res.TaxAmount > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "tax", Label = "Provincial Sales Tax", Value = FormatCurrency(res.TaxAmount) });
                }

                if (res.OfferDiscountAmount > 0)
                {
                    // An offer: its own row (named), and "Discount" then shows the manual part only.
                    fields.Add(new ChallanFieldDto { Key = "offerDiscount", Label = string.IsNullOrWhiteSpace(input.OfferName) ? "Offer" : $"Offer: {input.OfferName}", Value = FormatCurrency(res.OfferDiscountAmount) });
                    if (res.ManualDiscountAmount > 0)
                        fields.Add(new ChallanFieldDto { Key = "discount", Label = "Discount", Value = FormatCurrency(res.ManualDiscountAmount) });
                }
                else if (res.DiscountAmount > 0)
                {
                    fields.Add(new ChallanFieldDto { Key = "discount", Label = "Discount", Value = FormatCurrency(res.DiscountAmount) });
                }

                fields.Add(new ChallanFieldDto { Key = "totalAmount", Label = "TOTAL INITIAL AMOUNT PAYABLE", Value = FormatCurrency(res.TotalPayable) });
            }

            if (res.IsWhtInvoice && res.WhtAmount > 0)
            {
                fields.Add(new ChallanFieldDto { Key = "whtRate", Label = "Withholding Tax Rate", Value = $"{res.WhtRatePercent:G29}%" });
                fields.Add(new ChallanFieldDto { Key = "whtAmount", Label = $"Withholding Tax ({res.WhtRatePercent:G29}%)", Value = FormatCurrency(res.WhtAmount) });
                fields.Add(new ChallanFieldDto { Key = "netPayable", Label = "Net Payable (After Tax Withheld)", Value = FormatCurrency(res.TotalPayable - res.WhtAmount) });
            }

            res.Fields = fields;
        }

        public static void ApplyToQuotation(QuotationResponse q)
        {
            if (q == null) return;

            decimal effectiveSubtotal = q.SubtotalAmount;
            if (effectiveSubtotal <= 0 && q.Details != null && q.Details.Count > 0)
            {
                var rentLine = q.Details.FirstOrDefault(d => d.FeeType == "RoomRent");
                if (rentLine != null && rentLine.Amount > 0)
                {
                    effectiveSubtotal = rentLine.Amount;
                }
            }

            // The stored deposit (header, else its quotation line); with none, the engine works it out from the stored
            // months for an older private-office row, and 0 months = no deposit (SecurityDepositRules).
            decimal secDeposit = q.SecurityDeposit;
            if (secDeposit <= 0 && q.Details != null && q.Details.Count > 0)
            {
                var secLine = q.Details.FirstOrDefault(d => string.Equals(d.FeeType, "SecurityDeposit", StringComparison.OrdinalIgnoreCase) || (d.Description != null && d.Description.Contains("Security Deposit", StringComparison.OrdinalIgnoreCase)));
                if (secLine != null && secLine.Amount > 0)
                {
                    secDeposit = secLine.Amount;
                }
            }
            if (secDeposit <= 0 && q.Contract != null && q.Contract.SecurityDeposit > 0)
            {
                secDeposit = q.Contract.SecurityDeposit;
            }

            int qContractMonths = 0;
            if (q.EndDateTime > q.StartDateTime)
            {
                int m = ((q.EndDateTime.Year - q.StartDateTime.Year) * 12) + q.EndDateTime.Month - q.StartDateTime.Month;
                if (m <= 0)
                {
                    var days = (q.EndDateTime - q.StartDateTime).TotalDays;
                    m = Math.Max(1, (int)Math.Round(days / 30.0));
                }
                qContractMonths = Math.Max(1, m);
            }
            else if (q.Contract?.NumberOfMonths > 0)
            {
                qContractMonths = q.Contract.NumberOfMonths;
            }
            else if (q.BillingPeriodMonths > 0)
            {
                qContractMonths = q.BillingPeriodMonths;
            }

            decimal whtRate = q.WhtRatePercent > 0 ? q.WhtRatePercent : (q.WithholdingTaxRate > 0 && q.WithholdingTaxRate < 100 ? q.WithholdingTaxRate : 0m);

            var input = new ChallanCalculationInput
            {
                SpaceTypeName = q.SpaceTypeName,
                CategoryCode = q.SpaceType,
                SpaceCode = q.SpaceCode,
                SpaceName = q.SpaceName,
                StartOn = q.StartDateTime,
                EndOn = q.EndDateTime,
                SubtotalAmount = effectiveSubtotal,
                TotalContractAmount = q.TotalContractAmount > 0 ? q.TotalContractAmount : effectiveSubtotal,
                MonthlyRent = q.MonthlyRent,
                CurrentCycleAmount = effectiveSubtotal,
                ContractPeriodMonths = qContractMonths,
                BillingPeriodMonths = q.BillingPeriodMonths > 0 ? q.BillingPeriodMonths : 3,
                Capacity = q.Capacity ?? 1,
                PerSeatSupportRate = q.PerSeatSupportRate ?? 2000.00m,
                SecurityDeposit = secDeposit,
                SecurityDepositMonths = q.SecurityDepositMonths,
                AppliedChargePercentage = q.AppliedChargePercentage > 0 ? q.AppliedChargePercentage : 10.00m,
                AppliedTaxPercentage = q.AppliedTaxPercentage >= 0 ? q.AppliedTaxPercentage : 16.00m,
                DiscountType = q.DiscountType ?? "Percentage",
                DiscountPercentage = q.DiscountPercentage,
                DiscountValue = q.DiscountValue,
                DiscountAmount = q.DiscountAmount,
                ExplicitBillingType = q.BillingType,
                QuotationDetails = q.Details,
                IsQuotation = true,
                DisableProration = true,
                SendWhtInvoice = q.SendWhtInvoice,
                WhtRatePercent = whtRate
            };
            if (q.OfferId.HasValue && q.OfferId.Value > 0)
            {
                // The quotation's offer snapshot (never WN_Offers): the stored final deposit is used as it is.
                input.OfferName = q.OfferName;
                input.OfferDiscountType = q.OfferDiscountType;
                input.OfferDiscountValue = q.OfferDiscountValue ?? 0m;
                input.SecurityDepositIsFinal = true;
                if (q.FinalSecurityDeposit.HasValue) input.SecurityDeposit = q.FinalSecurityDeposit.Value;
            }

            var calc = Calculate(input);
            q.OfferFirstCycleDiscount = q.OfferId.HasValue ? calc.OfferDiscountAmount : null;
            q.ManualFirstCycleDiscount = q.OfferId.HasValue ? calc.ManualDiscountAmount : null;

            q.SpaceType = calc.SpaceType;
            q.BillingType = calc.BillingType;
            q.SubtotalAmount = calc.TotalContractRent > 0 ? calc.TotalContractRent : calc.FirstCycleRent;
            q.TotalContractAmount = calc.TotalContractRent;
            q.MonthlyRent = calc.MonthlyRent;
            q.CurrentCycleAmount = calc.FirstCycleRent;
            if (calc.IsWhtInvoice && q.Capacity.HasValue && q.Capacity.Value > 0)
            {
                q.MonthlyBasePrice = calc.MonthlyRent;
                q.PerSeatBasePrice = Math.Round(calc.MonthlyRent / q.Capacity.Value, 2, MidpointRounding.AwayFromZero);
            }
            q.SecurityDeposit = calc.SecurityDeposit;
            q.PerSeatSupportRate = calc.PerSeatSupportRate;
            q.AppliedChargePercentage = calc.AppliedChargePercentage;
            q.SupportChargeAmount = calc.SupportChargeAmount;
            q.AppliedTaxPercentage = calc.AppliedTaxPercentage;
            q.TaxAmount = calc.TaxAmount;
            q.TaxAmountOnAdvanceRent = calc.TaxAmountOnAdvanceRent;
            q.TaxAmountOnContract = calc.TaxAmountOnContract;
            q.DiscountAmount = calc.DiscountAmount;
            q.WhtAmount = calc.WhtAmount;
            q.TotalPayable = calc.TotalPayable;
            q.TotalAmount = calc.TotalPayable;
            q.Fields = calc.Fields;

            // Sync Details lines for Office Rent if WHT gross-up is applied
            if (calc.IsWhtInvoice && q.Details != null && q.Details.Count > 0)
            {
                var rentLine = q.Details.FirstOrDefault(d => string.Equals(d.FeeType, "RoomRent", StringComparison.OrdinalIgnoreCase));
                if (rentLine != null)
                {
                    if (calc.SpaceType == "MeetingRoom")
                    {
                        decimal hours = rentLine.Quantity > 0 ? rentLine.Quantity : 1m;
                        rentLine.UnitPrice = Math.Round(calc.FirstCycleRent / hours, 2, MidpointRounding.AwayFromZero);
                        rentLine.Amount = calc.FirstCycleRent;
                    }
                    else
                    {
                        rentLine.UnitPrice = calc.MonthlyRent;
                        rentLine.Amount = Math.Round(calc.MonthlyRent * rentLine.Quantity, 2, MidpointRounding.AwayFromZero);
                    }
                }
            }

            if (q.Contract != null)
            {
                q.Contract.MonthlyRent = calc.MonthlyRent;
                q.Contract.CurrentCycleAmount = calc.FirstCycleRent;
                q.Contract.TotalContractAmount = calc.TotalContractRent;
                q.Contract.BalanceLeft = Math.Max(0, calc.TotalContractRent - calc.FirstCycleRent);
                q.Contract.TaxAmount = calc.TaxAmountOnAdvanceRent;
                q.Contract.TaxAmountOnAdvanceRent = calc.TaxAmountOnAdvanceRent;
                q.Contract.TaxAmountOnContract = calc.TaxAmountOnContract;
            }
        }

        public static void ApplyToChallan(ChallanResponseDto c, WorkNest.Application.DTOs.Offers.OfferSnapshot? offer = null)
        {
            if (c == null) return;

            decimal subtotalFromLines = 0;
            if (c.Details != null && c.Details.Count > 0)
            {
                var rentLines = c.Details
                    .Where(d => !d.ChargeTypeCode.Contains("TAX", StringComparison.OrdinalIgnoreCase)
                             && !d.ChargeTypeLabel.Contains("Tax", StringComparison.OrdinalIgnoreCase)
                             && !d.ChargeTypeCode.Contains("SERVICE", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (rentLines.Count > 0)
                {
                    subtotalFromLines = rentLines.Sum(d => d.LineTotal);
                }
            }

            decimal effectiveSubtotal = subtotalFromLines > 0 ? subtotalFromLines : c.SubtotalAmount;

            var input = new ChallanCalculationInput
            {
                SpaceTypeName = c.SpaceTypeName,
                SpaceCode = c.SpaceCode,
                SpaceName = c.SpaceName ?? c.SpaceNumber,
                StartOn = c.StartOn,
                EndOn = c.EndOn,
                SubtotalAmount = effectiveSubtotal,
                TotalContractAmount = c.TotalContractAmount,
                MonthlyRent = c.MonthlyRent,
                CurrentCycleAmount = 0,
                ContractPeriodMonths = c.Contract?.NumberOfMonths > 0 ? c.Contract.NumberOfMonths : (c.NumberOfMonths > 0 ? c.NumberOfMonths : 12),
                BillingPeriodMonths = c.BillingPeriodMonths > 0 ? c.BillingPeriodMonths : 3,
                SecurityDeposit = c.SecurityDeposit,   // already the stored deposit (the view applies the reading rule)
                AppliedChargePercentage = 10.00m,
                AppliedTaxPercentage = c.AppliedTaxPercentage >= 0 ? c.AppliedTaxPercentage : 16.00m,
                DiscountPercentage = c.DiscountPercentage,
                DiscountAmount = c.DiscountAmount,
                Capacity = c.SpaceCapacity > 0 ? c.SpaceCapacity : 1,
                SeatPrice = c.SeatPrice,
                RoomPrice = c.RoomPrice,
                ExplicitBillingType = c.BillingType,
                Details = c.Details
            };
            if (offer is { HasOffer: true })
            {
                // The booking's offer snapshot (never WN_Offers): the challan is what the customer pays for the first invoice, so it
                // takes the offer discount the same way (room rent only) and the stored final deposit as it is.
                input.OfferName = offer.OfferName;
                input.OfferDiscountType = offer.OfferDiscountType;
                input.OfferDiscountValue = offer.OfferDiscountValue ?? 0m;
                input.SecurityDepositIsFinal = true;
                if (offer.FinalSecurityDeposit.HasValue) input.SecurityDeposit = offer.FinalSecurityDeposit.Value;
            }

            var calc = Calculate(input);

            c.SpaceType = calc.SpaceType;
            c.BillingType = calc.BillingType;
            c.FirstCycleRent = calc.FirstCycleRent;
            c.SubtotalAmount = calc.FirstCycleRent;
            c.TotalContractAmount = calc.TotalContractRent;
            c.MonthlyRent = calc.MonthlyRent;
            c.CurrentCycleAmount = calc.FirstCycleRent;
            c.SecurityDeposit = calc.SecurityDeposit;
            c.SupportChargeAmount = calc.SupportChargeAmount;
            c.TaxAmount = calc.TaxAmount;
            c.TaxAmountOnAdvanceRent = calc.TaxAmountOnAdvanceRent;
            c.TaxAmountOnContract = calc.TaxAmountOnContract;
            c.DiscountAmount = calc.DiscountAmount;
            c.TotalPayable = calc.TotalPayable;
            c.Fields = calc.Fields;
            if (calc.SpaceType != "MeetingRoom") PutItemLines(c, AdvancePeriodLabel(calc), calc.FirstCycleRent, calc.DiscountAmount, calc.SecurityDeposit);
        }

        /// <summary>
        /// The confirmation's item lines from the amounts above: the first period's rent after its discount, and the deposit. The lines stored
        /// with the booking (WN_BookingLines) hold one seat's price and the whole contract's support services, so they never added up to the
        /// total. As on a several-room confirmation, the sales tax is only in the totals. Nothing changes when no rent could be worked out.
        /// </summary>
        internal static void PutItemLines(ChallanResponseDto c, string period, decimal rentAmount, decimal discount, decimal depositAmount)
        {
            if (rentAmount <= 0m) return;
            var stored = c.Details ?? new List<ChallanLineDto>();
            var deposit = stored.FirstOrDefault(d => d.ChargeTypeCode.Contains("DEPOSIT", StringComparison.OrdinalIgnoreCase)
                || (d.Description ?? d.ChargeTypeLabel).Contains("Deposit", StringComparison.OrdinalIgnoreCase));
            var rent = stored.FirstOrDefault(d => d != deposit && (d.ChargeTypeCode.Contains("RENT", StringComparison.OrdinalIgnoreCase)
                || d.ChargeTypeLabel.Contains("Rent", StringComparison.OrdinalIgnoreCase)));

            var lines = new List<ChallanLineDto>
            {
                new()
                {
                    LineId = 1, ChargeTypeCode = rent?.ChargeTypeCode ?? "RENT", ChargeTypeLabel = rent?.ChargeTypeLabel ?? "Rent",
                    Description = $"Room Rent ({period})", Quantity = 1m, UnitPrice = rentAmount,
                    DiscountAmount = discount, LineTotal = rentAmount - discount,
                    AccountId = rent?.AccountId, AccountName = rent?.AccountName, SpaceCode = c.Rooms != null ? c.SpaceCode : null
                }
            };
            if (depositAmount > 0m)
                lines.Add(new ChallanLineDto
                {
                    LineId = 2, ChargeTypeCode = deposit?.ChargeTypeCode ?? "DEPOSIT", ChargeTypeLabel = deposit?.ChargeTypeLabel ?? "Security Deposit",
                    Description = "Security Deposit (Refundable)", Quantity = 1m, UnitPrice = depositAmount, LineTotal = depositAmount,
                    AccountId = deposit?.AccountId, AccountName = deposit?.AccountName
                });
            c.Details = lines;
        }

        /// <summary>
        /// Whole months in a prorated advance (InvoiceCalculationEngine): from the 15th the prorated days come on top of
        /// the full billing period, before the 15th they replace its first month.
        /// </summary>
        public static int AdvanceWholeMonthsOf(bool prorated, int billingPeriodMonths, DateTime? startOn)
        {
            if (!prorated || !startOn.HasValue) return billingPeriodMonths;
            return startOn.Value.Day >= 15 ? billingPeriodMonths : Math.Max(0, billingPeriodMonths - 1);
        }

        /// <summary>"3 Months", or with a prorated first month "15 days + 3 Months" (same wording as the invoice line).</summary>
        public static string AdvancePeriodLabel(ChallanCalculationResult res)
        {
            static string Months(int m) => $"{m} Month{(m > 1 ? "s" : "")}";
            if (!res.IsProrated || res.ProratedDays <= 0) return Months(res.BillingPeriodMonths);
            string days = $"{res.ProratedDays} day{(res.ProratedDays > 1 ? "s" : "")}";
            return res.AdvanceWholeMonths > 0 ? $"{days} + {Months(res.AdvanceWholeMonths)}" : days;
        }

        private static string FormatCurrency(decimal amount)
        {
            return $"PKR {amount:N0}";
        }
    }
}