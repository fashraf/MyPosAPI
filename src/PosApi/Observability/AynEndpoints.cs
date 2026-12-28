using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Features.SuperAdmin;
using PosApi.Features.Zatca;
using PosApi.Tenancy;
using SqlKata.Execution;
using static PosApi.Observability.ObservabilityEndpoints;

namespace PosApi.Observability;

/// <summary>
/// Ayn, round 3: server load, today / yesterday / last-week trends, failures in depth, order and printing speed,
/// sessions, admin accounts, ZATCA per client, revenue and payments, and one search across everything.
/// Every figure is read from the control database or the clients' own databases.
/// </summary>
public static class AynEndpoints
{
    public sealed record UserStatusBody(bool Active, string? Reason);
    public sealed record AdminBody(string Username, string Name, string Email, string? Role, string? ExpiresOn, string? Mobile, string? SignIn = null);
    public sealed record AdminExpiryBody(string? ExpiresOn);
    public sealed record PaymentBody(long ClientId, long AmountH, string? Method, string? Reference, string? Period, string? Note, string? PaidOn);

    public static void MapAynEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdminEndpoints.Role));

        g.MapGet("/server", ServerAsync);
        g.MapGet("/trends", TrendsAsync);
        g.MapGet("/clients/{id:long}/failures", FailuresAsync);
        g.MapGet("/orders/speed", (ControlStore c, IDb db, int? days, long? clientId, CancellationToken ct) => OrderSpeedAsync(c, db, days, clientId, ct));
        g.MapGet("/clients/{id:long}/orders/speed", (long id, ControlStore c, IDb db, int? days, CancellationToken ct) => OrderSpeedAsync(c, db, days, id, ct));
        g.MapGet("/clients/{id:long}/orders/{invoiceNo:long}/calls", (long id, long invoiceNo, ControlStore c, IDb db, CancellationToken ct) => OrderCallsAsync(c, db, id, invoiceNo, ct));
        g.MapGet("/sessions", SessionsAsync);
        g.MapPost("/clients/{id:long}/users/{userId:long}/status", UserStatusAsync);
        g.MapPost("/clients/{id:long}/users/{userId:long}/sign-in", UserSignInAsync);
        g.MapGet("/clients/{id:long}/data-counts", DataCountsAsync);
        g.MapPost("/clients/{id:long}/clear-data", ClearDataAsync);
        g.MapGet("/zatca/clients", ZatcaFleetAsync);
        /* ZATCA for a client, from Ayn: the same handlers the business uses, run inside that client's database. */
        g.MapGet("/clients/{id:long}/zatca", (long id, ControlStore c, IDb db, ZatcaService z, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.OverviewAsync(db, z, ct)));
        g.MapPut("/clients/{id:long}/zatca/profile", (long id, ZatcaEndpoints.ProfileBody b, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.SaveProfileAsync(b, db, z, $"Ayn: {u.Username}", ct)));
        g.MapPut("/clients/{id:long}/zatca/units/{branchId:long}", (long id, long branchId, ZatcaEndpoints.UnitBody b, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.SaveUnitAsync(branchId, b, db, z, $"Ayn: {u.Username}", ct)));
        g.MapPost("/clients/{id:long}/zatca/units/{branchId:long}/connect", (long id, long branchId, ZatcaEndpoints.ConnectBody b, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.ConnectAsync(branchId, b, db, z, $"Ayn: {u.Username}", ct)));
        g.MapPost("/clients/{id:long}/zatca/units/{branchId:long}/test", (long id, long branchId, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.TestAsync(branchId, db, z, $"Ayn: {u.Username}", ct)));
        g.MapPost("/clients/{id:long}/zatca/units/{branchId:long}/reset", (long id, long branchId, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.ResetAsync(branchId, db, z, $"Ayn: {u.Username}", ct)));
        g.MapGet("/clients/{id:long}/zatca/documents", (long id, ControlStore c, IDb db, long? branchId, string? status, string? search, DateOnly? from, DateOnly? to, int? page, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.DocumentsAsync(db, branchId, status, search, from, to, page, ct)));
        g.MapGet("/clients/{id:long}/zatca/documents/{docId:long}", (long id, long docId, ControlStore c, IDb db, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.DocumentAsync(docId, db, ct)));
        g.MapPost("/clients/{id:long}/zatca/documents/{docId:long}/send", (long id, long docId, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.SendAsync(docId, db, z, $"Ayn: {u.Username}", ct)));
        g.MapPost("/clients/{id:long}/zatca/documents/send-all", (long id, ZatcaEndpoints.SendAllBody b, ControlStore c, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.SendAllAsync(b, db, z, $"Ayn: {u.Username}", ct)));
        g.MapGet("/clients/{id:long}/zatca/logs", (long id, ControlStore c, IDb db, long? branchId, long? docId, string? outcome, string? action, string? search, int? page, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.LogsAsync(db, branchId, docId, outcome, action, search, page, ct)));
        g.MapGet("/clients/{id:long}/zatca/logs/{logId:long}", (long id, long logId, ControlStore c, IDb db, CancellationToken ct) =>
            InClientAsync(c, db, id, ct, (_, _) => ZatcaEndpoints.LogAsync(logId, db, ct)));
        g.MapGet("/clients/{id:long}/zatca/invoices", ZatcaInvoicesAsync);
        g.MapGet("/revenue", RevenueAsync);
        g.MapGet("/revenue/payments", PaymentsAsync);
        g.MapPost("/revenue/payments", RecordPaymentAsync);
        g.MapGet("/platform/devices", DevicesAsync);
        g.MapGet("/support/issues", IssuesAsync);
        g.MapGet("/find", FindAsync);
        g.MapGet("/pulse", PulseAsync);
        g.MapGet("/server/details", (ServerInfo info, CancellationToken ct) => info.ReadAsync(ct));
        g.MapGet("/today", TodayAsync);
        g.MapGet("/devices/health", (ControlStore c, long? clientId, int? days, CancellationToken ct) => PosApi.Features.Devices.DeviceHealthEndpoints.ListAsync(c, clientId, days, ct));
        g.MapPost("/devices/{clientId:long}/{deviceId}/ping", (long clientId, string deviceId, ControlStore c, CancellationToken ct) => PosApi.Features.Devices.DeviceHealthEndpoints.PingAsync(clientId, deviceId, c, ct));
        /* Sliding sign-in: Ayn renews its token every few minutes while open, so nobody is signed out mid-work. */
        g.MapPost("/auth/renew", (ICurrentUser user, IJwtTokenService tokens, IConfiguration config) =>
        {
            var pair = tokens.Issue(user.UserId, user.Username, SuperAdminEndpoints.Role, ["sa.all"], [], SuperAdminEndpoints.AdminTokenLife(config));
            return Results.Ok(new { accessToken = pair.AccessToken, expiresAtUtc = pair.AccessExpiresAtUtc });
        });
        g.MapGet("/admins", AdminsAsync);
        g.MapPost("/admins", CreateAdminAsync);
        g.MapPost("/admins/{adminId:long}/status", AdminStatusAsync);
        g.MapPost("/admins/{adminId:long}/expiry", AdminExpiryAsync);
        g.MapPost("/admins/{adminId:long}/reset-2fa", AdminResetTwoFactorAsync);
        g.MapPut("/admins/{adminId:long}", AdminEditAsync);
        g.MapPost("/admins/{adminId:long}/make-owner", AdminMakeOwnerAsync);
        g.MapGet("/emails/check", async (string? email, ControlStore c, IDb db, CancellationToken ct) =>
        {
            var hit = await EmailInUseAsync(c, db, email, ct);
            return Results.Ok(new { email, inUse = hit is not null, where = hit });
        });
        g.MapGet("/clients/{id:long}/logo", ClientLogoAsync);
        g.MapGet("/checkup", CheckupAsync);
        g.MapGet("/messages", NotificationLogAsync);
        /* Ayn → Settings → Client notifications: one choice for every client of which actions send an SMS. */
        g.MapGet("/settings/notifications", async (PosApi.Features.Notifications.MessagingStore m, CancellationToken ct) =>
            Results.Ok(new { smsEvents = await m.PlatformSmsEventsAsync(ct), all = PosApi.Features.Notifications.SmsEvents.All, defaults = PosApi.Features.Notifications.SmsEvents.Defaults }));
        g.MapPut("/settings/notifications", async (SmsEventsBody b, PosApi.Features.Notifications.MessagingStore m, ICurrentUser u, CancellationToken ct) =>
        {
            await m.SavePlatformSmsEventsAsync(b.SmsEvents ?? [], u.Username, ct);
            return Results.Ok(new { smsEvents = await m.PlatformSmsEventsAsync(ct) });
        });
        /* Emails and SMS sent for the platform itself (sign-up codes, welcome, reports, tests). */
        g.MapGet("/messages/platform", async (ControlStore control, string? status, string? channel, int? days, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c).Query("control.message_log").Where("created_at_utc", ">=", DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 90)))
                .OrderByDesc("message_id").Limit(500);
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where("status", status);
            if (!string.IsNullOrWhiteSpace(channel)) q = q.Where("channel", channel);
            var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(r => new
            {
                id = Convert.ToInt64(r["message_id"], System.Globalization.CultureInfo.InvariantCulture), channel = r["channel"], @event = r["event"], to = r["recipient"],
                subject = r["subject"], status = r["status"], provider = r["provider"], error = r["error"], reference = r["reference"],
                ms = r["duration_ms"], at = r["created_at_utc"] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : (DateTime?)null,
            }).ToList();
            return Results.Ok(new { items = rows });
        });
        g.MapGet("/messaging/default", async (PosApi.Features.Notifications.MessagingStore m, CancellationToken ct) => Results.Ok(await m.GetAsync(0, ct) ?? new PosApi.Features.Notifications.MessagingProfile { UseDefault = false }));
        g.MapPut("/messaging/default", (PosApi.Features.Notifications.MessagingProfile body, PosApi.Features.Notifications.MessagingStore m, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct) => SaveMessagingAsync(0, body, m, control, user, http, ct));
        g.MapPost("/messaging/default/test", (PosApi.Features.Notifications.TestBody body, HttpContext http, CancellationToken ct) => MessagingTestAsync(null, body, http, ct));
        g.MapGet("/clients/{id:long}/messaging", async (long id, PosApi.Features.Notifications.MessagingStore m, CancellationToken ct) =>
            Results.Ok(new { profile = await m.GetAsync(id, ct) ?? new PosApi.Features.Notifications.MessagingProfile(), hasDefault = await m.GetAsync(0, ct) is not null }));
        g.MapPut("/clients/{id:long}/messaging", (long id, PosApi.Features.Notifications.MessagingProfile body, PosApi.Features.Notifications.MessagingStore m, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct) => SaveMessagingAsync(id, body, m, control, user, http, ct));
        g.MapPost("/clients/{id:long}/messaging/test", async (long id, PosApi.Features.Notifications.TestBody body, ControlStore control, HttpContext http, CancellationToken ct) =>
        {
            var client = (await ClientsAsync(control, id, ct)).FirstOrDefault();
            return client is null ? Results.NotFound() : await MessagingTestAsync(client.Tenant, body, http, ct);
        });
        g.MapGet("/calendar", CalendarAsync);
    }

    private static string Id(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static long L(object? v) => v is null ? 0 : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    internal static IResult Fail(int status, string code, string en) => Results.Json(new { code, message = en, messageEn = en }, statusCode: status);

    /// <summary>Runs one action inside one client's database (TenantContext set for its duration).</summary>
    internal static async Task<IResult> InClientAsync(ControlStore control, IDb db, long id, CancellationToken ct, Func<ClientRef, DbConnection?, Task<IResult>> work)
    {
        var client = (await ClientsAsync(control, id, ct)).FirstOrDefault();
        if (client is null) return Fail(404, "not_found", "That client does not exist or is not set up yet.");
        TenantContext.Current = client.Tenant;
        try { return await work(client, null); }
        catch (Exception ex) { return Fail(502, "client_unreachable", $"Could not work in this client's database: {ex.Message}"); }
        finally { TenantContext.Current = null; }
    }

    /* ══════════════════════════════════════ server load ══ */

    private static async Task<IResult> ServerAsync(ServerSampler sampler, ControlStore control, CancellationToken ct)
    {
        var now = await sampler.ReadAsync(ct);
        await using var c = await control.OpenAsync(ct);
        var since = DateTime.UtcNow.Date.AddDays(-8);
        var samples = (await control.Query(c).Query("control.server_sample").Where("at_utc", ">=", since).OrderBy("at_utc").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        double D(object? v) => Convert.ToDouble(v, CultureInfo.InvariantCulture);
        object Day(DateTime day) => Enumerable.Range(0, 24).Select(h =>
        {
            var inHour = samples.Where(s => Dt(s["at_utc"]) is DateTime t && t >= day.AddHours(h) && t < day.AddHours(h + 1)).ToList();
            return new
            {
                hour = $"{h:00}:00",
                cpu = inHour.Count == 0 ? (double?)null : Math.Round(inHour.Average(s => D(s["cpu_pct"])), 1),
                memory = inHour.Count == 0 ? (double?)null : Math.Round(inHour.Average(s => D(s["memory_pct"])), 1),
                requests = inHour.Sum(s => Convert.ToInt32(s["requests"])),
                errors = inHour.Sum(s => Convert.ToInt32(s["errors"])),
                connections = inHour.Count == 0 ? (int?)null : (int)Math.Round(inHour.Average(s => Convert.ToInt32(s["db_connections"]))),
            };
        }).ToList();
        var today = DateTime.UtcNow.Date;
        object Summary(DateTime day)
        {
            var list = samples.Where(s => Dt(s["at_utc"]) is DateTime t && t >= day && t < day.AddDays(1)).ToList();
            return new
            {
                cpuAvg = list.Count == 0 ? (double?)null : Math.Round(list.Average(s => D(s["cpu_pct"])), 1),
                cpuMax = list.Count == 0 ? (double?)null : Math.Round(list.Max(s => D(s["cpu_pct"])), 1),
                memoryAvg = list.Count == 0 ? (double?)null : Math.Round(list.Average(s => D(s["memory_pct"])), 1),
                requests = list.Sum(s => Convert.ToInt32(s["requests"])), errors = list.Sum(s => Convert.ToInt32(s["errors"])),
                samples = list.Count,
            };
        }
        return Results.Ok(new
        {
            now = new
            {
                cpuPct = now.CpuPct, memoryPct = now.MemoryPct, memoryUsedBytes = now.MemoryUsedBytes, memoryTotalBytes = now.MemoryTotalBytes,
                processMb = now.ProcessMb, diskFreePct = now.DiskFreePct, diskFreeBytes = now.DiskFreeBytes, diskTotalBytes = now.DiskTotalBytes,
                dbConnections = now.DbConnections, threads = now.Threads, threadPoolBusy = now.ThreadPoolBusy, cores = Environment.ProcessorCount,
                machine = Environment.MachineName, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, at = now.AtUtc,
            },
            hourly = new { today = Day(today), yesterday = Day(today.AddDays(-1)), lastWeek = Day(today.AddDays(-7)) },
            summary = new { today = Summary(today), yesterday = Summary(today.AddDays(-1)), lastWeek = Summary(today.AddDays(-7)) },
            sampledSince = samples.Count == 0 ? (DateTime?)null : Dt(samples[0]["at_utc"]),
        });
    }

    /* ══════════════════════════════════════ trends: today vs yesterday vs last week ══ */

    private static async Task<IResult> TrendsAsync(ControlStore control, IDb db, long? clientId, int? days, CancellationToken ct)
    {
        var n = Math.Clamp(days ?? 30, 7, 90);
        var since = DateTime.UtcNow.Date.AddDays(-Math.Max(n, 8));
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, clientId, ct), async (cl, conn) => new
        {
            sales = await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", since).Select("sold_at_utc", "status", "total_h", "voided_at_utc").Limit(200000), ct),
            logins = await LoginRows(db, conn, since, 100000, ct),
            fails = await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", since).Where("status_code", ">=", 400)
                .Select("status_code", "occurred_at_utc").Limit(100000), ct),
        }, ct);
        await using var c = await control.OpenAsync(ct);
        var errorRows = (await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where("last_at_utc", ">=", since).Select("tenant_id", "first_at_utc", "occurrences").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Where(e => clientId is null || L(e["tenant_id"]) == clientId).ToList();

        var events = new Dictionary<string, List<(DateTime At, long Value)>>
        {
            ["orders"] = ok.SelectMany(x => x.Value.sales.Where(s => (string)s["status"]! != "voided").Select(s => (Dt(s["sold_at_utc"])!.Value, 1L))).ToList(),
            ["sales"] = ok.SelectMany(x => x.Value.sales.Where(s => (string)s["status"]! != "voided").Select(s => (Dt(s["sold_at_utc"])!.Value, L(s["total_h"])))).ToList(),
            ["voids"] = ok.SelectMany(x => x.Value.sales.Where(s => (string)s["status"]! == "voided").Select(s => ((Dt(s["voided_at_utc"]) ?? Dt(s["sold_at_utc"]))!.Value, 1L))).ToList(),
            ["logins"] = ok.SelectMany(x => x.Value.logins.Where(l => (bool)l["succeeded"]!).Select(l => (Dt(l["attempted_at_utc"])!.Value, 1L))).ToList(),
            ["failedLogins"] = ok.SelectMany(x => x.Value.logins.Where(l => !(bool)l["succeeded"]!).Select(l => (Dt(l["attempted_at_utc"])!.Value, 1L))).ToList(),
            ["apiFailures"] = ok.SelectMany(x => x.Value.fails.Select(f => (Dt(f["occurred_at_utc"])!.Value, 1L))).ToList(),
            ["errors"] = errorRows.Select(e => (Dt(e["first_at_utc"])!.Value, (long)Convert.ToInt32(e["occurrences"]))).ToList(),
        };
        var today = DateTime.UtcNow.Date;
        object Metric(List<(DateTime At, long Value)> list)
        {
            long[] Hours(DateTime day) => Enumerable.Range(0, 24).Select(h => list.Where(x => x.At >= day.AddHours(h) && x.At < day.AddHours(h + 1)).Sum(x => x.Value)).ToArray();
            var nowHour = DateTime.UtcNow.Hour;
            long Upto(DateTime day) => list.Where(x => x.At >= day && x.At < day.AddHours(nowHour + 1)).Sum(x => x.Value);
            return new
            {
                today = list.Where(x => x.At >= today).Sum(x => x.Value),
                yesterday = list.Where(x => x.At >= today.AddDays(-1) && x.At < today).Sum(x => x.Value),
                lastWeek = list.Where(x => x.At >= today.AddDays(-7) && x.At < today.AddDays(-6)).Sum(x => x.Value),
                /* Same time of day, so a morning is not compared with a whole day. */
                yesterdaySoFar = Upto(today.AddDays(-1)), lastWeekSoFar = Upto(today.AddDays(-7)),
                thisWeek = list.Where(x => x.At >= today.AddDays(-6)).Sum(x => x.Value),
                previousWeek = list.Where(x => x.At >= today.AddDays(-13) && x.At < today.AddDays(-6)).Sum(x => x.Value),
                hourly = new { today = Hours(today), yesterday = Hours(today.AddDays(-1)), lastWeek = Hours(today.AddDays(-7)) },
                daily = Enumerable.Range(0, n).Select(i => today.AddDays(-(n - 1 - i))).Select(d => new
                {
                    date = d.ToString("yyyy-MM-dd"), label = d.ToString("dd MMM", CultureInfo.InvariantCulture),
                    value = list.Where(x => x.At >= d && x.At < d.AddDays(1)).Sum(x => x.Value),
                }).ToList(),
            };
        }
        return Results.Ok(new
        {
            metrics = events.ToDictionary(kv => kv.Key, kv => Metric(kv.Value)),
            perClient = ok.Select(x => new
            {
                id = Id(x.Client.Id), name = x.Client.Name,
                ordersToday = x.Value.sales.Count(s => (string)s["status"]! != "voided" && Dt(s["sold_at_utc"]) >= today),
                ordersYesterday = x.Value.sales.Count(s => (string)s["status"]! != "voided" && Dt(s["sold_at_utc"]) >= today.AddDays(-1) && Dt(s["sold_at_utc"]) < today),
                voidsToday = x.Value.sales.Count(s => (string)s["status"]! == "voided" && (Dt(s["voided_at_utc"]) ?? Dt(s["sold_at_utc"])) >= today),
                loginsToday = x.Value.logins.Count(l => (bool)l["succeeded"]! && Dt(l["attempted_at_utc"]) >= today),
                failuresToday = x.Value.fails.Count(f => Dt(f["occurred_at_utc"]) >= today),
            }).OrderByDescending(x => x.ordersToday).ToList(),
            unreachable = failed,
        });
    }

    /* ══════════════════════════════════════ failures in depth ══ */

    private static async Task<IResult> FailuresAsync(long id, ControlStore control, IDb db, int? days, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 90));
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, id, ct), async (cl, conn) =>
        {
            var fails = await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", since).Where("status_code", ">=", 400)
                .OrderByDesc("occurred_at_utc").Limit(20000), ct);
            var entries = await Rows(db, conn, f => f.Query("audit.audit_entry").Where("occurred_at_utc", ">=", since).Where("result", "<>", "success")
                .Select("correlation_id", "action", "module", "entity_type", "entity_id", "error_message", "details").Limit(20000), ct);
            var voids = await Rows(db, conn, f => f.Query("sales.sale").Where("status", "voided").Where("sold_at_utc", ">=", since)
                .Select("invoice_no", "order_no", "total_h", "cashier_name", "void_reason", "voided_by", "voided_at_utc", "sold_at_utc").OrderByDesc("voided_at_utc").Limit(2000), ct);
            /* The queries of the most recent occurrence of each failure, to show what ran. */
            var latest = fails.GroupBy(r => Key(r)).Select(gr => (string)gr.First()["correlation_id"]!).ToArray();
            var queries = latest.Length == 0 ? [] : await Rows(db, conn, f => f.Query("audit.query_timing").WhereIn("correlation_id", latest)
                .Select("correlation_id", "seq", "command_text", "duration_ms", "rows_affected").OrderBy("correlation_id").OrderBy("seq"), ct);
            return new { fails, entries, voids, queries };
        }, ct);
        if (ok.Count == 0) return Results.Ok(new { groups = Array.Empty<object>(), voids = Array.Empty<object>(), unreachable = failed });
        var v = ok[0].Value;
        var entryByCorrelation = v.entries.Where(e => e["correlation_id"] is string).GroupBy(e => (string)e["correlation_id"]!).ToDictionary(g => g.Key, g => g.First());
        var queriesByCorrelation = v.queries.GroupBy(q => (string)q["correlation_id"]!).ToDictionary(g => g.Key, g => g.ToList());
        var groups = v.fails.GroupBy(Key).Select(gr =>
        {
            var list = gr.ToList();
            var last = list[0];
            var corr = (string)last["correlation_id"]!;
            var entry = entryByCorrelation.GetValueOrDefault(corr);
            var times = list.Select(r => Dt(r["occurred_at_utc"])!.Value).OrderBy(t => t).ToList();
            var spanHours = Math.Max(1, (times[^1] - times[0]).TotalHours);
            var pages = list.Select(r => r["current_page"] as string).Where(p => !string.IsNullOrEmpty(p)).GroupBy(p => p!).Select(p => new { page = p.Key, times = p.Count() }).OrderByDescending(p => p.times).ToList();
            var status = Convert.ToInt32(last["status_code"]);
            return new
            {
                key = gr.Key, method = (string)last["http_method"]!, api = Route((string)last["api_path"]!), status,
                kind = status >= 500 ? "server" : status == 401 || status == 403 ? "refused" : status == 404 ? "not_found" : status == 409 ? "conflict" : "invalid",
                why = (last["error_message"] as string) ?? (entry?["error_message"] as string) ?? Explain(status),
                occurrences = list.Count, users = list.Select(r => r["username"] as string).Where(u => u is not null).Distinct().Count(),
                pagesAffected = pages.Count, pages,
                firstAt = times[0], lastAt = times[^1], perDay = Math.Round(list.Count / Math.Max(1, (DateTime.UtcNow - since).TotalDays), 1),
                perHourWhenHappening = Math.Round(list.Count / spanHours, 1),
                avgMs = Math.Round(list.Average(r => Convert.ToInt32(r["total_ms"]))), maxMs = list.Max(r => Convert.ToInt32(r["total_ms"])),
                avgDbMs = Math.Round(list.Average(r => Convert.ToInt32(r["database_ms"]))),
                byHour = Enumerable.Range(0, 24).Select(h => list.Count(r => Dt(r["occurred_at_utc"])!.Value.AddHours(3).Hour == h)).ToArray(),
                scenario = new
                {
                    user = last["username"] as string, page = last["current_page"] as string, previousPage = last["previous_page"] as string,
                    action = entry?["action"] as string, module = entry?["module"] as string,
                    on = entry is null ? null : string.Join(" #", new[] { entry["entity_type"] as string, entry["entity_id"] as string }.Where(x => !string.IsNullOrEmpty(x))),
                    detail = entry?["details"] as string, at = Dt(last["occurred_at_utc"]), requestId = corr, path = last["api_path"] as string,
                },
                queries = queriesByCorrelation.GetValueOrDefault(corr, []).Select(q => new
                {
                    seq = Convert.ToInt32(q["seq"]), sql = Sql((string)q["command_text"]!), ms = Math.Round(Convert.ToDouble(q["duration_ms"], CultureInfo.InvariantCulture), 1),
                    rows = Convert.ToInt32(q["rows_affected"]),
                }),
                recent = list.Take(15).Select(r => new
                {
                    at = Dt(r["occurred_at_utc"]), user = r["username"] as string, page = r["current_page"] as string, ms = Convert.ToInt32(r["total_ms"]),
                    error = r["error_message"] as string, requestId = r["correlation_id"] as string,
                }),
            };
        }).OrderByDescending(gr => gr.occurrences).ToList();
        var voids = v.voids.Select(s => new
        {
            invoiceNo = L(s["invoice_no"]), orderNo = s["order_no"] is null ? (int?)null : Convert.ToInt32(s["order_no"]), totalH = L(s["total_h"]),
            cashier = s["cashier_name"] as string, reason = (s["void_reason"] as string) ?? "No reason given", by = s["voided_by"] as string,
            soldAt = Dt(s["sold_at_utc"]), voidedAt = Dt(s["voided_at_utc"]),
            minutesAfterSale = Dt(s["voided_at_utc"]) is DateTime va && Dt(s["sold_at_utc"]) is DateTime sa ? Math.Round((va - sa).TotalMinutes, 1) : (double?)null,
        }).ToList();
        return Results.Ok(new
        {
            groups, voids,
            voidReasons = voids.GroupBy(x => x.reason).Select(gr => new { reason = gr.Key, times = gr.Count(), totalH = gr.Sum(x => x.totalH) }).OrderByDescending(x => x.times),
            voidsBy = voids.GroupBy(x => x.by ?? x.cashier ?? "—").Select(gr => new { who = gr.Key, times = gr.Count(), totalH = gr.Sum(x => x.totalH) }).OrderByDescending(x => x.times),
            totals = new { failures = groups.Sum(x => x.occurrences), distinct = groups.Count, voids = voids.Count, voidsH = voids.Sum(x => x.totalH) },
            unreachable = failed,
        });

        static string Key(IDictionary<string, object?> r) => $"{r["http_method"]} {Route((string)r["api_path"]!)} {r["status_code"]} {((r["error_message"] as string) ?? "").Split('\n')[0]}";
        static string Explain(int s) => s switch
        {
            400 => "The request was not valid (a required value was missing or wrong).",
            401 => "Not signed in, or the sign-in expired.",
            403 => "Signed in, but this user's role does not allow it.",
            404 => "What was asked for does not exist (deleted, or a wrong number).",
            409 => "A conflict: the record changed or already exists.",
            422 => "The values were refused by a business rule.",
            429 => "Too many requests in a short time (rate limit).",
            >= 500 => "The server failed while handling it — see the Errors page for the technical detail.",
            _ => $"Answered {s}.",
        };
    }

    /* ══════════════════════════════════════ order and printing speed ══ */

    /// <summary>The client's devices as last reported (names and versions), from the control database.</summary>
    private static async Task<List<IDictionary<string, object?>>> DevicesOf(ControlStore control, long tenantId, CancellationToken ct)
    {
        try
        {
            await using var c = await control.OpenAsync(ct);
            return (await control.Query(c).Query("control.device_health").Where("tenant_id", tenantId).Select("device_id", "device_name", "app_version", "web_version")
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        }
        catch (Exception) { return []; }
    }

    private static async Task<IResult> OrderSpeedAsync(ControlStore control, IDb db, int? days, long? clientId, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 1, 1, 30));
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, clientId, ct), async (cl, conn) => new
        {
            sales = await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", since).Where("status", "<>", "voided")
                .Select("sale_id", "invoice_no", "order_no", "order_type", "cashier_name", "total_h", "item_count", "sold_at_utc", "document_json").OrderBy("sold_at_utc").Limit(20000), ct),
            /* What was ordered (for the nested rows). */
            lines = await Rows(db, conn, f => f.Query("sales.sale_line as l").Join("sales.sale as s", "s.sale_id", "l.sale_id").Where("s.sold_at_utc", ">=", since).Where("s.status", "<>", "voided")
                .Select("l.sale_id", "l.line_no", "l.name_en", "l.name_ar", "l.quantity", "l.line_total_h", "l.options_text").OrderBy("l.sale_id", "l.line_no").Limit(100000), ct),
            events = await EventRows(db, conn, since.AddMinutes(-5), ct),
            devices = await DevicesOf(control, cl.Id, ct),
            tickets = await Rows(db, conn, f => f.Query("sales.kitchen_ticket").Where("created_at_utc", ">=", since.AddMinutes(-5)).Select("invoice_no", "document_json", "created_at_utc").Limit(20000), ct),
        }, ct);
        static DateTime? Parse(JsonNode? n, string key) => n?[key]?.ToString() is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        static double? Sec(DateTime? a, DateTime? b) => a is null || b is null ? null : Math.Round((b.Value - a.Value).TotalSeconds, 1);
        var orders = ok.SelectMany(x =>
        {
            var ev = x.Value.events.GroupBy(e => L(e["invoice_no"])).ToDictionary(gr => gr.Key, gr => gr.ToList());
            var tk = x.Value.tickets.GroupBy(t => L(t["invoice_no"])).ToDictionary(gr => gr.Key, gr => gr.First());
            var ln = x.Value.lines.GroupBy(l => L(l["sale_id"])).ToDictionary(gr => gr.Key, gr => gr.Select(l => new
            {
                name = (l["name_en"] as string) ?? (l["name_ar"] as string), qty = Convert.ToDouble(l["quantity"] ?? 0, CultureInfo.InvariantCulture),
                totalH = L(l["line_total_h"]), options = l["options_text"] as string,
            }).ToList());
            var names = x.Value.devices.ToDictionary(d => (string)d["device_id"]!, d => d);
            DateTime? prev = null;
            return x.Value.sales.Select(s =>
            {
                var inv = L(s["invoice_no"]);
                var placed = Dt(s["sold_at_utc"])!.Value;
                var e = ev.GetValueOrDefault(inv, []);
                JsonNode? doc = null;
                if (tk.TryGetValue(inv, out var t) && t["document_json"] is string j) { try { doc = JsonNode.Parse(j); } catch (JsonException) { } }
                var kitchenSent = Parse(doc, "createdAt") ?? (tk.TryGetValue(inv, out var t2) ? Dt(t2["created_at_utc"]) : null);
                var receipt = e.Where(z => (string)z["kind"]! == "print_receipt" && z.Field("ok") is not false).Select(z => Dt(z["at_utc"])).Min();
                var kitchenPrint = e.Where(z => (string)z["kind"]! == "print_kitchen" && z.Field("ok") is not false).Select(z => Dt(z["at_utc"])).Min();
                var started = Parse(doc, "startedAt"); var ready = Parse(doc, "readyAt"); var collected = Parse(doc, "collectedAt");
                var gap = Sec(prev, placed); prev = placed;
                var src = PosApi.Features.SuperAdmin.ConsoleEndpoints.SourceOf(s);
                var deviceId = src?["deviceId"]?.ToString();
                var dev = deviceId is null ? null : names.GetValueOrDefault(deviceId);
                var printEvents = e.Where(z => ((string)z["kind"]!).StartsWith("print_", StringComparison.Ordinal) || (string)z["kind"]! == "drawer_open")
                    .Select(z => DeviceEvent(z)).OrderBy(z => z.at).ToList();
                var receiptTries = printEvents.Where(z => z.kind == "Receipt").ToList();
                var receiptOk = receiptTries.FirstOrDefault(z => z.ok);
                var receiptLast = receiptOk ?? receiptTries.LastOrDefault();
                var drawer = printEvents.Where(z => z.kind == "Drawer").ToList();
                var drawerShown = drawer.FirstOrDefault(z => z.ok) ?? drawer.LastOrDefault();
                return new
                {
                    clientId = Id(x.Client.Id), client = x.Client.Name, invoiceNo = inv, orderNo = s["order_no"] is null ? (int?)null : Convert.ToInt32(s["order_no"]),
                    type = s["order_type"] as string, cashier = s["cashier_name"] as string, totalH = L(s["total_h"]),
                    items = Convert.ToDouble(s["item_count"] ?? 0, CultureInfo.InvariantCulture),
                    placedAt = placed, receiptPrintedAt = receipt, kitchenPrintedAt = kitchenPrint, kitchenSentAt = kitchenSent, startedAt = started, readyAt = ready, collectedAt = collected,
                    secondsSincePrevious = gap,
                    toReceiptPrint = Sec(placed, receipt), toKitchenPrint = Sec(placed, kitchenPrint), toKitchen = Sec(placed, kitchenSent),
                    waitBeforeStart = Sec(kitchenSent, started), prepare = Sec(started, ready), readyToCollected = Sec(ready, collected), total = Sec(placed, collected ?? ready),
                    prints = printEvents.Count,
                    /* Nested detail: what, who, from which device, printed or not. */
                    lines = ln.GetValueOrDefault(L(s["sale_id"])) ?? [],
                    channel = src?["channel"]?.ToString() ?? "web", deviceId,
                    device = (dev?["device_name"] as string) ?? (deviceId is null ? null : "Device " + deviceId[..Math.Min(6, deviceId.Length)]),
                    appVersion = (dev?["app_version"] as string) ?? (dev?["web_version"] as string),
                    printed = receiptOk is not null || printEvents.Any(z => z.kind != "Drawer" && z.ok), printLog = printEvents,
                    /* The receipt: how long the till took (tap → paper), each step, and why it was slow or failed. */
                    receipt = receiptLast is null ? null : new
                    {
                        receiptLast.ok, receiptLast.ms, receiptLast.steps, receiptLast.error, receiptLast.errorCode, receiptLast.via, receiptLast.printer,
                        tries = receiptTries.Count, failedTries = receiptTries.Count(z => !z.ok), why = Why(receiptLast),
                    },
                    /* The cash drawer for this order: opened or not, how long it took. */
                    drawer = drawerShown is null ? null : new
                    {
                        drawerShown.ok, drawerShown.ms, drawerShown.error, drawerShown.errorCode, drawerShown.via, drawerShown.at,
                        afterPlaced = Sec(placed, drawerShown.at), tries = drawer.Count,
                    },
                    paidCash = s["document_json"] is string dj && dj.Contains("\"cash\"", StringComparison.Ordinal),
                };
            });
        }).OrderByDescending(o => o.placedAt).ToList();
        static object Stat(IEnumerable<double?> values)
        {
            var v = values.Where(x => x is >= 0).Select(x => x!.Value).OrderBy(x => x).ToList();
            return new { count = v.Count, avg = v.Count == 0 ? (double?)null : Math.Round(v.Average(), 1), median = v.Count == 0 ? (double?)null : v[v.Count / 2], p90 = v.Count == 0 ? (double?)null : Pct(v, 0.9), max = v.Count == 0 ? (double?)null : v[^1] };
        }
        var hours = Math.Max(1, (DateTime.UtcNow - since).TotalHours);
        return Results.Ok(new
        {
            orders = orders.Count, perHour = Math.Round(orders.Count / hours, 1),
            busiestHour = orders.GroupBy(o => o.placedAt.AddHours(3).ToString("yyyy-MM-dd HH:00")).Select(gr => new { hour = gr.Key, orders = gr.Count() }).OrderByDescending(x => x.orders).FirstOrDefault(),
            stages = new
            {
                betweenOrders = Stat(orders.Select(o => o.secondsSincePrevious)),
                toReceiptPrint = Stat(orders.Select(o => o.toReceiptPrint)), toKitchenPrint = Stat(orders.Select(o => o.toKitchenPrint)),
                toKitchen = Stat(orders.Select(o => o.toKitchen)), waitBeforeStart = Stat(orders.Select(o => o.waitBeforeStart)),
                prepare = Stat(orders.Select(o => o.prepare)), readyToCollected = Stat(orders.Select(o => o.readyToCollected)), total = Stat(orders.Select(o => o.total)),
            },
            perHourSeries = Enumerable.Range(0, 24).Select(h => new { hour = $"{h:00}:00", value = orders.Count(o => o.placedAt.AddHours(3).Hour == h) }),
            notPrinted = orders.Count(o => o.prints == 0),
            /* Quick bill print: the till's own time from tap to paper, and the failures with their reasons. */
            print = PrintSummary(orders.Where(o => o.receipt is not null).Select(o => (o.receipt!.ok, o.receipt.ms, o.receipt.errorCode, o.receipt.error, o.receipt.why))),
            drawer = new
            {
                opened = orders.Count(o => o.drawer is { ok: true }),
                failed = orders.Count(o => o.drawer is { ok: false }),
                avgMs = orders.Where(o => o.drawer is { ok: true, ms: not null }).Select(o => (double)o.drawer!.ms!.Value).DefaultIfEmpty().Average() is var a && a > 0 ? Math.Round(a) : (double?)null,
                cashWithoutDrawer = orders.Count(o => o.paidCash && o.drawer is null),
                /* Opened without a sale ("no sale"): who, when, why. Shown so every opening of the cash drawer is accounted for. */
                noSale = ok.SelectMany(x => x.Value.events.Where(z => L(z["invoice_no"]) == 0 && (string)z["kind"]! == "drawer_open")
                    .Select(z => new { client = x.Client.Name, clientId = Id(x.Client.Id), at = Dt(z["at_utc"]), by = z["actor"] as string,
                        ok = z.Field("ok") is not false, ms = z.Field("total_ms") is { } m ? Convert.ToInt32(m) : (int?)null,
                        reason = z.Field("reason") as string, error = z.Field("error") as string, via = z.Field("via") as string }))
                    .OrderByDescending(z => z.at).Take(100).ToList(),
            },
            list = orders.Take(200),
            unreachable = failed,
        });
    }

    /// <summary>Print and drawer events; on a client whose database has not taken the new columns yet, the old ones.</summary>
    private static async Task<List<IDictionary<string, object?>>> EventRows(IDb db, DbConnection conn, DateTime since, CancellationToken ct)
    {
        try
        {
            return await Rows(db, conn, f => f.Query("sales.order_event").Where("at_utc", ">=", since)
                .Select("invoice_no", "kind", "at_utc", "actor", "detail", "ok", "total_ms", "steps_json", "error", "error_code", "via", "reason", "device_id", "source").Limit(50000), ct);
        }
        catch (DbException)
        {
            return await Rows(db, conn, f => f.Query("sales.order_event").Where("at_utc", ">=", since).Select("invoice_no", "kind", "at_utc", "actor", "detail").Limit(50000), ct);
        }
    }

    private sealed record DeviceEventRow(string kind, DateTime? at, string? by, bool ok, int? ms, Dictionary<string, double>? steps,
        string? error, string? errorCode, string? via, string? printer, string? reason, string? source, string? deviceId);

    private static DeviceEventRow DeviceEvent(IDictionary<string, object?> z)
    {
        var kind = (string)z["kind"]!;
        Dictionary<string, double>? steps = null;
        if (z.Field("steps_json") is string sj)
            try { steps = JsonSerializer.Deserialize<Dictionary<string, double>>(sj); } catch (JsonException) { }
        return new DeviceEventRow(
            kind switch { "print_kitchen" => "Kitchen", "drawer_open" => "Drawer", "print_a4" => "A4", _ => "Receipt" },
            Dt(z["at_utc"]), z["actor"] as string, z.Field("ok") is not false,
            z.Field("total_ms") is { } m ? Convert.ToInt32(m, CultureInfo.InvariantCulture) : null, steps,
            z.Field("error") as string, z.Field("error_code") as string, z.Field("via") as string,
            z.Field("detail") as string, z.Field("reason") as string, z.Field("source") as string, z.Field("device_id") as string);
    }

    private static readonly Dictionary<string, string> StepNames = new(StringComparer.Ordinal)
    {
        ["save"] = "saving the sale on the server", ["lookup"] = "reading the business details and QR size",
        ["render"] = "drawing the receipt", ["send"] = "sending to the printer", ["queue"] = "queuing for the cloud printer",
        ["app"] = "the app printing", ["dialog"] = "the print dialog (waiting for the cashier)",
        ["app.check"] = "the app checking the printer", ["app.draw"] = "the app drawing", ["app.send"] = "the printer printing",
        ["app.measure"] = "measuring the layout", ["app.slowPath"] = "the slow (HTML) print path",
    };

    /// <summary>In words: why a print failed, or which step made it slow (over 1 s).</summary>
    private static string? Why(DeviceEventRow e)
    {
        if (!e.ok) return $"Failed: {e.error ?? e.errorCode ?? "no reason given"}";
        if (e.steps is null || e.steps.Count == 0 || e.ms is null or < 1000) return null;
        var worst = e.steps.Where(kv => kv.Key != "app.slowPath").OrderByDescending(kv => kv.Value).First();
        var hint = worst.Key switch
        {
            "save" => " — the server or the connection was slow",
            "lookup" => " — the first print on this till, or the connection was slow",
            "send" when e.via == "bluetooth" => " — Bluetooth printer far away or busy",
            "send" when e.via == "network" => " — the printer on the Wi-Fi answered slowly",
            "dialog" => " — the browser print dialog waits for the cashier: use a USB printer for instant printing",
            "app.check" => " — the SUNMI printer was waking up or out of paper",
            _ => "",
        };
        return $"Slow: {StepNames.GetValueOrDefault(worst.Key, worst.Key)} took {worst.Value:0} ms{hint}";
    }

    private static object PrintSummary(IEnumerable<(bool ok, int? ms, string? code, string? error, string? why)> receipts)
    {
        var list = receipts.ToList();
        var ms = list.Where(r => r.ok && r.ms is not null).Select(r => (double)r.ms!.Value).OrderBy(v => v).ToList();
        return new
        {
            measured = ms.Count, failed = list.Count(r => !r.ok),
            medianMs = ms.Count == 0 ? (double?)null : ms[ms.Count / 2], p90Ms = ms.Count == 0 ? (double?)null : Pct(ms, 0.9),
            underOneSecondPct = ms.Count == 0 ? (double?)null : Math.Round(100.0 * ms.Count(v => v < 1000) / ms.Count),
            failures = list.Where(r => !r.ok).GroupBy(r => r.code ?? "FAILED")
                .Select(gr => new { code = gr.Key, count = gr.Count(), example = gr.First().error }).OrderByDescending(x => x.count).ToList(),
            slowReasons = list.Where(r => r.ok && r.why is not null).GroupBy(r => r.why!.Split(" took ")[0])
                .Select(gr => new { reason = gr.Key, count = gr.Count() }).OrderByDescending(x => x.count).Take(5).ToList(),
        };
    }

    /// <summary>
    /// The API calls behind one order, for Ayn: every request this cashier's till made from just before the sale until
    /// its last print or drawer event (save the sale, kitchen, print log…), each with its time, result and the SQL it ran.
    /// </summary>
    private static Task<IResult> OrderCallsAsync(ControlStore control, IDb db, long id, long invoiceNo, CancellationToken ct) =>
        InClientAsync(control, db, id, ct, async (_, _) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var sale = (await Rows(db, conn, f => f.Query("sales.sale").Where("invoice_no", invoiceNo).Select("sold_at_utc", "cashier_name"), ct)).FirstOrDefault();
            if (sale is null) return Fail(404, "not_found", "There is no order with that number.");
            var placed = Dt(sale["sold_at_utc"])!.Value;
            var events = (await EventRows(db, conn, placed.AddMinutes(-1), ct)).Where(z => L(z["invoice_no"]) == invoiceNo).Select(DeviceEvent).ToList();
            var until = events.Select(e => e.at).Where(a => a is not null).DefaultIfEmpty(placed).Max()!.Value.AddSeconds(5);
            if (until > placed.AddMinutes(10)) until = placed.AddMinutes(10);
            var who = events.Select(e => e.by).FirstOrDefault(b => b is not null);
            var calls = await Rows(db, conn, f =>
            {
                var q = f.Query("audit.request_timing").Where("occurred_at_utc", ">=", placed.AddSeconds(-30)).Where("occurred_at_utc", "<=", until);
                if (who is not null) q = q.Where("username", who);
                return q.Select("correlation_id", "http_method", "api_path", "total_ms", "database_ms", "query_count", "status_code", "succeeded", "error_message", "username", "occurred_at_utc")
                    .OrderBy("occurred_at_utc").Limit(200);
            }, ct);
            var ids = calls.Select(c => (string)c["correlation_id"]!).Distinct().ToArray();
            var queries = ids.Length == 0 ? [] : await Rows(db, conn, f => f.Query("audit.query_timing").WhereIn("correlation_id", ids)
                .Select("correlation_id", "seq", "command_text", "duration_ms", "rows_affected").OrderBy("correlation_id").OrderBy("seq").Limit(2000), ct);
            var byCorr = queries.GroupBy(q => (string)q["correlation_id"]!).ToDictionary(gr => gr.Key, gr => gr.ToList());
            return Results.Ok(new
            {
                invoiceNo, placedAt = placed, cashier = sale["cashier_name"] as string,
                events,
                calls = calls.Select(c => new
                {
                    at = Dt(c["occurred_at_utc"]), method = c["http_method"] as string, path = c["api_path"] as string,
                    ms = Convert.ToInt32(c["total_ms"], CultureInfo.InvariantCulture), databaseMs = Convert.ToInt32(c["database_ms"] ?? 0, CultureInfo.InvariantCulture),
                    queryCount = Convert.ToInt32(c["query_count"] ?? 0, CultureInfo.InvariantCulture), status = Convert.ToInt32(c["status_code"], CultureInfo.InvariantCulture),
                    ok = c["succeeded"] is true or 1 or (short)1, error = c["error_message"] as string, by = c["username"] as string,
                    /* What ran in the database for this call (statement text only: values are parameters, never logged). */
                    queries = byCorr.GetValueOrDefault((string)c["correlation_id"]!, []).Select(q => new
                    {
                        sql = q["command_text"] as string, ms = Convert.ToDouble(q["duration_ms"], CultureInfo.InvariantCulture),
                        rows = q["rows_affected"] is null ? (int?)null : Convert.ToInt32(q["rows_affected"], CultureInfo.InvariantCulture),
                    }),
                }),
            });
        });

    /* ══════════════════════════════════════ sessions: open and close ══ */

    private static async Task<IResult> SessionsAsync(ControlStore control, IDb db, long? clientId, int? days, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 14, 1, 180));
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, clientId, ct), async (cl, conn) => new
        {
            sessions = await Rows(db, conn, f => f.Query("sales.restaurant_session").Where(w => w.Where("opened_at_utc", ">=", since).OrWhereNull("closed_at_utc"))
                .OrderByDesc("opened_at_utc").Limit(1000), ct),
            sales = await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", since).Select("session_id", "status", "total_h").Limit(200000), ct),
            branches = await Rows(db, conn, f => f.Query("core.branch").Select("branch_id", "name_en"), ct),
        }, ct);
        var items = ok.SelectMany(x =>
        {
            var bySession = x.Value.sales.Where(s => s["session_id"] is not null).GroupBy(s => L(s["session_id"])).ToDictionary(gr => gr.Key, gr => gr.ToList());
            var branch = x.Value.branches.ToDictionary(b => L(b["branch_id"]), b => b["name_en"] as string);
            return x.Value.sessions.Select(s =>
            {
                var sid = L(s["session_id"]);
                var sales = bySession.GetValueOrDefault(sid, []);
                var opened = Dt(s["opened_at_utc"]); var closed = Dt(s["closed_at_utc"]);
                return new
                {
                    clientId = Id(x.Client.Id), client = x.Client.Name, sessionNo = L(s["session_no"]), branch = branch.GetValueOrDefault(L(s["branch_id"])),
                    register = s["register_id"] as string, businessDate = s["business_date"] is DateTime bd ? bd.ToString("yyyy-MM-dd") : null,
                    status = (string)s["status"]!, openedAt = opened, openedBy = s["opened_by"] as string, closedAt = closed, closedBy = s["closed_by"] as string,
                    minutesOpen = opened is null ? (double?)null : Math.Round(((closed ?? DateTime.UtcNow) - opened.Value).TotalMinutes),
                    openingH = L(s["opening_balance_h"]), expectedH = s["expected_cash_h"] is null ? (long?)null : L(s["expected_cash_h"]),
                    countedH = s["actual_closing_h"] is null ? (long?)null : L(s["actual_closing_h"]), discrepancyH = s["discrepancy_h"] is null ? (long?)null : L(s["discrepancy_h"]),
                    discrepancyReason = s["discrepancy_reason"] as string, reopened = Convert.ToInt32(s["reopen_count"] ?? 0),
                    orders = sales.Count(z => (string)z["status"]! != "voided"), voids = sales.Count(z => (string)z["status"]! == "voided"),
                    salesH = sales.Where(z => (string)z["status"]! != "voided").Sum(z => L(z["total_h"])),
                };
            });
        }).OrderByDescending(s => s.openedAt).ToList();
        return Results.Ok(new
        {
            items,
            openNow = items.Count(s => s.closedAt is null),
            avgMinutesOpen = items.Where(s => s.closedAt is not null && s.minutesOpen is not null).Select(s => s.minutesOpen!.Value).DefaultIfEmpty(0).Average(),
            withDiscrepancy = items.Count(s => s.discrepancyH is not null and not 0),
            unreachable = failed,
        });
    }

    /* ══════════════════════════════════════ deactivate / activate a client's user (e.g. the admin) ══ */

    private static async Task<IResult> UserStatusAsync(long id, long userId, UserStatusBody body, ControlStore control, IDb db, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        if (!body.Active && string.IsNullOrWhiteSpace(body.Reason)) return Fail(422, "reason_required", "Give a reason for deactivating this user.");
        string? name = null; string? before = null;
        var result = await InClientAsync(control, db, id, ct, async (_, _) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var row = (await q.Query("core.app_user").Where("user_id", userId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (row is null) return Fail(404, "not_found", "That user does not exist at this client.");
            name = (row["name_en"] as string) ?? (row["username"] as string);
            before = row["status"] as string;
            await q.Query("core.app_user").Where("user_id", userId).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = body.Active ? "active" : "suspended", ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = $"Ayn: {user.Username}",
            }, cancellationToken: ct);
            /* Signed out everywhere: refresh tokens revoked, so the next token renewal is refused. */
            if (!body.Active)
                await conn.ExecuteAsync("UPDATE core.refresh_token SET revoked_at_utc = @Now WHERE user_id = @Id AND revoked_at_utc IS NULL", new { Now = DateTime.UtcNow, Id = userId });
            return Results.Ok();
        });
        if (result is not Microsoft.AspNetCore.Http.HttpResults.Ok) return result;
        var audit = await ConsoleEndpoints.Record(control, id, body.Active ? "user.activate" : "user.deactivate",
            body.Active ? $"Activated user {name}" : $"Deactivated user {name}", before, body.Active ? "active" : "suspended", body.Reason, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    public sealed record UserSignInBody(string? Email, string? Mobile, string? Password);

    /// <summary>Change a client user's email, mobile or password from Ayn (when they cannot sign in).</summary>
    private static async Task<IResult> UserSignInAsync(long id, long userId, UserSignInBody body, ControlStore control, IDb db, IPasswordHasher hasher, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        var email = body.Email?.Trim().ToLowerInvariant();
        var mobile = body.Mobile?.Trim();
        if (!string.IsNullOrEmpty(body.Password) && body.Password.Length < 8) return Fail(422, "weak_password", "Use at least 8 characters.");
        if (!string.IsNullOrEmpty(email) && !email.Contains('@')) return Fail(422, "bad_email", "That email does not look right.");
        string? name = null; var changed = new List<string>();
        var result = await InClientAsync(control, db, id, ct, async (client, _) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var row = (await q.Query("core.app_user").Where("user_id", userId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (row is null) return Fail(404, "not_found", "That user does not exist at this client.");
            name = (row["name_en"] as string) ?? (row["username"] as string);
            var values = new Dictionary<string, object?> { ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = $"Ayn: {user.Username}" };
            if (!string.IsNullOrEmpty(email) && !string.Equals(email, row["email"] as string, StringComparison.OrdinalIgnoreCase))
            {
                TenantContext.Current = null;
                var used = await EmailInUseAsync(control, db, email, ct);
                TenantContext.Current = client.Tenant;
                if (used is not null) return Fail(409, "email_in_use", $"{email} is already used by {used}. Every email must be unique across Ayn and all clients.");
                values["email"] = email; changed.Add("email");
                if (string.Equals(row["username"] as string, row["email"] as string, StringComparison.OrdinalIgnoreCase)) values["username"] = email;
            }
            if (!string.IsNullOrEmpty(mobile) && mobile != row["phone"] as string)
            {
                var key = AccountLocator.MobileKey(mobile);
                if (key is null) return Fail(422, "bad_mobile", "That mobile number does not look right.");
                var others = (await q.Query("core.app_user").WhereNot("user_id", userId).WhereNotNull("phone").Select("phone").GetAsync<string>(cancellationToken: ct));
                if (others.Any(p => AccountLocator.MobileKey(p) == key)) return Fail(409, "mobile_in_use", "Another user of this client already has that mobile number.");
                values["phone"] = mobile; changed.Add("mobile");
            }
            if (!string.IsNullOrEmpty(body.Password))
            {
                var (hash, salt) = hasher.Hash(body.Password);
                values["password_hash"] = hash; values["password_salt"] = salt; changed.Add("password");
            }
            if (changed.Count == 0) return Fail(422, "nothing_to_change", "Nothing was changed.");
            await q.Query("core.app_user").Where("user_id", userId).UpdateAsync(values, cancellationToken: ct);
            return Results.Ok();
        });
        if (result is not Microsoft.AspNetCore.Http.HttpResults.Ok) return result;
        AccountLocator.Forget();
        /* The audit says what changed, never the password itself. */
        var audit = await ConsoleEndpoints.Record(control, id, "user.sign-in", $"Changed {string.Join(", ", changed)} for {name}", null, string.Join(", ", changed), null, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    public sealed record ClearBody(bool Sales, bool Products, bool Store, bool Audit, string? Confirm);

    /* What each choice removes. People, roles, branches and the company profile are never touched. */
    private static readonly string[] SalesTables = ["sales.sale_payment", "sales.sale_line", "sales.order_event", "sales.kitchen_ticket", "sales.credit_note",
        "sales.session_movement", "sales.session_audit", "sales.zatca_chain", "sales.sale", "sales.restaurant_session"];
    private static readonly string[] SalesSeries = ["invoice", "daily_order", "order", "credit_note", "receipt", "session", "sale", "ticket"];
    private static readonly string[] StoreModules = ["cash", "devices", "discounts", "expenses", "ingredients", "inventory", "ledger", "notifications",
        "payroll", "periods", "recurring", "salesExtras"];

    /// <summary>How many rows each kind of business data has (shown before clearing).</summary>
    private static async Task<IResult> DataCountsAsync(long id, ControlStore control, IDb db, CancellationToken ct) =>
        await InClientAsync(control, db, id, ct, async (_, _) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            async Task<long> Count(string table) { try { return await q.Query(table).CountAsync<long>(cancellationToken: ct); } catch (Exception) { return 0; } }
            return Results.Ok(new
            {
                sales = await Count("sales.sale"), sessions = await Count("sales.restaurant_session"), creditNotes = await Count("sales.credit_note"),
                products = await Count("core.catalog_item"), categories = await Count("core.category"), movements = await Count("core.stock_movement"),
                storeModules = await q.Query("core.tenant_store").WhereIn("slice_name", StoreModules).CountAsync<long>(cancellationToken: ct),
                audit = await Count("audit.audit_entry"),
                people = await Count("core.app_user"), branches = await Count("core.branch"),
            });
        });

    /// <summary>
    /// Clear a client's business data (sales, products and stock, the shared store modules, the audit log) so it starts
    /// clean. People, roles, branches and the company profile stay. The client's name must be typed to confirm.
    /// Devices start the cleared modules over on their next check instead of sending their old copies back.
    /// </summary>
    private static async Task<IResult> ClearDataAsync(long id, ClearBody body, ControlStore control, IDb db, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        if (!body.Sales && !body.Products && !body.Store && !body.Audit) return Fail(422, "nothing_chosen", "Choose what to clear.");
        var row = (await ClientsAsync(control, id, ct)).FirstOrDefault();
        if (row is null) return Fail(404, "not_found", "That client does not exist or is not set up yet.");
        if (!string.Equals((body.Confirm ?? "").Trim(), row.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail(422, "confirm_mismatch", $"Type the client's name exactly (\"{row.Name}\") to confirm.");
        var done = new List<string>();
        var result = await InClientAsync(control, db, id, ct, async (_, _) =>
        {
            await db.InTransactionAsync(async (conn, tx) =>
            {
                var q = db.Query(conn);
                if (body.Sales)
                {
                    foreach (var t in SalesTables) await q.Query(t).DeleteAsync(tx);
                    await q.Query("number_series").WhereIn("series_key", SalesSeries).DeleteAsync(tx);
                    done.Add("sales, orders, returns and restaurant days (numbering restarts at 1)");
                }
                if (body.Products)
                {
                    await q.Query("core.stock_movement").DeleteAsync(tx);
                    await q.Query("core.catalog_item").DeleteAsync(tx);
                    await q.Query("core.category").DeleteAsync(tx);
                    await q.Query("number_series").WhereIn("series_key", new[] { "catalog_item", "category" }).DeleteAsync(tx);
                    done.Add("products, categories and stock history");
                }
                if (body.Store)
                {
                    /* A marker, not a delete: devices then start the module over instead of uploading their old copy. */
                    var now = DateTime.UtcNow;
                    foreach (var name in StoreModules)
                    {
                        var current = (await q.Query("core.tenant_store").Where("slice_name", name).Select("revision").GetAsync<long?>(tx)).FirstOrDefault();
                        var values = new Dictionary<string, object?> { ["data_json"] = "{\"__cleared\":true}", ["updated_at_utc"] = now, ["updated_by"] = $"Ayn: {user.Username}" };
                        if (current is null) { values["slice_name"] = name; values["revision"] = 1L; await q.Query("core.tenant_store").InsertAsync(values, tx); }
                        else { values["revision"] = current.Value + 1; await q.Query("core.tenant_store").Where("slice_name", name).UpdateAsync(values, tx); }
                    }
                    done.Add("customers, discounts, expenses, payroll, cash, ledger, vendors and other store modules");
                }
                if (body.Audit)
                {
                    await q.Query("audit.audit_change").DeleteAsync(tx);
                    await q.Query("audit.audit_entry").DeleteAsync(tx);
                    done.Add("the audit log");
                }
                return true;
            }, ct);
            return Results.Ok();
        });
        if (result is not Microsoft.AspNetCore.Http.HttpResults.Ok) return result;
        var what = string.Join(", ", new[] { body.Sales ? "sales" : null, body.Products ? "products" : null, body.Store ? "store modules" : null, body.Audit ? "audit log" : null }.Where(x => x is not null));
        var audit = await ConsoleEndpoints.Record(control, id, "client.clear-data", $"Cleared data: {what}", null, "cleared", null, user, http, ct);
        return Results.Ok(new { ok = true, cleared = done, audit });
    }

    /* ══════════════════════════════════════ ZATCA phase 2 per client ══ */

    private static async Task<IResult> ZatcaFleetAsync(ControlStore control, IDb db, CancellationToken ct)
    {
        /* Every client's ZATCA state in one list: which branches are live, what is waiting, rejected or stuck. */
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, null, ct), async (cl, conn) =>
        {
            var summary = await ZatcaEndpoints.SummaryAsync(db, conn, ct);
            var profile = (await Rows(db, conn, f => f.Query("core.zatca_profile").Select("details_json", "opted_out", "updated_at_utc"), ct)).FirstOrDefault();
            var units = await Rows(db, conn, f => f.Query("core.zatca_unit").Select("branch_id", "environment", "step", "failed_step", "last_error_en", "cert_expires_at_utc", "icv", "updated_at_utc"), ct);
            var lastError = (await Rows(db, conn, f => f.Query("core.zatca_log").Where("outcome", "error").OrderByDesc("log_id").Limit(1).Select("at_utc", "message_en", "doc_ref"), ct)).FirstOrDefault();
            return new { summary, profile, units, lastError };
        }, ct);
        var items = ok.Select(x =>
        {
            var json = JsonSerializer.SerializeToNode(x.Value.summary)!;
            var details = x.Value.profile?["details_json"] is string j ? JsonNode.Parse(j) : null;
            var units = x.Value.units;
            var state = json["state"]!.ToString();
            return new
            {
                clientId = Id(x.Client.Id), client = x.Client.Name, state,
                order = state switch { "attention" => 0, "in_progress" => 1, "not_started" => 2, "live" => 3, _ => 4 },
                vatNumber = details?["vatNumber"]?.ToString(), sellerName = details?["sellerNameAr"]?.ToString() is { Length: > 0 } ar ? ar : details?["sellerNameEn"]?.ToString(),
                summary = json,
                branches = units.Select(u => new
                {
                    branchId = Id(L(u["branch_id"])), environment = u["environment"] as string, step = u["step"] as string, failedStep = u["failed_step"] as string,
                    lastError = u["last_error_en"] as string, certExpiresAt = Dt(u["cert_expires_at_utc"]), icv = L(u["icv"]), updatedAt = Dt(u["updated_at_utc"]),
                }),
                lastError = x.Value.lastError is null ? null : new { at = Dt(x.Value.lastError["at_utc"]), message = x.Value.lastError["message_en"] as string, docRef = x.Value.lastError["doc_ref"] as string },
            };
        }).OrderBy(x => x.order).ThenBy(x => x.client).ToList();
        int N(string state) => items.Count(i => i.state == state);
        long S(string key) => items.Sum(i => i.summary[key]?.GetValue<long>() ?? 0);
        return Results.Ok(new
        {
            items,
            totals = new
            {
                clients = items.Count, live = N("live"), attention = N("attention"), inProgress = N("in_progress"), notStarted = N("not_started"), optedOut = N("opted_out"),
                pending = S("pending"), rejected = S("rejected"), blocked = S("blocked"), unsigned = S("unsigned"),
            },
            unreachable = failed,
        });
    }

    private static async Task<IResult> ZatcaInvoicesAsync(long id, ControlStore control, IDb db, int? take, string? q, CancellationToken ct)
    {
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, id, ct), (cl, conn) => Rows(db, conn, f =>
        {
            var query = f.Query("sales.sale").Select("invoice_no", "status", "total_h", "tax_h", "sold_at_utc", "zatca_uuid", "zatca_icv", "zatca_pih", "zatca_hash", "zatca_qr", "void_reason")
                .OrderByDesc("invoice_no").Limit(Math.Clamp(take ?? 100, 1, 500));
            if (long.TryParse(q, out var n)) query = query.Where("invoice_no", n);
            return query;
        }, ct), ct);
        var items = ok.SelectMany(x => x.Value.Select(s => new
        {
            invoiceNo = L(s["invoice_no"]), status = (string)s["status"]!, totalH = L(s["total_h"]), vatH = L(s["tax_h"]), at = Dt(s["sold_at_utc"]),
            uuid = s["zatca_uuid"] as string, icv = s["zatca_icv"] is null ? (long?)null : L(s["zatca_icv"]), previousHash = s["zatca_pih"] as string,
            hash = s["zatca_hash"] as string, qr = s["zatca_qr"] as string, qrFields = DecodeQr(s["zatca_qr"] as string),
            state = s["zatca_qr"] is null ? "missing_qr" : s["zatca_hash"] is null ? "qr_only" : "signed",
        }));
        return Results.Ok(new { items, unreachable = failed });
    }

    /// <summary>The ZATCA QR is TLV in base64: 1 seller, 2 VAT no., 3 time, 4 total, 5 VAT, 6 hash, 7 signature, 8 public key, 9 stamp.</summary>
    private static object? DecodeQr(string? b64)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            var tags = new Dictionary<int, string>();
            for (var i = 0; i + 2 <= bytes.Length;)
            {
                int tag = bytes[i], len = bytes[i + 1];
                if (i + 2 + len > bytes.Length) break;
                tags[tag] = tag <= 5 ? System.Text.Encoding.UTF8.GetString(bytes, i + 2, len) : Convert.ToBase64String(bytes, i + 2, len);
                i += 2 + len;
            }
            return new
            {
                seller = tags.GetValueOrDefault(1), vatNumber = tags.GetValueOrDefault(2), timestamp = tags.GetValueOrDefault(3), total = tags.GetValueOrDefault(4),
                vat = tags.GetValueOrDefault(5), hash = tags.GetValueOrDefault(6), hasSignature = tags.ContainsKey(7), hasPublicKey = tags.ContainsKey(8),
                phase = tags.ContainsKey(7) ? 2 : 1,
            };
        }
        catch (FormatException) { return new { invalid = true }; }
    }

    /* ══════════════════════════════════════ revenue and payments ══ */

    private static async Task<IResult> RevenueAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var tenants = (await control.Query(c).Query("control.tenant").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var payments = (await control.Query(c).Query("control.payment").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var paying = tenants.Where(t => (string)t["status"]! == "active" && !(bool)(t["is_trial"] ?? false)).ToList();
        var mrr = paying.Sum(t => L(t["mrr_h"]));
        var now = DateTime.UtcNow;
        var months = Enumerable.Range(0, 12).Select(i => new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-(11 - i))).ToList();
        object By(Func<IDictionary<string, object?>, string?> key) => paying.GroupBy(t => key(t) ?? "—").Select(gr => new { label = gr.Key, clients = gr.Count(), mrrH = gr.Sum(t => L(t["mrr_h"])) })
            .OrderByDescending(x => x.mrrH).ToList();
        var due = tenants.Where(t => Dt(t["subscription_ends"]) is DateTime e && e >= now && e < now.AddDays(90) && (string)t["status"]! != "suspended").ToList();
        long Paid(DateTime from, DateTime to) => payments.Where(p => p["paid_on"] is DateTime d && d >= from && d < to).Sum(p => L(p["amount_h"]));
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        return Results.Ok(new
        {
            mrrH = mrr, arrH = mrr * 12, payingClients = paying.Count, trials = tenants.Count(t => (bool)(t["is_trial"] ?? false)),
            suspendedMrrH = tenants.Where(t => (string)t["status"]! == "suspended").Sum(t => L(t["mrr_h"])),
            outstandingH = tenants.Sum(t => L(t["balance_h"])),
            paidThisMonthH = Paid(monthStart, monthStart.AddMonths(1)), paidLastMonthH = Paid(monthStart.AddMonths(-1), monthStart),
            arpuH = paying.Count == 0 ? 0 : mrr / paying.Count,
            byPlan = By(t => t["plan_code"] as string), byCity = By(t => t["city"] as string), byCycle = By(t => t["billing_cycle"] as string),
            byType = By(t => t["business_type"] as string),
            monthly = months.Select(m => new
            {
                month = m.ToString("yyyy-MM"), label = m.ToString("MMM yy", CultureInfo.InvariantCulture), paidH = Paid(m, m.AddMonths(1)),
                newClients = tenants.Count(t => Dt(t["created_at_utc"]) is DateTime d && d >= m && d < m.AddMonths(1)),
                /* MRR at the end of the month: clients created before it and not suspended now. */
                mrrH = tenants.Where(t => Dt(t["created_at_utc"]) < m.AddMonths(1) && (string)t["status"]! == "active" && !(bool)(t["is_trial"] ?? false)).Sum(t => L(t["mrr_h"])),
            }),
            renewalsDue = new
            {
                in30 = due.Count(t => Dt(t["subscription_ends"]) < now.AddDays(30)), in60 = due.Count(t => Dt(t["subscription_ends"]) < now.AddDays(60)), in90 = due.Count,
                valueIn30H = due.Where(t => Dt(t["subscription_ends"]) < now.AddDays(30)).Sum(t => L(t["mrr_h"]) * ((t["billing_cycle"] as string) == "annual" ? 12 : 1)),
                list = due.OrderBy(t => Dt(t["subscription_ends"])).Select(t => new
                {
                    clientId = Id(L(t["tenant_id"])), client = (string)t["name"]!, plan = t["plan_code"] as string, cycle = t["billing_cycle"] as string,
                    endsOn = Dt(t["subscription_ends"])?.ToString("yyyy-MM-dd"), days = (int)Math.Floor((Dt(t["subscription_ends"])!.Value - now).TotalDays), mrrH = L(t["mrr_h"]),
                }),
            },
        });
    }

    private static async Task<IResult> PaymentsAsync(ControlStore control, long? clientId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var names = (await control.Query(c).Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => L(r["tenant_id"]), r => (string)r["name"]!);
        var q = control.Query(c).Query("control.payment").OrderByDesc("paid_on").OrderByDesc("payment_id").Limit(1000);
        if (clientId is not null) q = q.Where("tenant_id", clientId);
        var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return Results.Ok(rows.Select(p => new
        {
            id = Id(L(p["payment_id"])), clientId = Id(L(p["tenant_id"])), client = names.GetValueOrDefault(L(p["tenant_id"]), "#" + p["tenant_id"]),
            amountH = L(p["amount_h"]), method = (string)p["method"]!, reference = p["reference"] as string, period = p["period"] as string, note = p["note"] as string,
            paidOn = p["paid_on"] is DateTime d ? d.ToString("yyyy-MM-dd") : null, recordedBy = p["recorded_by"] as string, recordedAt = Dt(p["recorded_at_utc"]),
        }));
    }

    private static async Task<IResult> RecordPaymentAsync(PaymentBody body, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        if (body.AmountH <= 0) return Fail(422, "amount_required", "Enter the amount received.");
        await using var c = await control.OpenAsync(ct);
        var t = (await control.Query(c).Query("control.tenant").Where("tenant_id", body.ClientId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (t is null) return Fail(404, "not_found", "That client does not exist.");
        var paidOn = DateTime.TryParse(body.PaidOn, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d.Date : DateTime.UtcNow.Date;
        var id = await control.Query(c).Query("control.payment").InsertGetIdAsync<long>(new Dictionary<string, object?>
        {
            ["tenant_id"] = body.ClientId, ["amount_h"] = body.AmountH, ["method"] = string.IsNullOrWhiteSpace(body.Method) ? "Bank transfer" : body.Method.Trim(),
            ["reference"] = body.Reference?.Trim(), ["period"] = body.Period?.Trim(), ["note"] = body.Note?.Trim(), ["paid_on"] = paidOn,
            ["recorded_by"] = user.Username, ["recorded_at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);
        /* Whatever was owed comes down by what was paid. */
        var balance = Math.Max(0, L(t["balance_h"]) - body.AmountH);
        await control.Query(c).Query("control.tenant").Where("tenant_id", body.ClientId).UpdateAsync(new Dictionary<string, object?> { ["balance_h"] = balance, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        control.Forget();
        var audit = await ConsoleEndpoints.Record(control, body.ClientId, "payment.record", "Recorded payment", null, $"{body.AmountH / 100.0:0.00} SAR", body.Reference, user, http, ct);
        return Results.Ok(new { ok = true, id = Id(id), audit });
    }

    /* ══════════════════════════════════════ devices (registers seen in sessions) and issues ══ */

    private static async Task<IResult> DevicesAsync(ControlStore control, IDb db, CancellationToken ct)
    {
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, null, ct), async (cl, conn) => new
        {
            sessions = await Rows(db, conn, f => f.Query("sales.restaurant_session").Select("register_id", "branch_id", "opened_at_utc", "closed_at_utc", "opened_by", "status")
                .OrderByDesc("opened_at_utc").Limit(5000), ct),
            branches = await Rows(db, conn, f => f.Query("core.branch").Select("branch_id", "name_en"), ct),
        }, ct);
        var items = ok.SelectMany(x =>
        {
            var branch = x.Value.branches.ToDictionary(b => L(b["branch_id"]), b => b["name_en"] as string);
            return x.Value.sessions.Where(s => !string.IsNullOrEmpty(s["register_id"] as string)).GroupBy(s => (string)s["register_id"]!).Select(gr =>
            {
                var last = gr.First();
                var open = gr.Any(s => s["closed_at_utc"] is null);
                return new
                {
                    id = $"{x.Client.Id}-{gr.Key}", clientId = Id(x.Client.Id), clientName = x.Client.Name, name = gr.Key, branchName = branch.GetValueOrDefault(L(last["branch_id"])),
                    status = open ? "online" : "offline", lastSeenAt = gr.Max(s => Dt(s["closed_at_utc"]) ?? Dt(s["opened_at_utc"])), lastUser = last["opened_by"] as string, sessions = gr.Count(),
                };
            });
        }).OrderBy(d => d.clientName).ToList();
        return Results.Ok(new { items, note = "Devices are the registers seen opening sessions.", unreachable = failed });
    }

    private static async Task<IResult> IssuesAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var names = (await control.Query(c).Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => L(r["tenant_id"]), r => (string)r["name"]!);
        var rows = (await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where("resolved", false).OrderByDesc("occurrences").Limit(300).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return Results.Ok(rows.Select(e => new
        {
            id = $"ERR-{L(e["error_id"])}", clientId = e["tenant_id"] is null ? null : Id(L(e["tenant_id"])),
            clientName = e["tenant_id"] is null ? "Ayn" : names.GetValueOrDefault(L(e["tenant_id"]), "#" + e["tenant_id"]),
            title = (string)e["message"]!, category = (string)e["source"]!, priority = Convert.ToInt32(e["occurrences"]) > 20 ? "high" : Convert.ToInt32(e["occurrences"]) > 3 ? "medium" : "low",
            status = "open", openedAt = Dt(e["first_at_utc"]), updatedAt = Dt(e["last_at_utc"]), occurrences = Convert.ToInt32(e["occurrences"]),
        }));
    }

    /* ══════════════════════════════════════ pulse: the quick look (overview + floating circle) ══ */

    private static async Task<IResult> PulseAsync(ControlStore control, IDb db, ServerSampler sampler, long? clientId, CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        var hourAgo = DateTime.UtcNow.AddHours(-1);
        var load = await sampler.ReadAsync(ct);
        var clients = await ClientsAsync(control, clientId, ct);
        var (ok, failed) = await EachAsync(db, clients, async (cl, conn) => new
        {
            lastOrder = (await Rows(db, conn, f => f.Query("sales.sale").Where("status", "<>", "voided").Select("invoice_no", "total_h", "cashier_name", "sold_at_utc", "order_type").OrderByDesc("sold_at_utc").Limit(1), ct)).FirstOrDefault(),
            today = (await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", today).Where("status", "<>", "voided").SelectRaw("COUNT(*) AS n, COALESCE(SUM(total_h),0) AS h"), ct)).First(),
            logins = await LoginRows(db, conn, today, 5000, ct),
            names = await Rows(db, conn, f => f.Query("core.app_user").Select("username", "email", "phone", "name_en"), ct),
            failures = (await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", hourAgo).Where("status_code", ">=", 500).SelectRaw("COUNT(*) AS n"), ct)).First(),
            open = (await Rows(db, conn, f => f.Query("sales.restaurant_session").WhereNull("closed_at_utc").SelectRaw("COUNT(*) AS n"), ct)).First(),
            session = (await Rows(db, conn, f => f.Query("sales.restaurant_session").WhereNull("closed_at_utc").Select("opened_at_utc", "opened_by", "session_no").OrderByDesc("opened_at_utc").Limit(1), ct)).FirstOrDefault(),
            firstOrder = (await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", today).Where("status", "<>", "voided").Select("sold_at_utc").OrderBy("sold_at_utc").Limit(1), ct)).FirstOrDefault(),
        }, ct);
        await using var c = await control.OpenAsync(ct);
        var openErrors = await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where("resolved", false).Where("last_at_utc", ">=", hourAgo).CountAsync<int>(cancellationToken: ct);
        string Name(IEnumerable<IDictionary<string, object?>> names, string? who) =>
            names.FirstOrDefault(n => who is not null && (Eq(n["username"], who) || Eq(n["email"], who) || Eq(n["phone"], who)))?["name_en"] as string ?? who ?? "Name not recorded";
        static bool Eq(object? a, string b) => a is string s && string.Equals(s, b, StringComparison.OrdinalIgnoreCase);
        var lastOrder = ok.Where(x => x.Value.lastOrder is not null).Select(x => (x.Client, o: x.Value.lastOrder!)).OrderByDescending(x => Dt(x.o["sold_at_utc"])).FirstOrDefault();
        var logins = ok.SelectMany(x => x.Value.logins.Select(l => (x.Client, l, name: Name(x.Value.names, l["identifier"] as string)))).OrderByDescending(x => Dt(x.l["attempted_at_utc"])).ToList();
        var lastLogin = logins.FirstOrDefault(x => (bool)x.l["succeeded"]!);
        var critical = new List<object>();
        foreach (var f in failed) critical.Add(new { kind = "database", text = $"Cannot reach the database of {((dynamic)f).client}", detail = (string)((dynamic)f).error });
        foreach (var x in ok.Where(x => L(x.Value.failures["n"]) > 0)) critical.Add(new { kind = "api", text = $"{x.Value.failures["n"]} server errors in the last hour at {x.Client.Name}", detail = "See Client → Failures" });
        if (openErrors > 0) critical.Add(new { kind = "errors", text = $"{openErrors} new error(s) in the last hour", detail = "See Health → Errors" });
        if (load.CpuPct >= 90 || load.MemoryPct >= 90 || load.DiskFreePct <= 8) critical.Add(new { kind = "server", text = $"Server under pressure: CPU {load.CpuPct}%, memory {load.MemoryPct}%, disk free {load.DiskFreePct}%", detail = "See Health → Usage" });
        return Results.Ok(new
        {
            at = DateTime.UtcNow,
            load = new { cpuPct = load.CpuPct, memoryPct = load.MemoryPct, diskUsedPct = Math.Round(100 - load.DiskFreePct, 1), dbConnections = load.DbConnections, requestsLastMinute = load.RequestsLastMinute },
            ordersToday = ok.Sum(x => L(x.Value.today["n"])), salesTodayH = ok.Sum(x => L(x.Value.today["h"])),
            usersSignedInToday = logins.Where(x => (bool)x.l["succeeded"]!).Select(x => $"{x.Client.Id}:{x.l["identifier"]}").Distinct().Count(),
            failedSignInsToday = logins.Count(x => !(bool)x.l["succeeded"]!),
            openSessions = ok.Sum(x => L(x.Value.open["n"])),
            lastOrder = lastOrder.o is null ? null : new
            {
                clientId = Id(lastOrder.Client.Id), client = lastOrder.Client.Name, invoiceNo = L(lastOrder.o["invoice_no"]), totalH = L(lastOrder.o["total_h"]),
                cashier = lastOrder.o["cashier_name"] as string, type = lastOrder.o["order_type"] as string, at = Dt(lastOrder.o["sold_at_utc"]),
            },
            lastLogin = lastLogin.l is null ? null : new { clientId = Id(lastLogin.Client.Id), client = lastLogin.Client.Name, user = lastLogin.name, login = lastLogin.l["identifier"] as string, at = Dt(lastLogin.l["attempted_at_utc"]), ip = lastLogin.l["ip_address"] as string },
            critical,
            clients = ok.Select(x => new
            {
                id = Id(x.Client.Id), name = x.Client.Name, ordersToday = L(x.Value.today["n"]), salesTodayH = L(x.Value.today["h"]),
                signedInToday = x.Value.logins.Where(l => (bool)l["succeeded"]!).Select(l => l["identifier"]).Distinct().Count(),
                openSessions = L(x.Value.open["n"]), serverErrorsLastHour = L(x.Value.failures["n"]),
                sessionOpenedAt = x.Value.session is null ? null : Dt(x.Value.session["opened_at_utc"]), sessionOpenedBy = x.Value.session?["opened_by"] as string,
                sessionNo = x.Value.session is null ? (long?)null : L(x.Value.session["session_no"]),
                firstOrderAt = x.Value.firstOrder is null ? null : Dt(x.Value.firstOrder["sold_at_utc"]),
                signedIn = x.Value.logins.Where(l => (bool)l["succeeded"]!).GroupBy(l => l["identifier"] as string ?? "?")
                    .Select(g => new { name = Name(x.Value.names, g.Key == "?" ? null : g.Key), times = g.Count(), last = g.Max(l => Dt(l["attempted_at_utc"])) }).OrderByDescending(v => v.last).ToList(),
                failedSignIns = x.Value.logins.Count(l => !(bool)l["succeeded"]!),
                lastOrderAt = x.Value.lastOrder is null ? null : Dt(x.Value.lastOrder["sold_at_utc"]),
                active = L(x.Value.today["n"]) > 0 || x.Value.logins.Any(l => (bool)l["succeeded"]!),
            }).OrderByDescending(x => x.ordersToday).ToList(),
            unreachable = failed,
        });
    }

    /* ══════════════════════════════════════ Ayn administrators ══ */

    private static async Task<IResult> AdminsAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var rows = (await control.Query(c).Query("control.admin_user").OrderBy("admin_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        var lastSeen = (await control.Query(c).Query("control.tenant_event").Select("actor").SelectRaw("MAX(at_utc) AS at").GroupBy("actor").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Where(r => r["actor"] is string).ToDictionary(r => ((string)r["actor"]!).ToLowerInvariant(), r => Dt(r["at"]));
        return Results.Ok(rows.Select(a => new
        {
            id = Id(L(a["admin_id"])), name = (string)a["name"]!, email = (string)a["email"]!, username = a["username"] as string, role = (a["role"] as string) ?? "Super admin",
            active = (bool)(a["is_active"] ?? true), mustChangePassword = (bool)(a["must_change_password"] ?? false), createdAt = Dt(a["created_at_utc"]),
            expiresOn = a.TryGetValue("expires_on", out var ex) && ex is DateTime e ? e.ToString("yyyy-MM-dd") : null,
            expired = a.TryGetValue("expires_on", out var ex2) && ex2 is DateTime e2 && e2.Date < DateTime.UtcNow.Date,
            lastActionAt = lastSeen.GetValueOrDefault(((string)a["email"]!).ToLowerInvariant()),
            signIn = a.TryGetValue("sign_in_method", out var sm) && sm is string m ? m : "password",
            twoFactor = a.TryGetValue("totp_enabled", out var te) && te is true,
            isOwner = a.TryGetValue("is_owner", out var io) && io is true,
            mobile = a.TryGetValue("mobile", out var mob) ? mob as string : null,
        }));
    }

    private static async Task<IResult> CreateAdminAsync(AdminBody body, ControlStore control, IDb db, IPasswordHasher hasher, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        var username = (body.Username ?? "").Trim().ToLowerInvariant();
        var email = (body.Email ?? "").Trim().ToLowerInvariant();
        if (username.Length < 3 || !email.Contains('@') || string.IsNullOrWhiteSpace(body.Name)) return Fail(422, "missing", "Name, a username (3+ characters) and an email are required.");
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        if (await q.Query("control.admin_user").Where("username", username).ExistsAsync(cancellationToken: ct)) return Fail(409, "exists", "That username is already taken.");
        /* Rule: an email address is used once on the whole platform. */
        var used = await EmailInUseAsync(control, db, email, ct);
        if (used is not null) return Fail(409, "email_in_use", $"{email} is already used by {used}. Every email must be unique across Ayn and all clients.");
        DateTime? expires = DateTime.TryParse(body.ExpiresOn, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var exd) ? exd.Date : null;
        if (expires is not null && expires < DateTime.UtcNow.Date) return Fail(422, "expiry_past", "The end date is in the past.");
        /* Every administrator: password + authenticator (Google sign-in was removed on 26 Dec 2026). */
        const bool google = false;
        var password = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(9)).Replace('/', 'x').Replace('+', 'y');
        var (hash, salt) = hasher.Hash(password);
        await q.Query("control.admin_user").InsertAsync(new Dictionary<string, object?>
        {
            ["email"] = email, ["username"] = username, ["name"] = body.Name.Trim(), ["role"] = string.IsNullOrWhiteSpace(body.Role) ? "Super admin" : body.Role.Trim(),
            ["password_hash"] = hash, ["password_salt"] = salt, ["must_change_password"] = true, ["is_active"] = true, ["created_at_utc"] = DateTime.UtcNow,
            ["expires_on"] = expires, ["sign_in_method"] = "password", ["mobile"] = string.IsNullOrWhiteSpace(body.Mobile) ? null : body.Mobile.Trim(),
        }, cancellationToken: ct);
        var audit = await ConsoleEndpoints.Record(control, null, "admin.create", $"Created administrator {username} ({(google ? "Google" : "password")} + authenticator)", null, email, null, user, http, ct);
        return Results.Ok(new { ok = true, username, signIn = google ? "google" : "password", temporaryPassword = google ? null : password, audit });
    }

    private static async Task<IResult> AdminStatusAsync(long adminId, UserStatusBody body, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var row = (await q.Query("control.admin_user").Where("admin_id", adminId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Fail(404, "not_found", "That administrator does not exist.");
        if (string.Equals((string)row["email"]!, user.Username, StringComparison.OrdinalIgnoreCase) && !body.Active) return Fail(422, "self", "You cannot deactivate your own account.");
        if (row.TryGetValue("is_owner", out var owner) && owner is true && !body.Active) return Fail(422, "owner", "The owner account cannot be switched off.");
        if (!body.Active && await q.Query("control.admin_user").Where("is_active", true).CountAsync<int>(cancellationToken: ct) <= 1) return Fail(422, "last_admin", "At least one active administrator must remain.");
        await q.Query("control.admin_user").Where("admin_id", adminId).UpdateAsync(new Dictionary<string, object?> { ["is_active"] = body.Active }, cancellationToken: ct);
        var audit = await ConsoleEndpoints.Record(control, null, body.Active ? "admin.activate" : "admin.deactivate", $"{(body.Active ? "Activated" : "Deactivated")} administrator {row["username"] ?? row["email"]}", null, null, body.Reason, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    private static async Task<IResult> AdminExpiryAsync(long adminId, AdminExpiryBody body, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        DateTime? expires = DateTime.TryParse(body.ExpiresOn, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d.Date : null;
        await using var c = await control.OpenAsync(ct);
        if (expires is not null && await control.Query(c).Query("control.admin_user").Where("admin_id", adminId).Where("is_owner", true).ExistsAsync(cancellationToken: ct))
            return Fail(422, "owner", "The owner account has no end date.");
        var n = await control.Query(c).Query("control.admin_user").Where("admin_id", adminId).UpdateAsync(new Dictionary<string, object?> { ["expires_on"] = expires }, cancellationToken: ct);
        if (n == 0) return Fail(404, "not_found", "That administrator does not exist.");
        var audit = await ConsoleEndpoints.Record(control, null, "admin.expiry", "Changed administrator end date", null, expires?.ToString("dd.MM.yyyy") ?? "no end date", null, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    public sealed record AdminEditBody(string? Name, string? Username, string? Email, string? Mobile, string? Role, string? NewPassword, bool? MustChangePassword);

    /// <summary>
    /// Edit an administrator: name, username, email, mobile, role and (optionally) a new password. Only the owner edits
    /// the owner. Anyone may edit their own details; a password you set for someone else must be changed at their next
    /// sign-in (unless you untick that). The email stays unique across Ayn and every client. Audited, without values.
    /// </summary>
    private static async Task<IResult> AdminEditAsync(long adminId, AdminEditBody body, ControlStore control, IDb db, IPasswordHasher hasher,
        ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var row = (await q.Query("control.admin_user").Where("admin_id", adminId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Fail(404, "not_found", "That administrator does not exist.");
        var me = (await q.Query("control.admin_user").WhereRaw("LOWER(email) = ?", (user.Username ?? "").ToLowerInvariant()).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        var self = me is not null && Convert.ToInt64(me["admin_id"]) == adminId;
        var iAmOwner = me?["is_owner"] is true;
        if (row["is_owner"] is true && !self && !iAmOwner) return Fail(403, "owner_only", "Only the owner can edit the owner's account.");

        var set = new Dictionary<string, object?>();
        var changed = new List<string>();
        if (body.Name is { } name && name.Trim() != (string)row["name"]!)
        {
            if (string.IsNullOrWhiteSpace(name)) return Fail(422, "missing", "The name cannot be empty.");
            set["name"] = name.Trim(); changed.Add("name");
        }
        if (body.Username is { } un && un.Trim().ToLowerInvariant() != ((row["username"] as string) ?? ""))
        {
            var u = un.Trim().ToLowerInvariant();
            if (u.Length < 3) return Fail(422, "username", "A username needs 3 or more characters.");
            if (await q.Query("control.admin_user").Where("username", u).WhereNot("admin_id", adminId).ExistsAsync(cancellationToken: ct))
                return Fail(409, "exists", "That username is already taken.");
            set["username"] = u; changed.Add("username");
        }
        if (body.Email is { } em && em.Trim().ToLowerInvariant() != ((string)row["email"]!).ToLowerInvariant())
        {
            var e = em.Trim().ToLowerInvariant();
            if (!e.Contains('@') || !e.Contains('.')) return Fail(422, "email", "Enter a valid email address.");
            var used = await EmailInUseAsync(control, db, e, ct);
            if (used is not null) return Fail(409, "email_in_use", $"{e} is already used by {used}. Every email must be unique across Ayn and all clients.");
            set["email"] = e; changed.Add("email");
        }
        if (body.Mobile is { } mo && mo.Trim() != ((row.TryGetValue("mobile", out var m0) ? m0 as string : null) ?? ""))
        {
            set["mobile"] = string.IsNullOrWhiteSpace(mo) ? null : mo.Trim(); changed.Add("mobile");
        }
        if (body.Role is { } role && role.Trim() != ((row["role"] as string) ?? "Super admin"))
        {
            if (row["is_owner"] is true) return Fail(422, "owner", "The owner's role does not change. Make someone else the owner first.");
            set["role"] = string.IsNullOrWhiteSpace(role) ? "Super admin" : role.Trim(); changed.Add("role");
        }
        if (!string.IsNullOrEmpty(body.NewPassword))
        {
            var pw = body.NewPassword;
            if (pw.Length < 10 || !pw.Any(char.IsLetter) || !pw.Any(char.IsDigit))
                return Fail(422, "weak_password", "Use at least 10 characters with letters and numbers.");
            var (hash, salt) = hasher.Hash(pw);
            set["password_hash"] = hash; set["password_salt"] = salt;
            set["must_change_password"] = !self && (body.MustChangePassword ?? true);
            changed.Add("password");
        }
        else if (body.MustChangePassword is { } must && !self)
        {
            set["must_change_password"] = must; changed.Add("must change password");
        }
        if (set.Count == 0) return Results.Ok(new { ok = true, changed });
        await q.Query("control.admin_user").Where("admin_id", adminId).UpdateAsync(set, cancellationToken: ct);
        var who = (row["username"] as string) ?? (string)row["email"]!;
        var audit = await ConsoleEndpoints.Record(control, null, "admin.edit", $"Edited administrator {who}: {string.Join(", ", changed)}", null, null, null, user, http, ct);
        return Results.Ok(new { ok = true, changed, audit });
    }

    /// <summary>The owner hands the owner role to another active administrator (one owner at a time).</summary>
    private static async Task<IResult> AdminMakeOwnerAsync(long adminId, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var me = (await q.Query("control.admin_user").WhereRaw("LOWER(email) = ?", (user.Username ?? "").ToLowerInvariant()).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (me?["is_owner"] is not true) return Fail(403, "owner_only", "Only the owner can hand over the owner role.");
        var row = (await q.Query("control.admin_user").Where("admin_id", adminId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Fail(404, "not_found", "That administrator does not exist.");
        if (row["is_active"] is false) return Fail(422, "inactive", "Activate this administrator first.");
        await q.Query("control.admin_user").Where("is_owner", true).UpdateAsync(new Dictionary<string, object?> { ["is_owner"] = false }, cancellationToken: ct);
        await q.Query("control.admin_user").Where("admin_id", adminId).UpdateAsync(new Dictionary<string, object?> { ["is_owner"] = true, ["expires_on"] = null }, cancellationToken: ct);
        var audit = await ConsoleEndpoints.Record(control, null, "admin.owner", $"Made {(row["username"] as string) ?? row["email"]} the owner", null, null, null, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    /// <summary>
    /// The owner resets another administrator's authenticator (lost phone): their next sign-in shows a new QR code.
    /// Nobody can reset the owner's from Ayn; the owner uses a recovery code, or on the server:
    /// dotnet PosApi.dll --reset-admin-2fa owner@example.com
    /// </summary>
    private static async Task<IResult> AdminResetTwoFactorAsync(long adminId, ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var me = (await q.Query("control.admin_user").WhereRaw("LOWER(email) = ?", (user.Username ?? "").ToLowerInvariant()).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (me is null || me["is_owner"] is not true) return Fail(403, "owner_only", "Only the owner can reset an administrator's authenticator.");
        var row = (await q.Query("control.admin_user").Where("admin_id", adminId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Fail(404, "not_found", "That administrator does not exist.");
        if (row["is_owner"] is true) return Fail(422, "owner", "The owner's authenticator is reset with a recovery code or on the server, not from Ayn.");
        await q.Query("control.admin_user").Where("admin_id", adminId).UpdateAsync(new Dictionary<string, object?>
            { ["totp_enabled"] = false, ["totp_secret"] = null, ["totp_last_step"] = null, ["recovery_codes"] = null }, cancellationToken: ct);
        var audit = await ConsoleEndpoints.Record(control, null, "admin.reset_2fa", $"Reset the authenticator of {row["username"] ?? row["email"]}", null, null, null, user, http, ct);
        return Results.Ok(new { ok = true, audit });
    }

    /// <summary>
    /// Rule: an email is used once on the whole platform. Returns who uses it (an Ayn administrator, or a person at a
    /// client), or null when it is free. Checks the control database and every client database.
    /// </summary>
    internal static async Task<string?> EmailInUseAsync(ControlStore control, IDb db, string? email, CancellationToken ct, long? exceptTenant = null)
    {
        var e = (email ?? "").Trim().ToLowerInvariant();
        if (e.Length == 0) return null;
        await using (var c = await control.OpenAsync(ct))
        {
            var admin = (await control.Query(c).Query("control.admin_user").WhereRaw("LOWER(email) = ?", e).Select("name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (admin is not null) return $"Ayn administrator {admin["name"]}";
        }
        var clients = (await ClientsAsync(control, null, ct)).Where(cl => cl.Id != exceptTenant).ToList();
        var (ok, _) = await EachAsync(db, clients, (cl, conn) => Rows(db, conn, f => f.Query("core.app_user").WhereRaw("LOWER(email) = ?", e).Select("name_en").Limit(1), ct), ct);
        var hit = ok.FirstOrDefault(x => x.Value.Count > 0);
        return hit.Client is null ? null : $"{hit.Value[0]["name_en"]} at {hit.Client.Name}";
    }

    private sealed record TodayLogin(string ClientId, string Client, string Name, string Login, string? Role, DateTime First, DateTime Last, int Count, string? Ip);

    /* ══════════════════════════════════════ today: who signed in, what happened ══ */

    /// <summary>
    /// Today (Riyadh day) across every client: who signed in and when, and a feed of what happened — sign-ins, orders,
    /// new users, failed requests, emails/SMS and new clients. Read live from each client's own database.
    /// </summary>
    private static async Task<IResult> TodayAsync(ControlStore control, IDb db, long? clientId, CancellationToken ct)
    {
        var riyadhNow = DateTime.UtcNow.AddHours(3);
        var start = riyadhNow.Date.AddHours(-3);
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, clientId, ct), async (cl, conn) => new
        {
            /* Sign-ins from the audit trail: the code step accepted (it names the person); failures are kept there too. */
            logins = await Rows(db, conn, f => f.Query("audit.audit_entry").Where("action", "LOGIN").WhereIn("api_path", new[] { "/api/auth/verify", "/api/auth/passkey" }).Where("status_code", 200)
                .Where("occurred_at_utc", ">=", start).WhereNotNull("username")
                .OrderByDesc("occurred_at_utc").Select("username as identifier", "ip_address", "occurred_at_utc as attempted_at_utc").Limit(500), ct),
            failedLogins = (await Rows(db, conn, f => f.Query("audit.audit_entry").Where("action", "LOGIN").Where("occurred_at_utc", ">=", start)
                .Where("status_code", ">=", 400).SelectRaw("COUNT(*) AS n"), ct)).First(),
            users = await Rows(db, conn, f => f.Query("core.app_user").Select("user_id", "username", "email", "name_en", "role_id", "created_at_utc", "created_by", "last_login_at_utc"), ct),
            orders = await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", start).OrderByDesc("sold_at_utc")
                .Select("invoice_no", "order_no", "status", "order_type", "total_h", "cashier_name", "sold_at_utc").Limit(300), ct),
            errors = await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", start).Where("status_code", ">=", 500)
                .OrderByDesc("occurred_at_utc").Select("api_path", "http_method", "status_code", "error_message", "username", "current_page", "occurred_at_utc").Limit(100), ct),
            messages = await Rows(db, conn, f => f.Query("core.notification_log").Where("created_at_utc", ">=", start).OrderByDesc("created_at_utc")
                .Select("channel", "event", "recipient", "status", "error", "created_at_utc").Limit(200), ct),
            sessions = await Rows(db, conn, f => f.Query("sales.restaurant_session").Where(w => w.Where("opened_at_utc", ">=", start).OrWhereNull("closed_at_utc"))
                .OrderByDesc("opened_at_utc").Select("session_no", "status", "opened_at_utc", "opened_by", "closed_at_utc", "closed_by").Limit(20), ct),
        }, ct);
        var sessions = ok.SelectMany(x => x.Value.sessions.Select(r => new
        {
            clientId = Id(x.Client.Id), client = x.Client.Name, sessionNo = L(r["session_no"]), status = r["status"] as string,
            openedAt = Dt(r["opened_at_utc"]), openedBy = r["opened_by"] as string, closedAt = Dt(r["closed_at_utc"]), closedBy = r["closed_by"] as string,
        })).OrderByDescending(r => r.openedAt).ToList();

        var feed = new List<(DateTime At, object Row)>();
        var logins = new List<TodayLogin>();
        long orders = 0, salesH = 0, errors = 0, newUsers = 0, messages = 0, failedMessages = 0, failedLogins = 0;
        var people = new HashSet<string>();
        foreach (var x in ok)
        {
            var c = x.Client; var cid = Id(c.Id);
            string Key(object? v) => ((v as string) ?? "").Trim().ToLowerInvariant();
            var byLogin = new Dictionary<string, IDictionary<string, object?>>();
            foreach (var u in x.Value.users)
            {
                if (Key(u["email"]) is { Length: > 0 } e) byLogin[e] = u;
                if (Key(u["username"]) is { Length: > 0 } n) byLogin.TryAdd(n, u);
            }
            failedLogins += L(x.Value.failedLogins["n"]);

            /* Signed in another way (a PIN, a refreshed session) with no password step today: the last sign-in time. */
            var named = x.Value.logins.Select(r => Key(r["identifier"])).ToHashSet();
            var extra = x.Value.users.Where(u => Dt(u["last_login_at_utc"]) >= start && !named.Contains(Key(u["email"])) && !named.Contains(Key(u["username"])))
                .Select(u => (IDictionary<string, object?>)new Dictionary<string, object?>
                    { ["identifier"] = (u["email"] as string) ?? (u["username"] as string), ["ip_address"] = null, ["attempted_at_utc"] = u["last_login_at_utc"] });
            foreach (var group in x.Value.logins.Concat(extra).GroupBy(r => Key(r["identifier"])))
            {
                var u = byLogin.GetValueOrDefault(group.Key);
                var name = (u?["name_en"] as string) ?? group.Key;
                var times = group.Select(r => Dt(r["attempted_at_utc"])!.Value).OrderBy(t => t).ToList();
                people.Add($"{cid}:{group.Key}");
                logins.Add(new TodayLogin(cid, c.Name, name, group.Key, u?["role_id"] as string, times[0], times[^1], times.Count, group.First()["ip_address"] as string));
                foreach (var r in group)
                    feed.Add((Dt(r["attempted_at_utc"])!.Value, new { kind = "login", clientId = cid, client = c.Name, title = $"{name} signed in",
                        detail = r["ip_address"] as string, at = Dt(r["attempted_at_utc"]) }));
            }

            foreach (var o in x.Value.orders)
            {
                var voided = (o["status"] as string) == "voided";
                if (!voided) { orders++; salesH += L(o["total_h"]); }
                feed.Add((Dt(o["sold_at_utc"])!.Value, new { kind = voided ? "void" : "order", clientId = cid, client = c.Name,
                    title = $"{(voided ? "Cancelled" : "Order")} #{L(o["order_no"])} · invoice {L(o["invoice_no"])}",
                    detail = $"SAR {L(o["total_h"]) / 100.0:0.00}{(o["cashier_name"] is string by ? $" · {by}" : "")}", at = Dt(o["sold_at_utc"]) }));
            }

            foreach (var u in x.Value.users.Where(u => Dt(u["created_at_utc"]) >= start))
            {
                newUsers++;
                feed.Add((Dt(u["created_at_utc"])!.Value, new { kind = "user", clientId = cid, client = c.Name,
                    title = $"New user {u["name_en"]}", detail = $"{u["role_id"]}{(u["created_by"] is string cb ? $" · by {cb}" : "")}", at = Dt(u["created_at_utc"]) }));
            }

            foreach (var e in x.Value.errors)
            {
                errors++;
                feed.Add((Dt(e["occurred_at_utc"])!.Value, new { kind = "error", clientId = cid, client = c.Name,
                    title = $"{e["status_code"]} on {e["http_method"]} {e["api_path"]}", detail = (e["error_message"] as string) ?? (e["current_page"] as string), at = Dt(e["occurred_at_utc"]) }));
            }

            foreach (var m in x.Value.messages)
            {
                messages++;
                var bad = (m["status"] as string) is "failed" or "skipped";
                if (bad) failedMessages++;
                feed.Add((Dt(m["created_at_utc"])!.Value, new { kind = bad ? "messageFailed" : "message", clientId = cid, client = c.Name,
                    title = $"{((m["channel"] as string) == "sms" ? "SMS" : "Email")} {m["event"]} to {m["recipient"]}", detail = (m["error"] as string) ?? (m["status"] as string), at = Dt(m["created_at_utc"]) }));
            }
        }

        /* Clients set up today (control database). */
        long newClients = 0;
        await using (var cc = await control.OpenAsync(ct))
        {
            var rows = (await control.Query(cc).Query("control.tenant").Where("created_at_utc", ">=", start).Select("tenant_id", "name", "created_at_utc", "registered_by")
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            foreach (var r in rows.Where(r => clientId is null || L(r["tenant_id"]) == clientId))
            {
                newClients++;
                feed.Add((Dt(r["created_at_utc"])!.Value, new { kind = "client", clientId = Id(L(r["tenant_id"])), client = r["name"] as string,
                    title = $"New client {r["name"]}", detail = r["registered_by"] as string, at = Dt(r["created_at_utc"]) }));
            }
        }

        return Results.Ok(new
        {
            day = riyadhNow.ToString("yyyy-MM-dd"),
            totals = new { logins = logins.Sum(l => l.Count), people = people.Count, failedLogins, orders, salesH, newUsers, errors, messages, failedMessages, newClients },
            logins = logins.OrderByDescending(l => l.Last).ToList(),
            sessions,
            feed = feed.OrderByDescending(f => f.At).Take(300).Select(f => f.Row).ToList(),
            unreachable = failed,
        });
    }

    /* ══════════════════════════════════════ client logo ══ */

    private static async Task<IResult> ClientLogoAsync(long id, ControlStore control, IDb db, CancellationToken ct)
    {
        var client = (await ClientsAsync(control, id, ct)).FirstOrDefault();
        if (client is null) return Results.NotFound();
        TenantContext.Current = client.Tenant;
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var logo = await PosApi.Features.Access.LogoStore.ReadAsync(db, conn, ct);
            return logo is null ? Results.NoContent() : Results.File(logo.Value.Bytes, logo.Value.Type);
        }
        catch { return Results.NoContent(); }
        finally { TenantContext.Current = null; }
    }

    /* ══════════════════════════════════════ email / SMS accounts per client ══ */

    private static async Task<IResult> SaveMessagingAsync(long tenantId, PosApi.Features.Notifications.MessagingProfile body, PosApi.Features.Notifications.MessagingStore m,
        ControlStore control, ICurrentUser user, HttpContext http, CancellationToken ct)
    {
        var useDefault = tenantId != 0 && body.UseDefault;
        if (!useDefault && body.EmailEnabled)
        {
            if (string.IsNullOrWhiteSpace(body.SmtpHost)) return Fail(422, "smtp_host", "Enter the SMTP host, e.g. smtp.resend.com.");
            if (body.SmtpPort is null or < 1 or > 65535) return Fail(422, "smtp_port", "Enter the SMTP port, e.g. 465.");
            if (string.IsNullOrWhiteSpace(body.FromEmail) || !body.FromEmail.Contains('@')) return Fail(422, "from_email", "Enter the From address on your verified sending domain.");
        }
        if (!useDefault && body.SmsEnabled)
        {
            if (body.SmsProvider is not ("taqnyat" or "unifonic" or "msegat")) return Fail(422, "sms_provider", "Choose an SMS provider.");
            if (string.IsNullOrWhiteSpace(body.SmsSender)) return Fail(422, "sms_sender", "Enter the approved sender name.");
        }
        await m.SaveAsync(tenantId, body, user.Username, ct);
        var audit = await ConsoleEndpoints.Record(control, tenantId == 0 ? null : tenantId, "messaging.save", tenantId == 0 ? "Changed the default email/SMS account" : "Changed the client's email/SMS account",
            null, useDefault ? "uses the default" : $"email {(body.EmailEnabled ? body.SmtpHost : "off")}, sms {(body.SmsEnabled ? body.SmsProvider : "off")}", null, user, http, ct);
        return Results.Ok(new { ok = true, audit, profile = await m.GetAsync(tenantId, ct) });
    }

    private static async Task<IResult> MessagingTestAsync(TenantInfo? tenant, PosApi.Features.Notifications.TestBody body, HttpContext http, CancellationToken ct)
    {
        TenantContext.Current = tenant;
        try
        {
            var n = http.RequestServices.GetRequiredService<PosApi.Features.Notifications.Notifier>();
            var results = new List<object>();
            if (!string.IsNullOrWhiteSpace(body.Email))
            {
                var business = tenant is null ? "Nazad" : await n.BusinessNameAsync(ct);
                var (subject, html) = PosApi.Features.Notifications.EmailTemplates.Test(business, tenant is null ? "the default account" : "this client's account");
                var r = await n.EmailAsync("test", body.Email.Trim(), subject, html, "Ayn test", ct);
                results.Add(new { channel = "email", r.Ok, r.Status, r.Error });
            }
            if (!string.IsNullOrWhiteSpace(body.Mobile))
            {
                var r = await n.SmsAsync("test", body.Mobile.Trim(), "Test SMS from Nazad / رسالة تجريبية", "Ayn test", ct);
                results.Add(new { channel = "sms", r.Ok, r.Status, r.Error });
            }
            return Results.Ok(results);
        }
        finally { TenantContext.Current = null; }
    }

    /* ══════════════════════════════════════ every email / SMS sent by every client ══ */

    private static async Task<IResult> NotificationLogAsync(ControlStore control, IDb db, long? clientId, string? status, string? channel, int? days, int? take, string? account, string? kind, string? q, CancellationToken ct)
    {
        var n = Math.Clamp(take ?? 300, 1, 2000);
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 30, 1, 365));
        var clients = await ClientsAsync(control, clientId, ct);
        if (string.Equals(account, "default", StringComparison.OrdinalIgnoreCase))
        {
            /* Only clients that send with the default account: no account of their own, or set to use the default. */
            await using var cc = await control.OpenAsync(ct);
            var own = (await control.Query(cc).Query("control.messaging_profile").Where("tenant_id", ">", 0).Where("use_default", false).Select("tenant_id")
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(r => L(r["tenant_id"])).ToHashSet();
            clients = clients.Where(c => !own.Contains(c.Id)).ToList();
        }
        var (ok, failed) = await EachAsync(db, clients, (cl, conn) => Rows(db, conn, f =>
            f.Query("core.notification_log").Where("created_at_utc", ">=", since).OrderByDesc("log_id").Limit(5000), ct), ct);
        var all = ok.SelectMany(x => x.Value.Select(r => new
        {
            clientId = x.Client.Id.ToString(CultureInfo.InvariantCulture), client = x.Client.Name,
            channel = r["channel"] as string, @event = r["event"] as string, recipient = r["recipient"], subject = r["subject"], status = r["status"] as string,
            error = r["error"], reference = r["reference"], provider = r["provider"], providerId = r["provider_id"], at = Dt(r["created_at_utc"]), durationMs = r["duration_ms"],
        })).ToList();
        object Count(IEnumerable<dynamic> xs) { var l = xs.ToList(); return new { total = l.Count, sent = l.Count(i => i.status == "sent"), failed = l.Count(i => i.status == "failed"), skipped = l.Count(i => i.status == "skipped") }; }
        /* Search: recipient, subject, reference (an order or invoice number) or the reason it failed. */
        bool Hit(object? v) => v is string str && str.Contains(q!.Trim(), StringComparison.OrdinalIgnoreCase);
        var filtered = all.Where(i => (string.IsNullOrWhiteSpace(status) || i.status == status) && (string.IsNullOrWhiteSpace(channel) || i.channel == channel)
                && (string.IsNullOrWhiteSpace(kind) || i.@event == kind)
                && (string.IsNullOrWhiteSpace(q) || Hit(i.recipient) || Hit(i.subject) || Hit(i.reference) || Hit(i.error))).ToList();
        var items = filtered.OrderByDescending(x => x.at).Take(n).ToList();
        var sentMs = filtered.Where(i => i.status == "sent" && i.durationMs is not null).Select(i => Convert.ToDouble(i.durationMs, CultureInfo.InvariantCulture)).OrderBy(x => x).ToList();
        return Results.Ok(new
        {
            days = days ?? 30,
            totals = new { email = Count(all.Where(i => i.channel == "email")), sms = Count(all.Where(i => i.channel == "sms")), all = Count(all) },
            /* kept for older screens */
            sent = all.Count(i => i.status == "sent"),
            perClient = all.GroupBy(i => (i.clientId, i.client)).Select(g => new
            {
                g.Key.clientId, g.Key.client, email = Count(g.Where(i => i.channel == "email")), sms = Count(g.Where(i => i.channel == "sms")),
                lastAt = g.Max(i => i.at), lastFailure = g.Where(i => i.status == "failed").OrderByDescending(i => i.at).Select(i => i.error).FirstOrDefault(),
            }).OrderByDescending(x => x.lastAt).ToList(),
            byEvent = all.GroupBy(i => i.@event).Select(g => new { @event = g.Key, total = g.Count(), failed = g.Count(i => i.status == "failed") }).ToList(),
            /* For the filtered set: how many, how fast, and the reasons things failed (grouped, most common first). */
            matched = Count(filtered),
            speed = new { medianMs = sentMs.Count == 0 ? (double?)null : sentMs[sentMs.Count / 2], slowestMs = sentMs.Count == 0 ? (double?)null : sentMs[^1] },
            reasons = filtered.Where(i => i.status != "sent" && i.error is string).GroupBy(i => (string)i.error!)
                .Select(g => new { reason = g.Key, count = g.Count(), lastAt = g.Max(i => i.at), channel = g.First().channel }).OrderByDescending(x => x.count).Take(10).ToList(),
            items, unreachable = failed,
        });
    }

    /* ══════════════════════════════════════ check-up: is anything wrong? ══ */

    private static async Task<IResult> CheckupAsync(ControlStore control, IDb db, ServerSampler sampler, CancellationToken ct)
    {
        var checks = new List<object>();
        void Add(string area, string name, string status, string detail, string? fix = null, string? to = null) => checks.Add(new { area, name, status, detail, fix, to });
        var load = await sampler.ReadAsync(ct);
        Add("Server", "CPU", load.CpuPct >= 90 ? "fail" : load.CpuPct >= 70 ? "warn" : "pass", $"{load.CpuPct}% used by the API", "Find the slow requests on API performance.", "/superadmin/audit/api");
        Add("Server", "Memory", load.MemoryPct >= 90 ? "fail" : load.MemoryPct >= 75 ? "warn" : "pass", $"{load.MemoryPct}% of the server's memory in use");
        Add("Server", "Disk space", load.DiskFreePct <= 8 ? "fail" : load.DiskFreePct <= 15 ? "warn" : "pass", $"{load.DiskFreePct}% free", "Delete old backups and logs in C:\\Project\\POS, or add disk space.", "/superadmin/platform/usage");
        Add("Server", "Database connections", load.DbConnections >= 85 ? "fail" : load.DbConnections >= 60 ? "warn" : load.DbConnections < 0 ? "warn" : "pass", load.DbConnections < 0 ? "Could not be read" : $"{load.DbConnections} open");
        var latest = PosApi.Data.Migrations.SchemaMigrator.LatestClientVersion();
        await using var c = await control.OpenAsync(ct);
        var tenants = (await control.Query(c).Query("control.tenant").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var clients = await ClientsAsync(control, null, ct);
        var (ok, failed) = await EachAsync(db, clients, async (cl, conn) => new
        {
            fails = (await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", DateTime.UtcNow.AddHours(-24)).Where("status_code", ">=", 500).SelectRaw("COUNT(*) AS n"), ct)).First(),
            slow = (await Rows(db, conn, f => f.Query("audit.query_timing").Where("occurred_at_utc", ">=", DateTime.UtcNow.AddHours(-24)).Where("duration_ms", ">=", 1000).SelectRaw("COUNT(*) AS n"), ct)).First(),
            zatca = (await Rows(db, conn, f => f.Query("core.zatca_setup").Select("status", "last_error"), ct)).FirstOrDefault(),
            openLong = (await Rows(db, conn, f => f.Query("sales.restaurant_session").WhereNull("closed_at_utc").Where("opened_at_utc", "<", DateTime.UtcNow.AddHours(-20)).SelectRaw("COUNT(*) AS n"), ct)).First(),
        }, ct);
        foreach (var f in failed) Add("Databases", $"{((dynamic)f).client}: database", "fail", $"Cannot be reached: {((dynamic)f).error}", "Check the database server and the client's database details.", $"/superadmin/clients/{((dynamic)f).clientId}");
        foreach (var x in ok)
        {
            var t = tenants.First(r => L(r["tenant_id"]) == x.Client.Id);
            var behind = t["schema_version"] is null || L(t["schema_version"]) < latest;
            Add("Databases", $"{x.Client.Name}: version", behind ? "warn" : "pass", behind ? $"Database v{t["schema_version"] ?? "—"}, latest is v{latest}" : $"Up to date (v{latest})", behind ? "Open the client and press Update database, or redeploy the API." : null, $"/superadmin/clients/{x.Client.Id}");
            var fails = L(x.Value.fails["n"]);
            Add("APIs", $"{x.Client.Name}: server errors (24 h)", fails > 20 ? "fail" : fails > 0 ? "warn" : "pass", $"{fails} failed with a server error", fails > 0 ? "See what failed and why." : null, "/superadmin/audit/failures");
            var slow = L(x.Value.slow["n"]);
            Add("APIs", $"{x.Client.Name}: very slow queries (24 h)", slow > 10 ? "fail" : slow > 0 ? "warn" : "pass", $"{slow} queries took over a second", slow > 0 ? "Open SQL performance for the statements." : null, "/superadmin/audit/sql");
            var z = x.Value.zatca;
            var zs = z?["status"] as string;
            Add("ZATCA", $"{x.Client.Name}: e-invoicing", z?["last_error"] is string ? "fail" : zs == "live" ? "pass" : "warn",
                z?["last_error"] as string ?? (zs == "live" ? "Live with ZATCA" : zs is null ? "Not started" : $"In progress ({zs})"), zs == "live" ? null : "Finish the setup on ZATCA phase 2.", "/superadmin/zatca");
            var longOpen = L(x.Value.openLong["n"]);
            if (longOpen > 0) Add("Operations", $"{x.Client.Name}: session left open", "warn", $"{longOpen} session(s) open for more than 20 hours", "Ask the client to close the day.", "/superadmin/sessions");
            var ends = Dt(t["subscription_ends"]);
            if (ends is not null && ends < DateTime.UtcNow.AddDays(14))
                Add("Subscriptions", $"{x.Client.Name}: subscription", ends < DateTime.UtcNow ? "fail" : "warn", ends < DateTime.UtcNow ? $"Ended {ends:dd.MM.yyyy}" : $"Ends {ends:dd.MM.yyyy}", "Renew it on the client's Subscription tab.", $"/superadmin/clients/{x.Client.Id}");
        }
        var openErrors = await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where("resolved", false).CountAsync<int>(cancellationToken: ct);
        Add("Errors", "Open errors", openErrors > 20 ? "fail" : openErrors > 0 ? "warn" : "pass", $"{openErrors} not yet resolved", openErrors > 0 ? "Look through the Errors page and mark fixed ones as resolved." : null, "/superadmin/errors");
        var expiring = (await control.Query(c).Query("control.admin_user").Where("is_active", true).WhereNotNull("expires_on").Where("expires_on", "<", DateTime.UtcNow.Date.AddDays(7)).Select("name", "expires_on").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        foreach (var a in expiring) Add("Administrators", $"{a["name"]}: account end date", "warn", $"Ends {a["expires_on"]:dd.MM.yyyy}", "Extend it under Administrators if they still need access.", "/superadmin/settings");
        var list = checks.Cast<dynamic>().ToList();
        return Results.Ok(new
        {
            at = DateTime.UtcNow, version = PosApi.Common.AppVersion.Number,
            totals = new { pass = list.Count(x => x.status == "pass"), warn = list.Count(x => x.status == "warn"), fail = list.Count(x => x.status == "fail") },
            checks,
        });
    }

    /* ══════════════════════════════════════ calendar: one cell per day ══ */

    private static async Task<IResult> CalendarAsync(ControlStore control, IDb db, string? month, long? clientId, CancellationToken ct)
    {
        var first = DateTime.TryParseExact((month ?? "") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var m)
            ? m : new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var next = first.AddMonths(1);
        var (ok, failed) = await EachAsync(db, await ClientsAsync(control, clientId, ct), async (cl, conn) => new
        {
            sales = await Rows(db, conn, f => f.Query("sales.sale").Where("sold_at_utc", ">=", first).Where("sold_at_utc", "<", next).Select("sold_at_utc", "status", "total_h").Limit(200000), ct),
            logins = await LoginRows(db, conn, first, 100000, ct),
            fails = await Rows(db, conn, f => f.Query("audit.request_timing").Where("occurred_at_utc", ">=", first).Where("occurred_at_utc", "<", next).Where("status_code", ">=", 500).Select("occurred_at_utc").Limit(100000), ct),
        }, ct);
        await using var c = await control.OpenAsync(ct);
        var errors = (await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where("first_at_utc", ">=", first).Where("first_at_utc", "<", next).Select("tenant_id", "first_at_utc").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Where(e => clientId is null || L(e["tenant_id"]) == clientId).ToList();
        /* Days are Saudi days (UTC+3), the way clients see them. */
        static DateTime Day(object? at) => (Dt(at) ?? DateTime.MinValue).AddHours(3).Date;
        var days = Enumerable.Range(0, (next - first).Days).Select(i => first.AddDays(i)).Select(d =>
        {
            var sales = ok.SelectMany(x => x.Value.sales).Where(s => Day(s["sold_at_utc"]) == d).ToList();
            return new
            {
                date = d.ToString("yyyy-MM-dd"),
                orders = sales.Count(s => (string)s["status"]! != "voided"), salesH = sales.Where(s => (string)s["status"]! != "voided").Sum(s => L(s["total_h"])),
                voids = sales.Count(s => (string)s["status"]! == "voided"),
                logins = ok.SelectMany(x => x.Value.logins).Count(l => (bool)l["succeeded"]! && Day(l["attempted_at_utc"]) == d),
                failedLogins = ok.SelectMany(x => x.Value.logins).Count(l => !(bool)l["succeeded"]! && Day(l["attempted_at_utc"]) == d),
                apiFailures = ok.SelectMany(x => x.Value.fails).Count(f => Day(f["occurred_at_utc"]) == d),
                errors = errors.Count(e => Day(e["first_at_utc"]) == d),
            };
        }).ToList();
        return Results.Ok(new { month = first.ToString("yyyy-MM"), days, unreachable = failed });
    }

    /* ══════════════════════════════════════ search across everything ══ */

    private static async Task<IResult> FindAsync(string? q, ControlStore control, IDb db, CancellationToken ct)
    {
        var needle = (q ?? "").Trim();
        if (needle.Length < 2) return Results.Ok(new { groups = Array.Empty<object>() });
        var low = needle.ToLowerInvariant();
        var groups = new List<object>();
        await using var c = await control.OpenAsync(ct);
        var tenants = (await control.Query(c).Query("control.tenant").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        bool Hit(object? v) => v?.ToString()?.ToLowerInvariant().Contains(low) == true;
        var latest = PosApi.Data.Migrations.SchemaMigrator.LatestClientVersion();

        /* Clients: name, address, CR, VAT, GUID, contact. Each shows its database version. */
        var clientHits = tenants.Where(t => Hit(t["name"]) || Hit(t["slug"]) || Hit(t["name_ar"]) || Hit(t["cr_number"]) || Hit(t["vat_number"]) || Hit(t["client_guid"])
            || Hit(t["contact_email"]) || Hit(t["contact_phone"]) || Hit(t["contact_name"]) || Hit(t["city"])).Take(8).Select(t => new
            {
                kind = "client", title = (string)t["name"]!, to = $"/superadmin/clients/{t["tenant_id"]}",
                subtitle = $"{t["slug"]}.{control.Options.RootDomain} · {(t["plan_code"] as string) ?? "—"} · {t["status"]} · database v{t["schema_version"] ?? "—"}{(t["schema_version"] is null || L(t["schema_version"]) < latest ? " (update needed)" : "")}",
            }).ToList();
        if (clientHits.Count > 0) groups.Add(new { group = "Clients", items = clientHits });

        /* Versions: "version", "update" or "outdated" lists every client's database version. */
        if (new[] { "version", "update", "outdated", "upgrade" }.Any(w => low.Contains(w)))
            groups.Add(new
            {
                group = "Versions", items = tenants.OrderBy(t => L(t["schema_version"])).Select(t => new
                {
                    kind = "version", title = $"{t["name"]}: database v{t["schema_version"] ?? "not prepared"}", to = $"/superadmin/clients/{t["tenant_id"]}",
                    subtitle = t["schema_version"] is not null && L(t["schema_version"]) >= latest ? "Up to date" : $"Behind — latest is v{latest}",
                }).ToList(),
            });

        /* Health: "health", "slow", "down", "load". */
        if (new[] { "health", "slow", "down", "load", "cpu", "memory", "disk", "status" }.Any(w => low.Contains(w)))
            groups.Add(new
            {
                group = "Health check", items = new object[]
                {
                    new { kind = "health", title = "System health", subtitle = "Application, API, databases, sign-ins", to = "/superadmin/platform/health" },
                    new { kind = "health", title = "Server load", subtitle = "CPU, memory, disk, connections — today vs yesterday vs last week", to = "/superadmin/platform/usage" },
                    new { kind = "health", title = "Slow API calls", subtitle = "Every endpoint's speed", to = "/superadmin/audit/api" },
                    new { kind = "health", title = "Slow SQL queries", subtitle = "Which query, how long", to = "/superadmin/audit/sql" },
                },
            });

        /* Bugs: open errors whose message, page or client matches. */
        var errors = (await control.Query(c).Query("control.error_log").WhereNotNull("tenant_id").Where("app", "<>", "ayn").Where(w => w.WhereLike("message", $"%{needle}%").OrWhereLike("url", $"%{needle}%"))
            .OrderByDesc("last_at_utc").Limit(6).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        if (errors.Count > 0)
            groups.Add(new
            {
                group = "Errors", items = errors.Select(e => new
                {
                    kind = "error", title = (string)e["message"]!, to = "/superadmin/errors",
                    subtitle = $"{e["source"]} · seen {e["occurrences"]}× · {(e["resolved"] is true ? "resolved" : "open")} · {e["url"]}",
                }).ToList(),
            });

        /* Orders: an invoice number is looked up in every client. */
        if (long.TryParse(needle.TrimStart('#'), out var invoice))
        {
            var (ok, _) = await EachAsync(db, await ClientsAsync(control, null, ct), (cl, conn) => Rows(db, conn, f => f.Query("sales.sale").Where("invoice_no", invoice)
                .Select("invoice_no", "order_no", "status", "total_h", "cashier_name", "sold_at_utc"), ct), ct);
            var orders = ok.SelectMany(x => x.Value.Select(s => new
            {
                kind = "order", title = $"Invoice {s["invoice_no"]} at {x.Client.Name}", to = $"/superadmin/clients/{x.Client.Id}",
                subtitle = $"{s["status"]} · {L(s["total_h"]) / 100.0:0.00} SAR · {s["cashier_name"]} · {Dt(s["sold_at_utc"]):dd MMM HH:mm}",
            })).ToList();
            if (orders.Count > 0) groups.Add(new { group = "Orders", items = orders });
        }

        /* People: client users by name, username, email or phone. */
        if (needle.Length >= 3)
        {
            var (ok, _) = await EachAsync(db, await ClientsAsync(control, null, ct), (cl, conn) => Rows(db, conn, f => f.Query("core.app_user")
                .Where(w => w.WhereLike("name_en", $"%{needle}%").OrWhereLike("username", $"%{needle}%").OrWhereLike("email", $"%{needle}%").OrWhereLike("phone", $"%{needle}%"))
                .Select("name_en", "username", "role_id", "status").Limit(5), ct), ct);
            var people = ok.SelectMany(x => x.Value.Select(u => new
            {
                kind = "user", title = $"{u["name_en"] ?? u["username"]}", to = $"/superadmin/clients/{x.Client.Id}",
                subtitle = $"{x.Client.Name} · {u["role_id"]} · {u["username"]} · {u["status"]}",
            })).Take(8).ToList();
            if (people.Count > 0) groups.Add(new { group = "Users", items = people });
        }

        /* Pages: jump to a screen by its name. */
        var screens = new (string Title, string To, string Words)[]
        {
            ("Revenue", "/superadmin/revenue", "revenue money payments mrr arr"), ("ZATCA", "/superadmin/zatca", "zatca fatoora einvoice qr"),
            ("Sessions", "/superadmin/sessions", "session open close shift day"), ("Order speed", "/superadmin/orders/speed", "order speed print kitchen time"),
            ("Errors", "/superadmin/errors", "error bug crash exception"), ("Client activity", "/superadmin/analytics/activity", "activity login sign"),
            ("Recent activity", "/superadmin/audit/activity", "recent activity audit"), ("New client", "/superadmin/clients/new", "new client add create"),
        };
        var screenHits = screens.Where(s => s.Words.Split(' ').Any(w => w.StartsWith(low, StringComparison.Ordinal) || low.Contains(w))).Select(s => new { kind = "page", title = s.Title, subtitle = "Open screen", to = s.To }).ToList();
        if (screenHits.Count > 0) groups.Add(new { group = "Screens", items = screenHits });

        return Results.Ok(new { groups });
    }
}

public sealed record SmsEventsBody(string[]? SmsEvents);
