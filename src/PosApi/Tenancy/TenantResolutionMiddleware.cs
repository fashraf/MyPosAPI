using System.Text.Json;
using Microsoft.Extensions.Options;

namespace PosApi.Tenancy;

/// <summary>
/// SaaS mode: before anything touches a database, work out which client this request is for from its address and
/// point the database layer at that client's database. Unknown address → 404; suspended client → 403.
/// The super admin host (admin.wateeq.com) only reaches /api/sa and /health.
/// </summary>
public sealed class TenantResolutionMiddleware(RequestDelegate next, IOptions<TenancyOptions> options)
{
    public async Task InvokeAsync(HttpContext http, ControlStore control)
    {
        if (!options.Value.IsMulti) { await next(http); return; }

        var path = http.Request.Path;
        var host = http.Request.Host.Host;
        if ((path.StartsWithSegments("/health") && !path.StartsWithSegments("/health/db")) || path.StartsWithSegments("/api/version")) { await next(http); return; }

        /* Ayn itself: its own address, its API, or its error reports (sent with header X-App: ayn from the IP address too). */
        if (string.Equals(host, options.Value.AdminHost, StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api/sa")
            || (path.StartsWithSegments("/api/telemetry") && http.Request.Headers["X-App"] == "ayn"))
        {
            if (!path.StartsWithSegments("/api/sa") && !path.StartsWithSegments("/health") && !path.StartsWithSegments("/api/telemetry"))
            {
                await Refuse(http, 404, "not_found", "Not found.", "غير موجود.");
                return;
            }
            TenantContext.Current = null;
            TenantContext.Admin = true;
            http.Items["tenant"] = "admin";
            try { await next(http); }
            finally { TenantContext.Admin = false; }
            return;
        }

        /* The terms of use and the cancellation policy are the same for every client and are read before signing in. */
        if (HttpMethods.IsGet(http.Request.Method) && path.StartsWithSegments("/api/legal"))
        {
            TenantContext.Current = null;
            http.Items["tenant"] = "legal";
            await next(http);
            return;
        }

        /* Sign-up creates its own new client, so it needs none to start with. */
        if (HttpMethods.IsPost(http.Request.Method) && path.StartsWithSegments("/api/auth/register"))
        {
            TenantContext.Current = null;
            http.Items["tenant"] = "signup";
            await next(http);
            return;
        }

        var tenant = await control.ResolveAsync(host, http.RequestAborted);
        /* One sign-in address for all clients. After sign-in the app sends X-Client (the client's code) on every
           request; the token guard below still refuses a token from one client used for another. */
        if (http.Request.Headers["X-Client"].FirstOrDefault() is { Length: > 0 } chosen && !string.Equals(chosen, tenant?.Slug, StringComparison.OrdinalIgnoreCase))
        {
            tenant = await control.ResolveAsync($"{chosen.Trim().ToLowerInvariant()}.{options.Value.RootDomain}", http.RequestAborted);
            if (tenant is null) { await Refuse(http, 404, "unknown_client", "That business was not found. Sign in again.", "لم يتم العثور على المنشأة. سجّل الدخول مرة أخرى."); return; }
        }
        /* Sign-in and forgot password, before a client is known: find it from the email or mobile typed. */
        else if (HttpMethods.IsPost(http.Request.Method) && (path.Equals("/api/auth/login") || path.Equals("/api/auth/forgot-password") || path.Equals("/api/auth/passkey")))
        {
            var identifier = await PeekIdentifierAsync(http, http.RequestAborted);
            if (identifier is not null)
            {
                var db = http.RequestServices.GetRequiredService<PosApi.Data.IDb>();
                var owner = await http.RequestServices.GetRequiredService<AccountLocator>().FindAsync(db, identifier, http.RequestAborted);
                if (owner is not null) tenant = owner;
                else if (tenant is null) { await Refuse(http, 404, "account_not_found", "No account uses that email or mobile number. Check it, or ask your administrator to add you.", "لا يوجد حساب بهذا البريد أو رقم الجوال. تحقق منه، أو اطلب من المسؤول إضافتك."); return; }
            }
        }
        if (tenant is null && !string.IsNullOrWhiteSpace(options.Value.FallbackSlug))
            tenant = await control.ResolveAsync($"{options.Value.FallbackSlug}.{options.Value.RootDomain}", http.RequestAborted);
        if (tenant is null) { await Refuse(http, 404, "unknown_client", $"No business is set up at {host}.", "لا توجد منشأة على هذا العنوان."); return; }
        if (tenant.Status == "suspended") { await Refuse(http, 403, "client_suspended", "This account is paused. Contact support.", "هذا الحساب موقوف مؤقتًا. تواصل مع الدعم."); return; }

        TenantContext.Current = tenant;
        http.Items["tenant"] = tenant.Slug;
        /* Tell the app which client answered, so it can send X-Client from now on. */
        http.Response.Headers["X-Client"] = tenant.Slug;
        try { await next(http); }
        finally { TenantContext.Current = null; }
    }

    /// <summary>Reads "identifier" from a small JSON body and rewinds it for the endpoint.</summary>
    private static async Task<string?> PeekIdentifierAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is > 8192) return null;
        http.Request.EnableBuffering();
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "identifier", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return p.Value.GetString()?.Trim();
            return null;
        }
        catch (JsonException) { return null; }
        finally { http.Request.Body.Position = 0; }
    }

    private static async Task Refuse(HttpContext http, int status, string code, string en, string ar)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(JsonSerializer.Serialize(new { code, messageEn = en, messageAr = ar }));
    }
}

/// <summary>A token issued for one client never works for another (all clients share the signing key).</summary>
public sealed class TenantTokenGuardMiddleware(RequestDelegate next, IOptions<TenancyOptions> options)
{
    public const string Claim = "tnt";

    public async Task InvokeAsync(HttpContext http)
    {
        if (options.Value.IsMulti && http.User.Identity?.IsAuthenticated == true)
        {
            var expected = http.Items["tenant"] as string ?? "single";
            var actual = http.User.FindFirst(Claim)?.Value;
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                http.Response.StatusCode = 401;
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync("{\"code\":\"wrong_client\",\"messageEn\":\"Sign in again.\",\"messageAr\":\"سجّل الدخول مرة أخرى.\"}");
                return;
            }
        }
        await next(http);
    }
}
