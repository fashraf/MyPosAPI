using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Features.Settings;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// The cancellation policy, set in Ayn. Amounts are in halalas.
/// Monthly / Annual: period_end = no refund, the plan works to the end of what was paid;
///                   prorata    = the unused days come back;
///                   used_months (annual) = the months used are charged at the monthly price (the yearly discount is
///                                 only for a full year) and the rest comes back. A started month counts in full once
///                                 <see cref="CountMonthAfterDays"/> days of it were used; before that, by the day.
/// Periods paid in advance that have not started yet always come back in full (less the fee).
/// </summary>
public sealed record CancellationPolicy
{
    /// <summary>Full refund, no fee, within this many days of the client's first ever payment (0 = off).</summary>
    public int MoneyBackDays { get; init; } = 7;
    public string Monthly { get; init; } = "period_end";
    public string Annual { get; init; } = "used_months";
    public int CountMonthAfterDays { get; init; } = 15;
    /// <summary>Cancellation fee: this percent of the refund, plus a fixed amount.</summary>
    public decimal FeePct { get; init; } = 10;
    public long FeeFixedH { get; init; }
    /// <summary>Refunds smaller than this are not sent.</summary>
    public long MinRefundH { get; init; } = 1000;
    /// <summary>True: a refund waits for Ayn to approve it. False: it goes back to the card at once.</summary>
    public bool ReviewRefunds { get; init; } = true;
    /// <summary>How long data is kept for export after an account is closed at the client's request.</summary>
    public int DataDays { get; init; } = 90;
    public string? NoteEn { get; init; }
    public string? NoteAr { get; init; }
}

public sealed record CancelBody(string? Mode, string? Reason, string? Comment, long? ConfirmRefundH);
public sealed record RefundDecisionBody(string? Note);

/// <summary>One paid period in the quote.</summary>
public sealed record QuoteLine(long InvoiceId, string Cycle, DateTime StartUtc, DateTime EndUtc, long PaidH, long UsedH, long RefundableH, string Rule,
    int UsedDays, int TotalDays, string? Method, string? Masked, string? PaymentId);

public sealed record CancelQuote(bool CanCancel, string Status, string PlanCode, string? Cycle, DateTime? EndsUtc, bool MoneyBack, List<QuoteLine> Lines,
    long PaidH, long UsedH, long RefundableH, long FeeH, long RefundH, bool BelowMinimum, string[] Modes, string Recommended, bool ReviewRefunds,
    bool ScheduledAtPeriodEnd);

/// <summary>
/// Cancelling a subscription from POSMAIN: the quote (what comes back, the fee, what is lost), cancelling now (the
/// refund goes back to the same card, Apple Pay or STC Pay through Moyasar) or at the end of the paid period, undoing
/// a scheduled cancellation, the client's time on Nazad, and an Excel report of their data. Ayn sets the policy and
/// approves refunds. Nothing here trusts the browser: the amount is worked out again and must match what was shown.
/// </summary>
public static class Cancellation
{
    public const string PolicyKey = "billing.cancellation";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Reasons = ["too_expensive", "missing_feature", "hard_to_use", "closing_business", "switching", "temporary", "support", "other"];

