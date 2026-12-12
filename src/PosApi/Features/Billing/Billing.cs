using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Features.Settings;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>A price worked out on the server. Amounts in halalas.</summary>
public sealed record Quote(string PlanCode, string Cycle, long ListPriceH, long LockedPriceH, bool KeepsOldPrice, long ClientDiscountH, string? CouponCode,
    long CouponDiscountH, string? CouponError, long CreditH, long AmountH, DateTime PeriodStartUtc, DateTime PeriodEndUtc, bool PlanChange, int BonusDays);

/// <summary>
/// Prices, Moyasar invoices and turning a paid invoice into time on a plan.
///
/// Price: the plan's current price, unless the customer is renewing the same plan and cycle without a lapse (or within
/// KeepPriceDays of the end): then the price they locked when they first paid. Then the client's own discount
/// (a fixed price or a percent, until its end date), then a coupon, then a credit for unused days of the plan being
/// replaced. Same plan: the new period starts where the current one ends. Another plan: it starts now.
/// </summary>
public static class Billing
{
    public static async Task<Quote?> QuoteAsync(ControlStore control, long tenantId, string planCode, string cycle, string? coupon, CancellationToken ct)
    {
        var cfg = await Plans.ConfigAsync(control, ct);
        var plan = await Plans.FindAsync(control, planCode, ct);
        if (plan is null || !plan.IsActive || plan.IsFree || plan.PriceFor(cycle) is not { } list || list <= 0) return null;
        await using var c = await control.OpenAsync(ct);
        var r = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenantId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
        var s = await Subscriptions.FromRowAsync(control, r, ct);
        var now = DateTime.UtcNow;
        var paidPlan = s.Status is "active" or "expired";
        var samePlan = paidPlan && s.PlanCode == plan.Code;
        var continuous = samePlan && s.Cycle == cycle && s.EndsUtc is { } e && now <= e.AddDays(cfg.KeepPriceDays);
        var keeps = continuous && s.LockedPriceH is > 0 && s.LockedCycle == cycle;
        var locked = keeps ? s.LockedPriceH!.Value : list;

        long clientDiscount = 0;
        if (s.DiscountEndsUtc is null || s.DiscountEndsUtc > now)
        {
            if (s.DiscountPriceH is { } fixedPrice && cycle == "monthly" && fixedPrice < locked) clientDiscount = locked - fixedPrice;
            else if (s.DiscountPriceH is { } fixedMonthly && cycle == "annual" && fixedMonthly * 10 < locked) clientDiscount = locked - fixedMonthly * 10;
            else if (s.DiscountPct is { } pct && pct > 0) clientDiscount = (long)Math.Round(locked * Math.Min(pct, 100m) / 100m);
        }
        var afterClient = locked - clientDiscount;

        long couponOff = 0; string? couponErr = null; string? couponCode = null;
        if (!string.IsNullOrWhiteSpace(coupon))
        {
            couponCode = coupon.Trim().ToUpperInvariant();
            var cp = (await control.Query(c).Query("control.coupon").Where("code", couponCode).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            couponErr = await CouponProblemAsync(control, c, cp, tenantId, plan.Code, cycle, ct);
            if (couponErr is null)
            {
                var value = Convert.ToDecimal(cp!["value"]);
                couponOff = (string)cp["kind"]! == "percent" ? (long)Math.Round(afterClient * Math.Min(value, 100m) / 100m) : Math.Min(afterClient, (long)Math.Round(value * 100m));
            }
            else couponCode = null;
        }

        /* Moving to another paid plan while time is left: the unused days of the current one count as money. */
        long credit = 0;
        var start = now;
        if (samePlan && s.EndsUtc is { } end && end > now) start = end;
        else if (s.Status == "active" && !samePlan && s.EndsUtc is { } left && left > now && s.LockedPriceH is { } paid && s.StartsUtc is { } began && left > began)
            credit = (long)Math.Floor(paid * ((left - now).TotalDays / (left - began).TotalDays));
        var due = afterClient - couponOff;
        var amount = Math.Max(0, due - credit);
        var periodEnd = cycle == "annual" ? start.AddYears(1) : start.AddMonths(1);
        /* Unused value beyond the new price (e.g. a year of Management → Basic monthly) is not lost: it becomes days on the new plan. */
        var bonus = 0;
        if (credit > due && locked > 0)
        {
            var perDay = locked / (periodEnd - start).TotalDays;
            bonus = (int)Math.Floor((credit - due) / perDay);
            periodEnd = periodEnd.AddDays(bonus);
        }
        return new Quote(plan.Code, cycle, list, locked, keeps, clientDiscount, couponCode, couponOff, couponErr, credit, amount, start, periodEnd, paidPlan && !samePlan, bonus);
    }

    private static async Task<string?> CouponProblemAsync(ControlStore control, System.Data.Common.DbConnection c, IDictionary<string, object?>? cp, long tenantId, string plan, string cycle, CancellationToken ct)
    {
        if (cp is null || cp["is_active"] is not true) return "This code is not valid.";
        var now = DateTime.UtcNow;
        if (cp["starts_utc"] is DateTime st && st > now) return "This code is not active yet.";
        if (cp["expires_utc"] is DateTime ex && ex <= now) return "This code has expired.";
        if (cp["max_uses"] is not null && Convert.ToInt32(cp["used"]) >= Convert.ToInt32(cp["max_uses"])) return "This code has been used up.";
        string[] List(object? v) { try { return v is string s && s.Length > 0 ? JsonSerializer.Deserialize<string[]>(s) ?? [] : []; } catch (JsonException) { return []; } }
        var plans = List(cp["plans"]); var cycles = List(cp["cycles"]);
        if (plans.Length > 0 && !plans.Contains(plan, StringComparer.OrdinalIgnoreCase)) return "This code is not for this plan.";
        if (cycles.Length > 0 && !cycles.Contains(cycle)) return cycle == "annual" ? "This code is for monthly payments only." : "This code is for yearly payments only.";
        if (cp["once_per_client"] is true && await control.Query(c).Query("control.coupon_use").Where("code", (string)cp["code"]!).Where("tenant_id", tenantId).ExistsAsync(cancellationToken: ct))
            return "You have already used this code.";
        return null;
    }

    /* ------------------------------------------------------------------ Moyasar */

    public static string? Secret(IConfiguration config, string? enc) => enc is null ? null : SecretBox.Unprotect(enc, config, Plans.Purpose);

    public static async Task<string?> SecretKeyAsync(ControlStore control, IConfiguration config, CancellationToken ct) =>
        Secret(config, await PlatformSettings.GetAsync(control, Plans.SecretKey, ct));

    private static string Base() => (Environment.GetEnvironmentVariable("MOYASAR_BASE_URL") ?? "https://api.moyasar.com").TrimEnd('/');

    private static HttpRequestMessage Req(HttpMethod m, string path, string secret, JsonObject? body = null)
    {
        var req = new HttpRequestMessage(m, Base() + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(secret + ":")));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    public sealed record MoyasarInvoice(bool Ok, string? Id, string? Url, string? Status, long Amount, string? Currency, string? PaymentId, string? Error);

    public static async Task<MoyasarInvoice> CreateInvoiceAsync(HttpClient http, string secret, long amountH, string currency, string description, string callbackUrl,
        string successUrl, string backUrl, long invoiceId, long tenantId, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["amount"] = amountH, ["currency"] = currency, ["description"] = description, ["callback_url"] = callbackUrl,
            ["success_url"] = successUrl, ["back_url"] = backUrl,
            ["expired_at"] = DateTime.UtcNow.AddHours(24).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["metadata"] = new JsonObject { ["nazad_invoice"] = invoiceId.ToString(CultureInfo.InvariantCulture), ["client"] = tenantId.ToString(CultureInfo.InvariantCulture) },
        };
        return await SendAsync(http, Req(HttpMethod.Post, "/v1/invoices", secret, body), ct);
    }

