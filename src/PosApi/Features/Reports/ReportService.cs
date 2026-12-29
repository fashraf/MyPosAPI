using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Audit;
using PosApi.Data;
using PosApi.Features.Reports.Engine;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Reports;

/// <summary>Who is running a report: a person at POSMAIN, or a schedule acting for the person who made it.</summary>
public sealed record ReportActor(string Username, string? UserId, IReadOnlySet<string> Permissions, IReadOnlySet<string> Branches, string? Ip = null, string? Path = null)
{
    public bool Can(string p) => Permissions.Contains(p);
    /// <summary>Branches this actor may read; null = all (no branch restriction).</summary>
    public IReadOnlySet<long>? BranchScope => Branches.Count == 0 ? null
        : Branches.Select(b => long.TryParse(b, out var n) ? n : -1).Where(n => n > 0).ToHashSet();
}

/// <summary>A report ready to run: its name, spec and where it comes from.</summary>
public sealed record ResolvedReport(string Kind, string Key, string Name, ReportSpec Spec, DataSource Source, GenericReport? Generic, bool Enabled);

public sealed record ReportOutput(ReportResult Result, ResolvedReport Report, DateTime FromUtc, DateTime ToUtc, string PeriodLabel, long? BranchId, string? BranchName,
    int DurationMs, ReportHeader Header);

/// <summary>
/// Runs reports for POSMAIN screens and schedules alike: resolves the report and its period, checks permissions and
/// branches, loads the approved source, runs the engine, builds files, records the run (history) and audits it.
/// </summary>
public sealed class ReportService(IDb db, IAuditWriter audit, IServiceProvider services, ILogger<ReportService> log, IConfiguration config)
{
    public const int MaxStoredFileBytes = 15 * 1024 * 1024;
    public IConfiguration Config => config;

    /* ------------------------------------------------------------------ what can be run */

    public async Task<ResolvedReport> ResolveAsync(string kind, string key, CancellationToken ct)
    {
        if (kind == "generic")
        {
            var g = GenericReports.Find(key) ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            return new ResolvedReport("generic", g.Key, g.En, g.Spec, DataSources.Find(g.Spec.Source)!, g, true);
        }
        if (kind == "custom" && long.TryParse(key, out var id))
        {
            await using var conn = await db.OpenAsync(ct);
            var r = (await db.Query(conn).Query("reports.custom_report").Where("report_id", id).Where("deleted", false).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault() ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            var spec = SpecJson.Read((string)r["spec_json"]!);
            var source = DataSources.Find(spec.Source) ?? throw new ReportProblem("bad_source", "This report's data source no longer exists.", "مصدر بيانات التقرير لم يعد موجوداً.");
            return new ResolvedReport("custom", key, (string)r["name"]!, spec, source, null, r["enabled"] is true);
        }
        throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
    }

    /// <summary>
    /// Does this business use order types (dine-in, takeaway, delivery)? From its type's checkout in Ayn, else the
    /// recommendation (food businesses only). Reports hide order-type columns for the others.
    /// </summary>
    public async Task<bool> OrderTypesAsync(CancellationToken ct)
    {
        var tenant = TenantContext.Current;
        var control = services.GetService<ControlStore>();
        if (tenant is null || control is null) return true;
        try
        {
            await using var c = await control.OpenAsync(ct);
            var type = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenant.Id).Select("business_type").FirstOrDefaultAsync<string?>(cancellationToken: ct))?.Trim().ToLowerInvariant();
            if (type is null) return true;
            var row = (await control.Query(c).Query("control.type_menu").Where("business_type", type).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (row is not null && row.TryGetValue("checkout_json", out var cj) && cj is string json && JsonNode.Parse(json)?["orderTypes"] is JsonArray arr) return arr.Count > 0;
            return type is "restaurant" or "cafe" or "bakery";
        }
        catch (Exception e) when (e is System.Data.Common.DbException or JsonException) { return true; }
    }

    /* ------------------------------------------------------------------ periods */

    private static readonly TimeZoneInfo Riyadh = Tz.Find("Asia/Riyadh");

