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
        string? PreviousEmail, string? Email, string? Username, string? NameAr, string? NameEn, string? Phone,
        string RoleId, string? Status, string? Password, List<string>? BranchIds, RoleBody? Role,
        string? PreviousUsername = null, string? Passkey = null, string? EmployeeNo = null);

    /// <summary>The mobile saved now for the person matched by previous email or username (null for a new person).</summary>
    private static async Task<string?> CurrentPhoneAsync(IDb db, string previousEmail, string previousUsername, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn).Query("core.app_user").Select("phone");
        q = previousEmail.Length > 0 ? q.WhereRaw("LOWER(email) = ?", previousEmail) : q.WhereRaw("LOWER(username) = ?", previousUsername);
        if (previousEmail.Length == 0 && previousUsername.Length == 0) return null;
        return (await q.GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
    }

    /// <summary>A 4-digit passkey that is not trivially guessable (1111, 1234, 4321 …).</summary>
    public static bool IsWeakPasskey(string pin) =>
        pin.Distinct().Count() == 1 || "01234567890".Contains(pin, StringComparison.Ordinal) || "09876543210".Contains(pin, StringComparison.Ordinal);

    private const string Owner = "rol_owner";

    public static async Task<IResult> UpsertAsync(UpsertBody body, IDb db, INumberSeries numbers, IServiceProvider services, IPasswordHasher hasher, ICurrentUser user, CancellationToken ct)
    {
        var email = (body.Email ?? "").Trim().ToLowerInvariant();
        var errors = new Dictionary<string, string[]>();
        var phone = string.IsNullOrWhiteSpace(body.Phone) ? null : body.Phone.Trim();
        var typedUsername = string.IsNullOrWhiteSpace(body.Username) ? null : body.Username.Trim().ToLowerInvariant();
        /* Sign-in works with an email, a mobile or a username: at least one is needed (an email is optional). */
        if (email.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^\s@]+@[^\s@]+\.[^\s@]+$")) errors["email"] = ["Enter a valid email address."];
        if (email.Length == 0 && phone is null && typedUsername is null) errors["email"] = ["Enter an email, a mobile number or a username so this person can sign in."];
        if (phone is not null && PosApi.Tenancy.AccountLocator.MobileKey(phone) is null) errors["phone"] = ["That mobile number does not look right."];
        var passkey = (body.Passkey ?? "").Trim();
        if (passkey.Length > 0 && (passkey.Length != 4 || !passkey.All(char.IsDigit))) errors["passkey"] = ["The passkey is exactly 4 digits."];
        else if (passkey.Length > 0 && IsWeakPasskey(passkey)) errors["passkey"] = ["Too easy to guess. Avoid repeated or running digits."];
        var nameEn = (body.NameEn ?? "").Trim(); var nameAr = (body.NameAr ?? "").Trim();
        if (nameEn.Length == 0 && nameAr.Length == 0) errors["nameEn"] = ["Enter the person's name."];
        if (string.IsNullOrWhiteSpace(body.RoleId)) errors["roleId"] = ["Choose a role."];
        if (body.Password is { Length: > 0 and < 8 }) errors["password"] = ["Use at least 8 characters."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var status = body.Status is "suspended" or "expired" ? body.Status : "active";   // "invited" signs in as active
        var previous = (body.PreviousEmail ?? email).Trim().ToLowerInvariant();
        var previousUsername = (body.PreviousUsername ?? typedUsername ?? "").Trim().ToLowerInvariant();

        /* One email, one person, on the whole platform. Other clients first (their own databases), then this one. */
        var tenant = TenantContext.Current;
        var control = services.GetService<ControlStore>();
        if (control is not null && tenant is not null && email.Length > 0)
        {
            var used = await PosApi.Observability.AynEndpoints.EmailInUseAsync(control, db, email, ct, exceptTenant: tenant.Id);
            TenantContext.Current = tenant;
            if (used is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = [$"This email is already used ({used})."] });
        }
        /* A mobile is a sign-in name too, so it must not belong to someone at another client. Checked only when it
           changes: an unchanged number never blocks saving a name or a username. */
        var phoneBefore = await CurrentPhoneAsync(db, (body.PreviousEmail ?? email).Trim().ToLowerInvariant(), previousUsername, ct);
        var phoneChanged = phone is not null && PosApi.Tenancy.AccountLocator.MobileKey(phone) != PosApi.Tenancy.AccountLocator.MobileKey(phoneBefore);
        if (phoneChanged && control is not null && tenant is not null && services.GetService<PosApi.Tenancy.AccountLocator>() is { } locator)
        {
            PosApi.Tenancy.AccountLocator.Forget();
            var owner = await locator.FindAsync(db, phone!, ct);
            TenantContext.Current = tenant;
            if (owner is not null && owner.Id != tenant.Id)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["This mobile number is already used at another business."] });
        }

        var result = await db.InTransactionAsync<IResult>(async (conn, tx) =>
        {
            var q = db.Query(conn);
            /* The same person: matched by their previous email, or (no email) their previous username. */
            var row = previous.Length > 0
                ? (await q.Query("core.app_user").WhereRaw("LOWER(email) = ?", previous).GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault()
                : null;
            if (row is null && previousUsername.Length > 0)
                row = (await q.Query("core.app_user").WhereRaw("LOWER(username) = ?", previousUsername).GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            long? id = row is null ? null : Convert.ToInt64(row["user_id"]);
            if (email.Length > 0 && await q.Query("core.app_user").WhereRaw("LOWER(email) = ?", email).When(id is not null, w => w.Where("user_id", "<>", id!.Value)).ExistsAsync(tx))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Another person in this business already uses this email."] });
            if (phone is not null)
            {
                var key = PosApi.Tenancy.AccountLocator.MobileKey(phone);
                var phones = await q.Query("core.app_user").WhereNotNull("phone").When(id is not null, w => w.Where("user_id", "<>", id!.Value)).Select("phone").GetAsync<string>(tx);
                if (phones.Any(x => PosApi.Tenancy.AccountLocator.MobileKey(x) == key))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["Another person in this business already uses this mobile number."] });
            }
            var username = typedUsername ?? (email.Length > 0 ? email : new string(phone!.Where(char.IsDigit).ToArray()));
            if (await q.Query("core.app_user").WhereRaw("LOWER(username) = ?", username).When(id is not null, w => w.Where("user_id", "<>", id!.Value)).ExistsAsync(tx))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["username"] = ["Another person already has this username."] });

            /* RBAC-01: no escalation through people either — only an owner may give a role holding permissions the
               person saving does not hold (and only an owner may make an owner or change their own role). */
            if (user.RoleId != Owner)
            {
                var live = services.GetRequiredService<PosApi.Auth.LivePermissions>();
                var mine = await live.ForAsync(services, user.UserId, ct) ?? new HashSet<string>(user.Permissions, StringComparer.OrdinalIgnoreCase);
                var rolePerms = await q.Query("core.role").Where("role_id", body.RoleId).ExistsAsync(tx)
                    ? (await q.Query("core.role_permission").Where("role_id", body.RoleId).Select("permission_key").GetAsync<string>(tx)).ToList()
                    : (body.Role?.Permissions ?? []).ToList();
                var beyond = rolePerms.Where(p => !PosApi.Auth.LivePermissions.Grants(mine, p)).ToList();
                if (body.RoleId == Owner || beyond.Count > 0)
                    return Results.Json(new { code = "escalation", messageEn = "You cannot give a role with permissions you do not hold yourself.", messageAr = "لا يمكنك منح دور بصلاحيات لا تملكها." }, statusCode: 403);
                if (row is not null && Convert.ToString(row["user_id"], System.Globalization.CultureInfo.InvariantCulture) == user.UserId && (string?)row["role_id"] != body.RoleId)
                    return Results.Json(new { code = "own_role", messageEn = "You cannot change your own role.", messageAr = "لا يمكنك تغيير دورك." }, statusCode: 403);
            }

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

            /* RBAC-01: switching someone off (or back on) is the "Disable" permission, not just "Edit". */
            if (row is not null && !string.Equals((string?)row["status"], status, StringComparison.OrdinalIgnoreCase)
                && !user.Can("users.disable") && user.RoleId != Owner)
                return Results.Json(new { code = "forbidden", messageEn = "You may not disable or enable people.", messageAr = "لا يمكنك إيقاف أو تفعيل الموظفين." }, statusCode: 403);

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
                ["email"] = email.Length > 0 ? email : null, ["phone"] = phone, ["role_id"] = body.RoleId,
                ["status"] = status, ["updated_at_utc"] = now, ["updated_by"] = user.Username,
            };
            if (!string.IsNullOrEmpty(body.Password)) { var (hash, salt) = hasher.Hash(body.Password); values["password_hash"] = hash; values["password_salt"] = salt; }
            if (passkey.Length == 4)
            {
                var (ph, ps) = hasher.Hash(passkey);
                values["passkey_hash"] = ph; values["passkey_salt"] = ps; values["passkey_failures"] = 0; values["passkey_locked_until_utc"] = null;
            }
            /* HR-P0-05: an employee number typed on the form is kept (digits, unique in this business) or refused with a
               reason — never silently replaced by the next number. */
            var wantedNo = (body.EmployeeNo ?? "").Trim();
            if (wantedNo.Length > 0)
            {
                if (!int.TryParse(wantedNo, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var no) || no <= 0)
                    return Results.Json(new { code = "bad_employee_no", messageEn = "The employee number must be digits only.", messageAr = "رقم الموظف أرقام فقط.", fieldErrors = new { employeeId = new[] { "Use digits only (up to 9)." } } }, statusCode: 422);
                if (await q.Query("core.app_user").Where("employee_no", no).When(id is not null, w => w.Where("user_id", "<>", id!.Value)).ExistsAsync(tx))
                    return Results.Json(new { code = "employee_no_taken", messageEn = "Another person already has this employee number.", messageAr = "رقم الموظف مستخدم لشخص آخر.", fieldErrors = new { employeeId = new[] { "Another person already has this employee number." } } }, statusCode: 409);
                values["employee_no"] = no;
            }
            if (id is null)
            {
                id = await numbers.NextAsync(conn, tx, "user");
                values["user_id"] = id; values["is_external"] = false; values["base_salary_h"] = 0L; values["created_at_utc"] = now; values["created_by"] = user.Username;
                if (!values.ContainsKey("employee_no"))
                {
                    /* Skip numbers someone typed by hand earlier, so an automatic number never collides with one. */
                    int next;
                    do next = (int)await numbers.NextAsync(conn, tx, "employee");
                    while (await q.Query("core.app_user").Where("employee_no", next).ExistsAsync(tx));
                    values["employee_no"] = next;
                }
                await q.Query("core.app_user").InsertAsync(values, tx);
            }
            else await q.Query("core.app_user").Where("user_id", id.Value).UpdateAsync(values, tx);

            /* Branches: the ones the POS chose that exist here; an owner (or nobody chosen) gets every branch. */
            var all = (await q.Query("core.branch").Select("branch_id").GetAsync<long>(tx)).ToList();
            var chosen = (body.BranchIds ?? []).Select(b => long.TryParse(b, out var x) ? x : -1).Where(all.Contains).ToList();
            if (body.RoleId == Owner || chosen.Count == 0) chosen = all;
            await q.Query("core.user_branch").Where("user_id", id.Value).DeleteAsync(tx);
            foreach (var b in chosen) await q.Query("core.user_branch").InsertAsync(new { user_id = id.Value, branch_id = b }, tx);

            services.GetRequiredService<PosApi.Auth.LivePermissions>().Invalidate();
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
