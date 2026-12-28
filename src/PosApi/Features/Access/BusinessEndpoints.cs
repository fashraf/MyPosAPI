using PosApi.Auth;
using PosApi.Data;
using System.Text.Json.Nodes;
using SqlKata.Execution;

namespace PosApi.Features.Access;

/// <summary>
/// The signed-in business itself: its names, tax numbers, branches and people. A new device (or a brand-new SaaS
/// client) starts from this, never from someone else's starter data.
/// </summary>
public static class BusinessEndpoints
{
    /* Sign-up business types, and the menu entries an owner may switch on or off (FO src/config/menuByType.ts). */
    internal static readonly HashSet<string> MenuTypes = ["retail", "grocery", "restaurant", "cafe", "bakery", "barber", "salon", "laundry", "repair", "professional", "education", "wholesale", "other"];
    /// <summary>
    /// The checkout per kind of business (Ayn → Menu by business type → Checkout), read by POSMAIN with the menu.
    /// Must match CheckoutRules in MyPOSFO src/config/menuByType.ts. Unknown keys and values are dropped.
    /// </summary>
    internal static JsonObject? CleanCheckout(JsonNode? node, out string? error)
    {
        error = null;
        if (node is not JsonObject o) return null;
        string? problem = null;
        string? Req(string k)
        {
            var v = o[k]?.ToString();
            if (v is null) return null;
            if (v is "off" or "optional" or "required") return v;
            problem = $"{k}: off, optional or required."; return null;
        }
        var clean = new JsonObject();
        if (o["orderTypes"] is JsonArray arr)
        {
            var wanted = arr.Select(x => x?.ToString()).ToHashSet();
            var types = new JsonArray();
            foreach (var t in new[] { "dine_in", "takeaway", "delivery" }) if (wanted.Contains(t)) types.Add(t);
            clean["orderTypes"] = types;
            var def = o["defaultOrderType"]?.ToString();
            if (def is not null && types.Count > 0 && !types.Any(t => t!.ToString() == def)) error = "The default order type must be one of the order types offered.";
            if (def is not null) clean["defaultOrderType"] = def;
        }
        foreach (var k in new[] { "customer", "servedBy" }) if (Req(k) is { } v) clean[k] = v;
        error ??= problem;
        return clean;
    }

    internal static readonly HashSet<string> MenuEntries = ["kitchen", "collection", "restaurant", "catalog", "inventory", "ingredients", "vendors", "customers", "discounts", "finance", "zatca", "bills", "devices"];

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

