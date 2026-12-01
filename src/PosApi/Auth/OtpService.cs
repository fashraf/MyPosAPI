using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Options;
using PosApi.Data;

namespace PosApi.Auth;

public sealed record OtpChallenge(string ChallengeId, DateTime ExpiresAtUtc, bool IsDevCode);

public enum OtpResult { Valid, Invalid, Expired, TooManyAttempts, NotFound }

public interface IOtpService
{
    /// <summary>Creates a code. When emailTo is given (a known person's own address) the code is emailed to them.</summary>
    Task<OtpChallenge> IssueAsync(string identifier, string purpose, CancellationToken ct, string? emailTo = null);
    Task<OtpResult> VerifyAsync(string challengeId, string code, CancellationToken ct);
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

    public OtpService(
        PosApi.Data.IDb db,
        IPasswordHasher hasher,
        IOptions<AuthOptions> options,
        IHostEnvironment environment,
        ILogger<OtpService> logger,
        PosApi.Features.Notifications.Notifier? notifier = null)
    {
        _notifier = notifier;
        _db = db;
        _hasher = hasher;
        _options = options.Value;
        _environment = environment;
        _logger = logger;
    }

    /* For now (no SMS/e-mail sender yet) the fixed code is allowed in every environment when switched on.
       Remove Auth:UseFixedDevOtp once a sender is connected: with it, knowing someone's email is enough to sign in. */
    private bool UseDevCode => _options.UseFixedDevOtp;

    public async Task<OtpChallenge> IssueAsync(string identifier, string purpose, CancellationToken ct, string? emailTo = null)
    {
        var code = UseDevCode ? _options.FixedDevOtp : GenerateCode(_options.OtpLength);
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
        else
        {
            // The code itself is never logged.
            _logger.LogInformation("OTP issued for {Identifier}, purpose {Purpose}.", identifier, purpose);
            if (!string.IsNullOrWhiteSpace(emailTo) && _notifier is not null)
            {
                var settings = await _notifier.SettingsAsync(ct);
                var wanted = settings.EmailEnabled && (purpose == "reset" ? settings.ForgotPasswordEmail : settings.OtpEmail);
                if (wanted)
                {
                    var (subject, en, ar) = purpose == "reset"
                        ? ("Your password reset code", "Use this code to set a new password. It expires in " + _options.OtpValidMinutes + " minutes.", "استخدم هذا الرمز لتعيين كلمة مرور جديدة.")
                        : ("Your sign-in code", "Use this code to sign in. It expires in " + _options.OtpValidMinutes + " minutes.", "استخدم هذا الرمز لتسجيل الدخول.");
                    await _notifier.EmailAsync(purpose == "reset" ? "forgot_password" : "otp", emailTo, subject,
                        PosApi.Features.Notifications.Notifier.Wrap(subject, en + PosApi.Features.Notifications.Notifier.CodeBox(code), subject == "Your sign-in code" ? "رمز الدخول" : "رمز إعادة التعيين", ar + PosApi.Features.Notifications.Notifier.CodeBox(code)),
                        identifier, ct, settings.SenderName);
                }
            }
        }

        return new OtpChallenge(challengeId, expiresAt, UseDevCode);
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