    public static async Task<CancellationPolicy> PolicyAsync(ControlStore control, CancellationToken ct)
    {
        var raw = await PlatformSettings.GetAsync(control, PolicyKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return new CancellationPolicy();
        try { return JsonSerializer.Deserialize<CancellationPolicy>(raw, Json) ?? new CancellationPolicy(); } catch (JsonException) { return new CancellationPolicy(); }
    }

    /* ───────────────────────── the quote ───────────────────────── */

    public static async Task<CancelQuote> QuoteAsync(ControlStore control, long tenantId, DateTime now, CancellationToken ct)
    {
        var policy = await PolicyAsync(control, ct);
        var cfg = await Plans.ConfigAsync(control, ct);
        var s = await Subscriptions.ForAsync(control, tenantId, ct, fresh: true);
        List<IDictionary<string, object?>> paid;
        DateTime? firstPaid;
        bool scheduled;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            paid = (await q.Query("control.billing_invoice").Where("tenant_id", tenantId).Where("status", "paid").Where("amount_h", ">", 0)
                .Where("period_end_utc", ">", now).OrderBy("period_start_utc").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            firstPaid = (await q.Query("control.billing_invoice").Where("tenant_id", tenantId).Where("status", "paid").Where("amount_h", ">", 0)
                .OrderBy("paid_at_utc").Limit(1).Select("paid_at_utc").GetAsync<DateTime?>(cancellationToken: ct)).FirstOrDefault();
            scheduled = (await q.Query("control.tenant").Where("tenant_id", tenantId).Select("cancel_at_period_end").GetAsync<bool?>(cancellationToken: ct)).FirstOrDefault() ?? false;
        }
        var plans = await Plans.AllAsync(control, ct);
        var moneyBack = policy.MoneyBackDays > 0 && firstPaid is { } fp && now < Utc(fp).AddDays(policy.MoneyBackDays)
            && paid.Any(i => i["paid_at_utc"] is DateTime p && Math.Abs((Utc(p) - Utc(fp)).TotalMinutes) < 1);

        var lines = new List<QuoteLine>();
        foreach (var inv in paid)
        {
            var cycle = (string)inv["cycle"]!;
            var start = Utc((DateTime)inv["period_start_utc"]!);
            var end = Utc((DateTime)inv["period_end_utc"]!);
            var amount = Convert.ToInt64(inv["amount_h"]);
            var already = inv.TryGetValue("refunded_h", out var rf) && rf is not null ? Convert.ToInt64(rf) : 0;
            var totalDays = Math.Max(1, (int)Math.Round((end - start).TotalDays));
            var usedDays = start >= now ? 0 : Math.Min(totalDays, Days(now - start));
            var rule = moneyBack ? "money_back" : start >= now ? "not_started" : cycle == "annual" ? policy.Annual : policy.Monthly;
            long used = rule switch
            {
                "money_back" or "not_started" => 0,
                "prorata" => (long)Math.Round(amount * (double)usedDays / totalDays),
                "used_months" => UsedMonths(start, now, amount, MonthlyPrice(plans, (string)inv["plan_code"]!, amount), policy.CountMonthAfterDays),
                _ => amount, // period_end: nothing comes back for the period in progress
            };
            used = Math.Clamp(used, 0, amount);
            var lineRefundable = Math.Max(0, amount - used - already);
            lines.Add(new QuoteLine(Convert.ToInt64(inv["invoice_id"]), cycle, start, end, amount, used, lineRefundable, rule, usedDays, totalDays,
                inv.TryGetValue("payment_method", out var m) ? m as string : null, inv.TryGetValue("card_masked", out var mk) ? mk as string : null, inv["moyasar_payment_id"] as string));
        }
        var refundable = lines.Sum(l => l.RefundableH);
        var fee = moneyBack || refundable == 0 ? 0 : Math.Min(refundable, (long)Math.Round(refundable * policy.FeePct / 100m) + policy.FeeFixedH);
        var refund = refundable - fee;
        var below = refund > 0 && refund < policy.MinRefundH;
        if (below) refund = 0;
        var paidSub = s.Status == "active" && s.PlanCode != cfg.FreePlan;
        var modes = !paidSub ? (s.Status == "trial" ? new[] { "now" } : Array.Empty<string>())
            : refund > 0 ? new[] { "now", "period_end" } : new[] { "period_end", "now" };
        return new CancelQuote(modes.Length > 0, s.Status, s.PlanCode, s.Cycle, s.EndsUtc, moneyBack, lines, lines.Sum(l => l.PaidH), lines.Sum(l => l.UsedH),
            refundable, fee, refund, below, modes, modes.FirstOrDefault() ?? "", policy.ReviewRefunds, scheduled);
    }

    /// <summary>The months used at the monthly price: whole months, then the started month in full after the threshold, else by the day.</summary>
    public static long UsedMonths(DateTime start, DateTime now, long paid, long monthlyH, int countAfterDays)
    {
        if (now <= start) return 0;
        var months = 0;
        while (start.AddMonths(months + 1) <= now) months++;
        var partialDays = Days(now - start.AddMonths(months));
        var used = months * monthlyH + (partialDays >= countAfterDays ? monthlyH : (long)Math.Round(monthlyH * partialDays / 30.0));
        return Math.Min(paid, used);
    }

    /// <summary>Days used: a started day counts, after its first hour (so a period cancelled at the same time of day it began is not a day ahead).</summary>
    static int Days(TimeSpan span) => Math.Max(0, (int)Math.Ceiling(span.TotalDays - 1 / 24.0));

    static long MonthlyPrice(List<Plan> plans, string code, long annualPaid) =>
        plans.FirstOrDefault(p => p.Code == code)?.MonthlyH is { } m && m > 0 ? m : (long)Math.Round(annualPaid / 12.0);

    static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);

    /* ───────────────────────── what the client sees ───────────────────────── */

