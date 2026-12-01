using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Notifications;

/// <summary>Which messages a business wants, and to whom. Stored per business (core.notification_settings).</summary>
public sealed record NotificationSettings
{
    public bool EmailEnabled { get; init; } = true;
    public bool SmsEnabled { get; init; }
    public bool OtpEmail { get; init; } = true;
    public bool OtpSms { get; init; }
    public bool ForgotPasswordEmail { get; init; } = true;
    public bool NewOrderEmail { get; init; }
    public bool NewOrderSms { get; init; }
    /// <summary>Who gets "new order" messages (owner, manager…). Comma or line separated.</summary>
    public string NewOrderEmails { get; init; } = "";
    public string NewOrderMobiles { get; init; } = "";
    /// <summary>Name shown as the sender, e.g. the restaurant's name.</summary>
    public string SenderName { get; init; } = "";
    public string ReplyTo { get; init; } = "";
}

/// <summary>Platform email account (Resend). Lives only in server configuration, never in git.</summary>
public sealed class EmailOptions
{
    public string Provider { get; set; } = "resend";
    public string? ApiKey { get; set; }
    public string From { get; set; } = "";
    public string FromName { get; set; } = "Nazad";
    public string ApiUrl { get; set; } = "https://api.resend.com/emails";
}

public sealed record SendResult(bool Ok, string Status, string? ProviderId, string? Error);

/// <summary>
/// Sends email (and, once a provider is chosen, SMS) for a business and writes every attempt to core.notification_log
/// with its result and reason, so "did the code go out?" always has an answer.
/// </summary>
public sealed class Notifier(IDb db, IHttpClientFactory http, Microsoft.Extensions.Options.IOptions<EmailOptions> options, ILogger<Notifier> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private EmailOptions Mail => options.Value;
    public bool EmailConfigured => !string.IsNullOrWhiteSpace(Mail.ApiKey) && !string.IsNullOrWhiteSpace(Mail.From);

    public async Task<NotificationSettings> SettingsAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var json = (await db.Query(conn).Query("core.notification_settings").Where("setting_id", 1).Select("settings_json").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault()?["settings_json"] as string;
            return json is null ? new NotificationSettings() : JsonSerializer.Deserialize<NotificationSettings>(json, Json) ?? new NotificationSettings();
        }
        catch { return new NotificationSettings(); }
    }

    public async Task SaveSettingsAsync(NotificationSettings s, string? who, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        await q.Query("core.notification_settings").Where("setting_id", 1).DeleteAsync(cancellationToken: ct);
        await q.Query("core.notification_settings").InsertAsync(new Dictionary<string, object?>
        {
            ["setting_id"] = 1, ["settings_json"] = JsonSerializer.Serialize(s, Json), ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
        }, cancellationToken: ct);
    }

    public async Task<SendResult> EmailAsync(string evt, string to, string subject, string html, string? reference, CancellationToken ct, string? senderName = null)
    {
        var watch = Stopwatch.StartNew();
        SendResult result;
        if (!EmailConfigured) result = new(false, "failed", null, "Email is not set up on the server (Email:ApiKey / Email:From missing).");
        else if (!to.Contains('@')) result = new(false, "failed", null, $"'{to}' is not an email address.");
        else
        {
            try
            {
                var client = http.CreateClient("resend");
                using var req = new HttpRequestMessage(HttpMethod.Post, Mail.ApiUrl);
                req.Headers.Authorization = new("Bearer", Mail.ApiKey);
                var from = $"{(string.IsNullOrWhiteSpace(senderName) ? Mail.FromName : senderName)} <{Mail.From}>";
                req.Content = JsonContent.Create(new { from, to = new[] { to }, subject, html }, options: Json);
                using var res = await client.SendAsync(req, ct);
                var body = await res.Content.ReadAsStringAsync(ct);
                if (res.IsSuccessStatusCode)
                {
                    string? id = null;
                    try { id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString(); } catch { }
                    result = new(true, "sent", id, null);
                }
                else result = new(false, "failed", null, $"Resend refused it ({(int)res.StatusCode}): {Trim(body, 600)}");
            }
            catch (Exception ex) { result = new(false, "failed", null, $"Could not reach the email service: {ex.Message}"); }
        }
        await LogAsync("email", evt, to, subject, result, reference, (int)watch.ElapsedMilliseconds, ct);
        return result;
    }

    /// <summary>SMS: no provider is connected yet, so the attempt is logged as skipped with the reason.</summary>
    public async Task<SendResult> SmsAsync(string evt, string mobile, string text, string? reference, CancellationToken ct)
    {
        var result = new SendResult(false, "skipped", null, "No SMS provider is connected yet (choose one, e.g. Unifonic or Taqnyat).");
        await LogAsync("sms", evt, mobile, Trim(text, 300), result, reference, 0, ct);
        return result;
    }

    private async Task LogAsync(string channel, string evt, string to, string? subject, SendResult r, string? reference, int ms, CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            await db.Query(conn).Query("core.notification_log").InsertAsync(new Dictionary<string, object?>
            {
                ["channel"] = channel, ["event"] = evt, ["recipient"] = Trim(to, 200), ["subject"] = Trim(subject, 300), ["status"] = r.Status,
                ["provider"] = channel == "email" ? Mail.Provider : null, ["provider_id"] = r.ProviderId, ["error"] = Trim(r.Error, 2000),
                ["reference"] = Trim(reference, 100), ["created_at_utc"] = DateTime.UtcNow, ["duration_ms"] = ms,
            }, cancellationToken: ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not write the notification log"); }
        if (!r.Ok) logger.LogWarning("{Channel} {Event} to {To} {Status}: {Error}", channel, evt, to, r.Status, r.Error);
    }

    /// <summary>Runs a send after the response, in the same business, without holding up the till.</summary>
    public static void InBackground(IServiceProvider services, Func<Notifier, Task> work)
    {
        var tenant = TenantContext.Current;
        _ = Task.Run(async () =>
        {
            TenantContext.Current = tenant;
            try
            {
                using var scope = services.CreateScope();
                await work(scope.ServiceProvider.GetRequiredService<Notifier>());
            }
            catch { /* logged inside */ }
            finally { TenantContext.Current = null; }
        });
    }

    public static IEnumerable<string> Split(string? list) =>
        (list ?? "").Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase);

    private static string? Trim(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];

    /* ------------------------------------------------------------- the messages (English + Arabic) */

    public static string Wrap(string titleEn, string bodyEn, string titleAr, string bodyAr) =>
        "<div style=\"font-family:Segoe UI,Arial,sans-serif;max-width:520px;margin:auto;padding:24px;color:#111\">"
        + "<h2 style=\"margin:0 0 8px\">" + titleEn + "</h2><div style=\"font-size:15px;line-height:1.6\">" + bodyEn + "</div>"
        + "<hr style=\"border:none;border-top:1px solid #eee;margin:20px 0\">"
        + "<div dir=\"rtl\" style=\"text-align:right\"><h2 style=\"margin:0 0 8px\">" + titleAr + "</h2><div style=\"font-size:15px;line-height:1.8\">" + bodyAr + "</div></div>"
        + "<p style=\"color:#999;font-size:12px;margin-top:24px\">Powered by Nazad</p></div>";

    public static string CodeBox(string code) => $"<div style=\"font-size:30px;letter-spacing:8px;font-weight:700;margin:12px 0\">{code}</div>";
}
