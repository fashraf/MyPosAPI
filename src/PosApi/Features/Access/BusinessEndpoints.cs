using PosApi.Auth;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Access;

/// <summary>
/// The signed-in business itself: its names, tax numbers, branches and people. A new device (or a brand-new SaaS
/// client) starts from this, never from someone else's starter data.
/// </summary>
public static class BusinessEndpoints
{
    public sealed record LogoBody(string? DataUrl);

    /// <summary>A stored logo (data URL) as an image response; SVG is refused so a logo can never carry a script.</summary>
    public static IResult LogoResult(string? url)
    {
        if (string.IsNullOrEmpty(url)) return Results.NotFound();
        var m = System.Text.RegularExpressions.Regex.Match(url, @"^data:(image/(png|jpeg|webp));base64,(.+)$");
        if (!m.Success) return Results.NotFound();
        try { return Results.File(Convert.FromBase64String(m.Groups[3].Value), m.Groups[1].Value); }
        catch (FormatException) { return Results.NotFound(); }
    }

    public static void MapBusinessEndpoints(this IEndpointRouteBuilder app)
    {
        /* The business logo: shown on the POS (sign-in screen included, so no sign-in needed to read it) and in Ayn. */
        app.MapGet("/api/business/logo", async (IDb db, HttpContext http, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var logo = await LogoStore.ReadAsync(db, conn, ct);
            http.Response.Headers.CacheControl = "no-cache";
            return logo is null ? Results.NoContent() : Results.File(logo.Value.Bytes, logo.Value.Type);
        }).AllowAnonymous().WithTags("Business");

        app.MapGet("/api/business/brand", async (IDb db, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var (en, ar) = await PosApi.Tenancy.BusinessName.ReadAsync(db, conn, ct);
            return Results.Ok(new { nameEn = en, nameAr = ar });
        }).AllowAnonymous().WithTags("Business");

        app.MapPut("/api/business/logo", async (LogoBody body, IDb db, ICurrentUser user, CancellationToken ct) =>
        {
            var url = body.DataUrl?.Trim();
            if (!string.IsNullOrEmpty(url))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(url, @"^data:image/(png|jpeg|webp);base64,[A-Za-z0-9+/=]+$"))
                    return Results.Json(new { code = "bad_logo", messageEn = "Use a PNG, JPG or WebP image.", messageAr = "استخدم صورة PNG أو JPG أو WebP." }, statusCode: 422);
                if (url.Length > 400_000)
                    return Results.Json(new { code = "logo_too_big", messageEn = "The logo is too large (keep it under 300 KB).", messageAr = "الشعار كبير جدًا." }, statusCode: 422);
            }
            await using var conn = await db.OpenAsync(ct);
            await LogoStore.SaveAsync(db, conn, string.IsNullOrEmpty(url) ? null : url, user.Username, ct);
            return Results.NoContent();
        }).RequireAuthorization(PermissionPolicy.For("company.edit")).WithTags("Business");

        app.MapGet("/api/business", async (IDb db, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var company = (await q.Query("core.company").OrderBy("company_id").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            var branches = (await q.Query("core.branch").OrderBy("branch_id").Select("branch_id", "code", "name_ar", "name_en").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>();
            var users = (await q.Query("core.app_user").OrderBy("user_id").Select("user_id", "username", "name_ar", "name_en", "email", "phone", "role_id", "status").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>();
            string? S(IDictionary<string, object?>? r, string k) => r is not null && r.TryGetValue(k, out var v) ? v?.ToString() : null;
            return Results.Ok(new
            {
                nameAr = S(company, "name_ar") ?? "", nameEn = S(company, "name_en") ?? "",
                crNumber = S(company, "cr_number") ?? "", vatNumber = S(company, "vat_number") ?? "", city = S(company, "city") ?? "",
                branches = branches.Select(b => new { id = S(b, "branch_id"), code = S(b, "code"), nameAr = S(b, "name_ar"), nameEn = S(b, "name_en"), city = S(company, "city") }),
                users = users.Select(u => new { id = S(u, "user_id"), username = S(u, "username"), nameAr = S(u, "name_ar"), nameEn = S(u, "name_en"),
                    email = S(u, "email"), phone = S(u, "phone"), roleId = S(u, "role_id"), status = S(u, "status") }),
            });
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");

        /* The signed-in person's own name and mobile (Profile page). The sign-in record is what emails, Ayn and other
           devices show, so a name changed only in the browser came back on the next sign-in. Email is not changed
           here: it is the sign-in identity and needs a verified change. */
        app.MapPut("/api/business/me", async (MeBody body, IDb db, ICurrentUser user, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>();
            var nameEn = (body.NameEn ?? "").Trim();
            var nameAr = (body.NameAr ?? "").Trim();
            var phone = (body.Phone ?? "").Trim();
            if (nameEn.Length == 0 && nameAr.Length == 0) errors["nameEn"] = ["Enter your name."];
            if (nameEn.Length > 160) errors["nameEn"] = ["Use at most 160 characters."];
            if (nameAr.Length > 160) errors["nameAr"] = ["Use at most 160 characters."];
            if (phone.Length > 30) errors["phone"] = ["Use at most 30 characters."];
            if (!long.TryParse(user.UserId, out var id)) return Results.Unauthorized();
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            await using var conn = await db.OpenAsync(ct);
            var n = await db.Query(conn).Query("core.app_user").Where("user_id", id).UpdateAsync(new Dictionary<string, object?>
            {
                ["name_en"] = nameEn.Length > 0 ? nameEn : nameAr,
                ["name_ar"] = nameAr.Length > 0 ? nameAr : nameEn,
                ["phone"] = phone.Length > 0 ? phone : null,
                ["updated_at_utc"] = DateTime.UtcNow,
                ["updated_by"] = user.Username,
            }, cancellationToken: ct);
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");
    }

    public sealed record MeBody(string? NameEn, string? NameAr, string? Phone);
}
