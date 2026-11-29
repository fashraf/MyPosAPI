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
            var url = (await db.Query(conn).Query("core.company").Select("logo_url").OrderBy("company_id").Limit(1).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault()?["logo_url"] as string;
            http.Response.Headers.CacheControl = "private, max-age=300";
            return LogoResult(url);
        }).AllowAnonymous().WithTags("Business");

        /* The business name for the sign-in screen (next to the logo), so no sign-in needed. Name only, nothing private. */
        app.MapGet("/api/business/brand", async (IDb db, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var row = (await db.Query(conn).Query("core.company").Select("name_en", "name_ar", "logo_url").OrderBy("company_id").Limit(1).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            return Results.Ok(new { nameEn = row?["name_en"] as string, nameAr = row?["name_ar"] as string, hasLogo = !string.IsNullOrEmpty(row?["logo_url"] as string) });
        }).AllowAnonymous().WithTags("Business");

        app.MapPut("/api/business/logo", async (LogoBody body, IDb db, CancellationToken ct) =>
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
            var n = await db.Query(conn).Query("core.company").UpdateAsync(new Dictionary<string, object?> { ["logo_url"] = string.IsNullOrEmpty(url) ? null : url, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            return n == 0 ? Results.Json(new { code = "no_company", messageEn = "Save the business details first.", messageAr = "احفظ بيانات المنشأة أولًا." }, statusCode: 409) : Results.NoContent();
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
    }
}