        /* The menu by kind of business: the type (restaurant, laundry…) and the owner's own on/off choices.
           Read by everyone signed in to this client; set in Ayn. This client's row only. */
        app.MapGet("/api/business/menu", async (PosApi.Tenancy.ControlStore control, CancellationToken ct) =>
        {
            var tenant = PosApi.Tenancy.TenantContext.Current;
            if (tenant is null) return Results.Ok(new { businessType = (string?)null, typeMenu = (JsonNode?)null });
            await using var c = await control.OpenAsync(ct);
            var type = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenant.Id).Select("business_type").FirstOrDefaultAsync<string?>(cancellationToken: ct))?.Trim().ToLowerInvariant();
            var row = type is null ? null : (await control.Query(c).Query("control.type_menu").Where("business_type", type).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            var json = row?["menu_json"] as string;
            var checkout = row is not null && row.TryGetValue("checkout_json", out var cj) ? cj as string : null;
            /* typeMenu / checkout null = not set in Ayn yet: POSMAIN uses its built-in recommendation for the type. */
            return Results.Ok(new { businessType = type, typeMenu = json is null ? null : JsonNode.Parse(json), checkout = checkout is null ? null : JsonNode.Parse(checkout) });
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");

        /* The menu per business type is set in Ayn → Type menu (POST /api/sa/type-menu). */

        /* The client's plan, for the trial banner and the Help center: read from the control database, this client's row only. */
        app.MapGet("/api/business/plan", async (PosApi.Tenancy.ControlStore control, CancellationToken ct) =>
        {
            var tenant = PosApi.Tenancy.TenantContext.Current;
            if (tenant is null) return Results.Ok(new { plan = (string?)null, businessType = (string?)null, isTrial = false, trialDays = (int?)null, startsUtc = (DateTime?)null, endsUtc = (DateTime?)null, daysLeft = (int?)null });
            await using var c = await control.OpenAsync(ct);
            var r = (await control.Query(c).Query("control.tenant").Where("tenant_id", tenant.Id)
                .Select("plan_code", "is_trial", "trial_days", "subscription_starts", "subscription_ends", "business_type").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            DateTime? D(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
            var ends = D(r?["subscription_ends"]);
            return Results.Ok(new
            {
                plan = r?["plan_code"] as string,
                /* What the business is (restaurant, laundry, barber…): the tour and Help speak to it. */
                businessType = (r?["business_type"] as string)?.Trim().ToLowerInvariant(),
                isTrial = r?["is_trial"] is true,
                trialDays = r?["trial_days"] is null ? (int?)null : Convert.ToInt32(r["trial_days"]),
                startsUtc = D(r?["subscription_starts"]),
                endsUtc = ends,
                daysLeft = ends is null ? (int?)null : (int)Math.Ceiling((ends.Value - DateTime.UtcNow).TotalDays),
            });
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");

        app.MapGet("/api/business", async (IDb db, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var company = (await q.Query("core.company").OrderBy("company_id").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            var branches = (await q.Query("core.branch").OrderBy("branch_id").Select("branch_id", "code", "name_ar", "name_en", "phone", "address_ar", "address_en", "is_active").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>();
            var users = (await q.Query("core.app_user").OrderBy("user_id").Select("user_id", "username", "name_ar", "name_en", "email", "phone", "role_id", "status", "employee_no").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>();
            string? S(IDictionary<string, object?>? r, string k) => r is not null && r.TryGetValue(k, out var v) ? v?.ToString() : null;
            return Results.Ok(new
            {
                nameAr = S(company, "name_ar") ?? "", nameEn = S(company, "name_en") ?? "",
                crNumber = S(company, "cr_number") ?? "", vatNumber = S(company, "vat_number") ?? "", city = S(company, "city") ?? "",
                /* Everything the company profile shows, from the database (nothing filled in by the app). */
                descriptionAr = S(company, "description_ar") ?? "", descriptionEn = S(company, "description_en") ?? "",
                phone = S(company, "phone") ?? "", email = S(company, "email") ?? "", website = S(company, "website") ?? "",
                street = S(company, "street") ?? "", district = S(company, "district") ?? "", postalCode = S(company, "postal_code") ?? "", country = S(company, "country") ?? "",
                branches = branches.Select(b => new { id = S(b, "branch_id"), code = S(b, "code"), nameAr = S(b, "name_ar"), nameEn = S(b, "name_en"), city = S(company, "city"),
                    phone = S(b, "phone"), addressAr = S(b, "address_ar"), addressEn = S(b, "address_en"), isActive = b["is_active"] is not bool a || a }),
                users = users.Select(u => new { id = S(u, "user_id"), username = S(u, "username"), nameAr = S(u, "name_ar"), nameEn = S(u, "name_en"),
                    email = S(u, "email"), phone = S(u, "phone"), roleId = S(u, "role_id"), status = S(u, "status"), employeeNo = S(u, "employee_no") }),
            });
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");

        /* The signed-in person's own name and mobile (Profile page). The sign-in record is what emails, Ayn and other
           devices show, so a name changed only in the browser came back on the next sign-in. Email is not changed
           here: it is the sign-in identity and needs a verified change. */
        app.MapPut("/api/business/company", SaveCompanyAsync).RequireAuthorization(PermissionPolicy.For("company.edit")).RequireRateLimiting("standard").WithTags("Business");
        app.MapPost("/api/business/branches", (BranchBody b, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) => SaveBranchAsync(null, b, db, n, u, ct))
            .RequireAuthorization(PermissionPolicy.For("branches.create")).RequireRateLimiting("standard").WithTags("Business");
        app.MapPut("/api/business/branches/{branchId:long}", (long branchId, BranchBody b, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) => SaveBranchAsync(branchId, b, db, n, u, ct))
            .RequireAuthorization(PermissionPolicy.For("branches.edit")).RequireRateLimiting("standard").WithTags("Business");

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
            var username = (body.Username ?? "").Trim().ToLowerInvariant();
            if (username.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(username, @"^[a-z0-9._@+-]{3,40}$"))
                errors["username"] = ["3–40 characters: letters, numbers, dot, dash or underscore."];
            if (phone.Length > 0 && PosApi.Tenancy.AccountLocator.MobileKey(phone) is null) errors["phone"] = ["That mobile number does not look right."];
            if (!long.TryParse(user.UserId, out var id)) return Results.Unauthorized();
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var me = (await q.Query("core.app_user").Where("user_id", id).Select("phone", "username").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (me is null) return Results.NotFound();
            /* Username and mobile are sign-in names: unique in the business (the mobile across businesses is checked
               by Users → Edit; here only someone in this business can clash). */
            if (username.Length > 0 && username != (me["username"] as string ?? "").ToLowerInvariant()
                && await q.Query("core.app_user").WhereRaw("LOWER(username) = ?", username).Where("user_id", "<>", id).ExistsAsync(cancellationToken: ct))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["username"] = ["Another person already has this username."] });
            var key = PosApi.Tenancy.AccountLocator.MobileKey(phone);
            if (key is not null && key != PosApi.Tenancy.AccountLocator.MobileKey(me["phone"] as string))
            {
                var phones = await q.Query("core.app_user").WhereNotNull("phone").Where("user_id", "<>", id).Select("phone").GetAsync<string>(cancellationToken: ct);
                if (phones.Any(p => PosApi.Tenancy.AccountLocator.MobileKey(p) == key))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["phone"] = ["Another person already uses this mobile number."] });
            }
            var values = new Dictionary<string, object?>
            {
                ["name_en"] = nameEn.Length > 0 ? nameEn : nameAr,
                ["name_ar"] = nameAr.Length > 0 ? nameAr : nameEn,
                ["phone"] = phone.Length > 0 ? phone : null,
                ["updated_at_utc"] = DateTime.UtcNow,
                ["updated_by"] = user.Username,
            };
            if (username.Length > 0) values["username"] = username;
            var n = await q.Query("core.app_user").Where("user_id", id).UpdateAsync(values, cancellationToken: ct);
            PosApi.Tenancy.AccountLocator.Forget();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }).RequireAuthorization().RequireRateLimiting("standard").WithTags("Business");
    }

    public sealed record MeBody(string? NameEn, string? NameAr, string? Phone, string? Username = null);
    public sealed record CompanyBody(string? NameAr, string? NameEn, string? DescriptionAr, string? DescriptionEn, string? CrNumber, string? VatNumber,
        string? Phone, string? Email, string? Website, string? Street, string? District, string? City, string? PostalCode, string? Country);
    public sealed record BranchBody(string? Code, string? NameAr, string? NameEn, string? Phone, string? AddressAr, string? AddressEn, bool? IsActive,
        decimal? VatRatePercent, bool? PricesIncludeVat, bool? AllowNegativeStock);

    private static object? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    /// <summary>The company profile, saved to core.company (engine-neutral; the old /api/company used a SQL Server procedure).</summary>
    private static async Task<IResult> SaveCompanyAsync(CompanyBody b, IDb db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(b.NameEn) && string.IsNullOrWhiteSpace(b.NameAr)) errors["nameEn"] = ["Enter the business name."];
        if (!string.IsNullOrWhiteSpace(b.VatNumber) && !System.Text.RegularExpressions.Regex.IsMatch(b.VatNumber.Trim(), @"^3\d{13}3$"))
            errors["vatNumber"] = ["A Saudi VAT number is 15 digits beginning and ending with 3."];
        if (!string.IsNullOrWhiteSpace(b.CrNumber) && !System.Text.RegularExpressions.Regex.IsMatch(b.CrNumber.Trim(), @"^\d{10}$"))
            errors["crNumber"] = ["A CR number is 10 digits."];
        if (!string.IsNullOrWhiteSpace(b.Email) && !System.Text.RegularExpressions.Regex.IsMatch(b.Email.Trim(), @"^[^\s@]+@[^\s@]+\.[^\s@]+$"))
            errors["email"] = ["Enter a valid email address."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var now = DateTime.UtcNow;
        var values = new Dictionary<string, object?>
        {
            ["name_ar"] = (b.NameAr ?? b.NameEn)!.Trim(), ["name_en"] = (b.NameEn ?? b.NameAr)!.Trim(),
            ["description_ar"] = Blank(b.DescriptionAr), ["description_en"] = Blank(b.DescriptionEn),
            ["cr_number"] = Blank(b.CrNumber), ["vat_number"] = Blank(b.VatNumber), ["phone"] = Blank(b.Phone), ["email"] = Blank(b.Email)?.ToString()?.ToLowerInvariant(),
            ["website"] = Blank(b.Website), ["street"] = Blank(b.Street), ["district"] = Blank(b.District), ["city"] = Blank(b.City),
            ["postal_code"] = Blank(b.PostalCode), ["country"] = Blank(b.Country), ["updated_at_utc"] = now,
        };
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var id = (await q.Query("core.company").OrderBy("company_id").Select("company_id").GetAsync<long?>(cancellationToken: ct)).FirstOrDefault();
        if (id is null) { values["created_at_utc"] = now; await q.Query("core.company").InsertAsync(values, cancellationToken: ct); }
        else await q.Query("core.company").Where("company_id", id.Value).UpdateAsync(values, cancellationToken: ct);
        return Results.Ok(new { saved = true });
    }

    /// <summary>Create (no id) or change a branch, with its tax and stock settings.</summary>
    private static async Task<IResult> SaveBranchAsync(long? branchId, BranchBody b, IDb db, INumberSeries numbers, ICurrentUser user, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(b.NameEn) && string.IsNullOrWhiteSpace(b.NameAr)) errors["nameEn"] = ["Enter the branch name."];
        if (b.VatRatePercent is < 0 or > 100) errors["vatRatePercent"] = ["Between 0 and 100."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        return await db.InTransactionAsync<IResult>(async (conn, tx) =>
        {
            var q = db.Query(conn);
            var now = DateTime.UtcNow;
            var code = string.IsNullOrWhiteSpace(b.Code) ? null : b.Code.Trim().ToUpperInvariant();
            if (code is not null && await q.Query("core.branch").Where("code", code).When(branchId is not null, w => w.Where("branch_id", "<>", branchId!.Value)).ExistsAsync(tx))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = ["Another branch already has this code."] });
            var values = new Dictionary<string, object?>
            {
                ["name_ar"] = (b.NameAr ?? b.NameEn)!.Trim(), ["name_en"] = (b.NameEn ?? b.NameAr)!.Trim(), ["phone"] = Blank(b.Phone),
                ["address_ar"] = Blank(b.AddressAr), ["address_en"] = Blank(b.AddressEn), ["is_active"] = b.IsActive ?? true, ["updated_at_utc"] = now,
            };
            if (branchId is null)
            {
                var id = await numbers.NextAsync(conn, tx, "branch");
                values["branch_id"] = id; values["code"] = code ?? $"BR-{id:000}"; values["created_at_utc"] = now;
                await q.Query("core.branch").InsertAsync(values, tx);
                branchId = id;
                /* Owners work everywhere: the new branch is theirs at once. */
                /* …and whoever created it (DASH-MAJ-05: the creator was refused at their own new branch). */
                var people = (await q.Query("core.app_user").Where("role_id", "rol_owner").Select("user_id").GetAsync<long>(tx)).ToHashSet();
                if (long.TryParse(user.UserId, out var creator) && creator > 0) people.Add(creator);
                foreach (var o in people) await q.Query("core.user_branch").InsertAsync(new { user_id = o, branch_id = id }, tx);
            }
            else
            {
                if (code is not null) values["code"] = code;
                if (await q.Query("core.branch").Where("branch_id", branchId.Value).UpdateAsync(values, tx) == 0)
                    return Results.NotFound();
            }
            var settings = new Dictionary<string, object?> { ["updated_at_utc"] = now, ["updated_by"] = user.Username };
            if (b.VatRatePercent is not null) settings["vat_rate_percent"] = b.VatRatePercent;
            if (b.PricesIncludeVat is not null) settings["prices_include_vat"] = b.PricesIncludeVat;
            if (b.AllowNegativeStock is not null) settings["allow_negative_stock"] = b.AllowNegativeStock;
            if (await q.Query("core.branch_settings").Where("branch_id", branchId.Value).ExistsAsync(tx))
                await q.Query("core.branch_settings").Where("branch_id", branchId.Value).UpdateAsync(settings, tx);
            else { settings["branch_id"] = branchId.Value; await q.Query("core.branch_settings").InsertAsync(settings, tx); }
            return Results.Ok(new { branchId = branchId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }, ct);
    }
}

