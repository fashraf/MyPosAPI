using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PosApi.Data;
using PosApi.Features.Notifications;
using PosApi.Features.Reports.Engine;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Reports;

/// <summary>One run of a client's schedule: run the report as its owner, keep the file, email it, record how it went.</summary>
public static class ScheduledDelivery
{
    public sealed record Outcome(long RunId, string Status, int Rows, string? EmailStatus, string? Error);

    /// <summary>
    /// The owner's rights today, never more than when they made the schedule: what they could see then, and still can.
    /// A removed or deactivated owner stops the schedule's output.
    /// </summary>
    public static async Task<ReportActor?> OwnerAsync(IDb db, IDictionary<string, object?> row, CancellationToken ct)
    {
        var owner = row["owner_user"] as string;
        if (string.IsNullOrWhiteSpace(owner)) return null;
        await using var c = await db.OpenAsync(ct);
        var user = (await db.Query(c).Query("core.app_user").WhereRaw("lower(username) = ?", owner.ToLowerInvariant()).Select("user_id", "role_id", "status")
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (user is null || user["status"] as string != "active") return null;
        var now = (await db.Query(c).Query("core.role_permission").Where("role_id", user["role_id"]).Select("permission_key").GetAsync<string>(cancellationToken: ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var then = ((row["owner_permissions"] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var perms = now.Where(then.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var branches = (await db.Query(c).Query("core.user_branch").Where("user_id", user["user_id"]).Select("branch_id").GetAsync<long>(cancellationToken: ct))
            .Select(b => b.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        return new ReportActor(owner, Convert.ToString(user["user_id"], CultureInfo.InvariantCulture), perms, branches, null, "scheduler");
    }

    public static async Task<Outcome> RunAsync(IDictionary<string, object?> row, ReportActor? actor, ReportService svc, Notifier notifier, IDb db, string trigger, CancellationToken ct)
    {
        var id = Convert.ToInt64(row["schedule_id"], CultureInfo.InvariantCulture);
        var name = (string)row["name"]!;
        var started = DateTime.UtcNow;
        var pj = row["params_json"] is string s ? JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? [] : [];
        var lang = pj.Remove("lang", out var l) && l == "ar" ? "ar" : "en";
        var format = row["format"] as string == "xlsx" ? "xlsx" : "pdf";
        var p = new ReportParams(null, null, row["branch_id"] is null ? null : Convert.ToInt64(row["branch_id"], CultureInfo.InvariantCulture), row["period"] as string);
        actor ??= await OwnerAsync(db, row, ct);
        var system = new ReportActor(actor?.Username ?? (row["owner_user"] as string ?? "scheduler"), actor?.UserId, new HashSet<string>(), new HashSet<string>(), null, "scheduler");
        ResolvedReport? report = null;
        try
        {
            if (actor is null) throw new ReportProblem("owner_inactive", "The schedule's owner is no longer an active user.", "مالك الجدولة لم يعد مستخدماً نشطاً.");
            report = await svc.ResolveAsync((string)row["report_kind"]!, (string)row["report_key"]!, ct);
            if (!report.Enabled) throw new ReportProblem("disabled", "The report is disabled.", "التقرير معطل.");
            var spec = ReportService.WithQuick(report.Spec, pj);
            var o = await svc.RunAsync(report, spec, p, actor, lang, row["last_run_utc"] as DateTime?, ct, (string)row["time_zone"]!);
            var (bytes, file, type) = ReportService.File(o, format);
            var runId = await svc.RecordRunAsync(report, o, trigger == "manual" ? "manual" : "scheduled", actor, id, "success", null, format, (bytes, file), p, started, o.DurationMs, ct);
            svc.Audit(actor, trigger == "manual" ? "reports.schedule_run_now" : "reports.scheduled_run", "report_schedule", id.ToString(CultureInfo.InvariantCulture),
                $"{name} · {o.PeriodLabel} · {o.Result.RowCount} rows · run {runId}", branchId: p.BranchId?.ToString(CultureInfo.InvariantCulture));

            /* Email: the file attached, the logo inline; each recipient tracked. */
            var files = new List<MailAttachment> { new(file, type, bytes) };
            var logo = o.Header.Logo is { Length: > 0 and < 2_000_000 };
            if (logo) files.Add(new("logo.png", "image/png", o.Header.Logo!, "logo"));
            var (subject, html) = ReportEmail.Build(o, file, logo, name);
            var results = new List<string>();
            var sent = 0;
            foreach (var to in ((string)row["recipients"]!).Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var r = await notifier.EmailAsync("report.scheduled", to, subject, html, $"report-run-{runId}", files, ct);
                if (r.Ok) sent++;
                results.Add(r.Ok ? $"{to}: sent" : $"{to}: failed ({r.Error})");
            }
            var total = results.Count;
            var emailStatus = sent == total ? "sent" : sent == 0 ? "failed" : "partial";
            await svc.SetEmailAsync(runId, emailStatus, string.Join("; ", results), ct);
            svc.Audit(actor, sent > 0 ? "reports.email_sent" : "reports.email_failed", "report_run", runId.ToString(CultureInfo.InvariantCulture),
                $"{name} · {sent}/{total} delivered", sent == total ? "success" : "failure");
            await MarkAsync(db, id, emailStatus == "sent" ? "success" : emailStatus == "partial" ? "email_partial" : "email_failed", ct);
            return new Outcome(runId, "success", o.Result.RowCount, emailStatus, null);
        }
        catch (Exception e) when (e is ReportProblem or ReportDenied or System.Data.Common.DbException or InvalidOperationException or IOException)
        {
            var reason = e.Message;
            var fallback = report ?? new ResolvedReport((string)row["report_kind"]!, (string)row["report_key"]!, name, new ReportSpec("sales", []), DataSources.Sales, null, false);
            var runId = await svc.RecordRunAsync(fallback, null, trigger == "manual" ? "manual" : "scheduled", system, id, "failed", reason, format, null, p, started,
                (int)(DateTime.UtcNow - started).TotalMilliseconds, ct);
            svc.Audit(system, e is ReportDenied ? "reports.denied" : "reports.scheduled_run", "report_schedule", id.ToString(CultureInfo.InvariantCulture),
                $"{name} · failed: {reason} · run {runId}", e is ReportDenied ? "denied" : "failure");
            await MarkAsync(db, id, "failed", ct);
            return new Outcome(runId, "failed", 0, null, reason);
        }
    }

    private static async Task MarkAsync(IDb db, long id, string status, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id)
            .UpdateAsync(new Dictionary<string, object?> { ["last_status"] = status }, cancellationToken: ct);
    }
}

/// <summary>
/// Runs every client's due report schedules, whether or not anyone has POSMAIN open. Each due schedule is claimed
/// first (its next run moved forward in one update), so two API instances never send the same report twice.
/// </summary>
public sealed class ClientReportScheduler(IServiceProvider services, IOptions<TenancyOptions> options, ILogger<ClientReportScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(40), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RoundAsync(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Report schedule round failed"); }
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
        }
    }

    private async Task RoundAsync(CancellationToken ct)
    {
        if (!options.Value.IsMulti) { await OneAsync(null, ct); return; }
        var control = services.GetRequiredService<ControlStore>();
        foreach (var tenant in (await control.AllAsync(ct)).Where(t => t.Status is not ("deleted" or "provisioning" or "suspended")))
        {
            if (ct.IsCancellationRequested) break;
            TenantContext.Current = tenant;
            try { await OneAsync(tenant.Slug, ct); }
            finally { TenantContext.Current = null; }
        }
    }

    private async Task OneAsync(string? slug, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDb>();
            var now = DateTime.UtcNow;
            List<IDictionary<string, object?>> due;
            await using (var c = await db.OpenAsync(ct))
                due = (await db.Query(c).Query("reports.report_schedule").Where("status", "active").Where("next_run_utc", "<=", now)
                    .OrderBy("next_run_utc").Limit(20).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            if (due.Count == 0) return;
            var svc = scope.ServiceProvider.GetRequiredService<ReportService>();
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            foreach (var row in due)
            {
                var id = Convert.ToInt64(row["schedule_id"], CultureInfo.InvariantCulture);
                var was = (DateTime)row["next_run_utc"]!;
                var next = ScheduleClock.Next((string)row["frequency"]!, row["every_hours"] as int?, row["run_time"] as string, row["days_of_week"] as string,
                    row["day_of_month"] as int?, (string)row["time_zone"]!, ClientReportEndpoints.D(row["starts_on"]), ClientReportEndpoints.D(row["ends_on"]), now);
                int claimed;
                await using (var c = await db.OpenAsync(ct))
                    claimed = await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id).Where("status", "active").Where("next_run_utc", was)
                        .UpdateAsync(new Dictionary<string, object?>
                        {
                            ["next_run_utc"] = next, ["last_run_utc"] = now,
                            /* Past its end date: finished, kept for history. */
                            ["status"] = next is null ? "disabled" : "active",
                        }, cancellationToken: ct);
                if (claimed == 0) continue;
                /* "Since last run" covers from the previous run. */
                row["last_run_utc"] = row["last_run_utc"] ?? now.AddHours(-(row["every_hours"] as int? ?? 24));
                var o = await ScheduledDelivery.RunAsync(row, null, svc, notifier, db, "scheduled", ct);
                logger.LogInformation("Report schedule {Id} for {Client}: {Status}, {Rows} rows, email {Email}", id, slug ?? "this business", o.Status, o.Rows, o.EmailStatus ?? "-");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            /* A client whose database is not reachable or not migrated yet must not stop the others. */
            logger.LogDebug(ex, "Report schedules skipped for {Client}", slug ?? "this business");
        }
    }
}
