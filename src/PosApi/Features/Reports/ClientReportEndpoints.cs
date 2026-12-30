using System.Globalization;
using System.Text.Json;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Features.Notifications;
using PosApi.Features.Reports.Engine;
using SqlKata.Execution;

namespace PosApi.Features.Reports;

/// <summary>
/// POSMAIN reports: the generic catalog, the no-SQL custom builder, schedules, history and the reports audit.
/// Every call is checked here (permissions, branches) whatever the screen shows; reports read only the approved
/// sources in <see cref="DataSources"/>, so no SQL from the user ever reaches the database.
/// </summary>
public static class ClientReportEndpoints
{
    public sealed record RunBody(string Kind, string Key, ReportSpec? Spec, ReportParams? Params, Dictionary<string, string>? Quick, string? Lang, string? Format);
    public sealed record CustomBody(string Name, string? Description, ReportSpec Spec);
    public sealed record EnabledBody(bool Enabled);
    public sealed record StatusBody(string Status);
    public sealed record EmailBody(string Kind, string Key, ReportParams? Params, Dictionary<string, string>? Quick, string? Lang, string? Format, string[] Recipients);

    public static void MapClientReportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/reports").WithTags("Reports").RequireRateLimiting("standard")
            .RequireAuthorization(PermissionPolicy.For("reports.view"));
        g.MapGet("/catalog", CatalogAsync);
        g.MapGet("/sources", SourcesAsync);
        g.MapPost("/run", RunAsync);
        g.MapPost("/export", ExportAsync);
        g.MapPost("/print", PrintAsync);
        g.MapPost("/email", EmailNowAsync);
        g.MapPost("/options", OptionsAsync);
        g.MapGet("/email-quota", QuotaAsync);

        g.MapGet("/custom", CustomListAsync);
        g.MapGet("/custom/{id:long}", CustomGetAsync);
        g.MapPost("/custom", CustomCreateAsync);
        g.MapPut("/custom/{id:long}", CustomUpdateAsync);
        g.MapPost("/custom/{id:long}/duplicate", CustomDuplicateAsync);
        g.MapPost("/custom/{id:long}/enabled", CustomEnabledAsync);
        g.MapDelete("/custom/{id:long}", CustomDeleteAsync);

        g.MapGet("/schedules", SchedulesAsync);
        g.MapPost("/schedules", ScheduleCreateAsync);
        g.MapPut("/schedules/{id:long}", ScheduleUpdateAsync);
        g.MapPost("/schedules/{id:long}/status", ScheduleStatusAsync);
        g.MapPost("/schedules/{id:long}/run", ScheduleRunNowAsync);
        g.MapDelete("/schedules/{id:long}", ScheduleDeleteAsync);

