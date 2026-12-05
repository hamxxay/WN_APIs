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
    }
}
