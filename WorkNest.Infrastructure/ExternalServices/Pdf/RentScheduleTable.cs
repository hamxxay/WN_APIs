using System;
using System.Collections.Generic;
using System.Linq;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using WorkNest.Application.DTOs.Quotation;
using WorkNest.Application.Helpers;

namespace WorkNest.Infrastructure.ExternalServices.Pdf
{
    /// <summary>The rent schedule as a printed table (PDF documents): one row per month and a totals row.</summary>
    public static class RentScheduleTable
    {
        public static string Money(decimal v) => RentScheduleCells.Money(v);
        public static string[] RowCells(ScheduleRowDto r) => RentScheduleCells.Row(r);
        public static string[] TotalsCells(ScheduleTotalsDto t) => RentScheduleCells.Totals(t);

        public static void Compose(IContainer container, RentScheduleDto schedule, float fontSize = 8f)
        {
            string[] heads = RentScheduleCells.Heads;
            container.Table(table =>
            {
                table.ColumnsDefinition(cols =>
                {
                    cols.ConstantColumn(22);
                    cols.RelativeColumn(2.2f);
                    for (int i = 0; i < 6; i++) cols.RelativeColumn(1.6f);
                });
                const string accent = "#0f766e", rule = "#e2e8f0";
                table.Header(h =>
                {
                    for (int i = 0; i < heads.Length; i++)
                    {
                        var cell = h.Cell().Background(accent).PaddingVertical(6).PaddingHorizontal(5).AlignMiddle();
                        var text = i >= 2 ? cell.AlignRight().Text(heads[i]) : cell.Text(heads[i]);
                        text.Bold().FontSize(fontSize).FontColor("#ffffff");
                    }
                });
                bool alt = false;
                void Line(string[] cells, bool totals, string bg)
                {
                    for (int i = 0; i < cells.Length; i++)
                    {
                        var cell = totals
                            ? table.Cell().Background(bg).BorderTop(1f).BorderColor(accent)
                            : table.Cell().Background(bg).BorderBottom(0.5f).BorderColor(rule);
                        var inner = cell.PaddingVertical(5).PaddingHorizontal(5).AlignMiddle();
                        var text = i >= 2 ? inner.AlignRight().Text(cells[i]) : inner.Text(cells[i]);
                        text.FontSize(fontSize).FontColor(totals ? "#0f172a" : "#1e293b");
                        if (totals) text.Bold();
                    }
                }
                foreach (var r in schedule.Rows)
                {
                    Line(RowCells(r), false, alt ? "#f8fafc" : "#ffffff");
                    alt = !alt;
                }
                Line(TotalsCells(schedule.Totals), true, "#f0fdfa");
            });
        }

        /// <summary>
        /// The combined schedule of a multi-room quotation, a year (12 rows from the start) at a time, showing each room's monthly rent after
        /// discount in the year's first month. Up to 3 rooms: one row per year with a column per room and "Monthly total".
        /// More rooms: one block per year listing each room, then a total row.
        /// </summary>
        public static Action<IContainer> MultiRoom(IReadOnlyList<QuotationRoomDto> rooms, RentScheduleDto combined, float fontSize = 8f) => container =>
        {
            const string accent = "#0f766e", rule = "#e2e8f0";
            var ordered = rooms.OrderBy(r => r.SortOrder).ToList();
            var yearRows = RentScheduleCells.ByYear(rooms, combined);

            void Cell(Func<IContainer> newCell, string text, bool right, bool head, bool bold, string bg)
            {
                var cell = newCell().Background(bg);
                cell = head ? cell.PaddingVertical(6).PaddingHorizontal(5).AlignMiddle() : cell.BorderBottom(0.5f).BorderColor(rule).PaddingVertical(5).PaddingHorizontal(5).AlignMiddle();
                var inner = right ? cell.AlignRight().Text(text) : cell.Text(text);
                inner.FontSize(fontSize).FontColor(head ? "#ffffff" : "#1e293b");
                if (head || bold) inner.Bold();
            }

            if (ordered.Count <= 3)
            {
                container.Table(table =>
                {
                    table.ColumnsDefinition(cols =>
                    {
                        cols.RelativeColumn(1.4f);
                        foreach (var _ in ordered) cols.RelativeColumn(2f);
                        cols.RelativeColumn(2f);
                    });
                    table.Header(h =>
                    {
                        Cell(h.Cell, "Year", false, true, true, accent);
                        foreach (var room in ordered) Cell(h.Cell, RentScheduleCells.RoomName(room), true, true, true, accent);
                        Cell(h.Cell, "Monthly total", true, true, true, accent);
                    });
                    for (int y = 0; y < yearRows.Count; y++)
                    {
                        string bg = y % 2 == 0 ? "#ffffff" : "#f8fafc";
                        Cell(table.Cell, $"Year {yearRows[y].Year}", false, false, false, bg);
                        foreach (var rent in yearRows[y].RoomRents) Cell(table.Cell, rent, true, false, false, bg);
                        Cell(table.Cell, yearRows[y].MonthlyTotal, true, false, true, bg);
                    }
                });
            }
            else
            {
                container.Column(col =>
                {
                    col.Spacing(6);
                    foreach (var yr in yearRows)
                    {
                        col.Item().Column(block =>
                        {
                            block.Item().Text($"Year {yr.Year}").Bold().FontSize(fontSize + 1).FontColor("#0f172a");
                            block.Item().Table(table =>
                            {
                                table.ColumnsDefinition(cols => { cols.RelativeColumn(4f); cols.RelativeColumn(2f); });
                                table.Header(h =>
                                {
                                    Cell(h.Cell, "Room", false, true, true, accent);
                                    Cell(h.Cell, "Monthly rent", true, true, true, accent);
                                });
                                bool alt = false;
                                for (int i = 0; i < ordered.Count; i++)
                                {
                                    string bg = alt ? "#f8fafc" : "#ffffff";
                                    Cell(table.Cell, RentScheduleCells.RoomName(ordered[i]), false, false, false, bg);
                                    Cell(table.Cell, yr.RoomRents[i], true, false, false, bg);
                                    alt = !alt;
                                }
                                Cell(table.Cell, "Monthly total", false, false, true, "#f0fdfa");
                                Cell(table.Cell, yr.MonthlyTotal, true, false, true, "#f0fdfa");
                            });
                        });
                    }
                });
            }
        };
    }
}
