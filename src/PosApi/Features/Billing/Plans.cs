using System.Globalization;
using System.Text.Json;
using PosApi.Features.Settings;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>A feature a plan can include. The keys are fixed (code and screens use them); the names are shown to people.</summary>
public sealed record FeatureDef(string Key, string En, string Ar);

/// <summary>What a plan allows. Null = no limit.</summary>
public sealed record PlanLimits(int? Branches, int? Registers, int? SalesPerYear);

public sealed record Plan(string Code, string NameEn, string NameAr, string? DescriptionEn, string? DescriptionAr, long? MonthlyH, long? AnnualH,
    HashSet<string> Features, PlanLimits Limits, int Sort, bool IsActive, bool IsPublic, long? PriceId)
{
    public bool IsFree => (MonthlyH ?? 0) == 0 && (AnnualH ?? 0) == 0;
    public long? PriceFor(string cycle) => cycle == "annual" ? AnnualH : MonthlyH;
}

public sealed record BillingConfig
{
    public int TrialDays { get; init; } = 15;
    public string TrialPlan { get; init; } = "Management";
    public string FreePlan { get; init; } = "Free";
    /// <summary>After a paid period ends, the shift that was open may keep selling this long.</summary>
    public int GraceHours { get; init; } = 24;
    /// <summary>Renewing within this many days after the end still keeps the old (locked) price.</summary>
    public int KeepPriceDays { get; init; } = 7;
    public string Mode { get; init; } = "test";              // test | live (which Moyasar keys are in use)
    public string? PublishableKey { get; init; }
    public string Currency { get; init; } = "SAR";
    /// <summary>Address customers come back to after paying, e.g. https://pos.nazad.sa. Empty = the page they paid from.</summary>
    public string? ReturnBaseUrl { get; init; }
    /// <summary>form = Moyasar's payment form inside POSMAIN (choose the methods below); invoice = Moyasar's own invoice page.</summary>
    public string CheckoutMode { get; init; } = "form";
    /// <summary>creditcard (mada, Visa, Mastercard, Amex), applepay, stcpay.</summary>
    public string[] Methods { get; init; } = ["creditcard", "applepay", "stcpay"];
    /// <summary>Card networks the form accepts.</summary>
    public string[] Networks { get; init; } = ["mada", "visa", "mastercard"];
    /// <summary>The name on the Apple Pay sheet.</summary>
    public string ApplePayLabel { get; init; } = "Nazad";
    /// <summary>Apple Pay domain association file from Moyasar (Settings → Apple Pay Domains), served at
    /// /.well-known/apple-developer-merchantid-domain-association on every POSMAIN address.</summary>
    public string? ApplePayAssociation { get; init; }
}

public static class Plans
{
    public const string ConfigKey = "billing.config", SecretKey = "billing.moyasar_secret_enc", WebhookKey = "billing.moyasar_webhook_enc", VerificationKey = "billing.moyasar_webhook_verification", Purpose = "billing";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The rows of the plan comparison, in order. "Sales without an annual cap" is a limit (SalesPerYear), not a key.</summary>
    public static readonly FeatureDef[] Catalogue =
    [
        new("demo", "Demo with sample data", "تجربة ببيانات نموذجية"),
        new("pos", "Live sales", "البيع المباشر"),
        new("receipts", "Receipts, returns & shift closing", "الإيصالات والمرتجعات وإغلاق الوردية"),
        new("past_sales", "View past sales", "عرض المبيعات السابقة"),
        new("inventory_expenses", "Basic inventory & expenses", "المخزون الأساسي والمصروفات"),
        new("owner_summary", "Daily owner summary & data export", "ملخص يومي للمالك وتصدير البيانات"),
        new("staff_permissions", "Advanced staff permissions", "صلاحيات متقدمة للموظفين"),
        new("purchasing", "Purchases, suppliers & stock counts", "المشتريات والموردون وجرد المخزون"),
        new("credit_sales", "Credit sales & collections", "البيع الآجل والتحصيل"),
        new("profit_reports", "Profit & commission reports", "تقارير الأرباح والعمولات"),
        new("renewals_backup", "Renewal reminders & cloud backup", "تذكير التجديد والنسخ الاحتياطي السحابي"),
    ];
    public static readonly string[] Base = ["demo", "pos", "receipts", "past_sales"];
    public static readonly string[] All = Catalogue.Select(f => f.Key).ToArray();

    public static async Task<BillingConfig> ConfigAsync(ControlStore control, CancellationToken ct)
    {
        var raw = await PlatformSettings.GetAsync(control, ConfigKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return new BillingConfig();
        try { return JsonSerializer.Deserialize<BillingConfig>(raw, Json) ?? new BillingConfig(); } catch (JsonException) { return new BillingConfig(); }
    }

    public static async Task<List<Plan>> AllAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var rows = (await q.Query("control.plan").OrderBy("sort").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var prices = (await q.Query("control.plan_price").Where("effective_from_utc", "<=", DateTime.UtcNow).OrderByDesc("effective_from_utc").OrderByDesc("price_id")
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        return rows.Select(r =>
        {
            var code = (string)r["code"]!;
            var price = prices.FirstOrDefault(p => (string)p["plan_code"]! == code);
            return new Plan(code, (r["name"] as string) ?? code, (r["name_ar"] as string) ?? (r["name"] as string) ?? code, r["description"] as string, r["description_ar"] as string,
                price is null ? L(r["monthly_h"]) : L(price["monthly_h"]), price is null ? L(r["annual_h"]) : L(price["annual_h"]),
                Keys(r["feature_keys"] as string, code), Limits(r["limits_json"] as string), Convert.ToInt32(r["sort"] ?? 0),
                Convert.ToBoolean(r["is_active"] ?? true), Convert.ToBoolean(r["is_public"] ?? false), price is null ? null : Convert.ToInt64(price["price_id"]));
        }).ToList();
    }

    public static async Task<Plan?> FindAsync(ControlStore control, string? code, CancellationToken ct) =>
        code is null ? null : (await AllAsync(control, ct)).FirstOrDefault(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase));

    private static long? L(object? v) => v is null ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);

    /// <summary>Older plans (before feature keys) get everything, so nobody loses a feature they had.</summary>
    private static HashSet<string> Keys(string? json, string code)
    {
        if (string.IsNullOrWhiteSpace(json)) return [.. All];
        try { return [.. (JsonSerializer.Deserialize<string[]>(json) ?? []).Where(All.Contains)]; } catch (JsonException) { return [.. All]; }
    }

    private static PlanLimits Limits(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(null, null, null);
        try
        {
            using var d = JsonDocument.Parse(json);
            int? I(string k) => d.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
            return new(I("branches"), I("registers"), I("salesPerYear"));
        }
        catch (JsonException) { return new(null, null, null); }
    }
}
