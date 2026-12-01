using PosApi.Auth;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Notifications;

public sealed record TestBody(string? Email, string? Mobile);

/// <summary>POS side: the business chooses what it receives and sees its own message log. Accounts live in Ayn.</summary>
public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/notifications").WithTags("Notifications");

        g.MapGet("/settings", async (Notifier n, CancellationToken ct) =>
        {
            var (email, sms) = await n.ReadyAsync(ct);
            return Results.Ok(new { settings = await n.SettingsAsync(ct), emailConfigured = email, smsConfigured = sms });
        }).RequireAuthorization(PermissionPolicy.For("settings.view"));

        g.MapPut("/settings", async (NotificationSettings body, Notifier n, ICurrentUser user, CancellationToken ct) =>
        {
            var bad = Notifier.Split(body.AlertEmails).FirstOrDefault(e => !e.Contains('@') || !e.Contains('.'));
            if (bad is not null) return Results.Json(new { code = "bad_email", messageEn = $"'{bad}' is not an email address.", messageAr = "عنوان بريد غير صحيح." }, statusCode: 422);
            var badMobile = Notifier.Split(body.AlertMobiles).FirstOrDefault(m => Notifier.Saudi(m).Length < 11);
            if (badMobile is not null) return Results.Json(new { code = "bad_mobile", messageEn = $"'{badMobile}' is not a mobile number.", messageAr = "رقم جوال غير صحيح." }, statusCode: 422);
            await n.SaveSettingsAsync(body, user.Username, ct);
            return Results.Ok(new { settings = await n.SettingsAsync(ct) });
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));

        g.MapGet("/log", async (IDb db, string? status, string? channel, int? take, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            return Results.Ok(await LogRowsAsync(db, conn, status, channel, take ?? 200, ct));
        }).RequireAuthorization(PermissionPolicy.For("settings.view"));
    }

    internal static async Task<List<object>> LogRowsAsync(IDb db, System.Data.Common.DbConnection conn, string? status, string? channel, int take, CancellationToken ct)
    {
        var q = db.Query(conn).Query("core.notification_log").OrderByDesc("log_id").Limit(Math.Clamp(take, 1, 2000));
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where("status", status);
        if (!string.IsNullOrWhiteSpace(channel)) q = q.Where("channel", channel);
        return (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(r => (object)new
        {
            id = Convert.ToInt64(r["log_id"]), channel = r["channel"], @event = r["event"], recipient = r["recipient"], subject = r["subject"],
            status = r["status"], provider = r["provider"], providerId = r["provider_id"], error = r["error"], reference = r["reference"],
            at = r["created_at_utc"] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : (DateTime?)null, durationMs = r["duration_ms"],
        }).ToList();
    }
}