    /// <summary>Quote, what they lose, their time on Nazad, and any cancellation already scheduled.</summary>
    static async Task<object> ScreenAsync(ControlStore control, IDb db, long tenantId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var quote = await QuoteAsync(control, tenantId, now, ct);
        var policy = await PolicyAsync(control, ct);
        var cfg = await Plans.ConfigAsync(control, ct);
        var plans = await Plans.AllAsync(control, ct);
        var current = plans.FirstOrDefault(p => p.Code == quote.PlanCode);
        var free = plans.FirstOrDefault(p => p.Code == cfg.FreePlan);
        var lost = Plans.Catalogue.Where(f => current?.Features.Contains(f.Key) == true && free?.Features.Contains(f.Key) != true)
            .Select(f => new { key = f.Key, nameEn = f.En, nameAr = f.Ar });
        object? scheduled = null;
        await using (var c = await control.OpenAsync(ct))
        {
            var r = (await control.Query(c).Query("control.billing_cancellation").Where("tenant_id", tenantId).Where("status", "scheduled").OrderByDesc("cancel_id").Limit(1)
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (r is not null) scheduled = new { cancelId = r["cancel_id"], effectiveAtUtc = Log.Utc(r["effective_at_utc"]), reason = r["reason"] };
        }
        return new
        {
            quote, scheduled, reasons = Reasons, freePlan = free is null ? null : new { code = free.Code, nameEn = free.NameEn, nameAr = free.NameAr, limits = free.Limits },
            plan = current is null ? null : new { code = current.Code, nameEn = current.NameEn, nameAr = current.NameAr },
            lostFeatures = lost, journey = await JourneyAsync(control, db, tenantId, ct),
            policy = new { policy.MoneyBackDays, policy.Monthly, policy.Annual, policy.CountMonthAfterDays, policy.FeePct, policy.FeeFixedH, policy.MinRefundH, policy.DataDays },
        };
    }

    /// <summary>The client's time on Nazad: since when, sales, orders, users, branches, items, best month, paid to Nazad.</summary>
    public static async Task<object> JourneyAsync(ControlStore control, IDb db, long tenantId, CancellationToken ct)
    {
        DateTime? since; long paidToNazad;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            since = (await q.Query("control.tenant").Where("tenant_id", tenantId).Select("created_at_utc").GetAsync<DateTime?>(cancellationToken: ct)).FirstOrDefault();
            paidToNazad = await q.Query("control.billing_invoice").Where("tenant_id", tenantId).Where("status", "paid").SumAsync<long?>("amount_h", cancellationToken: ct) ?? 0;
        }
        long orders = 0, salesH = 0, users = 0, branches = 0, items = 0, zatca = 0;
        DateTime? firstSale = null, lastSale = null;
        string? bestMonth = null; long bestMonthH = 0;
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            async Task<long> Safe(Func<Task<long>> f) { try { return await f(); } catch (Exception) { return 0; } }
            SqlKata.Query Sales() => q.Query("sales.sale").Where("status", "<>", "voided");
            orders = await Safe(() => Sales().CountAsync<long>(cancellationToken: ct));
            salesH = await Safe(async () => await Sales().SumAsync<long?>("total_h", cancellationToken: ct) ?? 0);
            users = await Safe(() => q.Query("core.app_user").Where("status", "active").CountAsync<long>(cancellationToken: ct));
            branches = await Safe(() => q.Query("core.branch").CountAsync<long>(cancellationToken: ct));
            items = await Safe(() => q.Query("core.catalog_item").CountAsync<long>(cancellationToken: ct));
            zatca = await Safe(() => q.Query("sales.zatca_document").CountAsync<long>(cancellationToken: ct));
            try { firstSale = await Sales().MinAsync<DateTime?>("sold_at_utc", cancellationToken: ct); lastSale = await Sales().MaxAsync<DateTime?>("sold_at_utc", cancellationToken: ct); } catch (Exception) { }
            try
            {
                var months = await MonthlySalesAsync(db, conn, ct);
                var best = months.OrderByDescending(m => m.TotalH).FirstOrDefault();
                if (best.TotalH > 0) { bestMonth = best.Month; bestMonthH = best.TotalH; }
            }
            catch (Exception) { }
        }
        catch (Exception) { /* the client's database is unreachable: show what the control database knows */ }
        var start = firstSale ?? since;
        return new
        {
            sinceUtc = since, days = start is { } s0 ? Math.Max(1, (int)(DateTime.UtcNow - Utc(s0)).TotalDays) : 0,
            orders, salesH, averageH = orders == 0 ? 0 : salesH / orders, users, branches, items, zatcaInvoices = zatca,
            firstSaleUtc = firstSale, lastSaleUtc = lastSale, bestMonth, bestMonthH, paidToNazadH = paidToNazad,
        };
    }

    static async Task<List<(string Month, long Orders, long TotalH)>> MonthlySalesAsync(IDb db, System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        /* Grouped in C#: the month expression differs between engines, and a client has at most a few hundred thousand sales. */
        var rows = await db.Query(conn).Query("sales.sale").Where("status", "<>", "voided").Select("sold_at_utc", "total_h").GetAsync<(DateTime SoldAtUtc, long TotalH)>(cancellationToken: ct);
        return rows.GroupBy(r => r.SoldAtUtc.AddHours(3).ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .Select(g => (g.Key, (long)g.Count(), g.Sum(r => r.TotalH))).OrderBy(g => g.Key).ToList();
    }

    /* ───────────────────────── cancelling ───────────────────────── */

    static async Task<IResult> CancelAsync(CancelBody b, ControlStore control, IConfiguration config, IHttpClientFactory hf, ICurrentUser u, CancellationToken ct)
    {
        var t = TenantContext.Current;
        if (t is null) return BillingEndpoints.Fail(409, "single_business", "Plans need the platform mode.", "الخطط تحتاج إلى وضع المنصة.");
        if (b.Reason is not { } reason || !Reasons.Contains(reason))
            return BillingEndpoints.Fail(422, "reason_required", "Tell us why you are leaving (choose a reason).", "أخبرنا بسبب المغادرة (اختر سببًا).");
        var now = DateTime.UtcNow;
        var quote = await QuoteAsync(control, t.Id, now, ct);
        var mode = b.Mode ?? quote.Recommended;
        if (!quote.CanCancel || !quote.Modes.Contains(mode))
            return BillingEndpoints.Fail(409, "cannot_cancel", "There is no paid subscription to cancel.", "لا يوجد اشتراك مدفوع لإلغائه.");
        if (quote.ScheduledAtPeriodEnd && mode == "period_end")
            return BillingEndpoints.Fail(409, "already_scheduled", "Your subscription is already set to end on its end date.", "اشتراكك مجدول للانتهاء في تاريخ انتهائه بالفعل.");
        var refund = mode == "now" ? quote.RefundH : 0;
        /* The amount on screen must still be right (a day may have passed, or the policy changed). */
        if (mode == "now" && b.ConfirmRefundH is { } seen && seen != refund)
            return Results.Json(new { code = "quote_changed", message = "The refund amount changed. Please check it again.", messageAr = "تغير مبلغ الاسترداد، يرجى مراجعته مرة أخرى.", quote }, statusCode: 409);

        var policy = await PolicyAsync(control, ct);
        var cfg = await Plans.ConfigAsync(control, ct);
        var comment = string.IsNullOrWhiteSpace(b.Comment) ? null : b.Comment.Trim()[..Math.Min(1000, b.Comment.Trim().Length)];
        var refundIds = new List<long>();
        long cancelId;
        await using (var c = await control.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            var q = control.Query(c);
            cancelId = await q.Query("control.billing_cancellation").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["tenant_id"] = t.Id, ["mode"] = mode, ["status"] = mode == "now" ? "done" : "scheduled", ["plan_code"] = quote.PlanCode, ["cycle"] = quote.Cycle,
                ["reason"] = reason, ["comment"] = comment, ["refund_h"] = refund, ["fee_h"] = mode == "now" ? quote.FeeH : 0,
                ["quote_json"] = JsonSerializer.Serialize(quote, Json), ["requested_by"] = u.Username, ["requested_at_utc"] = now,
                ["effective_at_utc"] = mode == "now" ? now : quote.EndsUtc,
            }, tx, cancellationToken: ct);
            if (mode == "now")
            {
                await q.Query("control.tenant").Where("tenant_id", t.Id).UpdateAsync(new Dictionary<string, object?>
                {
                    ["plan_code"] = cfg.FreePlan, ["is_trial"] = false, ["billing_cycle"] = null, ["subscription_ends"] = now, ["mrr_h"] = 0,
                    ["cancel_at_period_end"] = false, ["updated_at_utc"] = now,
                }, tx, cancellationToken: ct);
                await q.Query("control.billing_invoice").Where("tenant_id", t.Id).Where("status", "pending")
                    .UpdateAsync(new Dictionary<string, object?> { ["status"] = "cancelled", ["cancel_reason"] = "Subscription cancelled" }, tx, cancellationToken: ct);
                /* The paid periods end now (their original dates stay in the saved quote), so they are never quoted again. */
                await q.Query("control.billing_invoice").Where("tenant_id", t.Id).Where("status", "paid").Where("period_end_utc", ">", now)
                    .UpdateAsync(new Dictionary<string, object?> { ["period_end_utc"] = now, ["cancel_reason"] = $"Subscription cancelled (cancellation {cancelId})" }, tx, cancellationToken: ct);
                /* The refund, split over the paid periods it comes from (newest first takes the fee). */
                var left = refund;
                foreach (var line in quote.Lines.Where(l => l.RefundableH > 0).OrderBy(l => l.StartUtc))
                {
                    if (left <= 0) break;
                    var share = Math.Min(left, line.RefundableH);
                    left -= share;
                    var status = line.PaymentId is null ? "manual" : policy.ReviewRefunds ? "review" : "processing";
                    refundIds.Add(await q.Query("control.billing_refund").InsertGetIdAsync<long>(new Dictionary<string, object?>
                    {
                        ["cancel_id"] = cancelId, ["tenant_id"] = t.Id, ["invoice_id"] = line.InvoiceId, ["payment_id"] = line.PaymentId, ["method"] = line.Method,
                        ["masked"] = line.Masked, ["amount_h"] = share, ["status"] = status,
                        ["message"] = line.PaymentId is null ? "No Moyasar payment on this invoice: pay it back by bank transfer and mark it done." : null,
                        ["created_at_utc"] = now,
                    }, tx, cancellationToken: ct));
                }
            }
            else
            {
                await q.Query("control.tenant").Where("tenant_id", t.Id).UpdateAsync(new Dictionary<string, object?> { ["cancel_at_period_end"] = true, ["updated_at_utc"] = now }, tx, cancellationToken: ct);
            }
            await q.Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = t.Id, ["kind"] = "subscription.cancelled", ["actor"] = u.Username, ["at_utc"] = now, ["result"] = "success", ["label"] = $"cancellation {cancelId}",
                ["detail"] = mode == "now"
                    ? $"Cancelled now ({reason}); refund {refund / 100m:0.00} SAR, fee {quote.FeeH / 100m:0.00} SAR{(policy.ReviewRefunds && refund > 0 ? ", waiting for approval in Ayn" : "")}"
                    : $"Ends on {quote.EndsUtc:yyyy-MM-dd} ({reason}); no refund",
            }, tx, cancellationToken: ct);
            await q.Query("control.notification").InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = t.Id, ["kind"] = "subscription", ["severity"] = "warning", ["at_utc"] = now, ["is_read"] = false,
                ["title"] = mode == "now" ? "Subscription cancelled" : "Subscription will end",
                ["body"] = mode == "now"
                    ? (refund > 0 ? $"{refund / 100m:0.00} SAR goes back to the card or wallet you paid with." : "No refund is due.") + $" You are now on {cfg.FreePlan}."
                    : $"Your plan works until {quote.EndsUtc:yyyy-MM-dd}, then moves to {cfg.FreePlan}.",
            }, tx, cancellationToken: ct);
            await tx.CommitAsync(ct);
        }
        Subscriptions.Forget(t.Id); control.Forget();
        if (mode == "now" && !policy.ReviewRefunds)
            foreach (var id in refundIds) await SendRefundAsync(control, config, hf, id, "auto (" + u.Username + ")", ct);
        return Results.Ok(new { cancelId, mode, refundH = refund, review = policy.ReviewRefunds && refund > 0, refunds = await RefundsOfAsync(control, cancelId, ct) });
    }

    static async Task<IResult> UndoAsync(ControlStore control, ICurrentUser u, CancellationToken ct)
    {
        var t = TenantContext.Current;
        if (t is null) return Results.Ok(new { undone = false });
        var now = DateTime.UtcNow;
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var n = await q.Query("control.billing_cancellation").Where("tenant_id", t.Id).Where("status", "scheduled")
            .UpdateAsync(new Dictionary<string, object?> { ["status"] = "undone", ["undone_at_utc"] = now }, cancellationToken: ct);
        await q.Query("control.tenant").Where("tenant_id", t.Id).UpdateAsync(new Dictionary<string, object?> { ["cancel_at_period_end"] = false, ["updated_at_utc"] = now }, cancellationToken: ct);
        if (n > 0)
            await q.Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
            { ["tenant_id"] = t.Id, ["kind"] = "subscription.kept", ["actor"] = u.Username, ["at_utc"] = now, ["result"] = "success", ["detail"] = "Scheduled cancellation undone" }, cancellationToken: ct);
        Subscriptions.Forget(t.Id); control.Forget();
        return Results.Ok(new { undone = n > 0 });
    }

    /// <summary>Cancellations set for the end of the period whose end has come: the client moves to Free. Called by the reminder worker.</summary>
    public static async Task FinishDueAsync(ControlStore control, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var cfg = await Plans.ConfigAsync(control, ct);
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var due = (await q.Query("control.tenant").Where("cancel_at_period_end", true).Where("subscription_ends", "<=", now).Select("tenant_id")
            .GetAsync<long>(cancellationToken: ct)).ToList();
        foreach (var id in due)
        {
            await q.Query("control.tenant").Where("tenant_id", id).UpdateAsync(new Dictionary<string, object?>
            { ["plan_code"] = cfg.FreePlan, ["is_trial"] = false, ["billing_cycle"] = null, ["mrr_h"] = 0, ["cancel_at_period_end"] = false, ["updated_at_utc"] = now }, cancellationToken: ct);
            await q.Query("control.billing_cancellation").Where("tenant_id", id).Where("status", "scheduled").UpdateAsync(new Dictionary<string, object?> { ["status"] = "done" }, cancellationToken: ct);
            await q.Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
            { ["tenant_id"] = id, ["kind"] = "subscription.ended", ["actor"] = "system", ["at_utc"] = now, ["result"] = "success", ["detail"] = $"Cancelled plan ended; now on {cfg.FreePlan}" }, cancellationToken: ct);
            Subscriptions.Forget(id);
        }
        if (due.Count > 0) control.Forget();
    }

    /* ───────────────────────── refunds through Moyasar ───────────────────────── */

    /// <summary>Sends one refund to Moyasar (back to the card, Apple Pay or STC Pay of the original payment). Gives it its refund number when it succeeds.</summary>
    public static async Task<(bool Ok, string Message)> SendRefundAsync(ControlStore control, IConfiguration config, IHttpClientFactory hf, long refundId, string by, CancellationToken ct)
    {
        IDictionary<string, object?>? r;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            /* Claim it: only one caller sends a refund. */
            if (await q.Query("control.billing_refund").Where("refund_id", refundId).WhereIn("status", new[] { "review", "processing", "failed" })
                    .UpdateAsync(new Dictionary<string, object?> { ["status"] = "sending", ["decided_by"] = by }, cancellationToken: ct) == 0)
                return (false, "This refund is not waiting to be sent.");
            r = (await q.Query("control.billing_refund").Where("refund_id", refundId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
        }
        var invoiceId = Convert.ToInt64(r["invoice_id"]); var tenantId = Convert.ToInt64(r["tenant_id"]); var amount = Convert.ToInt64(r["amount_h"]);
        var paymentId = r["payment_id"] as string;
        async Task<(bool, string)> Done(string status, string message, bool ok)
        {
            await using var c = await control.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var q = control.Query(c);
            var row = new Dictionary<string, object?> { ["status"] = status, ["message"] = message[..Math.Min(500, message.Length)] };
            if (ok)
            {
                row["refund_no"] = (await q.Query("control.billing_refund").AsMax("refund_no").FirstOrDefaultAsync<long?>(tx, cancellationToken: ct) ?? 900000) + 1;
                row["done_at_utc"] = DateTime.UtcNow;
                await q.Query("control.billing_invoice").Where("invoice_id", invoiceId).IncrementAsync("refunded_h", (int)amount, tx, cancellationToken: ct);
            }
            await q.Query("control.billing_refund").Where("refund_id", refundId).UpdateAsync(row, tx, cancellationToken: ct);
            await tx.CommitAsync(ct);
            return (ok, message);
        }
        if (paymentId is null) return await Done("manual", "No Moyasar payment on this invoice: pay it back by bank transfer and mark it done.", false);
        var secret = await Billing.SecretKeyAsync(control, config, ct);
        if (secret is null) return await Done("failed", "Moyasar keys are not set (Ayn → Moyasar keys & rules).", false);
        var call = await Moyasar.CallAsync(control, hf.CreateClient("moyasar"), HttpMethod.Post, "/v1/payments/" + Uri.EscapeDataString(paymentId) + "/refund", secret,
            new JsonObject { ["amount"] = amount }, invoiceId, tenantId, by, ct);
        if (!call.Ok)
        {
            var why = call.Body?["message"]?.GetValue<string>() ?? call.Error ?? $"Moyasar answered {call.Http}.";
            await Log.AddAsync(control, new BillingStep(invoiceId, tenantId, "moyasar", "refund.failed", false, call.Http, PaymentId: paymentId, AmountH: amount, Message: why, Actor: by), ct);
            return await Done("failed", why, false);
        }
        var status = call.Body?["status"]?.GetValue<string>();
        await Log.AddAsync(control, new BillingStep(invoiceId, tenantId, "moyasar", "refunded", true, call.Http, PaymentId: paymentId, PaymentStatus: status, AmountH: amount,
            Message: $"Refund of {amount / 100m:0.00} SAR sent back to the original payment.", Actor: by), ct);
        var to = (r["method"] as string) switch { "creditcard" => "the card", "applepay" => "Apple Pay", "stcpay" => "STC Pay", _ => "the original payment" };
        return await Done("refunded", $"Sent back to {to} {r["masked"]}".Trim() + ".", true);
    }

    static async Task<List<object>> RefundsOfAsync(ControlStore control, long cancelId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        return (await control.Query(c).Query("control.billing_refund").Where("cancel_id", cancelId).OrderBy("refund_id").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Select(RefundView).ToList();
    }

    public static object RefundView(IDictionary<string, object?> r) => new
    {
        refundId = Convert.ToInt64(r["refund_id"]), refundNo = r["refund_no"] is null ? null : Convert.ToInt64(r["refund_no"]).ToString(CultureInfo.InvariantCulture),
        cancelId = r["cancel_id"], tenantId = r["tenant_id"], invoiceId = Convert.ToInt64(r["invoice_id"]).ToString(CultureInfo.InvariantCulture), paymentId = r["payment_id"],
        method = r["method"], masked = r["masked"], amountH = r["amount_h"], status = r["status"], message = r["message"], decidedBy = r["decided_by"],
        createdAtUtc = Log.Utc(r["created_at_utc"]), doneAtUtc = Log.Utc(r["done_at_utc"]),
    };

    /* ───────────────────────── the policy as text ───────────────────────── */

    /// <summary>The cancellation policy in plain Arabic and English, written from the settings (shown with the terms).</summary>
    public static object PolicyDocument(CancellationPolicy p)
    {
        static string Sar(long h) => (h / 100m).ToString("0.##", CultureInfo.InvariantCulture);
        string Rule(string rule, bool ar) => rule switch
        {
            "prorata" => ar ? "نعيد قيمة الأيام غير المستخدمة من الفترة الحالية." : "the unused days of the current period come back.",
            "used_months" => ar ? $"تُحتسب الأشهر المستخدمة بسعر الاشتراك الشهري، ويُحتسب الشهر الذي بدأ كاملًا بعد {p.CountMonthAfterDays} يومًا من استخدامه (وقبل ذلك بالأيام)، ونعيد الباقي."
                                : $"the months used are charged at the monthly price (a started month counts in full after {p.CountMonthAfterDays} days, before that by the day) and the rest comes back.",
            _ => ar ? "لا يوجد استرداد للفترة الحالية، وتبقى خطتك تعمل حتى نهاية المدة المدفوعة." : "there is no refund for the current period; your plan keeps working until the end of what you paid for.",
        };
        var fee = p.FeePct > 0 || p.FeeFixedH > 0;
        var feeEn = fee ? $"A cancellation fee of {p.FeePct.ToString("0.##", CultureInfo.InvariantCulture)}%{(p.FeeFixedH > 0 ? $" plus {Sar(p.FeeFixedH)} SAR" : "")} is taken from the refund." : "There is no cancellation fee.";
        var feeAr = fee ? $"تُخصم رسوم إلغاء بنسبة {p.FeePct.ToString("0.##", CultureInfo.InvariantCulture)}٪{(p.FeeFixedH > 0 ? $" إضافة إلى {Sar(p.FeeFixedH)} ريال" : "")} من مبلغ الاسترداد." : "لا توجد رسوم إلغاء.";
        var en = new List<string>
        {
            "## Cancellation and refund policy",
            "This policy is part of the Nazad Terms of Use (Articles 7 and 22). It is the Company's policy referred to in Article 7.3.",
            "1. You can cancel at any time from **Subscription → Cancel subscription**. Before you confirm, Nazad shows the exact amount that comes back, the fee and what you will lose.",
            p.MoneyBackDays > 0 ? $"2. **First {p.MoneyBackDays} days:** if you cancel within {p.MoneyBackDays} days of your first ever payment, you get it all back with no fee." : "2. There is no money-back period.",
            $"3. **Monthly plans:** {Rule(p.Monthly, false)}",
            $"4. **Yearly plans:** {Rule(p.Annual, false)}",
            "5. Periods you paid for in advance that have not started yet come back in full.",
            $"6. {feeEn} Refunds under {Sar(p.MinRefundH)} SAR are not sent.",
            "7. The refund goes back to the same card, Apple Pay or STC Pay you paid with. Banks usually show it within a few working days.",
            "8. You can also choose to keep your plan until its end date and not renew: there is no refund then, and you can change your mind before that date.",
            $"9. After cancelling, your account moves to the Free plan and your data stays. If you ask us to close the account, your data is kept for {p.DataDays} days so you can export it, and erased after that.",
        };
        var ar = new List<string>
        {
            "## سياسة الإلغاء والاسترداد",
            "هذه السياسة جزء من اتفاقية استخدام نزاد (المادتان السابعة والثانية والعشرون)، وهي سياسة الشركة المشار إليها في البند ٣ من المادة السابعة.",
            "1. يمكنك الإلغاء في أي وقت من **الاشتراك ← إلغاء الاشتراك**، وقبل التأكيد تعرض نزاد المبلغ المسترد بدقة والرسوم وما ستفقده.",
            p.MoneyBackDays > 0 ? $"2. **أول {p.MoneyBackDays} أيام:** إذا ألغيت خلال {p.MoneyBackDays} أيام من أول دفعة لك، نعيد المبلغ كاملًا دون رسوم." : "2. لا توجد فترة استرداد كامل.",
            $"3. **الخطط الشهرية:** {Rule(p.Monthly, true)}",
            $"4. **الخطط السنوية:** {Rule(p.Annual, true)}",
            "5. الفترات المدفوعة مقدمًا التي لم تبدأ بعد تُعاد كاملة.",
            $"6. {feeAr} لا تُرسل المبالغ الأقل من {Sar(p.MinRefundH)} ريال.",
            "7. يعود المبلغ إلى نفس البطاقة أو Apple Pay أو STC Pay التي دفعت بها، ويظهر عادة خلال أيام عمل قليلة حسب البنك.",
            "8. يمكنك أيضًا الإبقاء على خطتك حتى تاريخ انتهائها دون تجديد، ولا يوجد استرداد في هذه الحالة، ويمكنك التراجع قبل ذلك التاريخ.",
            $"9. بعد الإلغاء ينتقل حسابك إلى الخطة المجانية وتبقى بياناتك. وإذا طلبت إغلاق الحساب نحتفظ ببياناتك {p.DataDays} يومًا لتتمكن من تصديرها ثم تُحذف.",
        };
        if (!string.IsNullOrWhiteSpace(p.NoteEn)) en.Add("10. " + p.NoteEn.Trim());
        if (!string.IsNullOrWhiteSpace(p.NoteAr)) ar.Add("10. " + p.NoteAr.Trim());
        return new { kind = "cancellation", titleEn = "Cancellation and refund policy", titleAr = "سياسة الإلغاء والاسترداد", bodyEn = string.Join("\n\n", en) + "\n", bodyAr = string.Join("\n\n", ar) + "\n", policy = p };
    }

    /* ───────────────────────── endpoints ───────────────────────── */

    public static void MapCancellation(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/business/billing").WithTags("Billing").RequireAuthorization().RequireRateLimiting("standard");
        g.MapGet("/cancel", async (ControlStore control, IDb db, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            return t is null ? Results.Ok(new { quote = (object?)null }) : Results.Ok(await ScreenAsync(control, db, t.Id, ct));
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));
        g.MapPost("/cancel", CancelAsync).RequireAuthorization(PermissionPolicy.For("settings.edit"));
        g.MapPost("/cancel/undo", UndoAsync).RequireAuthorization(PermissionPolicy.For("settings.edit"));
        g.MapGet("/export.xlsx", async (ControlStore control, IDb db, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            var bytes = await ActivityReport.BuildAsync(control, db, t?.Id, ct);
            return Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"nazad-activity-{DateTime.UtcNow.AddHours(3):yyyy-MM-dd}.xlsx");
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));

        var a = app.MapGroup("/api/sa/billing").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        a.MapGet("/cancellation-policy", async (ControlStore control, CancellationToken ct) =>
        {
            var p = await PolicyAsync(control, ct);
            return Results.Ok(new { policy = p, document = PolicyDocument(p), examples = Examples(p) });
        });
        a.MapPut("/cancellation-policy", async (CancellationPolicy p, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            string[] rules = ["period_end", "prorata", "used_months"];
            if (!rules.Contains(p.Monthly) || p.Monthly == "used_months" || !rules.Contains(p.Annual)) return Fail("Choose a rule for monthly and for yearly plans.");
            if (p.MoneyBackDays is < 0 or > 60 || p.CountMonthAfterDays is < 1 or > 30 || p.FeePct is < 0 or > 50 || p.FeeFixedH is < 0 or > 100_000
                || p.MinRefundH is < 100 or > 100_000 || p.DataDays is < 0 or > 3650)
                return Fail("Money-back 0–60 days, month counts after 1–30 days, fee 0–50% and 0–1,000 SAR, smallest refund 1–1,000 SAR, data 0–3,650 days.");
            if ((p.NoteEn?.Length ?? 0) > 400 || (p.NoteAr?.Length ?? 0) > 400) return Fail("Keep each extra note under 400 characters.");
            await PlatformSettings.SetAsync(control, PolicyKey, JsonSerializer.Serialize(p with { NoteEn = p.NoteEn?.Trim(), NoteAr = p.NoteAr?.Trim() }, Json), u.Username, ct);
            return Results.Ok(new { policy = p, document = PolicyDocument(p), examples = Examples(p) });
        });
        a.MapGet("/cancellations", async (ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var rows = (await q.Query("control.billing_cancellation as x").LeftJoin("control.tenant as t", "t.tenant_id", "x.tenant_id")
                .Select("x.*", "t.name").OrderByDesc("x.cancel_id").Limit(500).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var refunds = (await q.Query("control.billing_refund").WhereIn("cancel_id", rows.Select(r => r["cancel_id"]).ToArray()).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().GroupBy(r => Convert.ToInt64(r["cancel_id"])).ToDictionary(g => g.Key, g => g.Select(RefundView).ToList());
            var waiting = await q.Query("control.billing_refund").WhereIn("status", new[] { "review", "failed", "manual" }).CountAsync<long>(cancellationToken: ct);
            return Results.Ok(new
            {
                waiting,
                items = rows.Select(r => new
                {
                    cancelId = Convert.ToInt64(r["cancel_id"]), tenantId = r["tenant_id"], client = r["name"], mode = r["mode"], status = r["status"], plan = r["plan_code"], cycle = r["cycle"],
                    reason = r["reason"], comment = r["comment"], refundH = r["refund_h"], feeH = r["fee_h"], requestedBy = r["requested_by"],
                    requestedAtUtc = Log.Utc(r["requested_at_utc"]), effectiveAtUtc = Log.Utc(r["effective_at_utc"]),
                    refunds = refunds.GetValueOrDefault(Convert.ToInt64(r["cancel_id"])) ?? [],
                }),
            });
        });
        a.MapPost("/refunds/{refundId:long}/send", async (long refundId, ControlStore control, IConfiguration config, IHttpClientFactory hf, ICurrentUser u, CancellationToken ct) =>
        {
            var (ok, message) = await SendRefundAsync(control, config, hf, refundId, u.Username, ct);
            return ok ? Results.Ok(new { ok, message }) : Fail(message);
        });
        a.MapPost("/refunds/{refundId:long}/reject", async (long refundId, RefundDecisionBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(b.Note)) return Fail("Write why the refund is refused (the client sees it).");
            await using var c = await control.OpenAsync(ct);
            var n = await control.Query(c).Query("control.billing_refund").Where("refund_id", refundId).WhereIn("status", new[] { "review", "failed", "manual" })
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "rejected", ["message"] = b.Note.Trim(), ["decided_by"] = u.Username, ["done_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            return n == 0 ? Fail("This refund is not waiting for a decision.") : Results.Ok(new { ok = true });
        });
        /* Paid back outside Moyasar (bank transfer): numbered like any other refund. */
        a.MapPost("/refunds/{refundId:long}/manual", async (long refundId, RefundDecisionBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var q = control.Query(c);
            var r = (await q.Query("control.billing_refund").Where("refund_id", refundId).WhereIn("status", new[] { "review", "failed", "manual" }).GetAsync(tx, cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (r is null) { await tx.RollbackAsync(ct); return Fail("This refund is not waiting for a decision."); }
            var no = (await q.Query("control.billing_refund").AsMax("refund_no").FirstOrDefaultAsync<long?>(tx, cancellationToken: ct) ?? 900000) + 1;
            await q.Query("control.billing_refund").Where("refund_id", refundId).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = "refunded", ["refund_no"] = no, ["decided_by"] = u.Username, ["done_at_utc"] = DateTime.UtcNow,
                ["message"] = "Paid back outside Moyasar" + (string.IsNullOrWhiteSpace(b.Note) ? "." : ": " + b.Note.Trim()),
            }, tx, cancellationToken: ct);
            await q.Query("control.billing_invoice").Where("invoice_id", r["invoice_id"]).IncrementAsync("refunded_h", Convert.ToInt32(r["amount_h"]), tx, cancellationToken: ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { ok = true, refundNo = no });
        });
        a.MapGet("/clients/{tenantId:long}/cancel-quote", async (long tenantId, ControlStore control, CancellationToken ct) =>
            Results.Ok(await QuoteAsync(control, tenantId, DateTime.UtcNow, ct)));
    }

    /// <summary>Worked examples for Ayn, so the effect of a setting is visible before saving.</summary>
    static object[] Examples(CancellationPolicy p)
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        object Ex(string label, string cycle, long paid, long monthly, int days, bool firstPayment)
        {
            var now = start.AddDays(days);
            var end = cycle == "annual" ? start.AddYears(1) : start.AddMonths(1);
            var moneyBack = firstPayment && p.MoneyBackDays > 0 && days < p.MoneyBackDays;
            var rule = moneyBack ? "money_back" : cycle == "annual" ? p.Annual : p.Monthly;
            var total = (int)(end - start).TotalDays;
            long used = rule switch
            {
                "money_back" => 0, "prorata" => (long)Math.Round(paid * (double)days / total),
                "used_months" => UsedMonths(start, now, paid, monthly, p.CountMonthAfterDays), _ => paid,
            };
            var refundable = Math.Max(0, paid - used);
            var fee = moneyBack || refundable == 0 ? 0 : Math.Min(refundable, (long)Math.Round(refundable * p.FeePct / 100m) + p.FeeFixedH);
            var refund = refundable - fee < p.MinRefundH ? 0 : refundable - fee;
            return new { label, cycle, paidH = paid, days, usedH = used, feeH = fee, refundH = refund, rule };
        }
        return
        [
            Ex("Monthly 59 SAR, cancelled on day 3 (first payment)", "monthly", 5900, 5900, 3, true),
            Ex("Monthly 59 SAR, cancelled on day 20", "monthly", 5900, 5900, 20, false),
            Ex("Yearly 590 SAR, cancelled on day 10", "annual", 59000, 5900, 10, false),
            Ex("Yearly 590 SAR, cancelled on day 40", "annual", 59000, 5900, 40, false),
            Ex("Yearly 590 SAR, cancelled on day 200", "annual", 59000, 5900, 200, false),
        ];
    }

    static IResult Fail(string en) => Results.Json(new { code = "validation_failed", message = en, messageEn = en }, statusCode: 422);
}
