using PosApi.Auth;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Notifications;

public sealed record TestBody(string? Email, string? Mobile);

public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/notifications").WithTags("Notifications");

        g.MapGet("/settings", async (Notifier n, CancellationToken ct) =>
            Results.Ok(new { settings = await n.SettingsAsync(ct), emailConfigured = n.EmailConfigured, smsConfigured = false }))
            .RequireAuthorization(PermissionPolicy.For("settings.view"));

        g.MapPut("/settings", async (NotificationSettings body, Notifier n, ICurrentUser user, CancellationToken ct) =>
        {
            var bad = Notifier.Split(body.NewOrderEmails).FirstOrDefault(e => !e.Contains('@') || !e.Contains('.'));
            if (bad is not null) return Results.Json(new { code = "bad_email", messageEn = $"'{bad}' is not an email address.", messageAr = "عنوان بريد غير صحيح." }, statusCode: 422);
            await n.SaveSettingsAsync(body, user.Username, ct);
            return Results.Ok(new { settings = body });
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));

        g.MapPost("/test", async (TestBody body, Notifier n, CancellationToken ct) =>
        {
            var s = await n.SettingsAsync(ct);
            var results = new List<object>();
            if (!string.IsNullOrWhiteSpace(body.Email))
            {
                var r = await n.EmailAsync("test", body.Email.Trim(), "Test email from Nazad",
                    Notifier.Wrap("Email is working", "This is a test message from your POS.", "البريد يعمل", "هذه رسالة تجريبية من نقطة البيع."), "test", ct, s.SenderName);
                results.Add(new { channel = "email", r.Ok, r.Status, r.Error });
            }
            if (!string.IsNullOrWhiteSpace(body.Mobile))
            {
                var r = await n.SmsAsync("test", body.Mobile.Trim(), "Test SMS from Nazad", "test", ct);
                results.Add(new { channel = "sms", r.Ok, r.Status, r.Error });
            }
            return Results.Ok(results);
        }).RequireAuthorization(PermissionPolicy.For("settings.edit"));

        g.MapGet("/log", async (IDb db, string? status, string? channel, int? take, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn).Query("core.notification_log").OrderByDesc("log_id").Limit(Math.Clamp(take ?? 200, 1, 1000));
            if (!string.IsNullOrWhiteSpace(status)) q = q.Where("status", status);
            if (!string.IsNullOrWhiteSpace(channel)) q = q.Where("channel", channel);
            var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().Select(r => new
            {
                id = Convert.ToInt64(r["log_id"]), channel = r["channel"], @event = r["event"], recipient = r["recipient"], subject = r["subject"],
                status = r["status"], provider = r["provider"], providerId = r["provider_id"], error = r["error"], reference = r["reference"],
                at = r["created_at_utc"] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : (DateTime?)null, durationMs = r["duration_ms"],
            });
            return Results.Ok(rows);
        }).RequireAuthorization(PermissionPolicy.For("settings.view"));
    }
}
