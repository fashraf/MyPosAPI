using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using PosApi.Auth;
using PosApi.Features.Notifications;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Reports;

public sealed record ReportScheduleBody(string? Name, string[]? Recipients, DateTime? FirstRunAtUtc, int? RepeatHours, bool? Enabled, string[]? Sections = null);

/// <summary>Ayn → Administrator → Email reports: who gets the platform report, from when, and how often.</summary>
public static class ReportEndpoints
{
    public static readonly int[] Repeats = [1, 3, 6, 12, 24, 168, 720];
    private static readonly Regex Mail = new(@"^[^@\s,;]+@[^@\s,;]+\.[^@\s,;]+$", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa/reports").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        g.MapGet("", ListAsync);
        g.MapGet("/sections", () => Results.Ok(ReportSections.All.Select(x => new { id = x.Id, label = x.Label })));
        g.MapPost("", (ReportScheduleBody b, ControlStore c, ICurrentUser u, CancellationToken ct) => SaveAsync(null, b, c, u, ct));
        g.MapPut("/{id:int}", (int id, ReportScheduleBody b, ControlStore c, ICurrentUser u, CancellationToken ct) => SaveAsync(id, b, c, u, ct));
        g.MapDelete("/{id:int}", async (int id, ControlStore c, CancellationToken ct) =>
        {
            await using var conn = await c.OpenAsync(ct);
            var n = await c.Query(conn).Query("control.report_schedule").Where("schedule_id", id).DeleteAsync(cancellationToken: ct);
            return n == 0 ? Results.NotFound() : Results.NoContent();
        });
        g.MapPost("/{id:int}/send", async (int id, ReportRunner runner, CancellationToken ct) =>
        {
            var r = await runner.RunAsync(id, manual: true, ct);
            return r is null ? Results.NotFound() : Results.Ok(r);
        });
        /* What the email will look like, for the last N hours, without sending it. */
        g.MapGet("/preview", async (int? hours, string? sections, PlatformReport report, CancellationToken ct) =>
        {
            var to = DateTime.UtcNow;
            var data = await report.BuildAsync(to.AddHours(-Math.Clamp(hours ?? 24, 1, 24 * 31)), to, ct);
            var (subject, html) = PlatformReport.Email("Preview", data, ReportSections.Parse(sections));
            return Results.Ok(new { subject, html, data });
        });
    }

