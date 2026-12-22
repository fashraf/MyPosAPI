using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using PosApi.Auth;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Backups;

public sealed record BackupPlanBody(bool? Enabled, int? EveryMinutes, string[]? Recipients, string? SummaryAtLocal, bool? AlertOnFailure,
    string? Passphrase = null, bool? ClearPassphrase = null);

public sealed record BackupTargetBody(string? Name, string? Kind, string? Endpoint, string? Region, string? Bucket, string? Prefix,
    string? AccessKey, string? Secret, string? FolderPath, int? KeepDays, bool? Enabled);

public sealed record RestoreCheckBody(int? TargetId, string? Database);

/// <summary>Ayn → Administrator → Backups. Secrets go in, never come out (only "set" and the last 4 characters of the key).</summary>
public static class BackupEndpoints
{
    public static readonly int[] Intervals = [1, 5, 15, 30, 60, 120, 180, 360, 720, 1440];
    private static readonly Regex Mail = new(@"^[^@\s,;]+@[^@\s,;]+\.[^@\s,;]+$", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa/backups").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        g.MapGet("", OverviewAsync);
        g.MapPut("/plan", SavePlanAsync);
        g.MapPost("/targets", (BackupTargetBody b, ControlStore c, ICurrentUser u, CancellationToken ct) => SaveTargetAsync(null, b, c, u, ct));
        g.MapPut("/targets/{id:int}", (int id, BackupTargetBody b, ControlStore c, ICurrentUser u, CancellationToken ct) => SaveTargetAsync(id, b, c, u, ct));
        g.MapDelete("/targets/{id:int}", async (int id, ControlStore c, ICurrentUser u, CancellationToken ct) =>
        {
            await using var conn = await c.OpenAsync(ct);
            var n = await c.Query(conn).Query("control.backup_target").Where("target_id", id).DeleteAsync(cancellationToken: ct);
            if (n > 0) await c.LogAsync(null, "backup_target_removed", $"destination {id}", u.Username, ct);
            return n == 0 ? Results.NotFound() : Results.NoContent();
        });
        g.MapPost("/targets/{id:int}/test", TestTargetAsync);
        g.MapPost("/run", async (BackupRunner runner, ICurrentUser u) =>
        {
            var id = await runner.StartAsync("manual", u.Username);
            return id is null ? Results.Json(new { code = "busy", message = "A backup is running now. Wait for it to finish." }, statusCode: 409)
                : Results.Accepted($"/api/sa/backups/runs/{id}", new { runId = id });
        });
        g.MapGet("/runs/{id:long}", RunAsync);
        g.MapGet("/summary", async (BackupSummary s, CancellationToken ct) =>
        {
            var data = await s.BuildAsync(ct);
            var (subject, html) = BackupSummary.Email(data);
            return Results.Ok(new { subject, html, data });
        });
        g.MapPost("/summary/send", async (BackupSummary s, CancellationToken ct) => Results.Ok(await s.SendAsync(ct)));
        g.MapPost("/restore-check", async (RestoreCheckBody b, BackupRunner runner, CancellationToken ct) =>
        {
            if (b.TargetId is null || string.IsNullOrWhiteSpace(b.Database)) return Results.Json(new { code = "validation_failed", message = "Choose a destination and a database." }, statusCode: 422);
            return Results.Ok(await runner.RestoreCheckAsync(b.TargetId.Value, b.Database.Trim(), ct));
        });
    }