    /// <summary>The period as UTC instants: explicit dates (local, inclusive), or a named period.</summary>
    public static (DateTime From, DateTime To, string Label) Period(ReportParams p, DateTime nowUtc, DateTime? lastRunUtc = null, string tz = "Asia/Riyadh")
    {
        var zone = Tz.Find(tz);
        var now = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone);
        DateTime U(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
        string D(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (p.From is { } f && p.To is { } t)
        {
            if (t < f) throw new ReportProblem("bad_period", "The end date is before the start date.", "تاريخ النهاية قبل البداية.");
            if ((t - f).TotalDays > 732) throw new ReportProblem("period_long", "Choose a period of two years or less.", "اختر فترة سنتين أو أقل.");
            return (U(f.Date), U(t.Date.AddDays(1)), f.Date == t.Date ? D(f) : $"{D(f)} – {D(t)}");
        }
        var today = now.Date;
        switch (p.Period ?? "today")
        {
            case "yesterday": return (U(today.AddDays(-1)), U(today), D(today.AddDays(-1)));
            case "last_7_days": return (U(today.AddDays(-6)), U(today.AddDays(1)), $"{D(today.AddDays(-6))} – {D(today)}");
            case "last_30_days": return (U(today.AddDays(-29)), U(today.AddDays(1)), $"{D(today.AddDays(-29))} – {D(today)}");
            case "previous_7_days": return (U(today.AddDays(-7)), U(today), $"{D(today.AddDays(-7))} – {D(today.AddDays(-1))}");
            case "this_month": { var s = new DateTime(today.Year, today.Month, 1); return (U(s), U(today.AddDays(1)), $"{D(s)} – {D(today)}"); }
            case "last_month": { var s = new DateTime(today.Year, today.Month, 1).AddMonths(-1); return (U(s), U(s.AddMonths(1)), $"{D(s)} – {D(s.AddMonths(1).AddDays(-1))}"); }
            case "this_year": { var s = new DateTime(today.Year, 1, 1); return (U(s), U(today.AddDays(1)), $"{D(s)} – {D(today)}"); }
            case "last_hour": return (nowUtc.AddHours(-1), nowUtc, $"{now.AddHours(-1):yyyy-MM-dd HH:mm} – {now:HH:mm}");
            case "last_6_hours": return (nowUtc.AddHours(-6), nowUtc, $"{now.AddHours(-6):yyyy-MM-dd HH:mm} – {now:HH:mm}");
            case "last_12_hours": return (nowUtc.AddHours(-12), nowUtc, $"{now.AddHours(-12):yyyy-MM-dd HH:mm} – {now:HH:mm}");
            case "since_last_run":
                var from = lastRunUtc ?? nowUtc.AddDays(-1);
                return (from, nowUtc, $"{TimeZoneInfo.ConvertTimeFromUtc(from, zone):yyyy-MM-dd HH:mm} – {now:yyyy-MM-dd HH:mm}");
            case "today":
            default: return (U(today), U(today.AddDays(1)), D(today));
        }
    }

    public static readonly string[] Periods = ["today", "yesterday", "last_7_days", "previous_7_days", "last_30_days", "this_month", "last_month", "this_year", "last_hour", "last_6_hours", "last_12_hours", "since_last_run"];

    /* ------------------------------------------------------------------ running */

    /// <summary>Quick filters from the screen (e.g. cashier = Ali) on top of the report's own filter.</summary>
    public static ReportSpec WithQuick(ReportSpec spec, IReadOnlyDictionary<string, string>? quick)
    {
        if (quick is null || quick.Count == 0) return spec;
        var extra = quick.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => new ReportCondition(kv.Key, "eq", JsonSerializer.SerializeToElement(kv.Value))).ToList();
        if (extra.Count == 0) return spec;
        if (spec.Filter is not null) extra.Insert(0, spec.Filter);
        return spec with { Filter = new ReportCondition(Logic: "and", Items: extra) };
    }

