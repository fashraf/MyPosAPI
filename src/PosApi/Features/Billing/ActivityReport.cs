using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// The client's activity as an Excel workbook (offered when they cancel, and from the subscription page): a summary,
/// sales by month, every invoice, users, items, branches and what they paid Nazad. Arabic and English headings.
/// Built without a library (an .xlsx is a zip of a few XML files); times are Riyadh time.
/// </summary>
public static class ActivityReport
{
    const int MaxRows = 100_000;

    public static async Task<byte[]> BuildAsync(ControlStore control, IDb db, long? tenantId, CancellationToken ct)
    {
        var book = new Workbook();
        var riyadh = (DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc).AddHours(3).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        static decimal Sar(object? h) => h is null ? 0 : Convert.ToInt64(h) / 100m;

        var summary = book.Sheet("Summary · الملخص", ["Item · البند", "Value · القيمة"]);
        if (tenantId is { } tid)
        {
            var j = await Cancellation.JourneyAsync(control, db, tid, ct);
            foreach (var p in j.GetType().GetProperties())
            {
                var v = p.GetValue(j);
                summary.Row(Label(p.Name), p.Name.EndsWith('H') && v is long h ? h / 100m : v is DateTime dt ? riyadh(dt) : v);
            }
        }
        summary.Row("Report made · تاريخ التقرير", riyadh(DateTime.UtcNow));

        await using (var conn = await db.OpenAsync(ct))
        {
            var q = db.Query(conn);
            async Task<List<IDictionary<string, object?>>> Rows(SqlKata.Query query)
            {
                try { return (await query.Limit(MaxRows).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList(); }
                catch (Exception) { return []; }
            }

            var sales = await Rows(q.Query("sales.sale").Select("sale_id", "invoice_no", "order_no", "branch_id", "status", "order_type", "cashier_name", "item_count",
                "subtotal_h", "discount_h", "tax_h", "total_h", "sold_at_utc").OrderBy("sold_at_utc"));
            var pays = (await Rows(q.Query("sales.sale_payment").Select("sale_id", "method", "amount_h")))
                .GroupBy(r => Convert.ToInt64(r["sale_id"])).ToDictionary(g => g.Key, g => string.Join(" + ", g.Select(r => r["method"]).Distinct()));
            var branches = await Rows(q.Query("core.branch").Select("branch_id", "code", "name_en", "name_ar", "is_active", "created_at_utc").OrderBy("branch_id"));
            var branchName = branches.ToDictionary(b => Convert.ToInt64(b["branch_id"]), b => b["name_en"] as string ?? "");

            var month = book.Sheet("Sales by month · المبيعات شهريًا", ["Month · الشهر", "Orders · الطلبات", "Sales SAR · المبيعات", "Tax SAR · الضريبة"]);
            foreach (var g in sales.Where(s => (s["status"] as string) != "voided" && s["sold_at_utc"] is DateTime)
                         .GroupBy(s => DateTime.SpecifyKind((DateTime)s["sold_at_utc"]!, DateTimeKind.Utc).AddHours(3).ToString("yyyy-MM", CultureInfo.InvariantCulture)).OrderBy(g => g.Key))
                month.Row(g.Key, g.Count(), g.Sum(s => Sar(s["total_h"])), g.Sum(s => Sar(s["tax_h"])));

            var inv = book.Sheet("Invoices · الفواتير", ["Invoice · الفاتورة", "Order · الطلب", "Date · التاريخ", "Branch · الفرع", "Cashier · الكاشير", "Type · النوع",
                "Status · الحالة", "Items · الأصناف", "Subtotal · قبل الضريبة", "Discount · الخصم", "Tax · الضريبة", "Total · الإجمالي", "Paid by · طريقة الدفع"]);
            foreach (var s in sales)
                inv.Row(s["invoice_no"], s["order_no"], s["sold_at_utc"] is DateTime d ? riyadh(d) : "", s["branch_id"] is null ? "" : branchName.GetValueOrDefault(Convert.ToInt64(s["branch_id"]), ""),
                    s["cashier_name"], s["order_type"], s["status"], s["item_count"], Sar(s["subtotal_h"]), Sar(s["discount_h"]), Sar(s["tax_h"]), Sar(s["total_h"]),
                    pays.GetValueOrDefault(Convert.ToInt64(s["sale_id"]), ""));

            var users = book.Sheet("Users · المستخدمون", ["Username · اسم المستخدم", "Name · الاسم", "الاسم", "Role · الدور", "Status · الحالة", "Last sign-in · آخر دخول", "Created · أنشئ"]);
            foreach (var u in await Rows(q.Query("core.app_user").Select("username", "name_en", "name_ar", "role_id", "status", "last_login_at_utc", "created_at_utc").OrderBy("user_id")))
                users.Row(u["username"], u["name_en"], u["name_ar"], u["role_id"], u["status"], u["last_login_at_utc"] is DateTime l ? riyadh(l) : "", u["created_at_utc"] is DateTime c ? riyadh(c) : "");

            var items = book.Sheet("Items · الأصناف", ["SKU", "Name · الاسم", "الاسم", "Price SAR · السعر", "Cost SAR · التكلفة", "In stock · المخزون", "Status · الحالة"]);
            foreach (var i in await Rows(q.Query("core.catalog_item").Select("sku", "name_en", "name_ar", "price_h", "cost_h", "stock_quantity", "status").OrderBy("item_id")))
                items.Row(i["sku"], i["name_en"], i["name_ar"], Sar(i["price_h"]), Sar(i["cost_h"]), i["stock_quantity"], i["status"]);

            var br = book.Sheet("Branches · الفروع", ["Code · الرمز", "Name · الاسم", "الاسم", "Active · نشط", "Created · أنشئ"]);
            foreach (var b in branches) br.Row(b["code"], b["name_en"], b["name_ar"], b["is_active"] is true ? "Yes · نعم" : "No · لا", b["created_at_utc"] is DateTime c ? riyadh(c) : "");
        }

        if (tenantId is { } id)
        {
            var pay = book.Sheet("Paid to Nazad · المدفوع لنزاد", ["Receipt · الإيصال", "Plan · الخطة", "Cycle · الدورة", "Amount SAR · المبلغ", "Refunded SAR · المسترد", "Paid at · تاريخ الدفع", "From · من", "To · إلى"]);
            await using var c = await control.OpenAsync(ct);
            foreach (var r in (await control.Query(c).Query("control.billing_invoice").Where("tenant_id", id).Where("status", "paid").OrderBy("paid_at_utc").GetAsync(cancellationToken: ct))
                         .Cast<IDictionary<string, object?>>())
                pay.Row(r.TryGetValue("receipt_no", out var rn) ? rn : null, r["plan_code"], r["cycle"], Sar(r["amount_h"]), Sar(r.TryGetValue("refunded_h", out var rf) ? rf : 0),
                    r["paid_at_utc"] is DateTime p ? riyadh(p) : "", r["period_start_utc"] is DateTime a ? riyadh(a) : "", r["period_end_utc"] is DateTime b ? riyadh(b) : "");
        }
        return book.Save();
    }

    static string Label(string key) => key switch
    {
        "sinceUtc" => "On Nazad since · على نزاد منذ", "days" => "Days · الأيام", "orders" => "Orders · الطلبات", "salesH" => "Sales SAR · المبيعات",
        "averageH" => "Average order SAR · متوسط الطلب", "users" => "Active users · المستخدمون", "branches" => "Branches · الفروع", "items" => "Items · الأصناف",
        "zatcaInvoices" => "ZATCA invoices · فواتير زاتكا", "firstSaleUtc" => "First sale · أول بيع", "lastSaleUtc" => "Last sale · آخر بيع",
        "bestMonth" => "Best month · أفضل شهر", "bestMonthH" => "Best month sales SAR · مبيعات أفضل شهر", "paidToNazadH" => "Paid to Nazad SAR · المدفوع لنزاد", _ => key,
    };

    /* ───────────── a minimal xlsx writer: inline strings, numbers, a bold header row, frozen and filtered ───────────── */

    sealed class Sheet(string name, string[] head)
    {
        public string Name { get; } = name;
        public string[] Head { get; } = head;
        public List<object?[]> Rows { get; } = [];
        public void Row(params object?[] cells) => Rows.Add(cells);
    }

    sealed class Workbook
    {
        readonly List<Sheet> sheets = [];
        public Sheet Sheet(string name, string[] head) { var s = new Sheet(SafeName(name), head); sheets.Add(s); return s; }

        static string SafeName(string n)
        {
            foreach (var ch in new[] { '[', ']', ':', '*', '?', '/', (char)92 }) n = n.Replace(ch, ' ');
            return n.Length > 31 ? n[..31] : n;
        }

        public byte[] Save()
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                void Put(string path, string xml)
                {
                    using var w = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Fastest).Open(), new UTF8Encoding(false));
                    w.Write(xml);
                }
                var types = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
                    + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>"
                    + "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>"
                    + "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
                for (var i = 1; i <= sheets.Count; i++)
                    types.Append($"<Override PartName=\"/xl/worksheets/sheet{i}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                Put("[Content_Types].xml", types.Append("</Types>").ToString());
                Put("_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                    + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
                var wb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" "
                    + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
                var rels = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
                for (var i = 1; i <= sheets.Count; i++)
                {
                    wb.Append($"<sheet name=\"{SecurityElement.Escape(sheets[i - 1].Name)}\" sheetId=\"{i}\" r:id=\"rId{i}\"/>");
                    rels.Append($"<Relationship Id=\"rId{i}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i}.xml\"/>");
                }
                rels.Append($"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
                Put("xl/workbook.xml", wb.Append("</sheets></workbook>").ToString());
                Put("xl/_rels/workbook.xml.rels", rels.Append("</Relationships>").ToString());
                Put("xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
                    + "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"#,##0.00\"/></numFmts>"
                    + "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>"
                    + "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>"
                    + "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFEFF3F8\"/></patternFill></fill></fills>"
                    + "<borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf/></cellStyleXfs>"
                    + "<cellXfs count=\"3\"><xf/><xf fontId=\"1\" fillId=\"2\" applyFont=\"1\" applyFill=\"1\"/><xf numFmtId=\"164\" applyNumberFormat=\"1\"/></cellXfs></styleSheet>");
                for (var i = 1; i <= sheets.Count; i++) Put($"xl/worksheets/sheet{i}.xml", SheetXml(sheets[i - 1]));
            }
            return ms.ToArray();
        }

        static string Col(int i) { var s = ""; i++; while (i > 0) { var m = (i - 1) % 26; s = (char)('A' + m) + s; i = (i - 1) / 26; } return s; }

        static string SheetXml(Sheet s)
        {
            var x = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            x.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
            x.Append("<cols>");
            for (var c = 0; c < s.Head.Length; c++)
            {
                var width = Math.Clamp(Math.Max(s.Head[c].Length, s.Rows.Take(200).Select(r => c < r.Length ? Text(r[c]).Length : 0).DefaultIfEmpty(0).Max()) + 2, 8, 50);
                x.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{width}\" customWidth=\"1\"/>");
            }
            x.Append("</cols><sheetData>");
            void Cells(int row, object?[] cells, bool head)
            {
                x.Append($"<row r=\"{row}\">");
                for (var c = 0; c < cells.Length; c++)
                {
                    var r = Col(c) + row;
                    switch (cells[c])
                    {
                        case null: break;
                        case decimal d when !head: x.Append($"<c r=\"{r}\" s=\"2\"><v>{d.ToString(CultureInfo.InvariantCulture)}</v></c>"); break;
                        case int or long or double or short when !head: x.Append($"<c r=\"{r}\"><v>{Convert.ToString(cells[c], CultureInfo.InvariantCulture)}</v></c>"); break;
                        default:
                            var style = head ? " s=\"1\"" : "";
                            x.Append($"<c r=\"{r}\" t=\"inlineStr\"{style}><is><t xml:space=\"preserve\">{SecurityElement.Escape(Clean(Text(cells[c])))}</t></is></c>");
                            break;
                    }
                }
                x.Append("</row>");
            }
            Cells(1, s.Head, true);
            var n = 2;
            foreach (var row in s.Rows) Cells(n++, row, false);
            x.Append("</sheetData>");
            if (s.Rows.Count > 0) x.Append($"<autoFilter ref=\"A1:{Col(s.Head.Length - 1)}{s.Rows.Count + 1}\"/>");
            return x.Append("</worksheet>").ToString();
        }

        static string Text(object? v) => v switch { null => "", DateTime d => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" };

        /* Characters XML 1.0 cannot hold. */
        static string Clean(string s) => new(s.Where(ch => ch is '\t' or '\n' or '\r' || ch >= ' ').ToArray());
    }
}
