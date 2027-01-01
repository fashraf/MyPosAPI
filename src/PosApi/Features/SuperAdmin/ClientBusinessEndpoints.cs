using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Observability;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.SuperAdmin;

/// <summary>
/// Ayn → Client → Business information: the business's own details (as on its receipts and invoices) and how Ayn
/// reaches the client, edited in one place.
///
/// Where each value lives, all kept in step on save:
///  - the client's company profile: core.tenant_store slice "company" (what the tills read in hybrid mode; they pick
///    the change up within seconds) and core.company (api mode, reports);
///  - the control record (control.tenant): names, VAT/CR, city, contact person, email and phone shown across Ayn.
///
/// Every changed field is one audit row (old → new), with the admin, IP and reason; nothing is saved when nothing
/// changed. A save made from a stale copy (the client or another admin changed it since it was opened) is refused.
/// </summary>
public static class ClientBusinessEndpoints
{
    /// <summary>The editable fields, in display order: key, label, max length.</summary>
    private static readonly (string Key, string Label, int Max)[] Fields =
    [
        ("nameEn", "Business name (English)", 160), ("nameAr", "Business name (Arabic)", 160),
        ("vatNumber", "VAT number", 15), ("crNumber", "CR number", 10),
        ("email", "Business email", 160), ("phone", "Business phone", 30), ("website", "Website", 160),
        ("street", "Street", 160), ("district", "District", 120), ("city", "City", 120), ("postalCode", "Postal code", 12), ("country", "Country", 2),
        ("contactName", "Contact person", 200), ("contactEmail", "Contact email", 200), ("contactPhone", "Contact mobile", 40),
        ("businessType", "Business type", 60),
    ];

