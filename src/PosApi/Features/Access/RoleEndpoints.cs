using PosApi.Auth;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Access;

/// <summary>
/// RBAC-01: roles live on the server — the one copy that both the screens and the permission checks read.
///
/// Root cause of the audit finding: the Roles page saved a role only in the device's shared store; the server copied
/// a role's permissions once, the first time a user with that role was saved, and never again. Editing a role (or a
/// built-in role) changed the screen but not what the server allowed. Now the Roles page reads and writes here.
///
/// Rules: the Owner role always holds every permission and cannot be changed; built-in roles keep their names; an
/// external (maintenance) role may not hold financial or personal permissions; nobody can grant a permission they do
/// not hold themselves (no self-escalation), unless they are an owner; a role still assigned to people cannot be
/// deleted. Every change takes effect within seconds (<see cref="LivePermissions"/>).
/// </summary>
public static class RoleEndpoints
{
    private const string Owner = "rol_owner";

    public sealed record SaveRole(string? NameAr, string? NameEn, string? DescriptionAr, string? DescriptionEn, string[]? Permissions);

    public static void MapRoleEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/access/roles").WithTags("Access");
        g.MapGet("", ListAsync).RequireAuthorization(PermissionPolicy.For("roles.view"));
        g.MapPut("/{roleId}", SaveAsync).RequireAuthorization();
        g.MapDelete("/{roleId}", DeleteAsync).RequireAuthorization(PermissionPolicy.For("roles.delete"));
    }

    private static async Task<IResult> ListAsync(IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var roles = (await q.Query("core.role").Select("role_id", "name_ar", "name_en", "description_ar", "description_en", "is_built_in", "is_external").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var grants = (await q.Query("core.role_permission").Select("role_id", "permission_key").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var users = (await q.Query("core.app_user").Where("status", "active").GroupBy("role_id").Select("role_id").SelectRaw("COUNT(*) AS n").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToDictionary(r => (string)r["role_id"]!, r => Convert.ToInt32(r["n"]));
        var catalog = (await q.Query("core.permission").Select("permission_key", "module", "action", "sensitivity").OrderBy("module", "action").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>()
            .Select(p => new { key = (string)p["permission_key"]!, module = (string)p["module"]!, action = (string)p["action"]!, sensitivity = (string?)p["sensitivity"],
                impliedBy = LivePermissions.ImpliedBy.TryGetValue((string)p["permission_key"]!, out var by) ? by : null })
            .ToList();
        return Results.Ok(new
        {
            roles = roles.Select(r => new
            {
                id = (string)r["role_id"]!, nameAr = (string)r["name_ar"]!, nameEn = (string)r["name_en"]!,
                descriptionAr = (string?)r["description_ar"], descriptionEn = (string?)r["description_en"],
                builtIn = Convert.ToBoolean(r["is_built_in"]), external = Convert.ToBoolean(r["is_external"]),
                owner = (string)r["role_id"]! == Owner,
                activeUsers = users.GetValueOrDefault((string)r["role_id"]!),
                permissions = grants.Where(x => (string)x["role_id"]! == (string)r["role_id"]!).Select(x => (string)x["permission_key"]!).OrderBy(x => x).ToArray(),
            }),
            catalog,
        });
    }

    private static IResult Problem(int status, string code, string en, string ar) =>
        Results.Json(new { code, messageEn = en, messageAr = ar }, statusCode: status);

    private static async Task<IResult> SaveAsync(string roleId, SaveRole body, IDb db, ICurrentUser user, LivePermissions live, HttpContext http, CancellationToken ct)
    {
        var mine = await live.ForAsync(http.RequestServices, user.UserId, ct) ?? new HashSet<string>(user.Permissions, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(roleId) || roleId.Length > 40) return Problem(400, "bad_role", "Role id is not valid.", "معرّف الدور غير صالح.");
        if (roleId == Owner) return Problem(409, "owner_role_immutable", "The owner role always holds every permission and cannot be edited.", "دور المالك يملك كل الصلاحيات ولا يمكن تعديله.");

        await using var conn = await db.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var q = db.Query(conn);
        var row = (await q.Query("core.role").Where("role_id", roleId).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var creating = row is null;
        if (!LivePermissions.Grants(mine, creating ? "roles.create" : "roles.edit"))
            return Problem(403, "forbidden", creating ? "You may not create roles." : "You may not edit roles.", creating ? "لا يمكنك إنشاء أدوار." : "لا يمكنك تعديل الأدوار.");

        var catalog = (await q.Query("core.permission").Select("permission_key", "sensitivity").GetAsync(tx, cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToDictionary(p => (string)p["permission_key"]!, p => (string?)p["sensitivity"], StringComparer.OrdinalIgnoreCase);
        /* RBAC-01: a hidden server-side name is saved as the visible permission it stands for, so the editor shows it. */
        var wanted = (body.Permissions ?? []).Select(p => p.Trim()).Where(p => p.Length > 0)
            .Select(p => p.ToLowerInvariant() switch { "sales.refund" => "sales.return", "kitchen.update" => "kitchen.bump", "inventory.restock" => "inventory.purchase_entry", _ => p })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var unknown = wanted.Where(p => !catalog.ContainsKey(p)).ToList();
        if (unknown.Count > 0) return Problem(400, "unknown_permission", $"Unknown permission: {string.Join(", ", unknown)}.", $"صلاحية غير معروفة: {string.Join("، ", unknown)}.");
        if (wanted.Count == 0) return Problem(400, "no_permissions", "Give the role at least one permission, or nobody can use it.", "امنح الدور صلاحية واحدة على الأقل.");

        var external = row is not null && Convert.ToBoolean(row["is_external"]);
        if (external)
        {
            var bad = wanted.Where(p => catalog[p] is "financial" or "personal").ToList();
            if (bad.Count > 0) return Problem(400, "external_forbidden", $"An external support role may not hold: {string.Join(", ", bad)}.", "لا يجوز لدور الدعم الخارجي حمل صلاحيات مالية أو شخصية.");
        }
        /* No self-escalation: only what you hold yourself can be given (an owner holds everything). */
        if (user.RoleId != Owner)
        {
            var beyond = wanted.Where(p => !LivePermissions.Grants(mine, p)).ToList();
            if (beyond.Count > 0) return Problem(403, "escalation", $"You cannot give permissions you do not hold: {string.Join(", ", beyond)}.", "لا يمكنك منح صلاحيات لا تملكها.");
            /* …and cannot change the role you are signed in with. */
            if (roleId == user.RoleId) return Problem(403, "own_role", "You cannot change the role you are signed in with.", "لا يمكنك تعديل الدور الذي تستخدمه.");
        }

        var now = DateTime.UtcNow;
        var nameEn = (body.NameEn ?? "").Trim(); var nameAr = (body.NameAr ?? "").Trim();
        if (creating)
        {
            if (nameEn.Length == 0 && nameAr.Length == 0) return Problem(400, "name_required", "Give the role a name.", "اكتب اسم الدور.");
            await q.Query("core.role").InsertAsync(new Dictionary<string, object?>
            {
                ["role_id"] = roleId, ["name_ar"] = nameAr.Length > 0 ? nameAr : nameEn, ["name_en"] = nameEn.Length > 0 ? nameEn : nameAr,
                ["description_ar"] = body.DescriptionAr, ["description_en"] = body.DescriptionEn,
                ["is_built_in"] = false, ["is_external"] = false, ["created_at_utc"] = now, ["updated_at_utc"] = now,
            }, tx, cancellationToken: ct);
        }
        else
        {
            var builtIn = Convert.ToBoolean(row!["is_built_in"]);
            var values = new Dictionary<string, object?> { ["updated_at_utc"] = now, ["description_ar"] = body.DescriptionAr, ["description_en"] = body.DescriptionEn };
            if (!builtIn && nameEn.Length > 0) values["name_en"] = nameEn;
            if (!builtIn && nameAr.Length > 0) values["name_ar"] = nameAr;
            await q.Query("core.role").Where("role_id", roleId).UpdateAsync(values, tx, cancellationToken: ct);
        }
        await q.Query("core.role_permission").Where("role_id", roleId).DeleteAsync(tx, cancellationToken: ct);
        foreach (var p in wanted)
            await q.Query("core.role_permission").InsertAsync(new Dictionary<string, object?> { ["role_id"] = roleId, ["permission_key"] = catalog.Keys.First(k => string.Equals(k, p, StringComparison.OrdinalIgnoreCase)) }, tx, cancellationToken: ct);
        await tx.CommitAsync(ct);
        live.Invalidate();
        return Results.Ok(new { id = roleId, permissions = wanted.OrderBy(x => x).ToArray(), created = creating });
    }

    private static async Task<IResult> DeleteAsync(string roleId, IDb db, ICurrentUser user, LivePermissions live, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var row = (await q.Query("core.role").Where("role_id", roleId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return Results.NotFound();
        if (Convert.ToBoolean(row["is_built_in"]) || roleId == Owner) return Problem(409, "builtin_role", "Built-in roles cannot be deleted.", "لا يمكن حذف الأدوار المدمجة.");
        if (roleId == user.RoleId) return Problem(403, "own_role", "You cannot delete the role you are signed in with.", "لا يمكنك حذف الدور الذي تستخدمه.");
        if (await q.Query("core.app_user").Where("role_id", roleId).ExistsAsync(cancellationToken: ct))
            return Problem(409, "role_in_use", "People still have this role. Give them another role first.", "ما زال هناك موظفون بهذا الدور. غيّر أدوارهم أولًا.");
        await q.Query("core.role_permission").Where("role_id", roleId).DeleteAsync(cancellationToken: ct);
        await q.Query("core.role").Where("role_id", roleId).DeleteAsync(cancellationToken: ct);
        live.Invalidate();
        return Results.NoContent();
    }
}
