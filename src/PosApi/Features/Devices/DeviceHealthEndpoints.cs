using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using PosApi.Auth;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Devices;

/// <summary>
/// Silent device health. Every till, phone and browser that is signed in posts a short report (every few minutes,
/// and at once when Ayn pings it). The answer says whether Ayn asked for a fresh report and how often to report.
/// Stored in the control database, so Ayn sees every client's devices in one place.
/// </summary>
public static class DeviceHealthEndpoints
{
    private const int MaxBytes = 64 * 1024;

    public static void MapDeviceHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/devices/health", async (JsonObject body, ControlStore control, IOptions<TenancyOptions> tenancy, ICurrentUser user, CancellationToken ct) =>
        {
            var tenant = TenantContext.Current;
            if (!tenancy.Value.IsMulti || tenant is null) return Results.Ok(new { ping = false, everySeconds = 300 });
            var deviceId = (body["deviceId"]?.ToString() ?? "").Trim();
            if (deviceId.Length is < 8 or > 64) return Results.BadRequest(new { code = "bad_device", messageEn = "Missing device id." });
            var json = body.ToJsonString();
            if (json.Length > MaxBytes) return Results.Json(new { code = "too_large" }, statusCode: 413);

            string? S(string k, int max) { var v = body[k]?.ToString(); return string.IsNullOrWhiteSpace(v) ? null : v.Length > max ? v[..max] : v; }
            var now = DateTime.UtcNow;
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var row = (await q.Query("control.device_health").Where("tenant_id", tenant.Id).Where("device_id", deviceId).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            var values = new Dictionary<string, object?>
            {
                ["channel"] = S("channel", 20), ["device_name"] = S("deviceName", 160), ["app_version"] = S("appVersion", 30),
                ["web_version"] = S("webVersion", 30), ["user_name"] = user.Username, ["report_json"] = json, ["last_seen_utc"] = now,
            };
            var pinged = row?["ping_requested_utc"] is DateTime asked && (row["ping_answered_utc"] is not DateTime answered || answered < asked);
            if (pinged && body["reason"]?.ToString() == "ping") values["ping_answered_utc"] = now;
            if (row is null)
            {
                values["tenant_id"] = tenant.Id; values["device_id"] = deviceId; values["first_seen_utc"] = now;
                await q.Query("control.device_health").InsertAsync(values, cancellationToken: ct);
            }
            else await q.Query("control.device_health").Where("tenant_id", tenant.Id).Where("device_id", deviceId).UpdateAsync(values, cancellationToken: ct);

            /* Asked for a report and not answered yet: report again now; then every 15 s for a while after a ping. */
            var stillPinged = pinged && body["reason"]?.ToString() != "ping";
            var recentPing = row?["ping_requested_utc"] is DateTime at && now - at < TimeSpan.FromMinutes(2);
            return Results.Ok(new { ping = stillPinged, everySeconds = recentPing ? 15 : 300 });
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Devices");
    }

    /* ── Ayn ─────────────────────────────────────────────────────────────────────────────────────────────── */

    public static async Task<IResult> ListAsync(ControlStore control, long? clientId, int? days, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 30, 1, 365));
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var names = (await q.Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => Convert.ToInt64(r["tenant_id"]), r => r["name"] as string);
        var query = q.Query("control.device_health").Where("last_seen_utc", ">=", since).OrderByDesc("last_seen_utc").Limit(2000);
        if (clientId is not null) query = query.Where("tenant_id", clientId.Value);
        var rows = (await query.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        var now = DateTime.UtcNow;
        return Results.Ok(rows.Select(r =>
        {
            JsonNode? report = null;
            try { report = JsonNode.Parse(r["report_json"] as string ?? "null"); } catch { report = null; }
            var seen = Utc(r["last_seen_utc"]);
            var tenantId = Convert.ToInt64(r["tenant_id"]);
            return new
            {
                clientId = tenantId.ToString(System.Globalization.CultureInfo.InvariantCulture), client = names.GetValueOrDefault(tenantId), deviceId = r["device_id"] as string,
                channel = r["channel"] as string, deviceName = r["device_name"] as string, appVersion = r["app_version"] as string, webVersion = r["web_version"] as string,
                user = r["user_name"] as string, firstSeenAt = Utc(r["first_seen_utc"]), lastSeenAt = seen,
                online = seen is not null && now - seen.Value < TimeSpan.FromMinutes(7),
                pingRequestedAt = Utc(r["ping_requested_utc"]), pingAnsweredAt = Utc(r["ping_answered_utc"]), report,
            };
        }));
    }

    public static async Task<IResult> PingAsync(long clientId, string deviceId, ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var n = await control.Query(c).Query("control.device_health").Where("tenant_id", clientId).Where("device_id", deviceId)
            .UpdateAsync(new Dictionary<string, object?> { ["ping_requested_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        return n == 0 ? Results.NotFound() : Results.Ok(new { asked = true, note = "The device reports within a minute when it is online." });
    }

    private static DateTime? Utc(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
}
