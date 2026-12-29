using System.Text.Json;

namespace PosApi.Features.Reports.Engine;

/// <summary>A report the system provides: a fixed spec on an approved source, with words that say what it is for.</summary>
public sealed record GenericReport(
    string Key, string Category, string En, string Ar, string AboutEn, string AboutAr, string ShowsEn, string ShowsAr,
    ReportSpec Spec, string[] QuickFilters, bool NeedsOrderTypes = false);

public static class GenericReports
{
    public static readonly (string Key, string En, string Ar)[] Categories =
    [
        ("sales", "Sales and revenue", "المبيعات والإيرادات"), ("products", "Products and services", "الأصناف والخدمات"),
        ("payments", "Payments and collections", "المدفوعات والتحصيل"), ("customers", "Customers", "العملاء"),
        ("inventory", "Inventory and stock", "المخزون"), ("employees", "Employees and performance", "الموظفون والأداء"),
        ("branches", "Branch performance", "أداء الفروع"), ("adjustments", "Refunds, discounts and cancellations", "المرتجعات والخصومات والإلغاءات"),
        ("closing", "Cashier closing and reconciliation", "إغلاق الكاشير والمطابقة"),
    ];

    private static ReportColumn C(string f, string? agg = null) => new(f, null, agg);
    private static ReportCondition Eq(string f, string v) => new(f, "eq", JsonSerializer.SerializeToElement(v));
    private static ReportCondition Op(string f, string op, object? v = null) => new(f, op, v is null ? null : JsonSerializer.SerializeToElement(v));
    private static ReportCondition And(params ReportCondition[] items) => new(Logic: "and", Items: [.. items]);
    private static ReportSort Asc(string f) => new(f, "asc");
    private static ReportSort Desc(string f) => new(f, "desc");

    /* Voided orders are left out of totals (status labels follow the run's language, so filter on the yes/no field). */
    private static ReportCondition NotVoided => new("voided", "is_false");

