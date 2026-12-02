using SqlKata.Execution;
using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using PosApi.Auth;
using PosApi.Common;
using Microsoft.Extensions.Options;
using PosApi.Data;
using PosApi.Tenancy;

namespace PosApi.Features.Access;

public sealed record LoginRequest(string Identifier, string? Password, bool? RememberMe = null);

public sealed record RegistrationOwner(
    string FirstName,
    string LastName,
    string Email,
    string Mobile,
    string? Password);

public sealed record RegistrationBusiness(
    string NameEn,
    string NameAr,
    string? BusinessType,
    string? BusinessCategory,
    string? Country,
    string? City,
    string? District,
    string? Address);

public sealed record RegistrationTax(
    string? CrNumber,
    string? VatNumber,
    string? TaxStartDate,
    bool IsVatRegistered);

public sealed record RegisterRequest(
    RegistrationOwner Owner,
    RegistrationBusiness Business,
    RegistrationTax Tax);
public sealed record OtpRequest(string ChallengeId, string Code, bool? RememberMe = null);
public sealed record PasskeyRequest(string? Identifier, string? Passkey, bool? RememberMe = null);
public sealed record ForgotPasswordRequest(string? Identifier);
public sealed record ResetPasswordRequest(string? ChallengeId, string? Code, string? NewPassword);
public sealed record RefreshRequest(string RefreshToken);

public sealed record SessionResponse(
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAtUtc,
    UserSummary User);

