using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PosApi.Data;
using PosApi.Features.Notifications;
using PosApi.Features.Reports.Engine;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Reports;

/// <summary>
/// Sends a report by email: always from Nazad's no-reply address (Reports:FromEmail, default no-reply@auth.nazadapp.com)
/// through the platform's default account, and at most Reports:DailyEmailLimit (default 10) report emails a day per
/// client (Riyadh day, every recipient counts as one email). Each recipient's result is kept on the run and audited.
/// </summary>
public static class ReportMailer
{
    public sealed record Result(string Status, int Sent, int Total, int LeftToday, string Detail);

    public static int DailyLimit(IConfiguration? cfg) => Math.Max(0, cfg?.GetValue<int?>("Reports:DailyEmailLimit") ?? 10);

    public static MailSender Sender(IConfiguration? cfg, string business) =>
        new(cfg?["Reports:FromEmail"] is { Length: > 3 } f ? f : "no-reply@auth.nazadapp.com", string.IsNullOrWhiteSpace(business) ? "Nazad" : $"{business} via Nazad");

    /// <summary>Report emails this client has sent today (Riyadh day).</summary>
    public static async Task<int> SentTodayAsync(IDb db, CancellationToken ct)
    {
        var zone = Tz.Find("Asia/Riyadh");
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date;
        var fromUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(today, DateTimeKind.Unspecified), zone);
        await using var c = await db.OpenAsync(ct);
        return await db.Query(c).Query("core.notification_log").Where("channel", "email").WhereStarts("event", "report.").Where("status", "sent")
            .Where("created_at_utc", ">=", fromUtc).CountAsync<int>(cancellationToken: ct);
    }

    public static async Task<Result> SendAsync(ReportOutput o, byte[] bytes, string file, string type, IEnumerable<string> recipients, string? scheduleName,
        long runId, string evt, ReportActor actor, ReportService svc, Notifier notifier, IDb db, CancellationToken ct, IConfiguration? cfg = null)
    {
        cfg ??= svc.Config;
        var to = recipients.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var limit = DailyLimit(cfg);
        var left = Math.Max(0, limit - await SentTodayAsync(db, ct));
        var files = new List<MailAttachment> { new(file, type, bytes) };
        var logo = o.Header.Logo is { Length: > 0 and < 2_000_000 };
        if (logo) files.Add(new("logo.png", "image/png", o.Header.Logo!, "logo"));
        var (subject, html) = ReportEmail.Build(o, file, logo, scheduleName);
        var sender = Sender(cfg, o.Header.Business);
        var results = new List<string>();
        int sent = 0, limited = 0;
        foreach (var r in to)
        {
            if (left <= 0) { limited++; results.Add($"{r}: not sent (daily limit of {limit} report emails reached)"); continue; }
            var res = await notifier.EmailAsync(evt, r, subject, html, $"report-run-{runId}", files, sender, ct);
            if (res.Ok) { sent++; left--; }
            results.Add(res.Ok ? $"{r}: sent" : $"{r}: failed ({res.Error})");
        }
        var status = sent == to.Count ? "sent" : limited == to.Count ? "limited" : sent == 0 && limited == 0 ? "failed" : "partial";
        var detail = string.Join("; ", results);
        await svc.SetEmailAsync(runId, status, detail, ct);
        svc.Audit(actor, sent > 0 ? "reports.email_sent" : limited > 0 ? "reports.email_limit" : "reports.email_failed", "report_run", runId.ToString(CultureInfo.InvariantCulture),
            $"{o.Header.Title} · {sent}/{to.Count} delivered" + (limited > 0 ? $" · {limited} over the daily limit of {limit}" : ""), sent == to.Count ? "success" : "failure");
        return new Result(status, sent, to.Count, left, detail);
    }
}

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
        var format = row["format"] as string is "xlsx" or "csv" ? (string)row["format"]! : "pdf";
        var p = new ReportParams(null, null, row["branch_id"] is null ? null : Convert.ToInt64(row["branch_id"], CultureInfo.InvariantCulture), row["period"] as string);
        actor ??= await OwnerAsync(db, row, ct);
        var system = new ReportActor(actor?.Username ?? (row["owner_user"] as string ?? "scheduler"), actor?.UserId, new HashSet<string>(), new HashSet<string>(), null, "scheduler");
        ResolvedReport? report = null;
        try
        {
            if (actor is null) throw new ReportProblem("owner_inactive", "The schedule's owner is no longer an active user.", "مالك الجدولة لم يعد مستخدماً نشطاً.");
            report = await svc.ResolveAsync((string)row["report_kind"]!, (string)row["report_key"]!, ct);
            if (!report.Enabled) throw new ReportProblem("disabled", "The report is disabled.", "التقرير معطل.");
            var o = await svc.RunAsync(report, report.Spec, p, actor, lang, row["last_run_utc"] as DateTime?, ct, (string)row["time_zone"]!, quick: pj);
            var runId = await svc.RecordRunAsync(report, o, trigger == "manual" ? "manual" : "scheduled", actor, id, "success", null, format, null, p, started, o.DurationMs, ct);
            o = o with { Header = o.Header with { RunId = runId } };
            var (bytes, file, type) = ReportService.File(o, format);
            await svc.AttachFileAsync(runId, format, bytes, file, ct);
            svc.Audit(actor, trigger == "manual" ? "reports.schedule_run_now" : "reports.scheduled_run", "report_schedule", id.ToString(CultureInfo.InvariantCulture),
                $"{name} · {o.PeriodLabel} · {o.Result.RowCount} rows · run {runId}", branchId: p.BranchId?.ToString(CultureInfo.InvariantCulture));

            var mail = await ReportMailer.SendAsync(o, bytes, file, type, ((string)row["recipients"]!).Split(',', StringSplitOptions.RemoveEmptyEntries), name,
                runId, "report.scheduled", actor, svc, notifier, db, ct);
            var emailStatus = mail.Status;
            await MarkAsync(db, id, emailStatus switch { "sent" => "success", "partial" => "email_partial", "limited" => "email_limit", _ => "email_failed" }, ct);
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
