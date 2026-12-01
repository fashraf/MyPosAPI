using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Access;

/// <summary>
/// The people who can sign in, saved from the POS Users page (any engine, no stored procedure).
/// - Upsert by email: the POS keeps its own user list; this makes the sign-in record match it.
/// - Owner is a role like any other: a business can have as many owners as it wants. The last active owner cannot be
///   demoted or suspended (someone must be able to run the business).
/// - An email is used once on the whole platform (every client and Ayn).
/// - A role the server does not know yet (made on the Roles page) is created with its permissions.
/// </summary>
public static class UserAccountEndpoints
{
    public sealed record RoleBody(string Id, string? NameAr, string? NameEn, List<string>? Permissions);
    public sealed record UpsertBody(
        string? PreviousEmail, string Email, string? Username, string? NameAr, string? NameEn, string? Phone,
        string RoleId, string? Status, string? Password, List<string>? BranchIds, RoleBody? Role);

    private const string Owner = "rol_owner";

    public static async Task<IResult> UpsertAsync(UpsertBody body, IDb db, INumberSeries numbers, IServiceProvider services, IPasswordHasher hasher, ICurrentUser user, CancellationToken ct)
    {
        var email = (body.Email ?? "").Trim().ToLowerInvariant();
        var errors = new Dictionary<string, string[]>();
        if (!System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]+$")) errors["email"] = ["Enter a valid email address."];
        var nameEn = (body.NameEn ?? "").Trim(); var nameAr = (body.NameAr ?? "").Trim();
        if (nameEn.Length == 0 && nameAr.Length == 0) errors["nameEn"] = ["Enter the person's name."];
        if (string.IsNullOrWhiteSpace(body.RoleId)) errors["roleId"] = ["Choose a role."];
        if (body.Password is { Length: > 0 and < 8 }) errors["password"] = ["Use at least 8 characters."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var status = body.Status is "suspended" or "expired" ? body.Status : "active";   // "invited" signs in as active
        var previous = (body.PreviousEmail ?? email).Trim().ToLowerInvariant();

        /* One email, one person, on the whole platform. Other clients first (their own databases), then this one. */
        var tenant = TenantContext.Current;
        var control = services.GetService<ControlStore>();
        if (control is not null && tenant is not null)
        {
            var used = await PosApi.Observability.AynEndpoints.EmailInUseAsync(control, db, email, ct, exceptTenant: tenant.Id);
            TenantContext.Current = tenant;
            if (used is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = [$"This email is already used ({used})."] });
        }

        var result = await db.InTransactionAsync<IResult>(async (conn, tx) =>
        {
            var q = db.Query(conn);
            var row = (await q.Query("core.app_user").WhereRaw("LOWER(email) = ?", previous).GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            long? id = row is null ? null : Convert.ToInt64(row["user_id"]);
            if (await q.Query("core.app_user").WhereRaw("LOWER(email) = ?", email).When(id is not null, w => w.Where("user_id", "<>", id!.Value)).ExistsAsync(tx))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Another person in this business already uses this email."] });
            var username = string.IsNullOrWhiteSpace(body.Username) ? email : body.Username.Trim().ToLowerInvariant();
            if (await q.Query("core.app_user").WhereRaw("LOWER(username) = ?", username).When(id is not null, w => w.Where("user_id", "<>", id!.Value)).ExistsAsync(tx))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["username"] = ["Another person already has this username."] });

            /* A role made on the POS Roles page: create it here with its permissions, so the server allows what it allows. */
            if (!await q.Query("core.role").Where("role_id", body.RoleId).ExistsAsync(tx))
            {
                if (body.Role is null || body.Role.Id != body.RoleId)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["roleId"] = ["This role is not on the server yet. Save the role first."] });
                var now0 = DateTime.UtcNow;
                await q.Query("core.role").InsertAsync(new Dictionary<string, object?>
                {
                    ["role_id"] = body.RoleId, ["name_ar"] = body.Role.NameAr ?? body.Role.NameEn ?? body.RoleId, ["name_en"] = body.Role.NameEn ?? body.Role.NameAr ?? body.RoleId,
                    ["is_built_in"] = false, ["is_external"] = false, ["created_at_utc"] = now0, ["updated_at_utc"] = now0,
                }, tx);
                var known = (await q.Query("core.permission").Select("permission_key").GetAsync<string>(tx)).ToHashSet();
                foreach (var p in (body.Role.Permissions ?? []).Distinct().Where(known.Contains))
                    await q.Query("core.role_permission").InsertAsync(new Dictionary<string, object?> { ["role_id"] = body.RoleId, ["permission_key"] = p }, tx);
            }

