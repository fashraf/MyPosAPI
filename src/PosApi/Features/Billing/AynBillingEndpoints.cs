using System.Globalization;
using System.Text.Json;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Features.Settings;
using PosApi.Observability;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

public sealed record BillingSettingsBody(BillingConfig? Config, string? SecretKey, string? WebhookSecret, bool? ClearSecret);
public sealed record PlanBody(string? Code, string? NameEn, string? NameAr, string? DescriptionEn, string? DescriptionAr, List<string>? Features,
    PlanLimits? Limits, long? MonthlyH, long? AnnualH, bool? IsActive, bool? IsPublic, int? Sort);
public sealed record CouponBody(string? Code, string? Kind, decimal? Value, List<string>? Plans, List<string>? Cycles, DateTime? StartsUtc, DateTime? ExpiresUtc,
    int? MaxUses, bool? OncePerClient, bool? IsActive, string? Note);
public sealed record DiscountBody(decimal? Pct, long? PriceH, DateTime? EndsUtc, string? Note);
public sealed record DaysBody(int? Days, string? Reason);
public sealed record SetPlanBody(string? Plan, string? Cycle, DateTime? EndsUtc, bool? Trial, string? Reason);
public sealed record RuleBody(string? Kind, int? Offset, List<string>? Channels, bool? Enabled, string? TitleEn, string? TitleAr, string? BodyEn, string? BodyAr);

/// <summary>Ayn → Billing: Moyasar keys, plans and prices, coupons, each client's subscription, reminders.</summary>
public static class AynBillingEndpoints
{
    public static readonly string[] RuleKinds = ["trial_ending", "expiring", "expired", "sales_cap", "no_login"];

