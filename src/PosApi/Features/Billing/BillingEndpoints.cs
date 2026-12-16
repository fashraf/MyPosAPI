using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

public sealed record QuoteBody(string? Plan, string? Cycle, string? Coupon);
public sealed record CheckoutBody(string? Plan, string? Cycle, string? Coupon, string? ReturnUrl);
/// <summary>What the browser saw from Moyasar's form: stage = completed (payment created), failed, returned (back from 3-D Secure / Apple Pay / STC Pay).</summary>
public sealed record PaymentReport(string? Stage, string? PaymentId, string? Status, string? Message, string? Method);

/// <summary>
/// POSMAIN: the business's own subscription (status and warnings, plans, price, pay through Moyasar, check a payment,
/// continue on Free). Moyasar: the payment notifications. Nothing here trusts the browser about money: prices are
/// worked out here and payments are confirmed by asking Moyasar.
/// </summary>
public static class BillingEndpoints
{
    public static void MapBillingEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/business/billing").WithTags("Billing").RequireAuthorization().RequireRateLimiting("standard");
        g.MapGet("", StateAsync);
        g.MapGet("/plans", async (ControlStore control, CancellationToken ct) => Results.Ok(await PlansViewAsync(control, ct)));
        g.MapPost("/quote", async (QuoteBody b, ControlStore control, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            if (t is null) return Fail(409, "single_business", "Plans need the platform mode.", "الخطط تحتاج إلى وضع المنصة.");
            var q = await Billing.QuoteAsync(control, t.Id, b.Plan ?? "", b.Cycle is "annual" ? "annual" : "monthly", b.Coupon, ct);
            return q is null ? Fail(422, "bad_plan", "Choose a paid plan.", "اختر خطة مدفوعة.") : Results.Ok(q);
        });
        g.MapPost("/checkout", CheckoutAsync).RequireAuthorization(PermissionPolicy.For("settings.edit"));
        g.MapPost("/invoices/{invoiceId:long}/verify", async (long invoiceId, ControlStore control, IConfiguration config, IHttpClientFactory http, ICurrentUser u, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            if (t is null || !await OwnsAsync(control, t.Id, invoiceId, ct)) return Fail(404, "not_found", "Invoice not found.", "الفاتورة غير موجودة.");
            var (status, error) = await Billing.SettleAsync(control, config, Client(http), invoiceId, u.Username, ct);
            return Results.Ok(new { status, error, state = await ViewAsync(control, t.Id, null, ct) });
        });
        g.MapPost("/invoices/{invoiceId:long}/payment", PaymentReportAsync).RequireAuthorization(PermissionPolicy.For("settings.edit"));
        g.MapGet("/invoices/{invoiceId:long}/timeline", async (long invoiceId, ControlStore control, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            if (t is null || !await OwnsAsync(control, t.Id, invoiceId, ct)) return Fail(404, "not_found", "Invoice not found.", "الفاتورة غير موجودة.");
            await using var c = await control.OpenAsync(ct);
            var rows = (await control.Query(c).Query("control.billing_event").Where("invoice_id", invoiceId).OrderBy("event_id").Limit(300).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return Results.Ok(rows.Select(r => Log.View(r, false)));
        });
        g.MapGet("/invoices", async (ControlStore control, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            if (t is null) return Results.Ok(Array.Empty<object>());
            await using var c = await control.OpenAsync(ct);
            var rows = (await control.Query(c).Query("control.billing_invoice").Where("tenant_id", t.Id).OrderByDesc("invoice_id").Limit(50).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return Results.Ok(rows.Select(InvoiceView));
        });
        g.MapPost("/free", async (ControlStore control, ICurrentUser u, HttpContext http, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            if (t is null) return Fail(409, "single_business", "Plans need the platform mode.", "الخطط تحتاج إلى وضع المنصة.");
            var s = await Subscriptions.ForAsync(control, t.Id, ct, fresh: true);
            if (s.Status is "active") return Fail(409, "still_active", "Your paid plan is still running. You can move to Free when it ends.", "خطتك المدفوعة ما زالت سارية. يمكنك الانتقال إلى المجانية عند انتهائها.");
            var cfg = await Plans.ConfigAsync(control, ct);
            await using (var c = await control.OpenAsync(ct))
                await control.Query(c).Query("control.tenant").Where("tenant_id", t.Id).UpdateAsync(new Dictionary<string, object?>
                { ["plan_code"] = cfg.FreePlan, ["is_trial"] = false, ["billing_cycle"] = null, ["mrr_h"] = 0, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            await Audit(control, t.Id, "subscription.free", $"Moved to {cfg.FreePlan}", u.Username, ct);
            Subscriptions.Forget(t.Id); control.Forget();
            return Results.Ok(await ViewAsync(control, t.Id, null, ct));
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));

        /* Apple Pay on our own pages: Apple checks this file on every address that shows the Apple Pay button.
           The content comes from Moyasar (Settings → Apple Pay Domains) and is pasted in Ayn. */
        app.MapGet("/.well-known/apple-developer-merchantid-domain-association", async (ControlStore control, CancellationToken ct) =>
        {
            var cfg = await Plans.ConfigAsync(control, ct);
            return string.IsNullOrWhiteSpace(cfg.ApplePayAssociation) ? Results.NotFound() : Results.Text(cfg.ApplePayAssociation.Trim(), "text/plain");
        }).AllowAnonymous().ExcludeFromDescription();

        /* Moyasar → us. No sign-in: the shared secret (webhook) or the invoice's own random token (invoice callback)
           proves the sender, and the invoice is then checked with Moyasar before anything changes. */
        var m = app.MapGroup("/api/sa/billing/moyasar").WithTags("Billing").AllowAnonymous().RequireRateLimiting("standard");
        m.MapPost("/webhook", WebhookAsync);
        m.MapPost("/invoice/{invoiceId:long}", async (long invoiceId, string? t, ControlStore control, IConfiguration config, IHttpClientFactory http, CancellationToken ct) =>
        {
            if (!await TokenOkAsync(control, invoiceId, t, ct)) return Results.Unauthorized();
            var (status, _) = await Billing.SettleAsync(control, config, Client(http), invoiceId, "Moyasar", ct);
            return Results.Ok(new { status });
        });
    }

    private static HttpClient Client(IHttpClientFactory f) { var c = f.CreateClient("moyasar"); c.Timeout = TimeSpan.FromSeconds(20); return c; }

    internal static IResult Fail(int status, string code, string en, string ar) => Results.Json(new { code, message = en, messageEn = en, messageAr = ar }, statusCode: status);

    private static async Task<IResult> StateAsync(ControlStore control, IDb db, CancellationToken ct)
    {
        var t = TenantContext.Current;
        if (t is null)
            return Results.Ok(new { status = "active", planCode = "Management", features = Plans.All, warning = "none", singleBusiness = true });
        return Results.Ok(await ViewAsync(control, t.Id, db, ct));
    }

    /// <summary>What POSMAIN and Ayn show: status, days, features, limits, sales used, and a plain warning.</summary>
    public static async Task<object> ViewAsync(ControlStore control, long tenantId, IDb? db, CancellationToken ct)
    {
        var s = await Subscriptions.ForAsync(control, tenantId, ct, fresh: true);
        int? used = null;
        if (db is not null && s.Limits.SalesPerYear is not null && s.Status == "free") { try { used = await Subscriptions.SalesThisYearAsync(db, ct); } catch (Exception) { used = null; } }
        var cfg = await Plans.ConfigAsync(control, ct);
        bool cancelAtEnd;
        await using (var c = await control.OpenAsync(ct))
            cancelAtEnd = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenantId).Select("cancel_at_period_end").GetAsync<bool?>(cancellationToken: ct)).FirstOrDefault() ?? false;
        return new
        {
            cancelAtPeriodEnd = cancelAtEnd,
            status = s.Status, planCode = s.PlanCode, planNameEn = s.PlanNameEn, planNameAr = s.PlanNameAr, cycle = s.Cycle, startsUtc = s.StartsUtc, endsUtc = s.EndsUtc,
            daysLeft = s.DaysLeft, features = s.Features.OrderBy(f => Array.IndexOf(Plans.All, f)), limits = s.Limits, salesThisYear = used,
            canOpenShift = s.CanOpenShift, graceUntilUtc = s.GraceUntilUtc, warning = SalesWarning(s, used) ?? s.Warning,
            lockedPriceH = s.LockedPriceH, lockedCycle = s.LockedCycle, discountPct = s.DiscountPct, discountPriceH = s.DiscountPriceH, discountEndsUtc = s.DiscountEndsUtc,
            paymentsReady = await Settings.PlatformSettings.GetAsync(control, Plans.SecretKey, ct) is not null,
            trialDays = cfg.TrialDays, graceHours = cfg.GraceHours,
        };
    }

    private static string? SalesWarning(SubscriptionState s, int? used) =>
        s.Status == "free" && used is { } u && s.Limits.SalesPerYear is { } cap && cap > 0 ? (u >= cap ? "sales_cap_reached" : u >= cap * 0.8 ? "sales_cap_near" : null) : null;

    public static async Task<object> PlansViewAsync(ControlStore control, CancellationToken ct)
    {
        var plans = (await Plans.AllAsync(control, ct)).Where(p => p.IsActive && p.IsPublic).OrderBy(p => p.Sort);
        return new
        {
            features = Plans.Catalogue.Select(f => new { key = f.Key, nameEn = f.En, nameAr = f.Ar }),
            plans = plans.Select(p => new
            {
                code = p.Code, nameEn = p.NameEn, nameAr = p.NameAr, descriptionEn = p.DescriptionEn, descriptionAr = p.DescriptionAr,
                monthlyH = p.MonthlyH, annualH = p.AnnualH, isFree = p.IsFree, features = p.Features, limits = p.Limits,
            }),
        };
    }

    private static async Task<IResult> CheckoutAsync(CheckoutBody b, ControlStore control, IConfiguration config, IHttpClientFactory http, ICurrentUser u, HttpContext ctx, CancellationToken ct)
    {
        var t = TenantContext.Current;
        if (t is null) return Fail(409, "single_business", "Plans need the platform mode.", "الخطط تحتاج إلى وضع المنصة.");
        var cycle = b.Cycle is "annual" ? "annual" : "monthly";
        var quote = await Billing.QuoteAsync(control, t.Id, b.Plan ?? "", cycle, b.Coupon, ct);
        if (quote is null) return Fail(422, "bad_plan", "Choose a paid plan.", "اختر خطة مدفوعة.");
        if (quote.CouponError is not null) return Fail(422, "bad_coupon", quote.CouponError, "رمز الخصم غير صالح.");
        var cfg = await Plans.ConfigAsync(control, ct);
        var secret = await Billing.SecretKeyAsync(control, config, ct);
        if (quote.AmountH > 0 && quote.AmountH < 100) return Fail(422, "amount_too_small", "The amount after discounts is below 1 SAR. Ask us to apply the discount directly.", "المبلغ بعد الخصم أقل من ريال واحد.");
        if (quote.AmountH > 0 && secret is null) return Fail(409, "payments_not_ready", "Online payment is not set up yet. Please contact us to renew.", "الدفع الإلكتروني غير مفعّل بعد. تواصل معنا للتجديد.");

        var token = Billing.Token();
        long id;
        List<long> replacedIds = [];
        await using (var c = await control.OpenAsync(ct))
        {
            /* An earlier unpaid invoice is replaced by this one; it says so on its timeline. (If it is paid anyway, e.g. a
               late STC Pay confirmation, it is still honoured: see ActivateAsync.) */
            var replaced = (await control.Query(c).Query("control.billing_invoice").Where("tenant_id", t.Id).Where("status", "pending")
                .Select("invoice_id").GetAsync<long>(cancellationToken: ct)).ToList();
            await control.Query(c).Query("control.billing_invoice").Where("tenant_id", t.Id).Where("status", "pending")
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "cancelled", ["cancel_reason"] = "Replaced by a newer payment attempt" }, cancellationToken: ct);
            replacedIds = replaced;
            id = await control.Query(c).Query("control.billing_invoice").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["tenant_id"] = t.Id, ["plan_code"] = quote.PlanCode, ["cycle"] = cycle, ["list_price_h"] = quote.ListPriceH, ["locked_price_h"] = quote.LockedPriceH,
                ["client_discount_h"] = quote.ClientDiscountH, ["coupon_code"] = quote.CouponCode, ["coupon_discount_h"] = quote.CouponDiscountH, ["credit_h"] = quote.CreditH, ["bonus_days"] = quote.BonusDays,
                ["amount_h"] = quote.AmountH, ["status"] = "pending", ["callback_token"] = token, ["created_by"] = u.Username, ["created_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
        }
        if (quote.AmountH == 0)
        {
            await Billing.ActivateAsync(control, id, null, u.Username, ct);
            return Results.Ok(new { invoiceId = id.ToString(CultureInfo.InvariantCulture), paid = true, url = (string?)null, quote });
        }

        foreach (var old in replacedIds)
            await Log.AddAsync(control, new BillingStep(old, t.Id, "nazad", "cancelled", Message: $"Replaced by invoice {id} (the customer started a new payment).", Actor: u.Username), ct);
        var web = ReturnBase(b.ReturnUrl, cfg, ctx);
        var desc = $"Nazad {quote.PlanCode} — {(cycle == "annual" ? "1 year" : "1 month")} · #{id} ({t.Name})";
        if (desc.Length > 255) desc = desc[..255];
        var mode = cfg.CheckoutMode == "invoice" ? "invoice" : "form";
        await Log.AddAsync(control, new BillingStep(id, t.Id, "nazad", "checkout.created", AmountH: quote.AmountH,
            Message: $"{quote.PlanCode} {cycle}: list {quote.ListPriceH / 100m:0.00}, client discount {quote.ClientDiscountH / 100m:0.00}, coupon {quote.CouponCode ?? "-"} {quote.CouponDiscountH / 100m:0.00}, credit {quote.CreditH / 100m:0.00}, to pay {quote.AmountH / 100m:0.00} SAR by {mode}.",
            Actor: u.Username), ct);

        if (mode == "form")
        {
            if (string.IsNullOrWhiteSpace(cfg.PublishableKey))
                return await CheckoutFailAsync(control, id, t.Id, u.Username, "payments_not_ready", "The Moyasar publishable key is missing in Ayn.", "الدفع الإلكتروني غير مفعّل بعد. تواصل معنا للتجديد.", ct);
            await using (var c = await control.OpenAsync(ct))
                await control.Query(c).Query("control.billing_invoice").Where("invoice_id", id).UpdateAsync(new Dictionary<string, object?> { ["checkout_mode"] = "form" }, cancellationToken: ct);
            var methods = cfg.Methods.Where(x => x is "creditcard" or "applepay" or "stcpay").Distinct().ToArray();
            return Results.Ok(new
            {
                invoiceId = id.ToString(CultureInfo.InvariantCulture), paid = false, url = (string?)null, quote, mode,
                form = new
                {
                    amount = quote.AmountH, currency = cfg.Currency, description = desc, publishableKey = cfg.PublishableKey,
                    callbackUrl = $"{web}/subscription?pay={id}",
                    methods = methods.Length > 0 ? methods : ["creditcard"],
                    networks = cfg.Networks.Where(x => x is "mada" or "visa" or "mastercard" or "amex").Distinct().DefaultIfEmpty("mada").ToArray(),
                    applePayLabel = string.IsNullOrWhiteSpace(cfg.ApplePayLabel) ? "Nazad" : cfg.ApplePayLabel,
                    metadata = new { nazad_invoice = id.ToString(CultureInfo.InvariantCulture), client = t.Id.ToString(CultureInfo.InvariantCulture) },
                },
            });
        }

        var api = PublicBase(ctx, cfg);
        var res = await Billing.CreateInvoiceAsync(control, Client(http), secret!, quote.AmountH, cfg.Currency, desc,
            $"{api}/api/sa/billing/moyasar/invoice/{id}?t={token}", $"{web}/subscription?paid={id}", $"{web}/subscription", id, t.Id, u.Username, ct);
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.billing_invoice").Where("invoice_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["checkout_mode"] = "invoice", ["moyasar_invoice_id"] = res.Id, ["moyasar_url"] = res.Url, ["status"] = res.Ok ? "pending" : "failed", ["error"] = res.Error is { Length: > 500 } e ? e[..500] : res.Error,
            }, cancellationToken: ct);
        if (!res.Ok || res.Url is null) return Fail(502, "payment_page_failed", res.Error ?? "Moyasar did not give a payment page.", "تعذر فتح صفحة الدفع. حاول مرة أخرى.");
        return Results.Ok(new { invoiceId = id.ToString(CultureInfo.InvariantCulture), paid = false, url = res.Url, quote, mode });
    }

    static async Task<IResult> CheckoutFailAsync(ControlStore control, long id, long tenantId, string by, string code, string en, string ar, CancellationToken ct)
    {
        await Log.AddAsync(control, new BillingStep(id, tenantId, "nazad", "error", false, Message: en, Actor: by), ct);
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.billing_invoice").Where("invoice_id", id).UpdateAsync(new Dictionary<string, object?> { ["status"] = "failed", ["error"] = en }, cancellationToken: ct);
        return Fail(409, code, en, ar);
    }

    /// <summary>
    /// The browser tells us what Moyasar's form did (payment created, failed, or the customer came back). Recorded on the
    /// timeline; the payment is then checked with Moyasar, never taken from the browser.
    /// </summary>
    private static async Task<IResult> PaymentReportAsync(long invoiceId, PaymentReport b, ControlStore control, IConfiguration config, IHttpClientFactory http, ICurrentUser u, CancellationToken ct)
    {
        var t = TenantContext.Current;
        if (t is null || !await OwnsAsync(control, t.Id, invoiceId, ct)) return Fail(404, "not_found", "Invoice not found.", "الفاتورة غير موجودة.");
        var pid = b.PaymentId is { Length: > 0 and <= 80 } x && x.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_') ? x : null;
        var stage = b.Stage is "completed" or "failed" or "returned" ? b.Stage : "returned";
        string? Cut(string? v, int n) => v is null ? null : v.Length <= n ? v : v[..n];
        await Log.AddAsync(control, new BillingStep(invoiceId, t.Id, "customer", "customer." + stage, stage != "failed", PaymentId: pid, PaymentStatus: Cut(b.Status, 20),
            Method: Cut(b.Method, 20), Message: Cut(b.Message, 500), Actor: u.Username), ct);
        if (pid is null) return Results.Ok(new { status = "pending", error = Cut(b.Message, 300), diagnosis = await CustomerDiagnosisAsync(control, invoiceId, "failed", ct), state = await ViewAsync(control, t.Id, null, ct) });
        var (status, error) = await Billing.SettleAsync(control, config, Client(http), invoiceId, u.Username, ct, pid);
        return Results.Ok(new { status, error, diagnosis = await CustomerDiagnosisAsync(control, invoiceId, status, ct), state = await ViewAsync(control, t.Id, null, ct) });
    }

    /// <summary>The plain reason and what to do, for the business owner, when the payment did not go through.</summary>
    static async Task<object?> CustomerDiagnosisAsync(ControlStore control, long invoiceId, string status, CancellationToken ct)
    {
        if (status == "paid") return null;
        await using var c = await control.OpenAsync(ct);
        var code = (await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).Select("failure_code").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
        return code is null ? null : Log.DiagnosisView(code, false);
    }

    /// <summary>
    /// The public address of this server. Behind IIS the request's Host is the API's own (127.0.0.1:5201), which Moyasar
    /// cannot reach: use the forwarded host, else the Host when it is a real name, else the configured return address.
    /// </summary>
    public static string PublicBase(HttpContext ctx, BillingConfig cfg)
    {
        var fwd = ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault()?.Split(',')[0].Trim();
        if (!string.IsNullOrEmpty(fwd)) return $"https://{fwd}";
        var host = ctx.Request.Host.Host;
        var internalHost = host is "localhost" or "127.0.0.1" or "api" || System.Net.IPAddress.TryParse(host, out _);
        if (!internalHost) return $"https://{ctx.Request.Host}";
        if (!string.IsNullOrWhiteSpace(cfg.ReturnBaseUrl)) return cfg.ReturnBaseUrl.TrimEnd('/');
        return $"{(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme)}://{ctx.Request.Host}";
    }

    /// <summary>Where the customer comes back to: the page they paid from (same host only), or the configured address.</summary>
    private static string ReturnBase(string? asked, BillingConfig cfg, HttpContext ctx)
    {
        if (Uri.TryCreate(asked, UriKind.Absolute, out var u) && (u.Scheme is "https" || u.Host is "localhost" or "127.0.0.1"))
        {
            var origin = ctx.Request.Headers.Origin.FirstOrDefault() ?? ctx.Request.Headers.Referer.FirstOrDefault();
            if (Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.Host == u.Host) return $"{u.Scheme}://{u.Authority}";
            if (u.Host == ctx.Request.Host.Host) return $"{u.Scheme}://{u.Authority}";
        }
        return (cfg.ReturnBaseUrl ?? PublicBase(ctx, cfg)).TrimEnd('/');
    }

    private static async Task<bool> OwnsAsync(ControlStore control, long tenantId, long invoiceId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        return await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).Where("tenant_id", tenantId).ExistsAsync(cancellationToken: ct);
    }

    private static async Task<bool> TokenOkAsync(ControlStore control, long invoiceId, string? token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token)) return false;
        await using var c = await control.OpenAsync(ct);
        var stored = await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).Select("callback_token").FirstOrDefaultAsync<string?>(cancellationToken: ct);
        return stored is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(stored), Encoding.UTF8.GetBytes(token));
    }

    private static async Task<IResult> WebhookAsync(JsonObject body, ControlStore control, IConfiguration config, IHttpClientFactory http, ILoggerFactory logs, CancellationToken ct)
    {
        var log = logs.CreateLogger("Moyasar");
        var expected = Billing.Secret(config, await Settings.PlatformSettings.GetAsync(control, Plans.WebhookKey, ct));
        var given = body["secret_token"]?.ToString() ?? "";
        var matched = expected is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));
        var type = body["type"]?.ToString() ?? "";
        /* Moyasar proves we own the URL by sending a 6-digit code that must be typed back into its dashboard.
           Keep the latest one (it expires in 30 minutes) so Ayn can show it. Nothing else happens on this event. */
        if (string.Equals(type, "webhook_verification", StringComparison.OrdinalIgnoreCase))
        {
            var code = body["data"]?["verification_code"]?.ToString();
            if (string.IsNullOrEmpty(code) || code.Length > 12) return Results.BadRequest();
            var saved = new JsonObject { ["code"] = code, ["atUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ["secretMatched"] = matched };
            await Settings.PlatformSettings.SetAsync(control, Plans.VerificationKey, saved.ToJsonString(), "Moyasar", ct);
            await Log.AddAsync(control, new BillingStep(null, null, "moyasar", "webhook.verification", matched, Message: matched ? "Webhook verification code received." : "Webhook verification code received; the secret token does not match Ayn's."), ct);
            return Results.Ok(new { received = true });
        }
        var data = body["data"] as JsonObject;
        var pay = data is not null && data["source"] is not null ? MoyasarPayment.From(data) : null;
        if (!matched)
        {
            log.LogWarning("Moyasar webhook refused: wrong or missing secret.");
            await Log.AddAsync(control, new BillingStep(null, null, "moyasar", "webhook." + (type.Length > 30 ? type[..30] : type), false, 401, PaymentId: pay?.Id,
                Message: "Refused: the secret token does not match the one saved in Ayn.", Detail: Log.Clean(body.ToJsonString())), ct);
            return Results.Unauthorized();
        }

        /* Which of our invoices? Moyasar's invoice id (invoice page), our id in the payment's metadata or description
           (our form), or the payment id the browser already reported. */
        long? id = null; long? tenant = null;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c).Query("control.billing_invoice");
            var mid = pay?.InvoiceId ?? data?["invoice_id"]?.ToString();
            long meta = 0;
            var fromDesc = pay?.Description is { } d ? System.Text.RegularExpressions.Regex.Match(d, @"#(\d{1,18}) ") : null;
            if (!string.IsNullOrEmpty(mid)) q = q.Where("moyasar_invoice_id", mid);
            else if (long.TryParse(pay?.MetaInvoice, NumberStyles.Integer, CultureInfo.InvariantCulture, out meta)) q = q.Where("invoice_id", meta);
            else if (fromDesc is { Success: true } && long.TryParse(fromDesc.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out meta)) q = q.Where("invoice_id", meta);
            else if (pay?.Id is { Length: > 0 } pid) q = q.Where("moyasar_payment_id", pid);
            else q = q.Where("invoice_id", -1);
            var row = (await q.Select("invoice_id", "tenant_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (row is not null) { id = Convert.ToInt64(row["invoice_id"]); tenant = Convert.ToInt64(row["tenant_id"]); }
        }
        var kind = "webhook." + (type.Length > 30 ? type[..30] : type);
        await Log.AddAsync(control, pay is not null ? pay.Step(id, tenant, "moyasar", kind, true, null, Log.Clean(body.ToJsonString()), "Moyasar")
            : new BillingStep(id, tenant, "moyasar", kind, Detail: Log.Clean(body.ToJsonString()), Actor: "Moyasar"), ct);
        if (id is null) return Results.Ok(new { ignored = true });
        if (type is not ("payment_paid" or "invoice_paid")) return Results.Ok(new { recorded = true });
        var (status, error) = await Billing.SettleAsync(control, config, Client(http), id.Value, "Moyasar", ct, pay?.Id);
        log.LogInformation("Moyasar webhook {Type} for invoice {Invoice}: {Status}.", type, id, status);
        return Results.Ok(new { status, error });
    }

    static object? V(IDictionary<string, object?> r, string k) => r.TryGetValue(k, out var v) ? v : null;

    public static object InvoiceView(IDictionary<string, object?> r) => new
    {
        invoiceId = Convert.ToInt64(r["invoice_id"]).ToString(CultureInfo.InvariantCulture), tenantId = Convert.ToInt64(r["tenant_id"]).ToString(CultureInfo.InvariantCulture),
        plan = r["plan_code"], cycle = r["cycle"], listPriceH = r["list_price_h"], lockedPriceH = r["locked_price_h"], clientDiscountH = r["client_discount_h"],
        coupon = r["coupon_code"], couponDiscountH = r["coupon_discount_h"], creditH = r["credit_h"], bonusDays = r["bonus_days"], amountH = r["amount_h"], status = r["status"],
        moyasarInvoiceId = r["moyasar_invoice_id"], paymentId = r["moyasar_payment_id"], periodStartUtc = Log.Utc(r["period_start_utc"]), periodEndUtc = Log.Utc(r["period_end_utc"]),
        createdBy = r["created_by"], createdAtUtc = Log.Utc(r["created_at_utc"]), paidAtUtc = Log.Utc(r["paid_at_utc"]), error = r["error"],
        receiptNo = r.TryGetValue("receipt_no", out var rn) && rn is not null ? Convert.ToInt64(rn).ToString(CultureInfo.InvariantCulture) : null,
        mode = V(r, "checkout_mode"), method = V(r, "payment_method"), brand = V(r, "card_brand"), masked = V(r, "card_masked"),
        reference = V(r, "gateway_reference"), authCode = V(r, "auth_code"), feeH = V(r, "fee_h"), lastMessage = V(r, "last_message"),
        outcome = Outcome(r), attempts = V(r, "attempts"), cancelReason = V(r, "cancel_reason"), failedAtUtc = Log.Utc(V(r, "failed_at_utc")),
        diagnosis = V(r, "failure_code") is string fc && (string?)r["status"] != "paid" ? Log.DiagnosisView(fc, true) : null,
    };

    /// <summary>
    /// What happened to the invoice, in one word: paid · processing (waiting for the customer or the bank) · failed
    /// (the last try failed; the customer can try again) · cancelled (replaced by a newer try) · expired.
    /// </summary>
    public static string Outcome(IDictionary<string, object?> r) => ((string?)r["status"]) switch
    {
        "paid" => "paid",
        "pending" => V(r, "failure_code") is string ? "failed" : "processing",
        "cancelled" => "cancelled",
        "expired" => "expired",
        _ => "failed",
    };

    public static async Task Audit(ControlStore control, long tenantId, string kind, string detail, string actor, CancellationToken ct, string? before = null, string? after = null, string? reason = null)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["kind"] = kind, ["detail"] = detail, ["actor"] = actor, ["at_utc"] = DateTime.UtcNow,
            ["before_value"] = before, ["after_value"] = after, ["reason"] = reason, ["result"] = "success",
        }, cancellationToken: ct);
    }
}
