using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Notifications;

/// <summary>An email + SMS account as Ayn shows it. Secrets are never sent back: only whether one is set.</summary>
public sealed record MessagingProfile
{
    public bool UseDefault { get; init; } = true;
    public bool EmailEnabled { get; init; }
    public string? SmtpHost { get; init; }
    public int? SmtpPort { get; init; }
    public string? SmtpSecurity { get; init; } = "ssl";
    public string? SmtpUser { get; init; }
    /// <summary>On save: a new password, or empty to keep the current one. Never returned.</summary>
    public string? SmtpPassword { get; init; }
    public bool SmtpPasswordSet { get; init; }
    public string? FromEmail { get; init; }
    public string? FromName { get; init; }
    public string? ReplyTo { get; init; }
    public bool SmsEnabled { get; init; }
    public string? SmsProvider { get; init; }
    public string? SmsSender { get; init; }
    public string? SmsUser { get; init; }
    public string? SmsKey { get; init; }
    public bool SmsKeySet { get; init; }
    /// <summary>Which actions send an SMS. Null = the defaults (sign-up code, sign-in code, forgot password); empty = none.</summary>
    public string[]? SmsEvents { get; init; }
    public DateTime? UpdatedAt { get; init; }
    public string? UpdatedBy { get; init; }
}

/// <summary>The actions that can send an SMS, chosen in Ayn so SMS are spent only where they matter.</summary>
public static class SmsEvents
{
    public const string SignupCode = "signup_code", Welcome = "welcome", LoginOtp = "login_otp", ForgotPassword = "forgot_password",
        NewOrder = "new_order", OrderEvents = "order_events", SubscriptionReminders = "subscription_reminders";
    public static readonly string[] All = [SignupCode, Welcome, LoginOtp, ForgotPassword, NewOrder, OrderEvents, SubscriptionReminders];
    public static readonly string[] Defaults = [SignupCode, LoginOtp, ForgotPassword];

    /// <summary>The setting an SMS of a given log event falls under.</summary>
    public static string For(string evt) => evt switch
    {
        "signup" => SignupCode, "welcome" => Welcome, "otp" => LoginOtp, "forgot_password" => ForgotPassword,
        "new_order" => NewOrder, "subscription_reminder" => SubscriptionReminders, _ when evt.StartsWith("order_", StringComparison.Ordinal) => OrderEvents, _ => evt,
    };

    public static bool Allowed(string[] platform, string evt) => evt == "test" || platform.Contains(For(evt));
}

/// <summary>The account actually used to send, with secrets decrypted. Server-side only.</summary>
public sealed record EffectiveAccount(MessagingProfile Profile, string? SmtpPassword, string? SmsKey, string Source);

/// <summary>Reads and writes control.messaging_profile. Row 0 is the platform default.</summary>
public sealed class MessagingStore(ControlStore control)
{
    private const string Purpose = "messaging";

    public async Task<MessagingProfile?> GetAsync(long tenantId, CancellationToken ct)
    {
        var r = await RowAsync(tenantId, ct);
        return r is null ? null : ToProfile(r);
    }

    /// <summary>What a client sends with: its own account, or the default when it follows the default (or has none).</summary>
    public async Task<EffectiveAccount?> EffectiveAsync(long? tenantId, CancellationToken ct)
    {
        try
        {
            if (tenantId is not null)
            {
                var own = await RowAsync(tenantId.Value, ct);
                if (own is not null && !(bool)own["use_default"]!) return Account(own, "client");
            }
            var def = await RowAsync(0, ct);
            return def is null ? null : Account(def, "default");
        }
        catch { return null; }
    }

    /// <summary>The platform-wide choice of which actions send an SMS (kept on the default account's row, tenant 0).</summary>
    public async Task<string[]> PlatformSmsEventsAsync(CancellationToken ct)
    {
        try { return (await GetAsync(0, ct))?.SmsEvents ?? SmsEvents.Defaults; }
        catch (Exception) { return SmsEvents.Defaults; }
    }