        g.MapGet("/history", HistoryAsync);
        g.MapGet("/history/{id:long}", HistoryOneAsync);
        g.MapGet("/history/{id:long}/file", HistoryFileAsync);
        g.MapGet("/audit", AuditAsync);
    }

    /* ------------------------------------------------------------------ helpers */

    private static ReportActor Actor(ICurrentUser u, HttpContext http) =>
        new(u.Username, u.UserId, u.Permissions, u.BranchIds, http.Connection.RemoteIpAddress?.ToString(), http.Request.Path);

    private static string Lang(string? l, HttpContext http) =>
        l is "ar" or "en" ? l : http.Request.Headers.AcceptLanguage.ToString().StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";

    private static IResult Problem(ReportProblem p) => Results.Json(ApiError.Create(p.Code, p.Message, p.Ar), statusCode: p.Code == "not_found" ? 404 : 422);

    private static IResult Denied(ReportService svc, ReportActor a, ReportDenied d, string action, string? entity)
    {
        svc.Audit(a, "reports.denied", "report", entity, $"{action}: needs {d.Permission}", "denied", status: 403);
        return Results.Json(ApiError.Create("forbidden", d.Message, d.Ar), statusCode: 403);
    }

    private static async Task<IResult> Guard(ReportService svc, ReportActor a, string action, string? entity, Func<Task<IResult>> work, CancellationToken ct = default)
    {
        try { ct.ThrowIfCancellationRequested(); return await work(); }
        catch (ReportDenied d) { return Denied(svc, a, d, action, entity); }
        catch (ReportProblem p) { return Problem(p); }
    }

    private static object Columns(ReportResult r) => r.Columns.Select(c => new { key = c.Key, label = c.Label, type = c.Type, agg = c.Agg });

    private static object Json(ReportOutput o) => new
    {
        title = o.Header.Title, business = o.Header.Business, branch = o.Header.Branch, period = o.PeriodLabel,
        generatedAt = o.Header.GeneratedLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), zone = o.Header.Zone, filters = o.Header.Filters, runId = o.Header.RunId,
        summary = ReportEmail.Tiles(o).Select(t => new { label = t.Label, value = t.Value, sub = t.Sub }),
        columns = Columns(o.Result),
        rows = o.Result.Rows.Select(r => new { kind = r.Kind, group = r.Group, cells = r.Cells.Select(Cell) }),
        totals = o.Result.Totals?.Select(Cell), rowCount = o.Result.RowCount, truncated = o.Result.Truncated, durationMs = o.DurationMs,
    };

    /* Money stays in halalas (integers); dates as ISO text. */
    private static object? Cell(object? v) => v switch
    {
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime t => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        _ => v,
    };

    /* Quick filters are passed apart, so the run can check them and list them on the report (NREP-08). */
    private static ReportSpec Spec(ResolvedReport r, RunBody b) => b.Kind == "adhoc" ? b.Spec! : r.Spec;

    private static async Task<ResolvedReport> ResolveBody(ReportService svc, RunBody b, ReportActor a, CancellationToken ct)
    {
        if (b.Kind == "adhoc")
        {
            /* An unsaved custom report (the builder's preview): same rules as saving one. */
            if (!a.Can("reports.custom_create") && !a.Can("reports.custom_manage"))
                throw new ReportDenied("reports.custom_create", "Building reports needs the 'reports.custom_create' permission.", "بناء التقارير يحتاج صلاحية 'reports.custom_create'.");
            if (b.Spec is null) throw new ReportProblem("bad_spec", "Choose a data source and columns.", "اختر مصدر البيانات والأعمدة.");
            var src = DataSources.Find(b.Spec.Source) ?? throw new ReportProblem("bad_source", "Unknown data source.", "مصدر بيانات غير معروف.");
            ReportEngine.Validate(b.Spec, src, await svc.OrderTypesAsync(ct));
            return new ResolvedReport("custom", "preview", "Preview", b.Spec, src, null, true);
        }
        var r = await svc.ResolveAsync(b.Kind, b.Key, ct);
        if (!r.Enabled) throw new ReportProblem("disabled", "This report is disabled. Enable it to run it.", "هذا التقرير معطل. فعّله لتشغيله.");
        return r;
    }

    /* ------------------------------------------------------------------ catalog */

    private static async Task<IResult> CatalogAsync(ReportService svc, IDb db, ICurrentUser u, HttpContext http, string? lang, CancellationToken ct)
    {
        var a = Actor(u, http);
        var l = Lang(lang, http);
        var orderTypes = await svc.OrderTypesAsync(ct);
        var reports = GenericReports.All
            .Where(r => orderTypes || !r.NeedsOrderTypes)
            .Select(r => new
            {
                key = r.Key, category = r.Category, name = l == "ar" ? r.Ar : r.En, about = l == "ar" ? r.AboutAr : r.AboutEn, shows = l == "ar" ? r.ShowsAr : r.ShowsEn,
                source = r.Spec.Source, allowed = a.Can(DataSources.Find(r.Spec.Source)!.Permission),
                quickFilters = r.QuickFilters.Where(f => orderTypes || DataSources.Find(r.Spec.Source)!.Field(f) is not { OrderTypeOnly: true })
                    .Select(f => new { key = f, label = DataSources.Find(r.Spec.Source)!.Field(f) is { } fd ? (l == "ar" ? fd.Ar : fd.En) : f }),
                dated = DataSources.Find(r.Spec.Source)!.Dated,
            });
        string[] mine = ["reports.view", "reports.export", "reports.custom_create", "reports.custom_manage", "reports.schedule", "reports.history", "reports.audit"];
        return Results.Ok(new
        {
            categories = GenericReports.Categories.Select(c => new { key = c.Key, name = l == "ar" ? c.Ar : c.En }),
            reports, orderTypes, periods = ReportService.Periods, timeZones = Tz.Supported,
            can = mine.Where(a.Can).ToArray(),
            email = await Quota(db, svc, ct),
        });
    }

    private static async Task<IResult> SourcesAsync(ReportService svc, ICurrentUser u, HttpContext http, string? lang, CancellationToken ct)
    {
        var a = Actor(u, http);
        var l = Lang(lang, http);
        var orderTypes = await svc.OrderTypesAsync(ct);
        return Results.Ok(DataSources.All.Where(s => a.Can(s.Permission)).Select(s => new
        {
            key = s.Key, name = l == "ar" ? s.Ar : s.En, dated = s.Dated,
            fields = s.Fields.Where(f => orderTypes || !f.OrderTypeOnly).Select(f => new { key = f.Key, label = l == "ar" ? f.Ar : f.En, type = f.TypeName, role = f.RoleName }),
        }));
    }

    /* ------------------------------------------------------------------ running */

    private static Task<IResult> RunAsync(RunBody b, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "run", b.Key, async () =>
        {
            var started = DateTime.UtcNow;
            var r = await ResolveBody(svc, b, a, ct);
            var o = await svc.RunAsync(r, Spec(r, b), b.Params ?? new(null, null, null, null), a, Lang(b.Lang, http), null, ct, quick: b.Quick);
            /* Previews in the builder are not history; running a saved or generic report is. */
            long? runId = null;
            if (b.Kind != "adhoc")
            {
                var id = await svc.RecordRunAsync(r, o, "manual", a, null, "success", null, null, null, b.Params, started, o.DurationMs, ct);
                runId = id;
                svc.Audit(a, "reports.run", r.Kind + "_report", r.Key, $"{o.Header.Title} · {o.PeriodLabel} · {o.Result.RowCount} rows · run {id}", branchId: b.Params?.BranchId?.ToString(CultureInfo.InvariantCulture));
            }
            return Results.Ok(Json(o with { Header = o.Header with { RunId = runId } }));
        });
    }

    private static Task<IResult> PrintAsync(RunBody b, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "print", b.Key, async () =>
        {
            var started = DateTime.UtcNow;
            var r = await ResolveBody(svc, b, a, ct);
            var o = await svc.RunAsync(r, Spec(r, b), b.Params ?? new(null, null, null, null), a, Lang(b.Lang, http), null, ct, quick: b.Quick);
            var printId = await svc.RecordRunAsync(r, o, "print", a, null, "success", null, null, null, b.Params, started, o.DurationMs, ct);
            o = o with { Header = o.Header with { RunId = printId } };
            svc.Audit(a, "reports.print", r.Kind + "_report", r.Key, $"{o.Header.Title} · {o.PeriodLabel} · {o.Result.RowCount} rows", branchId: b.Params?.BranchId?.ToString(CultureInfo.InvariantCulture));
            return Results.Ok(Json(o));
        });
    }

    private static Task<IResult> ExportAsync(RunBody b, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "export", b.Key, async () =>
        {
            ReportService.Require(a, "reports.export");
            var format = b.Format is "xlsx" or "csv" ? b.Format : "pdf";
            var started = DateTime.UtcNow;
            var r = await ResolveBody(svc, b, a, ct);
            var o = await svc.RunAsync(r, Spec(r, b), b.Params ?? new(null, null, null, null), a, Lang(b.Lang, http), null, ct, quick: b.Quick);
            /* NREP-09: recorded first, so the file carries its own run number, generated time and time zone. */
            var id = await svc.RecordRunAsync(r, o, "export", a, null, "success", null, format, null, b.Params, started, o.DurationMs, ct);
            o = o with { Header = o.Header with { RunId = id } };
            var (bytes, name, type) = ReportService.File(o, format);
            await svc.AttachFileAsync(id, format, bytes, name, ct);
            svc.Audit(a, "reports.export", r.Kind + "_report", r.Key, $"{o.Header.Title} · {format} · {o.PeriodLabel} · {o.Result.RowCount} rows · run {id}", branchId: b.Params?.BranchId?.ToString(CultureInfo.InvariantCulture));
            return Results.File(bytes, type, name);
        });
    }

    public sealed record OptionsBody(string Kind, string Key, string Field, ReportParams? Params, string? Lang);

    /// <summary>NREP-08: the values a quick filter can take (branches, cashiers, methods…) from this report's own data and
    /// scope, so people choose from a list instead of typing (and nothing they may not see is offered).</summary>
    private static Task<IResult> OptionsAsync(OptionsBody b, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "options", b.Key, async () =>
        {
            var r = await svc.ResolveAsync(b.Kind, b.Key, ct);
            if (r.Source.Field(b.Field) is null) throw new ReportProblem("bad_filter", "Unknown filter.", "فلتر غير معروف.");
            var values = await svc.OptionsAsync(r, b.Field, b.Params ?? new(null, null, null, null), a, Lang(b.Lang, http), ct);
            return Results.Ok(values);
        });
    }

    /* ------------------------------------------------------------------ send now by email */

    private static async Task<object> Quota(IDb db, ReportService svc, CancellationToken ct)
    {
        var limit = ReportMailer.DailyLimit(svc.Config);
        var sent = await ReportMailer.SentTodayAsync(db, ct);
        return new { limit, sentToday = sent, left = Math.Max(0, limit - sent), from = ReportMailer.Sender(svc.Config, "").FromEmail };
    }

    private static async Task<IResult> QuotaAsync(IDb db, ReportService svc, CancellationToken ct) => Results.Ok(await Quota(db, svc, ct));

    /// <summary>Email the report as it is on screen (same filters) to the given people, now.</summary>
    private static Task<IResult> EmailNowAsync(EmailBody b, IDb db, ReportService svc, Notifier notifier, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "email", b.Key, async () =>
        {
            ReportService.Require(a, "reports.export");
            var to = ScheduleClock.Check(new ScheduleBody(b.Kind, b.Key, null, "daily", null, null, null, null, null, null, null, null, null, null, b.Recipients, b.Format, b.Lang));
            var limit = ReportMailer.DailyLimit(svc.Config);
            var left = limit - await ReportMailer.SentTodayAsync(db, ct);
            if (left <= 0)
                throw new ReportProblem("email_limit", $"Today's limit of {limit} report emails is used up. Try again tomorrow, or download the file.",
                    $"تم استخدام الحد اليومي ({limit}) لرسائل التقارير. حاول غداً أو نزّل الملف.");
            if (to.Count > left)
                throw new ReportProblem("email_limit", $"Only {left} more report email{(left == 1 ? "" : "s")} can be sent today (limit {limit} a day). Remove some recipients.",
                    $"يمكن إرسال {left} رسالة تقرير فقط اليوم (الحد {limit} يومياً). احذف بعض المستلمين.");
            var format = b.Format is "xlsx" or "csv" ? b.Format : "pdf";
            var started = DateTime.UtcNow;
            var req = new RunBody(b.Kind, b.Key, null, b.Params, b.Quick, b.Lang, format);
            var r = await ResolveBody(svc, req, a, ct);
            var o = await svc.RunAsync(r, Spec(r, req), b.Params ?? new(null, null, null, null), a, Lang(b.Lang, http), null, ct, quick: b.Quick);
            var runId = await svc.RecordRunAsync(r, o, "email", a, null, "success", null, format, null, b.Params, started, o.DurationMs, ct);
            o = o with { Header = o.Header with { RunId = runId } };
            var (bytes, name, type) = ReportService.File(o, format);
            await svc.AttachFileAsync(runId, format, bytes, name, ct);
            svc.Audit(a, "reports.email_now", r.Kind + "_report", r.Key, $"{o.Header.Title} · {o.PeriodLabel} · to {string.Join(", ", to)} · run {runId}",
                branchId: b.Params?.BranchId?.ToString(CultureInfo.InvariantCulture));
            var m = await ReportMailer.SendAsync(o, bytes, name, type, to, null, runId, "report.send_now", a, svc, notifier, db, ct);
            return Results.Ok(new { runId, status = m.Status, sent = m.Sent, total = m.Total, left = m.LeftToday, limit, detail = m.Detail });
        });
    }

    /* ------------------------------------------------------------------ custom reports */

    private static object CustomDoc(IDictionary<string, object?> r) => new
    {
        id = r["report_id"], name = r["name"], description = r["description"], source = r["source"],
        spec = JsonSerializer.Deserialize<JsonElement>((string)r["spec_json"]!), enabled = r["enabled"],
        createdBy = r["created_by"], createdAt = r["created_at_utc"], updatedBy = r["updated_by"], updatedAt = r["updated_at_utc"],
    };

    private static async Task<IDictionary<string, object?>?> CustomRow(IDb db, System.Data.Common.DbConnection c, long id, CancellationToken ct) =>
        (await db.Query(c).Query("reports.custom_report").Where("report_id", id).Where("deleted", false).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();

    /// <summary>The person who made a custom report may change it with custom_create; anyone else needs custom_manage.</summary>
    private static void CanChange(ReportActor a, IDictionary<string, object?> row)
    {
        if (a.Can("reports.custom_manage")) return;
        if (a.Can("reports.custom_create") && string.Equals(row["created_by"] as string, a.Username, StringComparison.OrdinalIgnoreCase)) return;
        throw new ReportDenied("reports.custom_manage", "Only its creator or someone with 'reports.custom_manage' can change this report.", "يمكن لمنشئ التقرير أو من لديه صلاحية 'reports.custom_manage' فقط تعديله.");
    }

    private static async Task<ReportSpec> CheckSpec(ReportService svc, ReportActor a, CustomBody b, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 160) throw new ReportProblem("bad_name", "Give the report a name (up to 160 characters).", "أدخل اسماً للتقرير (حتى 160 حرفاً).");
        if ((b.Description?.Length ?? 0) > 600) throw new ReportProblem("bad_description", "Keep the description under 600 characters.", "اجعل الوصف أقل من 600 حرف.");
        var src = DataSources.Find(b.Spec?.Source) ?? throw new ReportProblem("bad_source", "Choose a data source.", "اختر مصدر البيانات.");
        if (!a.Can(src.Permission))
            throw new ReportDenied(src.Permission, $"Reading {src.En} needs the '{src.Permission}' permission.", $"قراءة {src.Ar} تحتاج صلاحية '{src.Permission}'.");
        ReportEngine.Validate(b.Spec!, src, await svc.OrderTypesAsync(ct));
        return b.Spec!;
    }

    private static async Task<IResult> CustomListAsync(IDb db, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await db.Query(c).Query("reports.custom_report").Where("deleted", false).OrderByDesc("updated_at_utc").Limit(500).GetAsync(cancellationToken: ct);
        return Results.Ok(rows.Cast<IDictionary<string, object?>>().Select(CustomDoc));
    }

    private static async Task<IResult> CustomGetAsync(long id, IDb db, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await CustomRow(db, c, id, ct);
        return row is null ? Results.Json(ApiError.Create("not_found", "That report does not exist.", "التقرير غير موجود."), statusCode: 404) : Results.Ok(CustomDoc(row));
    }

    private static Task<IResult> CustomCreateAsync(CustomBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "custom_create", null, async () =>
        {
            if (!a.Can("reports.custom_create") && !a.Can("reports.custom_manage"))
                throw new ReportDenied("reports.custom_create", "Creating reports needs the 'reports.custom_create' permission.", "إنشاء التقارير يحتاج صلاحية 'reports.custom_create'.");
            var spec = await CheckSpec(svc, a, b, ct);
            await using var c = await db.OpenAsync(ct);
            var now = DateTime.UtcNow;
            var json = SpecJson.Write(spec);
            var id = await db.Query(c).Query("reports.custom_report").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["name"] = b.Name.Trim(), ["description"] = b.Description?.Trim(), ["source"] = spec.Source, ["spec_json"] = json, ["enabled"] = true, ["deleted"] = false,
                ["created_by"] = a.Username, ["created_at_utc"] = now, ["updated_by"] = a.Username, ["updated_at_utc"] = now,
            }, cancellationToken: ct);
            svc.Audit(a, "reports.custom_create", "custom_report", id.ToString(CultureInfo.InvariantCulture), b.Name.Trim(), newValue: json);
            return Results.Ok(CustomDoc((await CustomRow(db, c, id, ct))!));
        });
    }

    private static Task<IResult> CustomUpdateAsync(long id, CustomBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "custom_edit", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await CustomRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            CanChange(a, row);
            var spec = await CheckSpec(svc, a, b, ct);
            var json = SpecJson.Write(spec);
            await db.Query(c).Query("reports.custom_report").Where("report_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["name"] = b.Name.Trim(), ["description"] = b.Description?.Trim(), ["source"] = spec.Source, ["spec_json"] = json,
                ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            svc.Audit(a, "reports.custom_edit", "custom_report", id.ToString(CultureInfo.InvariantCulture), b.Name.Trim(),
                oldValue: $"{row["name"]} · {row["spec_json"]}", newValue: $"{b.Name.Trim()} · {json}");
            return Results.Ok(CustomDoc((await CustomRow(db, c, id, ct))!));
        });
    }

    private static Task<IResult> CustomDuplicateAsync(long id, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "custom_duplicate", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            if (!a.Can("reports.custom_create") && !a.Can("reports.custom_manage"))
                throw new ReportDenied("reports.custom_create", "Creating reports needs the 'reports.custom_create' permission.", "إنشاء التقارير يحتاج صلاحية 'reports.custom_create'.");
            await using var c = await db.OpenAsync(ct);
            var row = await CustomRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            var now = DateTime.UtcNow;
            var name = ReportService.Cut($"{row["name"]} (copy)", 160)!;
            var newId = await db.Query(c).Query("reports.custom_report").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["name"] = name, ["description"] = row["description"], ["source"] = row["source"], ["spec_json"] = row["spec_json"], ["enabled"] = true, ["deleted"] = false,
                ["created_by"] = a.Username, ["created_at_utc"] = now, ["updated_by"] = a.Username, ["updated_at_utc"] = now,
            }, cancellationToken: ct);
            svc.Audit(a, "reports.custom_duplicate", "custom_report", newId.ToString(CultureInfo.InvariantCulture), $"{name} from {id}");
            return Results.Ok(CustomDoc((await CustomRow(db, c, newId, ct))!));
        });
    }

    private static Task<IResult> CustomEnabledAsync(long id, EnabledBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "custom_enable", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await CustomRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            CanChange(a, row);
            /* Disabling keeps the report, its schedules (they skip while it is off) and its history. */
            await db.Query(c).Query("reports.custom_report").Where("report_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["enabled"] = b.Enabled, ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            svc.Audit(a, b.Enabled ? "reports.custom_enable" : "reports.custom_disable", "custom_report", id.ToString(CultureInfo.InvariantCulture), (string)row["name"]!,
                oldValue: row["enabled"] is true ? "enabled" : "disabled", newValue: b.Enabled ? "enabled" : "disabled");
            return Results.Ok(CustomDoc((await CustomRow(db, c, id, ct))!));
        });
    }

    private static Task<IResult> CustomDeleteAsync(long id, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "custom_delete", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await CustomRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That report does not exist.", "التقرير غير موجود.");
            CanChange(a, row);
            /* Soft delete: history keeps pointing at it; its schedules stop. */
            await db.Query(c).Query("reports.custom_report").Where("report_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["deleted"] = true, ["enabled"] = false, ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            await db.Query(c).Query("reports.report_schedule").Where("report_kind", "custom").Where("report_key", id.ToString(CultureInfo.InvariantCulture))
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "disabled", ["next_run_utc"] = null, ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            svc.Audit(a, "reports.custom_delete", "custom_report", id.ToString(CultureInfo.InvariantCulture), (string)row["name"]!, oldValue: (string)row["spec_json"]!);
            return Results.NoContent();
        });
    }

    /* ------------------------------------------------------------------ schedules */

    private static object ScheduleDoc(IDictionary<string, object?> r, string lang) => new
    {
        id = r["schedule_id"], reportKind = r["report_kind"], reportKey = r["report_key"], name = r["name"],
        frequency = r["frequency"], everyHours = r["every_hours"], runTime = r["run_time"],
        daysOfWeek = ((r["days_of_week"] as string) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray(),
        dayOfMonth = r["day_of_month"], timeZone = r["time_zone"], startsOn = r["starts_on"], endsOn = r["ends_on"], period = r["period"], branchId = r["branch_id"],
        quick = r["params_json"] is string pj ? JsonSerializer.Deserialize<Dictionary<string, string>>(pj)?.Where(kv => kv.Key != "lang").ToDictionary() : null,
        lang = r["params_json"] is string pl && pl.Contains("\"lang\":\"ar\"") ? "ar" : "en",
        recipients = ((string)r["recipients"]!).Split(',', StringSplitOptions.RemoveEmptyEntries), format = r["format"], status = r["status"],
        nextRunUtc = r["next_run_utc"], lastRunUtc = r["last_run_utc"], lastStatus = r["last_status"], owner = r["owner_user"],
        describe = ScheduleClock.Describe((string)r["frequency"]!, r["every_hours"] as int?, r["run_time"] as string, r["days_of_week"] as string, r["day_of_month"] as int?, lang),
        createdBy = r["created_by"], updatedBy = r["updated_by"], updatedAt = r["updated_at_utc"],
    };

    private static async Task<IDictionary<string, object?>?> ScheduleRow(IDb db, System.Data.Common.DbConnection c, long id, CancellationToken ct) =>
        (await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id).WhereNot("status", "deleted").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();

    private static void CanSchedule(ReportActor a) => ReportService.Require(a, "reports.schedule");

    private static void CanChangeSchedule(ReportActor a, IDictionary<string, object?> row)
    {
        CanSchedule(a);
        if (a.Can("reports.custom_manage") || string.Equals(row["owner_user"] as string, a.Username, StringComparison.OrdinalIgnoreCase)) return;
        throw new ReportDenied("reports.custom_manage", "Only its owner or someone with 'reports.custom_manage' can change this schedule.", "يمكن لمالك الجدولة أو من لديه صلاحية 'reports.custom_manage' فقط تعديلها.");
    }

    private static async Task<Dictionary<string, object?>> ScheduleValues(ScheduleBody b, ReportService svc, ReportActor a, CancellationToken ct)
    {
        var to = ScheduleClock.Check(b);
        var r = await svc.ResolveAsync(b.ReportKind, b.ReportKey, ct);
        /* The owner must be able to run the report now: source permission and branch. */
        if (!a.Can(r.Source.Permission))
            throw new ReportDenied(r.Source.Permission, $"Reading {r.Source.En} needs the '{r.Source.Permission}' permission.", $"قراءة {r.Source.Ar} تحتاج صلاحية '{r.Source.Permission}'.");
        if (b.BranchId is { } bid && a.BranchScope is { } scope && !scope.Contains(bid))
            throw new ReportDenied("branch", "You do not have access to this branch.", "ليست لديك صلاحية على هذا الفرع.");
        var tz = b.TimeZone ?? "Asia/Riyadh";
        var days = b.Frequency == "weekly" ? string.Join(",", b.DaysOfWeek!.Distinct().OrderBy(d => d)) : null;
        var quick = b.Quick?.Where(kv => r.Source.Field(kv.Key) is not null && !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        var next = ScheduleClock.Next(b.Frequency, b.EveryHours, b.RunTime, days, b.DayOfMonth, tz, b.StartsOn, b.EndsOn, DateTime.UtcNow);
        return new Dictionary<string, object?>
        {
            ["report_kind"] = r.Kind, ["report_key"] = r.Key,
            ["name"] = ReportService.Cut(string.IsNullOrWhiteSpace(b.Name) ? r.Generic is { } g ? (b.Lang == "ar" ? g.Ar : g.En) : r.Name : b.Name.Trim(), 160),
            ["frequency"] = b.Frequency, ["every_hours"] = b.Frequency == "hours" ? b.EveryHours : null, ["run_time"] = string.IsNullOrWhiteSpace(b.RunTime) ? null : b.RunTime,
            ["days_of_week"] = days, ["day_of_month"] = b.Frequency == "monthly" ? b.DayOfMonth : null, ["time_zone"] = tz,
            ["starts_on"] = b.StartsOn?.ToDateTime(TimeOnly.MinValue), ["ends_on"] = b.EndsOn?.ToDateTime(TimeOnly.MinValue),
            ["period"] = b.Period ?? (b.Frequency == "hours" ? "since_last_run" : b.Frequency == "weekly" ? "previous_7_days" : b.Frequency == "monthly" ? "last_month" : "yesterday"),
            ["branch_id"] = b.BranchId, ["params_json"] = JsonSerializer.Serialize(new Dictionary<string, string>(quick ?? []) { ["lang"] = b.Lang is "ar" ? "ar" : "en" }),
            ["recipients"] = string.Join(",", to), ["format"] = b.Format ?? "pdf",
            ["next_run_utc"] = next,
            ["owner_user"] = a.Username, ["owner_permissions"] = ReportService.Cut(string.Join(",", a.Permissions.Where(p => p.Contains('.')).OrderBy(p => p)), 4000),
            ["owner_branches"] = string.Join(",", a.Branches.OrderBy(x => x)),
        };
    }

    private static async Task<IResult> SchedulesAsync(IDb db, ICurrentUser u, HttpContext http, string? lang, CancellationToken ct)
    {
        var a = Actor(u, http);
        await using var c = await db.OpenAsync(ct);
        var q = db.Query(c).Query("reports.report_schedule").WhereNot("status", "deleted").OrderByDesc("updated_at_utc").Limit(500);
        var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        var l = Lang(lang, http);
        return Results.Ok(rows.Select(r => ScheduleDoc(r, l)));
    }

    private static Task<IResult> ScheduleCreateAsync(ScheduleBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "schedule_create", b.ReportKey, async () =>
        {
            CanSchedule(a);
            var v = await ScheduleValues(b, svc, a, ct);
            var now = DateTime.UtcNow;
            v["status"] = "active"; v["created_by"] = a.Username; v["created_at_utc"] = now; v["updated_by"] = a.Username; v["updated_at_utc"] = now;
            await using var c = await db.OpenAsync(ct);
            var id = await db.Query(c).Query("reports.report_schedule").InsertGetIdAsync<long>(v, cancellationToken: ct);
            svc.Audit(a, "reports.schedule_create", "report_schedule", id.ToString(CultureInfo.InvariantCulture), $"{v["name"]} · {v["frequency"]} · to {v["recipients"]}",
                newValue: JsonSerializer.Serialize(v.Where(kv => kv.Key != "owner_permissions").ToDictionary()));
            return Results.Ok(ScheduleDoc((await ScheduleRow(db, c, id, ct))!, Lang(b.Lang, http)));
        });
    }

    private static Task<IResult> ScheduleUpdateAsync(long id, ScheduleBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "schedule_edit", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await ScheduleRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That schedule does not exist.", "الجدولة غير موجودة.");
            CanChangeSchedule(a, row);
            var v = await ScheduleValues(b, svc, a, ct);
            if ((string)row["status"]! != "active") v["next_run_utc"] = null;
            v["updated_by"] = a.Username; v["updated_at_utc"] = DateTime.UtcNow;
            await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id).UpdateAsync(v, cancellationToken: ct);
            svc.Audit(a, "reports.schedule_edit", "report_schedule", id.ToString(CultureInfo.InvariantCulture), (string)v["name"]!,
                oldValue: JsonSerializer.Serialize(row.Where(kv => kv.Key is not ("owner_permissions" or "next_run_utc" or "last_run_utc")).ToDictionary()),
                newValue: JsonSerializer.Serialize(v.Where(kv => kv.Key is not ("owner_permissions" or "next_run_utc")).ToDictionary()));
            return Results.Ok(ScheduleDoc((await ScheduleRow(db, c, id, ct))!, Lang(b.Lang, http)));
        });
    }

    private static Task<IResult> ScheduleStatusAsync(long id, StatusBody b, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "schedule_status", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            if (b.Status is not ("active" or "paused" or "disabled"))
                throw new ReportProblem("bad_status", "Choose active, paused or disabled.", "اختر نشط أو موقوف مؤقتاً أو معطل.");
            await using var c = await db.OpenAsync(ct);
            var row = await ScheduleRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That schedule does not exist.", "الجدولة غير موجودة.");
            CanChangeSchedule(a, row);
            DateTime? next = b.Status == "active"
                ? ScheduleClock.Next((string)row["frequency"]!, row["every_hours"] as int?, row["run_time"] as string, row["days_of_week"] as string, row["day_of_month"] as int?,
                    (string)row["time_zone"]!, D(row["starts_on"]), D(row["ends_on"]), DateTime.UtcNow)
                : null;
            await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = b.Status, ["next_run_utc"] = next, ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            var action = b.Status switch { "active" => "reports.schedule_resume", "paused" => "reports.schedule_pause", _ => "reports.schedule_disable" };
            svc.Audit(a, action, "report_schedule", id.ToString(CultureInfo.InvariantCulture), (string)row["name"]!, oldValue: (string)row["status"]!, newValue: b.Status);
            return Results.Ok(ScheduleDoc((await ScheduleRow(db, c, id, ct))!, Lang(null, http)));
        });
    }

    private static Task<IResult> ScheduleDeleteAsync(long id, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "schedule_delete", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await ScheduleRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That schedule does not exist.", "الجدولة غير موجودة.");
            CanChangeSchedule(a, row);
            /* Kept as a row so its runs in history still name it. */
            await db.Query(c).Query("reports.report_schedule").Where("schedule_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = "deleted", ["next_run_utc"] = null, ["updated_by"] = a.Username, ["updated_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
            svc.Audit(a, "reports.schedule_delete", "report_schedule", id.ToString(CultureInfo.InvariantCulture), (string)row["name"]!, oldValue: (string)row["status"]!, newValue: "deleted");
            return Results.NoContent();
        });
    }

    private static Task<IResult> ScheduleRunNowAsync(long id, IDb db, ReportService svc, Notifier notifier, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        return Guard(svc, a, "schedule_run", id.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await using var c = await db.OpenAsync(ct);
            var row = await ScheduleRow(db, c, id, ct) ?? throw new ReportProblem("not_found", "That schedule does not exist.", "الجدولة غير موجودة.");
            CanChangeSchedule(a, row);
            var outcome = await ScheduledDelivery.RunAsync(row, a, svc, notifier, db, "manual", ct);
            return Results.Ok(outcome);
        });
    }