    public async Task<ReportOutput> RunAsync(ResolvedReport report, ReportSpec spec, ReportParams p, ReportActor actor, string lang, DateTime? lastRunUtc, CancellationToken ct, string tz = "Asia/Riyadh")
    {
        Require(actor, "reports.view");
        var source = DataSources.Find(spec.Source) ?? throw new ReportProblem("bad_source", "Unknown data source.", "مصدر بيانات غير معروف.");
        if (!actor.Can(source.Permission))
            throw new ReportDenied(source.Permission, $"Reading {source.En} needs the '{source.Permission}' permission.", $"قراءة {source.Ar} تحتاج صلاحية '{source.Permission}'.");
        var scope = actor.BranchScope;
        if (p.BranchId is { } b && scope is not null && !scope.Contains(b))
            throw new ReportDenied("branch", "You do not have access to this branch.", "ليست لديك صلاحية على هذا الفرع.");
        IReadOnlySet<long>? branches = p.BranchId is { } one ? new HashSet<long> { one } : scope;
        var (from, to, label) = Period(p, DateTime.UtcNow, lastRunUtc, tz);
        var orderTypes = await OrderTypesAsync(ct);
        var watch = Stopwatch.StartNew();
        await using var conn = await db.OpenAsync(ct);
        var ctx = new SourceContext { Db = db, Conn = conn, FromUtc = from, ToUtc = to, Branches = branches, Lang = lang, Ct = ct };
        var rows = await source.LoadAsync(ctx);
        /* Business types without order types: no order-type column, even in an older saved report. */
        if (!orderTypes) spec = WithoutOrderTypes(spec, source);
        var result = ReportEngine.Run(spec, source, rows, orderTypes, f => lang == "ar" ? f.Ar : f.En);
        watch.Stop();
        string? branchName = null;
        if (p.BranchId is { } bid)
            branchName = (await db.Query(conn).Query("core.branch").Where("branch_id", bid).Select(lang == "ar" ? "name_ar" : "name_en").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
        var (business, logo) = await BusinessAsync(conn, lang, ct);
        var title = report.Generic is { } g ? (lang == "ar" ? g.Ar : g.En) : report.Name;
        var header = new ReportHeader(business, logo, branchName ?? (lang == "ar" ? "كل الفروع" : "All branches"), title, label,
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Riyadh), actor.Username, lang);
        return new ReportOutput(result, report, from, to, label, p.BranchId, branchName, (int)watch.ElapsedMilliseconds, header);
    }

    /// <summary>A report saved while the business used order types, run after it stopped: every order-type part goes.</summary>
    public static ReportSpec WithoutOrderTypes(ReportSpec spec, DataSource source)
    {
        bool Ot(string f) => source.Field(f) is { OrderTypeOnly: true };
        ReportCondition? Clean(ReportCondition? c)
        {
            if (c is null) return null;
            if (c.Items is { } items)
            {
                var kept = items.Select(Clean).Where(x => x is not null).Cast<ReportCondition>().ToList();
                return kept.Count == 0 ? null : c with { Items = kept };
            }
            return c.Field is { } f && Ot(f) ? null : c;
        }
        var cols = spec.Columns.Where(c => !Ot(c.Field)).ToList();
        if (cols.Count == 0) cols = [new ReportColumn(source.Fields.First(f => !f.OrderTypeOnly).Key, null, "count")];
        return spec with
        {
            Columns = cols, Filter = Clean(spec.Filter), GroupBy = spec.GroupBy?.Where(g => !Ot(g)).ToList(),
            Sort = spec.Sort?.Where(x => !Ot(x.Field)).ToList(), SubtotalBy = spec.SubtotalBy is { } sb && Ot(sb) ? null : spec.SubtotalBy,
        };
    }

