using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using WorkNest.Application.DTOs.Quotation;

namespace WorkNest.Application.Helpers
{
    /// <summary>
    /// Prepares the lease template (pages 2+, HTML edited in the CMS) for printing:
    /// <list type="bullet">
    /// <item>the signature places are removed: the agreement is signed on page 1 only. The hand-typed block
    /// ("For Work Nest ... For Customer ... Signature ... Name ... Date") is taken out;</item>
    /// <item>every annexure heading ("Annexure A ...", "Annexure B- ...") starts on a new page;</item>
    /// <item>the placeholder {{RENT_SCHEDULE}}, typed in the template where the month-by-month table belongs (e.g. under
    /// the template's own "Annexure C – Rent Schedule" heading), is replaced by the agreement's rent schedule table.</item>
    /// </list>
    /// </summary>
    public static class AgreementTemplate
    {
        private static readonly Regex BlockElement = new(@"<(h[1-6]|p)(\s[^>]*)?>(.*?)</\1\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);

        /// <summary>The placeholder for the rent schedule table, inserted by the CMS lease template editor.</summary>
        public const string RentScheduleToken = "{{RENT_SCHEDULE}}";

        private static readonly Regex TokenParagraph = new(@"<p(\s[^>]*)?>\s*(?:<[^>]+>\s*)*\{\{\s*RENT_SCHEDULE\s*\}\}\s*(?:<[^>]+>\s*)*</p\s*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Token = new(@"\{\{\s*RENT_SCHEDULE\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string Compose(string? html, RentScheduleDto? schedule = null, IReadOnlyList<QuotationRoomDto>? rooms = null)
        {
            html ??= string.Empty;
            if (TryRemoveTypedBlock(html, out var removed)) html = removed;
            html = BreakBeforeAnnexures(html);
            if (!Token.IsMatch(html)) return html;
            string table = schedule is { Rows.Count: > 0 } && rooms is { Count: >= 2 }
                ? "<p><strong>Rent by year (monthly, after discount)</strong></p>" + RoomsByYearTableHtml(rooms, schedule)
                    + "<p><strong>Month by month, all rooms</strong></p>" + RentScheduleTableHtml(schedule)
                : schedule is { Rows.Count: > 0 } ? RentScheduleTableHtml(schedule)
                : "<p><em>No month-by-month rent schedule applies to this agreement.</em></p>";
            html = TokenParagraph.Replace(html, _ => table);   // a table can't sit inside a <p>
            return Token.Replace(html, _ => table);
        }

        /// <summary>The rent schedule as an HTML table for the template (styles inline: the renderer's own table borders are overridden).</summary>
        public static string RentScheduleTableHtml(RentScheduleDto schedule)
        {
            const string accent = "#0f766e", rule = "#e2e8f0";
            static string E(string s) => WebUtility.HtmlEncode(s);
            static string Align(int i) => i >= 2 ? "right" : "left";
            var sb = new StringBuilder();
            sb.Append("<table style=\"width:100%;border-collapse:collapse;margin:10px 0;page-break-inside:auto;\">");
            sb.Append("<thead><tr>");
            for (int i = 0; i < RentScheduleCells.Heads.Length; i++)
                sb.Append($"<th style=\"background:{accent};color:#fff;border:none;padding:6px 6px;font-size:8.5pt;font-weight:bold;text-align:{Align(i)};vertical-align:middle;\">{E(RentScheduleCells.Heads[i])}</th>");
            sb.Append("</tr></thead><tbody>");
            bool alt = false;
            foreach (var r in schedule.Rows.OrderBy(r => r.RowNo))
            {
                string bg = alt ? "#f8fafc" : "#ffffff"; alt = !alt;
                sb.Append("<tr style=\"page-break-inside:avoid;\">");
                var cells = RentScheduleCells.Row(r);
                for (int i = 0; i < cells.Length; i++)
                    sb.Append($"<td style=\"background:{bg};border:none;border-bottom:0.5px solid {rule};padding:5px 6px;font-size:8.5pt;color:#1e293b;text-align:{Align(i)};\">{E(cells[i])}</td>");
                sb.Append("</tr>");
            }
            sb.Append("<tr style=\"page-break-inside:avoid;\">");
            var tot = RentScheduleCells.Totals(schedule.Totals);
            for (int i = 0; i < tot.Length; i++)
                sb.Append($"<td style=\"background:#f0fdfa;border:none;border-top:1px solid {accent};padding:5px 6px;font-size:8.5pt;font-weight:bold;color:#0f172a;text-align:{Align(i)};\">{E(tot[i])}</td>");
            sb.Append("</tr></tbody></table>");
            return sb.ToString();
        }

        /// <summary>Multi-room rent by year (same layout as RentScheduleTable.MultiRoom): up to 3 rooms one table, more rooms a block per year.</summary>
        public static string RoomsByYearTableHtml(IReadOnlyList<QuotationRoomDto> rooms, RentScheduleDto combined)
        {
            const string accent = "#0f766e", rule = "#e2e8f0";
            static string E(string s) => WebUtility.HtmlEncode(s);
            const string tableOpen = "<table style=\"width:100%;border-collapse:collapse;margin:10px 0;page-break-inside:auto;\">";
            static string Th(string t, bool right) =>
                $"<th style=\"background:{accent};color:#fff;border:none;padding:6px 6px;font-size:8.5pt;font-weight:bold;text-align:{(right ? "right" : "left")};vertical-align:middle;\">{E(t)}</th>";
            static string Td(string t, bool right, bool bold, string bg) =>
                $"<td style=\"background:{bg};border:none;border-bottom:0.5px solid {rule};padding:5px 6px;font-size:8.5pt;color:#1e293b;{(bold ? "font-weight:bold;" : "")}text-align:{(right ? "right" : "left")};\">{E(t)}</td>";

            var ordered = rooms.OrderBy(r => r.SortOrder).ToList();
            var years = RentScheduleCells.ByYear(rooms, combined);
            var sb = new StringBuilder();
            if (ordered.Count <= 3)
            {
                sb.Append(tableOpen).Append("<thead><tr>").Append(Th("Year", false));
                foreach (var room in ordered) sb.Append(Th(RentScheduleCells.RoomName(room), true));
                sb.Append(Th("Monthly total", true)).Append("</tr></thead><tbody>");
                for (int y = 0; y < years.Count; y++)
                {
                    string bg = y % 2 == 0 ? "#ffffff" : "#f8fafc";
                    sb.Append("<tr style=\"page-break-inside:avoid;\">").Append(Td($"Year {years[y].Year}", false, false, bg));
                    foreach (var rent in years[y].RoomRents) sb.Append(Td(rent, true, false, bg));
                    sb.Append(Td(years[y].MonthlyTotal, true, true, bg)).Append("</tr>");
                }
                sb.Append("</tbody></table>");
            }
            else
            {
                foreach (var yr in years)
                {
                    sb.Append($"<p><strong>Year {yr.Year}</strong></p>");
                    sb.Append(tableOpen).Append("<thead><tr>").Append(Th("Room", false)).Append(Th("Monthly rent", true)).Append("</tr></thead><tbody>");
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        string bg = i % 2 == 0 ? "#ffffff" : "#f8fafc";
                        sb.Append("<tr style=\"page-break-inside:avoid;\">").Append(Td(RentScheduleCells.RoomName(ordered[i]), false, false, bg))
                          .Append(Td(yr.RoomRents[i], true, false, bg)).Append("</tr>");
                    }
                    sb.Append("<tr style=\"page-break-inside:avoid;\">").Append(Td("Monthly total", false, true, "#f0fdfa")).Append(Td(yr.MonthlyTotal, true, true, "#f0fdfa")).Append("</tr>");
                    sb.Append("</tbody></table>");
                }
            }
            return sb.ToString();
        }

        /// <summary>The text of an element without tags and with &amp;nbsp; as spaces, trimmed.</summary>
        private static string PlainText(string inner) =>
            WebUtility.HtmlDecode(Tags.Replace(inner, " ")).Replace(' ', ' ').Trim();

        private static bool IsAnnexureHeading(string inner)
        {
            string t = PlainText(inner);
            return t.Length <= 160 && t.StartsWith("Annexure", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The hand-typed block: from the paragraph holding "For Work Nest" / "For WorkNest" to the end of the paragraph
        /// holding the following "Date:", if that stretch is short and holds no annexure.
        /// </summary>
        private static bool TryRemoveTypedBlock(string html, out string result)
        {
            result = html;
            var m = Regex.Match(html, @"For\s*(?:&nbsp;|\s)*Work\s*Nest", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            int start = html.LastIndexOf("<p", m.Index, StringComparison.OrdinalIgnoreCase);
            if (start < 0) return false;
            int date = html.IndexOf("Date:", m.Index, StringComparison.OrdinalIgnoreCase);
            if (date < 0) return false;
            int close = html.IndexOf("</p>", date, StringComparison.OrdinalIgnoreCase);
            if (close < 0) return false;
            int end = close + "</p>".Length;
            string stretch = html.Substring(start, end - start);
            if (stretch.Length > 6000 || stretch.Contains("Annexure", StringComparison.OrdinalIgnoreCase)) return false;
            result = html.Substring(0, start) + html.Substring(end);
            return true;
        }

        private static string BreakBeforeAnnexures(string html) =>
            BlockElement.Replace(html, m =>
            {
                if (!IsAnnexureHeading(m.Groups[3].Value)) return m.Value;
                string tag = m.Groups[1].Value;
                string attrs = m.Groups[2].Value;
                const string brk = "break-before:page;page-break-before:always;";
                var style = Regex.Match(attrs, @"style\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
                attrs = style.Success
                    ? attrs.Substring(0, style.Groups[1].Index) + brk + attrs.Substring(style.Groups[1].Index)   // index within attrs
                    : attrs + $" style=\"{brk}\"";
                return $"<{tag}{attrs}>{m.Groups[3].Value}</{tag}>";
            });

        /// <summary>
        /// The month-by-month table for the template's {{RENT_SCHEDULE}}: the quotation's own rent schedule when it has one,
        /// otherwise the default table worked out from the quotation (seat price x seats, support charges, its discount,
        /// deposit and offer), the same way a new quotation's table is built. Null for meeting rooms and when no price is known.
        /// </summary>
        public static RentScheduleDto? RentScheduleFor(QuotationResponse q, decimal deposit)
        {
            if (q.Schedule is { Rows.Count: > 0 }) return q.Schedule;
            bool meeting = (q.SpaceType ?? "").Contains("Meeting", StringComparison.OrdinalIgnoreCase)
                || (q.SpaceTypeName ?? "").Contains("Meeting", StringComparison.OrdinalIgnoreCase);
            if (meeting || q.EndDateTime <= q.StartDateTime) return null;
            int seats = Math.Max(1, q.Capacity ?? 1);
            decimal perSeat = q.PerSeatBasePrice is > 0m ? q.PerSeatBasePrice.Value
                : q.MonthlyBasePrice is > 0m ? q.MonthlyBasePrice.Value / seats : 0m;
            if (perSeat <= 0m) return null;
            try
            {
                var periods = RentSchedule.BuildPeriods(q.StartDateTime, q.EndDateTime);
                if (periods.Count == 0) return null;
                var inputs = new RentSchedule.Inputs(perSeat, seats,
                    q.PerSeatSupportRate is > 0m ? q.PerSeatSupportRate.Value : RentSchedule.DefaultSupportRate, q.AppliedTaxPercentage);
                var offer = q.OfferId is > 0 && (q.OfferDiscountValue ?? 0m) > 0m
                    ? RentSchedule.ScheduleOffer.From(q.OfferDiscountType, q.OfferDiscountValue ?? 0m, q.OfferApplyTo, q.StartDateTime, q.BillingPeriodMonths > 0 ? q.BillingPeriodMonths : 3)
                    : null;
                var rows = RentSchedule.DefaultRows(periods, q.DiscountType, q.DiscountValue, deposit);
                return RentSchedule.Compute(periods, inputs, rows, deposit, offer);
            }
            catch (ArgumentException)
            {
                return null;   // e.g. an unknown discount type on an old quotation: no annexure rather than no agreement
            }
        }
    }
}
