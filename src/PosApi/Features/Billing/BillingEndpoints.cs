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
        return new
        {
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
        await using (var c = await control.OpenAsync(ct))
        {
            /* An earlier unpaid invoice for the same choice is dropped, so only one can be paid. */
            await control.Query(c).Query("control.billing_invoice").Where("tenant_id", t.Id).Where("status", "pending")
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "cancelled" }, cancellationToken: ct);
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

        var web = ReturnBase(b.ReturnUrl, cfg, ctx);
        var api = $"{(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme)}://{ctx.Request.Host}";
        var desc = $"Nazad {quote.PlanCode} — {(cycle == "annual" ? "1 year" : "1 month")} ({t.Name})";
        var res = await Billing.CreateInvoiceAsync(Client(http), secret!, quote.AmountH, cfg.Currency, desc.Length > 255 ? desc[..255] : desc,
            $"{api}/api/sa/billing/moyasar/invoice/{id}?t={token}", $"{web}/subscription?paid={id}", $"{web}/subscription", id, t.Id, ct);
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.billing_invoice").Where("invoice_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["moyasar_invoice_id"] = res.Id, ["moyasar_url"] = res.Url, ["status"] = res.Ok ? "pending" : "failed", ["error"] = res.Error,
            }, cancellationToken: ct);
        if (!res.Ok || res.Url is null) return Fail(502, "payment_page_failed", res.Error ?? "Moyasar did not give a payment page.", "تعذر فتح صفحة الدفع. حاول مرة أخرى.");
        return Results.Ok(new { invoiceId = id.ToString(CultureInfo.InvariantCulture), paid = false, url = res.Url, quote });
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
        return (cfg.ReturnBaseUrl ?? $"https://{ctx.Request.Host}").TrimEnd('/');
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
        /* Moyasar proves we own the URL by sending a 6-digit code that must be typed back into its dashboard.
           Keep the latest one (it expires in 30 minutes) so Ayn can show it. Nothing else happens on this event. */
        if (string.Equals(body["type"]?.ToString(), "webhook_verification", StringComparison.OrdinalIgnoreCase))
        {
            var code = body["data"]?["verification_code"]?.ToString();
            if (string.IsNullOrEmpty(code) || code.Length > 12) return Results.BadRequest();
            var saved = new JsonObject { ["code"] = code, ["atUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ["secretMatched"] = matched };
            await Settings.PlatformSettings.SetAsync(control, Plans.VerificationKey, saved.ToJsonString(), "Moyasar", ct);
            log.LogInformation("Moyasar webhook verification received (secret matched: {Matched}).", matched);
            return Results.Ok(new { received = true });
        }
        if (!matched || expected is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
        {
            log.LogWarning("Moyasar webhook refused: wrong or missing secret.");
            return Results.Unauthorized();
        }
        var type = body["type"]?.ToString();
        var mid = body["data"]?["invoice_id"]?.ToString();
        if (type is not ("payment_paid" or "invoice_paid") || string.IsNullOrEmpty(mid)) return Results.Ok(new { ignored = true });
        long? id;
        await using (var c = await control.OpenAsync(ct))
            id = await control.Query(c).Query("control.billing_invoice").Where("moyasar_invoice_id", mid).Select("invoice_id").FirstOrDefaultAsync<long?>(cancellationToken: ct);
        if (id is null) return Results.Ok(new { ignored = true });
        var (status, error) = await Billing.SettleAsync(control, config, Client(http), id.Value, "Moyasar", ct);
        log.LogInformation("Moyasar webhook {Type} for invoice {Invoice}: {Status}.", type, id, status);
        return Results.Ok(new { status, error });
    }

    public static object InvoiceView(IDictionary<string, object?> r) => new
    {
        invoiceId = Convert.ToInt64(r["invoice_id"]).ToString(CultureInfo.InvariantCulture), tenantId = Convert.ToInt64(r["tenant_id"]).ToString(CultureInfo.InvariantCulture),
        plan = r["plan_code"], cycle = r["cycle"], listPriceH = r["list_price_h"], lockedPriceH = r["locked_price_h"], clientDiscountH = r["client_discount_h"],
        coupon = r["coupon_code"], couponDiscountH = r["coupon_discount_h"], creditH = r["credit_h"], bonusDays = r["bonus_days"], amountH = r["amount_h"], status = r["status"],
        moyasarInvoiceId = r["moyasar_invoice_id"], paymentId = r["moyasar_payment_id"], periodStartUtc = r["period_start_utc"], periodEndUtc = r["period_end_utc"],
        createdBy = r["created_by"], createdAtUtc = r["created_at_utc"], paidAtUtc = r["paid_at_utc"], error = r["error"],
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
