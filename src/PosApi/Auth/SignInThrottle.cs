using System.Collections.Concurrent;
using PosApi.Common;
using PosApi.Tenancy;

namespace PosApi.Auth;

/// <summary>
/// SEC-MOD-05 (production checkup): wrong sign-ins are slowed down where it counts — per account and per client address —
/// inside the API itself, not only in the proxy-dependent rate limiter (which, behind the reverse proxy, saw every client
/// as one address and in practice never refused anything).
///
/// Wrong passwords, wrong passkeys, wrong codes and unknown accounts count as failures. After 5 failures for one account
/// in 15 minutes, or 10 from one address in 5 minutes, sign-in answers 429 with Retry-After until the window passes.
/// A successful sign-in clears the account's count. Nothing is stored: a restart forgets the counts (safe direction).
/// </summary>
public sealed class SignInThrottle
{
    private readonly ConcurrentDictionary<string, List<DateTime>> _fails = new();
    private static readonly (int Max, TimeSpan Window) PerAccount = (5, TimeSpan.FromMinutes(15));
    private static readonly (int Max, TimeSpan Window) PerAddress = (10, TimeSpan.FromMinutes(5));

    public static string ClientAddress(HttpContext http)
    {
        /* The proxy appends the real client as the LAST entry; anything before it was sent by the client and can lie. */
        var xff = http.Request.Headers["X-Forwarded-For"].ToString();
        var last = xff.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private int Recent(string key, TimeSpan window)
    {
        if (!_fails.TryGetValue(key, out var list)) return 0;
        lock (list) { list.RemoveAll(t => DateTime.UtcNow - t > window); return list.Count; }
    }

    private void Add(string key)
    {
        var list = _fails.GetOrAdd(key, _ => []);
        lock (list) list.Add(DateTime.UtcNow);
        if (_fails.Count > 100_000) _fails.Clear();
    }

    public TimeSpan? Blocked(string address, string? account)
    {
        if (Recent($"ip:{address}", PerAddress.Window) >= PerAddress.Max) return PerAddress.Window;
        if (account is not null && Recent($"ac:{TenantContext.Key}:{account}", PerAccount.Window) >= PerAccount.Max) return PerAccount.Window;
        return null;
    }

    public void Failed(string address, string? account)
    {
        Add($"ip:{address}");
        if (account is not null) Add($"ac:{TenantContext.Key}:{account}");
    }

    public void Succeeded(string? account)
    {
        if (account is not null) _fails.TryRemove($"ac:{TenantContext.Key}:{account}", out _);
    }

    /// <summary>The endpoint filter for sign-in endpoints.</summary>
    public static async ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var throttle = http.RequestServices.GetRequiredService<SignInThrottle>();
        var address = ClientAddress(http);
        var account = ctx.Arguments.Select(a => a?.GetType().GetProperty("Identifier")?.GetValue(a) as string ?? a?.GetType().GetProperty("Email")?.GetValue(a) as string)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim().ToLowerInvariant();
        if (throttle.Blocked(address, account) is { } wait)
        {
            http.Response.Headers.RetryAfter = ((int)wait.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(ApiError.Create("too_many_attempts", "Too many sign-in attempts. Wait a few minutes and try again.",
                "محاولات دخول كثيرة. انتظر بضع دقائق ثم حاول مرة أخرى."), statusCode: 429);
        }
        var result = await next(ctx);
        var status = result is IStatusCodeHttpResult s ? s.StatusCode ?? 200 : 200;
        if (status is 401 or 404 or 423) throttle.FailedAccount(account);   // the address is counted by the middleware
        else if (status is >= 200 and < 300) throttle.Succeeded(account);
        return result;
    }

    public void FailedAccount(string? account)
    {
        if (account is not null) Add($"ac:{TenantContext.Key}:{account}");
    }

    private static readonly string[] Paths = ["/api/auth/login", "/api/auth/verify", "/api/auth/passkey", "/api/auth/forgot-password", "/api/auth/reset-password"];

    /// <summary>
    /// Per-address part, as middleware ahead of tenant resolution: an unknown business or account is refused (404) before
    /// any endpoint runs, and those tries must count too (SEC-MOD-05 on production used unknown accounts).
    /// </summary>
    public static async Task Middleware(HttpContext http, Func<Task> next)
    {
        if (!HttpMethods.IsPost(http.Request.Method) || !Paths.Any(p => http.Request.Path.Equals(p, StringComparison.OrdinalIgnoreCase)))
        {
            await next();
            return;
        }
        var throttle = http.RequestServices.GetRequiredService<SignInThrottle>();
        var address = ClientAddress(http);
        if (throttle.Blocked(address, null) is { } wait)
        {
            http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            http.Response.Headers.RetryAfter = ((int)wait.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await http.Response.WriteAsJsonAsync(ApiError.Create("too_many_attempts", "Too many sign-in attempts. Wait a few minutes and try again.",
                "محاولات دخول كثيرة. انتظر بضع دقائق ثم حاول مرة أخرى."));
            return;
        }
        await next();
        if (http.Response.StatusCode is 401 or 404 or 423) throttle.Add($"ip:{address}");
    }
}
