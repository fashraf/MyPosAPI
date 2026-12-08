using System.Collections.Concurrent;
using System.Globalization;
using PosApi.Auth;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Settings;

public sealed record QrSizeBody(int? WidthPx, int? HeightPx);

/// <summary>
/// Settings Ayn makes once for every client. Today: the receipt QR size (px). A printer's own size in POSMAIN, when set,
/// still wins for that printer.
/// </summary>
public static class PlatformSettings
{
    public const string QrSizeKey = "receipt.qr_size_px";
    public const int QrMin = 120, QrMax = 560;
    private static readonly ConcurrentDictionary<string, (string? Value, DateTime At)> Cache = new();
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    public static async Task<string?> GetAsync(ControlStore control, string key, CancellationToken ct)
    {
        if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheFor) return hit.Value;
        string? value = null;
        try
        {
            await using var c = await control.OpenAsync(ct);
            value = await control.Query(c).Query("control.platform_setting").Where("setting_key", key).Select("value").FirstOrDefaultAsync<string?>(cancellationToken: ct);
        }
        catch (Exception) { /* single-business mode or no control database: no platform setting */ }
        Cache[key] = (value, DateTime.UtcNow);
        return value;
    }

    public static async Task SetAsync(ControlStore control, string key, string? value, string? who, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.platform_setting");
        if (value is null) await q.Where("setting_key", key).DeleteAsync(cancellationToken: ct);
        else if (await q.Clone().Where("setting_key", key).UpdateAsync(new Dictionary<string, object?> { ["value"] = value, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who }, cancellationToken: ct) == 0)
            await q.InsertAsync(new Dictionary<string, object?> { ["setting_key"] = key, ["value"] = value, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who }, cancellationToken: ct);
        Cache.TryRemove(key, out _);
    }

    public static async Task<int?> QrSizeAsync(ControlStore control, CancellationToken ct) =>
        int.TryParse(await GetAsync(control, QrSizeKey, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    public static void MapPlatformSettings(this IEndpointRouteBuilder app)
    {
        var sa = app.MapGroup("/api/sa/settings").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        sa.MapGet("/qr", async (ControlStore control, CancellationToken ct) =>
        {
            var n = await QrSizeAsync(control, ct);
            return Results.Ok(new { widthPx = n, heightPx = n, min = QrMin, max = QrMax, defaults = new { paper58 = 256, paper80 = 304 } });
        });
        sa.MapPut("/qr", async (QrSizeBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            /* A QR code is always square: width and height must agree. Empty = each paper's default. */
            if (b.WidthPx is null && b.HeightPx is null) { await SetAsync(control, QrSizeKey, null, u.Username, ct); return Results.Ok(new { widthPx = (int?)null, heightPx = (int?)null }); }
            var w = b.WidthPx ?? b.HeightPx!.Value; var h = b.HeightPx ?? w;
            if (w != h) return Results.Json(new { code = "validation_failed", field = "heightPx", message = "A QR code is square: width and height must be the same.", messageEn = "A QR code is square: width and height must be the same." }, statusCode: 422);
            if (w is < QrMin or > QrMax) return Results.Json(new { code = "validation_failed", field = "widthPx", message = $"Choose between {QrMin} and {QrMax} px.", messageEn = $"Choose between {QrMin} and {QrMax} px." }, statusCode: 422);
            await SetAsync(control, QrSizeKey, w.ToString(CultureInfo.InvariantCulture), u.Username, ct);
            return Results.Ok(new { widthPx = w, heightPx = w });
        });

        /* The public IP this server sends from: what Msegat (and other SMS gateways with an IP whitelist) must have. */
        sa.MapGet("/outbound-ip", async (IHttpClientFactory http, CancellationToken ct) =>
        {
            try
            {
                using var client = http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(6);
                var ip = (await client.GetStringAsync("https://api.ipify.org", ct)).Trim();
                return Results.Ok(new { ip = System.Net.IPAddress.TryParse(ip, out _) ? ip : null });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return Results.Ok(new { ip = (string?)null, error = "Could not look it up from the server right now." }); }
        });

        /* For POSMAIN: the platform's receipt defaults (any signed-in client). */
        app.MapGet("/api/business/print-defaults", async (ControlStore control, CancellationToken ct) =>
            Results.Ok(new { qrSizePx = await QrSizeAsync(control, ct) })).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");
    }
}
