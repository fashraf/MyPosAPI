using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using PosApi.Features.Notifications;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Backups;

/// <summary>One database to copy: the control database (tenant null) or a client's.</summary>
public sealed record BackupDb(long? TenantId, string Label, string DbName, string ConnectionString);

/// <summary>
/// Copies every database (the control database and each client's) with pg_dump, encrypts each copy when a passphrase
/// is set, sends it to every enabled destination, removes copies older than each destination keeps, and records the
/// run, each file and what failed. One run at a time: a run that is still going when the next is due is not doubled.
/// </summary>
public sealed class BackupRunner(ControlStore control, IHttpClientFactory httpFactory, IServiceScopeFactory services, ILogger<BackupRunner> logger)
{
    public const string TargetSecret = "backup-target";
    public const string KeySecret = "backup-key";
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    public static bool Running => OneAtATime.CurrentCount == 0;

    public static TimeZoneInfo Zone { get; } = FindZone();
    private static TimeZoneInfo FindZone()
    {
        foreach (var id in new[] { "Asia/Riyadh", "Arab Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { /* next */ }
        return TimeZoneInfo.CreateCustomTimeZone("Riyadh", TimeSpan.FromHours(3), "Riyadh", "Riyadh");
    }
    public static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);
    public static DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Zone);

    /// <summary>The next time on the plan's grid (multiples of the interval from local midnight).</summary>
    public static DateTime NextRun(int everyMinutes, DateTime nowUtc)
    {
        var local = Local(nowUtc);
        var minute = (int)(local - local.Date).TotalMinutes;
        var next = (minute / everyMinutes + 1) * everyMinutes;
        return Utc(local.Date.AddMinutes(next));
    }

    /// <summary>The next time the daily summary goes out (HH:mm Riyadh time).</summary>
    public static DateTime NextSummary(string atLocal, DateTime nowUtc)
    {
        var at = TimeSpan.TryParseExact(atLocal, @"hh\:mm", CultureInfo.InvariantCulture, out var t) ? t : new TimeSpan(23, 0, 0);
        var local = Local(nowUtc);
        var candidate = local.Date + at;
        return Utc(candidate > local ? candidate : candidate.AddDays(1));
    }

    public async Task<List<BackupDb>> DatabasesAsync(CancellationToken ct)
    {
        var list = new List<BackupDb>();
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(control.ControlConnectionString);
        list.Add(new BackupDb(null, "Control (Ayn, clients, billing)", cs.Database ?? "control", control.ControlConnectionString));
        foreach (var t in await control.AllAsync(ct))
        {
            var b = new Npgsql.NpgsqlConnectionStringBuilder(t.ConnectionString);
            if (list.Any(x => x.DbName == b.Database)) continue;
            list.Add(new BackupDb(t.Id, $"{t.Name} ({t.Slug})", b.Database ?? t.Slug, t.ConnectionString));
        }
        return list;
    }

