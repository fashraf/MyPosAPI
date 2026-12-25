using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Options;
using PosApi.Data;

namespace PosApi.Auth;

public sealed record OtpChallenge(string ChallengeId, DateTime ExpiresAtUtc, bool IsDevCode)
{
    /// <summary>The email send, running on its own: finished = the mail server's answer (sent or why not).</summary>
    public Task<PosApi.Features.Notifications.SendResult?>? Delivery { get; init; }
}

public enum OtpResult { Valid, Invalid, Expired, TooManyAttempts, NotFound }

public interface IOtpService
{
    /// <summary>Creates a code. When emailTo is given (a known person's own address) the code is emailed to them.</summary>
    Task<OtpChallenge> IssueAsync(string identifier, string purpose, CancellationToken ct, string? emailTo = null, string? smsTo = null);
    Task<OtpResult> VerifyAsync(string challengeId, string code, CancellationToken ct);

    /// <summary>Seconds before another code may be sent to this person for this purpose (0 = now). See <see cref="OtpService.ResendSeconds"/>.</summary>
    Task<int> WaitBeforeNextAsync(string identifier, string purpose, CancellationToken ct);
}

/// <summary>
/// One-time codes.
///
/// The code is stored hashed, exactly like a password — an OTP sitting in
/// plaintext in a table is a credential anyone with read access can use before
/// it expires. Attempts are counted so a four-digit code cannot simply be
/// guessed: ten thousand possibilities fall in seconds without a limit.
/// </summary>
public sealed class OtpService : IOtpService
{
    private readonly PosApi.Data.IDb _db;
    private readonly IPasswordHasher _hasher;
    private readonly AuthOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<OtpService> _logger;
    private readonly PosApi.Features.Notifications.Notifier? _notifier;
    private readonly IServiceProvider? _services;

    public OtpService(
        PosApi.Data.IDb db,
        IPasswordHasher hasher,
        IOptions<AuthOptions> options,
        IHostEnvironment environment,
        ILogger<OtpService> logger,
        PosApi.Features.Notifications.Notifier? notifier = null,
        IServiceProvider? services = null)
    {
        _notifier = notifier;
        _services = services;
        _db = db;
        _hasher = hasher;
        _options = options.Value;
        _environment = environment;
        _logger = logger;
    }

    /* For now (no SMS/e-mail sender yet) the fixed code is allowed in every environment when switched on.
       Remove Auth:UseFixedDevOtp once a sender is connected: with it, knowing someone's email is enough to sign in. */
    private bool UseDevCode => _options.UseFixedDevOtp;

    /// <summary>The QA suite's accounts (AuthOptions.QaEmail, comma-separated): fixed code, nothing emailed. Exact address match.</summary>
    private bool IsQa(string identifier, string? emailTo) =>
        !string.IsNullOrWhiteSpace(_options.QaEmail) && !string.IsNullOrWhiteSpace(_options.QaOtp) && !_environment.IsProduction()
        && _options.QaEmail.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(q => string.Equals(identifier, q, StringComparison.OrdinalIgnoreCase) || string.Equals(emailTo, q, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// One code every 30 seconds per person and purpose: "Resend code" counts down on screen, and the server holds the
    /// same rule, so a script or a double tap cannot fill someone's inbox. Not applied to the fixed test code.
    /// </summary>
    public const int ResendSeconds = 30;

    public async Task<int> WaitBeforeNextAsync(string identifier, string purpose, CancellationToken ct)
    {
        if (UseDevCode || IsQa(identifier, null)) return 0;
        await using var connection = await _db.OpenAsync(ct);
        var last = await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT MAX(created_at_utc) FROM core.otp_challenge WHERE identifier = @Identifier AND purpose = @Purpose",
            new { Identifier = identifier, Purpose = purpose }, cancellationToken: ct));
        if (last is null) return 0;
        var left = ResendSeconds - (DateTime.UtcNow - DateTime.SpecifyKind(last.Value, DateTimeKind.Utc)).TotalSeconds;
        return left > 0 ? (int)Math.Ceiling(left) : 0;
    }

