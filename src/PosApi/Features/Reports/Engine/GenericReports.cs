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
            new("sales", [C("date"), C("orders", "sum"), C("subtotal", "sum"), C("discount", "sum"), C("tax", "sum"), C("total", "sum"), C("avg_order", "avg")],
                NotVoided, ["date"], [Asc("date")]), ["branch", "cashier", "order_type"]),
        new("sales_hourly", "sales", "Sales by hour", "المبيعات حسب الساعة",
            "The busiest hours, to plan staff and opening times.", "أكثر الساعات ازدحاماً لتخطيط الموظفين وأوقات العمل.",
            "Hour, orders, total, average order.", "الساعة، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("hour"), C("orders", "sum"), C("subtotal", "sum"), C("total", "sum"), C("avg_order", "avg")], NotVoided, ["hour"], [Asc("hour")]), ["branch", "weekday"]),
        new("sales_weekday", "sales", "Sales by day of week", "المبيعات حسب أيام الأسبوع",
            "Which days sell most.", "أي الأيام أكثر مبيعاً.", "Day of week, orders, total, average order.", "اليوم، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("weekday"), C("orders", "sum"), C("subtotal", "sum"), C("total", "sum"), C("avg_order", "avg")], NotVoided, ["weekday"], [Desc("total")]), ["branch"]),
        new("sales_detail", "sales", "Sales register", "سجل المبيعات",
            "Every invoice in the period with its status, for checking and reconciliation. Subtotals per day.", "كل فاتورة في الفترة مع حالتها للتدقيق والمطابقة، مع مجموع لكل يوم.",
            "Invoice, date and time, branch, cashier, customer, status, payment methods, discount, VAT, total.", "الفاتورة، الوقت، الفرع، الكاشير، العميل، الحالة، طرق الدفع، الخصم، الضريبة، الإجمالي.",
            new("sales", [C("invoice_no"), C("sold_at"), C("branch"), C("cashier"), C("customer"), C("order_type"), C("status"), C("payment_methods"), C("discount"), C("tax"), C("total")],
                null, null, [Asc("sold_at")], "date"), ["branch", "cashier", "status", "order_type"]),
        new("sales_by_order_type", "sales", "Sales by order type", "المبيعات حسب نوع الطلب",
            "Dine-in, takeaway and delivery side by side.", "المحلي والسفري والتوصيل جنباً إلى جنب.", "Order type, orders, total, average order.", "نوع الطلب، الطلبات، الإجمالي، متوسط الطلب.",
            new("sales", [C("order_type"), C("orders", "sum"), C("subtotal", "sum"), C("total", "sum"), C("avg_order", "avg")], NotVoided, ["order_type"], [Desc("total")]), ["branch"], NeedsOrderTypes: true),
        new("sales_monthly", "sales", "Monthly sales", "المبيعات الشهرية",
            "Month by month totals, to compare months.", "إجماليات كل شهر للمقارنة بين الأشهر.", "Month, invoices, net (excl. VAT), discounts, VAT, total, average order.", "الشهر، الفواتير، الصافي، الخصومات، الضريبة، الإجمالي، متوسط الطلب.",
            new("sales", [C("month"), C("orders", "sum"), C("subtotal", "sum"), C("discount", "sum"), C("tax", "sum"), C("total", "sum"), C("avg_order", "avg")], NotVoided, ["month"], [Asc("month")]), ["branch"]),

        new("products_top", "products", "Best-selling products and services", "الأصناف الأكثر مبيعاً",
            "What sells most. Profit is on sales excluding VAT, and only where a cost is recorded (blank = cost not recorded).", "ما يُباع أكثر. الربح على المبيعات بدون الضريبة وحيث التكلفة مسجلة فقط (فارغ = التكلفة غير مسجلة).",
            "Product, kind, quantity, sales incl. VAT, net excl. VAT, cost, gross profit, margin %.", "الصنف، النوع، الكمية، المبيعات شاملة، الصافي، التكلفة، الربح، الهامش.",
            new("sale_lines", [C("item"), C("kind"), C("category"), C("quantity", "sum"), C("total", "sum"), C("net", "sum"), C("cost", "sum"), C("profit", "sum"), C("margin_pct", "avg")], NotVoided, ["item", "kind", "category"], [Desc("total")]),
            ["branch", "category"]),
        new("products_by_category", "products", "Sales by category", "المبيعات حسب الفئة",
            "Which categories bring in the money. Items without a category are under Uncategorized.", "أي الفئات تحقق الإيرادات. الأصناف بدون فئة تحت \"بدون فئة\".",
            "Category, quantity, sales incl. VAT, net excl. VAT, gross profit, margin %.", "الفئة، الكمية، المبيعات شاملة، الصافي، الربح، الهامش.",
            new("sale_lines", [C("category"), C("quantity", "sum"), C("total", "sum"), C("net", "sum"), C("profit", "sum"), C("margin_pct", "avg")], NotVoided, ["category"], [Desc("total")]), ["branch"]),
        new("products_slow", "products", "Slow sellers (no sales in the period)", "الأصناف الراكدة (بدون مبيعات في الفترة)",
            "Active items that did not sell at all in the chosen period, with when they last sold and the stock money tied up in them. Anything that sold is left out.",
            "الأصناف النشطة التي لم يُبع منها شيء في الفترة المختارة، مع آخر بيع وقيمة المخزون المحجوزة فيها. ما بيع منه لا يظهر.",
            "Product, kind, category, last sold, days since, in stock, stock value.", "الصنف، النوع، الفئة، آخر بيع، الأيام منذ، المخزون، قيمة المخزون.",
            new("products", [C("item"), C("kind"), C("category"), C("last_sold"), C("days_since_sale"), C("stock"), C("stock_value")],
                And(Op("active", "is_true"), Op("qty_sold", "eq", 0)), null, [Desc("stock_value"), Asc("item")]), ["category", "kind"]),
        new("products_price_list", "products", "Price list and margins", "قائمة الأسعار والهوامش",
            "Every product with its price, cost and margin per unit. Prices and margins are per item and never added up; a blank cost means none was recorded; a SKU used twice is flagged.",
            "كل صنف بسعره وتكلفته وهامش الوحدة. الأسعار والهوامش لكل صنف ولا تُجمع؛ التكلفة الفارغة تعني أنها غير مسجلة؛ الرمز المكرر مُعلَّم.",
            "Product, SKU, SKU used twice, kind, category, price, cost, margin, margin %, status.", "الصنف، الرمز، مكرر، النوع، الفئة، السعر، التكلفة، الهامش، النسبة، الحالة.",
            new("products", [C("item"), C("sku"), C("duplicate_sku"), C("kind"), C("category"), C("price"), C("cost"), C("margin"), C("margin_pct"), C("status")], null, null, [Asc("category"), Asc("item")]), ["category", "status", "kind"]),

        new("payments_by_method", "payments", "Payments by method", "المدفوعات حسب الطريقة",
            "How customers paid: cash, card, credit. A payment is one tender: an invoice paid part card, part cash counts once in Invoices and twice in Payments.",
            "كيف دفع العملاء: نقداً، بطاقة، آجل. الدفعة طريقة واحدة: فاتورة مدفوعة بطاقة ونقداً تُحسب مرة في الفواتير ومرتين في الدفعات.",
            "Method, payments, invoices, amount.", "الطريقة، الدفعات، الفواتير، المبلغ.",
            new("payments", [C("method"), C("payments", "sum"), new("invoice_no", "Invoices", "count_distinct"), C("amount", "sum")], NotVoided, ["method"], [Desc("amount")]), ["branch", "cashier"]),
        new("payments_daily", "payments", "Daily collections", "التحصيل اليومي",
            "Each day's collections per payment method, to match the bank and the drawer.", "تحصيل كل يوم لكل طريقة دفع للمطابقة مع البنك والصندوق.",
            "Date, method, amount, with a subtotal per day.", "التاريخ، الطريقة، المبلغ، مع مجموع لكل يوم.",
            new("payments", [C("date"), C("method"), C("payments", "sum"), C("amount", "sum")], NotVoided, ["date", "method"], [Asc("date"), Asc("method")], "date"), ["branch", "method"]),
        new("payments_detail", "payments", "Payment register", "سجل المدفوعات",
            "Every payment (tender) with its reference; split payments are flagged. Card amounts are what was taken at the till, not what the bank has settled.",
            "كل دفعة مع مرجعها؛ الدفع المجزأ مُعلَّم. مبالغ البطاقة هي ما أُخذ في نقطة البيع لا ما سوّاه البنك.",
            "Date and time, invoice, payment no., split, branch, cashier, method, amount, reference.", "الوقت، الفاتورة، رقم الدفعة، مجزأ، الفرع، الكاشير، الطريقة، المبلغ، المرجع.",
            new("payments", [C("sold_at"), C("invoice_no"), C("payment_no"), C("split"), C("branch"), C("cashier"), C("method"), C("amount"), C("reference")], NotVoided, null, [Asc("sold_at")], "method"), ["branch", "method", "cashier"]),

        new("customers_top", "customers", "Top customers", "أفضل العملاء",
            "Who spends most, and when they last came.", "من ينفق أكثر ومتى كانت آخر زيارة.", "Customer, mobile, orders, spent, average order, last visit.", "العميل، الجوال، الطلبات، المشتريات، متوسط الطلب، آخر زيارة.",
            new("customers", [C("customer"), C("phone"), C("orders"), C("spent"), C("avg_ticket"), C("last_visit")], Op("orders", "gt", 0), null, [Desc("spent")]), []),
        new("customers_list", "customers", "Customer list", "قائمة العملاء",
            "All customers with their contact details and credit limits.", "كل العملاء مع بيانات التواصل وحدود الائتمان.", "Customer, mobile, email, VAT number, credit limit, since.", "العميل، الجوال، البريد، الرقم الضريبي، حد الائتمان، منذ.",
            new("customers", [C("customer"), C("phone"), C("email"), C("vat_number"), C("credit_limit"), C("status"), C("since")], null, null, [Asc("customer")]), ["status"]),

        new("stock_levels", "inventory", "Stock levels and value", "مستويات المخزون وقيمته",
            "What is in stock and what it is worth at cost.", "ما في المخزون وقيمته بالتكلفة.", "Product, category, in stock, minimum, stock status, stock value. A snapshot of now: the period does not change it.", "الصنف، الفئة، المخزون، الحد الأدنى، الحالة، القيمة. لقطة للوضع الحالي: الفترة لا تغيره.",
            new("products", [C("item"), C("category"), C("stock"), C("min_stock"), C("stock_status"), C("stock_value")], Op("tracked", "is_true"), null, [Asc("category"), Asc("item")], "category"), ["category"]),
        new("stock_low", "inventory", "Low stock", "المخزون المنخفض",
            "Products at or under their minimum: what to reorder.", "الأصناف عند الحد الأدنى أو أقل: ما يجب إعادة طلبه.", "Product, in stock, minimum, unit, stock status. A snapshot of now.", "الصنف، المخزون، الحد الأدنى، الوحدة، الحالة. لقطة للوضع الحالي.",
            new("products", [C("item"), C("category"), C("stock"), C("min_stock"), C("unit"), C("stock_status")], And(Op("tracked", "is_true"), Op("low_stock", "is_true")), null, [Asc("stock")]), ["category"]),
        new("stock_movements", "inventory", "Stock movements", "حركات المخزون",
            "Every stock change: sales, purchases, counts and adjustments.", "كل تغيير في المخزون: مبيعات، مشتريات، جرد، تعديلات.",
            "Date and time, product, movement, in, out, balance after, value at cost, reference, reason, by. Balances are per line and never added up.", "الوقت، الصنف، الحركة، الوارد، الصادر، الرصيد، القيمة، المرجع، السبب، بواسطة. الأرصدة لكل سطر ولا تُجمع.",
            new("stock_movements", [C("occurred_at"), C("item"), C("kind"), C("qty_in"), C("qty_out"), C("balance_after"), C("value"), C("reference"), C("note"), C("actor")], null, null, [Asc("occurred_at")]), ["item", "kind"]),

        new("employees_sales", "employees", "Sales by employee", "المبيعات حسب الموظف",
            "Orders and sales each employee took at the till.", "الطلبات والمبيعات التي سجلها كل موظف.", "Employee, role, orders, sales, average order, discounts, voids.", "الموظف، الدور، الطلبات، المبيعات، المتوسط، الخصومات، الإلغاءات.",
            new("employees", [C("employee"), C("role"), C("orders"), C("sales"), C("avg_ticket"), C("discounts"), C("voids")], Op("orders", "gt", 0), null, [Desc("sales")]), ["role"]),
        new("employees_served", "employees", "Service performance (served by)", "أداء الخدمة",
            "Who did the work (not who took the payment), for barbers, salons and commission. Only service lines count (products are not services), by who did each line, net of returns. Services with no provider are shown as Unassigned.", "من قدّم الخدمة (لا من استلم الدفع) للحلاقين والصالونات والعمولات. تُحسب بنود الخدمات فقط (المنتجات ليست خدمات) حسب من قدّم كل بند وبعد المرتجعات. الخدمات بدون مقدّم تظهر كـ\"غير محدد\".", "Employee, orders, services performed / returned / net (units and SAR).", "الموظف، الطلبات، الخدمات المقدّمة / المرتجعة / الصافي (وحدات وريال).",
            new("employees", [C("employee"), C("served"), C("service_units"), C("returned_units"), C("net_units"), C("served_sales"), C("returned_sales"), C("net_served_sales")], Op("service_units", "gt", 0), null, [Desc("net_served_sales")]), []),

        new("branch_performance", "branches", "Branch performance", "أداء الفروع",
            "Branches side by side: orders, sales, refunds, net.", "الفروع جنباً إلى جنب: الطلبات، المبيعات، المرتجعات، الصافي.",
            "Branch, orders, sales, average order, discounts, VAT, voids, refunds, net.", "الفرع، الطلبات، المبيعات، المتوسط، الخصومات، الضريبة، الإلغاءات، المرتجعات، الصافي.",
            new("branches", [C("branch"), C("orders"), C("sales"), C("avg_ticket"), C("discounts"), C("tax"), C("voids"), C("refunds"), C("net")], null, null, [Desc("sales")]), []),

        new("refunds", "adjustments", "Refunds", "المرتجعات",
            "Every credit note — item returns and full cancellations — with its type and reason (matches ZATCA Detail).", "كل إشعار دائن — المرتجعات والإلغاءات الكاملة — مع نوعه وسببه (يطابق تفاصيل زاتكا).", "Credit note, type, invoice, date, branch, refunded as, total, reason, by.", "الإشعار، النوع، الفاتورة، التاريخ، الفرع، طريقة الاسترداد، الإجمالي، السبب، بواسطة.",
            new("refunds", [C("note_no"), C("type"), C("invoice_no"), C("issued_at"), C("branch"), C("method"), C("total"), C("reason"), C("issued_by")], null, null, [Asc("issued_at")], "date"), ["branch", "method", "type"]),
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
            "Day, branch, opened/closed by, status, orders, sales, opening cash, cash sales, cash refunds, cash in/out, expected, counted, difference, reason. An open day shows what the drawer should hold now; counted and difference come at close.", "اليوم، الفرع، الفتح/الإغلاق، الطلبات، المبيعات، الافتتاحي، المتوقع، المعدود، الفرق، السبب.",
            new("sessions", [C("session_no"), C("business_date"), C("branch"), C("opened_by"), C("closed_by"), C("status"), C("orders"), C("sales"), C("opening"), C("cash_sales"), C("cash_refunds"), C("cash_in_out"), C("expected"), C("counted"), C("difference"), C("difference_reason")],
                null, null, [Asc("business_date")]), ["branch", "status"]),
        new("cash_differences", "closing", "Cash differences", "الفروقات النقدية",
            "Only the days where counted cash did not match.", "الأيام التي لم يطابق فيها النقد المعدود فقط.", "Day, branch, closed by, expected, counted, difference, reason.", "اليوم، الفرع، أغلقه، المتوقع، المعدود، الفرق، السبب.",
            new("sessions", [C("business_date"), C("branch"), C("closed_by"), C("expected"), C("counted"), C("difference"), C("difference_reason")], Op("has_difference", "is_true"), null, [Asc("business_date")]),
            ["branch"]),
    ];

    public static GenericReport? Find(string key) => All.FirstOrDefault(r => r.Key == key);
}
