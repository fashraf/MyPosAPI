using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PosApi.Auth;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.SuperAdmin;

/// <summary>
/// Ayn sign-in, two steps:
///   1. who you are: email/username + password, or "Sign in with Google" (only addresses added in Ayn);
///   2. a 6-digit code from your authenticator app (or a one-time recovery code).
/// The first sign-in after this is switched on shows a QR code to add Ayn to the authenticator app, then gives
/// 10 recovery codes. Step 1 returns a short-lived "step token" (5 minutes, 5 tries), never a session.
/// The owner account (control.admin_user.is_owner) cannot be deactivated, ended or reset by other administrators.
/// </summary>
public static class AdminSignIn
{
    private const string Issuer = "Nazad Ayn";
    private const string TotpPurpose = "ayn-admin-totp";
    private static readonly ConcurrentDictionary<string, int> Tries = new();

    public sealed record PasswordStep(string? Identifier, string? Email, string? Username, string Password, string? Otp);
    public sealed record GoogleStep(string Credential);
    public sealed record CodeStep(string StepToken, string Code);

    public static void Map(RouteGroupBuilder open)
    {
        open.MapGet("/auth/options", (IConfiguration config) => Results.Ok(new { googleClientId = GoogleClientId(config), twoFactor = true })).AllowAnonymous();
        open.MapPost("/auth/login", PasswordAsync).AllowAnonymous();
        open.MapPost("/auth/google", GoogleAsync).AllowAnonymous();
        open.MapPost("/auth/totp", CodeAsync).AllowAnonymous();
        open.MapPost("/auth/totp/enroll", EnrollAsync).AllowAnonymous();
    }

    private static string? GoogleClientId(IConfiguration config) => config["Auth:GoogleClientId"] is { Length: > 10 } id ? id : null;

    /* ---------------------------------------------------------------- step 1 */

    private static async Task<IResult> PasswordAsync(PasswordStep body, ControlStore control, IPasswordHasher hasher, IConfiguration config, CancellationToken ct)
    {
        if (!control.Options.IsMulti) return Err(404, "not_enabled", "SaaS mode is not switched on for this API.");
        var who = (body.Identifier ?? body.Username ?? body.Email ?? "").Trim().ToLowerInvariant();
        await using var c = await control.OpenAsync(ct);
        var row = (await control.Query(c).Query("control.admin_user").Where(w => w.Where("email", who).OrWhere("username", who))
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null || !hasher.Verify(body.Password ?? "", (string)row["password_hash"]!, (string)row["password_salt"]!))
            return Err(401, "bad_credentials", "That username or password is not correct.");
        if (Str(row, "sign_in_method") == "google")
            return Err(401, "use_google", "This administrator signs in with Google: use \u201cSign in with Google\u201d.");
        return await NextStepAsync(row, control, config, ct);
    }

    private static async Task<IResult> GoogleAsync(GoogleStep body, ControlStore control, IConfiguration config, IHttpClientFactory http, CancellationToken ct)
    {
        var clientId = GoogleClientId(config);
        if (clientId is null) return Err(404, "google_off", "Google sign-in is not set up on this server (Auth:GoogleClientId).");
        var (email, sub, error) = await ValidateGoogleAsync(body.Credential, clientId, http, ct);
        if (error is not null) return Err(401, "bad_google", error);
        await using var c = await control.OpenAsync(ct);
        var row = (await control.Query(c).Query("control.admin_user").WhereRaw("LOWER(email) = ?", email!)
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Err(403, "not_admin", $"{email} is not an Ayn administrator. Ask the owner to add you in Settings \u2192 Administrators.");
        if (Str(row, "sign_in_method") != "google")
            return Err(403, "use_password", "This administrator signs in with a password, not Google.");
        var known = Str(row, "google_sub");
        if (known is not null && known != sub) return Err(403, "other_google", "This Google account does not match the one first used for this administrator.");
        if (known is null)
            await control.Query(c).Query("control.admin_user").Where("admin_id", row["admin_id"]).UpdateAsync(new Dictionary<string, object?> { ["google_sub"] = sub }, cancellationToken: ct);
        return await NextStepAsync(row, control, config, ct);
    }

    /// <summary>After step 1: checks the account, then asks for the code, or starts the authenticator setup.</summary>
    private static async Task<IResult> NextStepAsync(IDictionary<string, object?> row, ControlStore control, IConfiguration config, CancellationToken ct)
    {
        if (!(bool)(row["is_active"] ?? true)) return Err(401, "inactive", "This administrator account is switched off.");
        if (row["expires_on"] is DateTime exp && exp.Date < DateTime.UtcNow.Date)
            return Err(401, "account_expired", $"This administrator account ended on {exp:dd.MM.yyyy}. Ask the owner to extend it.");
        var id = Convert.ToInt64(row["admin_id"]);
        var step = StepToken(config, id);
        var name = (string)row["name"]!;
        if ((bool)(row["totp_enabled"] ?? false))
            return Results.Ok(new { twoFactor = "verify", stepToken = step, name });

        /* Not set up yet: a new secret (kept encrypted, not active until the first code is confirmed). */
        var secret = Totp.NewSecret();
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.admin_user").Where("admin_id", id).UpdateAsync(new Dictionary<string, object?>
            { ["totp_secret"] = SecretBox.Protect(secret, config, TotpPurpose), ["totp_last_step"] = null }, cancellationToken: ct);
        var account = (string)row["email"]!;
        return Results.Ok(new
        {
            twoFactor = "enroll", stepToken = step, name,
            enroll = new { secret, uri = Totp.Uri(secret, account, Issuer), account, issuer = Issuer },
        });
    }

