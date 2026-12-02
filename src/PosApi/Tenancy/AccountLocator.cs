using System.Collections.Concurrent;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Tenancy;

/// <summary>
/// One sign-in address for every client: finds which client a person belongs to from their email or mobile
/// (both are unique across the platform), so nobody needs their client's own web address to sign in.
/// </summary>
public sealed class AccountLocator(ControlStore control, ILogger<AccountLocator> logger)
{
    private static readonly ConcurrentDictionary<string, (string? Slug, DateTime At)> Cache = new();
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    /// <summary>Digits only, last 9 (0501234567, +966501234567 and 966 50 123 4567 are the same mobile).</summary>
    public static string? MobileKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var digits = new string(value.Where(char.IsDigit).ToArray());
        return digits.Length < 7 ? null : digits.Length > 9 ? digits[^9..] : digits;
    }

    public static bool Matches(string identifier, string? email, string? phone, string? username)
    {
        var id = identifier.Trim();
        if (string.Equals(id, email?.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(id, username?.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return !id.Contains('@') && MobileKey(id) is { } k && k == MobileKey(phone);
    }

    /// <summary>The client whose users include this email or mobile, or null.</summary>
    public async Task<TenantInfo?> FindAsync(IDb db, string identifier, CancellationToken ct)
    {
        var key = identifier.Trim().ToLowerInvariant();
        if (key.Length == 0) return null;
        var all = (await control.AllAsync(ct)).Where(t => t.Status != "suspended").ToList();
        if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheFor)
            return all.FirstOrDefault(t => t.Slug == hit.Slug);

        var found = await Task.WhenAll(all.Select(async t => await HasAsync(db, t, key, ct) ? t : null));
        var match = found.FirstOrDefault(t => t is not null);
        Cache[key] = (match?.Slug, DateTime.UtcNow);
        return match;
    }

    public static void Forget() => Cache.Clear();

    private async Task<bool> HasAsync(IDb db, TenantInfo tenant, string identifier, CancellationToken ct)
    {
        TenantContext.Current = tenant;
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn).Query("core.app_user").Select("email", "phone", "username");
            var mobile = identifier.Contains('@') ? null : MobileKey(identifier);
            q = mobile is null
                ? q.Where(w => w.WhereRaw("LOWER(email) = ?", identifier).OrWhereRaw("LOWER(username) = ?", identifier))
                : q.Where(w => w.WhereLike("phone", "%" + mobile[^4..]).OrWhereRaw("LOWER(username) = ?", identifier));
            var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return rows.Any(r => Matches(identifier, r["email"] as string, r["phone"] as string, r["username"] as string));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not look for an account in client {Slug}.", tenant.Slug);
            return false;
        }
        finally { TenantContext.Current = null; }
    }
}