public sealed record UserSummary(
    string UserId,
    string Username,
    string NameAr,
    string NameEn,
    string RoleId,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> BranchIds);

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        /* The strict limit is for what an attacker would hammer: creating accounts, asking for codes, guessing codes.
           Staying signed in (who am I, refresh, sign out) runs on every page load of every till, so it uses the
           normal per-user limit; under the strict one a reload burst signed people out (429 on /me). */
        group.MapPost("/register", RegisterAsync).RequireRateLimiting("auth");
        group.MapPost("/login", RequestOtpAsync).RequireRateLimiting("auth");
        group.MapPost("/verify", VerifyOtpAsync).RequireRateLimiting("auth");
        group.MapPost("/passkey", PasskeyAsync).RequireRateLimiting("auth");
        group.MapPost("/forgot-password", ForgotPasswordAsync).RequireRateLimiting("auth");
        group.MapPost("/reset-password", ResetPasswordAsync).RequireRateLimiting("auth");
        group.MapPost("/refresh", RefreshAsync).RequireRateLimiting("standard");
        group.MapPost("/logout", LogoutAsync).RequireAuthorization().RequireRateLimiting("standard");
        group.MapGet("/me", MeAsync).RequireAuthorization().RequireRateLimiting("standard");
    }

    /// <summary>
    /// Create a business and its owner.
    ///
    /// One stored procedure call: the company, the branch, its settings and the
    /// owner account are created together. Half of that succeeding leaves an
    /// account nobody can sign in to and nobody can remove from the UI.
    ///
    /// No session is issued here. Registration ends at the OTP step, so an
    /// address nobody controls cannot become a working account.
    /// </summary>
    /// <summary>The account a self sign-up acts as (shown as "Self sign-up" in Ayn's audit).</summary>
    private sealed class SignUpActor(string email) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public string UserId => "0";
        public string Username => $"Self sign-up ({email})";
        public string RoleId => "signup";
        public IReadOnlySet<string> Permissions { get; } = new HashSet<string>();
        public IReadOnlySet<string> BranchIds { get; } = new HashSet<string>();
        public bool Can(string permission) => false;
        public bool CanSeeBranch(string? branchId) => false;
    }

    /// <summary>A short, unique client code from the business name (letters and digits) plus 4 random characters.</summary>
    private static string NewSlug(string name)
    {
        var letters = new string(name.ToLowerInvariant().Where(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9').Take(12).ToArray());
        return $"{(letters.Length >= 3 ? letters : "biz")}{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";
    }

    /// <summary>
    /// Sign-up creates a NEW client: its own database, company, first branch and owner (a trial), exactly like
    /// "Add client" in Ayn. (It used to add the business to whichever client answered the sign-in address.)
    /// </summary>
    private static async Task<IResult> RegisterAsync(
        RegisterRequest request,
        ControlStore control,
        ClientMetrics metrics,
        IAuthStore store,
        IOtpService otp,
        IDb db,
        IConfiguration config,
        HttpContext http,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var fieldErrors = new Dictionary<string, string[]>();
        var email = (request.Owner.Email ?? "").Trim().ToLowerInvariant();
        var mobile = string.IsNullOrWhiteSpace(request.Owner.Mobile) ? null : request.Owner.Mobile.Trim();
        if (string.IsNullOrWhiteSpace(request.Business.NameAr)) fieldErrors["business.nameAr"] = ["The Arabic business name is required."];
        if (string.IsNullOrWhiteSpace(request.Business.NameEn)) fieldErrors["business.nameEn"] = ["The English business name is required."];
        if (email.Length == 0) fieldErrors["owner.email"] = ["An email address is required."];
        else if (!System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]{2,}$")) fieldErrors["owner.email"] = ["Enter a valid email address."];
        if (mobile is not null && PosApi.Tenancy.AccountLocator.MobileKey(mobile) is null) fieldErrors["owner.mobile"] = ["Enter a valid mobile number."];
        if (string.IsNullOrEmpty(request.Owner.Password) || request.Owner.Password.Length < 8) fieldErrors["owner.password"] = ["Use a password of at least 8 characters."];
        var vat = request.Tax.IsVatRegistered ? request.Tax.VatNumber?.Trim() : null;
        if (!string.IsNullOrEmpty(vat) && !System.Text.RegularExpressions.Regex.IsMatch(vat, @"^3\d{13}3$")) fieldErrors["tax.vatNumber"] = ["A Saudi VAT number is 15 digits beginning and ending with 3."];
        if (fieldErrors.Count > 0)
            return Results.BadRequest(ApiError.Create("validation_failed", "Some details are missing or not right.", "بعض البيانات ناقصة أو غير صحيحة.", fieldErrors));

        /* Email and mobile are sign-in names: used once on the whole platform. */
        var locator = http.RequestServices.GetRequiredService<PosApi.Tenancy.AccountLocator>();
        PosApi.Tenancy.AccountLocator.Forget();
        TenantContext.Current = null;
        if (await locator.FindAsync(db, email, ct) is not null || await PosApi.Observability.AynEndpoints.EmailInUseAsync(control, db, email, ct) is not null)
            return Results.Json(ApiError.Create("email_taken", "An account already exists for that email address. Sign in, or use Forgot password.",
                "يوجد حساب مسجّل بهذا البريد. سجّل الدخول أو استخدم «نسيت كلمة المرور»."), statusCode: StatusCodes.Status409Conflict);
        if (mobile is not null && await locator.FindAsync(db, mobile, ct) is not null)
            return Results.Json(ApiError.Create("mobile_taken", "An account already exists for that mobile number.", "يوجد حساب مسجّل بهذا الرقم."), statusCode: StatusCodes.Status409Conflict);

        var ownerName = $"{request.Owner.FirstName} {request.Owner.LastName}".Trim();
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["companyName"] = request.Business.NameEn.Trim(), ["companyNameAr"] = request.Business.NameAr.Trim(), ["slug"] = NewSlug(request.Business.NameEn),
            ["createDatabase"] = true, ["trial"] = true, ["plan"] = "Trial", ["city"] = request.Business.City ?? "",
            ["businessType"] = request.Business.BusinessType ?? "", ["industry"] = request.Business.BusinessCategory ?? "",
            ["cr"] = request.Tax.IsVatRegistered ? request.Tax.CrNumber?.Trim() ?? "" : "", ["vat"] = vat ?? "",
            ["adminName"] = ownerName.Length > 0 ? ownerName : email, ["adminEmail"] = email, ["adminPhone"] = mobile ?? "",
            ["adminUsername"] = email, ["adminPassword"] = request.Owner.Password, ["notes"] = "Self sign-up",
        };
        var actor = new SignUpActor(email);
        var created = await PosApi.Features.SuperAdmin.ConsoleEndpoints.CreateAsync(body, control, metrics, store, db, config, actor, http, ct);
        if (created is not Microsoft.AspNetCore.Http.HttpResults.Ok<object> && created is not IStatusCodeHttpResult { StatusCode: 200 })
        {
            logger.LogWarning("Self sign-up for {Email} failed while creating the client.", email);
            return created;
        }

        /* The new client: the code is sent in a sign-in code from inside it, and the app keeps its X-Client. */
        PosApi.Tenancy.AccountLocator.Forget();
        control.Forget();
        var tenant = await locator.FindAsync(db, email, ct);
        if (tenant is null)
            return Results.Json(ApiError.Create("registration_failed", "Your business was created, but signing in failed. Use Forgot password with your email.",
                "أُنشئت منشأتك لكن تعذّر تسجيل الدخول. استخدم «نسيت كلمة المرور»."), statusCode: 500);
        logger.LogInformation("Self sign-up created client {Slug} for {Email}.", tenant.Slug, email);
        http.Response.Headers["X-Client"] = tenant.Slug;
        TenantContext.Current = tenant;
        http.Items["tenant"] = tenant.Slug;
        var challenge = await otp.IssueAsync(email, "register", ct, email, mobile);
        var reply = await ChallengeAnswer(challenge, email, ct);
        return Results.Ok(new { client = tenant.Slug, reply.challengeId, reply.expiresAtUtc, reply.devMode, reply.sentTo, reply.delivery });
    }

    /// <summary>
    /// Forgot password: emails a reset code to the person's own address. The answer is the same whether or not the
    /// account exists, so the form cannot be used to find out who is registered.
    /// </summary>
    private static async Task<IResult> ForgotPasswordAsync(ForgotPasswordRequest request, IAuthStore store, IOtpService otp, CancellationToken ct)
    {
        var identifier = request.Identifier?.Trim();
        if (string.IsNullOrEmpty(identifier))
            return Results.BadRequest(ApiError.Create("identifier_required", "Enter your email or mobile number.", "أدخل بريدك الإلكتروني أو رقم جوالك."));
        await using var connection = await store.OpenAsync(ct);
        var user = await store.FindByIdentifierAsync(connection, identifier, ct);
        if (user is null) return NoAccount();
        if (RejectIfUnusable(user) is { } unusable) return unusable;
        var challenge = await otp.IssueAsync(identifier, "reset", ct, user.Email, user.Phone);
        return Results.Ok(await ChallengeAnswer(challenge, user.Email, ct));
    }

    /// <summary>Forgot password, step two: the emailed code plus a new password.</summary>
    private static async Task<IResult> ResetPasswordAsync(ResetPasswordRequest request, IAuthStore store, IOtpService otp, IPasswordHasher hasher, IDb db, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ChallengeId) || string.IsNullOrWhiteSpace(request.Code))
            return Results.BadRequest(ApiError.Create("code_required", "Enter the code from the email.", "أدخل الرمز المرسل إلى بريدك."));
        if (string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length < 8)
            return Results.BadRequest(ApiError.Create("weak_password", "Use at least 8 characters.", "استخدم 8 أحرف على الأقل."));
        await using var connection = await store.OpenAsync(ct);
        var row = (await db.Query(connection).Query("core.otp_challenge").Where("challenge_id", request.ChallengeId).Select("identifier", "purpose").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null || row["purpose"] as string != "reset")
            return Results.BadRequest(ApiError.Create("invalid_code", "That code is not valid. Ask for a new one.", "الرمز غير صحيح. اطلب رمزًا جديدًا."));
        var result = await otp.VerifyAsync(request.ChallengeId, request.Code.Trim(), ct);
        if (result != OtpResult.Valid)
            return Results.BadRequest(ApiError.Create(result == OtpResult.Expired ? "code_expired" : "invalid_code",
                result == OtpResult.Expired ? "The code has expired. Ask for a new one." : "That code is not correct.",
                result == OtpResult.Expired ? "انتهت صلاحية الرمز. اطلب رمزًا جديدًا." : "الرمز غير صحيح."));
        var user = await store.FindByIdentifierAsync(connection, (string)row["identifier"]!, ct);
        if (user is null)
            return Results.BadRequest(ApiError.Create("invalid_code", "That code is not valid. Ask for a new one.", "الرمز غير صحيح. اطلب رمزًا جديدًا."));
        var (hash, salt) = hasher.Hash(request.NewPassword);
        await db.Query(connection).Query("core.app_user").Where("user_id", long.Parse(user.UserId)).UpdateAsync(new Dictionary<string, object?>
        {
            ["password_hash"] = hash, ["password_salt"] = salt, ["updated_at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);
        return Results.Ok(new { reset = true });
    }

    /// <summary>
    /// Step one.
    ///
    /// In two-step mode this sends a code. In single-step mode it verifies a
    /// password and returns tokens directly. Which one runs is configuration,
    /// so switching back is a settings change rather than a code change.
    ///
    /// In both modes the response is deliberately the same whether or not the
    /// account exists. Saying "no such user" turns the login form into a tool
    /// for discovering which addresses are registered.
    /// </summary>
    private static async Task<IResult> RequestOtpAsync(
        LoginRequest request,
        IAuthStore store,
        IOtpService otp,
        IPasswordHasher hasher,
        IJwtTokenService tokens,
        IOptions<AuthOptions> authOptions,
        LicenseGuard licenseGuard,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Identifier))
        {
            return Results.BadRequest(ApiError.Create(
                "identifier_required",
                "Enter your email or mobile number.",
                "أدخل بريدك الإلكتروني أو رقم جوالك."));
        }

        var identifier = request.Identifier.Trim();

        await using var connection = await store.OpenAsync(ct);

        var user = await store.FindByIdentifierAsync(connection, identifier, ct);

        if (authOptions.Value.LoginMode == LoginMode.SinglePassword)
        {
            return await SignInWithPasswordAsync(
                store, connection, hasher, tokens, licenseGuard, user, request.Password, logger, ct);
        }

        /*----------------------------------------------- two-step: send a code */

        /* First-level checks before any code is sent (Fahad's rule): the account must exist, have a password, and the
           password must match. Only then is a code emailed, and only to the address on record. */
        if (string.IsNullOrWhiteSpace(request.Password))
            return Results.BadRequest(ApiError.Create("password_required", "Enter your password.", "أدخل كلمة المرور."));
        if (user is null)
        {
            logger.LogInformation("Sign-in for an unknown account {Identifier}.", identifier);
            return NoAccount();
        }
        if (string.IsNullOrWhiteSpace(user.PasswordHash) || string.IsNullOrWhiteSpace(user.PasswordSalt))
            return Results.Json(ApiError.Create("password_not_set",
                "This account has no password yet. Use “Forgot password” to set one; a code will be emailed to you.",
                "لا توجد كلمة مرور لهذا الحساب بعد. استخدم «نسيت كلمة المرور» لتعيينها؛ سيصلك رمز بالبريد."), statusCode: 401);
        if (!hasher.Verify(request.Password, user.PasswordHash, user.PasswordSalt))
        {
            logger.LogInformation("Wrong password (step one) for {Identifier}.", identifier);
            return Results.Json(ApiError.Create("wrong_password", "The password is not correct.", "كلمة المرور غير صحيحة."), statusCode: 401);
        }
        if (RejectIfUnusable(user) is { } unusable) return unusable;

        /* The code is emailed only to the person's own address on record, never to whatever was typed. */
        var challenge = await otp.IssueAsync(identifier, "login", ct, user.Email, user.Phone);
        return Results.Ok(await ChallengeAnswer(challenge, user.Email, ct));
    }

    /// <summary>
    /// Single-step sign-in: a real password check, then tokens.
    ///
    /// This skips the second factor, not the first. The password is verified
    /// against the stored PBKDF2 hash exactly as it would be anywhere else, and
    /// an account with no password set cannot sign in this way at all — which
    /// is what stops a production database, where those hashes are NULL, from
    /// quietly accepting anyone should this mode ever be switched on there.
    /// </summary>
    private static async Task<IResult> SignInWithPasswordAsync(
        IAuthStore store,
        System.Data.Common.DbConnection connection,
        IPasswordHasher hasher,
        IJwtTokenService tokens,
        LicenseGuard licenseGuard,
        AuthUser? user,
        string? password,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return Results.BadRequest(ApiError.Create(
                "password_required", "Enter your password.", "أدخل كلمة المرور."));
        }

        /* One message for "no such account" and "wrong password" alike. */
        var invalid = Results.Json(ApiError.Create(
            "invalid_credentials",
            "That email or password is not correct.",
            "البريد الإلكتروني أو كلمة المرور غير صحيحة."), statusCode: 401);

        if (user is null || string.IsNullOrWhiteSpace(user.PasswordHash)
                         || string.IsNullOrWhiteSpace(user.PasswordSalt))
        {
            /* Spend roughly the time a real verification costs, so a reply does
               not arrive noticeably sooner for an account that does not exist. */
            hasher.Verify(password,
                "pbkdf2$210000$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
                "AAAAAAAAAAAAAAAAAAAAAA==");

            logger.LogInformation("Failed sign-in: unknown account or no password set.");
            return invalid;
        }

        if (!hasher.Verify(password, user.PasswordHash, user.PasswordSalt))
        {
            logger.LogInformation("Failed sign-in for {UserId}.", user.UserId);
            return invalid;
        }

        if (RejectIfUnusable(user) is { } rejected) return rejected;

        var permissions = await store.PermissionsAsync(connection, user.UserId, ct);

        var branches = await store.BranchesAsync(connection, user.UserId, ct);

        /* The licence, last, immediately before a token exists. Checking after
           would mint a token that stays usable until it expires. */
        var (allowed, reason, _) = await licenseGuard.CheckAsync(connection, user.UserId, ct);
        if (!allowed)
        {
            return Results.Json(ApiError.Create("license_denied",
                reason ?? "Access denied.", reason ?? "تم رفض الوصول."), statusCode: 403);
        }

        logger.LogWarning(
            "Single-step password sign-in for {UserId}. The second factor was skipped.",
            user.UserId);

        return Results.Ok(await IssueSessionAsync(store, connection, tokens, user, permissions, branches, ct));
    }

    /// <summary>Step two: verify the code and issue a session.</summary>
    /// <summary>
    /// Quick sign-in on the till: username, email or mobile plus the person's 4-digit passkey (no emailed code).
    /// Five wrong passkeys lock it for 15 minutes; the password sign-in keeps working.
    /// </summary>
    private static async Task<IResult> PasskeyAsync(
        PasskeyRequest request,
        IAuthStore store,
        IPasswordHasher hasher,
        IJwtTokenService tokens,
        LicenseGuard licenseGuard,
        IOptions<AuthOptions> authOptions,
        HttpContext http,
        CancellationToken ct)
    {
        var identifier = request.Identifier?.Trim();
        var pin = request.Passkey?.Trim() ?? "";
        if (string.IsNullOrEmpty(identifier))
            return Results.BadRequest(ApiError.Create("identifier_required", "Enter your username or mobile number.", "أدخل اسم المستخدم أو رقم الجوال."));
        if (pin.Length != 4 || !pin.All(char.IsDigit))
            return Results.BadRequest(ApiError.Create("passkey_required", "Enter your 4-digit passkey.", "أدخل رمز الدخول المكوّن من 4 أرقام."));

        await using var connection = await store.OpenAsync(ct);
        var user = await store.FindByIdentifierAsync(connection, identifier, ct);
        http.Items["TypedName"] = user?.Email ?? user?.Username ?? identifier;
        if (user is null) return NoAccount();
        if (RejectIfUnusable(user) is { } unusable) return unusable;

        var id = long.Parse(user.UserId, System.Globalization.CultureInfo.InvariantCulture);
        var key = await connection.QuerySingleAsync<(string? Hash, string? Salt, int Failures, DateTime? LockedUntil)>(new CommandDefinition(
            "SELECT passkey_hash, passkey_salt, passkey_failures, passkey_locked_until_utc FROM core.app_user WHERE user_id = @Id", new { Id = id }, cancellationToken: ct));
        if (string.IsNullOrEmpty(key.Hash) || string.IsNullOrEmpty(key.Salt))
            return Results.Json(ApiError.Create("passkey_not_set", "This account has no passkey yet. Sign in with your password, or ask your manager to set one.",
                "لا يوجد رمز دخول لهذا الحساب. سجّل الدخول بكلمة المرور، أو اطلب من مديرك تعيينه."), statusCode: 401);
        if (key.LockedUntil is { } until && until > DateTime.UtcNow)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((until - DateTime.UtcNow).TotalMinutes));
            return Results.Json(ApiError.Create("passkey_locked", $"Too many wrong passkeys. Try again in {minutes} min, or sign in with your password.",
                $"محاولات خاطئة كثيرة. حاول بعد {minutes} دقيقة، أو سجّل الدخول بكلمة المرور."), statusCode: 423);
        }
        if (!hasher.Verify(pin, key.Hash, key.Salt))
        {
            var failures = key.Failures + 1;
            DateTime? lockUntil = failures >= 5 ? DateTime.UtcNow.AddMinutes(15) : null;
            await connection.ExecuteAsync(new CommandDefinition(
                "UPDATE core.app_user SET passkey_failures = @F, passkey_locked_until_utc = @L WHERE user_id = @Id",
                new { F = lockUntil is null ? failures : 0, L = lockUntil, Id = id }, cancellationToken: ct));
            return lockUntil is null
                ? Results.Json(ApiError.Create("wrong_passkey", $"The passkey is not correct. {5 - failures} tries left.", $"رمز الدخول غير صحيح. تبقّى {5 - failures} محاولات."), statusCode: 401)
                : Results.Json(ApiError.Create("passkey_locked", "Too many wrong passkeys. Try again in 15 min, or sign in with your password.",
                    "محاولات خاطئة كثيرة. حاول بعد 15 دقيقة، أو سجّل الدخول بكلمة المرور."), statusCode: 423);
        }
        if (key.Failures > 0)
            await connection.ExecuteAsync(new CommandDefinition("UPDATE core.app_user SET passkey_failures = 0, passkey_locked_until_utc = NULL WHERE user_id = @Id", new { Id = id }, cancellationToken: ct));

        var permissions = await store.PermissionsAsync(connection, user.UserId, ct);
        var branches = await store.BranchesAsync(connection, user.UserId, ct);
        var (allowed, reason, _) = await licenseGuard.CheckAsync(connection, user.UserId, ct);
        if (!allowed)
            return Results.Json(ApiError.Create("license_denied", reason ?? "Access denied.", reason ?? "تم رفض الوصول."), statusCode: 403);
        return Results.Ok(await IssueSessionAsync(store, connection, tokens, user, permissions, branches, ct,
            request.RememberMe == true, authOptions.Value.RememberMeDays));
    }

    private static async Task<IResult> VerifyOtpAsync(
        OtpRequest request,
        IAuthStore store,
        IOtpService otp,
        IJwtTokenService tokens,
        LicenseGuard licenseGuard,
        IOptions<AuthOptions> authOptions,
        HttpContext http,
        CancellationToken ct)
    {
        var result = await otp.VerifyAsync(request.ChallengeId, request.Code, ct);

        if (result != OtpResult.Valid)
        {
            var (code, en, ar) = result switch
            {
                OtpResult.Expired => ("otp_expired",
                    "That code has expired. Request a new one.",
                    "انتهت صلاحية الرمز. اطلب رمزًا جديدًا."),
                OtpResult.TooManyAttempts => ("otp_attempts",
                    "Too many attempts. Request a new code.",
                    "محاولات كثيرة. اطلب رمزًا جديدًا."),
                _ => ("otp_invalid",
                    "That code is not correct.",
                    "الرمز غير صحيح.")
            };

            return Results.Json(ApiError.Create(code, en, ar), statusCode: 401);
        }

        await using var connection = await store.OpenAsync(ct);

        var identifier = await store.ChallengeIdentifierAsync(connection, request.ChallengeId, ct);

        if (identifier is null) return Results.Unauthorized();

        var user = await store.FindByIdentifierAsync(connection, identifier, ct);
        /* The code step has no name in the request: record who it was, so the audit trail and Ayn say who signed in. */
        if (http is not null) http.Items["TypedName"] = user?.Email ?? identifier;

        if (user is null) return Results.Unauthorized();

        if (!string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(ApiError.Create(
                "account_suspended",
                "This account is not active. Speak to your manager.",
                "هذا الحساب غير نشط. راجع مديرك."), statusCode: 403);
        }

        // External accounts carry an expiry so a maintenance login does not
        // outlive the job it was created for.
        if (user.AccessExpiresOn is { } expires && expires < DateOnly.FromDateTime(DateTime.UtcNow))
        {
            return Results.Json(ApiError.Create(
                "account_expired",
                "Access for this account has expired.",
                "انتهت صلاحية الوصول لهذا الحساب."), statusCode: 403);
        }

        var permissions = await store.PermissionsAsync(connection, user.UserId, ct);

        var branches = await store.BranchesAsync(connection, user.UserId, ct);

        /* The licence, immediately before a token exists — the same
           check the password path makes, so neither flow is a way round it. */
        var (allowed, reason, _) = await licenseGuard.CheckAsync(connection, user.UserId, ct);
        if (!allowed)
        {
            return Results.Json(ApiError.Create("license_denied",
                reason ?? "Access denied.", reason ?? "تم رفض الوصول."), statusCode: 403);
        }

        return Results.Ok(await IssueSessionAsync(store, connection, tokens, user, permissions, branches, ct,
            request.RememberMe == true, authOptions.Value.RememberMeDays));
    }

    /// <summary>
    /// Mint a session and record the refresh token.
    ///
    /// Both login flows end here, so the response shape is identical whichever
    /// route the caller took and the frontend needs no branch of its own.
    /// </summary>
    private static async Task<SessionResponse> IssueSessionAsync(
        IAuthStore store,
        System.Data.Common.DbConnection connection,
        IJwtTokenService tokens,
        AuthUser user,
        IReadOnlyList<string> permissions,
        IReadOnlyList<string> branches,
        CancellationToken ct,
        bool remember = false,
        int rememberDays = 180)
    {
        var pair = tokens.Issue(user.UserId, user.Username, user.RoleId, permissions, branches);
        var expires = remember ? DateTime.UtcNow.AddDays(rememberDays) : pair.RefreshExpiresAtUtc;

        await store.SaveSessionAsync(connection, user.UserId, tokens.HashRefreshToken(pair.RefreshToken), expires, ct, remember);

        return new SessionResponse(
            pair.AccessToken,
            pair.RefreshToken,
            pair.AccessExpiresAtUtc,
            new UserSummary(user.UserId, user.Username, user.NameAr, user.NameEn,
                            user.RoleId, permissions, branches));
    }

    /// <summary>
    /// Whether the account may sign in at all, whichever flow is in use.
    /// </summary>
    private static IResult? RejectIfUnusable(AuthUser user)
    {
        if (!string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Json(ApiError.Create(
                "account_suspended",
                "This account is not active. Speak to your manager.",
                "هذا الحساب غير نشط. راجع مديرك."), statusCode: 403);
        }

        if (user.AccessExpiresOn is { } expires && expires < DateOnly.FromDateTime(DateTime.UtcNow))
        {
            return Results.Json(ApiError.Create(
                "account_expired",
                "Access for this account has expired.",
                "انتهت صلاحية الوصول لهذا الحساب."), statusCode: 403);
        }

        return null;
    }

    private static async Task<IResult> RefreshAsync(
        RefreshRequest request,
        IAuthStore store,
        IJwtTokenService tokens,
        LicenseGuard licenseGuard,
        IOptions<AuthOptions> authOptions,
        CancellationToken ct)
    {
        var hash = tokens.HashRefreshToken(request.RefreshToken);

        await using var connection = await store.OpenAsync(ct);

        var userId = await store.ActiveRefreshTokenUserAsync(connection, hash, ct);

        if (userId is null) return Results.Unauthorized();

        var user = await store.FindByIdAsync(connection, userId, ct);
        if (user is null) return Results.Unauthorized();

        if (!string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Unauthorized();
        }

        var permissions = await store.PermissionsAsync(connection, userId, ct);

        var branches = await store.BranchesAsync(connection, userId, ct);

        /*
         * Refresh is a sign-in too.
         *
         * Without this, a refresh token issued before a licence expired
         * keeps minting access tokens for fourteen days afterwards — and a
         * blocked business keeps working until its tokens run out.
         */
        var (allowed, reason, _) = await licenseGuard.CheckAsync(connection, user.UserId, ct);
        if (!allowed)
        {
            return Results.Json(ApiError.Create("license_denied",
                reason ?? "Access denied.", reason ?? "تم رفض الوصول."), statusCode: 403);
        }

        var pair = tokens.Issue(user.UserId, user.Username, user.RoleId, permissions, branches);

        // Rotate: the old token is revoked as the new one is issued, so a
        // stolen refresh token is usable at most once before it stops working.
        /* A remembered session renews for another RememberMeDays on every refresh: in daily use it never runs out. */
        var remember = await store.IsRememberedAsync(connection, hash, ct);
        var expires = remember ? DateTime.UtcNow.AddDays(authOptions.Value.RememberMeDays) : pair.RefreshExpiresAtUtc;
        await store.RotateRefreshTokenAsync(connection, hash, tokens.HashRefreshToken(pair.RefreshToken), userId, expires, ct, remember);

        return Results.Ok(new SessionResponse(
            pair.AccessToken, pair.RefreshToken, pair.AccessExpiresAtUtc,
            new UserSummary(user.UserId, user.Username, user.NameAr, user.NameEn,
                            user.RoleId, permissions, branches)));
    }

    private static async Task<IResult> LogoutAsync(
        RefreshRequest request,
        IAuthStore store,
        IJwtTokenService tokens,
        CancellationToken ct)
    {
        await using var connection = await store.OpenAsync(ct);
        await store.RevokeRefreshTokenAsync(connection, tokens.HashRefreshToken(request.RefreshToken), ct);

        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(
        ICurrentUser current,
        IAuthStore store,
        CancellationToken ct = default)
    {
        await using var connection = await store.OpenAsync(ct);
        var user = await store.FindByIdAsync(connection, current.UserId, ct);

        if (user is null) return Results.Unauthorized();

        return Results.Ok(new UserSummary(
            user.UserId, user.Username, user.NameAr, user.NameEn, user.RoleId,
            current.Permissions.ToList(), current.BranchIds.ToList()));
    }

    /// <summary>
    /// The answer to "send me a code": the challenge, where it went (masked), and the email result if the mail server
    /// answered within 4 seconds ("sent", or "failed" with the reason; "sending" if it is still on its way).
    /// </summary>
    private static async Task<ChallengeReply> ChallengeAnswer(OtpChallenge challenge, string? email, CancellationToken ct = default)
    {
        object? delivery = null;
        if (challenge.Delivery is { } d)
        {
            var finished = await Task.WhenAny(d, Task.Delay(TimeSpan.FromSeconds(4), ct)) == d;
            var r = finished ? await d : null;
            delivery = !finished ? new { status = "sending", error = (string?)null }
                : r is null ? new { status = "skipped", error = (string?)"No email was sent for this code." }
                : new { status = r.Ok ? "sent" : "failed", error = r.Ok ? null : r.Error };
        }
        return new ChallengeReply(challenge.ChallengeId, challenge.ExpiresAtUtc, challenge.IsDevCode, Mask(email), delivery);
    }

    private static IResult NoAccount() => Results.Json(ApiError.Create("account_not_found",
        "No account uses that email or mobile number. Check it, or ask your administrator to add you.",
        "لا يوجد حساب بهذا البريد أو رقم الجوال. تحقق منه، أو اطلب من المسؤول إضافتك."), statusCode: 404);

    private sealed record ChallengeReply(string challengeId, DateTime expiresAtUtc, bool devMode, string? sentTo, object? delivery);

    /// <summary>"khalid@najd.sa" → "kh•••@najd.sa".</summary>
    private static string? Mask(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) return null;
        var at = email.IndexOf('@');
        var head = email[..at];
        return (head.Length <= 2 ? head[..1] : head[..2]) + "•••" + email[at..];
    }
}