            /* Owner is a role like any other (several owners are fine), but never zero active owners. */
            if (row is not null && (string?)row["role_id"] == Owner && (body.RoleId != Owner || status != "active"))
            {
                var others = await q.Query("core.app_user").Where("role_id", Owner).Where("status", "active").Where("user_id", "<>", id!.Value).CountAsync<int>(transaction: tx);
                if (others == 0)
                    return Results.Json(new { code = "last_owner", messageEn = "This is the only active owner. Make another person an owner first.", messageAr = "هذا هو المالك النشط الوحيد. اجعل شخصًا آخر مالكًا أولًا." }, statusCode: 409);
            }

            var now = DateTime.UtcNow;
            var values = new Dictionary<string, object?>
            {
                ["username"] = username, ["name_ar"] = nameAr.Length > 0 ? nameAr : nameEn, ["name_en"] = nameEn.Length > 0 ? nameEn : nameAr,
                ["email"] = email, ["phone"] = string.IsNullOrWhiteSpace(body.Phone) ? null : body.Phone.Trim(), ["role_id"] = body.RoleId,
                ["status"] = status, ["updated_at_utc"] = now, ["updated_by"] = user.Username,
            };
            if (!string.IsNullOrEmpty(body.Password)) { var (hash, salt) = hasher.Hash(body.Password); values["password_hash"] = hash; values["password_salt"] = salt; }
            if (id is null)
            {
                id = await numbers.NextAsync(conn, tx, "user");
                values["user_id"] = id; values["is_external"] = false; values["base_salary_h"] = 0L; values["created_at_utc"] = now; values["created_by"] = user.Username;
                values["employee_no"] = (int)await numbers.NextAsync(conn, tx, "employee");
                await q.Query("core.app_user").InsertAsync(values, tx);
            }
            else await q.Query("core.app_user").Where("user_id", id.Value).UpdateAsync(values, tx);

            /* Branches: the ones the POS chose that exist here; an owner (or nobody chosen) gets every branch. */
            var all = (await q.Query("core.branch").Select("branch_id").GetAsync<long>(tx)).ToList();
            var chosen = (body.BranchIds ?? []).Select(b => long.TryParse(b, out var x) ? x : -1).Where(all.Contains).ToList();
            if (body.RoleId == Owner || chosen.Count == 0) chosen = all;
            await q.Query("core.user_branch").Where("user_id", id.Value).DeleteAsync(tx);
            foreach (var b in chosen) await q.Query("core.user_branch").InsertAsync(new { user_id = id.Value, branch_id = b }, tx);

            return Results.Ok(new { userId = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), created = row is null });
        }, ct);
        return result;
    }

    /// <summary>Save a person's password (sign-up, a new client from Ayn). Called inside the client's own database.</summary>
    public static async Task SetPasswordAsync(IDb db, string email, string? password, IPasswordHasher hasher, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8) return;
        var (hash, salt) = hasher.Hash(password);
        await using var conn = await db.OpenAsync(ct);
        await db.Query(conn).Query("core.app_user").WhereRaw("LOWER(email) = ?", email.Trim().ToLowerInvariant())
            .UpdateAsync(new Dictionary<string, object?> { ["password_hash"] = hash, ["password_salt"] = salt, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
    }
}
