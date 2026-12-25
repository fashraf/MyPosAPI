using System.Globalization;
using System.Net;
using System.Text;
using Dapper;
using PosApi.Features.Notifications;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Backups;

public sealed record DbDay(string DbName, string Label, long? TenantId, bool Reachable, string? Error, long? Bytes, long? BytesAtStart,
    long RowsInsertedToday, DateTime? FirstInsertUtc, DateTime? LastInsertUtc, DateTime? LastBackupUtc, long? LastBackupBytes, bool NewToday)
{
    /// <summary>Rows read today (PostgreSQL: rows returned + fetched), from the day's first snapshot.</summary>
    public long? RowsReadToday { get; init; }
    /// <summary>Rows written today (inserted + updated + deleted).</summary>
    public long? RowsWrittenToday { get; init; }
    public long? RowsUpdatedToday { get; init; }
    public long? RowsDeletedToday { get; init; }
    /// <summary>When the client (and its database) was created; null for the control database.</summary>
    public DateTime? CreatedUtc { get; init; }
    /// <summary>Last request that read data (GET) and last that changed data, from the client's audit trail.</summary>
    public DateTime? LastReadUtc { get; init; }
    public DateTime? LastWriteUtc { get; init; }
}

public sealed record DaySummary(DateTime DayLocal, DateTime FromUtc, DateTime ToUtc, List<DbDay> Databases, List<string> NewClients,
    int RunsOk, int RunsPartial, int RunsFailed, DateTime? LastOkUtc, List<string> Destinations, string? Problem)
{
    public long TotalBytes => Databases.Sum(d => d.Bytes ?? 0);
    public long TotalRowsToday => Databases.Sum(d => d.RowsInsertedToday);
    public long TotalReadsToday => Databases.Sum(d => d.RowsReadToday ?? 0);
    public long TotalWritesToday => Databases.Sum(d => d.RowsWrittenToday ?? 0);
    public int NewDatabasesToday => Databases.Count(d => d.NewToday);
}

/// <summary>
/// The day's picture of every database for the summary email and Ayn: size now and at the start of the day, rows
/// inserted today (from PostgreSQL's per-table insert counters, measured against the first snapshot of the day), the
/// first and last row added today (tables with created_at_utc), new clients, and how today's backups went.
/// </summary>
public sealed partial class BackupSummary(ControlStore control, BackupRunner runner, IServiceScopeFactory services, ILogger<BackupSummary> logger)
{
    private const string InsertsSql = "SELECT coalesce(sum(n_tup_ins),0)::bigint FROM pg_stat_user_tables";
    /// <summary>Whole-database row counters since PostgreSQL last reset them (reads: returned + fetched).</summary>
    private const string ActivitySql =
        "SELECT (tup_returned + tup_fetched)::bigint AS reads, (tup_inserted + tup_updated + tup_deleted)::bigint AS writes, " +
        "tup_updated::bigint AS updated, tup_deleted::bigint AS deleted FROM pg_stat_database WHERE datname = current_database()";
    /// <summary>Last read and last change by people, from the client's audit trail (only client databases have it).</summary>
    private const string LastUseSql =
        "SELECT max(CASE WHEN http_method = 'GET' THEN occurred_at_utc END) AS r, max(CASE WHEN http_method IN ('POST','PUT','PATCH','DELETE') THEN occurred_at_utc END) AS w " +
        "FROM audit.audit_entry WHERE occurred_at_utc >= now() - interval '90 days'";
    private const string HasAuditSql = "SELECT to_regclass('audit.audit_entry') IS NOT NULL";

    /// <summary>Records each database's counters once per Riyadh day (the first backup run of the day, or the summary).</summary>
    public async Task SnapshotDayAsync(List<BackupDb> dbs, CancellationToken ct)
    {
        var day = BackupRunner.Local(DateTime.UtcNow).Date;
        HashSet<string> have;
        await using (var c = await control.OpenAsync(ct))
            have = (await control.Query(c).Query("control.backup_db_day").Where("day", day).Select("db_name").GetAsync<string>(cancellationToken: ct)).ToHashSet();
        foreach (var db in dbs.Where(d => !have.Contains(d.DbName)))
        {
            try
            {
                var (inserts, bytes, reads, writes) = await CountersAsync(db, ct);
                await using var c = await control.OpenAsync(ct);
                await control.Query(c).Query("control.backup_db_day").InsertAsync(new Dictionary<string, object?>
                {
                    ["day"] = day, ["db_name"] = db.DbName, ["inserts_at_start"] = inserts, ["bytes_at_start"] = bytes, ["taken_at_utc"] = DateTime.UtcNow,
                    ["reads_at_start"] = reads, ["writes_at_start"] = writes,
                }, cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "Day snapshot of {Db} skipped.", db.DbName); }
        }
    }