    public async Task<OtpChallenge> IssueAsync(string identifier, string purpose, CancellationToken ct, string? emailTo = null, string? smsTo = null)
    {
        var qa = IsQa(identifier, emailTo);
        var code = UseDevCode ? _options.FixedDevOtp : qa ? _options.QaOtp! : GenerateCode(_options.OtpLength);
        Task<PosApi.Features.Notifications.SendResult?>? delivery = null;
        var (hash, salt) = _hasher.Hash(code);

        var challengeId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTime.UtcNow.AddMinutes(_options.OtpValidMinutes);

        await using var connection = await _db.OpenAsync(ct);

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO core.otp_challenge
                (challenge_id, identifier, purpose, code_hash, code_salt, expires_at_utc, attempts, created_at_utc)
            VALUES
                (@ChallengeId, @Identifier, @Purpose, @CodeHash, @CodeSalt, @ExpiresAtUtc, 0, @Now);
            """,
            new
            {
                ChallengeId = challengeId,
                Identifier = identifier,
                Purpose = purpose,
                CodeHash = hash,
                CodeSalt = salt,
                ExpiresAtUtc = expiresAt,
                Now = DateTime.UtcNow
            },
            cancellationToken: ct));

        if (UseDevCode)
        {
            _logger.LogWarning(
                "Development OTP in use for {Identifier}. This is an authentication bypass.",
                identifier);
        }
        else if (qa)
        {
            _logger.LogInformation("QA account sign-in code issued for {Identifier} ({Purpose}); nothing emailed.", identifier, purpose);
        }
        else
        {
            // The code itself is never logged.
            _logger.LogInformation("OTP issued for {Identifier}, purpose {Purpose}.", identifier, purpose);
            /* Sent in the background: the sign-in screen moves to "enter the code" at once while the email (and SMS)
               go out in parallel, instead of waiting for the mail server first. */
            if ((!string.IsNullOrWhiteSpace(emailTo) || !string.IsNullOrWhiteSpace(smsTo)) && _services is not null)
            {
                var minutes = _options.OtpValidMinutes;
                var until = expiresAt;
                var done = new TaskCompletionSource<PosApi.Features.Notifications.SendResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
                delivery = done.Task;
                PosApi.Features.Notifications.Notifier.InBackground(_services, async notifier =>
                {
                    try
                    {
                        var settings = await notifier.SettingsAsync(CancellationToken.None);
                        var business = await notifier.BusinessNameAsync(CancellationToken.None);
                        Task<PosApi.Features.Notifications.SendResult>? email = null;
                        /* The sign-in code is always sent; the reset code follows the business's choice. */
                        if (!string.IsNullOrWhiteSpace(emailTo) && (purpose != "reset" || settings.ForgotPasswordEmail))
                        {
                            var (subject, html) = PosApi.Features.Notifications.EmailTemplates.Otp(business, code, minutes, purpose == "reset", until);
                            email = notifier.EmailAsync(purpose == "reset" ? "forgot_password" : "otp", emailTo!, subject, html, identifier, CancellationToken.None);
                        }
                        /* The same code by SMS to the person's own mobile when "code by SMS" is on and an SMS account is set. */
                        Task? sms = null;
                        /* Whether the code also goes by SMS is the platform's choice (Ayn → Settings → Client notifications), checked in SmsAsync. */
                        if (!string.IsNullOrWhiteSpace(smsTo) && purpose != "register")
                        {
                            var text = $"{business}: {code} is your {(purpose == "reset" ? "password reset" : "sign-in")} code. Valid {minutes} min. / رمز التحقق: {code}";
                            sms = notifier.SmsAsync(purpose == "reset" ? "forgot_password" : "otp", smsTo!, text, identifier, CancellationToken.None);
                        }
                        done.TrySetResult(email is null ? null : await email);
                        if (sms is not null) await sms;
                    }
                    catch (Exception ex)
                    {
                        /* Anything that broke before the mail server was even reached is recorded too, so it shows in Ayn's
                           message log and the sign-in screen can say what happened. */
                        var failed = new PosApi.Features.Notifications.SendResult(false, "failed", null, $"The code email could not be prepared: {ex.GetType().Name}: {ex.Message}");
                        done.TrySetResult(failed);
                        if (!string.IsNullOrWhiteSpace(emailTo)) await notifier.RecordAsync("email", purpose == "reset" ? "forgot_password" : "otp", emailTo!, "Sign-in code", failed, identifier);
                        throw;
                    }
                });
            }
        }

        return new OtpChallenge(challengeId, expiresAt, UseDevCode) { Delivery = delivery };
    }

    public async Task<OtpResult> VerifyAsync(string challengeId, string code, CancellationToken ct)
    {
        await using var connection = await _db.OpenAsync(ct);

        var row = await connection.QuerySingleOrDefaultAsync<OtpRow>(new CommandDefinition(
            """
            SELECT challenge_id, code_hash, code_salt, expires_at_utc, attempts, consumed_at_utc
            FROM core.otp_challenge
            WHERE challenge_id = @ChallengeId
            """,
            new { ChallengeId = challengeId },
            cancellationToken: ct));

        if (row is null || row.ConsumedAtUtc is not null) return OtpResult.NotFound;
        if (row.ExpiresAtUtc < DateTime.UtcNow) return OtpResult.Expired;
        if (row.Attempts >= _options.OtpMaxAttempts) return OtpResult.TooManyAttempts;

        // Count the attempt before checking it. Incrementing afterwards would
        // let a caller who abandons the request retry without cost.
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE core.otp_challenge SET attempts = attempts + 1 WHERE challenge_id = @ChallengeId",
            new { ChallengeId = challengeId },
            cancellationToken: ct));

        if (!_hasher.Verify(code, row.CodeHash, row.CodeSalt)) return OtpResult.Invalid;

        // Consume it. A one-time code that works twice is not one-time.
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE core.otp_challenge SET consumed_at_utc = @Now WHERE challenge_id = @ChallengeId",
            new { ChallengeId = challengeId, Now = DateTime.UtcNow },
            cancellationToken: ct));

        return OtpResult.Valid;
    }

    private static string GenerateCode(int length)
    {
        // RandomNumberGenerator, not Random: a predictable OTP is no OTP.
        var max = (int)Math.Pow(10, length);
        var value = RandomNumberGenerator.GetInt32(0, max);
        return value.ToString(new string('0', length));
    }

    private sealed record OtpRow
    {
        public string ChallengeId { get; init; } = string.Empty;
        public string CodeHash { get; init; } = string.Empty;
        public string CodeSalt { get; init; } = string.Empty;
        public DateTime ExpiresAtUtc { get; init; }
        public int Attempts { get; init; }
        public DateTime? ConsumedAtUtc { get; init; }
    }
}
