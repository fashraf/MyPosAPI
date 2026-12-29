using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Data;
using SqlKata;
using SqlKata.Execution;

namespace PosApi.Features.Reports.Engine;

/// <summary>What a run reads with: the client's database, the period (UTC), the branches the user may see, the language.</summary>
public sealed class SourceContext
{
    public required IDb Db { get; init; }
    public required DbConnection Conn { get; init; }
    public required DateTime FromUtc { get; init; }
    public required DateTime ToUtc { get; init; }
    /// <summary>Branches to include; null = every branch.</summary>
    public IReadOnlySet<long>? Branches { get; init; }
    public string Lang { get; init; } = "en";
    public CancellationToken Ct { get; init; }

    public QueryFactory Q => Db.Query(Conn);
    public Query Scope(Query q, string column = "branch_id") => Branches is null ? q : q.WhereIn(column, Branches.ToArray());
}

/// <summary>An approved data source: its fields (the only names a report may use) and how its rows are loaded.</summary>
public sealed class DataSource(string key, string en, string ar, string permission, bool dated, FieldDef[] fields,
    Func<SourceContext, Task<List<Dictionary<string, object?>>>> load)
{
    public string Key { get; } = key;
    public string En { get; } = en;
    public string Ar { get; } = ar;
    /// <summary>Needed on top of reports.view (e.g. customers.view for the customer list).</summary>
    public string Permission { get; } = permission;
    /// <summary>Has a period (date range) to choose.</summary>
    public bool Dated { get; } = dated;
    public IReadOnlyList<FieldDef> Fields { get; } = fields;
    private readonly Dictionary<string, FieldDef> _byKey = fields.ToDictionary(f => f.Key);
    public FieldDef? Field(string key) => _byKey.GetValueOrDefault(key);
    public Task<List<Dictionary<string, object?>>> LoadAsync(SourceContext ctx) => load(ctx);
}