    /* ---------------------------------------------------------------- step 2 */

    private static async Task<IResult> CodeAsync(CodeStep body, ControlStore control, IConfiguration config, IJwtTokenService tokens, IPasswordHasher hasher, CancellationToken ct)
    {
        var id = ReadStep(config, body.StepToken);
        if (id is null) return Err(401, "step_expired", "That took too long. Sign in again.");
        if (!Try(body.StepToken)) return Err(429, "too_many", "Too many wrong codes. Sign in again.");
        await using var c = await control.OpenAsync(ct);
        var row = await RowAsync(control, c, id.Value, ct);
        if (row is null || !(bool)(row["totp_enabled"] ?? false)) return Err(401, "step_expired", "Sign in again.");
        var secret = SecretBox.Unprotect((string)row["totp_secret"]!, config, TotpPurpose);
        var stepUsed = Totp.Verify(secret, body.Code, row["totp_last_step"] is null ? null : Convert.ToInt64(row["totp_last_step"]));
        var usedRecovery = false;
        if (stepUsed is null)
        {
            /* A recovery code (letters and digits, 10 long) is accepted once instead. */
            var codes = Recovery(row);
            var hit = codes.FirstOrDefault(h => h == Hash(body.Code));
            if (hit is null) return Err(401, "bad_code", "That code is not correct. Use the 6-digit code shown now in your authenticator app.");
            codes.Remove(hit);
            usedRecovery = true;
            await control.Query(c).Query("control.admin_user").Where("admin_id", id).UpdateAsync(
                new Dictionary<string, object?> { ["recovery_codes"] = JsonSerializer.Serialize(codes) }, cancellationToken: ct);
        }
        else
        {
            await control.Query(c).Query("control.admin_user").Where("admin_id", id).UpdateAsync(
                new Dictionary<string, object?> { ["totp_last_step"] = stepUsed }, cancellationToken: ct);
        }
        Tries.TryRemove(body.StepToken, out _);
        return await SessionAsync(row, control, c, tokens, config, ct, usedRecovery ? new { usedRecovery = true, recoveryLeft = Recovery(row).Count - 1 } : null);
    }

    private static async Task<IResult> EnrollAsync(CodeStep body, ControlStore control, IConfiguration config, IJwtTokenService tokens, CancellationToken ct)
    {
        var id = ReadStep(config, body.StepToken);
        if (id is null) return Err(401, "step_expired", "That took too long. Sign in again to get a new QR code.");
        if (!Try(body.StepToken)) return Err(429, "too_many", "Too many wrong codes. Sign in again.");
        await using var c = await control.OpenAsync(ct);
        var row = await RowAsync(control, c, id.Value, ct);
        if (row is null || row["totp_secret"] is not string sealedSecret || (bool)(row["totp_enabled"] ?? false))
            return Err(409, "not_enrolling", "Sign in again.");
        var secret = SecretBox.Unprotect(sealedSecret, config, TotpPurpose);
        var stepUsed = Totp.Verify(secret, body.Code, null);
        if (stepUsed is null) return Err(401, "bad_code", "That code is not correct. Check the phone's time is automatic, then type the code shown now.");
        var plain = Enumerable.Range(0, 10).Select(_ => RecoveryCode()).ToList();
        await control.Query(c).Query("control.admin_user").Where("admin_id", id).UpdateAsync(new Dictionary<string, object?>
        {
            ["totp_enabled"] = true, ["totp_last_step"] = stepUsed, ["totp_enrolled_at_utc"] = DateTime.UtcNow,
            ["recovery_codes"] = JsonSerializer.Serialize(plain.Select(Hash).ToList()),
        }, cancellationToken: ct);
        await control.LogAsync(null, "admin_2fa_enrolled", null, (string)row["email"]!, ct);
        Tries.TryRemove(body.StepToken, out _);
        return await SessionAsync(row, control, c, tokens, config, ct, new { recoveryCodes = plain });
    }

