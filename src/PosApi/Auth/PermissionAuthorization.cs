using Microsoft.AspNetCore.Authorization;

namespace PosApi.Auth;

public sealed class PermissionRequirement : IAuthorizationRequirement
{
    public string Permission { get; }
    public PermissionRequirement(string permission) => Permission = permission;
}

public sealed class PermissionHandler(LivePermissions live) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        PermissionRequirement requirement)
    {
        /* RBAC-01: a staff account is checked against its permissions now (role edits, grants, denials and a disabled
           account apply within seconds), not against the copy in its token. */
        var userId = context.User.FindFirst("sub")?.Value ?? context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!PosApi.Tenancy.TenantContext.Admin && userId is not null && context.Resource is HttpContext http)
        {
            var keys = http.Items[LivePermissions.ItemKey] as HashSet<string> ?? await live.ForAsync(http.RequestServices, userId, http.RequestAborted);
            if (keys is not null)
            {
                if (requirement.Permission.Split('|').Any(k => LivePermissions.Grants(keys, k))) context.Succeed(requirement);
                return;
            }
        }
        var claims = context.User.FindAll(JwtTokenService.PermissionClaim).Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requirement.Permission.Split('|').Any(k => LivePermissions.Grants(claims, k))) context.Succeed(requirement);
    }
}

/// <summary>
/// Builds a policy per permission on demand, so a new permission key needs no
/// registration — it works the moment the database grants it.
/// </summary>
public sealed class PermissionPolicyProvider : IAuthorizationPolicyProvider
{
    private const string Prefix = "perm:";

    private readonly DefaultAuthorizationPolicyProvider _fallback;

    public PermissionPolicyProvider(IConfiguration configuration)
        => _fallback = new DefaultAuthorizationPolicyProvider(
            Microsoft.Extensions.Options.Options.Create(new AuthorizationOptions()));

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _fallback.GetDefaultPolicyAsync();

    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _fallback.GetFallbackPolicyAsync();

    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return _fallback.GetPolicyAsync(policyName);
        }

        var policy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new PermissionRequirement(policyName[Prefix.Length..]))
            .Build();

        return Task.FromResult<AuthorizationPolicy?>(policy);
    }
}

public static class PermissionPolicy
{
    public static string For(string permission) => $"perm:{permission}";
    /// <summary>Any one of these grants lets the request through (two screens doing the same server action).</summary>
    public static string Any(params string[] permissions) => $"perm:{string.Join('|', permissions)}";
}