    public async Task SavePlatformSmsEventsAsync(string[] events, string? who, CancellationToken ct)
    {
        var picked = events.Where(SmsEvents.All.Contains).Distinct().ToArray();
        var value = picked.Length > 0 ? string.Join(',', picked) : "none";
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.messaging_profile");
        var n = await q.Clone().Where("tenant_id", 0).UpdateAsync(new Dictionary<string, object?> { ["sms_events"] = value, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who }, cancellationToken: ct);
        if (n == 0)
            await q.InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = 0L, ["use_default"] = false, ["email_enabled"] = false, ["sms_enabled"] = false, ["smtp_security"] = "ssl",
                ["sms_events"] = value, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
            }, cancellationToken: ct);
    }

    public async Task SaveAsync(long tenantId, MessagingProfile p, string? who, CancellationToken ct)
    {
        var old = await RowAsync(tenantId, ct);
        string? Keep(string? fresh, string col) => !string.IsNullOrEmpty(fresh) ? SecretBox.Protect(fresh, control.Configuration, Purpose) : old?[col] as string;
        var row = new Dictionary<string, object?>
        {
            ["use_default"] = tenantId != 0 && p.UseDefault,
            ["email_enabled"] = p.EmailEnabled, ["smtp_host"] = Clean(p.SmtpHost), ["smtp_port"] = p.SmtpPort,
            ["smtp_security"] = p.SmtpSecurity is "ssl" or "starttls" or "none" ? p.SmtpSecurity : "ssl",
            ["smtp_user"] = Clean(p.SmtpUser), ["smtp_password_enc"] = Keep(p.SmtpPassword, "smtp_password_enc"),
            ["from_email"] = Clean(p.FromEmail), ["from_name"] = Clean(p.FromName), ["reply_to"] = Clean(p.ReplyTo),
            ["sms_enabled"] = p.SmsEnabled, ["sms_provider"] = Clean(p.SmsProvider), ["sms_sender"] = Clean(p.SmsSender),
            ["sms_user"] = Clean(p.SmsUser), ["sms_key_enc"] = Keep(p.SmsKey, "sms_key_enc"),
            /* Which actions send an SMS is one platform-wide setting (Ayn → Settings → Client notifications), not per account. */
            ["sms_events"] = old?["sms_events"] as string,
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
        };
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.messaging_profile");
        if (old is null) { row["tenant_id"] = tenantId; await q.InsertAsync(row, cancellationToken: ct); }
        else await q.Where("tenant_id", tenantId).UpdateAsync(row, cancellationToken: ct);
    }

    private async Task<IDictionary<string, object?>?> RowAsync(long tenantId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        return (await control.Query(c).Query("control.messaging_profile").Where("tenant_id", tenantId).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
    }

    private EffectiveAccount Account(IDictionary<string, object?> r, string source) => new(ToProfile(r),
        r["smtp_password_enc"] is string p && p.Length > 0 ? SecretBox.Unprotect(p, control.Configuration, Purpose) : null,
        r["sms_key_enc"] is string k && k.Length > 0 ? SecretBox.Unprotect(k, control.Configuration, Purpose) : null, source);

    private static MessagingProfile ToProfile(IDictionary<string, object?> r) => new()
    {
        UseDefault = (bool)r["use_default"]!, EmailEnabled = (bool)r["email_enabled"]!, SmtpHost = r["smtp_host"] as string,
        SmtpPort = r["smtp_port"] is null ? null : Convert.ToInt32(r["smtp_port"]), SmtpSecurity = r["smtp_security"] as string,
        SmtpUser = r["smtp_user"] as string, SmtpPasswordSet = r["smtp_password_enc"] is string s && s.Length > 0,
        FromEmail = r["from_email"] as string, FromName = r["from_name"] as string, ReplyTo = r["reply_to"] as string,
        SmsEnabled = (bool)r["sms_enabled"]!, SmsProvider = r["sms_provider"] as string, SmsSender = r["sms_sender"] as string,
        SmsUser = r["sms_user"] as string, SmsKeySet = r["sms_key_enc"] is string k && k.Length > 0,
        SmsEvents = r.TryGetValue("sms_events", out var ev) && ev is string evs && evs.Length > 0 ? (evs == "none" ? [] : evs.Split(',', StringSplitOptions.RemoveEmptyEntries)) : null,
        UpdatedAt = r["updated_at_utc"] is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null, UpdatedBy = r["updated_by"] as string,
    };

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
