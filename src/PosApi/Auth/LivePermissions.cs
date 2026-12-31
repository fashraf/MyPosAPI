using System.Collections.Concurrent;
using PosApi.Features.Access;
using PosApi.Tenancy;

namespace PosApi.Auth;

/// <summary>
/// RBAC-01: what a signed-in user may do <i>now</i>, read from the database (role grants plus per-user grants, minus
/// per-user denials, only while the user is active and not expired) and kept for a few seconds.
///
/// Before, permissions were copied into the 30-minute access token: a role edited, a grant removed or a user disabled
/// still worked until the token ran out. Now every permission check reads this, so a change applies within
/// <see cref="Ttl"/> (and at once on the server that made the change, which drops its copy).
///
/// Aliases: a few older server keys are granted through the key the role editor shows, so the screen and the
/// server can never disagree about them (sales.refund ⇐ Sales › Return or POS › Return sale; kitchen.update ⇐
/// Kitchen › Bump; inventory.restock ⇐ Inventory › Receive stock; the cancel endpoint serves both Sales › Void and POS › Void sale).
/// </summary>
public sealed class LivePermissions
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);

    public static readonly IReadOnlyDictionary<string, string[]> ImpliedBy = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["sales.refund"] = ["sales.return", "pos.return_sale"],
        ["sales.void"] = ["pos.void_sale"],
        /* The cash-shift endpoints carry the older key; the role editor calls it Cash shifts › Manage. */
        ["pos.open_drawer"] = ["shifts.manage"],
        ["kitchen.update"] = ["kitchen.bump"],
        ["inventory.restock"] = ["inventory.purchase_entry"],
    };

    private readonly ConcurrentDictionary<string, (DateTime At, HashSet<string>? Keys)> _cache = new();
    public const string ItemKey = "live-permissions";
    private readonly ConcurrentDictionary<string, long> _generation = new();

    /// <summary>Drop what is kept for this client (after a role, grant or user change).</summary>
    public void Invalidate() => _generation.AddOrUpdate(TenantContext.Key, 1, (_, g) => g + 1);

    public async Task<HashSet<string>?> ForAsync(IServiceProvider services, string userId, CancellationToken ct)
    {
        var tenant = TenantContext.Key;
        var key = $"{tenant}:{_generation.GetValueOrDefault(tenant)}:{userId}";
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < Ttl) return hit.Keys;
        var fresh = await LoadAsync(services, userId, ct);
        if (_cache.Count > 50_000) _cache.Clear();
        _cache[key] = (DateTime.UtcNow, fresh);
        return fresh;
    }

    /// <summary>null = not a staff account; empty = a staff account that may do nothing now (disabled, expired, no role).</summary>
    private static async Task<HashSet<string>?> LoadAsync(IServiceProvider services, string userId, CancellationToken ct)
    {

        if (!long.TryParse(userId, out _)) return null; /* staff ids are numbers; anything else carries its own claims */
        var store = services.GetRequiredService<IAuthStore>();
        await using var conn = await store.OpenAsync(ct);
        var user = await store.FindByIdAsync(conn, userId, ct);
        if (user is null) return null; /* not a staff account (a device or service token): its own claims apply */
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expired = user.AccessExpiresOn is { } until && until < DateOnly.FromDateTime(DateTime.UtcNow);
        if (string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase) && !expired)
        {
            keys.UnionWith(await store.PermissionsAsync(conn, userId, ct));
            /* Branch access travels in the same set ("branch:<id>"), so a branch removed from someone applies at once too. */
            foreach (var b in await store.BranchesAsync(conn, userId, ct)) keys.Add(BranchPrefix + b);
            keys.Add(BranchPrefix + "*loaded");
        }
        else keys.Add(Inactive);
        return keys;
    }

    /// <summary>Marker for an account that is disabled or past its access date: every request is refused (401).</summary>
    public const string Inactive = "#inactive";
    public const string BranchPrefix = "branch:";

    /// <summary>Granted directly, or through the key the role editor shows for it.</summary>
    public static bool Grants(IReadOnlySet<string> keys, string permission) =>
        !keys.Contains(Inactive) && (keys.Contains(permission) || (ImpliedBy.TryGetValue(permission, out var by) && by.Any(keys.Contains)));
}

/// <summary>
/// Loads the signed-in staff account's live permissions once per request (handler, <see cref="ICurrentUser"/>, store
/// rules and inline checks all read the same set) and refuses a token whose account was disabled since it was issued.
/// </summary>
public sealed class LivePermissionsMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, LivePermissions live)
    {
        var userId = http.User.FindFirst("sub")?.Value ?? http.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (http.User.Identity?.IsAuthenticated == true && !PosApi.Tenancy.TenantContext.Admin && userId is not null)
        {
            var keys = await live.ForAsync(http.RequestServices, userId, http.RequestAborted);
            if (keys is not null)
            {
                if (keys.Contains(LivePermissions.Inactive))
                {
                    http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await http.Response.WriteAsJsonAsync(PosApi.Common.ApiError.Create("account_disabled", "This account is no longer active. Sign in again or ask your manager.",
                        "هذا الحساب لم يعد نشطًا. سجّل الدخول مرة أخرى أو اسأل مديرك."));
                    return;
                }
                http.Items[LivePermissions.ItemKey] = keys;
            }
        }
        await next(http);
    }
}