    public static void MapClientBusinessEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdminEndpoints.Role));
        g.MapGet("/clients/{id:long}/business", GetAsync);
        g.MapPut("/clients/{id:long}/business", SaveAsync);
    }

    private static string? S(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    /// <summary>Current values, and the version to send back on save.</summary>
    private static async Task<(Dictionary<string, string?> Values, string Version, string? StoreJson, long StoreRevision)> ReadAsync(
        long id, IDictionary<string, object?> tenant, IDb db, CancellationToken ct)
    {
        var v = Fields.ToDictionary(f => f.Key, _ => (string?)null);
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var company = (await q.Query("core.company").OrderBy("company_id").Limit(1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (company is not null)
        {
            string? C(string col) => company.TryGetValue(col, out var x) ? S(x as string) : null;
            v["nameEn"] = C("name_en"); v["nameAr"] = C("name_ar"); v["vatNumber"] = C("vat_number"); v["crNumber"] = C("cr_number");
            v["email"] = C("email"); v["phone"] = C("phone"); v["website"] = C("website"); v["street"] = C("street");
            v["district"] = C("district"); v["city"] = C("city"); v["postalCode"] = C("postal_code"); v["country"] = C("country");
        }
        string? storeJson = null; long rev = 0;
        try
        {
            var row = (await q.Query("core.tenant_store").Where("slice_name", "company").Select("data_json", "revision").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (row is not null) { storeJson = row["data_json"] as string; rev = Convert.ToInt64(row["revision"], CultureInfo.InvariantCulture); }
        }
        catch (System.Data.Common.DbException) { /* no store table (api mode) */ }
        /* The tills' copy wins: it is what the business sees and prints. */
        if (storeJson is not null && JsonNode.Parse(storeJson)?["profile"] is JsonObject p)
        {
            string? P(JsonNode? n) => n is JsonValue jv && jv.TryGetValue<string>(out var s) ? S(s) : null;
            v["nameEn"] = P(p["nameEn"]) ?? v["nameEn"]; v["nameAr"] = P(p["nameAr"]) ?? v["nameAr"];
            v["vatNumber"] = P(p["vatNumber"]); v["crNumber"] = P(p["crNumber"]); v["email"] = P(p["email"]); v["phone"] = P(p["phone"]); v["website"] = P(p["website"]);
            if (p["address"] is JsonObject a)
            {
                v["street"] = P(a["street"]); v["district"] = P(a["district"]); v["city"] = P(a["city"]); v["postalCode"] = P(a["postalCode"]); v["country"] = P(a["country"]);
            }
        }
        string? T(string col) => tenant.TryGetValue(col, out var x) ? S(x as string) : null;
        v["nameEn"] ??= T("name"); v["nameAr"] ??= T("name_ar"); v["vatNumber"] ??= T("vat_number"); v["crNumber"] ??= T("cr_number"); v["city"] ??= T("city");
        v["contactName"] = T("contact_name"); v["contactEmail"] = T("contact_email"); v["contactPhone"] = T("contact_phone"); v["businessType"] = PosApi.Features.Access.BusinessTypes.Canonical(T("business_type") as string);
        var updated = tenant.TryGetValue("updated_at_utc", out var u) && u is DateTime d ? d.Ticks : 0;
        return (v, string.Join(".", rev, updated), storeJson, rev);
    }

    private static Task<IResult> GetAsync(long id, ControlStore control, IDb db, CancellationToken ct) =>
        AynEndpoints.InClientAsync(control, db, id, ct, async (_, _) =>
        {
            var tenant = await FindAsync(control, id, ct);
            if (tenant is null) return AynEndpoints.Fail(404, "not_found", "That client does not exist.");
            var (values, version, _, _) = await ReadAsync(id, tenant, db, ct);
            return Results.Ok(new { values, version, fields = Fields.Select(f => new { key = f.Key, label = f.Label, max = f.Max }) });
        });

    private static async Task<IDictionary<string, object?>?> FindAsync(ControlStore control, long id, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        return (await control.Query(c).Query("control.tenant").Where("tenant_id", id).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
    }

    /// <summary>The same rules as the business's own Company profile, plus Saudi mobile and postal code.</summary>
    internal static Dictionary<string, string[]> Validate(IReadOnlyDictionary<string, string?> v)
    {
        var e = new Dictionary<string, string[]>();
        void Bad(string k, string m) => e[k] = [m];
        if (v["nameEn"] is null && v["nameAr"] is null) Bad("nameEn", "Enter the business name.");
        foreach (var (key, label, max) in Fields)
            if (v[key] is { } s && s.Length > max) Bad(key, $"{label}: at most {max} characters.");
        if (v["vatNumber"] is { } vat && !Regex.IsMatch(vat, @"^3\d{13}3$")) Bad("vatNumber", "A Saudi VAT number is 15 digits beginning and ending with 3.");
        if (v["crNumber"] is { } cr && !Regex.IsMatch(cr, @"^\d{10}$")) Bad("crNumber", "A CR number is 10 digits.");
        foreach (var k in new[] { "email", "contactEmail" })
            if (v[k] is { } em && !Regex.IsMatch(em, @"^[^\s@]+@[^\s@]+\.[A-Za-z]{2,}$")) Bad(k, "Enter a valid email address (name@example.com).");
        foreach (var k in new[] { "phone", "contactPhone" })
            if (v[k] is { } ph && !Regex.IsMatch(Regex.Replace(ph, @"[\s\-()]", ""), @"^(\+?966|0)?(5\d{8}|1\d{7,8}|9200\d{5}|800\d{7})$"))
                Bad(k, "Enter a Saudi number: 05XXXXXXXX, +9665XXXXXXXX, a landline (011…) or 9200/800.");
        if (v["website"] is { } w && !Regex.IsMatch(w, @"^(https?://)?([A-Za-z0-9-]+\.)+[A-Za-z]{2,}(/\S*)?$")) Bad("website", "Enter a web address like example.sa.");
        if (v["postalCode"] is { } pc && !Regex.IsMatch(pc, @"^\d{5}$")) Bad("postalCode", "A Saudi postal code is 5 digits.");
        if (v["country"] is { } co && !Regex.IsMatch(co, @"^[A-Za-z]{2}$")) Bad("country", "Use the 2-letter country code (SA).");
        return e;
    }

    /// <summary>Tidy forms: lower-case emails, upper-case country, mobile as 05XXXXXXXX.</summary>
    private static string? Normal(string key, string? v)
    {
        if (v is null) return null;
        return key switch
        {
            "email" or "contactEmail" => v.ToLowerInvariant(),
            "country" => v.ToUpperInvariant(),
            "phone" or "contactPhone" when Regex.IsMatch(Regex.Replace(v, @"[\s\-()]", ""), @"^(\+?966)5\d{8}$") => "0" + Regex.Replace(v, @"[\s\-()]", "")[^9..],
            "phone" or "contactPhone" => Regex.Replace(v, @"[\s\-()]", ""),
            _ => v,
        };
    }

    private static Task<IResult> SaveAsync(long id, JsonObject body, ControlStore control, IDb db, ICurrentUser user, HttpContext http, CancellationToken ct) =>
        AynEndpoints.InClientAsync(control, db, id, ct, async (_, _) =>
        {
            var tenant = await FindAsync(control, id, ct);
            if (tenant is null) return AynEndpoints.Fail(404, "not_found", "That client does not exist.");
            var (old, version, storeJson, storeRev) = await ReadAsync(id, tenant, db, ct);
            if (body["version"]?.ToString() is { } sent && sent != version)
                return Results.Json(new { code = "changed", message = "The business information was changed since you opened it (by the business or another admin). Close and open it again." }, statusCode: 409);
            var values = body["values"] as JsonObject ?? body;
            var next = new Dictionary<string, string?>();
            foreach (var (key, _, _) in Fields)
            {
                next[key] = values.ContainsKey(key) ? Normal(key, S(values[key] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null)) : old[key];
                /* Only a real change counts: the stored "+966 11 465 2200" sent back as is stays as it was. */
                if (next[key] == Normal(key, old[key])) next[key] = old[key];
            }
            var errors = Validate(next);
            if (errors.Count > 0) return Results.ValidationProblem(errors);
            var changes = Fields.Where(f => !string.Equals(old[f.Key] ?? "", next[f.Key] ?? "", StringComparison.Ordinal)).ToList();
            if (changes.Count == 0) return Results.Ok(new { saved = false, changes = Array.Empty<object>() });
            /* The business email and the contact email sign nobody in, but must not be another client's sign-in email. */
            foreach (var k in new[] { "email", "contactEmail" })
                if (changes.Any(c => c.Key == k) && await AynEndpoints.EmailInUseAsync(control, db, next[k], ct, exceptTenant: id) is { } where)
                    return Results.ValidationProblem(new Dictionary<string, string[]> { [k] = [$"This email is already used by {where}."] });
            var reason = S(body["reason"]?.ToString());
            var now = DateTime.UtcNow;

            await using (var conn = await db.OpenAsync(ct))
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                var q = db.Query(conn);
                /* 1. The tills' copy (hybrid): only the profile's fields change; templates and everything else stay. */
                if (storeJson is not null)
                {
                    var doc = JsonNode.Parse(storeJson) as JsonObject ?? new JsonObject();
                    var p = doc["profile"] as JsonObject ?? new JsonObject();
                    foreach (var k in new[] { "nameEn", "nameAr", "vatNumber", "crNumber", "email", "phone", "website" }) p[k] = next[k] ?? "";
                    var a = p["address"] as JsonObject ?? new JsonObject();
                    foreach (var k in new[] { "street", "district", "city", "postalCode", "country" }) a[k] = next[k] ?? "";
                    p["address"] = a; p["updatedAt"] = now.ToString("o", CultureInfo.InvariantCulture); doc["profile"] = p;
                    var n = await q.Query("core.tenant_store").Where("slice_name", "company").Where("revision", storeRev).UpdateAsync(new Dictionary<string, object?>
                    {
                        ["revision"] = storeRev + 1, ["data_json"] = doc.ToJsonString(), ["updated_at_utc"] = now, ["updated_by"] = $"ayn:{user.Username}",
                    }, tx, cancellationToken: ct);
                    if (n == 0) return Results.Json(new { code = "changed", message = "A till saved the business details at the same moment. Close and open it again." }, statusCode: 409);
                }
                /* 2. core.company (api mode, reports). */
                var company = new Dictionary<string, object?>
                {
                    ["name_en"] = next["nameEn"] ?? next["nameAr"], ["name_ar"] = next["nameAr"] ?? next["nameEn"], ["vat_number"] = next["vatNumber"], ["cr_number"] = next["crNumber"],
                    ["email"] = next["email"], ["phone"] = next["phone"], ["website"] = next["website"], ["street"] = next["street"], ["district"] = next["district"],
                    ["city"] = next["city"], ["postal_code"] = next["postalCode"], ["country"] = next["country"] ?? "SA", ["updated_at_utc"] = now,
                };
                var cid = (await q.Query("core.company").OrderBy("company_id").Select("company_id").GetAsync<long?>(tx, cancellationToken: ct)).FirstOrDefault();
                if (cid is null) { company["created_at_utc"] = now; await q.Query("core.company").InsertAsync(company, tx, cancellationToken: ct); }
                else await q.Query("core.company").Where("company_id", cid.Value).UpdateAsync(company, tx, cancellationToken: ct);
                await tx.CommitAsync(ct);
            }
            /* 3. The control record Ayn lists the client by. */
            await using (var c = await control.OpenAsync(ct))
                await control.Query(c).Query("control.tenant").Where("tenant_id", id).UpdateAsync(new Dictionary<string, object?>
                {
                    ["name"] = next["nameEn"] ?? next["nameAr"], ["name_ar"] = next["nameAr"], ["vat_number"] = next["vatNumber"], ["cr_number"] = next["crNumber"],
                    ["city"] = next["city"], ["contact_name"] = next["contactName"], ["contact_email"] = next["contactEmail"], ["contact_phone"] = next["contactPhone"],
                    ["business_type"] = PosApi.Features.Access.BusinessTypes.Canonical(next["businessType"] as string), ["updated_at_utc"] = now,
                }, cancellationToken: ct);
            control.Forget();

            /* 4. One audit row per changed field: what it was, what it is now. */
            static string? Cap(string? v) => v is { Length: > 400 } ? v[..397] + "…" : v;
            var audit = new List<object>();
            foreach (var (key, label, _) in changes)
                audit.Add(await ConsoleEndpoints.Record(control, id, "client.business", $"Business information · {label}", Cap(old[key]) ?? "—", Cap(next[key]) ?? "—", reason, user, http, ct));
            var (_, newVersion, _, _) = await ReadAsync(id, (await FindAsync(control, id, ct))!, db, ct);
            return Results.Ok(new
            {
                saved = true, version = newVersion,
                changes = changes.Select(c => new { field = c.Key, label = c.Label, from = old[c.Key], to = next[c.Key] }),
                audit,
            });
        });
}