    public static void MapAynBilling(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa/billing").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));

        g.MapGet("/settings", (ControlStore control, IConfiguration config, HttpContext http, CancellationToken ct) => SettingsAsync(control, config, http, ct, null));
        g.MapPut("/settings", async (BillingSettingsBody b, ControlStore control, IConfiguration config, ICurrentUser u, HttpContext http, IHttpClientFactory hf, CancellationToken ct) =>
        {
            var secret = b.SecretKey is null ? null : Clean(b.SecretKey);
            var current = await Plans.ConfigAsync(control, ct);
            if (b.Config is { } cfg)
            {
                if (cfg.TrialDays is < 0 or > 365 || cfg.GraceHours is < 0 or > 168 || cfg.KeepPriceDays is < 0 or > 365) return Fail(422, "Trial 0–365 days, grace 0–168 hours, keep-price 0–365 days.");
                var pk = cfg.PublishableKey is null ? null : Clean(cfg.PublishableKey);
                if (pk is { Length: > 0 } && !KeyOk(pk, "pk_")) return Fail(422, "The publishable key looks wrong. Copy it again from Moyasar → Settings → API Keys: it starts with pk_test_ or pk_live_ and has no spaces or dots.");
                if (cfg.ReturnBaseUrl is { Length: > 0 } rb && (!Uri.TryCreate(rb.Trim(), UriKind.Absolute, out var ru) || ru.Scheme != "https" && ru.Host is not ("localhost" or "127.0.0.1")))
                    return Fail(422, "The return address must be a full https address, e.g. https://pos.wateeq.com.");
                var methods = (cfg.Methods ?? []).Where(x => x is "creditcard" or "applepay" or "stcpay").Distinct().ToArray();
                var networks = (cfg.Networks ?? []).Where(x => x is "mada" or "visa" or "mastercard" or "amex").Distinct().ToArray();
                if (methods.Length == 0) return Fail(422, "Choose at least one payment method.");
                if (methods.Contains("creditcard") && networks.Length == 0) return Fail(422, "Choose at least one card network (mada, Visa, Mastercard, Amex).");
                if (cfg.ApplePayAssociation is { Length: > 20000 }) return Fail(422, "The Apple Pay file is too long. Paste the file Moyasar gives (Settings → Apple Pay Domains → Download).");
                cfg = cfg with
                {
                    PublishableKey = pk, ReturnBaseUrl = cfg.ReturnBaseUrl?.Trim().TrimEnd('/') is { Length: > 0 } r ? r : null, Methods = methods, Networks = networks,
                    CheckoutMode = cfg.CheckoutMode == "invoice" ? "invoice" : "form", ApplePayLabel = string.IsNullOrWhiteSpace(cfg.ApplePayLabel) ? "Nazad" : cfg.ApplePayLabel.Trim(),
                    ApplePayAssociation = string.IsNullOrWhiteSpace(cfg.ApplePayAssociation) ? null : cfg.ApplePayAssociation.Trim(),
                };
                current = cfg;
            }
            if (secret is { Length: > 0 } && !KeyOk(secret, "sk_")) return Fail(422, "The secret key looks wrong. Copy it again from Moyasar → Settings → API Keys: it starts with sk_test_ or sk_live_ and has no spaces or dots.");
            var storedSecret = secret is { Length: > 0 } ? secret : await Billing.SecretKeyAsync(control, config, ct);
            if (current.PublishableKey is { Length: > 0 } p2 && storedSecret is { Length: > 0 } && b.ClearSecret != true && Mode(p2) != Mode(storedSecret))
                return Fail(422, $"The publishable key is a {Mode(p2)} key but the secret key is a {Mode(storedSecret)} key. Use both test keys or both live keys.");
            if (b.Config is not null) await PlatformSettings.SetAsync(control, Plans.ConfigKey, JsonSerializer.Serialize(current with { Mode = storedSecret is null ? current.Mode : Mode(storedSecret) }, Plans.Json), u.Username, ct);
            if (b.ClearSecret == true) await PlatformSettings.SetAsync(control, Plans.SecretKey, null, u.Username, ct);
            else if (secret is { Length: > 0 }) await PlatformSettings.SetAsync(control, Plans.SecretKey, SecretBox.Protect(secret, config, Plans.Purpose), u.Username, ct);
            if (!string.IsNullOrWhiteSpace(b.WebhookSecret))
                await PlatformSettings.SetAsync(control, Plans.WebhookKey, SecretBox.Protect(b.WebhookSecret.Trim(), config, Plans.Purpose), u.Username, ct);
            await control.LogAsync(null, "billing_settings", "Billing settings changed (keys not logged)", u.Username, ct);
            /* A new secret key is tried with Moyasar straight away, so a wrong key shows here and not at a customer's checkout. */
            object? keyCheck = null;
            if (secret is { Length: > 0 })
            {
                var (ok, httpStatus, message) = await Moyasar.TestAsync(control, Http(hf), secret, "Ayn: " + u.Username, ct);
                keyCheck = new { ok, httpStatus, message };
            }
            return await SettingsAsync(control, config, http, ct, keyCheck);
        });
        g.MapPost("/test-connection", async (ControlStore control, IConfiguration config, IHttpClientFactory hf, ICurrentUser u, CancellationToken ct) =>
        {
            var secret = await Billing.SecretKeyAsync(control, config, ct);
            if (secret is null) return Results.Ok(new { ok = false, httpStatus = 0, message = "No secret key saved yet." });
            var (ok, httpStatus, message) = await Moyasar.TestAsync(control, Http(hf), secret, "Ayn: " + u.Username, ct);
            return Results.Ok(new { ok, httpStatus, message });
        });
        g.MapGet("/invoices/{invoiceId:long}/timeline", async (long invoiceId, ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var inv = (await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (inv is null) return Results.NotFound();
            var rows = (await control.Query(c).Query("control.billing_event").Where("invoice_id", invoiceId).OrderBy("event_id").Limit(500).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return Results.Ok(new { invoice = BillingEndpoints.InvoiceView(inv), steps = rows.Select(r => Log.View(r, true)) });
        });
        /* The payment log: every step on every invoice (and key tests, webhooks that matched nothing), newest first. */
        /* The payments report: what happened to every payment in the period (paid, processing, failed, cancelled), why
           the failures failed, whose side, and the fix; by day. Used by Billing → Payments and the Ayn overview. */
        g.MapGet("/report", async (int? days, ControlStore control, CancellationToken ct) => Results.Ok(await ReportAsync(control, Math.Clamp(days ?? 30, 1, 366), ct)));
        g.MapGet("/report.csv", async (int? days, ControlStore control, CancellationToken ct) =>
        {
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 30, 1, 366));
            await using var c = await control.OpenAsync(ct);
            var rows = (await control.Query(c).Query("control.billing_invoice").Where("created_at_utc", ">=", since).OrderByDesc("invoice_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            var names = (await control.Query(c).Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .ToDictionary(r => Convert.ToInt64(r["tenant_id"]), r => r["name"] as string ?? "");
            const string DQ = "\u0022";
            string Q(object? v) { var s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""; return s.Contains(',') || s.Contains(DQ) || s.Contains('\n') ? DQ + s.Replace(DQ, DQ + DQ) + DQ : s; }
            var sb = new System.Text.StringBuilder("invoice,receipt,client_id,client,plan,cycle,amount_sar,outcome,attempts,reason,whose_side,quick_fix,method,card,bank_reference,moyasar_payment,created_utc,paid_utc,cancel_reason\n");
            foreach (var r in rows)
            {
                var tid = Convert.ToInt64(r["tenant_id"]);
                var d = r["failure_code"] is string fc && (string?)r["status"] != "paid" ? PaymentDiagnosis.Of(fc) : null;
                sb.AppendJoin(',', new[] { Q(r["invoice_id"]), Q(r["receipt_no"]), Q(tid), Q(names.GetValueOrDefault(tid)), Q(r["plan_code"]), Q(r["cycle"]),
                    Q((Convert.ToInt64(r["amount_h"]) / 100m).ToString("0.00", CultureInfo.InvariantCulture)), Q(BillingEndpoints.Outcome(r)), Q(r["attempts"]),
                    Q(d?.Title), Q(d is null ? null : PaymentDiagnosis.SideName(d.Side)), Q(d?.Fix), Q(r["payment_method"]), Q(r["card_masked"]), Q(r["gateway_reference"]),
                    Q(r["moyasar_payment_id"]), Q(r["created_at_utc"]), Q(r["paid_at_utc"]), Q(r["cancel_reason"]) }).Append('\n');
            }
            return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv", $"nazad-payments-{DateTime.UtcNow:yyyy-MM-dd}.csv");
        });

        g.MapGet("/events", async (bool? errors, long? tenantId, int? take, ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c).Query("control.billing_event").OrderByDesc("event_id").Limit(Math.Clamp(take ?? 300, 1, 1000));
            if (errors == true) q = q.Where("ok", false);
            if (tenantId is { } tid) q = q.Where("tenant_id", tid);
            var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return Results.Ok(rows.Select(r => Log.View(r, true)));
        });

        g.MapGet("/plans", async (ControlStore control, CancellationToken ct) =>
        {
            var plans = await Plans.AllAsync(control, ct);
            await using var c = await control.OpenAsync(ct);
            var history = (await control.Query(c).Query("control.plan_price").OrderByDesc("effective_from_utc").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var counts = (await control.Query(c).Query("control.tenant").Select("plan_code").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .GroupBy(r => r["plan_code"] as string ?? "").ToDictionary(x => x.Key, x => x.Count());
            return Results.Ok(new
            {
                features = Plans.Catalogue.Select(f => new { key = f.Key, nameEn = f.En, nameAr = f.Ar }),
                plans = plans.Select(p => new
                {
                    code = p.Code, nameEn = p.NameEn, nameAr = p.NameAr, descriptionEn = p.DescriptionEn, descriptionAr = p.DescriptionAr, monthlyH = p.MonthlyH, annualH = p.AnnualH,
                    features = p.Features, limits = p.Limits, sort = p.Sort, isActive = p.IsActive, isPublic = p.IsPublic, clients = counts.GetValueOrDefault(p.Code),
                    prices = history.Where(h => (string)h["plan_code"]! == p.Code).Select(h => new { monthlyH = h["monthly_h"], annualH = h["annual_h"], fromUtc = h["effective_from_utc"], by = h["created_by"] }),
                }),
            });
        });
        g.MapPut("/plans/{code}", (string code, PlanBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SavePlanAsync(code, b, control, u, false, ct));
        g.MapPost("/plans", (PlanBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SavePlanAsync(b.Code ?? "", b, control, u, true, ct));

        g.MapGet("/coupons", async (ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            return Results.Ok((await control.Query(c).Query("control.coupon").OrderByDesc("created_at_utc").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(CouponView));
        });
        g.MapPost("/coupons", (CouponBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SaveCouponAsync(b.Code ?? "", b, control, u, true, ct));
        g.MapPut("/coupons/{code}", (string code, CouponBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SaveCouponAsync(code, b, control, u, false, ct));

        g.MapGet("/overview", OverviewAsync);
        g.MapGet("/invoices", async (ControlStore control, long? clientId, string? status, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c).Query("control.billing_invoice").OrderByDesc("invoice_id").Limit(500);
            if (clientId is not null) q.Where("tenant_id", clientId);
            if (!string.IsNullOrWhiteSpace(status)) q.Where("status", status);
            return Results.Ok((await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(BillingEndpoints.InvoiceView));
        });
        g.MapGet("/clients/{id:long}", ClientAsync);
        g.MapPut("/clients/{id:long}/discount", async (long id, DiscountBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (b.Pct is < 0 or > 100) return Fail(422, "Percent off: 0 to 100.");
            if (b.PriceH is < 0) return Fail(422, "The special price cannot be negative.");
            if (b.Pct is > 0 && b.PriceH is not null) return Fail(422, "Give a percent off or a special price, not both.");
            await UpdateTenantAsync(control, id, new() { ["discount_pct"] = b.Pct is > 0 ? b.Pct : null, ["discount_price_h"] = b.PriceH, ["discount_ends_utc"] = b.EndsUtc, ["discount_note"] = b.Note }, ct);
            await BillingEndpoints.Audit(control, id, "subscription.discount", b.PriceH is { } p ? $"Special price {p / 100m:0.00} SAR a month" : b.Pct is > 0 ? $"{b.Pct}% off" : "Discount removed",
                u.Username, ct, after: b.EndsUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), reason: b.Note);
            return Results.NoContent();
        });
        g.MapPost("/clients/{id:long}/extra-days", async (long id, DaysBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (b.Days is not (>= 1 and <= 366)) return Fail(422, "Days: 1 to 366.");
            if (string.IsNullOrWhiteSpace(b.Reason)) return Fail(422, "Give a reason (kept in the audit log).");
            await using var c = await control.OpenAsync(ct);
            var r = (await control.Query(c).Query("control.tenant").Where("tenant_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (r is null) return Fail(404, "Client not found.");
            var s = await Subscriptions.FromRowAsync(control, r, ct);
            if (s.Status == "free") return Fail(409, "The client is on Free; set a plan first.");
            var from = s.EndsUtc is { } e && e > DateTime.UtcNow ? e : DateTime.UtcNow;
            var to = from.AddDays(b.Days.Value);
            await control.Query(c).Query("control.tenant").Where("tenant_id", id).UpdateAsync(new Dictionary<string, object?> { ["subscription_ends"] = to, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            Subscriptions.Forget(id); control.Forget();
            await BillingEndpoints.Audit(control, id, "subscription.extra_days", $"{b.Days} free days added", u.Username, ct, s.EndsUtc?.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), b.Reason);
            return Results.Ok(new { endsUtc = to });
        });
        g.MapPost("/clients/{id:long}/plan", async (long id, SetPlanBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            var plan = await Plans.FindAsync(control, b.Plan, ct);
            if (plan is null) return Fail(422, "Choose a plan.");
            if (string.IsNullOrWhiteSpace(b.Reason)) return Fail(422, "Give a reason (kept in the audit log).");
            var cfg = await Plans.ConfigAsync(control, ct);
            var trial = b.Trial == true;
            var ends = plan.IsFree ? (DateTime?)null : b.EndsUtc ?? DateTime.UtcNow.AddDays(trial ? cfg.TrialDays : 30);
            var cycle = plan.IsFree || trial ? null : b.Cycle is "annual" ? "annual" : "monthly";
            await UpdateTenantAsync(control, id, new()
            {
                ["plan_code"] = plan.Code, ["is_trial"] = trial, ["billing_cycle"] = cycle, ["subscription_ends"] = ends, ["trial_days"] = trial ? cfg.TrialDays : null,
                ["subscription_starts"] = DateTime.UtcNow, ["mrr_h"] = plan.IsFree || trial ? 0 : cycle == "annual" ? (plan.AnnualH ?? 0) / 12 : plan.MonthlyH ?? 0,
            }, ct);
            await BillingEndpoints.Audit(control, id, "subscription.set", $"{plan.Code}{(trial ? " trial" : "")}{(ends is null ? "" : " until " + ends.Value.ToString("yyyy-MM-dd"))}", u.Username, ct, reason: b.Reason);
            return Results.NoContent();
        });
        g.MapPost("/clients/{id:long}/invoices/{invoiceId:long}/verify", async (long id, long invoiceId, ControlStore control, IConfiguration config, IHttpClientFactory http, ICurrentUser u, CancellationToken ct) =>
        {
            var (status, error) = await Billing.SettleAsync(control, config, http.CreateClient("moyasar"), invoiceId, "Ayn: " + u.Username, ct);
            return Results.Ok(new { status, error });
        });

        g.MapGet("/reminders", async (ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            return Results.Ok(new
            {
                kinds = RuleKinds,
                rules = (await control.Query(c).Query("control.reminder_rule").OrderBy("kind").OrderBy("offset_value").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(RuleView),
            });
        });
        g.MapPost("/reminders", (RuleBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SaveRuleAsync(null, b, control, u, ct));
        g.MapPut("/reminders/{id:long}", (long id, RuleBody b, ControlStore control, ICurrentUser u, CancellationToken ct) => SaveRuleAsync(id, b, control, u, ct));
        g.MapGet("/reminders/log", async (ControlStore control, long? clientId, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c).Query("control.reminder_log as l").LeftJoin("control.reminder_rule as r", "r.rule_id", "l.rule_id")
                .LeftJoin("control.tenant as t", "t.tenant_id", "l.tenant_id").OrderByDesc("l.log_id").Limit(500)
                .Select("l.log_id", "l.tenant_id", "t.name", "r.kind", "r.offset_value", "l.period_key", "l.channels", "l.at_utc");
            if (clientId is not null) q.Where("l.tenant_id", clientId);
            return Results.Ok((await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(r => new
            {
                clientId = Convert.ToInt64(r["tenant_id"]).ToString(CultureInfo.InvariantCulture), client = r["name"], kind = r["kind"], offset = r["offset_value"],
                period = r["period_key"], channels = r["channels"], atUtc = r["at_utc"],
            }));
        });
        g.MapPost("/reminders/run", async (ReminderWorker worker, CancellationToken ct) => Results.Ok(new { sent = await worker.RunAsync(ct) }));
    }

    private static HttpClient Http(IHttpClientFactory f) { var c = f.CreateClient("moyasar"); c.Timeout = TimeSpan.FromSeconds(20); return c; }

    /// <summary>Keys pasted from a dashboard often carry spaces, line breaks or invisible characters: drop them.</summary>
    private static string Clean(string v) => new(v.Where(ch => !char.IsWhiteSpace(ch) && !char.IsControl(ch) && ch is not '\u200b' and not '\ufeff' and not '\u200e' and not '\u200f').ToArray());
    private static bool KeyOk(string v, string prefix) =>
        System.Text.RegularExpressions.Regex.IsMatch(v, "^" + prefix + "(test|live)_[A-Za-z0-9]{16,}$");
    private static string Mode(string key) => key.Contains("_live_", StringComparison.Ordinal) ? "live" : "test";

    private static IResult Fail(int status, string en) => Results.Json(new { code = "validation_failed", message = en, messageEn = en }, statusCode: status);

    private static Task<IResult> SettingsAsync(ControlStore control, IConfiguration config, HttpContext http, CancellationToken ct) => SettingsAsync(control, config, http, ct, null);

    private static async Task<IResult> SettingsAsync(ControlStore control, IConfiguration config, HttpContext http, CancellationToken ct, object? keyCheck)
    {
        var cfg = await Plans.ConfigAsync(control, ct);
        var sk = await Billing.SecretKeyAsync(control, config, ct);
        var wh = await PlatformSettings.GetAsync(control, Plans.WebhookKey, ct);
        var host = BillingEndpoints.PublicBase(http, cfg);
        var verification = await PlatformSettings.GetAsync(control, Plans.VerificationKey, ct);
        return Results.Ok(new
        {
            config = cfg, secretSet = sk is not null, secretEnds = sk is { Length: > 4 } ? sk[^4..] : null, secretMode = sk?.StartsWith("sk_live", StringComparison.Ordinal) == true ? "live" : sk is null ? null : "test",
            webhookSet = wh is not null, webhookUrl = host + "/api/sa/billing/moyasar/webhook",
            webhookVerification = verification is null ? null : System.Text.Json.Nodes.JsonNode.Parse(verification),
            publicBase = host, applePayFileUrl = host + "/.well-known/apple-developer-merchantid-domain-association", keyCheck,
            publishableMode = cfg.PublishableKey is { Length: > 0 } pk ? Mode(pk) : null,
        });
    }

    private static async Task<IResult> SavePlanAsync(string code, PlanBody b, ControlStore control, ICurrentUser u, bool create, CancellationToken ct)
    {
        code = code.Trim();
        if (code.Length is < 2 or > 40 || !code.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-')) return Fail(422, "Plan code: 2–40 letters, digits, - or _.");
        if (string.IsNullOrWhiteSpace(b.NameEn) || string.IsNullOrWhiteSpace(b.NameAr)) return Fail(422, "Give the plan a name in English and Arabic.");
        if (b.MonthlyH is < 0 || b.AnnualH is < 0) return Fail(422, "Prices cannot be negative.");
        if ((b.MonthlyH ?? 0) > 0 && (b.MonthlyH ?? 0) < 100) return Fail(422, "A paid plan costs at least 1 SAR.");
        var features = (b.Features ?? []).Where(Plans.All.Contains).Distinct().ToList();
        if (b.Limits is { } lim && (lim.Branches is < 1 || lim.Registers is < 1 || lim.SalesPerYear is < 1)) return Fail(422, "Limits must be at least 1 (leave empty for no limit).");
        var existing = await Plans.FindAsync(control, code, ct);
        if (create && existing is not null) return Fail(409, "A plan with this code already exists.");
        if (!create && existing is null) return Fail(404, "Plan not found.");
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var row = new Dictionary<string, object?>
        {
            ["name"] = b.NameEn.Trim(), ["name_ar"] = b.NameAr.Trim(), ["description"] = b.DescriptionEn, ["description_ar"] = b.DescriptionAr,
            ["feature_keys"] = JsonSerializer.Serialize(features), ["limits_json"] = JsonSerializer.Serialize(new { branches = b.Limits?.Branches, registers = b.Limits?.Registers, salesPerYear = b.Limits?.SalesPerYear }),
            ["is_active"] = b.IsActive ?? true, ["is_public"] = b.IsPublic ?? true, ["sort"] = b.Sort ?? existing?.Sort ?? 9,
            ["monthly_h"] = b.MonthlyH, ["annual_h"] = b.AnnualH, ["is_trial"] = false,
        };
        if (create) { row["code"] = code; row["features_json"] = "[]"; await q.Query("control.plan").InsertAsync(row, cancellationToken: ct); }
        else await q.Query("control.plan").Where("code", code).UpdateAsync(row, cancellationToken: ct);
        /* A new price is a new version from now. Customers who already pay keep their locked price while they renew. */
        if (existing is null || existing.MonthlyH != b.MonthlyH || existing.AnnualH != b.AnnualH)
            await q.Query("control.plan_price").InsertAsync(new Dictionary<string, object?>
            { ["plan_code"] = code, ["monthly_h"] = b.MonthlyH, ["annual_h"] = b.AnnualH, ["effective_from_utc"] = DateTime.UtcNow, ["created_by"] = u.Username, ["created_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        await control.LogAsync(null, "billing_plan", $"{code}: {b.NameEn} {b.MonthlyH / 100m:0.##}/{b.AnnualH / 100m:0.##} SAR, {features.Count} features", u.Username, ct);
        foreach (var id in (await q.Query("control.tenant").Where("plan_code", code).Select("tenant_id").GetAsync<long>(cancellationToken: ct))) Subscriptions.Forget(id);
        return Results.NoContent();
    }

    private static object CouponView(IDictionary<string, object?> r) => new
    {
        code = r["code"], kind = r["kind"], value = r["value"], plans = Arr(r["plans"]), cycles = Arr(r["cycles"]), startsUtc = r["starts_utc"], expiresUtc = r["expires_utc"],
        maxUses = r["max_uses"], used = r["used"], oncePerClient = r["once_per_client"], isActive = r["is_active"], note = r["note"], createdBy = r["created_by"], createdAtUtc = r["created_at_utc"],
    };
    private static string[] Arr(object? v) { try { return v is string s && s.Length > 0 ? JsonSerializer.Deserialize<string[]>(s) ?? [] : []; } catch (JsonException) { return []; } }

    private static async Task<IResult> SaveCouponAsync(string code, CouponBody b, ControlStore control, ICurrentUser u, bool create, CancellationToken ct)
    {
        code = code.Trim().ToUpperInvariant();
        if (code.Length is < 3 or > 40 || !code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')) return Fail(422, "Code: 3–40 letters, digits, - or _.");
        if (b.Kind is not ("percent" or "amount")) return Fail(422, "Choose percent or amount.");
        if (b.Value is not > 0 || (b.Kind == "percent" && b.Value > 100)) return Fail(422, b.Kind == "percent" ? "Percent: more than 0, up to 100." : "Amount: more than 0 SAR.");
        if (b.ExpiresUtc is not null && b.StartsUtc is not null && b.ExpiresUtc <= b.StartsUtc) return Fail(422, "The end must be after the start.");
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var exists = await q.Query("control.coupon").Where("code", code).ExistsAsync(cancellationToken: ct);
        if (create && exists) return Fail(409, "This code already exists.");
        if (!create && !exists) return Fail(404, "Code not found.");
        var row = new Dictionary<string, object?>
        {
            ["kind"] = b.Kind, ["value"] = b.Value, ["plans"] = JsonSerializer.Serialize(b.Plans ?? []), ["cycles"] = JsonSerializer.Serialize((b.Cycles ?? []).Where(x => x is "monthly" or "annual")),
            ["starts_utc"] = b.StartsUtc, ["expires_utc"] = b.ExpiresUtc, ["max_uses"] = b.MaxUses is > 0 ? b.MaxUses : null, ["once_per_client"] = b.OncePerClient ?? true,
            ["is_active"] = b.IsActive ?? true, ["note"] = b.Note,
        };
        if (create) { row["code"] = code; row["used"] = 0; row["created_by"] = u.Username; row["created_at_utc"] = DateTime.UtcNow; await q.Query("control.coupon").InsertAsync(row, cancellationToken: ct); }
        else await q.Query("control.coupon").Where("code", code).UpdateAsync(row, cancellationToken: ct);
        await control.LogAsync(null, "billing_coupon", $"{code}: {b.Kind} {b.Value}{(b.IsActive == false ? " (off)" : "")}", u.Username, ct);
        return Results.NoContent();
    }

    private static async Task UpdateTenantAsync(ControlStore control, long id, Dictionary<string, object?> values, CancellationToken ct)
    {
        values["updated_at_utc"] = DateTime.UtcNow;
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.tenant").Where("tenant_id", id).UpdateAsync(values, cancellationToken: ct);
        Subscriptions.Forget(id); control.Forget();
    }

    /// <summary>Every client's subscription and warning, for Ayn's list.</summary>
    private static async Task<IResult> OverviewAsync(ControlStore control, ClientMetrics metrics, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var rows = (await control.Query(c).Query("control.tenant").WhereNot("status", "deleted").OrderBy("tenant_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var list = new List<object>();
        foreach (var r in rows)
        {
            var s = await Subscriptions.FromRowAsync(control, r, ct);
            list.Add(new
            {
                clientId = Convert.ToInt64(r["tenant_id"]).ToString(CultureInfo.InvariantCulture), name = r["name"], status = s.Status, plan = s.PlanCode, cycle = s.Cycle,
                endsUtc = s.EndsUtc, daysLeft = s.DaysLeft, warning = s.Warning, lockedPriceH = s.LockedPriceH, discountPct = s.DiscountPct, discountPriceH = s.DiscountPriceH,
            });
        }
        return Results.Ok(list);
    }

    private static async Task<IResult> ClientAsync(long id, ControlStore control, IDb db, ClientMetrics metrics, CancellationToken ct)
    {
        var client = (await ObservabilityEndpoints.ClientsAsync(control, id, ct)).FirstOrDefault();
        object state;
        if (client is not null)
        {
            TenantContext.Current = client.Tenant;
            try { state = await BillingEndpoints.ViewAsync(control, id, db, ct); }
            catch (Exception) { state = await BillingEndpoints.ViewAsync(control, id, null, ct); }
            finally { TenantContext.Current = null; }
        }
        else state = await BillingEndpoints.ViewAsync(control, id, null, ct);
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var t = (await q.Query("control.tenant").Where("tenant_id", id).Select("discount_note", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var invoices = (await q.Query("control.billing_invoice").Where("tenant_id", id).OrderByDesc("invoice_id").Limit(50).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(BillingEndpoints.InvoiceView);
        var events = (await q.Query("control.tenant_event").Where("tenant_id", id).WhereLike("kind", "subscription.%").OrderByDesc("event_id").Limit(50).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Select(e => new { kind = e["kind"], detail = e["detail"], actor = e["actor"], atUtc = e["at_utc"], reason = e["reason"] });
        var reminders = (await q.Query("control.reminder_log as l").Join("control.reminder_rule as r", "r.rule_id", "l.rule_id").Where("l.tenant_id", id).OrderByDesc("l.log_id").Limit(50)
            .Select("r.kind", "r.offset_value", "l.channels", "l.at_utc").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .Select(r => new { kind = r["kind"], offset = r["offset_value"], channels = r["channels"], atUtc = r["at_utc"] });
        DateTime? lastLogin = null;
        if (client is not null) { try { lastLogin = (await metrics.ForAsync(client.Tenant, false, ct)).LastLoginAt; } catch (Exception) { } }
        return Results.Ok(new { name = t?["name"], state, discountNote = t?["discount_note"], invoices, events, reminders, lastLoginUtc = lastLogin });
    }

    private static object RuleView(IDictionary<string, object?> r) => new
    {
        ruleId = Convert.ToInt64(r["rule_id"]).ToString(CultureInfo.InvariantCulture), kind = r["kind"], offset = r["offset_value"], channels = Arr(r["channels"]), enabled = r["enabled"],
        titleEn = r["title_en"], titleAr = r["title_ar"], bodyEn = r["body_en"], bodyAr = r["body_ar"], updatedBy = r["updated_by"], updatedAtUtc = r["updated_at_utc"],
    };

    private static async Task<IResult> SaveRuleAsync(long? id, RuleBody b, ControlStore control, ICurrentUser u, CancellationToken ct)
    {
        if (b.Kind is null || !RuleKinds.Contains(b.Kind)) return Fail(422, "Choose what the reminder is for.");
        var max = b.Kind == "sales_cap" ? 100 : 365;
        if (b.Offset is not (>= 0) || b.Offset > max) return Fail(422, b.Kind == "sales_cap" ? "Percent of the cap: 1 to 100." : "Days: 0 to 365.");
        var channels = (b.Channels ?? []).Where(x => x is "email" or "sms" or "ayn").Distinct().ToList();
        if (channels.Count == 0) return Fail(422, "Choose at least one way to send it.");
        if (string.IsNullOrWhiteSpace(b.TitleEn) || string.IsNullOrWhiteSpace(b.TitleAr) || string.IsNullOrWhiteSpace(b.BodyEn) || string.IsNullOrWhiteSpace(b.BodyAr))
            return Fail(422, "Write the title and the message in English and Arabic.");
        var row = new Dictionary<string, object?>
        {
            ["kind"] = b.Kind, ["offset_value"] = b.Offset, ["channels"] = JsonSerializer.Serialize(channels), ["enabled"] = b.Enabled ?? true,
            ["title_en"] = b.TitleEn.Trim(), ["title_ar"] = b.TitleAr.Trim(), ["body_en"] = b.BodyEn.Trim(), ["body_ar"] = b.BodyAr.Trim(),
            ["updated_by"] = u.Username, ["updated_at_utc"] = DateTime.UtcNow,
        };
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.reminder_rule");
        if (id is null) await q.InsertAsync(row, cancellationToken: ct);
        else if (await q.Where("rule_id", id).UpdateAsync(row, cancellationToken: ct) == 0) return Fail(404, "Reminder not found.");
        await control.LogAsync(null, "billing_reminder", $"{b.Kind} {b.Offset} via {string.Join("+", channels)}{(b.Enabled == false ? " (off)" : "")}", u.Username, ct);
        return Results.NoContent();
    }

    /// <summary>The payments report (see /report).</summary>
    public static async Task<object> ReportAsync(ControlStore control, int days, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-days);
        await using var c = await control.OpenAsync(ct);
        var inv = (await control.Query(c).Query("control.billing_invoice").Where("created_at_utc", ">=", since).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var names = (await control.Query(c).Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => Convert.ToInt64(r["tenant_id"]), r => r["name"] as string ?? "");
        /* Failures counted once per invoice and reason (a decline shows as Moyasar's answer, the webhook and the
           customer's screen: one failure, three steps). */
        var fails = (await control.Query(c).Query("control.billing_event").Where("at_utc", ">=", since).WhereNotNull("diag_code")
                .Select("invoice_id", "tenant_id", "diag_code", "diag_side", "at_utc").Limit(50000).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>()
            .GroupBy(r => (r["invoice_id"], (string)r["diag_code"]!))
            .Select(g => g.OrderByDescending(r => (DateTime)r["at_utc"]!).First()).ToList();

        object Totals(string outcome)
        {
            var list = inv.Where(r => BillingEndpoints.Outcome(r) == outcome).ToList();
            return new { count = list.Count, amountH = list.Sum(r => Convert.ToInt64(r["amount_h"])) };
        }
        var byReason = fails.GroupBy(r => (string)r["diag_code"]!).Select(g =>
        {
            var d = PaymentDiagnosis.Of(g.Key);
            var last = g.OrderByDescending(r => (DateTime)r["at_utc"]!).First();
            return new
            {
                code = g.Key, d.Title, d.Side, sideName = PaymentDiagnosis.SideName(d.Side), d.Why, d.Fix, count = g.Count(),
                clients = g.Select(r => r["tenant_id"]).Distinct().Count(), lastAtUtc = Log.Utc(last["at_utc"]),
                lastInvoiceId = last["invoice_id"] is null ? null : Convert.ToInt64(last["invoice_id"]).ToString(CultureInfo.InvariantCulture),
            };
        }).OrderByDescending(x => x.count).ToList();
        var bySide = fails.GroupBy(r => (string?)r["diag_side"] ?? "moyasar")
            .Select(g => new { side = g.Key, sideName = PaymentDiagnosis.SideName(g.Key), count = g.Count() }).OrderByDescending(x => x.count).ToList();
        var riyadh = TimeSpan.FromHours(3);
        var daily = Enumerable.Range(0, Math.Min(days, 90)).Select(i => DateTime.UtcNow.Add(riyadh).Date.AddDays(-i)).Reverse().Select(day =>
        {
            var on = inv.Where(r => ((DateTime)r["created_at_utc"]!).Add(riyadh).Date == day).ToList();
            int N(string o) => on.Count(r => BillingEndpoints.Outcome(r) == o);
            return new { day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), paid = N("paid"), processing = N("processing"), failed = N("failed"),
                cancelled = N("cancelled") + N("expired"), paidH = on.Where(r => BillingEndpoints.Outcome(r) == "paid").Sum(r => Convert.ToInt64(r["amount_h"])) };
        }).ToList();
        /* Needs a look now: failed or stuck in processing for more than 30 minutes in the last 3 days. */
        var attention = inv.Where(r => BillingEndpoints.Outcome(r) is "failed" || (BillingEndpoints.Outcome(r) == "processing" && (DateTime)r["created_at_utc"]! < DateTime.UtcNow.AddMinutes(-30)))
            .Where(r => (DateTime)r["created_at_utc"]! > DateTime.UtcNow.AddDays(-3))
            .OrderByDescending(r => r["created_at_utc"]).Take(50)
            .Select(r =>
            {
                var tid = Convert.ToInt64(r["tenant_id"]);
                var d = r["failure_code"] is string fc ? PaymentDiagnosis.Of(fc) : null;
                return new
                {
                    invoiceId = Convert.ToInt64(r["invoice_id"]).ToString(CultureInfo.InvariantCulture), tenantId = tid.ToString(CultureInfo.InvariantCulture), client = names.GetValueOrDefault(tid),
                    plan = r["plan_code"], amountH = r["amount_h"], outcome = BillingEndpoints.Outcome(r), attempts = r["attempts"], createdAtUtc = Log.Utc(r["created_at_utc"]),
                    reason = d?.Title ?? "Waiting for the customer or the bank", side = d?.Side ?? "customer", sideName = PaymentDiagnosis.SideName(d?.Side ?? "customer"),
                    fix = d?.Fix ?? "Press Check with Moyasar; if still waiting after an hour, contact the client.",
                };
            }).ToList();
        var cfg = await Plans.ConfigAsync(control, ct);
        return new
        {
            days, mode = cfg.Mode, paid = Totals("paid"), processing = Totals("processing"), failed = Totals("failed"), cancelled = Totals("cancelled"), expired = Totals("expired"),
            successRate = inv.Count == 0 ? (double?)null : Math.Round(100.0 * inv.Count(r => BillingEndpoints.Outcome(r) == "paid") / Math.Max(1, inv.Count(r => BillingEndpoints.Outcome(r) != "cancelled")), 1),
            byReason, bySide, daily, attention,
        };
    }
}