    public static Task<MoyasarInvoice> FetchInvoiceAsync(HttpClient http, string secret, string id, CancellationToken ct) =>
        SendAsync(http, Req(HttpMethod.Get, "/v1/invoices/" + Uri.EscapeDataString(id), secret), ct);

    private static async Task<MoyasarInvoice> SendAsync(HttpClient http, HttpRequestMessage req, CancellationToken ct)
    {
        using (req)
        {
            try
            {
                using var res = await http.SendAsync(req, ct);
                var text = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                {
                    var msg = (int)res.StatusCode == 401 ? "Moyasar refused the secret key (check Ayn → Settings → Billing)." : $"Moyasar answered {(int)res.StatusCode}.";
                    try { if (JsonNode.Parse(text)?["message"]?.ToString() is { Length: > 0 } m) msg += " " + m; } catch (JsonException) { }
                    return new(false, null, null, null, 0, null, null, msg);
                }
                var j = JsonNode.Parse(text)!;
                var paid = (j["payments"] as JsonArray)?.FirstOrDefault(p => p?["status"]?.ToString() == "paid");
                return new(true, j["id"]?.ToString(), j["url"]?.ToString(), j["status"]?.ToString(), j["amount"]?.GetValue<long>() ?? 0, j["currency"]?.ToString(), paid?["id"]?.ToString(), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                return new(false, null, null, null, 0, null, null, "Moyasar could not be reached.");
            }
        }
    }

    public static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    /* ------------------------------------------------------------------ activation */

    /// <summary>
    /// Checks the invoice with Moyasar (never trusts the caller), and when it is paid for the exact amount, adds the time
    /// to the plan. Safe to call any number of times: the first call that sees "paid" does the work.
    /// </summary>
    public static async Task<(string Status, string? Error)> SettleAsync(ControlStore control, IConfiguration config, HttpClient http, long invoiceId, string by, CancellationToken ct)
    {
        IDictionary<string, object?>? inv;
        await using (var c = await control.OpenAsync(ct))
            inv = (await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (inv is null) return ("missing", "Invoice not found.");
        if ((string)inv["status"]! == "paid") return ("paid", null);
        var amount = Convert.ToInt64(inv["amount_h"]);
        string? paymentId = null;
        if (amount > 0)
        {
            var secret = await SecretKeyAsync(control, config, ct);
            if (secret is null || inv["moyasar_invoice_id"] is not string mid) return ("pending", "Payments are not set up.");
            var m = await FetchInvoiceAsync(http, secret, mid, ct);
            if (!m.Ok) return ("pending", m.Error);
            if (m.Status != "paid") return (m.Status is "expired" or "canceled" or "failed" ? await MarkAsync(control, invoiceId, m.Status == "canceled" ? "cancelled" : m.Status!, ct) : "pending", null);
            if (m.Amount != amount || !string.Equals(m.Currency, "SAR", StringComparison.OrdinalIgnoreCase)) return ("pending", "The paid amount does not match the invoice. Contact support.");
            paymentId = m.PaymentId;
        }
        return await ActivateAsync(control, invoiceId, paymentId, by, ct);
    }

    private static async Task<string> MarkAsync(ControlStore control, long invoiceId, string status, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.billing_invoice").Where("invoice_id", invoiceId).Where("status", "pending").UpdateAsync(new Dictionary<string, object?> { ["status"] = status }, cancellationToken: ct);
        return status;
    }

    public static async Task<(string Status, string? Error)> ActivateAsync(ControlStore control, long invoiceId, string? paymentId, string by, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var q = control.Query(c);
        var now = DateTime.UtcNow;
        /* Claim the invoice: only one caller turns pending into paid. */
        if (await q.Query("control.billing_invoice").Where("invoice_id", invoiceId).Where("status", "pending")
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "paid", ["paid_at_utc"] = now, ["moyasar_payment_id"] = paymentId }, tx, cancellationToken: ct) == 0)
        {
            await tx.RollbackAsync(ct);
            return ("paid", null);
        }
        var inv = (await q.Query("control.billing_invoice").Where("invoice_id", invoiceId).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
        var tenantId = Convert.ToInt64(inv["tenant_id"]);
        var t = (await q.Query("control.tenant").Where("tenant_id", tenantId).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
        var plan = (string)inv["plan_code"]!; var cycle = (string)inv["cycle"]!;
        /* Recompute the period now (the customer may have paid hours after asking). */
        var ends = t["subscription_ends"] is DateTime e0 ? DateTime.SpecifyKind(e0, DateTimeKind.Utc) : (DateTime?)null;
        var same = (t["plan_code"] as string) == plan && t["is_trial"] is not true;
        var start = same && ends is { } e && e > now ? e : now;
        var end = (cycle == "annual" ? start.AddYears(1) : start.AddMonths(1)).AddDays(Convert.ToInt32(inv["bonus_days"] ?? 0));
        var locked = Convert.ToInt64(inv["locked_price_h"]);
        await q.Query("control.tenant").Where("tenant_id", tenantId).UpdateAsync(new Dictionary<string, object?>
        {
            ["plan_code"] = plan, ["billing_cycle"] = cycle, ["is_trial"] = false, ["subscription_starts"] = same ? t["subscription_starts"] ?? now : now,
            ["subscription_ends"] = end, ["locked_price_h"] = locked, ["locked_cycle"] = cycle, ["mrr_h"] = cycle == "annual" ? locked / 12 : locked,
            ["renewals"] = Convert.ToInt32(t["renewals"] ?? 0) + 1, ["last_renewed_at_utc"] = now, ["updated_at_utc"] = now,
            ["status"] = (t["status"] as string) is "suspended" && (t["status_reason"] as string) == "non_payment" ? "active" : t["status"],
        }, tx, cancellationToken: ct);
        await q.Query("control.billing_invoice").Where("invoice_id", invoiceId).UpdateAsync(new Dictionary<string, object?> { ["period_start_utc"] = start, ["period_end_utc"] = end }, tx, cancellationToken: ct);
        var amount = Convert.ToInt64(inv["amount_h"]);
        if (amount > 0)
            await q.Query("control.payment").InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["amount_h"] = amount, ["method"] = "moyasar", ["reference"] = paymentId ?? inv["moyasar_invoice_id"],
                ["period"] = $"{plan} {cycle} {start:yyyy-MM-dd}→{end:yyyy-MM-dd}", ["note"] = $"Nazad invoice {invoiceId}", ["paid_on"] = now.Date,
                ["recorded_by"] = by, ["recorded_at_utc"] = now,
            }, tx, cancellationToken: ct);
        if (inv["coupon_code"] is string code)
        {
            await q.Query("control.coupon_use").InsertAsync(new Dictionary<string, object?> { ["code"] = code, ["tenant_id"] = tenantId, ["invoice_id"] = invoiceId, ["discount_h"] = inv["coupon_discount_h"], ["at_utc"] = now }, tx, cancellationToken: ct);
            await q.Query("control.coupon").Where("code", code).IncrementAsync("used", 1, tx, cancellationToken: ct);
        }
        await q.Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["kind"] = "subscription.paid", ["detail"] = $"{plan} {cycle} paid {amount / 100m:0.00} SAR, until {end:yyyy-MM-dd}",
            ["actor"] = by, ["at_utc"] = now, ["label"] = $"invoice {invoiceId}", ["after_value"] = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["result"] = "success",
        }, tx, cancellationToken: ct);
        await q.Query("control.notification").InsertAsync(new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["kind"] = "subscription", ["severity"] = "info", ["title"] = $"Paid: {plan} ({cycle})",
            ["body"] = $"{amount / 100m:0.00} SAR through Moyasar. Active until {end:yyyy-MM-dd}.", ["is_read"] = false, ["at_utc"] = now,
        }, tx, cancellationToken: ct);
        await tx.CommitAsync(ct);
        Subscriptions.Forget(tenantId); control.Forget();
        return ("paid", null);
    }
}
