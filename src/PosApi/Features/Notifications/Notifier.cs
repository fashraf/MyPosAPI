using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Notifications;

/// <summary>
/// What a business wants to receive (set in the POS). The sign-in code is always sent and cannot be switched off;
/// the email/SMS accounts themselves are set in Ayn.
/// </summary>
public sealed record NotificationSettings
{
    public bool OtpEmail { get; init; } = true;          // always on (enforced on save)
    public bool OtpSms { get; init; } = true;           // on by default: the code also goes by SMS when an SMS account is set
    public bool ForgotPasswordEmail { get; init; } = true;
    public bool NewOrderEmail { get; init; }
    public bool NewOrderReceipt { get; init; } = true;  // include the receipt in the new-order email
    public bool NewOrderSms { get; init; }
    public bool OrderEditedEmail { get; init; }
    public bool OrderCancelledEmail { get; init; }
    public bool OrderDeliveredEmail { get; init; }
    public bool RefundEmail { get; init; }
    public bool OrderEventsSms { get; init; }
    /// <summary>Who receives order alerts (owner, manager…). Comma or line separated.</summary>
    public string AlertEmails { get; init; } = "";
    public string AlertMobiles { get; init; } = "";
}

/// <summary>Fallback platform email (Resend HTTP API) used only when Ayn has no SMTP account yet.</summary>
/// <summary>A file sent with an email; with a ContentId it is shown inline (cid:ContentId), e.g. the business logo.</summary>
/// <summary>Who an email says it is from (reports: Nazad's no-reply address).</summary>
public sealed record MailSender(string FromEmail, string FromName, string? ReplyTo = null);