    /// <summary>The business name and logo for report headers: the tills' copy of the company profile first.</summary>
    private async Task<(string Name, byte[]? Logo)> BusinessAsync(System.Data.Common.DbConnection conn, string lang, CancellationToken ct)
    {
        string? name = null;
        try
        {
            var store = (await db.Query(conn).Query("core.tenant_store").Where("slice_name", "company").Select("data_json").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
            if (store is not null && JsonNode.Parse(store)?["profile"] is JsonObject pr)
                name = (lang == "ar" ? pr["nameAr"] : pr["nameEn"])?.ToString() is { Length: > 0 } n ? n : pr["nameEn"]?.ToString() ?? pr["nameAr"]?.ToString();
        }
        catch (Exception e) when (e is System.Data.Common.DbException or JsonException) { }
        if (string.IsNullOrWhiteSpace(name))
            name = (await db.Query(conn).Query("core.company").Select(lang == "ar" ? "name_ar" : "name_en").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
        byte[]? logo = null;
        try
        {
            var b64 = (await db.Query(conn).Query("core.business_logo").Where("logo_id", 1).Select("data_base64").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(b64)) logo = Convert.FromBase64String(b64.Contains(',') ? b64[(b64.IndexOf(',') + 1)..] : b64);
        }
        catch (Exception e) when (e is System.Data.Common.DbException or FormatException) { }
        return (string.IsNullOrWhiteSpace(name) ? TenantContext.Current?.Name ?? "Nazad" : name!, logo);
    }

    public static (byte[] Bytes, string FileName, string ContentType) File(ReportOutput o, string format)
    {
        var safe = new string(o.Header.Title.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        var stamp = o.Header.GeneratedLocal.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        return format == "xlsx"
            ? (ReportFiles.Excel(o.Header, o.Result), $"{safe}-{stamp}.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")
            : (ReportFiles.Pdf(o.Header, o.Result), $"{safe}-{stamp}.pdf", "application/pdf");
    }

    public static void Require(ReportActor actor, string permission)
    {
        if (!actor.Can(permission))
            throw new ReportDenied(permission, $"This needs the '{permission}' permission.", $"هذا يحتاج صلاحية '{permission}'.");
    }

    /* ------------------------------------------------------------------ history and audit */

    public async Task<long> RecordRunAsync(ResolvedReport report, ReportOutput? o, string trigger, ReportActor actor, long? scheduleId, string status, string? error,
        string? format, (byte[] Bytes, string Name)? file, ReportParams? p, DateTime started, int durationMs, CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            return await db.Query(conn).Query("reports.report_run").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["report_kind"] = report.Kind, ["report_key"] = report.Key, ["report_name"] = Cut(o?.Header.Title ?? report.Name, 160), ["schedule_id"] = scheduleId,
                ["trigger"] = trigger, ["executed_by"] = Cut(actor.Username, 200), ["branch_id"] = p?.BranchId,
                ["period_from_utc"] = o?.FromUtc, ["period_to_utc"] = o?.ToUtc, ["started_at_utc"] = started, ["duration_ms"] = durationMs,
                ["row_count"] = o?.Result.RowCount ?? 0, ["status"] = status, ["error"] = Cut(error, 1000), ["format"] = format,
                ["file_name"] = file?.Name, ["file_bytes"] = file is { } f && f.Bytes.Length <= MaxStoredFileBytes ? f.Bytes : null,
                ["params_json"] = p is null ? null : JsonSerializer.Serialize(p, SpecJson.Options),
            }, cancellationToken: ct);
        }
        catch (Exception e) { log.LogWarning(e, "Could not record a report run"); return 0; }
    }

    public async Task SetEmailAsync(long runId, string status, string detail, CancellationToken ct)
    {
        if (runId <= 0) return;
        await using var conn = await db.OpenAsync(ct);
        await db.Query(conn).Query("reports.report_run").Where("run_id", runId).UpdateAsync(new Dictionary<string, object?>
        {
            ["email_status"] = status, ["email_detail"] = Cut(detail, 2000),
        }, cancellationToken: ct);
    }

    /// <summary>One audit row (POSMAIN audit log, also read by Ayn): who, which report or schedule, what, and how it went.</summary>
    public void Audit(ReportActor actor, string action, string entityType, string? entityId, string? details, string result = "success", string? branchId = null,
        string? oldValue = null, string? newValue = null, int? status = null) =>
        audit.Record(new AuditEntry
        {
            UserId = actor.UserId, Username = actor.Username, Action = action, Module = "reports", EntityType = entityType, EntityId = entityId,
            ApiPath = actor.Path, Details = Cut(details, 2000), Result = result, StatusCode = status, BranchId = branchId,
            OldValue = Cut(oldValue, 4000), NewValue = Cut(newValue, 4000), IpAddress = actor.Ip, CorrelationId = Guid.NewGuid().ToString("N")[..16],
        });

    public static string? Cut(string? v, int max) => v is null ? null : v.Length > max ? v[..(max - 1)] + "…" : v;
}

/// <summary>Not allowed: logged as a denied attempt and answered 403.</summary>
public sealed class ReportDenied(string permission, string en, string ar) : Exception(en)
{
    public string Permission { get; } = permission;
    public string Ar { get; } = ar;
}