    public static readonly IReadOnlyList<GenericReport> All =
    [
        new("sales_daily", "sales", "Daily sales summary", "ملخص المبيعات اليومية",
            "Each day's orders and takings, to see how the business is doing day by day.", "طلبات وإيرادات كل يوم لمتابعة أداء النشاط يوماً بيوم.",
            "Date, orders, subtotal, discounts, VAT, total, average order.", "التاريخ، الطلبات، المجموع، الخصومات، الضريبة، الإجمالي، متوسط الطلب.",
            new("sales", [C("date"), C("invoice_no", "count"), C("subtotal", "sum"), C("discount", "sum"), C("tax", "sum"), C("total", "sum"), new("total", "Average order", "avg")],
                NotVoided, ["date"], [Asc("date")]), ["branch", "cashier", "order_type"]),
        new("sales_hourly", "sales", "Sales by hour", "المبيعات حسب الساعة",
            "The busiest hours, to plan staff and opening times.", "أكثر الساعات ازدحاماً لتخطيط الموظفين وأوقات العمل.",
            "Hour, orders, total, average order.", "الساعة، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("hour"), C("invoice_no", "count"), C("total", "sum"), new("total", "Average order", "avg")], NotVoided, ["hour"], [Asc("hour")]), ["branch", "weekday"]),
        new("sales_weekday", "sales", "Sales by day of week", "المبيعات حسب أيام الأسبوع",
            "Which days sell most.", "أي الأيام أكثر مبيعاً.", "Day of week, orders, total, average order.", "اليوم، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("weekday"), C("invoice_no", "count"), C("total", "sum"), new("total", "Average order", "avg")], NotVoided, ["weekday"], [Desc("total")]), ["branch"]),
        new("sales_detail", "sales", "Sales register", "سجل المبيعات",
            "Every invoice in the period with its status, for checking and reconciliation. Subtotals per day.", "كل فاتورة في الفترة مع حالتها للتدقيق والمطابقة، مع مجموع لكل يوم.",
            "Invoice, date and time, branch, cashier, customer, status, payment methods, discount, VAT, total.", "الفاتورة، الوقت، الفرع، الكاشير، العميل، الحالة، طرق الدفع، الخصم، الضريبة، الإجمالي.",
            new("sales", [C("invoice_no"), C("sold_at"), C("branch"), C("cashier"), C("customer"), C("order_type"), C("status"), C("payment_methods"), C("discount"), C("tax"), C("total")],
                null, null, [Asc("sold_at")], "date"), ["branch", "cashier", "status", "order_type"]),
        new("sales_by_order_type", "sales", "Sales by order type", "المبيعات حسب نوع الطلب",
            "Dine-in, takeaway and delivery side by side.", "المحلي والسفري والتوصيل جنباً إلى جنب.", "Order type, orders, total, average order.", "نوع الطلب، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("order_type"), C("invoice_no", "count"), C("total", "sum"), new("total", "Average order", "avg")], NotVoided, ["order_type"], [Desc("total")]), ["branch"], NeedsOrderTypes: true),
        new("sales_monthly", "sales", "Monthly sales", "المبيعات الشهرية",
            "Month by month totals, to compare months.", "إجماليات كل شهر للمقارنة بين الأشهر.", "Month, orders, discounts, VAT, total.", "الشهر، الطلبات، الخصومات، الضريبة، الإجمالي.",
            new("sales", [C("month"), C("invoice_no", "count"), C("discount", "sum"), C("tax", "sum"), C("total", "sum")], NotVoided, ["month"], [Asc("month")]), ["branch"]),

        new("products_top", "products", "Best-selling products and services", "الأصناف الأكثر مبيعاً",
            "What sells most, with revenue and gross profit.", "ما يُباع أكثر مع الإيراد والربح الإجمالي.", "Product, quantity, revenue, cost, gross profit.", "الصنف، الكمية، الإيراد، التكلفة، الربح الإجمالي.",
            new("sale_lines", [C("item"), C("category"), C("quantity", "sum"), C("total", "sum"), C("cost", "sum"), C("profit", "sum")], NotVoided, ["item", "category"], [Desc("total")]),
            ["branch", "category"]),
        new("products_by_category", "products", "Sales by category", "المبيعات حسب الفئة",
            "Which categories bring in the money.", "أي الفئات تحقق الإيرادات.", "Category, quantity, revenue, gross profit.", "الفئة، الكمية، الإيراد، الربح الإجمالي.",
            new("sale_lines", [C("category"), C("quantity", "sum"), C("total", "sum"), C("profit", "sum")], NotVoided, ["category"], [Desc("total")]), ["branch"]),
        new("products_slow", "products", "Slow movers", "الأصناف بطيئة البيع",
            "Products that sold little or nothing in the period.", "الأصناف التي بيع منها القليل أو لم يُبع منها شيء.", "Product, category, price, sold in period, revenue.", "الصنف، الفئة، السعر، المباع، الإيراد.",
            new("products", [C("item"), C("category"), C("price"), C("qty_sold"), C("revenue")], Op("active", "is_true"), null, [Asc("qty_sold"), Asc("item")]), ["category"]),
        new("products_price_list", "products", "Price list and margins", "قائمة الأسعار والهوامش",
            "Every product with its price, cost and margin.", "كل صنف بسعره وتكلفته وهامشه.", "Product, SKU, category, price, cost, margin, margin %.", "الصنف، الرمز، الفئة، السعر، التكلفة، الهامش، النسبة.",
            new("products", [C("item"), C("sku"), C("category"), C("price"), C("cost"), C("margin"), C("margin_pct"), C("status")], null, null, [Asc("category"), Asc("item")]), ["category", "status"]),

        new("payments_by_method", "payments", "Payments by method", "المدفوعات حسب الطريقة",
            "How customers paid: cash, card, credit.", "كيف دفع العملاء: نقداً، بطاقة، آجل.", "Method, payments, amount.", "الطريقة، عدد الدفعات، المبلغ.",
            new("payments", [C("method"), C("invoice_no", "count"), C("amount", "sum")], NotVoided, ["method"], [Desc("amount")]), ["branch", "cashier"]),
        new("payments_daily", "payments", "Daily collections", "التحصيل اليومي",
            "Each day's collections per payment method, to match the bank and the drawer.", "تحصيل كل يوم لكل طريقة دفع للمطابقة مع البنك والصندوق.",
            "Date, method, amount, with a subtotal per day.", "التاريخ، الطريقة، المبلغ، مع مجموع لكل يوم.",
            new("payments", [C("date"), C("method"), C("amount", "sum")], NotVoided, ["date", "method"], [Asc("date"), Asc("method")]), ["branch", "method"]),
        new("payments_detail", "payments", "Payment register", "سجل المدفوعات",
            "Every payment with its reference.", "كل دفعة مع مرجعها.", "Date and time, invoice, branch, cashier, method, amount, reference.", "الوقت، الفاتورة، الفرع، الكاشير، الطريقة، المبلغ، المرجع.",
            new("payments", [C("sold_at"), C("invoice_no"), C("branch"), C("cashier"), C("method"), C("amount"), C("reference")], NotVoided, null, [Asc("sold_at")], "method"), ["branch", "method", "cashier"]),

        new("customers_top", "customers", "Top customers", "أفضل العملاء",
            "Who spends most, and when they last came.", "من ينفق أكثر ومتى كانت آخر زيارة.", "Customer, mobile, orders, spent, average order, last visit.", "العميل، الجوال، الطلبات، المشتريات، متوسط الطلب، آخر زيارة.",
            new("customers", [C("customer"), C("phone"), C("orders"), C("spent"), C("avg_ticket"), C("last_visit")], Op("orders", "gt", 0), null, [Desc("spent")]), []),
        new("customers_list", "customers", "Customer list", "قائمة العملاء",
            "All customers with their contact details and credit limits.", "كل العملاء مع بيانات التواصل وحدود الائتمان.", "Customer, mobile, email, VAT number, credit limit, since.", "العميل، الجوال، البريد، الرقم الضريبي، حد الائتمان، منذ.",
            new("customers", [C("customer"), C("phone"), C("email"), C("vat_number"), C("credit_limit"), C("status"), C("since")], null, null, [Asc("customer")]), ["status"]),

        new("stock_levels", "inventory", "Stock levels and value", "مستويات المخزون وقيمته",
            "What is in stock and what it is worth at cost.", "ما في المخزون وقيمته بالتكلفة.", "Product, category, in stock, minimum, low stock, stock value.", "الصنف، الفئة، المخزون، الحد الأدنى، منخفض، القيمة.",
            new("products", [C("item"), C("category"), C("stock"), C("min_stock"), C("low_stock"), C("stock_value")], Op("tracked", "is_true"), null, [Asc("category"), Asc("item")], "category"), ["category"]),
        new("stock_low", "inventory", "Low stock", "المخزون المنخفض",
            "Products at or under their minimum: what to reorder.", "الأصناف عند الحد الأدنى أو أقل: ما يجب إعادة طلبه.", "Product, in stock, minimum, unit.", "الصنف، المخزون، الحد الأدنى، الوحدة.",
            new("products", [C("item"), C("category"), C("stock"), C("min_stock"), C("unit")], And(Op("tracked", "is_true"), Op("low_stock", "is_true")), null, [Asc("stock")]), ["category"]),
        new("stock_movements", "inventory", "Stock movements", "حركات المخزون",
            "Every stock change: sales, purchases, counts and adjustments.", "كل تغيير في المخزون: مبيعات، مشتريات، جرد، تعديلات.",
            "Date and time, product, movement, quantity, balance after, value, by.", "الوقت، الصنف، الحركة، الكمية، الرصيد، القيمة، بواسطة.",
            new("stock_movements", [C("occurred_at"), C("item"), C("kind"), C("quantity"), C("balance_after"), C("value"), C("actor")], null, null, [Asc("occurred_at")]), ["item", "kind"]),

        new("employees_sales", "employees", "Sales by employee", "المبيعات حسب الموظف",
            "Orders and sales each employee took at the till.", "الطلبات والمبيعات التي سجلها كل موظف.", "Employee, role, orders, sales, average order, discounts, voids.", "الموظف، الدور، الطلبات، المبيعات، المتوسط، الخصومات، الإلغاءات.",
            new("employees", [C("employee"), C("role"), C("orders"), C("sales"), C("avg_ticket"), C("discounts"), C("voids")], Op("orders", "gt", 0), null, [Desc("sales")]), ["role"]),
        new("employees_served", "employees", "Service performance (served by)", "أداء الخدمة",
            "Who did the work, for barbers, salons and commission.", "من قدّم الخدمة، للحلاقين والصالونات والعمولات.", "Employee, orders served, sales served.", "الموظف، الطلبات المقدَّمة، مبيعات الخدمة.",
            new("employees", [C("employee"), C("served"), C("served_sales")], Op("served", "gt", 0), null, [Desc("served_sales")]), []),

        new("branch_performance", "branches", "Branch performance", "أداء الفروع",
            "Branches side by side: orders, sales, refunds, net.", "الفروع جنباً إلى جنب: الطلبات، المبيعات، المرتجعات، الصافي.",
            "Branch, orders, sales, average order, discounts, VAT, voids, refunds, net.", "الفرع، الطلبات، المبيعات، المتوسط، الخصومات، الضريبة، الإلغاءات، المرتجعات، الصافي.",
            new("branches", [C("branch"), C("orders"), C("sales"), C("avg_ticket"), C("discounts"), C("tax"), C("voids"), C("refunds"), C("net")], null, null, [Desc("sales")]), []),

        new("refunds", "adjustments", "Refunds", "المرتجعات",
            "Every refund (credit note) with its reason.", "كل استرداد (إشعار دائن) مع سببه.", "Credit note, invoice, date, branch, refunded as, total, reason, by.", "الإشعار، الفاتورة، التاريخ، الفرع، طريقة الاسترداد، الإجمالي، السبب، بواسطة.",
            new("refunds", [C("note_no"), C("invoice_no"), C("issued_at"), C("branch"), C("method"), C("total"), C("reason"), C("issued_by")], null, null, [Asc("issued_at")], "date"), ["branch", "method"]),
        new("discounts", "adjustments", "Discounts given", "الخصومات الممنوحة",
            "Orders with a discount, and who gave it.", "الطلبات التي عليها خصم ومن منحه.", "Invoice, date and time, cashier, subtotal, discount, total.", "الفاتورة، الوقت، الكاشير، المجموع، الخصم، الإجمالي.",
            new("sales", [C("invoice_no"), C("sold_at"), C("branch"), C("cashier"), C("subtotal"), C("discount"), C("total")], And(NotVoided, Op("discount", "gt", 0)), null, [Desc("discount")], "cashier"),
            ["branch", "cashier"]),
        new("voids", "adjustments", "Cancelled (voided) orders", "الطلبات الملغاة",
            "Orders cancelled after they were placed, with who and why.", "الطلبات التي أُلغيت بعد تسجيلها ومن ألغاها ولماذا.",
            "Invoice, date and time, cashier, total, reason, voided by, voided at.", "الفاتورة، الوقت، الكاشير، الإجمالي، السبب، ألغاه، وقت الإلغاء.",
            new("sales", [C("invoice_no"), C("sold_at"), C("branch"), C("cashier"), C("total"), C("void_reason"), C("voided_by"), C("voided_at")], Op("voided", "is_true"), null, [Asc("sold_at")]),
            ["branch", "cashier"]),

        new("cashier_closing", "closing", "Cashier closing and reconciliation", "إغلاق الكاشير والمطابقة",
            "Each business day: opening cash, expected and counted cash, and any difference with its reason.", "كل يوم عمل: النقد الافتتاحي، المتوقع والمعدود، وأي فرق وسببه.",
            "Day, branch, opened/closed by, orders, sales, opening, expected, counted, difference, reason.", "اليوم، الفرع، الفتح/الإغلاق، الطلبات، المبيعات، الافتتاحي، المتوقع، المعدود، الفرق، السبب.",
            new("sessions", [C("session_no"), C("business_date"), C("branch"), C("opened_by"), C("closed_by"), C("status"), C("orders"), C("sales"), C("opening"), C("expected"), C("counted"), C("difference"), C("difference_reason")],
                null, null, [Asc("business_date")]), ["branch", "status"]),
        new("cash_differences", "closing", "Cash differences", "الفروقات النقدية",
            "Only the days where counted cash did not match.", "الأيام التي لم يطابق فيها النقد المعدود فقط.", "Day, branch, closed by, expected, counted, difference, reason.", "اليوم، الفرع، أغلقه، المتوقع، المعدود، الفرق، السبب.",
            new("sessions", [C("business_date"), C("branch"), C("closed_by"), C("expected"), C("counted"), C("difference"), C("difference_reason")], Op("has_difference", "is_true"), null, [Asc("business_date")]),
            ["branch"]),
    ];

    public static GenericReport? Find(string key) => All.FirstOrDefault(r => r.Key == key);
}
