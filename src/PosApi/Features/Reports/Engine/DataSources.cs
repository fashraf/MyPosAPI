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
    /* NREP-01: how each number adds up. */
    private static FieldDef ID(string k, string en, string ar) => new(k, en, ar, FieldType.Number, Kind: FieldKind.Identifier);
    private static FieldDef DIM(string k, string en, string ar) => new(k, en, ar, FieldType.Number, Kind: FieldKind.Dimension);
    private static FieldDef NAM(string k, string en, string ar) => new(k, en, ar, FieldType.Money, Kind: FieldKind.NonAdditive);
    private static FieldDef NAN(string k, string en, string ar) => new(k, en, ar, FieldType.Number, Kind: FieldKind.NonAdditive);
    private static FieldDef SM(string k, string en, string ar) => new(k, en, ar, FieldType.Money, Kind: FieldKind.Strict);
    private static FieldDef RM(string k, string en, string ar, string num, string den) => new(k, en, ar, FieldType.Money, Kind: FieldKind.Ratio, Num: num, Den: den);
    private static FieldDef RP(string k, string en, string ar, string num, string den) => new(k, en, ar, FieldType.Number, Kind: FieldKind.Ratio, Num: num, Den: den, Scale: 100m);
    /// <summary>Halalas as riyals for a ratio's parts (avg_order = total / orders, both kept on every row).</summary>
    private static long Share(long whole, long part, long of) => of == 0 ? 0 : (long)Math.Round((decimal)whole * part / of, MidpointRounding.AwayFromZero);
    public static string Uncategorized(SourceContext c) => L(c, "Uncategorized", "بدون فئة");
    public static string Unassigned(SourceContext c) => L(c, "Unassigned", "غير محدد");
    public static string Kind(SourceContext c, string? k) => k switch
    {
        "product" => L(c, "Product", "منتج"), "service" => L(c, "Service", "خدمة"), "combo" => L(c, "Package", "باقة"), null or "" => "", _ => k,
    };
    public static string MoveKind(SourceContext c, string? k) => k switch
    {
        "sale" => L(c, "Sale", "بيع"), "return" => L(c, "Return", "مرتجع"), "void" => L(c, "Cancelled sale", "إلغاء بيع"), "purchase" => L(c, "Received", "استلام"),
        "adjustment" => L(c, "Adjustment", "تسوية"), "opening" => L(c, "Opening stock", "رصيد افتتاحي"), "count" => L(c, "Stock count", "جرد"),
        "transfer" => L(c, "Transfer", "تحويل"), "waste" => L(c, "Waste", "هالك"), null or "" => "", _ => k,
    };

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
        T("invoice_no", "Invoice", "الفاتورة"), ID("order_no", "Order no.", "رقم الطلب"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"),
        DIM("hour", "Hour", "الساعة"), T("weekday", "Day of week", "اليوم"), T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"),
        T("served_by", "Served by", "قدّم الخدمة"), T("customer", "Customer", "العميل"), OT(), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"), N("items", "Items", "عدد الأصناف"),
        N("orders", "Invoices", "الفواتير"),
        M("subtotal", "Net (excl. VAT)", "الصافي (بدون الضريبة)"), M("discount", "Discount", "الخصم"), M("tax", "VAT", "الضريبة"), M("total", "Total (incl. VAT)", "الإجمالي (شامل الضريبة)"),
        RM("avg_order", "Average order (incl. VAT)", "متوسط الطلب (شامل الضريبة)", "total", "orders"),
        RM("avg_order_net", "Average order (excl. VAT)", "متوسط الطلب (بدون الضريبة)", "subtotal", "orders"),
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
            row["orders"] = 1m; row["avg_order"] = s.Total; row["avg_order_net"] = s.Subtotal;
            row["cash"] = By("cash"); row["card"] = By("card"); row["credit"] = By("credit");
            row["payment_methods"] = string.Join(", ", p.Select(x => Method(c, S(x, "method"))).Distinct());
            row["void_reason"] = s.VoidReason ?? ""; row["voided_by"] = s.VoidedBy ?? ""; row["voided_at"] = s.VoidedUtc is { } v ? Local(v) : null;
            return row;
        }).ToList();
    });

    public static readonly DataSource SaleLines = new("sale_lines", "Products sold", "الأصناف المباعة", "sales.view", true,
    [
        T("invoice_no", "Invoice", "الفاتورة"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), DIM("hour", "Hour", "الساعة"),
        T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"), T("served_by", "Served by", "قدّم الخدمة"), OT(), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"),
        T("item", "Product or service", "الصنف"), T("kind", "Kind", "النوع"), T("category", "Category", "الفئة"), T("sku", "SKU", "رمز الصنف"), T("options", "Options", "الإضافات"),
        N("quantity", "Quantity", "الكمية"), NAM("unit_price", "Unit price", "سعر الوحدة"), M("discount", "Discount", "الخصم"),
        M("total", "Line total (incl. VAT)", "إجمالي السطر (شامل الضريبة)"), M("net", "Net sales (excl. VAT)", "صافي المبيعات (بدون الضريبة)"), M("vat", "VAT", "الضريبة"),
        SM("cost", "Cost", "التكلفة"), B("cost_known", "Cost recorded", "التكلفة مسجلة"), SM("profit", "Gross profit (excl. VAT)", "الربح الإجمالي (بدون الضريبة)"),
        RP("margin_pct", "Gross margin %", "هامش الربح %", "profit", "net"),
        T("bundle", "In bundle", "ضمن الباقة"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var sales = (await SalesAsync(c, withDocument: true)).ToDictionary(s => s.SaleId);
        var lines = await InChunksAsync(c, "sales.sale_line", "sale_id", sales.Keys, "sale_id", "line_no", "item_id", "name_ar", "name_en", "quantity", "unit_price_h", "unit_cost_h",
            "discount_h", "line_total_h", "options_text", "details_json");
        /* R2-03 / K-01: a bundle sold with its parts' shares (allocatedH) is reported as its parts — each service or
           product with its own quantity, share of the line, net, VAT and cost — and never also as the bundle, so nothing
           is counted twice. The bundle's name stays on each part ("In bundle"). Older bundles without shares stay one line. */
        static List<(long ItemId, string En, string Ar, decimal Qty, long Weight, long UnitCost)>? Parts(IDictionary<string, object?> l)
        {
            if (S(l, "details_json") is not { Length: > 0 } json || !json.Contains("allocatedH", StringComparison.Ordinal)) return null;
            try
            {
                if (JsonNode.Parse(json)?["components"] is not JsonArray arr || arr.Count == 0) return null;
                var parts = new List<(long, string, string, decimal, long, long)>();
                foreach (var cmp in arr.OfType<JsonObject>())
                {
                    if (cmp["allocatedH"] is null || !long.TryParse(cmp["itemId"]?.ToString(), out var id)) return null;
                    parts.Add((id, cmp["nameEn"]?.ToString() ?? "", cmp["nameAr"]?.ToString() ?? "", cmp["quantity"]?.GetValue<decimal>() ?? 1m,
                        Math.Max(0, cmp["allocatedH"]!.GetValue<long>()), cmp["unitCostH"]?.GetValue<long>() ?? 0));
                }
                return parts;
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) { return null; }
        }
        var partsOf = lines.ToDictionary(l => (H(l, "sale_id"), H(l, "line_no")), Parts);
        var itemIds = lines.Where(l => l["item_id"] is not null).Select(l => H(l, "item_id"))
            .Concat(partsOf.Values.Where(p => p is not null).SelectMany(p => p!.Select(x => x.ItemId))).Distinct();
        var items = (await InChunksAsync(c, "core.catalog_item", "item_id", itemIds, "item_id", "sku", "category_id", "kind", "cost_h"))
            .ToDictionary(r => H(r, "item_id"));
        /* NREP-02: each line's share of its invoice's net (excl. VAT) and VAT, so profit is never taken on VAT; the invoice's
           own net and VAT are split by line value, and the last line takes the halalas left so lines add up exactly. */
        var shares = new Dictionary<(long, long), (long Net, long Vat)>();
        foreach (var g in lines.GroupBy(l => H(l, "sale_id")))
        {
            var s = sales[g.Key];
            var all = g.OrderBy(l => H(l, "line_no")).ToList();
            var sum = all.Sum(l => H(l, "line_total_h"));
            long netLeft = s.Subtotal, vatLeft = s.Tax;
            for (var i = 0; i < all.Count; i++)
            {
                var last = i == all.Count - 1;
                var net = last ? netLeft : Share(s.Subtotal, H(all[i], "line_total_h"), sum);
                var vat = last ? vatLeft : Share(s.Tax, H(all[i], "line_total_h"), sum);
                netLeft -= net; vatLeft -= vat;
                shares[(g.Key, H(all[i], "line_no"))] = (net, vat);
            }
        }
        var cats = (await c.Q.Query("core.category").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => H(r, "category_id"), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
        static long[] Split(long amount, IReadOnlyList<long> weights)
        {
            var total = weights.Sum();
            var w = total > 0 ? weights : weights.Select(_ => 1L).ToList();
            total = w.Sum();
            var exact = w.Select(x => (decimal)amount * x / total).ToArray();
            var parts = exact.Select(x => (long)Math.Floor(x)).ToArray();
            var left = amount - parts.Sum();
            foreach (var i in exact.Select((x, i) => (Frac: x - Math.Floor(x), i)).OrderByDescending(t => t.Frac).ThenBy(t => t.i).Select(t => t.i))
            { if (left <= 0) break; parts[i]++; left--; }
            return parts;
        }
        IEnumerable<Dictionary<string, object?>> Expand(IDictionary<string, object?> l, Dictionary<string, object?> whole)
        {
            var parts = partsOf[(H(l, "sale_id"), H(l, "line_no"))];
            if (parts is null) { whole["bundle"] = ""; yield return whole; yield break; }
            var weights = parts.Select(p => p.Weight).ToList();
            var totals = Split(H(l, "line_total_h"), weights); var discounts = Split(H(l, "discount_h"), weights);
            var nets = Split((long)whole["net"]!, weights); var vats = Split((long)whole["vat"]!, weights);
            var lineQty = Dec(l, "quantity");
            for (var i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                var item = items.GetValueOrDefault(p.ItemId);
                var row = new Dictionary<string, object?>(whole);
                var qty = p.Qty * lineQty;
                var unitCost = p.UnitCost > 0 ? p.UnitCost : item is null ? 0 : H(item, "cost_h");
                long? cost = unitCost > 0 ? (long)Math.Round(unitCost * qty, MidpointRounding.AwayFromZero) : null;
                row["bundle"] = whole["item"]; row["item"] = c.Lang == "ar" && p.Ar.Length > 0 ? p.Ar : p.En;
                row["kind"] = Kind(c, item is null ? null : S(item, "kind")); row["sku"] = item is null ? "" : S(item, "sku") ?? "";
                row["category"] = item is not null && item["category_id"] is not null ? cats.GetValueOrDefault(H(item, "category_id"), Uncategorized(c)) : Uncategorized(c);
                row["quantity"] = qty; row["unit_price"] = qty > 0 ? (long)Math.Round(totals[i] / qty, MidpointRounding.AwayFromZero) : totals[i];
                row["discount"] = discounts[i]; row["total"] = totals[i]; row["net"] = nets[i]; row["vat"] = vats[i];
                row["cost"] = cost; row["cost_known"] = cost is not null; row["profit"] = cost is null ? null : nets[i] - cost;
                yield return row;
            }
        }
        return lines.SelectMany(l => Expand(l, LineRow(l))).ToList();

        Dictionary<string, object?> LineRow(IDictionary<string, object?> l)
        {
            var s = sales[H(l, "sale_id")];
            var row = SaleBase(c, s, branches);
            var item = l["item_id"] is null ? null : items.GetValueOrDefault(H(l, "item_id"));
            var qty = Dec(l, "quantity");
            /* A cost of zero on a line and on the item means it was never recorded: profit is unknown, not 100%. */
            var unitCost = H(l, "unit_cost_h") > 0 ? H(l, "unit_cost_h") : item is null ? 0 : H(item, "cost_h");
            long? cost = unitCost > 0 ? (long)Math.Round(unitCost * qty, MidpointRounding.AwayFromZero) : null;
            var (net, vat) = shares.GetValueOrDefault((H(l, "sale_id"), H(l, "line_no")));
            /* HR-P0-04: the line's own provider when one was picked for it, else the order's. */
            string? lineProvider = null;
            if (S(l, "details_json") is { Length: > 0 } dj && dj.Contains("servedByName", StringComparison.Ordinal))
                try { lineProvider = JsonNode.Parse(dj)?["servedByName"]?.ToString(); } catch (JsonException) { }
            row["served_by"] = string.IsNullOrWhiteSpace(lineProvider) ? s.ServedBy ?? "" : lineProvider;
            row["item"] = (c.Lang == "ar" ? S(l, "name_ar") : S(l, "name_en")) ?? S(l, "name_en") ?? "";
            row["kind"] = Kind(c, item is null ? null : S(item, "kind"));
            row["category"] = item is not null && item["category_id"] is not null ? cats.GetValueOrDefault(H(item, "category_id"), Uncategorized(c)) : Uncategorized(c);
            row["sku"] = item is null ? "" : S(item, "sku") ?? ""; row["options"] = S(l, "options_text") ?? "";
            row["quantity"] = qty; row["unit_price"] = H(l, "unit_price_h"); row["discount"] = H(l, "discount_h"); row["total"] = H(l, "line_total_h");
            row["net"] = net; row["vat"] = vat; row["cost"] = cost; row["cost_known"] = cost is not null; row["profit"] = cost is null ? null : net - cost;
            return row;
        }
    });

    public static readonly DataSource Payments = new("payments", "Payments", "المدفوعات", "sales.view", true,
    [
        T("invoice_no", "Invoice", "الفاتورة"), DT("sold_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), T("month", "Month", "الشهر"),
        T("branch", "Branch", "الفرع"), T("cashier", "Cashier", "الكاشير"), T("status", "Status", "الحالة"), B("voided", "Voided", "ملغى"), T("method", "Payment method", "طريقة الدفع"),
        N("payments", "Payments", "الدفعات"), ID("payment_no", "Payment no.", "رقم الدفعة"), M("amount", "Amount", "المبلغ"), T("reference", "Reference", "المرجع"),
        B("split", "Split payment", "دفع مجزأ"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        var sales = (await SalesAsync(c, withDocument: false)).ToDictionary(s => s.SaleId);
        var pays = await InChunksAsync(c, "sales.sale_payment", "sale_id", sales.Keys, "sale_id", "payment_no", "method", "amount_h", "reference");
        var perSale = pays.GroupBy(p => H(p, "sale_id")).ToDictionary(g => g.Key, g => g.Count());
        /* NREP-03: one row per payment (tender); an invoice paid 5 card + 20 cash is two payments of one invoice. */
        return pays.Select(p =>
        {
            var row = SaleBase(c, sales[H(p, "sale_id")], branches);
            row["method"] = Method(c, S(p, "method")); row["amount"] = H(p, "amount_h"); row["reference"] = S(p, "reference") ?? "";
            row["payments"] = 1m; row["payment_no"] = (decimal)H(p, "payment_no"); row["split"] = perSale.GetValueOrDefault(H(p, "sale_id")) > 1;
            return row;
        }).ToList();
    });

    public static readonly DataSource Refunds = new("refunds", "Refunds (credit notes)", "المرتجعات (إشعارات دائنة)", "sales.view", true,
    [
        N("note_count", "Credit notes", "الإشعارات"), T("note_no", "Credit note", "الإشعار الدائن"), T("invoice_no", "Invoice", "الفاتورة"), DT("issued_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"),
        T("month", "Month", "الشهر"), T("branch", "Branch", "الفرع"), T("method", "Refunded as", "طريقة الاسترداد"), M("subtotal", "Subtotal", "المجموع قبل الضريبة"),
        M("tax", "VAT", "الضريبة"), M("total", "Total refunded", "إجمالي المسترد"), T("reason", "Reason", "السبب"), T("issued_by", "Issued by", "أصدره"),
        T("type", "Type", "النوع"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        /* R2-04 root cause: a full cancellation's credit note is numbered and reported to ZATCA from the sale itself
           (zatca.cancelNoteNo); it never had a row in sales.credit_note, so this report could not see it. Both kinds are
           listed, each with its type, so returns and cancellations reconcile with ZATCA Detail. */
        var voided = (await c.Scope(c.Q.Query("sales.sale").Where("status", "voided").Where("voided_at_utc", ">=", c.FromUtc).Where("voided_at_utc", "<", c.ToUtc))
            .Select("sale_id", "invoice_no", "branch_id", "voided_at_utc", "voided_by", "void_reason", "subtotal_h", "tax_h", "total_h", "document_json")
            .OrderBy("voided_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var voidPays = (await InChunksAsync(c, "sales.sale_payment", "sale_id", voided.Select(v => H(v, "sale_id")), "sale_id", "method", "amount_h"))
            .GroupBy(p => H(p, "sale_id")).ToDictionary(g => g.Key, g => g.Select(p => S(p, "method")).Distinct().ToList());
        var cancels = voided.Select(v =>
        {
            var local = Local(U(v, "voided_at_utc")!.Value);
            long? noteNo = null;
            if (S(v, "document_json") is { Length: > 0 } doc)
                try { noteNo = (long?)JsonNode.Parse(doc)?["zatca"]?["cancelNoteNo"]; } catch (JsonException) { } catch (FormatException) { } catch (InvalidOperationException) { }
            var methods = voidPays.GetValueOrDefault(H(v, "sale_id")) ?? [];
            return new Dictionary<string, object?>
            {
                ["note_no"] = noteNo?.ToString(CultureInfo.InvariantCulture) ?? "", ["note_count"] = 1m,
                ["invoice_no"] = H(v, "invoice_no").ToString(CultureInfo.InvariantCulture),
                ["issued_at"] = local, ["date"] = DateOnly.FromDateTime(local), ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["branch"] = branches.GetValueOrDefault(H(v, "branch_id"), ""),
                ["method"] = methods.Count > 1 ? L(c, "Split", "مجزأ") : Method(c, methods.FirstOrDefault()),
                ["subtotal"] = H(v, "subtotal_h"), ["tax"] = H(v, "tax_h"), ["total"] = H(v, "total_h"), ["reason"] = S(v, "void_reason") ?? "",
                ["issued_by"] = S(v, "voided_by") ?? "", ["type"] = L(c, "Cancellation", "إلغاء"),
            };
        });
        var notes = (await c.Scope(c.Q.Query("sales.credit_note").Where("issued_at_utc", ">=", c.FromUtc).Where("issued_at_utc", "<", c.ToUtc))
            .OrderBy("issued_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var invoices = (await InChunksAsync(c, "sales.sale", "sale_id", notes.Select(n => H(n, "sale_id")), "sale_id", "invoice_no")).ToDictionary(r => H(r, "sale_id"), r => H(r, "invoice_no"));
        return notes.Select(n =>
        {
            var local = Local(U(n, "issued_at_utc")!.Value);
            return new Dictionary<string, object?>
            {
                ["note_no"] = H(n, "note_no").ToString(CultureInfo.InvariantCulture), ["note_count"] = 1m,
                ["invoice_no"] = invoices.TryGetValue(H(n, "sale_id"), out var inv) ? inv.ToString(CultureInfo.InvariantCulture) : "",
                ["issued_at"] = local, ["date"] = DateOnly.FromDateTime(local), ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["branch"] = branches.GetValueOrDefault(H(n, "branch_id"), ""),
                ["method"] = n["cash_refund_h"] is not null && H(n, "cash_refund_h") > 0 && H(n, "cash_refund_h") < H(n, "total_h") ? L(c, "Split", "مجزأ") : Method(c, S(n, "refund_method")),
                ["subtotal"] = H(n, "subtotal_h"), ["tax"] = H(n, "tax_h"), ["total"] = H(n, "total_h"), ["reason"] = S(n, "reason") ?? "", ["issued_by"] = S(n, "issued_by") ?? "",
                ["type"] = L(c, "Return", "مرتجع"),
            };
        }).Concat(cancels).OrderBy(r => (DateTime)r["issued_at"]!).ToList();
    });

    public static readonly DataSource Products = new("products", "Products and services", "الأصناف والخدمات", "products.view", true,
    [
        T("item", "Product or service", "الصنف"), T("sku", "SKU", "رمز الصنف"), T("barcode", "Barcode", "الباركود"), T("category", "Category", "الفئة"),
        T("kind", "Kind", "النوع"), T("status", "Status", "الحالة"), B("active", "Active", "نشط"), NAM("price", "Price", "السعر"), NAM("cost", "Cost", "التكلفة"),
        NAM("margin", "Margin per unit", "هامش الوحدة"), NAN("margin_pct", "Margin %", "نسبة الهامش"), B("cost_known", "Cost recorded", "التكلفة مسجلة"),
        B("tracked", "Stock tracked", "يتتبع المخزون"), N("stock", "In stock", "المخزون"), NAN("min_stock", "Minimum stock", "الحد الأدنى"),
        B("low_stock", "Low stock", "مخزون منخفض"), T("stock_status", "Stock status", "حالة المخزون"), M("stock_value", "Stock value (cost)", "قيمة المخزون"), T("unit", "Unit", "الوحدة"),
        N("qty_sold", "Sold in period", "المباع في الفترة"), M("revenue", "Revenue in period (incl. VAT)", "الإيراد في الفترة (شامل الضريبة)"),
        DT("last_sold", "Last sold", "آخر بيع"), NAN("days_since_sale", "Days since last sale", "أيام منذ آخر بيع"), B("duplicate_sku", "SKU used twice", "رمز مكرر"),
        N("items", "Items", "الأصناف"),
    ], async c =>
    {
        var items = (await c.Q.Query("core.catalog_item").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var cats = (await c.Q.Query("core.category").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => H(r, "category_id"), r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? "");
        var saleList = (await SalesAsync(c, withDocument: false)).Where(s => s.Status != "voided").ToList();
        var soldAt = saleList.ToDictionary(s => s.SaleId, s => s.SoldUtc);
        var sold = (await InChunksAsync(c, "sales.sale_line", "sale_id", saleList.Select(s => s.SaleId), "sale_id", "item_id", "quantity", "line_total_h"))
            .Where(l => l["item_id"] is not null).GroupBy(l => H(l, "item_id"))
            .ToDictionary(g => g.Key, g => (Qty: g.Sum(l => Dec(l, "quantity")), Rev: g.Sum(l => H(l, "line_total_h"))));
        /* NREP-07: when each item last sold (ever, not only in the period), for slow sellers and days of no sales. */
        var lastSold = new Dictionary<long, DateTime>();
        try
        {
            foreach (var r in (await c.Q.Query("sales.sale_line as l").Join("sales.sale as s", "s.sale_id", "l.sale_id").Where("s.status", "<>", "voided").WhereNotNull("l.item_id")
                .GroupBy("l.item_id").Select("l.item_id").SelectRaw("MAX(s.sold_at_utc) AS last_at").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>())
                if (r["last_at"] is DateTime d) lastSold[H(r, "item_id")] = d;
        }
        catch (DbException) { }
        var skuCount = items.Select(i => (S(i, "sku") ?? "").Trim()).Where(x => x.Length > 0).GroupBy(x => x, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var today = Local(DateTime.UtcNow).Date;
        return items.Select(i =>
        {
            var price = H(i, "price_h"); var cost = H(i, "cost_h"); var stock = Dec(i, "stock_quantity"); var min = Dec(i, "min_stock_level");
            var tracked = i["track_inventory"] is true;
            var s = sold.GetValueOrDefault(H(i, "item_id"));
            var last = lastSold.TryGetValue(H(i, "item_id"), out var lu) ? Local(lu) : (DateTime?)null;
            var sku = (S(i, "sku") ?? "").Trim();
            return new Dictionary<string, object?>
            {
                ["item"] = (c.Lang == "ar" ? S(i, "name_ar") : S(i, "name_en")) ?? S(i, "name_en") ?? "", ["sku"] = sku, ["barcode"] = S(i, "barcode") ?? "",
                ["category"] = i["category_id"] is null ? Uncategorized(c) : cats.GetValueOrDefault(H(i, "category_id"), Uncategorized(c)), ["kind"] = Kind(c, S(i, "kind")),
                ["status"] = Status(c, S(i, "status")), ["active"] = S(i, "status") is null or "active",
                /* NREP-02/07: a price or cost is per unit and never totalled; a margin without a recorded cost is unknown. */
                ["price"] = price, ["cost"] = cost > 0 ? cost : null, ["cost_known"] = cost > 0, ["margin"] = cost > 0 ? price - cost : null,
                ["margin_pct"] = price > 0 && cost > 0 ? Math.Round((price - cost) * 100m / price, 1, MidpointRounding.AwayFromZero) : null, ["tracked"] = tracked,
                ["stock"] = tracked ? stock : null, ["min_stock"] = tracked ? min : null, ["low_stock"] = tracked && stock <= min,
                ["stock_status"] = !tracked ? "" : stock <= 0 ? L(c, "Out of stock", "نفد") : stock <= min ? L(c, "Low", "منخفض") : L(c, "OK", "متوفر"),
                ["stock_value"] = tracked ? (long)Math.Round(stock * cost, MidpointRounding.AwayFromZero) : null, ["unit"] = S(i, "unit") ?? "",
                ["qty_sold"] = s.Qty, ["revenue"] = s.Rev, ["last_sold"] = last,
                ["days_since_sale"] = last is { } ls ? (decimal)(today - ls.Date).TotalDays : null,
                ["duplicate_sku"] = sku.Length > 0 && skuCount.GetValueOrDefault(sku) > 1, ["items"] = 1m,
            };
        }).ToList();
    });

    public static readonly DataSource Customers = new("customers", "Customers", "العملاء", "customers.view", true,
    [
        T("customer", "Customer", "العميل"), T("phone", "Mobile", "الجوال"), T("email", "Email", "البريد الإلكتروني"), T("vat_number", "VAT number", "الرقم الضريبي"),
        T("status", "Status", "الحالة"), M("credit_limit", "Credit limit", "حد الائتمان"), N("orders", "Orders in period", "الطلبات في الفترة"),
        M("spent", "Spent in period", "المشتريات في الفترة"), RM("avg_ticket", "Average order", "متوسط الطلب", "spent", "orders"), DT("last_visit", "Last visit", "آخر زيارة"),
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
                ["avg_ticket"] = s.Count > 0 ? Share(s.Total, 1, s.Count) : null, ["last_visit"] = s.Count > 0 ? Local(s.Last) : null, ["since"] = since,
            };
        }).ToList();
    });

    public static readonly DataSource Employees = new("employees", "Employees and performance", "الموظفون والأداء", "users.view", true,
    [
        T("employee", "Employee", "الموظف"), T("employee_no", "Employee no.", "الرقم الوظيفي"), T("username", "Username", "اسم المستخدم"), T("role", "Role", "الدور"),
        T("status", "Status", "الحالة"), DT("last_login", "Last sign-in", "آخر دخول"), N("orders", "Orders taken", "الطلبات المسجلة"),
        M("sales", "Sales taken", "المبيعات المسجلة"), RM("avg_ticket", "Average order", "متوسط الطلب", "sales", "orders"), M("discounts", "Discounts given", "الخصومات الممنوحة"),
        N("voids", "Voided orders", "الطلبات الملغاة"), N("served", "Orders with their services", "الطلبات التي قدّم فيها خدمات"),
        /* HR-P1-07: services only, per line (who performed each line), so a product in the same order is not counted as
           service work, and two providers on one order each get their own line. Returns come off by the original line. */
        N("service_units", "Services performed (units)", "الخدمات المقدّمة (وحدات)"), N("returned_units", "Services returned (units)", "الخدمات المرتجعة (وحدات)"),
        N("net_units", "Net services (units)", "صافي الخدمات (وحدات)"),
        M("served_sales", "Service sales (incl. VAT)", "مبيعات الخدمات (شامل الضريبة)"), M("returned_sales", "Service returns", "مرتجعات الخدمات"),
        M("net_served_sales", "Net service sales", "صافي مبيعات الخدمات"),
    ], async c =>
    {
        var users = (await c.Q.Query("core.app_user").Select("user_id", "username", "name_en", "name_ar", "role_id", "employee_no", "status", "last_login_at_utc")
            .GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var roles = (await c.Q.Query("core.role").GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => S(r, "role_id") ?? "", r => (c.Lang == "ar" ? S(r, "name_ar") : S(r, "name_en")) ?? S(r, "name_en") ?? S(r, "role_id") ?? "");
        var sales = await SalesAsync(c, withDocument: true);
        /* Service lines with their provider (the line's own, else the order's) and what came back of each. */
        var live = sales.Where(s => s.Status != "voided").ToDictionary(s => s.SaleId);
        var lineRows = await InChunksAsync(c, "sales.sale_line", "sale_id", live.Keys, "sale_id", "item_id", "quantity", "line_total_h", "details_json");
        var kinds = (await InChunksAsync(c, "core.catalog_item", "item_id", lineRows.Where(l => l["item_id"] is not null).Select(l => H(l, "item_id")), "item_id", "kind"))
            .ToDictionary(r => H(r, "item_id"), r => S(r, "kind"));
        var returned = new Dictionary<(long, string), (decimal Qty, long Amount)>();
        foreach (var n in await InChunksAsync(c, "sales.credit_note", "sale_id", live.Keys, "sale_id", "document_json"))
        {
            if (S(n, "document_json") is not { Length: > 0 } json) continue;
            try
            {
                if (JsonNode.Parse(json)?["lines"] is not JsonArray nl) continue;
                foreach (var x in nl.OfType<JsonObject>())
                {
                    var lid = x["saleLineId"]?.ToString(); if (string.IsNullOrEmpty(lid)) continue;
                    var qty = x["quantity"] is JsonValue qv && qv.TryGetValue<decimal>(out var q) ? q : 0m;
                    var unit = x["unitPriceH"] is JsonValue uv && uv.TryGetValue<decimal>(out var u) ? u : 0m;
                    var key = (H(n, "sale_id"), lid);
                    var cur = returned.GetValueOrDefault(key);
                    returned[key] = (cur.Qty + qty, cur.Amount + (long)Math.Round(unit * qty, MidpointRounding.AwayFromZero));
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        }
        var service = new List<(long SaleId, string? Provider, decimal Qty, long Total, decimal RetQty, long RetAmount)>();
        foreach (var l in lineRows)
        {
            var sale = live[H(l, "sale_id")];
            string? lineId = null, lineProvider = null; bool bundle = false;
            if (S(l, "details_json") is { Length: > 0 } dj)
                try
                {
                    var d = JsonNode.Parse(dj);
                    lineId = d?["id"]?.ToString(); lineProvider = d?["servedByName"]?.ToString();
                    bundle = d?["components"] is JsonArray ca && ca.Count > 0;
                }
                catch (JsonException) { }
            var kind = l["item_id"] is null ? null : kinds.GetValueOrDefault(H(l, "item_id"));
            if (kind != "service" && !bundle) continue;
            var ret = lineId is null ? default : returned.GetValueOrDefault((sale.SaleId, lineId));
            service.Add((sale.SaleId, string.IsNullOrWhiteSpace(lineProvider) ? sale.ServedBy : lineProvider, Dec(l, "quantity"), H(l, "line_total_h"), ret.Qty, ret.Amount));
        }
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in users) foreach (var n in new[] { S(u, "name_en"), S(u, "name_ar"), S(u, "username") }) if (!string.IsNullOrWhiteSpace(n)) known.Add(n!);
        var rows = users.Select(u =>
        {
            var id = H(u, "user_id");
            var names = new[] { S(u, "name_en"), S(u, "name_ar"), S(u, "username") }.Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var taken = sales.Where(s => s.CashierId == id || (s.CashierId is null && names.Contains(s.Cashier))).ToList();
            var ok = taken.Where(s => s.Status != "voided").ToList();
            var mine = service.Where(x => x.Provider is not null && names.Contains(x.Provider)).ToList();
            return new Dictionary<string, object?>
            {
                ["employee"] = (c.Lang == "ar" ? S(u, "name_ar") : S(u, "name_en")) ?? S(u, "name_en") ?? S(u, "username") ?? "",
                ["employee_no"] = u["employee_no"] is null ? "" : H(u, "employee_no").ToString(CultureInfo.InvariantCulture), ["username"] = S(u, "username") ?? "",
                ["role"] = roles.GetValueOrDefault(S(u, "role_id") ?? "", S(u, "role_id") ?? ""), ["status"] = Status(c, S(u, "status")),
                ["last_login"] = U(u, "last_login_at_utc") is { } l ? Local(l) : null, ["orders"] = (decimal)ok.Count, ["sales"] = ok.Sum(s => s.Total),
                ["avg_ticket"] = ok.Count > 0 ? Share(ok.Sum(s => s.Total), 1, ok.Count) : null, ["discounts"] = ok.Sum(s => s.Discount),
                ["voids"] = (decimal)taken.Count(s => s.Status == "voided"), ["served"] = (decimal)mine.Select(x => x.SaleId).Distinct().Count(),
                ["service_units"] = mine.Sum(x => x.Qty), ["returned_units"] = mine.Sum(x => x.RetQty), ["net_units"] = mine.Sum(x => x.Qty - x.RetQty),
                ["served_sales"] = mine.Sum(x => x.Total), ["returned_sales"] = mine.Sum(x => x.RetAmount), ["net_served_sales"] = mine.Sum(x => x.Total - x.RetAmount),
            };
        }).ToList();
        /* NREP-04: orders nobody was recorded as serving (or served by a name that is no longer a user) are shown as their
           own line, so service performance adds up to all sales (8 + 9 = 17 orders, 170 + 225 = 395.00) instead of
           silently dropping them. Cashier (who took the payment) and provider (who did the work) stay separate. */
        /* HR-P0-04 / HR-P1-07: a provider who is not a user account (staff without sign-in, or someone since removed) gets a
           row under their own name — folding them into "Unassigned" hid exactly the people the report is for. */
        foreach (var g in service.Where(x => !string.IsNullOrWhiteSpace(x.Provider) && !known.Contains(x.Provider!)).GroupBy(x => x.Provider!.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var staff = g.ToList();
            rows.Add(new Dictionary<string, object?>
            {
                ["employee"] = g.Key, ["employee_no"] = "", ["username"] = "", ["role"] = c.Lang == "ar" ? "موظف بدون دخول" : "Staff (no sign-in)", ["status"] = "", ["last_login"] = null,
                ["orders"] = 0m, ["sales"] = 0L, ["avg_ticket"] = null, ["discounts"] = 0L, ["voids"] = 0m,
                ["served"] = (decimal)staff.Select(x => x.SaleId).Distinct().Count(),
                ["service_units"] = staff.Sum(x => x.Qty), ["returned_units"] = staff.Sum(x => x.RetQty), ["net_units"] = staff.Sum(x => x.Qty - x.RetQty),
                ["served_sales"] = staff.Sum(x => x.Total), ["returned_sales"] = staff.Sum(x => x.RetAmount), ["net_served_sales"] = staff.Sum(x => x.Total - x.RetAmount),
            });
        }
        var unassigned = service.Where(x => string.IsNullOrWhiteSpace(x.Provider)).ToList();
        if (unassigned.Count > 0)
            rows.Add(new Dictionary<string, object?>
            {
                ["employee"] = Unassigned(c), ["employee_no"] = "", ["username"] = "", ["role"] = "", ["status"] = "", ["last_login"] = null,
                ["orders"] = 0m, ["sales"] = 0L, ["avg_ticket"] = null, ["discounts"] = 0L, ["voids"] = 0m,
                ["served"] = (decimal)unassigned.Select(x => x.SaleId).Distinct().Count(),
                ["service_units"] = unassigned.Sum(x => x.Qty), ["returned_units"] = unassigned.Sum(x => x.RetQty), ["net_units"] = unassigned.Sum(x => x.Qty - x.RetQty),
                ["served_sales"] = unassigned.Sum(x => x.Total), ["returned_sales"] = unassigned.Sum(x => x.RetAmount), ["net_served_sales"] = unassigned.Sum(x => x.Total - x.RetAmount),
            });
        return rows;
    });

    public static readonly DataSource Branches = new("branches", "Branch performance", "أداء الفروع", "branches.view", true,
    [
        T("branch", "Branch", "الفرع"), T("code", "Code", "الرمز"), B("active", "Active", "نشط"), N("orders", "Orders", "الطلبات"), M("sales", "Sales", "المبيعات"),
        RM("avg_ticket", "Average order", "متوسط الطلب", "sales", "orders"), M("discounts", "Discounts", "الخصومات"), M("tax", "VAT", "الضريبة"), N("voids", "Cancelled orders (not in sales)", "الطلبات الملغاة (خارج المبيعات)"),
        /* R3-04: cancellations are already out of sales; this column is item returns only (both are in the Refunds report). */
        M("refunds", "Item returns (excl. cancellations)", "مرتجعات الأصناف (دون الإلغاءات)"), M("net", "Net after item returns", "الصافي بعد مرتجعات الأصناف"),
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
                ["orders"] = (decimal)ok.Count, ["sales"] = total, ["avg_ticket"] = ok.Count > 0 ? Share(total, 1, ok.Count) : null, ["discounts"] = ok.Sum(s => s.Discount),
                ["tax"] = ok.Sum(s => s.Tax), ["voids"] = (decimal)mine.Count(s => s.Status == "voided"), ["refunds"] = refunded, ["net"] = total - refunded,
            };
        }).ToList();
    });

    public static readonly DataSource Sessions = new("sessions", "Cashier closing", "إغلاق الكاشير", "shifts.view", true,
    [
        T("session_no", "Day no.", "رقم اليوم"), N("days", "Days", "الأيام"), M("cash_sales", "Cash sales", "المبيعات النقدية"), M("cash_refunds", "Cash refunds", "المسترد نقداً"),
        M("cash_in_out", "Cash added less paid out", "النقد المضاف ناقص المصروف"), D("business_date", "Business date", "تاريخ العمل"), T("branch", "Branch", "الفرع"), T("register", "Register", "نقطة البيع"),
        T("status", "Status", "الحالة"), DT("opened_at", "Opened", "الفتح"), T("opened_by", "Opened by", "فتحه"), DT("closed_at", "Closed", "الإغلاق"),
        T("closed_by", "Closed by", "أغلقه"), N("orders", "Orders", "الطلبات"), M("sales", "Sales", "المبيعات"), M("opening", "Opening cash", "النقد الافتتاحي"),
        M("expected", "Expected cash", "النقد المتوقع"), SM("counted", "Counted cash", "النقد المعدود"), SM("difference", "Difference", "الفرق"),
        B("has_difference", "Cash difference", "فرق نقدي"), T("difference_reason", "Reason for difference", "سبب الفرق"), N("reopened", "Times reopened", "مرات إعادة الفتح"),
    ], async c =>
    {
        var branches = await BranchesAsync(c);
        /* NREP-05: a day still open is shown whenever it is open (it may have started before the period). */
        var sessions = (await c.Scope(c.Q.Query("sales.restaurant_session")
                .Where(w => w.Where(p => p.Where("opened_at_utc", ">=", c.FromUtc).Where("opened_at_utc", "<", c.ToUtc)).OrWhere("status", "open")))
            .OrderBy("opened_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        /* What the drawer should hold: opening + cash sales − cash refunds + cash added − paid out, worked out the same
           way as Business day (open days now, closed days at their close). Card is never cash. */
        var cash = new Dictionary<long, JsonObject>();
        foreach (var sx in sessions)
            try { cash[H(sx, "session_id")] = await PosApi.Features.Sales.RestaurantSessionEndpoints.CashBreakdown(c.Q, sx, null, c.Ct); }
            catch (DbException) { }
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
            var open = S(s, "status") == "open";
            var diff = open || s["discrepancy_h"] is null ? (long?)null : H(s, "discrepancy_h");
            var cb = cash.GetValueOrDefault(H(s, "session_id"));
            long CB(string k) => cb?[k] is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
            return new Dictionary<string, object?>
            {
                ["session_no"] = H(s, "session_no").ToString(CultureInfo.InvariantCulture), ["days"] = 1m,
                ["cash_sales"] = cb is null ? null : CB("salesH"), ["cash_refunds"] = cb is null ? null : CB("refundsH"),
                ["cash_in_out"] = cb is null ? null : CB("additionsH") - CB("expensesH") - CB("withdrawalsH") - CB("transfersH"),
                ["business_date"] = s["business_date"] switch { DateTime d => DateOnly.FromDateTime(d), DateOnly d => d, _ => null },
                ["branch"] = branches.GetValueOrDefault(H(s, "branch_id"), ""), ["register"] = S(s, "register_id") ?? "",
                ["status"] = open ? L(c, "Open (not counted yet)", "مفتوح (لم يُعد بعد)") : Status(c, S(s, "status")),
                ["opened_at"] = U(s, "opened_at_utc") is { } o ? Local(o) : null, ["opened_by"] = S(s, "opened_by") ?? "",
                ["closed_at"] = U(s, "closed_at_utc") is { } cl ? Local(cl) : null, ["closed_by"] = S(s, "closed_by") ?? "",
                ["orders"] = (decimal)per.Count, ["sales"] = per.Total, ["opening"] = H(s, "opening_balance_h"),
                ["expected"] = open ? (cb is null ? null : CB("expectedH")) : s["expected_cash_h"] is null ? (cb is null ? null : CB("expectedH")) : H(s, "expected_cash_h"),
                ["counted"] = open || s["actual_closing_h"] is null ? null : H(s, "actual_closing_h"),
                ["difference"] = diff, ["has_difference"] = diff is not null and not 0,
                ["difference_reason"] = open ? L(c, "Counted at close", "يُحسب عند الإغلاق") : S(s, "discrepancy_reason") ?? "",
                ["reopened"] = (decimal)H(s, "reopen_count"),
            };
        }).ToList();
    });

    public static readonly DataSource Stock = new("stock_movements", "Stock movements", "حركات المخزون", "inventory.view", true,
    [
        DT("occurred_at", "Date and time", "التاريخ والوقت"), D("date", "Date", "التاريخ"), T("month", "Month", "الشهر"), T("item", "Product", "الصنف"),
        T("kind", "Movement", "الحركة"), T("sku", "SKU", "رمز الصنف"), ID("movement_no", "Movement no.", "رقم الحركة"),
        N("quantity", "Quantity (+ in / − out)", "الكمية (+ وارد / − صادر)"), N("qty_in", "In", "وارد"), N("qty_out", "Out", "صادر"),
        NAN("balance_after", "Balance after", "الرصيد بعد"), NAM("unit_cost", "Unit cost", "تكلفة الوحدة"),
        M("value", "Value at cost (+/−)", "القيمة بالتكلفة (+/−)"), T("reference", "Reference", "المرجع"), T("note", "Reason / note", "السبب / ملاحظة"), T("actor", "By", "بواسطة"),
    ], async c =>
    {
        var moves = (await c.Q.Query("core.stock_movement").Where("occurred_at_utc", ">=", c.FromUtc).Where("occurred_at_utc", "<", c.ToUtc)
            .OrderBy("occurred_at_utc").Limit(SourceLimit).GetAsync(cancellationToken: c.Ct)).Cast<IDictionary<string, object?>>().ToList();
        var itemRows = (await InChunksAsync(c, "core.catalog_item", "item_id", moves.Select(m => H(m, "item_id")), "item_id", "name_en", "name_ar", "sku", "cost_h"))
            .ToDictionary(r => H(r, "item_id"));
        var items = itemRows.ToDictionary(kv => kv.Key, kv => (c.Lang == "ar" ? S(kv.Value, "name_ar") : S(kv.Value, "name_en")) ?? S(kv.Value, "name_en") ?? "");
        return moves.Select(m =>
        {
            var local = Local(U(m, "occurred_at_utc")!.Value);
            var qty = Dec(m, "quantity");
            return new Dictionary<string, object?>
            {
                ["occurred_at"] = local, ["date"] = DateOnly.FromDateTime(local), ["month"] = local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                ["item"] = items.GetValueOrDefault(H(m, "item_id"), ""), ["kind"] = MoveKind(c, S(m, "kind")), ["quantity"] = qty, ["balance_after"] = Dec(m, "balance_after"),
                ["sku"] = itemRows.TryGetValue(H(m, "item_id"), out var ir) ? S(ir, "sku") ?? "" : "", ["movement_no"] = (decimal)H(m, "movement_id"),
                ["qty_in"] = qty > 0 ? qty : 0m, ["qty_out"] = qty < 0 ? -qty : 0m,
                /* NREP-06: a movement without its own cost (a sale, an adjustment) is valued at the item's cost, signed. */
                ["unit_cost"] = m["unit_cost_h"] is not null ? H(m, "unit_cost_h") : ir is not null && H(ir, "cost_h") > 0 ? H(ir, "cost_h") : null,
                ["value"] = (m["unit_cost_h"] is not null ? H(m, "unit_cost_h") : ir is not null && H(ir, "cost_h") > 0 ? H(ir, "cost_h") : (long?)null) is { } uc
                    ? (long)Math.Round(qty * uc, MidpointRounding.AwayFromZero) : null,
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