public sealed record MailAttachment(string FileName, string ContentType, byte[] Data, string? ContentId = null);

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
/// Sends email (SMTP account from Ayn) and SMS (provider from Ayn) for the current business, and writes every
/// attempt to core.notification_log with its result and reason.
/// </summary>
public sealed class Notifier(IDb db, IHttpClientFactory http, MessagingStore accounts,
    Microsoft.Extensions.Options.IOptions<EmailOptions> fallback, ILogger<Notifier> logger, IServiceProvider services)
{
    private PosApi.Observability.ErrorLog? errors => services.GetService<PosApi.Observability.ErrorLog>();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public async Task<(bool Email, bool Sms)> ReadyAsync(CancellationToken ct)
    {
        var a = await accounts.EffectiveAsync(TenantContext.Current?.Id, ct);
        var email = a is { Profile.EmailEnabled: true } && !string.IsNullOrWhiteSpace(a.Profile.SmtpHost) && !string.IsNullOrWhiteSpace(a.Profile.FromEmail)
                    || (!string.IsNullOrWhiteSpace(fallback.Value.ApiKey) && !string.IsNullOrWhiteSpace(fallback.Value.From));
        var sms = a is { Profile.SmsEnabled: true } && !string.IsNullOrWhiteSpace(a.Profile.SmsProvider) && a.SmsKey is not null;
        return (email, sms);
    }

    public async Task<NotificationSettings> SettingsAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var json = (await db.Query(conn).Query("core.notification_settings").Where("setting_id", 1).Select("settings_json").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault()?["settings_json"] as string;
            var s = json is null ? new NotificationSettings() : JsonSerializer.Deserialize<NotificationSettings>(json, Json) ?? new NotificationSettings();
            return s with { OtpEmail = true };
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
            ["setting_id"] = 1, ["settings_json"] = JsonSerializer.Serialize(s with { OtpEmail = true }, Json), ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
        }, cancellationToken: ct);
    }

    public async Task<string> BusinessNameAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var (en, ar) = await BusinessName.ReadAsync(db, conn, ct);
            return en ?? ar ?? TenantContext.Current?.Name ?? "Nazad";
        }
        catch { return TenantContext.Current?.Name ?? "Nazad"; }
    }

    /// <summary>Order alerts (new, edited, cancelled, delivered, refund) to the people the business chose.</summary>
    public async Task OrderAlertAsync(string kind, System.Text.Json.Nodes.JsonObject sale, string? note, CancellationToken ct)
    {
        var st = await SettingsAsync(ct);
        var wanted = kind switch
        {
            "new" => st.NewOrderEmail, "edited" => st.OrderEditedEmail, "cancelled" => st.OrderCancelledEmail,
            "delivered" => st.OrderDeliveredEmail, "refund" => st.RefundEmail, _ => false,
        };
        var inv = sale["invoiceNumber"]?.ToString();
        var business = await BusinessNameAsync(ct);
        if (wanted)
        {
            var (subject, html) = EmailTemplates.Order(business, kind, sale, receipt: kind != "delivered" && (kind != "new" || st.NewOrderReceipt), note);
            foreach (var to in Split(st.AlertEmails)) await EmailAsync(kind == "new" ? "new_order" : "order_" + kind, to, subject, html, inv, ct);
        }
        /* Order SMS: whether they go at all is the platform's choice (Ayn → Settings → Client notifications); they go to the
           business's alert mobiles, or its owner's mobile when it has none. */
        var evt = kind == "new" ? "new_order" : "order_" + kind;
        if (SmsEvents.Allowed(await accounts.PlatformSmsEventsAsync(ct), evt))
        {
            var total = sale["totalH"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var d) ? d / 100 : 0;
            var text = $"{business}: {(kind == "new" ? "New order" : "Order " + kind)} #{sale["orderNo"]} · invoice {inv} · SAR {total:0.00}";
            var mobiles = Split(st.AlertMobiles).ToList();
            if (mobiles.Count == 0 && await OwnerMobileAsync(ct) is { } owner) mobiles.Add(owner);
            foreach (var m in mobiles) await SmsAsync(evt, m, text, inv, ct);
        }
    }

    private async Task<string?> OwnerMobileAsync(CancellationToken ct)
    {
        try
        {
            await using var c = await db.OpenAsync(ct);
            return (await db.Query(c).Query("core.app_user").Where("role_id", "rol_owner").Where("status", "active").WhereNotNull("phone")
                .OrderBy("user_id").Select("phone").FirstOrDefaultAsync<string?>(cancellationToken: ct)) is { Length: > 0 } p ? p : null;
        }
        catch (Exception) { return null; }
    }

    /* ------------------------------------------------------------------ email */

    public Task<SendResult> EmailAsync(string evt, string to, string subject, string html, string? reference, CancellationToken ct) =>
        EmailAsync(evt, to, subject, html, reference, null, ct);

    /// <summary>An email with files (a report's PDF or Excel) and inline images (a logo: cid:ContentId in the HTML).</summary>
    public Task<SendResult> EmailAsync(string evt, string to, string subject, string html, string? reference, IReadOnlyList<MailAttachment>? attachments, CancellationToken ct) =>
        EmailAsync(evt, to, subject, html, reference, attachments, null, ct);

    /// <summary>
    /// With <paramref name="sender"/>: always the platform's default account, from the given address (reports are
    /// always sent from Nazad's no-reply address, never from a client's own mail server).
    /// </summary>
    public async Task<SendResult> EmailAsync(string evt, string to, string subject, string html, string? reference, IReadOnlyList<MailAttachment>? attachments,
        MailSender? sender, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var a = await accounts.EffectiveAsync(sender is null ? TenantContext.Current?.Id : null, ct);
        if (sender is not null && a is not null)
            a = a with { Profile = a.Profile with { FromEmail = sender.FromEmail, FromName = sender.FromName, ReplyTo = sender.ReplyTo ?? a.Profile.ReplyTo } };
        SendResult result;
        string provider;
        if (!to.Contains('@')) { result = new(false, "failed", null, $"'{to}' is not an email address."); provider = "-"; }
        else if (a is { Profile.EmailEnabled: true } && !string.IsNullOrWhiteSpace(a.Profile.SmtpHost))
        {
            provider = $"smtp:{a.Profile.SmtpHost} ({a.Source})";
            result = await SmtpAsync(a, to, subject, html, attachments, ct);
        }
        else if (!string.IsNullOrWhiteSpace(fallback.Value.ApiKey))
        {
            provider = "resend-api";
            result = await ResendAsync(to, subject, html, attachments, sender, ct);
        }
        else
        {
            provider = "-";
            /* Say which account was used and what it is missing, so the fix is obvious from the message. */
            var which = a?.Source == "client" ? "this client's own account" : "the default account";
            result = new(false, "failed", null, a is null
                ? "No email account is saved yet: this client uses the default account, and nothing is saved on Ayn → Health → Messaging → Default account."
                : !a.Profile.EmailEnabled ? $"Email is switched off on {which} in Ayn (Messaging → Configure)."
                : $"{char.ToUpper(which[0])}{which[1..]} has no SMTP host in Ayn (Messaging → Configure).");
        }
        await LogAsync("email", evt, to, subject, result, reference, provider, (int)watch.ElapsedMilliseconds, ct);
        return result;
    }

    private static async Task<SendResult> SmtpAsync(EffectiveAccount a, string to, string subject, string html, IReadOnlyList<MailAttachment>? files, CancellationToken ct)
    {
        var p = a.Profile;
        if (string.IsNullOrWhiteSpace(p.FromEmail)) return new(false, "failed", null, "The From address is missing in Ayn.");
        try
        {
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress(p.FromName ?? "", p.FromEmail));
            msg.To.Add(MailboxAddress.Parse(to));
            if (!string.IsNullOrWhiteSpace(p.ReplyTo)) msg.ReplyTo.Add(MailboxAddress.Parse(p.ReplyTo));
            msg.Subject = subject;
            var body = new BodyBuilder { HtmlBody = html, TextBody = EmailTemplates.PlainText(html) };
            foreach (var f in files ?? [])
            {
                var part = f.ContentId is null ? body.Attachments.Add(f.FileName, f.Data, ContentType.Parse(f.ContentType)) : body.LinkedResources.Add(f.FileName, f.Data, ContentType.Parse(f.ContentType));
                if (f.ContentId is not null) part.ContentId = f.ContentId;
            }
            msg.Body = body.ToMessageBody();
            using var smtp = new SmtpClient { Timeout = 20000 };
            var security = p.SmtpSecurity switch { "starttls" => SecureSocketOptions.StartTls, "none" => SecureSocketOptions.None, _ => SecureSocketOptions.SslOnConnect };
            await smtp.ConnectAsync(p.SmtpHost!, p.SmtpPort ?? 465, security, ct);
            if (!string.IsNullOrWhiteSpace(p.SmtpUser)) await smtp.AuthenticateAsync(p.SmtpUser, a.SmtpPassword ?? "", ct);
            var answer = await smtp.SendAsync(msg, ct);
            await smtp.DisconnectAsync(true, ct);
            return new(true, "sent", Trim(answer, 120), null);
        }
        catch (AuthenticationException ex) { return new(false, "failed", null, $"The email server refused the username or password: {ex.Message}"); }
        catch (SmtpCommandException ex) { return new(false, "failed", null, $"The email server refused the message ({(int)ex.StatusCode}): {ex.Message}"); }
        catch (Exception ex) { return new(false, "failed", null, $"Could not send through {p.SmtpHost}:{p.SmtpPort}: {ex.Message}"); }
    }

    private async Task<SendResult> ResendAsync(string to, string subject, string html, IReadOnlyList<MailAttachment>? files, MailSender? sender, CancellationToken ct)
    {
        var f = fallback.Value;
        if (sender is not null) f = new EmailOptions { ApiKey = f.ApiKey, ApiUrl = f.ApiUrl, From = sender.FromEmail, FromName = sender.FromName };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, f.ApiUrl);
            req.Headers.Authorization = new("Bearer", f.ApiKey);
            object payload = files is { Count: > 0 }
                ? new { from = $"{f.FromName} <{f.From}>", to = new[] { to }, subject, html,
                        attachments = files.Select(x => new { filename = x.FileName, content = Convert.ToBase64String(x.Data), content_id = x.ContentId }).ToArray() }
                : new { from = $"{f.FromName} <{f.From}>", to = new[] { to }, subject, html };
            req.Content = JsonContent.Create(payload, options: Json);
            using var res = await http.CreateClient("resend").SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) return new(false, "failed", null, $"Resend refused it ({(int)res.StatusCode}): {Trim(body, 600)}");
            string? id = null; try { id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetString(); } catch { }
            return new(true, "sent", id, null);
        }
        catch (Exception ex) { return new(false, "failed", null, $"Could not reach the email service: {ex.Message}"); }
    }

    /* -------------------------------------------------------------------- sms */

    public async Task<SendResult> SmsAsync(string evt, string mobile, string text, string? reference, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var a = await accounts.EffectiveAsync(TenantContext.Current?.Id, ct);
        var p = a?.Profile;
        SendResult result;
        if (p is null || !p.SmsEnabled || string.IsNullOrWhiteSpace(p.SmsProvider) || a!.SmsKey is null)
            result = new(false, "skipped", null, p is null ? "No SMS account is set up in Ayn for this client (or as the default)." : "SMS is switched off or not fully set up for this client in Ayn.");
        else if (!SmsEvents.Allowed(await accounts.PlatformSmsEventsAsync(ct), evt))
        {
            /* Switched off for this action in Ayn → Settings → Client notifications: nothing is spent, nothing logged as a failure. */
            return new(false, "skipped", null, $"SMS for \"{SmsEvents.For(evt)}\" is switched off in Ayn.");
        }
        else result = await ProviderSmsAsync(p, a.SmsKey, Saudi(mobile), text, ct);
        await LogAsync("sms", evt, mobile, Trim(text, 300), result, reference, p?.SmsProvider, (int)watch.ElapsedMilliseconds, ct);
        return result;
    }

    private async Task<SendResult> ProviderSmsAsync(MessagingProfile p, string key, string mobile, string text, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("resend");
            HttpRequestMessage req;
            switch (p.SmsProvider)
            {
                case "taqnyat":
                    req = new(HttpMethod.Post, "https://api.taqnyat.sa/v1/messages") { Content = JsonContent.Create(new { recipients = new[] { mobile }, body = text, sender = p.SmsSender }) };
                    req.Headers.Authorization = new("Bearer", key);
                    break;
                case "unifonic":
                    req = new(HttpMethod.Post, "https://el.cloud.unifonic.com/rest/SMS/messages")
                    { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["AppSid"] = key, ["SenderID"] = p.SmsSender ?? "", ["Body"] = text, ["Recipient"] = mobile }) };
                    break;
                case "msegat":
                    req = new(HttpMethod.Post, Environment.GetEnvironmentVariable("SMS_MSEGAT_URL") ?? "https://www.msegat.com/gw/sendsms.php")
                    { Content = JsonContent.Create(new { userName = p.SmsUser, numbers = mobile, userSender = p.SmsSender, apiKey = key, msg = text, msgEncoding = "UTF8" }) };
                    break;
                default:
                    return new(false, "failed", null, $"Unknown SMS provider '{p.SmsProvider}'.");
            }
            using (req)
            {
                /* Sent with a Content-Length: JsonContent streams chunked by default, and some PHP gateways read an
                   empty body from a chunked request — then they answer "missing fields" with HTTP 200. */
                if (req.Content is not null) await req.Content.LoadIntoBufferAsync();
                using var res = await client.SendAsync(req, ct);
                var body = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                    return new(false, "failed", null, $"{p.SmsProvider} refused it ({(int)res.StatusCode}): {Trim(body, 600)}");
                /* HTTP 200 is not "sent": these gateways answer 200 and put the real result in the body. */
                var (ok, why) = SmsAnswer(p.SmsProvider!, body);
                return ok ? new(true, "sent", Trim(body, 120), null) : new(false, "failed", null, $"{p.SmsProvider} did not send it: {why}");
            }
        }
        catch (Exception ex) { return new(false, "failed", null, $"Could not reach {p.SmsProvider}: {ex.Message}"); }
    }

    /// <summary>Reads a gateway's answer: was the message accepted, and if not, why in plain words.</summary>
    public static (bool Ok, string Why) SmsAnswer(string provider, string body)
    {
        System.Text.Json.Nodes.JsonNode? j = null;
        try { j = System.Text.Json.Nodes.JsonNode.Parse(body); } catch (System.Text.Json.JsonException) { }
        switch (provider)
        {
            case "msegat":
            {
                var code = j?["code"]?.ToString() ?? body.Trim();
                var message = j?["message"]?.ToString() ?? "";
                if (code is "1" or "M0000") return (true, "");
                var why = code switch
                {
                    "M0001" or "1010" => "a required field is missing (user name, sender, numbers or message)",
                    "M0002" or "1020" => "the user name or API key is wrong (Msegat → Account settings → API key; the user name is the Msegat login, not the sender)",
                    "M0022" => "the sender name has reached its limit",
                    "M0023" or "M0033" => "the sender name is not active yet (Msegat must approve it first)",
                    "M0024" or "M0029" or "1110" => "the sender name is not registered on this Msegat account",
                    "1050" => "the message is empty",
                    "1060" or "M0003" => "the Msegat balance is not enough",
                    "1061" => "the same message was sent to this number moments ago (duplicate)",
                    "1064" => "the free OTP setting does not allow this message",
                    "1120" => "the mobile number is not valid",
                    "M0037" => "this server's IP address is not registered with Msegat (Msegat → Account settings → API → add the server's static IP)",
                    "1140" => "the message is too long",
                    _ => "unknown answer",
                };
                return (false, $"{why} (code {code}{(message.Length > 0 ? $": {message}" : "")})");
            }
            case "unifonic":
                return j?["success"]?.ToString().ToLowerInvariant() == "true"
                    ? (true, "") : (false, $"{j?["message"]?.ToString() ?? body} (code {j?["errorCode"]})");
            case "taqnyat":
            {
                var status = j?["statusCode"]?.ToString();
                return status is "200" or "201" || j?["messageId"] is not null ? (true, "") : (false, Trim(body, 300) ?? "no answer");
            }
            default:
                return (true, "");
        }
    }

    /// <summary>05xxxxxxxx → 9665xxxxxxxx (the format Saudi SMS gateways expect).</summary>
    public static string Saudi(string m)
    {
        var d = new string(m.Where(char.IsDigit).ToArray());
        if (d.StartsWith("00")) d = d[2..];
        if (d.StartsWith("05")) d = "966" + d[1..];
        else if (d.StartsWith("5") && d.Length == 9) d = "966" + d;
        return d;
    }

    /* -------------------------------------------------------------------- log */

    /// <summary>Write a message-log row for a send that failed before reaching a provider.</summary>
    public Task RecordAsync(string channel, string evt, string to, string? subject, SendResult r, string? reference) =>
        LogAsync(channel, evt, to, subject, r, reference, "-", 0, CancellationToken.None);

    private async Task LogAsync(string channel, string evt, string to, string? subject, SendResult r, string? reference, string? provider, int ms, CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            await db.Query(conn).Query("core.notification_log").InsertAsync(new Dictionary<string, object?>
            {
                ["channel"] = channel, ["event"] = evt, ["recipient"] = Trim(to, 200), ["subject"] = Trim(subject, 300), ["status"] = r.Status,
                ["provider"] = Trim(provider, 30), ["provider_id"] = Trim(r.ProviderId, 120), ["error"] = Trim(r.Error, 2000),
                ["reference"] = Trim(reference, 100), ["created_at_utc"] = DateTime.UtcNow, ["duration_ms"] = ms,
            }, cancellationToken: ct);
        }
        catch (InvalidOperationException) when (TenantContext.Current is null)
        {
            /* Sent for the platform, not a client (sign-up code, welcome, Ayn tests, the platform report): no client
               database to log in, so it goes to the control database's message log (Ayn and the health check read it). */
            try
            {
                var control = services.GetService<ControlStore>();
                if (control is not null)
                {
                    await using var c = await control.OpenAsync(ct);
                    await control.Query(c).Query("control.message_log").InsertAsync(new Dictionary<string, object?>
                    {
                        ["channel"] = channel, ["event"] = Trim(evt, 40), ["recipient"] = Trim(to, 200), ["subject"] = Trim(subject, 300), ["status"] = r.Status,
                        ["provider"] = Trim(provider, 30), ["error"] = Trim(r.Error, 2000), ["reference"] = Trim(reference, 100),
                        ["duration_ms"] = ms, ["created_at_utc"] = DateTime.UtcNow,
                    }, cancellationToken: ct);
                }
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not write the platform message log"); }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write the notification log");
            /* Visible in Ayn → Errors, since the message log itself could not take it. */
            errors?.Report(new PosApi.Observability.ErrorReport("backend", "api", $"Message log write failed: {ex.Message}", $"{channel} {evt} to {to}: {r.Status} {r.Error}", TenantId: TenantContext.Current?.Id));
        }
        if (!r.Ok) logger.LogWarning("{Channel} {Event} to {To} {Status}: {Error}", channel, evt, to, r.Status, r.Error);
    }

    /// <summary>Runs a send after the response, in the same business, without holding up the till.</summary>
    public static void InBackground(IServiceProvider services, Func<Notifier, Task> work)
    {
        var tenant = TenantContext.Current;
        /* The app-wide scope factory, taken now: the request's own services are disposed when the response is sent,
           which used to make a background email fail silently whenever it started a moment after the response. */
        var factory = services.GetRequiredService<IServiceScopeFactory>();
        var log = services.GetService<ILoggerFactory>()?.CreateLogger("Notifier");
        var errorLog = services.GetService<PosApi.Observability.ErrorLog>();
        _ = Task.Run(async () =>
        {
            TenantContext.Current = tenant;
            try
            {
                using var scope = factory.CreateScope();
                await work(scope.ServiceProvider.GetRequiredService<Notifier>());
            }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "A background email/SMS could not be sent.");
                errorLog?.Report(new PosApi.Observability.ErrorReport("backend", "api", $"Background email/SMS failed: {ex.Message}", ex.ToString()[..Math.Min(ex.ToString().Length, 2000)], TenantId: tenant?.Id));
            }
            finally { TenantContext.Current = null; }
        });
    }

    public static IEnumerable<string> Split(string? list) =>
        (list ?? "").Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase);

    internal static string? Trim(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