    private async Task<(long Inserts, long Bytes, long Reads, long Writes)> CountersAsync(BackupDb db, CancellationToken ct)
    {
        await using var conn = control.CreateConnection(db.ConnectionString);
        await conn.OpenAsync(ct);
        var inserts = await conn.ExecuteScalarAsync<long>(InsertsSql);
        var bytes = await conn.ExecuteScalarAsync<long>("SELECT pg_database_size(current_database())");
        var a = await conn.QuerySingleAsync<(long Reads, long Writes, long Updated, long Deleted)>(ActivitySql);
        return (inserts, bytes, a.Reads, a.Writes);
    }

    private sealed record Start(long Inserts, long? Bytes, long? Reads, long? Writes);

    public async Task<DaySummary> BuildAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var dayLocal = BackupRunner.Local(nowUtc).Date;
        var fromUtc = BackupRunner.Utc(dayLocal);
        var dbs = await runner.DatabasesAsync(ct);
        await SnapshotDayAsync(dbs, ct);

        Dictionary<string, Start> start;
        Dictionary<long, DateTime> created;
        List<IDictionary<string, object?>> runs, lastFiles;
        List<string> newClients;
        var destinations = new List<string>();
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            start = (await q.Query("control.backup_db_day").Where("day", dayLocal).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .ToDictionary(r => (string)r["db_name"]!, r => new Start(Convert.ToInt64(r["inserts_at_start"], CultureInfo.InvariantCulture), L(r["bytes_at_start"]), L(r["reads_at_start"]), L(r["writes_at_start"])));
            created = (await q.Query("control.tenant").Select("tenant_id", "created_at_utc").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .ToDictionary(r => Convert.ToInt64(r["tenant_id"], CultureInfo.InvariantCulture), r => DateTime.SpecifyKind((DateTime)r["created_at_utc"]!, DateTimeKind.Utc));
            runs = (await q.Query("control.backup_run").Where("started_at_utc", ">=", fromUtc).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            lastFiles = (await q.Query("control.backup_file as f").Join("control.backup_run as r", "r.run_id", "f.run_id")
                .Where("f.status", "ok").SelectRaw("f.db_name, max(r.started_at_utc) as at").GroupBy("f.db_name")
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            newClients = (await q.Query("control.tenant").Where("created_at_utc", ">=", fromUtc).OrderBy("tenant_id")
                .Select("name", "slug").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .Select(r => string.Concat(r["name"], " (", r["slug"], ")")).ToList();
            foreach (var r in (await q.Query("control.backup_target").Where("enabled", true).OrderBy("target_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>())
            {
                var where = r["kind"] as string == "folder" ? r["folder_path"] as string : string.Concat(r["bucket"], "/", r["prefix"]);
                destinations.Add(string.Concat(r["name"], " — ", where, ", kept ", r["keep_days"], " days"));
            }
        }
        var lastBytes = new Dictionary<string, long>();
        await using (var c = await control.OpenAsync(ct))
            foreach (var r in (await control.Query(c).Query("control.backup_file").Where("status", "ok").OrderByDesc("file_id").Limit(500)
                         .Select("db_name", "bytes").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>())
                lastBytes.TryAdd((string)r["db_name"]!, Convert.ToInt64(r["bytes"], CultureInfo.InvariantCulture));
        var lastAt = lastFiles.ToDictionary(r => (string)r["db_name"]!, r => DateTime.SpecifyKind((DateTime)r["at"]!, DateTimeKind.Utc));

        HashSet<long> newIds;
        await using (var c = await control.OpenAsync(ct))
            newIds = (await control.Query(c).Query("control.tenant").Where("created_at_utc", ">=", fromUtc).Select("tenant_id").GetAsync<long>(cancellationToken: ct)).ToHashSet();

        var rows = await Task.WhenAll(dbs.Select(async db =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                await using var conn = control.CreateConnection(db.ConnectionString);
                await conn.OpenAsync(cts.Token);
                var inserts = await conn.ExecuteScalarAsync<long>(InsertsSql);
                var bytes = await conn.ExecuteScalarAsync<long>("SELECT pg_database_size(current_database())");
                var (first, last) = await FirstLastAsync(conn, fromUtc, cts.Token);
                var act = await conn.QuerySingleAsync<(long Reads, long Writes, long Updated, long Deleted)>(new CommandDefinition(ActivitySql, cancellationToken: cts.Token));
                DateTime? lastRead = null, lastWrite = null;
                if (await conn.ExecuteScalarAsync<bool>(new CommandDefinition(HasAuditSql, cancellationToken: cts.Token)))
                {
                    var u = await conn.QuerySingleAsync<(DateTime? R, DateTime? W)>(new CommandDefinition(LastUseSql, cancellationToken: cts.Token));
                    lastRead = u.R is null ? null : DateTime.SpecifyKind(u.R.Value, DateTimeKind.Utc);
                    lastWrite = u.W is null ? null : DateTime.SpecifyKind(u.W.Value, DateTimeKind.Utc);
                }
                var s0 = start.GetValueOrDefault(db.DbName);
                static long Since(long now, long? then) => then is null ? 0 : now - then.Value < 0 ? now : now - then.Value;   // < 0: counters were reset
                var today = s0 is null ? 0 : Since(inserts, s0.Inserts);
                return new DbDay(db.DbName, db.Label, db.TenantId, true, null, bytes, s0?.Bytes, today, first, last,
                    lastAt.TryGetValue(db.DbName, out var at) ? at : null, lastBytes.TryGetValue(db.DbName, out var lb) ? lb : null,
                    db.TenantId is { } id && newIds.Contains(id))
                {
                    RowsReadToday = s0?.Reads is null ? null : Since(act.Reads, s0.Reads),
                    RowsWrittenToday = s0?.Writes is null ? null : Since(act.Writes, s0.Writes),
                    CreatedUtc = db.TenantId is { } tid && created.TryGetValue(tid, out var cr) ? cr : null,
                    LastReadUtc = lastRead,
                    LastWriteUtc = lastWrite ?? last,
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new DbDay(db.DbName, db.Label, db.TenantId, false, ex.Message, null, null, 0, null, null,
                    lastAt.TryGetValue(db.DbName, out var at) ? at : null, null, db.TenantId is { } id && newIds.Contains(id))
                { CreatedUtc = db.TenantId is { } tid && created.TryGetValue(tid, out var cr) ? cr : null };
            }
        }));

        string? problem = destinations.Count == 0 ? "No destination is switched on: nothing is copied off the server." : null;
        DateTime? lastOk = runs.Where(r => (string)r["status"]! == "ok").Select(r => (DateTime?)DateTime.SpecifyKind((DateTime)r["started_at_utc"]!, DateTimeKind.Utc)).Max();
        if (lastOk is null)
            await using (var c = await control.OpenAsync(ct))
            {
                var any = await control.Query(c).Query("control.backup_run").Where("status", "ok").MaxAsync<DateTime?>("started_at_utc", cancellationToken: ct);
                lastOk = any is null ? null : DateTime.SpecifyKind(any.Value, DateTimeKind.Utc);
            }
        return new DaySummary(dayLocal, fromUtc, nowUtc, rows.OrderBy(r => r.TenantId ?? 0).ToList(), newClients,
            runs.Count(r => (string)r["status"]! == "ok"), runs.Count(r => (string)r["status"]! == "partial"), runs.Count(r => (string)r["status"]! == "failed"),
            lastOk, destinations, problem);
    }

    /// <summary>The first and last row added today in any table with created_at_utc (one query per database).</summary>
    private const string TablesSql =
        "SELECT c.table_schema, c.table_name FROM information_schema.columns c JOIN information_schema.tables t " +
        "ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE' " +
        "WHERE c.column_name = 'created_at_utc' AND c.table_schema NOT IN ('pg_catalog','information_schema')";
    private const string PartSql = "SELECT min(created_at_utc) AS f, max(created_at_utc) AS l FROM {0}.{1} WHERE created_at_utc >= @from";
    private const string OuterSql = "SELECT min(f), max(l) FROM ({0}) x";

    /// <summary>The first and last row added today in any table with created_at_utc (one query per database).
    /// Table names come from information_schema and are quoted; the time is a parameter.</summary>
    private static async Task<(DateTime? First, DateTime? Last)> FirstLastAsync(System.Data.Common.DbConnection conn, DateTime fromUtc, CancellationToken ct)
    {
        var tables = (await conn.QueryAsync<(string Schema, string Table)>(new CommandDefinition(TablesSql, cancellationToken: ct))).ToList();
        if (tables.Count == 0) return (null, null);
        static string Q(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
        var union = string.Join(" UNION ALL ", tables.Select(t => string.Format(CultureInfo.InvariantCulture, PartSql, Q(t.Schema), Q(t.Table))));
        var row = await conn.QuerySingleAsync<(DateTime? F, DateTime? L)>(new CommandDefinition(string.Format(CultureInfo.InvariantCulture, OuterSql, union), new { from = fromUtc }, cancellationToken: ct));
        return (row.F is null ? null : DateTime.SpecifyKind(row.F.Value, DateTimeKind.Utc), row.L is null ? null : DateTime.SpecifyKind(row.L.Value, DateTimeKind.Utc));
    }

    public static (string Subject, string Html) Email(DaySummary s)
    {
        static string E(string? x) => WebUtility.HtmlEncode(x ?? "");
        static string Mb(long? b) => b is null ? "—" : b < 1024 * 1024 ? $"{b / 1024.0:0.0} KB" : b < 1024L * 1024 * 1024 ? $"{b / 1048576.0:0.0} MB" : $"{b / 1073741824.0:0.00} GB";
        static string T(DateTime? u) => u is null ? "—" : BackupRunner.Local(u.Value).ToString("HH:mm", CultureInfo.InvariantCulture);
        static string Ago(DateTime? u) => u is null ? "never" : BackupRunner.Local(u.Value).ToString("dd MMM HH:mm", CultureInfo.InvariantCulture);
        static string N(long? n) => n is null ? "—" : n.Value.ToString("N0", CultureInfo.InvariantCulture);
        var healthy = s.Problem is null && s.RunsFailed == 0 && s.RunsPartial == 0 && s.LastOkUtc is not null && DateTime.UtcNow - s.LastOkUtc < TimeSpan.FromHours(26);
        var sb = new StringBuilder();
        sb.Append("<div style=\"font-family:Arial,Helvetica,sans-serif;font-size:14px;color:#101828;max-width:900px\">");
        sb.Append($"<h2 style=\"margin:0 0 4px\">Databases and backups · {s.DayLocal:dddd d MMMM yyyy}</h2>");
        sb.Append($"<p style=\"margin:0 0 14px;color:#475467\">Riyadh time, 00:00 to {T(s.ToUtc)}.</p>");
        var tone = healthy ? "#ecfdf3;color:#027a48" : "#fef3f2;color:#b42318";
        var verdict = healthy ? "Backups are working." : "Backups need attention.";
        sb.Append($"<p style=\"padding:10px 12px;border-radius:8px;background:{tone}\"><b>{verdict}</b> ");
        sb.Append($"Today: {s.RunsOk} complete, {s.RunsPartial} partial, {s.RunsFailed} failed. Last complete backup: {Ago(s.LastOkUtc)}.");
        if (s.Problem is not null) sb.Append($" {E(s.Problem)}");
        sb.Append("</p>");
        sb.Append("<table cellpadding=\"0\" cellspacing=\"0\" style=\"margin:0 0 16px\"><tr>");
        foreach (var (label, value) in new[] { ("Databases", s.Databases.Count.ToString(CultureInfo.InvariantCulture)), ("Total size", Mb(s.TotalBytes)),
                     ("Rows read today", s.TotalReadsToday.ToString("N0", CultureInfo.InvariantCulture)), ("Rows written today", s.TotalWritesToday.ToString("N0", CultureInfo.InvariantCulture)),
                     ("Rows inserted today", s.TotalRowsToday.ToString("N0", CultureInfo.InvariantCulture)), ("New databases today", s.NewDatabasesToday.ToString(CultureInfo.InvariantCulture)) })
            sb.Append($"<td style=\"padding:10px 16px;border:1px solid #eaecf0;border-radius:8px\"><div style=\"color:#475467;font-size:12px\">{label}</div><div style=\"font-size:20px;font-weight:bold\">{value}</div></td><td width=\"8\"></td>");
        sb.Append("</tr></table>");
        var newList = string.Join(", ", s.NewClients);
        if (s.NewClients.Count > 0) sb.Append($"<p><b>New today:</b> {E(newList)}</p>");
        sb.Append("<table cellpadding=\"6\" cellspacing=\"0\" style=\"border-collapse:collapse;width:100%;font-size:13px\">");
        sb.Append("<tr style=\"background:#f2f4f7;text-align:left\"><th>Client / database</th><th>Created</th><th style=\"text-align:right\">Size</th><th style=\"text-align:right\">Change today</th>" +
                  "<th style=\"text-align:right\">Reads today</th><th style=\"text-align:right\">Writes today</th><th style=\"text-align:right\">Inserted today</th>" +
                  "<th>First insert</th><th>Last insert</th><th>Last write</th><th>Last read</th><th>Last backup</th></tr>");
        foreach (var d in s.Databases)
        {
            var change = d.Bytes is { } b && d.BytesAtStart is { } b0 ? (b - b0 >= 0 ? "+" : "−") + Mb(Math.Abs(b - b0)) : "—";
            var stale = d.LastBackupUtc is null || DateTime.UtcNow - d.LastBackupUtc > TimeSpan.FromHours(26);
            sb.Append("<tr style=\"border-top:1px solid #eaecf0\">");
            var badge = d.NewToday ? " <b style=\"color:#027a48\">new</b>" : "";
            var down = d.Reachable ? "" : "<br><span style=\"color:#b42318\">not reachable: " + E(d.Error) + "</span>";
            sb.Append($"<td>{E(d.Label)}{badge}<br><span style=\"color:#667085\">{E(d.DbName)}</span>{down}</td>");
            var createdAt = d.CreatedUtc is null ? "—" : BackupRunner.Local(d.CreatedUtc.Value).ToString("d MMM yyyy", CultureInfo.InvariantCulture);
            sb.Append($"<td>{createdAt}</td>");
            sb.Append($"<td style=\"text-align:right\">{Mb(d.Bytes)}</td><td style=\"text-align:right\">{change}</td>");
            sb.Append($"<td style=\"text-align:right\">{N(d.RowsReadToday)}</td><td style=\"text-align:right\">{N(d.RowsWrittenToday)}</td><td style=\"text-align:right\">{d.RowsInsertedToday:N0}</td>");
            var (firstAt, lastAt2) = (T(d.FirstInsertUtc), T(d.LastInsertUtc));
            sb.Append($"<td>{firstAt}</td><td>{lastAt2}</td><td>{Ago(d.LastWriteUtc)}</td><td>{Ago(d.LastReadUtc)}</td>");
            var colour = stale ? "#b42318" : "#101828";
            var fileSize = d.LastBackupBytes is { } lb ? "<br><span style=\"color:#667085\">" + Mb(lb) + "</span>" : "";
            sb.Append($"<td style=\"color:{colour}\">{Ago(d.LastBackupUtc)}{fileSize}</td></tr>");
        }
        sb.Append($"<tr style=\"border-top:2px solid #d0d5dd;font-weight:bold\"><td>Total</td><td></td><td style=\"text-align:right\">{Mb(s.TotalBytes)}</td><td></td>" +
                  $"<td style=\"text-align:right\">{s.TotalReadsToday:N0}</td><td style=\"text-align:right\">{s.TotalWritesToday:N0}</td><td style=\"text-align:right\">{s.TotalRowsToday:N0}</td><td colspan=\"5\"></td></tr>");
        sb.Append("</table>");
        sb.Append("<p style=\"color:#475467;font-size:12px;margin-top:14px\">Copies go to: " + (s.Destinations.Count == 0 ? "nowhere" : E(string.Join(" · ", s.Destinations))) + ".<br>");
        sb.Append("Reads, writes (inserted + updated + deleted rows) and inserts come from PostgreSQL's own counters, measured from the first check of the day (— until the first full day). First and last insert: tables with a created time. Last read and last write: the last request by a person in that client's audit trail. Change Ayn → Administrator → Backups to change this email.</p></div>");
        var head = healthy ? "Backups OK" : "Backups need attention";
        var subject = $"{head} · {s.Databases.Count} databases · {s.TotalWritesToday:N0} writes, {s.TotalReadsToday:N0} reads today · {s.DayLocal:d MMM}";
        return (subject, sb.ToString());
    }

    public async Task<object> SendAsync(CancellationToken ct)
    {
        string? to;
        await using (var c = await control.OpenAsync(ct))
            to = await control.Query(c).Query("control.backup_plan").Where("plan_id", 1).Select("recipients").FirstOrDefaultAsync<string?>(cancellationToken: ct);
        var list = (to ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (list.Length == 0) return new { sent = 0, failed = new[] { "No recipients: add them in Ayn → Backups → Schedule." } };
        var summary = await BuildAsync(ct);
        var (subject, html) = Email(summary);
        var failed = new List<string>();
        TenantContext.Current = null;
        using var scope = services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        foreach (var addr in list)
        {
            var r = await notifier.EmailAsync("backup_summary", addr, subject, html, "backup summary", ct);
            if (!r.Ok) failed.Add($"{addr}: {r.Error}");
        }
        return new { sent = list.Length - failed.Count, failed, subject };
    }

    private static long? L(object? v) => v is null or DBNull ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);
}
