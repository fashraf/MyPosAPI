using System.Globalization;
using System.Text.Json;
using PosApi.Features.Settings;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// Runs once per platform, at start-up, after the migrations:
/// 1. the three plans from the approved proposal (Free 0; Basic 59 / 590; Management 99 / 990) with their features;
///    older plans (Trial, Pro, Enterprise) are hidden from sale but keep working for anyone still on them;
/// 2. the default reminders (editable in Ayn);
/// 3. existing clients: anyone with paid time left keeps it (and their price, locked); everyone else gets a
///    15-day trial of Management, as for a new sign-up.
/// Each step is guarded by a platform setting, so restarts and several servers do nothing twice.
/// </summary>
public sealed class BillingLaunch(IServiceProvider services, ILogger<BillingLaunch> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        var control = services.GetRequiredService<ControlStore>();
        if (!control.Options.IsMulti) return;
        try
        {
            if (await PlatformSettings.GetAsync(control, "billing.seeded", ct) is null) { await SeedPlansAsync(control, ct); await SeedRulesAsync(control, ct); await PlatformSettings.SetAsync(control, "billing.seeded", "1", "system", ct); }
            if (await PlatformSettings.GetAsync(control, "billing.launched", ct) is null) { var n = await LaunchAsync(control, ct); await PlatformSettings.SetAsync(control, "billing.launched", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), "system", ct); log.LogInformation("Billing launch: {Count} existing client(s) moved to the new plans.", n); }
        }
        catch (Exception ex) { log.LogError(ex, "Billing launch step failed; it will run again at the next start."); }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    private static string J(object o) => JsonSerializer.Serialize(o);

    public static async Task SeedPlansAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var now = DateTime.UtcNow;
        async Task Upsert(string code, string en, string ar, string descEn, string descAr, long? monthly, long? annual, string[] features, object limits, int sort)
        {
            var row = new Dictionary<string, object?>
            {
                ["name"] = en, ["name_ar"] = ar, ["description"] = descEn, ["description_ar"] = descAr, ["monthly_h"] = monthly, ["annual_h"] = annual,
                ["feature_keys"] = J(features), ["limits_json"] = J(limits), ["sort"] = sort, ["is_active"] = true, ["is_public"] = true, ["is_trial"] = false,
            };
            if (await q.Query("control.plan").Where("code", code).UpdateAsync(row, cancellationToken: ct) == 0)
            {
                row["code"] = code; row["features_json"] = "[]";
                await q.Query("control.plan").InsertAsync(row, cancellationToken: ct);
            }
            await q.Query("control.plan_price").InsertAsync(new Dictionary<string, object?>
            { ["plan_code"] = code, ["monthly_h"] = monthly, ["annual_h"] = annual, ["effective_from_utc"] = now, ["created_by"] = "launch", ["created_at_utc"] = now }, cancellationToken: ct);
        }
        await Upsert("Free", "Free", "مجانية", "1,500 sales a year", "1,500 عملية بيع في السنة", 0, 0, Plans.Base,
            new { branches = 1, registers = 1, salesPerYear = 1500 }, 0);
        await Upsert("Basic", "Basic", "أساسية", "For a single shop", "لمتجر واحد", 5900, 59000, [.. Plans.Base, "inventory_expenses", "owner_summary"],
            new { branches = 1, registers = 1, salesPerYear = (int?)null }, 1);
        await Upsert("Management", "Management", "الإدارة", "Everything to run the business", "كل ما تحتاجه لإدارة نشاطك", 9900, 99000, Plans.All,
            new { branches = 1, registers = 1, salesPerYear = (int?)null }, 2);
        /* The plans from before: no longer sold; anyone on them keeps every feature until they move. */
        await q.Query("control.plan").WhereIn("code", new[] { "Trial", "Pro", "Enterprise" }).UpdateAsync(new Dictionary<string, object?> { ["is_public"] = false }, cancellationToken: ct);
    }

    public static async Task SeedRulesAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        if (await q.Query("control.reminder_rule").ExistsAsync(cancellationToken: ct)) return;
        async Task Rule(string kind, int offset, string[] channels, string te, string ta, string be, string ba) =>
            await q.Query("control.reminder_rule").InsertAsync(new Dictionary<string, object?>
            {
                ["kind"] = kind, ["offset_value"] = offset, ["channels"] = J(channels), ["enabled"] = true, ["title_en"] = te, ["title_ar"] = ta, ["body_en"] = be, ["body_ar"] = ba,
                ["updated_by"] = "launch", ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
        await Rule("trial_ending", 3, ["email", "ayn"], "Your trial ends in {days} days", "تنتهي تجربتك خلال {days} أيام",
            "{business}: your free trial of {plan} ends on {date}. Choose a plan to keep every feature; otherwise you continue on Free and your data stays.",
            "{business}: تنتهي تجربتك المجانية لخطة {plan} في {date}. اختر خطة للاحتفاظ بكل المزايا، وإلا ستنتقل إلى الخطة المجانية مع بقاء بياناتك.");
        await Rule("trial_ending", 1, ["email", "ayn"], "Your trial ends tomorrow", "تنتهي تجربتك غدًا",
            "{business}: your free trial of {plan} ends on {date}.", "{business}: تنتهي تجربتك المجانية لخطة {plan} في {date}.");
        await Rule("expiring", 7, ["email", "ayn"], "Your subscription ends in {days} days", "ينتهي اشتراكك خلال {days} أيام",
            "{business}: your {plan} subscription ends on {date}. Renew to keep selling without a break.", "{business}: ينتهي اشتراكك في خطة {plan} في {date}. جدّد لمتابعة البيع دون انقطاع.");
        await Rule("expiring", 3, ["email", "ayn"], "Your subscription ends in {days} days", "ينتهي اشتراكك خلال {days} أيام",
            "{business}: your {plan} subscription ends on {date}. Renew to keep selling without a break.", "{business}: ينتهي اشتراكك في خطة {plan} في {date}. جدّد لمتابعة البيع دون انقطاع.");
        await Rule("expiring", 1, ["email", "sms", "ayn"], "Your subscription ends tomorrow", "ينتهي اشتراكك غدًا",
            "{business}: your {plan} subscription ends on {date}. After that no new shift can be opened until you renew.", "{business}: ينتهي اشتراكك في خطة {plan} في {date}. بعدها لا يمكن فتح وردية جديدة حتى التجديد.");
        await Rule("expired", 0, ["email", "sms", "ayn"], "Your subscription has ended", "انتهى اشتراكك",
            "{business}: your {plan} subscription ended on {date}. Renew to open new shifts. Past records stay available.", "{business}: انتهى اشتراكك في خطة {plan} في {date}. جدّد لفتح ورديات جديدة. سجلاتك السابقة متاحة.");
        await Rule("expired", 3, ["email", "ayn"], "Your subscription ended {days} days ago", "انتهى اشتراكك منذ {days} أيام",
            "{business}: renew your {plan} subscription, or continue on the Free plan.", "{business}: جدّد اشتراكك في خطة {plan} أو تابع على الخطة المجانية.");
        await Rule("sales_cap", 80, ["email", "ayn"], "You have used {used} of {cap} free sales", "استخدمت {used} من {cap} عملية بيع مجانية",
            "{business}: the Free plan allows {cap} sales a year. Upgrade to Basic to sell without a cap.", "{business}: تسمح الخطة المجانية بـ {cap} عملية بيع في السنة. قم بالترقية إلى الأساسية للبيع دون حد.");
        await Rule("sales_cap", 100, ["email", "sms", "ayn"], "Your free sales are used up", "استُنفدت عمليات البيع المجانية",
            "{business}: all {cap} free sales for this year are used. Upgrade to keep selling.", "{business}: استُخدمت كل عمليات البيع المجانية ({cap}) لهذه السنة. قم بالترقية لمتابعة البيع.");
        await Rule("no_login", 3, ["email", "ayn"], "We have not seen you for {days} days", "لم نرك منذ {days} أيام",
            "{business}: nobody has signed in for {days} days. Need help getting started? Reply to this email.", "{business}: لم يسجّل أحد الدخول منذ {days} أيام. هل تحتاج مساعدة للبدء؟ رُد على هذه الرسالة.");
    }

    public static async Task<int> LaunchAsync(ControlStore control, CancellationToken ct)
    {
        var cfg = await Plans.ConfigAsync(control, ct);
        var plans = await Plans.AllAsync(control, ct);
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var rows = (await q.Query("control.tenant").WhereNot("status", "deleted").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var now = DateTime.UtcNow;
        var n = 0;
        foreach (var r in rows)
        {
            var id = Convert.ToInt64(r["tenant_id"]);
            var ends = r["subscription_ends"] as DateTime?;
            var code = r["plan_code"] as string;
            var paidTimeLeft = r["is_trial"] is not true && ends > now && code is not null && code != "Trial" && plans.FirstOrDefault(p => p.Code == code) is { IsFree: false };
            Dictionary<string, object?> values;
            string detail;
            if (paidTimeLeft)
            {
                var mapped = code is "Pro" or "Enterprise" ? "Management" : code!;
                var cycle = (r["billing_cycle"] as string) is "annual" ? "annual" : "monthly";
                var old = r["mrr_h"] is null ? (long?)null : Convert.ToInt64(r["mrr_h"]);
                values = new() { ["plan_code"] = mapped, ["billing_cycle"] = cycle, ["locked_price_h"] = old is > 0 ? (cycle == "annual" ? old * 12 : old) : null, ["locked_cycle"] = cycle };
                detail = $"Kept paid time until {ends:yyyy-MM-dd} on {mapped} (was {code})";
            }
            else
            {
                values = new()
                {
                    ["plan_code"] = cfg.TrialPlan, ["is_trial"] = true, ["trial_days"] = cfg.TrialDays, ["billing_cycle"] = null,
                    ["subscription_starts"] = now, ["subscription_ends"] = now.AddDays(cfg.TrialDays), ["mrr_h"] = 0,
                };
                detail = $"{cfg.TrialDays}-day {cfg.TrialPlan} trial (new plans launched; was {code ?? "none"})";
            }
            values["updated_at_utc"] = now;
            await q.Query("control.tenant").Where("tenant_id", id).UpdateAsync(values, cancellationToken: ct);
            await q.Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
            { ["tenant_id"] = id, ["kind"] = "subscription.launch", ["detail"] = detail, ["actor"] = "system", ["at_utc"] = now, ["result"] = "success" }, cancellationToken: ct);
            Subscriptions.Forget(id);
            n++;
        }
        control.Forget();
        return n;
    }
}
