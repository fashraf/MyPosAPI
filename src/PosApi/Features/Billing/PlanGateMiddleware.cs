using System.Text.RegularExpressions;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// The plan checks that cannot be left to the screen. Reads are never blocked (past records stay viewable,
/// printable and exportable); these writes are:
/// - a sale: after a paid period ends (except the shift open at the end, for GraceHours), or past the Free cap;
/// - opening a shift: after a paid period ends;
/// - writes for features the plan does not include (expenses, purchasing and stock counts, credit collections,
///   commission rules), and a new branch past the plan's branch limit.
/// Answers 402 with a code the app turns into a clear message and an upgrade button.
/// </summary>
public sealed partial class PlanGateMiddleware(RequestDelegate next)
{
    private static readonly (Regex Path, string Feature)[] FeatureRoutes =
    [
        (Expenses(), "inventory_expenses"),
        (Purchasing(), "purchasing"),
        (Collect(), "credit_sales"),
        (Commission(), "profit_reports"),
    ];

    public async Task InvokeAsync(HttpContext http, ControlStore control, IDb db)
    {
        var tenant = TenantContext.Current;
        var method = http.Request.Method;
        var path = http.Request.Path.Value ?? "";
        var p = http.Request.Path;
        /* Whole path segments: "/api/sales" must not count as "/api/sa". */
        if (tenant is null || HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)
            || !p.StartsWithSegments("/api") || p.StartsWithSegments("/api/sa") || p.StartsWithSegments("/api/auth")
            || p.StartsWithSegments("/api/business/billing") || http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }
        var ct = http.RequestAborted;
        SubscriptionState s;
        try { s = await Subscriptions.ForAsync(control, tenant.Id, ct); }
        catch (InvalidOperationException) { await next(http); return; }

        if (HttpMethods.IsPost(method) && path is "/api/sales")
        {
            if (s.Status == "expired" && !await Subscriptions.InGraceShiftAsync(db, s, ct)) { await Refuse(http, "subscription_expired", null, s); return; }
            if (s.Limits.SalesPerYear is { } cap && s.Status == "free" && await Subscriptions.SalesThisYearAsync(db, ct) >= cap) { await Refuse(http, "sales_cap_reached", null, s); return; }
        }
        else if (HttpMethods.IsPost(method) && path is "/api/restaurant-sessions/open" or "/api/finance/drawer/open")
        {
            if (!s.CanOpenShift && !s.Suspended) { await Refuse(http, "subscription_expired", null, s); return; }
        }
        else if (HttpMethods.IsPost(method) && path is "/api/branches" && s.Limits.Branches is { } maxBranches)
        {
            await using var c = await db.OpenAsync(ct);
            if (await db.Query(c).Query("core.branch").CountAsync<int>(cancellationToken: ct) >= maxBranches) { await Refuse(http, "plan_limit", "branches", s); return; }
        }
        else
        {
            foreach (var (rx, feature) in FeatureRoutes)
                if (rx.IsMatch(path) && !s.Has(feature)) { await Refuse(http, "plan_required", feature, s); return; }
        }
        await next(http);
    }

    private static Task Refuse(HttpContext http, string code, string? feature, SubscriptionState s)
    {
        var name = feature is null ? null : Plans.Catalogue.FirstOrDefault(f => f.Key == feature);
        var (en, ar) = code switch
        {
            "subscription_expired" => ("Your subscription has ended. Renew it, or continue on the Free plan, to open a new shift and sell. Past records can still be viewed, printed and exported.",
                                       "انتهى اشتراكك. جدّده أو تابع على الخطة المجانية لفتح وردية جديدة والبيع. يمكنك عرض السجلات السابقة وطباعتها وتصديرها."),
            "sales_cap_reached" => ($"The Free plan allows {s.Limits.SalesPerYear:N0} sales a year, and they are used up. Upgrade to keep selling.",
                                    $"تسمح الخطة المجانية بـ {s.Limits.SalesPerYear:N0} عملية بيع في السنة وقد استُنفدت. قم بالترقية لمتابعة البيع."),
            "plan_limit" => ($"Your plan ({s.PlanNameEn}) allows {s.Limits.Branches} branch(es). Upgrade to add more.", $"خطتك ({s.PlanNameAr}) تسمح بـ {s.Limits.Branches} فرع. قم بالترقية لإضافة المزيد."),
            _ => ($"\"{name?.En}\" is not in your plan ({s.PlanNameEn}). Upgrade to use it.", $"«{name?.Ar}» غير متاحة في خطتك ({s.PlanNameAr}). قم بالترقية لاستخدامها."),
        };
        http.Response.StatusCode = StatusCodes.Status402PaymentRequired;
        return http.Response.WriteAsJsonAsync(new { code, feature, plan = s.PlanCode, status = s.Status, message = en, messageEn = en, messageAr = ar });
    }

    [GeneratedRegex(@"^/api/expenses(/|$)")] private static partial Regex Expenses();
    [GeneratedRegex(@"^/api/(inventory/purchases|inventory/items/[^/]+/adjust|stock/receive|stock/adjust)$")] private static partial Regex Purchasing();
    [GeneratedRegex(@"^/api/customers/[^/]+/collect$")] private static partial Regex Collect();
    [GeneratedRegex(@"^/api/finance/commission-rules(/|$)")] private static partial Regex Commission();
}
