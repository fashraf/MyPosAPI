using System.Globalization;
using System.Net;
using System.Text.Json;
using PosApi.Data;
using PosApi.Features.Notifications;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>
/// Every hour: tidies trials that ended (→ Free), then sends the reminders set in Ayn → Billing → Reminders.
/// Each rule goes out once per client and period (log + unique index), by email to the business, SMS (only if the
/// platform allows "Subscription reminders" in Client notifications), and/or an Ayn notification.
///
/// Which rule fires: for "before" kinds (trial ending, expiring) the closest one (e.g. 1 day beats 3 days); for
/// "after" kinds (expired, sales cap, no sign-in) the furthest reached. So a missed run never sends a pile.
/// </summary>
public sealed class ReminderWorker(IServiceProvider services, ILogger<ReminderWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var control = services.GetRequiredService<ControlStore>();
        if (!control.Options.IsMulti) return;
        await Task.Delay(TimeSpan.FromSeconds(45), stop);
        while (!stop.IsCancellationRequested)
        {
            try { await RunAsync(stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Subscription reminders: run failed."); }
            await Task.Delay(TimeSpan.FromHours(1), stop);
        }
    }

    private sealed record Rule(long Id, string Kind, int Offset, string[] Channels, string TitleEn, string TitleAr, string BodyEn, string BodyAr);

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var control = services.GetRequiredService<ControlStore>();
        var metrics = services.GetRequiredService<ClientMetrics>();
        var cfg = await Plans.ConfigAsync(control, ct);
        List<Rule> rules;
        List<IDictionary<string, object?>> tenants;
        await using (var c = await control.OpenAsync(ct))
        {
            rules = (await control.Query(c).Query("control.reminder_rule").Where("enabled", true).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .Select(r => new Rule(Convert.ToInt64(r["rule_id"]), (string)r["kind"]!, Convert.ToInt32(r["offset_value"]),
                    JsonSerializer.Deserialize<string[]>((string)r["channels"]!) ?? [], (string)r["title_en"]!, (string)r["title_ar"]!, (string)r["body_en"]!, (string)r["body_ar"]!)).ToList();
            tenants = (await control.Query(c).Query("control.tenant").WhereNotIn("status", new[] { "deleted", "provisioning", "pending" }).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().ToList();
        }
        /* Cancellations set for the end of the paid period whose end has come: those clients move to Free. */
        try { await Cancellation.FinishDueAsync(control, ct); } catch (Exception) { /* next run */ }
        var infos = (await control.AllAsync(ct)).ToDictionary(t => t.Id);
        var sent = 0;
        var now = DateTime.UtcNow;
        foreach (var t in tenants)
        {
            var id = Convert.ToInt64(t["tenant_id"]);
            try
            {
                var s = await Subscriptions.FromRowAsync(control, t, ct);
                /* A trial that ended becomes Free in the row too, so every page agrees. */
                if (t["is_trial"] is true && s.Status == "free")
                {
                    await using (var c = await control.OpenAsync(ct))
                        await control.Query(c).Query("control.tenant").Where("tenant_id", id).UpdateAsync(new Dictionary<string, object?>
                        { ["plan_code"] = cfg.FreePlan, ["is_trial"] = false, ["billing_cycle"] = null, ["mrr_h"] = 0, ["updated_at_utc"] = now }, cancellationToken: ct);
                    await BillingEndpoints.Audit(control, id, "subscription.trial_ended", $"Trial ended; now on {cfg.FreePlan}", "system", ct);
                    Subscriptions.Forget(id); control.Forget();
                }
                /* A client who cancelled (plan ends on its date) gets no renewal reminders. */
                if (s.Suspended || rules.Count == 0 || t.TryGetValue("cancel_at_period_end", out var cancelFlag) && cancelFlag is true) continue;
                var vars = new Dictionary<string, string>
                {
                    ["business"] = (t["name"] as string) ?? "", ["plan"] = s.PlanNameEn, ["plan_ar"] = s.PlanNameAr,
                    ["date"] = s.EndsUtc?.AddHours(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", ["days"] = Math.Abs(s.DaysLeft ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["link"] = (cfg.ReturnBaseUrl ?? "").TrimEnd('/') + "/subscription",
                };
                Rule? pick = null; string? key = null;
                Rule? Closest(string kind, int value) => rules.Where(r => r.Kind == kind && value <= r.Offset).OrderBy(r => r.Offset).FirstOrDefault();
                Rule? Furthest(string kind, double value) => rules.Where(r => r.Kind == kind && value >= r.Offset).OrderByDescending(r => r.Offset).FirstOrDefault();
                var endKey = s.EndsUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                if (s.Status == "trial" && s.DaysLeft is { } tl && tl >= 0) { pick = Closest("trial_ending", tl); key = "trial:" + endKey; }
                else if (s.Status == "active" && s.DaysLeft is { } al && al >= 0) { pick = Closest("expiring", al); key = "end:" + endKey; }
                else if (s.Status == "expired" && s.EndsUtc is { } ended)
                {
                    var since = (now - ended).TotalDays;
                    pick = Furthest("expired", since); key = "expired:" + endKey; vars["days"] = ((int)since).ToString(CultureInfo.InvariantCulture);
                }
                if (pick is not null && await SendAsync(control, pick, id, key!, t, vars, ct)) sent++;

                /* Free plan close to its yearly cap. */
                if (s.Status == "free" && s.Limits.SalesPerYear is { } cap && cap > 0 && rules.Any(r => r.Kind == "sales_cap") && infos.TryGetValue(id, out var ti))
                {
                    int used;
                    TenantContext.Current = ti;
                    try { using var scope = services.CreateScope(); used = await Subscriptions.SalesThisYearAsync(scope.ServiceProvider.GetRequiredService<IDb>(), ct); }
                    finally { TenantContext.Current = null; }
                    var pct = used * 100.0 / cap;
                    var r = Furthest("sales_cap", pct);
                    vars["used"] = used.ToString("N0", CultureInfo.InvariantCulture); vars["cap"] = cap.ToString("N0", CultureInfo.InvariantCulture);
                    if (r is not null && await SendAsync(control, r, id, "cap:" + Subscriptions.YearStartUtc(now).AddHours(3).Year, t, vars, ct)) sent++;
                }

                /* Nobody from the business has signed in for a while. */
                if (rules.Any(r => r.Kind == "no_login") && infos.TryGetValue(id, out var info))
                {
                    var last = (await metrics.ForAsync(info, false, ct)).LastLoginAt ?? (t["created_at_utc"] as DateTime?);
                    if (last is { } l)
                    {
                        var idle = (now - l).TotalDays;
                        var r = Furthest("no_login", idle);
                        vars["days"] = ((int)idle).ToString(CultureInfo.InvariantCulture);
                        if (r is not null && await SendAsync(control, r, id, "login:" + l.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), t, vars, ct)) sent++;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogDebug(ex, "Subscription reminders skipped client {Id}.", id); }
        }
        if (sent > 0) log.LogInformation("Subscription reminders: {Count} sent.", sent);
        return sent;
    }

    private static string Fill(string text, Dictionary<string, string> vars) =>
        vars.Aggregate(text, (acc, kv) => acc.Replace("{" + kv.Key + "}", kv.Value, StringComparison.Ordinal));

    /// <summary>Claims the (rule, client, period) slot first; if another run already has it, nothing is sent.</summary>
    private async Task<bool> SendAsync(ControlStore control, Rule rule, long tenantId, string key, IDictionary<string, object?> t, Dictionary<string, string> vars, CancellationToken ct)
    {
        long logId;
        await using (var c = await control.OpenAsync(ct))
        {
            if (await control.Query(c).Query("control.reminder_log").Where("rule_id", rule.Id).Where("tenant_id", tenantId).Where("period_key", key).ExistsAsync(cancellationToken: ct)) return false;
            try
            {
                logId = await control.Query(c).Query("control.reminder_log").InsertGetIdAsync<long>(new Dictionary<string, object?>
                { ["rule_id"] = rule.Id, ["tenant_id"] = tenantId, ["period_key"] = key, ["at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            }
            catch (Exception) { return false; }   // another server claimed it a moment ago (unique index)
        }
        var titleEn = Fill(rule.TitleEn, vars); var titleAr = Fill(rule.TitleAr, vars.ToDictionary(kv => kv.Key, kv => kv.Key == "plan" ? vars["plan_ar"] : kv.Value));
        var bodyEn = Fill(rule.BodyEn, vars); var bodyAr = Fill(rule.BodyAr, vars.ToDictionary(kv => kv.Key, kv => kv.Key == "plan" ? vars["plan_ar"] : kv.Value));
        var results = new List<string>();
        using var scope = services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        if (rule.Channels.Contains("email") && t["contact_email"] is string email && email.Contains('@'))
        {
            var html = "<div style=\"font-family:Arial,sans-serif\"><h2>" + WebUtility.HtmlEncode(titleEn) + "</h2><p>" + WebUtility.HtmlEncode(bodyEn) + "</p>" +
                       (vars["link"].Length > "/subscription".Length ? "<p><a href=\"" + WebUtility.HtmlEncode(vars["link"]) + "\">" + "Open your subscription" + "</a></p>" : "") +
                       "<hr><div dir=\"rtl\"><h2>" + WebUtility.HtmlEncode(titleAr) + "</h2><p>" + WebUtility.HtmlEncode(bodyAr) + "</p></div></div>";
            var r = await notifier.EmailAsync("subscription_reminder", email, titleEn + " / " + titleAr, html, "reminder:" + rule.Kind, ct);
            results.Add("email:" + (r.Ok ? "sent" : r.Status));
        }
        if (rule.Channels.Contains("sms") && t["contact_phone"] is string phone && phone.Length >= 9)
        {
            var r = await notifier.SmsAsync("subscription_reminder", phone, bodyEn + " / " + bodyAr, "reminder:" + rule.Kind, ct);
            results.Add("sms:" + (r.Ok ? "sent" : r.Status));
        }
        if (rule.Channels.Contains("ayn"))
        {
            await using var c = await control.OpenAsync(ct);
            await control.Query(c).Query("control.notification").InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["kind"] = "subscription_reminder", ["severity"] = rule.Kind is "expired" or "sales_cap" ? "warning" : "info",
                ["title"] = $"{vars["business"]}: {titleEn}", ["body"] = bodyEn, ["is_read"] = false, ["at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            results.Add("ayn:sent");
        }
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.reminder_log").Where("log_id", logId).UpdateAsync(new Dictionary<string, object?> { ["channels"] = string.Join(", ", results) }, cancellationToken: ct);
        return true;
    }
}
