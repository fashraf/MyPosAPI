using System.Collections.Concurrent;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// Where one business stands, worked out on the server from its row in the platform database. Every check
/// (selling, opening a shift, plan features, limits) and every screen (POSMAIN banner, Ayn client page) reads this.
///
/// Rules:
/// - trial: all features of the trial plan until the trial ends; then Free automatically (data stays).
/// - free: the Free plan's features and its yearly sales cap (calendar year, Riyadh time).
/// - active: the paid plan's features until the period ends.
/// - expired (paid plan past its end): no new shifts; the shift that was open at the end may keep selling for
///   GraceHours; past records can always be viewed, printed and exported. Paying again, or choosing Free, ends it.
/// - suspended: the existing account suspension (Ayn) stops everything, as before.
/// </summary>
public sealed record SubscriptionState(
    string Status, string PlanCode, string PlanNameEn, string PlanNameAr, string? Cycle, DateTime? StartsUtc, DateTime? EndsUtc,
    int? DaysLeft, HashSet<string> Features, PlanLimits Limits, bool CanOpenShift, DateTime? GraceUntilUtc,
    long? LockedPriceH, string? LockedCycle, decimal? DiscountPct, long? DiscountPriceH, DateTime? DiscountEndsUtc, bool Suspended)
{
    public bool Has(string feature) => Features.Contains(feature);
    public string Warning => Status switch
    {
        "suspended" => "suspended",
        "expired" => "expired",
        "trial" when DaysLeft <= 3 => "trial_ending",
        "active" when DaysLeft <= 7 => "expiring",
        _ => "none",
    };
}

public static class Subscriptions
{
    private static readonly ConcurrentDictionary<long, (DateTime At, SubscriptionState State)> Cache = new();
    public static void Forget(long tenantId) => Cache.TryRemove(tenantId, out _);

    public static async Task<SubscriptionState> ForAsync(ControlStore control, long tenantId, CancellationToken ct, bool fresh = false)
    {
        if (!fresh && Cache.TryGetValue(tenantId, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(30)) return hit.State;
        await using var c = await control.OpenAsync(ct);
        var r = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenantId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault()
            ?? throw new InvalidOperationException("client not found");
        var state = await FromRowAsync(control, r, ct);
        Cache[tenantId] = (DateTime.UtcNow, state);
        return state;
    }

    public static async Task<SubscriptionState> FromRowAsync(ControlStore control, IDictionary<string, object?> r, CancellationToken ct)
    {
        var cfg = await Plans.ConfigAsync(control, ct);
        var plans = await Plans.AllAsync(control, ct);
        var now = DateTime.UtcNow;
        DateTime? D(string k) => r.TryGetValue(k, out var v) && v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
        long? L(string k) => r.TryGetValue(k, out var v) && v is not null ? Convert.ToInt64(v) : null;
        var ends = D("subscription_ends");
        var isTrial = r["is_trial"] is true;
        var code = (r["plan_code"] as string) ?? cfg.FreePlan;
        var plan = plans.FirstOrDefault(p => p.Code == code) ?? plans.FirstOrDefault(p => p.Code == cfg.FreePlan);
        var free = plans.FirstOrDefault(p => p.Code == cfg.FreePlan);
        string status;
        if ((r["status"] as string) == "suspended") status = "suspended";
        else if (isTrial) status = ends is null || ends > now ? "trial" : "free";
        else if (plan is null || plan.IsFree) status = "free";
        else status = ends is null || ends > now ? "active" : "expired";
        /* A trial that has run out is Free, whatever the row still says (the reminder job tidies the row). */
        if (status == "free" && (plan is null || !plan.IsFree)) plan = free ?? plan;
        var shown = status == "trial" ? plans.FirstOrDefault(p => p.Code == code) ?? plans.FirstOrDefault(p => p.Code == cfg.TrialPlan) : plan;
        var features = shown?.Features ?? [.. Plans.Base];
        var daysLeft = ends is null || status is "free" ? (int?)null : (int)Math.Ceiling((ends.Value - now).TotalDays);
        return new SubscriptionState(status, shown?.Code ?? code, shown?.NameEn ?? code, shown?.NameAr ?? code, status is "free" or "trial" ? null : r["billing_cycle"] as string,
            D("subscription_starts"), status == "free" ? null : ends, daysLeft, features, shown?.Limits ?? new PlanLimits(1, 1, null),
            status is "trial" or "active" or "free", status == "expired" && ends is not null ? ends.Value.AddHours(cfg.GraceHours) : null,
            L("locked_price_h"), r["locked_cycle"] as string, r["discount_pct"] is null ? null : Convert.ToDecimal(r["discount_pct"]), L("discount_price_h"), D("discount_ends_utc"),
            status == "suspended");
    }

    /// <summary>Riyadh calendar year, as UTC bounds.</summary>
    public static DateTime YearStartUtc(DateTime nowUtc)
    {
        var riyadh = nowUtc.AddHours(3);
        return new DateTime(riyadh.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(-3);
    }

    /// <summary>Sales this calendar year (completed or voided: every invoice number counts).</summary>
    public static async Task<int> SalesThisYearAsync(IDb db, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await db.Query(c).Query("sales.sale").Where("sold_at_utc", ">=", YearStartUtc(DateTime.UtcNow)).CountAsync<int>(cancellationToken: ct);
    }

    /// <summary>The paid period ended: may this branch's shift, opened before the end, still sell?</summary>
    public static async Task<bool> InGraceShiftAsync(IDb db, SubscriptionState s, CancellationToken ct)
    {
        if (s.Status != "expired" || s.EndsUtc is null || s.GraceUntilUtc is null || DateTime.UtcNow > s.GraceUntilUtc) return false;
        await using var c = await db.OpenAsync(ct);
        return await db.Query(c).Query("sales.restaurant_session").Where("status", "open").Where("opened_at_utc", "<", s.EndsUtc.Value).ExistsAsync(cancellationToken: ct);
    }
}