    internal async Task<List<(int Id, string Name, IBackupTarget Target, int KeepDays)>> TargetsAsync(bool enabledOnly, CancellationToken ct, int? only = null)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.backup_target").OrderBy("target_id");
        if (enabledOnly) q = q.Where("enabled", true);
        if (only is not null) q = q.Where("target_id", only.Value);
        var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return rows.Select(r => (Convert.ToInt32(r["target_id"], CultureInfo.InvariantCulture), (string)r["name"]!, Make(r), Convert.ToInt32(r["keep_days"], CultureInfo.InvariantCulture))).ToList();
    }

    internal IBackupTarget Make(IDictionary<string, object?> r)
    {
        if ((string)r["kind"]! == "folder") return new FolderTarget((string)r["folder_path"]!);
        var secret = r["secret_enc"] is string s && s.Length > 0 ? SecretBox.Unprotect(s, control.Configuration, TargetSecret) : "";
        var http = httpFactory.CreateClient("backup");
        http.Timeout = TimeSpan.FromHours(2);
        return new S3Target(http, (string)r["endpoint"]!, r["region"] as string is { Length: > 0 } reg ? reg : "auto", (string)r["bucket"]!,
            (r["prefix"] as string ?? "").Trim('/'), (string)r["access_key"]!, secret);
    }

    internal async Task<string?> PassphraseAsync(CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var enc = await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).Select("passphrase_enc").FirstOrDefaultAsync<string?>(cancellationToken: ct);
        return string.IsNullOrEmpty(enc) ? null : SecretBox.Unprotect(enc, control.Configuration, KeySecret);
    }

    /// <summary>Starts a run in the background; null when one is already running.</summary>
    public async Task<long?> StartAsync(string trigger, string? by)
    {
        if (!await OneAtATime.WaitAsync(0)) return null;
        long runId;
        try { runId = await CreateRunAsync(trigger, by, CancellationToken.None); }
        catch { OneAtATime.Release(); throw; }
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<BackupRunner>().RunLockedAsync(runId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Backup run {Run} stopped.", runId);
                await MarkStoppedAsync(runId, "The run stopped: " + ex.Message);
            }
            finally { OneAtATime.Release(); }
        });
        return runId;
    }

    /// <summary>Runs now and waits (the scheduler); false when another run is going.</summary>
    public async Task<long?> RunNowAsync(string trigger, CancellationToken ct)
    {
        if (!await OneAtATime.WaitAsync(0, ct)) return null;
        try
        {
            var id = await CreateRunAsync(trigger, null, ct);
            try { await RunLockedAsync(id, ct); }
            catch (Exception ex) { await MarkStoppedAsync(id, "The run stopped: " + ex.Message); throw; }
            return id;
        }
        finally { OneAtATime.Release(); }
    }

    private async Task MarkStoppedAsync(long runId, string why)
    {
        try
        {
            await using var c = await control.OpenAsync(CancellationToken.None);
            await control.Query(c).Query("control.backup_run").Where("run_id", runId).Where("status", "running").UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = "failed", ["finished_at_utc"] = DateTime.UtcNow, ["error"] = why[..Math.Min(2000, why.Length)],
            }, cancellationToken: CancellationToken.None);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not mark backup run {Run} as stopped.", runId); }
    }

    /// <summary>At start: a run left "running" by a restart did not finish.</summary>
    public async Task CloseInterruptedAsync(CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.backup_run").Where("status", "running").UpdateAsync(new Dictionary<string, object?>
        {
            ["status"] = "failed", ["finished_at_utc"] = DateTime.UtcNow, ["error"] = "The API restarted during this run.",
        }, cancellationToken: ct);
    }

    private async Task<long> CreateRunAsync(string trigger, string? by, CancellationToken ct)
    {
        var folder = Local(DateTime.UtcNow).ToString("yyyy/MM/dd/HHmm", CultureInfo.InvariantCulture);
        await using var c = await control.OpenAsync(ct);
        return await control.Query(c).Query("control.backup_run").InsertGetIdAsync<long>(new Dictionary<string, object?>
        {
            ["trigger"] = trigger, ["status"] = "running", ["started_at_utc"] = DateTime.UtcNow, ["folder"] = folder, ["started_by"] = by,
        }, cancellationToken: ct);
    }

    private async Task RunLockedAsync(long runId, CancellationToken ct)
    {
        string folder;
        await using (var c = await control.OpenAsync(ct))
            folder = await control.Query(c).Query("control.backup_run").Where("run_id", runId).Select("folder").FirstAsync<string>(cancellationToken: ct);
        var work = Path.Combine(Path.GetTempPath(), "nazad-backup-" + runId.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(work);
        var errors = new List<string>();
        var manifest = new List<object>();
        long bytes = 0; var dbCount = 0; var missing = 0;
        try
        {
            var pg = PgTools.Find(control.Configuration);
            if (pg.Dump is null) throw new BackupException(pg.Problem ?? "pg_dump was not found.");
            var targets = await TargetsAsync(enabledOnly: true, ct);
            if (targets.Count == 0) throw new BackupException("No destination is switched on (Ayn → Backups → Destinations).");
            var passphrase = await PassphraseAsync(ct);
            var dbs = await DatabasesAsync(ct);
            using (var scope = services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<BackupSummary>().SnapshotDayAsync(dbs, ct);

            foreach (var db in dbs)
            {
                dbCount++;
                var file = await BackupOneAsync(runId, folder, db, pg.Dump, passphrase, targets, work, ct);
                manifest.Add(file.Manifest);
                bytes += file.Bytes;
                if (file.Status == "failed") missing++;
                if (file.Status != "ok") errors.Add($"{db.DbName}: {file.Error}");
            }

            var manifestFile = Path.Combine(work, "manifest.json");
            await File.WriteAllTextAsync(manifestFile, JsonSerializer.Serialize(new
            {
                runId, folder, startedLocal = Local(DateTime.UtcNow).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                encrypted = passphrase is not null, keyFingerprint = passphrase is null ? null : BackupCrypto.Fingerprint(passphrase),
                restore = passphrase is null ? "pg_restore --clean --if-exists -d <database> <file>.dump"
                    : "python3 backup-decrypt.py <file>.dump.nzbk <file>.dump, then pg_restore --clean --if-exists -d <database> <file>.dump",
                files = manifest,
            }, new JsonSerializerOptions { WriteIndented = true }), ct);
            var mhash = Sha256(manifestFile);
            foreach (var (id, name, target, _) in targets)
                try { await target.PutAsync($"{folder}/manifest.json", manifestFile, mhash, ct); }
                catch (Exception ex) { errors.Add($"{name}: manifest: {ex.Message}"); }

            foreach (var (id, name, target, keep) in targets)
                try { await PruneAsync(target, keep, ct); }
                catch (Exception ex) { errors.Add($"{name}: removing old copies: {ex.Message}"); }
        }
        catch (Exception ex) when (ex is BackupException or IOException or Npgsql.NpgsqlException or InvalidOperationException)
        {
            errors.Add(ex.Message);
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { /* temp */ }
        }

        /* failed: a database has no copy anywhere (or nothing ran); partial: every database has a copy, but a
           destination missed something; ok: everything everywhere. */
        var status = errors.Count == 0 ? "ok" : missing == 0 && dbCount > 0 ? "partial" : "failed";
        var error = errors.Count == 0 ? null : string.Join(" · ", errors);
        await using (var c = await control.OpenAsync(CancellationToken.None))
            await control.Query(c).Query("control.backup_run").Where("run_id", runId).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = status, ["finished_at_utc"] = DateTime.UtcNow, ["databases"] = dbCount, ["bytes"] = bytes,
                ["error"] = error is null ? null : error[..Math.Min(2000, error.Length)],
            }, cancellationToken: CancellationToken.None);
        logger.LogInformation("Backup run {Run}: {Status}, {Count} databases, {Bytes} bytes.", runId, status, dbCount, bytes);
        if (status != "ok") await AlertAsync(runId, status, error!, CancellationToken.None);
    }

    private sealed record OneResult(string Status, long Bytes, string? Error, object Manifest);

    private async Task<OneResult> BackupOneAsync(long runId, string folder, BackupDb db, string pgDump, string? passphrase,
        List<(int Id, string Name, IBackupTarget Target, int KeepDays)> targets, string work, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var dump = Path.Combine(work, db.DbName + ".dump");
        long? dbBytes = null;
        string? error = null; string? objectName = null; string? sha = null; long size = 0;
        var uploaded = new List<int>();
        try
        {
            dbBytes = await DbSizeAsync(db, ct);
            await PgTools.DumpAsync(pgDump, db.ConnectionString, dump, ct);
            var file = dump;
            objectName = $"{folder}/{db.DbName}.dump";
            if (passphrase is not null)
            {
                file = dump + BackupCrypto.Extension;
                await BackupCrypto.EncryptAsync(dump, file, passphrase, ct);
                File.Delete(dump);
                objectName += BackupCrypto.Extension;
            }
            size = new FileInfo(file).Length;
            sha = Sha256(file);
            var failed = new List<string>();
            foreach (var (id, name, target, _) in targets)
            {
                try { await target.PutAsync(objectName, file, sha, ct); uploaded.Add(id); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { failed.Add($"{name}: {ex.Message}"); }
            }
            File.Delete(file);
            if (failed.Count > 0) error = string.Join(" · ", failed);
        }
        catch (Exception ex) when (ex is BackupException or IOException or Npgsql.NpgsqlException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            error = ex.Message;
        }
        var status = error is null ? "ok" : uploaded.Count > 0 ? "partial" : "failed";
        await using (var c = await control.OpenAsync(CancellationToken.None))
            await control.Query(c).Query("control.backup_file").InsertAsync(new Dictionary<string, object?>
            {
                ["run_id"] = runId, ["tenant_id"] = db.TenantId, ["db_name"] = db.DbName, ["object_name"] = objectName, ["bytes"] = size,
                ["sha256"] = sha, ["db_bytes"] = dbBytes, ["dump_ms"] = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds), ["status"] = status,
                ["uploaded"] = string.Join(",", uploaded), ["error"] = error is null ? null : error[..Math.Min(2000, error.Length)],
            }, cancellationToken: CancellationToken.None);
        return new OneResult(status, size, error, new { db = db.DbName, client = db.Label, tenantId = db.TenantId, file = objectName, bytes = size, sha256 = sha, dbBytes, status });
    }

    private async Task<long?> DbSizeAsync(BackupDb db, CancellationToken ct)
    {
        try
        {
            await using var conn = control.CreateConnection(db.ConnectionString);
            await conn.OpenAsync(ct);
            return await conn.ExecuteScalarAsync<long?>("SELECT pg_database_size(current_database())");
        }
        catch { return null; }
    }

    /// <summary>Removes this server's copies older than the destination keeps (only yyyy/MM/dd/HHmm folders it wrote).</summary>
    private static async Task PruneAsync(IBackupTarget target, int keepDays, CancellationToken ct)
    {
        if (keepDays <= 0) return;
        var cutoff = DateTime.UtcNow.AddDays(-keepDays);
        foreach (var (name, _, _) in await target.ListAsync("", ct))
        {
            var parts = name.Split('/');
            if (parts.Length != 5 || !DateTime.TryParseExact($"{parts[0]}{parts[1]}{parts[2]}{parts[3]}", "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
            if (Utc(local) < cutoff) await target.DeleteAsync(name, ct);
        }
    }

    private async Task AlertAsync(long runId, string status, string error, CancellationToken ct)
    {
        try
        {
            IDictionary<string, object?>? plan;
            await using (var c = await control.OpenAsync(ct))
                plan = (await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (plan is null || plan["alert_on_failure"] is not true || plan["recipients"] is not string to || to.Length == 0) return;
            if (plan["last_alert_at_utc"] is DateTime last && DateTime.UtcNow - last < TimeSpan.FromHours(1)) return;   // at most one an hour
            var subject = $"Backup {status}: run {runId}";
            var html = $"<div style=\"font-family:Arial,sans-serif;font-size:14px\"><h2 style=\"color:#b42318\">Backup {status}</h2>" +
                $"<p>Run {runId} at {Local(DateTime.UtcNow):yyyy-MM-dd HH:mm} (Riyadh) did not copy everything.</p>" +
                $"<p style=\"background:#fef3f2;padding:10px;border-radius:6px\">{System.Net.WebUtility.HtmlEncode(error)}</p>" +
                "<p>Open Ayn → Administrator → Backups for the details. No more than one of these emails is sent per hour.</p></div>";
            TenantContext.Current = null;
            using var scope = services.CreateScope();
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            foreach (var addr in to.Split(',', StringSplitOptions.RemoveEmptyEntries))
                await notifier.EmailAsync("backup_alert", addr, subject, html, $"backup {runId}", ct);
            await using (var c = await control.OpenAsync(ct))
                await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).UpdateAsync(new Dictionary<string, object?> { ["last_alert_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Backup alert email failed."); }
    }

    /// <summary>
    /// Proves a destination works: writes a small file, reads it back, compares, and removes it.
    /// </summary>
    public async Task<(bool Ok, List<string> Steps)> TestTargetAsync(IBackupTarget target, CancellationToken ct)
    {
        var steps = new List<string>();
        var name = $"_nazad-test/{Guid.NewGuid():N}.txt";
        var local = Path.GetTempFileName();
        try
        {
            var text = $"Nazad backup test {DateTime.UtcNow:O}";
            await File.WriteAllTextAsync(local, text, ct);
            var watch = Stopwatch.StartNew();
            await target.PutAsync(name, local, Sha256(local), ct);
            steps.Add($"Wrote a test file to {target.Describe} ({watch.ElapsedMilliseconds} ms).");
            var back = System.Text.Encoding.UTF8.GetString(await target.GetAsync(name, ct));
            if (back != text) { steps.Add("Read it back, but the content was different."); return (false, steps); }
            steps.Add("Read it back: same content.");
            var listed = await target.ListAsync("_nazad-test/", ct);
            steps.Add(listed.Any(x => x.Name == name) ? "Listing works (needed to remove old copies)." : "The file did not show in the listing: old copies could not be removed.");
            await target.DeleteAsync(name, ct);
            steps.Add("Removed the test file.");
            return (listed.Any(x => x.Name == name), steps);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(ex.Message);
            return (false, steps);
        }
        finally { File.Delete(local); }
    }

    /// <summary>
    /// Proves a backup can be restored: fetches the newest copy of a database from a destination, decrypts it, restores
    /// it into a new temporary database, counts its tables and rows, and drops that database again.
    /// </summary>
    public async Task<object> RestoreCheckAsync(int targetId, string dbName, CancellationToken ct)
    {
        var steps = new List<string>();
        var watch = Stopwatch.StartNew();
        var pg = PgTools.Find(control.Configuration);
        if (pg.Restore is null) return new { ok = false, steps = new[] { pg.Problem ?? "pg_restore was not found." } };
        var target = (await TargetsAsync(enabledOnly: false, ct, targetId)).FirstOrDefault();
        if (target.Target is null) return new { ok = false, steps = new[] { "Destination not found." } };

        var copies = (await target.Target.ListAsync("", ct))
            .Where(x => x.Name.Split('/') is { Length: 5 } p && (p[4] == dbName + ".dump" || p[4] == dbName + ".dump" + BackupCrypto.Extension))
            .OrderByDescending(x => x.Name, StringComparer.Ordinal).ToList();
        if (copies.Count == 0) return new { ok = false, steps = new[] { $"No copy of {dbName} on {target.Name} yet." } };
        var newest = copies[0];
        steps.Add($"Newest copy: {newest.Name} ({newest.Bytes:N0} bytes) of {copies.Count}.");

        var work = Path.Combine(Path.GetTempPath(), "nazad-restore-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var temp = "restore_check_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var adminCs = new Npgsql.NpgsqlConnectionStringBuilder(control.ControlConnectionString) { Database = "postgres" }.ConnectionString;
        var created = false;
        try
        {
            var file = Path.Combine(work, Path.GetFileName(newest.Name));
            await target.Target.DownloadAsync(newest.Name, file, ct);
            steps.Add("Downloaded it.");
            if (file.EndsWith(BackupCrypto.Extension, StringComparison.Ordinal))
            {
                var pass = await PassphraseAsync(ct) ?? throw new BackupException("The copy is encrypted but no passphrase is set now.");
                var plain = file[..^BackupCrypto.Extension.Length];
                await BackupCrypto.DecryptAsync(file, plain, pass, ct);
                file = plain;
                steps.Add("Decrypted it with the saved passphrase.");
            }
            await using (var conn = control.CreateConnection(adminCs))
            {
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync($"CREATE DATABASE \"{temp}\"");
            }
            created = true;
            var tempCs = new Npgsql.NpgsqlConnectionStringBuilder(control.ControlConnectionString) { Database = temp }.ConnectionString;
            await PgTools.RestoreAsync(pg.Restore, tempCs, file, ct);
            steps.Add($"Restored it into a temporary database ({temp}).");
            long tables, rows;
            await using (var conn = control.CreateConnection(tempCs))
            {
                await conn.OpenAsync(ct);
                tables = await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog','information_schema')");
                rows = await ExactRowsAsync(conn, ct);
            }
            steps.Add($"It holds {tables:N0} tables and {rows:N0} rows.");
            return new { ok = tables > 0, steps, copy = newest.Name, tables, rows, seconds = Math.Round(watch.Elapsed.TotalSeconds, 1) };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            steps.Add(ex.Message);
            return new { ok = false, steps, copy = newest.Name, seconds = Math.Round(watch.Elapsed.TotalSeconds, 1) };
        }
        finally
        {
            if (created)
                try
                {
                    await using var conn = control.CreateConnection(adminCs);
                    await conn.OpenAsync(CancellationToken.None);
                    await conn.ExecuteAsync($"DROP DATABASE IF EXISTS \"{temp}\" WITH (FORCE)");
                    steps.Add("Removed the temporary database.");
                }
                catch (Exception ex) { steps.Add("Could not remove the temporary database: " + ex.Message); }
            try { Directory.Delete(work, recursive: true); } catch { /* temp */ }
        }
    }

    private const string UserTablesSql = "SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog','information_schema')";
    private const string CountSql = "SELECT count(*) FROM {0}.{1}";

    /// <summary>Exact row count of every table (names from information_schema, quoted).</summary>
    private static async Task<long> ExactRowsAsync(System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        static string Q(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
        long total = 0;
        foreach (var (schema, table) in await conn.QueryAsync<(string, string)>(new CommandDefinition(UserTablesSql, cancellationToken: ct)))
            total += await conn.ExecuteScalarAsync<long>(new CommandDefinition(string.Format(CultureInfo.InvariantCulture, CountSql, Q(schema), Q(table)), cancellationToken: ct));
        return total;
    }

    public static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
}