/// <summary>The data source behind a generic or saved report (a deleted saved report still has one).</summary>
    private static async Task<DataSource?> SourceOfAsync(IDb db, System.Data.Common.DbConnection c, string kind, string key, CancellationToken ct)
    {
        if (kind == "generic") return GenericReports.Find(key) is { } g ? DataSources.Find(g.Spec.Source) : null;
        if (!long.TryParse(key, out var rid)) return null;
        var source = (await db.Query(c).Query("reports.custom_report").Where("report_id", rid).Select("source").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
        return DataSources.Find(source);
    }

        internal static DateOnly? D(object? v) => v switch { DateTime d => DateOnly.FromDateTime(d), DateOnly d => d, _ => null };

    /* ------------------------------------------------------------------ history and audit */

    /* NQA-24: a ready-made report is named in the reader's language (the stored name is in the language it ran in). */
    private static object? NameIn(IDictionary<string, object?> r, string? lang) =>
        lang is not null && r["report_kind"] as string == "generic" && GenericReports.Find(r["report_key"] as string ?? "") is { } g
            ? (lang == "ar" ? g.Ar : g.En) : r["report_name"];

    private static object RunDoc(IDictionary<string, object?> r) => RunDoc(r, null);

    private static object RunDoc(IDictionary<string, object?> r, string? lang) => new
    {
        id = r["run_id"], reportKind = r["report_kind"], reportKey = r["report_key"], reportName = NameIn(r, lang), scheduleId = r["schedule_id"],
        trigger = r["trigger"], executedBy = r["executed_by"], branchId = r["branch_id"], periodFromUtc = r["period_from_utc"], periodToUtc = r["period_to_utc"],
        startedAtUtc = r["started_at_utc"], durationMs = r["duration_ms"], rowCount = r["row_count"], status = r["status"], error = r["error"], format = r["format"],
        fileName = r["file_name"], hasFile = r.TryGetValue("has_file", out var hf) && hf is true, emailStatus = r["email_status"], emailDetail = r["email_detail"],
    };

    private static readonly string[] RunCols = ["run_id", "report_kind", "report_key", "report_name", "schedule_id", "trigger", "executed_by", "branch_id", "period_from_utc",
        "period_to_utc", "started_at_utc", "duration_ms", "row_count", "status", "error", "format", "file_name", "email_status", "email_detail"];

    private static async Task<IResult> HistoryAsync(IDb db, ReportService svc, ICurrentUser u, HttpContext http, string? kind, string? key, string? status, string? trigger,
        long? scheduleId, DateOnly? from, DateOnly? to, int? page, string? lang, CancellationToken ct)
    {
        var a = Actor(u, http);
        try { ReportService.Require(a, "reports.history"); }
        catch (ReportDenied d) { return Denied(svc, a, d, "history", null); }
        await using var c = await db.OpenAsync(ct);
        var q = db.Query(c).Query("reports.report_run");
        if (kind is "generic" or "custom") q = q.Where("report_kind", kind);
        if (!string.IsNullOrWhiteSpace(key)) q = q.Where("report_key", key);
        if (status is "success" or "failed") q = q.Where("status", status);
        if (trigger is "manual" or "scheduled" or "export" or "print" or "email") q = q.Where("trigger", trigger);
        if (scheduleId is { } sid) q = q.Where("schedule_id", sid);
        if (from is { } f) q = q.Where("started_at_utc", ">=", f.ToDateTime(TimeOnly.MinValue).AddHours(-3));
        if (to is { } t) q = q.Where("started_at_utc", "<", t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddHours(-3));
        /* Branch-limited people see runs for their branches and runs across all branches they could run themselves. */
        if (a.BranchScope is { } scope) q = q.Where(w => w.WhereNull("branch_id").OrWhereIn("branch_id", scope.ToArray()));
        var size = 100;
        var p = Math.Max(1, page ?? 1);
        var total = await q.Clone().CountAsync<long>(cancellationToken: ct);
        var rows = await q.Select(RunCols).SelectRaw("(file_bytes is not null) as has_file").OrderByDesc("run_id").Offset((p - 1) * size).Limit(size).GetAsync(cancellationToken: ct);
        return Results.Ok(new { total, page = p, size, items = rows.Cast<IDictionary<string, object?>>().Select(x => RunDoc(x, Lang(lang, http))) });
    }

    private static async Task<IResult> HistoryOneAsync(long id, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        try { ReportService.Require(a, "reports.history"); }
        catch (ReportDenied d) { return Denied(svc, a, d, "history", id.ToString(CultureInfo.InvariantCulture)); }
        await using var c = await db.OpenAsync(ct);
        var row = (await db.Query(c).Query("reports.report_run").Where("run_id", id).Select(RunCols).Select("params_json").SelectRaw("(file_bytes is not null) as has_file")
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null || (row["branch_id"] is long b && a.BranchScope is { } s && !s.Contains(b)))
            return Results.Json(ApiError.Create("not_found", "That run does not exist.", "هذا التشغيل غير موجود."), statusCode: 404);
        return Results.Ok(new { run = RunDoc(row), @params = row["params_json"] is string pj ? JsonSerializer.Deserialize<JsonElement>(pj) : (JsonElement?)null });
    }

    private static async Task<IResult> HistoryFileAsync(long id, IDb db, ReportService svc, ICurrentUser u, HttpContext http, CancellationToken ct)
    {
        var a = Actor(u, http);
        try { ReportService.Require(a, "reports.history"); ReportService.Require(a, "reports.export"); }
        catch (ReportDenied d) { return Denied(svc, a, d, "history_download", id.ToString(CultureInfo.InvariantCulture)); }
        await using var c = await db.OpenAsync(ct);
        /* A kept file holds the report's data: the person needs the data source's permission too, as when running it. */
        var meta = (await db.Query(c).Query("reports.report_run").Where("run_id", id).Select("report_kind", "report_key").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (meta is not null && await SourceOfAsync(db, c, (string)meta["report_kind"]!, (string)meta["report_key"]!, ct) is { } src && !a.Can(src.Permission))
            return Denied(svc, a, new ReportDenied(src.Permission, $"Reading {src.En} needs the '{src.Permission}' permission.", $"قراءة {src.Ar} تحتاج صلاحية '{src.Permission}'."), "history_download", id.ToString(CultureInfo.InvariantCulture));
        var row = (await db.Query(c).Query("reports.report_run").Where("run_id", id).Select("file_bytes", "file_name", "format", "branch_id", "report_name")
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row?["file_bytes"] is not byte[] bytes || (row["branch_id"] is long b && a.BranchScope is { } s && !s.Contains(b)))
            return Results.Json(ApiError.Create("not_found", "That file is not kept.", "هذا الملف غير محفوظ."), statusCode: 404);
        svc.Audit(a, "reports.download", "report_run", id.ToString(CultureInfo.InvariantCulture), $"{row["report_name"]} · {row["file_name"]}");
        return Results.File(bytes, (row["format"] as string) switch
        {
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "csv" => "text/csv; charset=utf-8", _ => "application/pdf",
        }, row["file_name"] as string);
    }

    private static async Task<IResult> AuditAsync(IDb db, ReportService svc, ICurrentUser u, HttpContext http, string? action, string? result, int? page, CancellationToken ct)
    {
        var a = Actor(u, http);
        try { ReportService.Require(a, "reports.audit"); }
        catch (ReportDenied d) { return Denied(svc, a, d, "audit", null); }
        await using var c = await db.OpenAsync(ct);
        /* The module's own events (reports.*), not the generic request log for /api/reports. */
        var q = db.Query(c).Query("audit.audit_entry").Where("module", "reports").WhereStarts("action", "reports.");
        if (!string.IsNullOrWhiteSpace(action)) q = q.Where("action", action);
        if (!string.IsNullOrWhiteSpace(result)) q = q.Where("result", result);
        var p = Math.Max(1, page ?? 1);
        var rows = await q.Select("audit_id", "occurred_at_utc", "username", "action", "entity_type", "entity_id", "branch_id", "details", "result", "status_code", "old_value", "new_value")
            .OrderByDesc("audit_id").Offset((p - 1) * 100).Limit(100).GetAsync(cancellationToken: ct);
        return Results.Ok(new { page = p, items = rows });
    }
}