    private static async Task<IResult> ListAsync(ControlStore c, CancellationToken ct)
    {
        await using var conn = await c.OpenAsync(ct);
        var rows = (await c.Query(conn).Query("control.report_schedule").OrderBy("schedule_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return Results.Ok(rows.Select(Shape));
    }

    internal static object Shape(IDictionary<string, object?> r)
    {
        DateTime? U(string k) => r[k] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
        return new
        {
            id = Convert.ToInt32(r["schedule_id"], CultureInfo.InvariantCulture), name = r["name"] as string,
            recipients = ((string)r["recipients"]!).Split(',', StringSplitOptions.RemoveEmptyEntries),
            firstRunAtUtc = U("first_run_at_utc"), repeatHours = Convert.ToInt32(r["repeat_hours"], CultureInfo.InvariantCulture),
            enabled = (bool)r["enabled"]!, nextRunAtUtc = U("next_run_at_utc"), lastRunAtUtc = U("last_run_at_utc"),
            sections = ReportSections.Parse(r.TryGetValue("sections", out var sec) ? sec as string : null).OrderBy(x => Array.IndexOf(ReportSections.Ids, x)).ToArray(),
            lastStatus = r["last_status"] as string, lastError = r["last_error"] as string, updatedAtUtc = U("updated_at_utc"), updatedBy = r["updated_by"] as string,
        };
    }

    private static async Task<IResult> SaveAsync(int? id, ReportScheduleBody b, ControlStore c, ICurrentUser u, CancellationToken ct)
    {
        IResult Bad(string field, string en) => Results.Json(new { code = "validation_failed", message = en, messageEn = en, field }, statusCode: 422);
        var name = (b.Name ?? "").Trim();
        if (name.Length is 0 or > 120) return Bad("name", "Give the report a name (up to 120 characters).");
        var to = (b.Recipients ?? []).SelectMany(x => x.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)).Select(x => x.Trim().ToLowerInvariant()).Distinct().ToList();
        if (to.Count == 0) return Bad("recipients", "Add at least one email address.");
        if (to.FirstOrDefault(x => !Mail.IsMatch(x)) is { } wrong) return Bad("recipients", $"\"{wrong}\" is not an email address.");
        if (to.Count > 20) return Bad("recipients", "Up to 20 email addresses.");
        if (b.RepeatHours is not { } repeat || !Repeats.Contains(repeat)) return Bad("repeatHours", "Choose how often it repeats.");
        if (b.FirstRunAtUtc is not { } first) return Bad("firstRunAtUtc", "Choose when the first report is sent.");
        var sections = (b.Sections ?? ReportSections.Ids).Where(ReportSections.Ids.Contains).Distinct().ToArray();
        if (sections.Length == 0) return Bad("sections", "Tick at least one thing for the report to show.");
        first = DateTime.SpecifyKind(first.ToUniversalTime(), DateTimeKind.Utc);
        var row = new Dictionary<string, object?>
        {
            ["name"] = name, ["recipients"] = string.Join(',', to), ["first_run_at_utc"] = first, ["repeat_hours"] = repeat,
            ["enabled"] = b.Enabled ?? true, ["sections"] = string.Join(',', sections), ["next_run_at_utc"] = ReportRunner.Next(first, repeat, DateTime.UtcNow),
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = u.Username,
        };
        await using var conn = await c.OpenAsync(ct);
        var q = c.Query(conn).Query("control.report_schedule");
        if (id is null) id = await q.InsertGetIdAsync<int>(row, cancellationToken: ct);
        else if (await q.Clone().Where("schedule_id", id).UpdateAsync(row, cancellationToken: ct) == 0) return Results.NotFound();
        var saved = (await c.Query(conn).Query("control.report_schedule").Where("schedule_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
        return Results.Ok(Shape(saved));
    }
}

/// <summary>Sends a scheduled report: builds it for the window since the last one and emails every recipient.</summary>
public sealed class ReportRunner(ControlStore control, PlatformReport report, IServiceProvider services, ILogger<ReportRunner> logger)
{
    /// <summary>The first run time at or after <paramref name="now"/> on the schedule's grid (first + k × repeat).</summary>
    public static DateTime Next(DateTime first, int repeatHours, DateTime now)
    {
        if (first > now) return first;
        var step = TimeSpan.FromHours(repeatHours);
        var k = (long)Math.Floor((now - first) / step) + 1;
        return first + step * k;
    }

    public async Task<object?> RunAsync(int id, bool manual, CancellationToken ct)
    {
        IDictionary<string, object?>? row;
        await using (var c = await control.OpenAsync(ct))
            row = (await control.Query(c).Query("control.report_schedule").Where("schedule_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return null;
        var repeat = Convert.ToInt32(row["repeat_hours"], CultureInfo.InvariantCulture);
        var now = DateTime.UtcNow;
        var data = await report.BuildAsync(now.AddHours(-repeat), now, ct);
        var (subject, html) = PlatformReport.Email((string)row["name"]!, data, ReportSections.Parse(row.TryGetValue("sections", out var sec) ? sec as string : null));
        var to = ((string)row["recipients"]!).Split(',', StringSplitOptions.RemoveEmptyEntries);
        var failures = new List<string>();
        TenantContext.Current = null;   // the platform's default email account
        using (var scope = services.CreateScope())
        {
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            foreach (var addr in to)
            {
                var r = await notifier.EmailAsync("platform_report", addr, subject, html, $"report {id}", ct);
                if (!r.Ok) failures.Add($"{addr}: {r.Error}");
            }
        }
        var first = DateTime.SpecifyKind((DateTime)row["first_run_at_utc"]!, DateTimeKind.Utc);
        var update = new Dictionary<string, object?>
        {
            ["last_run_at_utc"] = now, ["last_status"] = failures.Count == 0 ? "sent" : failures.Count == to.Length ? "failed" : "partly",
            ["last_error"] = failures.Count == 0 ? null : string.Join(" · ", failures)[..Math.Min(1000, string.Join(" · ", failures).Length)],
        };
        if (!manual) update["next_run_at_utc"] = Next(first, repeat, now.AddSeconds(1));
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.report_schedule").Where("schedule_id", id).UpdateAsync(update, cancellationToken: ct);
        logger.LogInformation("Platform report {Id} sent to {Count} recipient(s), {Failed} failed.", id, to.Length, failures.Count);
        return new { sent = to.Length - failures.Count, failed = failures, subject, buildMs = data.BuildMs };
    }
}

/// <summary>Checks every minute for reports that are due. A missed run (API down) is sent once when it comes back, not repeated.</summary>
public sealed class ReportScheduler(IServiceProvider services, ILogger<ReportScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = services.CreateScope();
                var control = scope.ServiceProvider.GetRequiredService<ControlStore>();
                var runner = scope.ServiceProvider.GetRequiredService<ReportRunner>();
                List<int> due;
                await using (var c = await control.OpenAsync(stoppingToken))
                    due = (await control.Query(c).Query("control.report_schedule").Where("enabled", true).Where("next_run_at_utc", "<=", DateTime.UtcNow)
                        .Select("schedule_id").GetAsync<int>(cancellationToken: stoppingToken)).ToList();
                foreach (var id in due) await runner.RunAsync(id, manual: false, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Report scheduler pass failed."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