    private static DateTime? U(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;

    private static async Task<IResult> OverviewAsync(ControlStore c, BackupRunner runner, CancellationToken ct)
    {
        if (c.Provider.Name != "postgres") return Results.Ok(new { supported = false, message = "Backups from Ayn need PostgreSQL." });
        var pg = PgTools.Find(c.Configuration);
        await using var conn = await c.OpenAsync(ct);
        var q = c.Query(conn);
        var plan = (await q.Query("control.backup_plan").Where("plan_id", 1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var targets = (await q.Query("control.backup_target").OrderBy("target_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .Select(r => new
            {
                id = Convert.ToInt32(r["target_id"], CultureInfo.InvariantCulture), name = r["name"], kind = r["kind"], endpoint = r["endpoint"], region = r["region"],
                bucket = r["bucket"], prefix = r["prefix"], folderPath = r["folder_path"], keepDays = r["keep_days"], enabled = r["enabled"],
                accessKeyEnd = r["access_key"] is string k && k.Length > 4 ? "…" + k[^4..] : r["access_key"] as string,
                secretSet = r["secret_enc"] is string s && s.Length > 0,
                lastTestAtUtc = U(r["last_test_at_utc"]), lastTestOk = r["last_test_ok"], lastTestMessage = r["last_test_message"],
            }).ToList();
        var runs = (await q.Query("control.backup_run").OrderByDesc("run_id").Limit(30).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .Select(ShapeRun).ToList();
        var lastOk = await q.Query("control.backup_run").Where("status", "ok").MaxAsync<DateTime?>("started_at_utc", cancellationToken: ct);
        var dbs = await runner.DatabasesAsync(ct);
        string? pass = null;
        if (plan?["passphrase_enc"] is string enc && enc.Length > 0) pass = SecretBox.Unprotect(enc, c.Configuration, BackupRunner.KeySecret);
        return Results.Ok(new
        {
            supported = true,
            plan = new
            {
                enabled = plan?["enabled"] is true, everyMinutes = plan is null ? 60 : Convert.ToInt32(plan["every_minutes"], CultureInfo.InvariantCulture),
                recipients = ((plan?["recipients"] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries),
                summaryAtLocal = plan?["summary_at_local"] as string ?? "23:00", alertOnFailure = plan is null || plan["alert_on_failure"] is true,
                encrypted = pass is not null, keyFingerprint = pass is null ? null : BackupCrypto.Fingerprint(pass),
                nextRunAtUtc = U(plan?["next_run_at_utc"]), nextSummaryAtUtc = U(plan?["next_summary_at_utc"]),
                updatedAtUtc = U(plan?["updated_at_utc"]), updatedBy = plan?["updated_by"],
            },
            intervals = Intervals, targets, runs, running = BackupRunner.Running,
            lastOkAtUtc = lastOk is null ? (DateTime?)null : DateTime.SpecifyKind(lastOk.Value, DateTimeKind.Utc),
            databases = dbs.Select(d => new { name = d.DbName, label = d.Label, tenantId = d.TenantId }),
            tools = new { pgDump = pg.Dump, version = pg.Version, problem = pg.Problem },
            timeZone = "Asia/Riyadh",
        });
    }

    private static object ShapeRun(IDictionary<string, object?> r) => new
    {
        id = Convert.ToInt64(r["run_id"], CultureInfo.InvariantCulture), trigger = r["trigger"], status = r["status"],
        startedAtUtc = U(r["started_at_utc"]), finishedAtUtc = U(r["finished_at_utc"]), databases = r["databases"], bytes = r["bytes"],
        folder = r["folder"], error = r["error"], startedBy = r["started_by"],
    };

    private static async Task<IResult> RunAsync(long id, ControlStore c, CancellationToken ct)
    {
        await using var conn = await c.OpenAsync(ct);
        var q = c.Query(conn);
        var run = (await q.Query("control.backup_run").Where("run_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (run is null) return Results.NotFound();
        var files = (await q.Query("control.backup_file").Where("run_id", id).OrderBy("file_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .Select(f => new
            {
                db = f["db_name"], tenantId = f["tenant_id"], objectName = f["object_name"], bytes = f["bytes"], dbBytes = f["db_bytes"], sha256 = f["sha256"],
                ms = f["dump_ms"], status = f["status"], uploaded = ((f["uploaded"] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), error = f["error"],
            });
        return Results.Ok(new { run = ShapeRun(run), files });
    }

    private static IResult Bad(string field, string en) => Results.Json(new { code = "validation_failed", message = en, messageEn = en, field }, statusCode: 422);

    private static async Task<IResult> SavePlanAsync(BackupPlanBody b, ControlStore c, ICurrentUser u, CancellationToken ct)
    {
        if (b.EveryMinutes is not { } every || !Intervals.Contains(every)) return Bad("everyMinutes", "Choose how often to back up.");
        var to = (b.Recipients ?? []).SelectMany(x => x.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)).Select(x => x.Trim().ToLowerInvariant()).Distinct().ToList();
        if (to.FirstOrDefault(x => !Mail.IsMatch(x)) is { } wrong) return Bad("recipients", $"\"{wrong}\" is not an email address.");
        if (to.Count > 20) return Bad("recipients", "Up to 20 email addresses.");
        var at = (b.SummaryAtLocal ?? "23:00").Trim();
        if (!TimeSpan.TryParseExact(at, @"hh\:mm", CultureInfo.InvariantCulture, out _)) return Bad("summaryAtLocal", "Give the summary time as HH:mm, e.g. 23:00.");
        if (b.Passphrase is { } p && p.Length is > 0 and < 12) return Bad("passphrase", "Use at least 12 characters for the passphrase.");

        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["enabled"] = b.Enabled ?? false, ["every_minutes"] = every, ["recipients"] = string.Join(",", to), ["summary_at_local"] = at,
            ["alert_on_failure"] = b.AlertOnFailure ?? true, ["next_run_at_utc"] = BackupRunner.NextRun(every, now),
            ["next_summary_at_utc"] = to.Count == 0 ? null : BackupRunner.NextSummary(at, now), ["updated_at_utc"] = now, ["updated_by"] = u.Username,
        };
        if (b.ClearPassphrase == true) row["passphrase_enc"] = null;
        else if (!string.IsNullOrEmpty(b.Passphrase)) row["passphrase_enc"] = SecretBox.Protect(b.Passphrase, c.Configuration, BackupRunner.KeySecret);

        await using var conn = await c.OpenAsync(ct);
        var q = c.Query(conn).Query("control.backup_plan").Where("plan_id", 1);
        if (await q.Clone().CountAsync<int>(cancellationToken: ct) == 0)
            await c.Query(conn).Query("control.backup_plan").InsertAsync(new Dictionary<string, object?>(row) { ["plan_id"] = 1 }, cancellationToken: ct);
        else await q.UpdateAsync(row, cancellationToken: ct);
        await c.LogAsync(null, "backup_plan_saved",
            (b.Enabled == true ? "on" : "off") + $", every {every} min, {to.Count} recipient(s), summary {at}" +
            (b.ClearPassphrase == true ? ", encryption off" : !string.IsNullOrEmpty(b.Passphrase) ? ", new passphrase" : ""), u.Username, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SaveTargetAsync(int? id, BackupTargetBody b, ControlStore c, ICurrentUser u, CancellationToken ct)
    {
        var name = (b.Name ?? "").Trim();
        if (name.Length is 0 or > 120) return Bad("name", "Give the destination a name (up to 120 characters).");
        var kind = b.Kind is "folder" ? "folder" : b.Kind is "s3" ? "s3" : null;
        if (kind is null) return Bad("kind", "Choose the kind of destination.");
        var keep = b.KeepDays ?? 30;
        if (keep is < 1 or > 3650) return Bad("keepDays", "Keep copies for 1 to 3650 days.");
        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["name"] = name, ["kind"] = kind, ["keep_days"] = keep, ["enabled"] = b.Enabled ?? true, ["updated_at_utc"] = now, ["updated_by"] = u.Username,
        };
        if (kind == "folder")
        {
            var folder = (b.FolderPath ?? "").Trim();
            if (folder.Length is 0 or > 400 || !Path.IsPathFullyQualified(folder)) return Bad("folderPath", "Give the full path of the folder, e.g. D:\\Backups or \\\\nas\\backups.");
            row["folder_path"] = folder;
            foreach (var k in new[] { "endpoint", "region", "bucket", "prefix", "access_key", "secret_enc" }) row[k] = null;
        }
        else
        {
            var endpoint = (b.Endpoint ?? "").Trim().TrimEnd('/');
            /* https only: the copies and the key travel over it. Plain http is accepted for this server itself (a local MinIO). */
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)))
                return Bad("endpoint", "Give the storage address starting with https://, e.g. https://storage.googleapis.com.");
            var bucket = (b.Bucket ?? "").Trim();
            if (!Regex.IsMatch(bucket, "^[a-z0-9][a-z0-9.\\-_]{1,61}[a-z0-9]$", RegexOptions.None, TimeSpan.FromSeconds(1))) return Bad("bucket", "Give the bucket name (lower-case letters, digits, dots and dashes).");
            var key = (b.AccessKey ?? "").Trim();
            if (key.Length is < 8 or > 200) return Bad("accessKey", "Give the access key (HMAC key for Google Cloud Storage).");
            row["endpoint"] = endpoint; row["region"] = string.IsNullOrWhiteSpace(b.Region) ? "auto" : b.Region.Trim();
            row["bucket"] = bucket; row["prefix"] = (b.Prefix ?? "").Trim().Trim('/'); row["access_key"] = key; row["folder_path"] = null;
            if (!string.IsNullOrEmpty(b.Secret)) row["secret_enc"] = SecretBox.Protect(b.Secret.Trim(), c.Configuration, BackupRunner.TargetSecret);
            else if (id is null) return Bad("secret", "Give the secret key.");
        }
        await using var conn = await c.OpenAsync(ct);
        if (id is null)
        {
            row["created_at_utc"] = now;
            id = await c.Query(conn).Query("control.backup_target").InsertGetIdAsync<int>(row, cancellationToken: ct);
        }
        else if (await c.Query(conn).Query("control.backup_target").Where("target_id", id.Value).UpdateAsync(row, cancellationToken: ct) == 0)
            return Results.NotFound();
        await c.LogAsync(null, "backup_target_saved", $"destination {id}: {name} ({kind})", u.Username, ct);
        return Results.Ok(new { id });
    }

    private static async Task<IResult> TestTargetAsync(int id, BackupRunner runner, ControlStore c, CancellationToken ct)
    {
        var target = (await runner.TargetsAsync(enabledOnly: false, ct, id)).FirstOrDefault();
        if (target.Target is null) return Results.NotFound();
        var (ok, steps) = await runner.TestTargetAsync(target.Target, ct);
        var message = string.Join(" ", steps);
        await using var conn = await c.OpenAsync(ct);
        await c.Query(conn).Query("control.backup_target").Where("target_id", id).UpdateAsync(new Dictionary<string, object?>
        {
            ["last_test_at_utc"] = DateTime.UtcNow, ["last_test_ok"] = ok, ["last_test_message"] = message[..Math.Min(1000, message.Length)],
        }, cancellationToken: ct);
        return Results.Ok(new { ok, steps });
    }
}

/// <summary>Every minute: starts a due backup run and sends a due daily summary. A run still going is never doubled.</summary>
public sealed class BackupScheduler(IServiceProvider services, ILogger<BackupScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var first = true;
        do
        {
            try
            {
                using var scope = services.CreateScope();
                var control = scope.ServiceProvider.GetRequiredService<ControlStore>();
                if (control.Provider.Name != "postgres" || string.IsNullOrEmpty(control.Configuration.GetConnectionString("Control"))) return;
                if (first) { first = false; await scope.ServiceProvider.GetRequiredService<BackupRunner>().CloseInterruptedAsync(stoppingToken); }
                IDictionary<string, object?>? plan;
                await using (var c = await control.OpenAsync(stoppingToken))
                    plan = (await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).GetAsync(cancellationToken: stoppingToken)).Cast<IDictionary<string, object?>>().FirstOrDefault();
                if (plan is null) continue;
                var now = DateTime.UtcNow;
                var every = Convert.ToInt32(plan["every_minutes"], CultureInfo.InvariantCulture);
                if (plan["enabled"] is true && plan["next_run_at_utc"] is DateTime due && due <= now && !BackupRunner.Running)
                {
                    await Move("next_run_at_utc", BackupRunner.NextRun(every, now));
                    await scope.ServiceProvider.GetRequiredService<BackupRunner>().StartAsync("schedule", null);
                }
                if (plan["next_summary_at_utc"] is DateTime sum && sum <= now)
                {
                    await Move("next_summary_at_utc", BackupRunner.NextSummary(plan["summary_at_local"] as string ?? "23:00", now.AddMinutes(1)));
                    await scope.ServiceProvider.GetRequiredService<BackupSummary>().SendAsync(stoppingToken);
                }

                async Task Move(string column, DateTime next)
                {
                    await using var c = await control.OpenAsync(stoppingToken);
                    await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).UpdateAsync(new Dictionary<string, object?> { [column] = next }, cancellationToken: stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Backup scheduler pass failed."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
