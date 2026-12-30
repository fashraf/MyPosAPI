using System.Globalization;
using ClosedXML.Excel;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace PosApi.Features.Reports.Engine;

/// <summary>What goes on top of every printed or exported report.</summary>
public sealed record ReportHeader(
    string Business, byte[]? Logo, string? Branch, string Title, string Period, DateTime GeneratedLocal, string? GeneratedBy, string Lang,
    string? Filters = null, long? RunId = null, string Zone = "Asia/Riyadh (UTC+03:00)");

/// <summary>A report as a PDF or an Excel file: header (logo, business, branch, title, period, time), table with
/// subtotals and grand total, footer (page numbers, generated, Powered by Nazad).</summary>
public static class ReportFiles
{
    private static readonly object Once = new();
    private static bool _ready;

    /* QuestPDF: community licence (free for businesses under USD 1M yearly revenue), fonts with Arabic shaping. */
    private static void Ready()
    {
        if (_ready) return;
        lock (Once)
        {
            if (_ready) return;
            QuestPDF.Settings.License = LicenseType.Community;
            QuestPDF.Settings.EnableDebugging = false;
            var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir, "*.ttf"))
                    using (var stream = File.OpenRead(f)) FontManager.RegisterFont(stream);
            _ready = true;
        }
    }

    public static string Money(long h) => (h / 100m).ToString("#,0.00", CultureInfo.InvariantCulture);

    /// <summary>NREP-06/09: yes/no in words (the check mark glyph was missing in the PDF font).</summary>
    public static string Cell(object? v, string type, string lang = "en") => v switch
    {
        null => "",
        bool b => lang == "ar" ? (b ? "نعم" : "لا") : (b ? "Yes" : "No"),
        long h when type == "money" => Money(h),
        int h when type == "money" => Money(h),
        decimal d when type == "money" => (d / 100m).ToString("#,0.00", CultureInfo.InvariantCulture),
        decimal d when type == "number" => d % 1 == 0 ? d.ToString("#,0", CultureInfo.InvariantCulture) : d.ToString("#,0.##", CultureInfo.InvariantCulture),
        _ => ReportEngine.Display(v),
    };

    private static string T(ReportHeader h, string en, string ar) => h.Lang == "ar" ? ar : en;

    public static byte[] Pdf(ReportHeader h, ReportResult r)
    {
        Ready();
        var rtl = h.Lang == "ar";
        var wide = r.Columns.Count > 6;
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(wide ? PageSizes.A4.Landscape() : PageSizes.A4);
            page.Margin(28);
            page.DefaultTextStyle(x => x.FontFamily("Noto Sans", "Noto Sans Arabic").FontSize(8.5f).FontColor("#111827"));
            if (rtl) page.ContentFromRightToLeft();

            page.Header().PaddingBottom(10).Column(col =>
            {
                col.Item().Row(row =>
                {
                    if (h.Logo is { Length: > 0 })
                        try { row.ConstantItem(54).Height(54).Image(h.Logo).FitArea(); row.ConstantItem(10); } catch { /* not an image we can draw */ }
                    row.RelativeItem().Column(t =>
                    {
                        t.Item().Text(h.Business).FontSize(14).Bold();
                        if (!string.IsNullOrWhiteSpace(h.Branch)) t.Item().Text(h.Branch).FontSize(9).FontColor("#4b5563");
                        t.Item().PaddingTop(4).Text(h.Title).FontSize(12).SemiBold();
                    });
                    row.ConstantItem(210).AlignRight().Column(t =>
                    {
                        t.Item().AlignRight().Text($"{T(h, "Period", "الفترة")}: {h.Period}").FontSize(8.5f);
                        t.Item().AlignRight().Text($"{T(h, "Generated", "أُعدّ في")}: {h.GeneratedLocal:yyyy-MM-dd HH:mm} · {h.Zone}").FontSize(8f).FontColor("#4b5563");
                        if (h.RunId is { } id) t.Item().AlignRight().Text($"{T(h, "Run", "التشغيل")} #{id} · {r.RowCount} {(r.RowCount == 1 ? T(h, "row", "صف") : T(h, "rows", "صفوف"))}").FontSize(8f).FontColor("#4b5563");
                    });
                });
                /* NREP-08: every filter used is printed, so the scope on paper is the scope of the numbers. */
                col.Item().PaddingTop(4).Text($"{T(h, "Scope", "النطاق")}: {h.Branch}{(h.Filters is null ? "" : " · " + h.Filters)}").FontSize(8.5f).FontColor("#374151");
                col.Item().PaddingTop(6).LineHorizontal(1).LineColor("#d1d5db");
            });

            /* NREP-09: no records is said in words, never as headings over a blank grand total. */
            if (r.Rows.Count == 0)
            {
                page.Content().PaddingTop(30).AlignCenter().Text(T(h, "No records for the selected scope.", "لا توجد سجلات ضمن النطاق المحدد.")).FontSize(12).FontColor("#4b5563");
            }
            else page.Content().Table(table =>
            {
                table.ColumnsDefinition(cd => { foreach (var _ in r.Columns) cd.RelativeColumn(); });
                bool Num(int i) => r.Columns[i].Type is "money" or "number";
                table.Header(head =>
                {
                    for (var i = 0; i < r.Columns.Count; i++)
                    {
                        var c = r.Columns[i];
                        var cell = head.Cell().Background("#0f2030").PaddingVertical(5).PaddingHorizontal(4);
                        var label = c.Type == "money" ? $"{c.Label} (SAR)" : c.Label;
                        (Num(i) ? cell.AlignRight() : cell).Text(label).FontColor("#ffffff").SemiBold().FontSize(8);
                    }
                });
                var n = 0;
                foreach (var row in r.Rows)
                {
                    var sub = row.Kind == "subtotal";
                    var bg = sub ? "#eef2f7" : n++ % 2 == 1 ? "#f9fafb" : "#ffffff";
                    for (var i = 0; i < r.Columns.Count; i++)
                    {
                        var text = sub && i == 0 && !Num(0) ? $"{T(h, "Subtotal", "المجموع الفرعي")} · {row.Group}" : Cell(row.Cells[i], r.Columns[i].Type, h.Lang);
                        /* NREP-09: a cell is never split over two pages (an item name was cut across a page break). */
                        var cell = table.Cell().Background(bg).BorderBottom(0.5f).BorderColor("#e5e7eb").PaddingVertical(3.5f).PaddingHorizontal(4).ShowEntire();
                        var tx = (Num(i) ? cell.AlignRight() : cell).Text(text);
                        if (sub) tx.SemiBold();
                    }
                }
                if (r.Totals is not null)
                    for (var i = 0; i < r.Columns.Count; i++)
                    {
                        var text = i == 0 && !Num(0) ? T(h, "Grand total", "الإجمالي العام") : Cell(r.Totals[i], r.Columns[i].Type, h.Lang);
                        var cell = table.Cell().ShowEntire().Background("#dbe4ee").BorderTop(1).BorderColor("#0f2030").PaddingVertical(5).PaddingHorizontal(4);
                        (Num(i) ? cell.AlignRight() : cell).Text(text).Bold();
                    }
            });

            page.Footer().PaddingTop(6).BorderTop(0.5f).BorderColor("#d1d5db").Row(row =>
            {
                row.RelativeItem().Text(t =>
                {
                    t.Span($"{T(h, "Generated", "أُعدّ")} {h.GeneratedLocal:yyyy-MM-dd HH:mm} · {h.Zone}{(h.GeneratedBy is null ? "" : $" · {h.GeneratedBy}")}{(h.RunId is { } rid ? $" · #{rid}" : "")}")
                        .FontSize(7.5f).FontColor("#6b7280");
                });
                row.RelativeItem().AlignCenter().Text(t =>
                {
                    t.Span(T(h, "Page ", "صفحة ")).FontSize(7.5f).FontColor("#6b7280");
                    t.CurrentPageNumber().FontSize(7.5f).FontColor("#6b7280");
                    t.Span(T(h, " of ", " من ")).FontSize(7.5f).FontColor("#6b7280");
                    t.TotalPages().FontSize(7.5f).FontColor("#6b7280");
                });
                row.RelativeItem().AlignRight().Text(t =>
                {
                    t.Span("Powered by ").FontSize(7.5f).FontColor("#6b7280");
                    t.Span("Nazad").FontSize(7.5f).Bold().FontColor("#0f2030");
                });
            });
        })).GeneratePdf();
    }

    public static byte[] Excel(ReportHeader h, ReportResult r)
    {
        using var wb = new XLWorkbook();
        var title = new string(h.Title.Where(ch => !"[]:*?/\\".Contains(ch)).ToArray());
        var ws = wb.Worksheets.Add(title.Length > 31 ? title[..31] : title.Length == 0 ? "Report" : title);
        if (h.Lang == "ar") ws.RightToLeft = true;
        var cols = r.Columns.Count;
        ws.Cell(1, 1).Value = h.Business; ws.Range(1, 1, 1, Math.Max(cols, 1)).Merge().Style.Font.SetBold().Font.SetFontSize(14);
        ws.Cell(2, 1).Value = h.Title; ws.Range(2, 1, 2, Math.Max(cols, 1)).Merge().Style.Font.SetBold().Font.SetFontSize(12);
        ws.Range(3, 1, 3, Math.Max(cols, 1)).Merge();
        ws.Cell(3, 1).Value = $"{T(h, "Scope", "النطاق")}: {h.Branch}{(h.Filters is null ? "" : " · " + h.Filters)} · {T(h, "Period", "الفترة")}: {h.Period}";
        ws.Cell(4, 1).Value = $"{T(h, "Generated", "أُعدّ في")}: {h.GeneratedLocal:yyyy-MM-dd HH:mm} · {h.Zone}{(h.GeneratedBy is null ? "" : $" · {h.GeneratedBy}")}{(h.RunId is { } rid ? $" · {T(h, "Run", "التشغيل")} #{rid}" : "")} · {r.RowCount} {(r.RowCount == 1 ? T(h, "row", "صف") : T(h, "rows", "صفوف"))} · Powered by Nazad";
        ws.Range(4, 1, 4, Math.Max(cols, 1)).Merge().Style.Font.SetFontColor(XLColor.Gray);
        const int head = 6;
        for (var i = 0; i < cols; i++)
        {
            var c = r.Columns[i];
            var cell = ws.Cell(head, i + 1);
            cell.Value = c.Type == "money" ? $"{c.Label} (SAR)" : c.Label;
            cell.Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(XLColor.FromHtml("#0f2030"))
                .Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Center);
            if (c.Type is "money" or "number") cell.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
        }
        var line = head + 1;
        void Write(object?[] cells, bool bold, string? groupLabel, XLColor? fill)
        {
            for (var i = 0; i < cols; i++)
            {
                var cell = ws.Cell(line, i + 1);
                var v = cells[i];
                var type = r.Columns[i].Type;
                if (groupLabel is not null && i == 0 && type is not ("money" or "number")) cell.Value = groupLabel;
                else switch (v)
                {
                    case null: break;
                    case long hh when type == "money": cell.Value = hh / 100m; cell.Style.NumberFormat.Format = "#,##0.00"; break;
                    case decimal dm when type == "money": cell.Value = dm / 100m; cell.Style.NumberFormat.Format = "#,##0.00"; break;
                    case string sn when BusinessNo(r.Columns[i].Key, sn) is { } no: cell.Value = no; cell.Style.NumberFormat.Format = "0"; break;
                    case decimal d: cell.Value = d; cell.Style.NumberFormat.Format = d % 1 == 0 ? "#,##0" : "#,##0.##"; break;
                    case DateOnly dd: cell.Value = dd.ToDateTime(TimeOnly.MinValue); cell.Style.DateFormat.Format = "yyyy-mm-dd"; break;
                    case DateTime t: cell.Value = t; cell.Style.DateFormat.Format = "yyyy-mm-dd hh:mm"; break;
                    case bool b: cell.Value = b ? T(h, "Yes", "نعم") : T(h, "No", "لا"); break;
                    default: cell.Value = ReportEngine.Display(v); break;
                }
                if (bold) cell.Style.Font.SetBold();
                if (fill is not null) cell.Style.Fill.SetBackgroundColor(fill);
            }
            line++;
        }
        foreach (var row in r.Rows)
            Write(row.Cells, row.Kind == "subtotal", row.Kind == "subtotal" ? $"{T(h, "Subtotal", "المجموع الفرعي")} · {row.Group}" : null,
                row.Kind == "subtotal" ? XLColor.FromHtml("#eef2f7") : null);
        if (r.Totals is not null) Write(r.Totals, true, T(h, "Grand total", "الإجمالي العام"), XLColor.FromHtml("#dbe4ee"));
        if (r.Rows.Count == 0)
        {
            ws.Cell(line, 1).Value = T(h, "No records for the selected scope.", "لا توجد سجلات ضمن النطاق المحدد.");
            ws.Range(line, 1, line, Math.Max(cols, 1)).Merge().Style.Font.SetItalic();
        }
        /* NREP-09: sorting or filtering must never pull the grand total (or subtotals) in among the records: the filter
           covers data rows only, and with subtotals the clean records are on their own Data sheet. */
        var hasSub = r.Rows.Any(x => x.Kind == "subtotal");
        var lastData = head + r.Rows.Count;
        if (!hasSub && r.Rows.Count > 0) ws.Range(head, 1, lastData, cols).SetAutoFilter();
        ws.SheetView.FreezeRows(head);
        for (var i = 1; i <= cols; i++)
        {
            ws.Column(i).AdjustToContents(head, line);
            ws.Column(i).Width = Math.Clamp(ws.Column(i).Width + 2, 10, 48);
        }
        /* The same records with no styling, totals or subtotals: one row per record, real numbers, for sorting,
           pivots and other tools. */
        var data = wb.Worksheets.Add(h.Lang == "ar" ? "البيانات" : "Data");
        if (h.Lang == "ar") data.RightToLeft = true;
        for (var i = 0; i < cols; i++) data.Cell(1, i + 1).Value = r.Columns[i].Type == "money" ? $"{r.Columns[i].Label} (SAR)" : r.Columns[i].Label;
        data.Row(1).Style.Font.SetBold();
        var dl = 2;
        foreach (var row in r.Rows.Where(x => x.Kind == "data"))
        {
            for (var i = 0; i < cols; i++)
            {
                var c = data.Cell(dl, i + 1);
                switch (row.Cells[i])
                {
                    case null: break;
                    case long hh when r.Columns[i].Type == "money": c.Value = hh / 100m; c.Style.NumberFormat.Format = "0.00"; break;
                    case decimal dm when r.Columns[i].Type == "money": c.Value = dm / 100m; c.Style.NumberFormat.Format = "0.00"; break;
                    case string sn when BusinessNo(r.Columns[i].Key, sn) is { } no: c.Value = no; break;
                    case decimal d: c.Value = d; break;
                    case DateOnly dd: c.Value = dd.ToDateTime(TimeOnly.MinValue); c.Style.DateFormat.Format = "yyyy-mm-dd"; break;
                    case DateTime t: c.Value = t; c.Style.DateFormat.Format = "yyyy-mm-dd hh:mm"; break;
                    case bool b: c.Value = b; break;
                    default: c.Value = ReportEngine.Display(row.Cells[i]); break;
                }
            }
            dl++;
        }
        if (dl > 2) data.Range(1, 1, dl - 1, Math.Max(cols, 1)).SetAutoFilter();
        data.SheetView.FreezeRows(1);
        data.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    /// <summary>The records as CSV (UTF-8 with BOM so Excel reads Arabic): a parameters line, headings, one line per record.</summary>
    /// <summary>Invoice, credit note and other business numbers are numbers in Excel (sortable, no green "number stored as text" flags).</summary>
    private static long? BusinessNo(string key, string value) =>
        key.EndsWith("_no", StringComparison.Ordinal) && value.Length is > 0 and < 16 && value.All(char.IsAsciiDigit)
            ? long.Parse(value, CultureInfo.InvariantCulture) : null;

    private const string Quote = "\u0022";
    private static readonly char[] CsvSpecial = [',', '\u0022', '\n', '\r'];

    public static byte[] Csv(ReportHeader h, ReportResult r)
    {
        static string Q(string v) => v.IndexOfAny(CsvSpecial) >= 0 ? Quote + v.Replace(Quote, Quote + Quote) + Quote : v;
        var sb = new System.Text.StringBuilder();
        sb.Append("# ").Append(Q($"{h.Title} · {h.Branch}{(h.Filters is null ? "" : " · " + h.Filters)} · {h.Period} · {h.GeneratedLocal:yyyy-MM-dd HH:mm} {h.Zone}{(h.RunId is { } id ? " · run " + id : "")}")).Append('\n');
        sb.AppendJoin(',', r.Columns.Select(c => Q(c.Type == "money" ? c.Label + " (SAR)" : c.Label))).Append('\n');
        foreach (var row in r.Rows.Where(x => x.Kind == "data"))
            sb.AppendJoin(',', row.Cells.Select((v, i) => Q(v switch
            {
                null => "",
                long hh when r.Columns[i].Type == "money" => (hh / 100m).ToString("0.00", CultureInfo.InvariantCulture),
                decimal dm when r.Columns[i].Type == "money" => (dm / 100m).ToString("0.00", CultureInfo.InvariantCulture),
                bool b => b ? "true" : "false",
                decimal n => n.ToString("0.####", CultureInfo.InvariantCulture),
                double n => n.ToString("0.####", CultureInfo.InvariantCulture),
                _ => ReportEngine.Display(v),
            }))).Append('\n');
        return [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(sb.ToString())];
    }
}