/// <summary>Every data source a report can use. Add a source here (fields + loader); nothing else needs SQL.</summary>
public static class DataSources
{
    /* Saudi time: dates and hours in reports are the business's local day. */
    private static readonly TimeZoneInfo Riyadh = Tz.Find("Asia/Riyadh");
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), Riyadh);
    public const int SourceLimit = 200_000;

    private static FieldDef T(string k, string en, string ar) => new(k, en, ar, FieldType.Text);
    private static FieldDef N(string k, string en, string ar) => new(k, en, ar, FieldType.Number);
    private static FieldDef M(string k, string en, string ar) => new(k, en, ar, FieldType.Money);
    private static FieldDef D(string k, string en, string ar) => new(k, en, ar, FieldType.Date);
    private static FieldDef DT(string k, string en, string ar) => new(k, en, ar, FieldType.DateTime);
    private static FieldDef B(string k, string en, string ar) => new(k, en, ar, FieldType.Bool);
    private static FieldDef OT() => new("order_type", "Order type", "نوع الطلب", FieldType.Text, OrderTypeOnly: true);

    private static string L(SourceContext c, string en, string ar) => c.Lang == "ar" ? ar : en;
    private static string? S(IDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) ? v as string : null;
    private static long H(IDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v is not null ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : 0;
    private static decimal Dec(IDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v is not null ? Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0;
    private static DateTime? U(IDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) && v is DateTime d ? d : null;

    public static string OrderType(SourceContext c, string? t) => t switch
    {
        "dine_in" => L(c, "Dine-in", "محلي"), "takeaway" => L(c, "Takeaway", "سفري"), "delivery" => L(c, "Delivery", "توصيل"), null or "" => "", _ => t,
    };
    public static string Method(SourceContext c, string? m) => m switch
    {
        "cash" => L(c, "Cash", "نقدي"), "card" => L(c, "Card", "بطاقة"), "credit" => L(c, "Credit", "آجل"), "mada" => L(c, "Mada", "مدى"),
        "stc_pay" => "STC Pay", "bank" => L(c, "Bank transfer", "تحويل بنكي"), null or "" => "", _ => m,
    };
    public static string Status(SourceContext c, string? s) => s switch
    {
        "completed" => L(c, "Completed", "مكتمل"), "voided" => L(c, "Voided", "ملغى"), "returned" => L(c, "Returned", "مرتجع"),
        "partially_returned" => L(c, "Partly returned", "مرتجع جزئياً"), "open" => L(c, "Open", "مفتوح"), "closed" => L(c, "Closed", "مغلق"),
        "active" => L(c, "Active", "نشط"), "inactive" => L(c, "Inactive", "غير نشط"), null => "", _ => s,
    };
    private static readonly string[] DaysEn = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] DaysAr = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];

    /* ------------------------------------------------------------------ shared lookups */

    private static async Task<Dictionary<long, string>> BranchesAsync(SourceContext c)
    {
        var rows = (await c.Q.Query("core.branch").Select("branch_id", "name_en", "name_ar").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>();
        return rows.ToDictionary(r => Convert.ToInt64(r["branch_id"], CultureInfo.InvariantCulture), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
    }

    /// <summary>Customers live in the server store (salesExtras.customers) in hybrid mode.</summary>
    private static async Task<List<JsonObject>> CustomersAsync(SourceContext c)
    {
        try
        {
            var json = (await c.Q.Query("core.tenant_store").Where("slice_name", "salesExtras").Select("data_json").GetAsync<string?>(cancellationToken: c.Ct)).FirstOrDefault();
            if (json is null || JsonNode.Parse(json)?["customers"] is not JsonArray arr) return [];
            return arr.OfType<JsonObject>().ToList();
        }
        catch (DbException) { return []; }
    }

    private static string? J(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static long JH(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<decimal>(out var d) ? (long)d : 0;
    private static string CustomerName(SourceContext c, JsonObject o) => (c.Lang == "ar" ? J(o, "nameAr") : J(o, "nameEn")) is { Length: > 0 } n ? n : J(o, "nameAr") ?? J(o, "nameEn") ?? "";

    private static async Task<Dictionary<string, string>> CustomerNamesAsync(SourceContext c) =>
        (await CustomersAsync(c)).Where(o => J(o, "id") is not null).GroupBy(o => J(o, "id")!).ToDictionary(g => g.Key, g => CustomerName(c, g.First()));

    /// <summary>Sales in the period (and branches), with what reports need from each.</summary>
    private sealed record SaleRow(long SaleId, long Invoice, int OrderNo, long? SessionId, long BranchId, string Status, string? OrderType, string? CustomerId,
        string Cashier, long? CashierId, string? ServedBy, decimal Items, long Subtotal, long Discount, long Tax, long Total, DateTime SoldUtc,
        string? VoidReason, string? VoidedBy, DateTime? VoidedUtc);

    private static async Task<List<SaleRow>> SalesAsync(SourceContext c, bool withDocument)
    {
        var q = c.Scope(c.Q.Query("sales.sale").Where("sold_at_utc", ">=", c.FromUtc).Where("sold_at_utc", "<", c.ToUtc))
            .Select("sale_id", "invoice_no", "order_no", "session_id", "branch_id", "status", "order_type", "customer_id", "cashier_name", "created_by_id",
                "item_count", "subtotal_h", "discount_h", "tax_h", "total_h", "sold_at_utc", "void_reason", "voided_by", "voided_at_utc")
            .OrderBy("sold_at_utc").Limit(SourceLimit);
        if (withDocument) q = q.Select("document_json");
        var rows = (await q.GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>();
        return rows.Select(r =>
        {
            string? served = null;
            if (withDocument && S(r, "document_json") is { Length: > 0 } doc && doc.Contains("servedByName", StringComparison.Ordinal))
                try { using var d = JsonDocument.Parse(doc); if (d.RootElement.TryGetProperty("servedByName", out var p) && p.ValueKind == JsonValueKind.String) served = p.GetString(); }
                catch (JsonException) { }
            return new SaleRow(H(r, "sale_id"), H(r, "invoice_no"), (int)H(r, "order_no"), r["session_id"] is null ? null : H(r, "session_id"), H(r, "branch_id"),
                S(r, "status") ?? "completed", S(r, "order_type"), S(r, "customer_id"), S(r, "cashier_name") ?? "", r["created_by_id"] is null ? null : H(r, "created_by_id"),
                served, Dec(r, "item_count"), H(r, "subtotal_h"), H(r, "discount_h"), H(r, "tax_h"), H(r, "total_h"), U(r, "sold_at_utc")!.Value,
                S(r, "void_reason"), S(r, "voided_by"), U(r, "voided_at_utc"));
        }).ToList();
    }

    private static async Task<List<IDictionary<string, object?>>> InChunksAsync(SourceContext c, string table, string key, IEnumerable<long> ids, params string[] columns)
    {
        var all = new List<IDictionary<string, object?>>();
        foreach (var chunk in ids.Distinct().Chunk(2000))
            all.AddRange((await c.Q.Query(table).WhereIn(key, chunk).Select(columns).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>());
        return all;
    }

    private static Dictionary<string, object?> SaleBase(SourceContext c, SaleRow s, Dictionary<long, string> branches)
    {
        var local = Local(s.SoldUtc);
        return new()
        {
            ["invoice_no"] = s.Invoice.ToString(CultureInfo.InvariantCulture), ["order_no"] = (decimal)s.OrderNo, ["sold_at"] = local, ["date"] = DateOnly.FromDateTime(local),
            ["hour"] = (decimal)local.Hour, ["weekday"] = c.Lang == "ar" ? DaysAr[(int)local.DayOfWeek] : DaysEn[(int)local.DayOfWeek],
            ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            ["branch"] = branches.GetValueOrDefault(s.BranchId, s.BranchId.ToString(CultureInfo.InvariantCulture)), ["cashier"] = s.Cashier,
            ["order_type"] = OrderType(c, s.OrderType), ["status"] = Status(c, s.Status), ["voided"] = s.Status == "voided",
        };
    }

    /* ------------------------------------------------------------------ the sources */

    public static readonly DataSource Sales = new("sales", "Sales", "المبيعات", "sales.view", true,
    [
        T("invoice_no", "Invoice", "الفاتورة"), N("order_no", "Order no.", "رقم الطلب"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"),
        N("hour", "Hour", "الساعة"), T("weekday", "Day of week", "اليوم"), T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"),
        T("served_by", "Served by", "قدّم الخدمة"), T("customer", "Customer", "العميل"), OT(), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"), N("items", "Items", "عدد الأصناف"),
        M("subtotal", "Subtotal", "المجموع قبل الضريبة"), M("discount", "Discount", "الخصم"), M("tax", "VAT", "الضريبة"), M("total", "Total", "الإجمالي"),
        M("cash", "Paid in cash", "نقداً"), M("card", "Paid by card", "بالبطاقة"), M("credit", "On credit", "آجل"), T("payment_methods", "Payment methods", "طرق الدفع"),
        T("void_reason", "Void reason", "سبب الإلغاء"), T("voided_by", "Voided by", "ألغاه"), DT("voided_at", "Voided at", "وقت الإلغاء"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var customers = await CustomerNamesAsync(c);
        var sales = await SalesAsync(c, withDocument: true);
        var pays = (await InChunksAsync(c, "sales.sale_payment", "sale_id", sales.Select(s => s.SaleId), "sale_id", "method", "amount_h"))
            .GroupBy(p => H(p, "sale_id")).ToDictionary(g => g.Key, g => g.ToList());
        return sales.Select(s =>
        {
            var row = SaleBase(c, s, branches);
            var p = pays.GetValueOrDefault(s.SaleId, []);
            long By(string m) => p.Where(x => S(x, "method") == m).Sum(x => H(x, "amount_h"));
            row["served_by"] = s.ServedBy ?? ""; row["customer"] = s.CustomerId is null ? "" : customers.GetValueOrDefault(s.CustomerId, "");
            row["items"] = s.Items; row["subtotal"] = s.Subtotal; row["discount"] = s.Discount; row["tax"] = s.Tax; row["total"] = s.Total;
            row["cash"] = By("cash"); row["card"] = By("card"); row["credit"] = By("credit");
            row["payment_methods"] = string.Join(", ", p.Select(x => Method(c, S(x, "method"))).Distinct());
            row["void_reason"] = s.VoidReason ?? ""; row["voided_by"] = s.VoidedBy ?? ""; row["voided_at"] = s.VoidedUtc is { } v ? Local(v) : null;
            return row;
        }).ToList();
    });

    public static readonly DataSource SaleLines = new("sale_lines", "Products sold", "الأصناف المباعة", "sales.view", true,
    [
        T("invoice_no", "Invoice", "الفاتورة"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), N("hour", "Hour", "الساعة"),
        T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"), OT(), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"),
        T("item", "Product or service", "الصنف"), T("category", "Category", "الفئة"), T("sku", "SKU", "رمز الصنف"), T("options", "Options", "الإضافات"),
        N("quantity", "Quantity", "الكمية"), M("unit_price", "Unit price", "سعر الوحدة"), M("discount", "Discount", "الخصم"), M("total", "Line total", "إجمالي السطر"),
        M("cost", "Cost", "التكلفة"), M("profit", "Gross profit", "الربح الإجمالي"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var sales = (await SalesAsync(c, withDocument: false)).ToDictionary(s => s.SaleId);
        var lines = await InChunksAsync(c, "sales.sale_line", "sale_id", sales.Keys, "sale_id", "item_id", "name_ar", "name_en", "quantity", "unit_price_h", "unit_cost_h",
            "discount_h", "line_total_h", "options_text");
        var items = (await InChunksAsync(c, "core.catalog_item", "item_id", lines.Where(l => l["item_id"] is not null).Select(l => H(l, "item_id")), "item_id", "sku", "category_id"))
            .ToDictionary(r => H(r, "item_id"));
        var cats = (await c.Q.Query("core.category").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => H(r, "category_id"), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
        return lines.Select(l =>
        {
            var s = sales[H(l, "sale_id")];
            var row = SaleBase(c, s, branches);
            var item = l["item_id"] is null ? null : items.GetValueOrDefault(H(l, "item_id"));
            var qty = Dec(l, "quantity");
            var cost = (long)Math.Round(H(l, "unit_cost_h") * qty);
            row["item"] = (c.Lang == "ar" ? S(l, "name_ar") : S(l, "name_en")) ?? S(l, "name_en") ?? "";
            row["category"] = item is not null && item["category_id"] is not null ? cats.GetValueOrDefault(H(item, "category_id"), "") : "";
            row["sku"] = item is null ? "" : S(item, "sku") ?? ""; row["options"] = S(l, "options_text") ?? "";
            row["quantity"] = qty; row["unit_price"] = H(l, "unit_price_h"); row["discount"] = H(l, "discount_h"); row["total"] = H(l, "line_total_h");
            row["cost"] = cost; row["profit"] = H(l, "line_total_h") - cost;
            return row;
        }).ToList();
    });

    public static readonly DataSource Payments = new("payments", "Payments", "المدفوعات", "sales.view", true,
    [
        T("invoice_no", "Invoice", "الفاتورة"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), T("month", "Month", "الشهر"),
        T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"), T("method", "Payment method", "طريقة الدفع"),
        M("amount", "Amount", "المبلغ"), T("reference", "Reference", "المرجع"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var sales = (await SalesAsync(c, withDocument: false)).ToDictionary(s => s.SaleId);
        var pays = await InChunksAsync(c, "sales.sale_payment", "sale_id", sales.Keys, "sale_id", "method", "amount_h", "reference");
        return pays.Select(p =>
        {
            var row = SaleBase(c, sales[H(p, "sale_id")], branches);
            row["method"] = Method(c, S(p, "method")); row["amount"] = H(p, "amount_h"); row["reference"] = S(p, "reference") ?? "";
            return row;
        }).ToList();
    });

    public static readonly DataSource Refunds = new("refunds", "Refunds (credit notes)", "المرتجعات (إشعارات دائنة)", "sales.view", true,
    [
        T("note_no", "Credit note", "الإشعار الدائن"), T("invoice_no", "Invoice", "الفاتورة"), DT("issued_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"),
        T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("method", "Refunded as", "طريقة الاسترداد"), M("subtotal", "Subtotal", "المجموع قبل الضريبة"),
        M("tax", "VAT", "الضريبة"), M("total", "Total refunded", "إجمالي المسترد"), T("reason", "Reason", "السبب"), T("issued_by", "Issued by", "أصدره"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var notes = (await c.Scope(c.Q.Query("sales.credit_note").Where("issued_at_utc", ">=", c.FromUtc).Where("issued_at_utc", "<", c.ToUtc))
            .OrderBy("issued_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var invoices = (await InChunksAsync(c, "sales.sale", "sale_id", notes.Select(n => H(n, "sale_id")), "sale_id", "invoice_no")).ToDictionary(r => H(r, "sale_id"), r => H(r, "invoice_no"));
        return notes.Select(n =>
        {
            var local = Local(U(n, "issued_at_utc")!.Value);
            return new Dictionary<string, object?>
            {
                ["note_no"] = H(n, "note_no").ToString(CultureInfo.InvariantCulture),
                ["invoice_no"] = invoices.TryGetValue(H(n, "sale_id"), out var inv) ? inv.ToString(CultureInfo.InvariantCulture) : "",
                ["issued_at"] = local, ["date"] = DateOnly.FromDateTime(local), ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["branch"] = branches.GetValueOrDefault(H(n, "branch_id"), ""), ["method"] = Method(c, S(n, "refund_method")),
                ["subtotal"] = H(n, "subtotal_h"), ["tax"] = H(n, "tax_h"), ["total"] = H(n, "total_h"), ["reason"] = S(n, "reason") ?? "", ["issued_by"] = S(n, "issued_by") ?? "",
            };
        }).ToList();
    });

    public static readonly DataSource Products = new("products", "Products and services", "الأصناف والخدمات", "products.view", true,
    [
        T("item", "Product or service", "الصنف"), T("sku", "SKU", "رمز الصنف"), T("barcode", "Barcode", "الباركود"), T("category", "Category", "الفئة"),
        T("kind", "Kind", "النوع"), T("status", "Status", "الحالة"), B("active", "Active", "نشط"), M("price", "Price", "السعر"), M("cost", "Cost", "التكلفة"), M("margin", "Margin", "الهامش"),
        N("margin_pct", "Margin %", "نسبة الهامش"), B("tracked", "Stock tracked", "يتتبع المخزون"), N("stock", "In stock", "المخزون"), N("min_stock", "Minimum stock", "الحد الأدنى"),
        B("low_stock", "Low stock", "مخزون منخفض"), M("stock_value", "Stock value (cost)", "قيمة المخزون"), T("unit", "Unit", "الوحدة"),
        N("qty_sold", "Sold in period", "المباع في الفترة"), M("revenue", "Revenue in period", "الإيراد في الفترة"),
    ], async c =>
    {
        var items = (await c.Q.Query("core.catalog_item").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var cats = (await c.Q.Query("core.category").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => H(r, "category_id"), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
        var sales = (await SalesAsync(c, withDocument: false)).Where(s => s.Status != "voided").Select(s => s.SaleId).ToList();
        var sold = (await InChunksAsync(c, "sales.sale_line", "sale_id", sales, "item_id", "quantity", "line_total_h"))
            .Where(l => l["item_id"] is not null).GroupBy(l => H(l, "item_id"))
            .ToDictionary(g => g.Key, g => (Qty: g.Sum(l => Dec(l, "quantity")), Rev: g.Sum(l => H(l, "line_total_h"))));
        return items.Select(i =>
        {
            var price = H(i, "price_h"); var cost = H(i, "cost_h"); var stock = Dec(i, "stock_quantity"); var min = Dec(i, "min_stock_level");
            var tracked = i["track_inventory"] is true;
            var s = sold.GetValueOrDefault(H(i, "item_id"));
            return new Dictionary<string, object?>
            {
                ["item"] = (c.Lang == "ar" ? S(i, "name_ar") : S(i, "name_en")) ?? S(i, "name_en") ?? "", ["sku"] = S(i, "sku") ?? "", ["barcode"] = S(i, "barcode") ?? "",
                ["category"] = i["category_id"] is null ? "" : cats.GetValueOrDefault(H(i, "category_id"), ""), ["kind"] = S(i, "kind") ?? "",
                ["status"] = Status(c, S(i, "status")), ["active"] = S(i, "status") is null or "active", ["price"] = price, ["cost"] = cost, ["margin"] = price - cost,
                ["margin_pct"] = price > 0 ? Math.Round((price - cost) * 100m / price, 1) : 0m, ["tracked"] = tracked,
                ["stock"] = tracked ? stock : null, ["min_stock"] = tracked ? min : null, ["low_stock"] = tracked && stock <= min,
                ["stock_value"] = tracked ? (long)Math.Round(stock * cost) : null, ["unit"] = S(i, "unit") ?? "",
                ["qty_sold"] = s.Qty, ["revenue"] = s.Rev,
            };
        }).ToList();
    });

    public static readonly DataSource Customers = new("customers", "Customers", "العملاء", "customers.view", true,
    [
        T("customer", "Customer", "العميل"), T("phone", "Mobile", "الجوال"), T("email", "Email", "البريد الإلكتروني"), T("vat_number", "VAT number", "الرقم الضريبي"),
        T("status", "Status", "الحالة"), M("credit_limit", "Credit limit", "حد الائتمان"), N("orders", "Orders in period", "الطلبات في الفترة"),
        M("spent", "Spent in period", "المشتريات في الفترة"), M("avg_ticket", "Average order", "متوسط الطلب"), DT("last_visit", "Last visit", "آخر زيارة"),
        D("since", "Customer since", "عميل منذ"),
    ], async c =>
    {
        var sales = (await SalesAsync(c, withDocument: false)).Where(s => s.Status != "voided" && s.CustomerId is not null)
            .GroupBy(s => s.CustomerId!).ToDictionary(g => g.Key, g => (Count: g.Count(), Total: g.Sum(s => s.Total), Last: g.Max(s => s.SoldUtc)));
        return (await CustomersAsync(c)).Select(o =>
        {
            var id = J(o, "id") ?? "";
            var s = sales.GetValueOrDefault(id);
            DateOnly? since = DateTime.TryParse(J(o, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? DateOnly.FromDateTime(Local(d)) : null;
            return new Dictionary<string, object?>
            {
                ["customer"] = CustomerName(c, o), ["phone"] = J(o, "phone") ?? "", ["email"] = J(o, "email") ?? "", ["vat_number"] = J(o, "vatNumber") ?? "",
                ["status"] = Status(c, J(o, "status") ?? "active"), ["credit_limit"] = JH(o, "creditLimitH"), ["orders"] = (decimal)s.Count, ["spent"] = s.Total,
                ["avg_ticket"] = s.Count > 0 ? s.Total / s.Count : 0L, ["last_visit"] = s.Count > 0 ? Local(s.Last) : null, ["since"] = since,
            };
        }).ToList();
    });

    public static readonly DataSource Employees = new("employees", "Employees and performance", "الموظفون والأداء", "users.view", true,
    [
        T("employee", "Employee", "الموظف"), T("employee_no", "Employee no.", "الرقم الوظيفي"), T("username", "Username", "اسم المستخدم"), T("role", "Role", "الدور"),
        T("status", "Status", "الحالة"), DT("last_login", "Last sign-in", "آخر دخول"), N("orders", "Orders taken", "الطلبات المسجلة"),
        M("sales", "Sales taken", "المبيعات المسجلة"), M("avg_ticket", "Average order", "متوسط الطلب"), M("discounts", "Discounts given", "الخصومات الممنوحة"),
        N("voids", "Voided orders", "الطلبات الملغاة"), N("served", "Orders served", "الطلبات المقدَّمة"), M("served_sales", "Sales served", "مبيعات الخدمة"),
    ], async c =>
    {
        var users = (await c.Q.Query("core.app_user").Select("user_id", "username", "name_en", "name_ar", "role_id", "employee_no", "status", "last_login_at_utc")
            .GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var roles = (await c.Q.Query("core.role").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => S(r, "role_id") ?? "", r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? S(r, "role_id") ?? "");
        var sales = await SalesAsync(c, withDocument: true);
        return users.Select(u =>
        {
            var id = H(u, "user_id");
            var names = new[] { S(u, "name_en"), S(u, "name_ar"), S(u, "username") }.Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var taken = sales.Where(s => s.CashierId == id || (s.CashierId is null && names.Contains(s.Cashier))).ToList();
            var ok = taken.Where(s => s.Status != "voided").ToList();
            var served = sales.Where(s => s.Status != "voided" && s.ServedBy is not null && names.Contains(s.ServedBy)).ToList();
            return new Dictionary<string, object?>
            {
                ["employee"] = (c.Lang == "ar" ? S(u, "name_ar") : S(u, "name_en")) ?? S(u, "name_en") ?? S(u, "username") ?? "",
                ["employee_no"] = u["employee_no"] is null ? "" : H(u, "employee_no").ToString(CultureInfo.InvariantCulture), ["username"] = S(u, "username") ?? "",
                ["role"] = roles.GetValueOrDefault(S(u, "role_id") ?? "", S(u, "role_id") ?? ""), ["status"] = Status(c, S(u, "status")),
                ["last_login"] = U(u, "last_login_at_utc") is { } l ? Local(l) : null, ["orders"] = (decimal)ok.Count, ["sales"] = ok.Sum(s => s.Total),
                ["avg_ticket"] = ok.Count > 0 ? ok.Sum(s => s.Total) / ok.Count : 0L, ["discounts"] = ok.Sum(s => s.Discount),
                ["voids"] = (decimal)taken.Count(s => s.Status == "voided"), ["served"] = (decimal)served.Count, ["served_sales"] = served.Sum(s => s.Total),
            };
        }).ToList();
    });

    public static readonly DataSource Branches = new("branches", "Branch performance", "أداء الفروع", "branches.view", true,
    [
        T("branch", "Branch", "الفرع"), T("code", "Code", "الرمز"), B("active", "Active", "نشط"), N("orders", "Orders", "الطلبات"), M("sales", "Sales", "المبيعات"),
        M("avg_ticket", "Average order", "متوسط الطلب"), M("discounts", "Discounts", "الخصومات"), M("tax", "VAT", "الضريبة"), N("voids", "Voided orders", "الطلبات الملغاة"),
        M("refunds", "Refunds", "المرتجعات"), M("net", "Net after refunds", "الصافي بعد المرتجعات"),
    ], async c =>
    {
        var list = (await c.Scope(c.Q.Query("core.branch")).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var sales = await SalesAsync(c, withDocument: false);
        var refunds = (await c.Scope(c.Q.Query("sales.credit_note").Where("issued_at_utc", ">=", c.FromUtc).Where("issued_at_utc", "<", c.ToUtc))
            .Select("branch_id", "total_h").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .GroupBy(r => H(r, "branch_id")).ToDictionary(g => g.Key, g => g.Sum(r => H(r, "total_h")));
        return list.Select(b =>
        {
            var id = H(b, "branch_id");
            var mine = sales.Where(s => s.BranchId == id).ToList();
            var ok = mine.Where(s => s.Status != "voided").ToList();
            var total = ok.Sum(s => s.Total); var refunded = refunds.GetValueOrDefault(id);
            return new Dictionary<string, object?>
            {
                ["branch"] = (c.Lang == "ar" ? S(b, "name_ar") : S(b, "name_en")) ?? S(b, "name_en") ?? "", ["code"] = S(b, "code") ?? "", ["active"] = b["is_active"] is true,
                ["orders"] = (decimal)ok.Count, ["sales"] = total, ["avg_ticket"] = ok.Count > 0 ? total / ok.Count : 0L, ["discounts"] = ok.Sum(s => s.Discount),
                ["tax"] = ok.Sum(s => s.Tax), ["voids"] = (decimal)mine.Count(s => s.Status == "voided"), ["refunds"] = refunded, ["net"] = total - refunded,
            };
        }).ToList();
    });

    public static readonly DataSource Sessions = new("sessions", "Cashier closing", "إغلاق الكاشير", "shifts.view", true,
    [
        T("session_no", "Day no.", "رقم اليوم"), D("business_date", "Business date", "تاريخ العمل"), T("branch", "Branch", "الفرع"), T("register", "Register", "نقطة البيع"),
        T("status", "Status", "الحالة"), DT("opened_at", "Opened", "الفتح"), T("opened_by", "Opened by", "فتحه"), DT("closed_at", "Closed", "الإغلاق"),
        T("closed_by", "Closed by", "أغلقه"), N("orders", "Orders", "الطلبات"), M("sales", "Sales", "المبيعات"), M("opening", "Opening cash", "النقد الافتتاحي"),
        M("expected", "Expected cash", "النقد المتوقع"), M("counted", "Counted cash", "النقد المعدود"), M("difference", "Difference", "الفرق"),
        B("has_difference", "Cash difference", "فرق نقدي"), T("difference_reason", "Reason for difference", "سبب الفرق"), N("reopened", "Times reopened", "مرات إعادة الفتح"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var sessions = (await c.Scope(c.Q.Query("sales.restaurant_session").Where("opened_at_utc", ">=", c.FromUtc).Where("opened_at_utc", "<", c.ToUtc))
            .OrderBy("opened_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var ids = sessions.Select(s => H(s, "session_id")).ToList();
        var perSession = new Dictionary<long, (int Count, long Total)>();
        foreach (var chunk in ids.Chunk(2000))
            foreach (var r in (await c.Q.Query("sales.sale").WhereIn("session_id", chunk).Where("status", "<>", "voided").Select("session_id", "total_h").GetAsync(cancellationToken: c.Ct))
                .Cast<IDictionary<string, object?>>())
            {
                var k = H(r, "session_id"); var cur = perSession.GetValueOrDefault(k);
                perSession[k] = (cur.Count + 1, cur.Total + H(r, "total_h"));
            }
        return sessions.Select(s =>
        {
            var per = perSession.GetValueOrDefault(H(s, "session_id"));
            var diff = s["discrepancy_h"] is null ? (long?)null : H(s, "discrepancy_h");
            return new Dictionary<string, object?>
            {
                ["session_no"] = H(s, "session_no").ToString(CultureInfo.InvariantCulture),
                ["business_date"] = s["business_date"] switch { DateTime d => DateOnly.FromDateTime(d), DateOnly d => d, _ => null },
                ["branch"] = branches.GetValueOrDefault(H(s, "branch_id"), ""), ["register"] = S(s, "register_id") ?? "", ["status"] = Status(c, S(s, "status")),
                ["opened_at"] = U(s, "opened_at_utc") is { } o ? Local(o) : null, ["opened_by"] = S(s, "opened_by") ?? "",
                ["closed_at"] = U(s, "closed_at_utc") is { } cl ? Local(cl) : null, ["closed_by"] = S(s, "closed_by") ?? "",
                ["orders"] = (decimal)per.Count, ["sales"] = per.Total, ["opening"] = H(s, "opening_balance_h"),
                ["expected"] = s["expected_cash_h"] is null ? null : H(s, "expected_cash_h"), ["counted"] = s["actual_closing_h"] is null ? null : H(s, "actual_closing_h"),
                ["difference"] = diff, ["has_difference"] = diff is not null and not 0, ["difference_reason"] = S(s, "discrepancy_reason") ?? "",
                ["reopened"] = (decimal)H(s, "reopen_count"),
            };
        }).ToList();
    });

    public static readonly DataSource Stock = new("stock_movements", "Stock movements", "حركات المخزون", "inventory.view", true,
    [
        DT("occurred_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), T("month", "Month", "الشهر"), T("item", "Product", "الصنف"),
        T("kind", "Movement", "الحركة"), N("quantity", "Quantity", "الكمية"), N("balance_after", "Balance after", "الرصيد بعد"), M("unit_cost", "Unit cost", "تكلفة الوحدة"),
        M("value", "Value", "القيمة"), T("reference", "Reference", "المرجع"), T("note", "Note", "ملاحظة"), T("actor", "By", "بواسطة"),
    ], async c =>
    {
        var moves = (await c.Q.Query("core.stock_movement").Where("occurred_at_utc", ">=", c.FromUtc).Where("occurred_at_utc", "<", c.ToUtc)
            .OrderBy("occurred_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var items = (await InChunksAsync(c, "core.catalog_item", "item_id", moves.Select(m => H(m, "item_id")), "item_id", "name_en", "name_ar"))
            .ToDictionary(r => H(r, "item_id"), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
        return moves.Select(m =>
        {
            var local = Local(U(m, "occurred_at_utc")!.Value);
            var qty = Dec(m, "quantity");
            return new Dictionary<string, object?>
            {
                ["occurred_at"] = local, ["date"] = DateOnly.FromDateTime(local), ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["item"] = items.GetValueOrDefault(H(m, "item_id"), ""), ["kind"] = S(m, "kind") ?? "", ["quantity"] = qty, ["balance_after"] = Dec(m, "balance_after"),
                ["unit_cost"] = m["unit_cost_h"] is null ? null : H(m, "unit_cost_h"), ["value"] = m["unit_cost_h"] is null ? null : (long)Math.Round(qty * H(m, "unit_cost_h")),
                ["reference"] = S(m, "reference") ?? "", ["note"] = S(m, "note") ?? "", ["actor"] = S(m, "actor") ?? "",
            };
        }).ToList();
    });

    public static readonly IReadOnlyList<DataSource> All = [Sales, SaleLines, Payments, Refunds, Products, Customers, Employees, Branches, Sessions, Stock];
    public static DataSource? Find(string? key) => All.FirstOrDefault(s => s.Key == key);
}

/// <summary>Time zones by name, with fixed offsets for the Gulf when the server has no time zone data.</summary>
public static class Tz
{
    public static readonly string[] Supported = ["Asia/Riyadh", "Asia/Dubai", "Asia/Kuwait", "Asia/Qatar", "Asia/Bahrain", "Asia/Muscat", "Africa/Cairo", "Europe/London", "UTC"];

    public static TimeZoneInfo Find(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            var hours = id switch { "Asia/Dubai" or "Asia/Muscat" => 4, "UTC" or "Europe/London" => 0, "Africa/Cairo" => 2, _ => 3 };
            return TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(hours), id, id);
        }
    }
}