    private static async Task<IResult> SessionAsync(IDictionary<string, object?> row, ControlStore control, System.Data.Common.DbConnection c,
        IJwtTokenService tokens, IConfiguration config, CancellationToken ct, object? extra)
    {
        var email = (string)row["email"]!;
        await control.Query(c).Query("control.admin_user").Where("admin_id", row["admin_id"]).UpdateAsync(
            new Dictionary<string, object?> { ["last_login_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        TenantContext.Admin = true;
        var pair = tokens.Issue(Convert.ToString(row["admin_id"])!, email, SuperAdminEndpoints.Role, ["sa.all"], [], SuperAdminEndpoints.AdminTokenLife(config));
        await control.LogAsync(null, "admin_login", null, email, ct);
        var session = new Dictionary<string, object?>
        {
            ["accessToken"] = pair.AccessToken, ["expiresAtUtc"] = pair.AccessExpiresAtUtc, ["name"] = (string)row["name"]!, ["email"] = email,
            ["username"] = row["username"] as string, ["isOwner"] = (bool)(row["is_owner"] ?? false),
            ["mustChangePassword"] = Str(row, "sign_in_method") != "google" && (bool)(row["must_change_password"] ?? false),
        };
        if (extra is not null)
            foreach (var p in extra.GetType().GetProperties()) session[p.Name] = p.GetValue(extra);
        return Results.Ok(session);
    }

    /* ---------------------------------------------------------------- helpers */

    private static async Task<IDictionary<string, object?>?> RowAsync(ControlStore control, System.Data.Common.DbConnection c, long id, CancellationToken ct) =>
        (await control.Query(c).Query("control.admin_user").Where("admin_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();

    private static bool Try(string stepToken) => Tries.AddOrUpdate(stepToken, 1, (_, n) => n + 1) <= 5;

    private static string StepToken(IConfiguration config, long adminId)
    {
        var payload = $"{adminId}.{DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
        return payload + "." + Sign(config, payload);
    }

    private static long? ReadStep(IConfiguration config, string? token)
    {
        var parts = (token ?? "").Split('.');
        if (parts.Length != 4) return null;
        var payload = string.Join('.', parts[..3]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(config, payload)), Encoding.ASCII.GetBytes(parts[3]))) return null;
        if (!long.TryParse(parts[1], out var exp) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return null;
        return long.TryParse(parts[0], out var id) ? id : null;
    }

    private static string Sign(IConfiguration config, string payload)
    {
        var key = Encoding.UTF8.GetBytes("ayn-2fa-step:" + (config["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is missing.")));
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload)));
    }

    private static string RecoveryCode()
    {
        const string a = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var b = RandomNumberGenerator.GetBytes(10);
        var s = new string(b.Select(x => a[x % a.Length]).ToArray());
        return s[..5] + "-" + s[5..];
    }

    private static string Hash(string? code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((code ?? "").Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant())));

    private static List<string> Recovery(IDictionary<string, object?> row) =>
        row["recovery_codes"] is string j && j.Length > 2 ? JsonSerializer.Deserialize<List<string>>(j) ?? [] : [];

    private static string? Str(IDictionary<string, object?> row, string col) => row.TryGetValue(col, out var v) ? v as string : null;

    private static IResult Err(int status, string code, string en) => Results.Json(new { code, message = en, messageEn = en }, statusCode: status);

    /* ---------------------------------------------------------------- Google ID token */

    private static object? Claim(IDictionary<string, object> claims, string key) => claims.TryGetValue(key, out var v) ? v : null;

    private static JsonWebKeySet? _keys;
    private static DateTime _keysAt;

    private static async Task<(string? Email, string? Sub, string? Error)> ValidateGoogleAsync(string credential, string clientId, IHttpClientFactory http, CancellationToken ct)
    {
        if (_keys is null || DateTime.UtcNow - _keysAt > TimeSpan.FromHours(6))
        {
            try
            {
                var json = await http.CreateClient().GetStringAsync("https://www.googleapis.com/oauth2/v3/certs", ct);
                _keys = new JsonWebKeySet(json); _keysAt = DateTime.UtcNow;
            }
            catch (Exception) when (_keys is not null) { /* keep the last keys */ }
            catch (Exception) { return (null, null, "Could not reach Google to check the sign-in. Try again."); }
        }
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(credential, new TokenValidationParameters
        {
            ValidIssuers = ["accounts.google.com", "https://accounts.google.com"],
            ValidAudience = clientId,
            IssuerSigningKeys = _keys!.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromMinutes(2),
        });
        if (!result.IsValid) return (null, null, "Google did not confirm this sign-in. Try again.");
        var email = (Claim(result.Claims, "email") as string)?.Trim().ToLowerInvariant();
        var verified = Claim(result.Claims, "email_verified") is bool b ? b : string.Equals(Claim(result.Claims, "email_verified")?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(email) || !verified) return (null, null, "This Google account has no confirmed email address.");
        return (email, Claim(result.Claims, "sub")?.ToString(), null);
    }
}
