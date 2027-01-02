using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Features.Access;
using PosApi.Data.Seeding;
using SqlKata.Execution;

namespace PosApi.Features.Sales;

/// <summary>
/// DIS-01 and POS-01: the server decides discounts, manager approvals and price overrides — never the till alone.
///
/// Root causes found in the round-4 audit:
/// <list type="bullet">
/// <item>The manager approval for a large discount was simulated in the till: it said "approved by Sara Abdullah" after
/// a second, for anyone. The server took any discount the till sent.</item>
/// <item>The server never checked "Apply discount" or "Override price" on a sale.</item>
/// </list>
/// Now:
/// <list type="bullet">
/// <item>A sale with a discount needs "Apply discount", a discount rule that is active for this branch, day and role,
/// and the amount no more than that rule allows.</item>
/// <item>Above the rule's approval threshold the sale needs an approval token. A manager gets it by entering their own
/// passkey (or password) on the till: they must hold "Approve discounts", have this branch, and not be the cashier.
/// The token names the rule, the amount and the cashier, and is valid for 10 minutes.</item>
/// <item>A line priced below the catalog (with its options) is a price override: it needs "Override price" and a reason
/// (kept on the invoice and in the audit trail). Offline sales and edits of paid orders keep the prices they were sold at.</item>
/// </list>
/// Refusals happen before anything is written: no invoice number, no stock, no ledger, no fiscal document.
/// </summary>
public static class SaleGuards
{
    private const string Owner = "rol_owner";

    public sealed record ApprovalRequest(string? Identifier, string? Passkey, string? Password, string? DiscountId, long AmountH, string? BranchId, string? Reason);

    public static void MapApprovalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/approvals/discount", ApproveAsync).WithTags("Sales")
            .RequireAuthorization(PermissionPolicy.For("pos.apply_discount")).RequireRateLimiting("auth");
    }

    private static IResult Err(int status, string code, string en, string ar) => Results.Json(ApiError.Create(code, en, ar), statusCode: status);

    /* ---------------- approval tokens (HMAC with the server's signing key) */
    private static string Sign(SigningKeyProvider keys, string payload)
    {
        using var h = new HMACSHA256(keys.Key.Key);
        return Convert.ToBase64String(h.ComputeHash(Encoding.UTF8.GetBytes("approval:" + payload)));
    }

    public static string Token(SigningKeyProvider keys, object claims)
    {
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims));
        return payload + "." + Sign(keys, payload);
    }

    public static JsonObject? Read(SigningKeyProvider keys, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Split('.') is not [var payload, var sig]) return null;
        var expected = Sign(keys, payload);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(sig))) return null;
        try { return JsonNode.Parse(Convert.FromBase64String(payload)) as JsonObject; } catch { return null; }
    }

    /* ---------------- discount rules (kept in the shared store until they get their own table) */
    private static async Task<JsonObject?> RuleAsync(IDb db, string discountId, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var json = await db.Query(conn).Query("core.tenant_store").Where("slice_name", "discounts").Select("data_json").FirstOrDefaultAsync<string?>(cancellationToken: ct);
        if (json is null || JsonNode.Parse(json)?["discounts"] is not JsonArray list) return null;
        return list.OfType<JsonObject>().FirstOrDefault(d => (string?)d["id"] == discountId);
    }

    private static long Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? (long)Math.Round(d) : 0;
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Why this rule cannot be used for this sale (null = it can), and the most it can take off.</summary>
    private static (string? Why, long MaxH) Allowed(JsonObject rule, long grossH, string? branchId, string roleId, DateTime nowUtc)
    {
        if (Str(rule["status"]) != "active") return ("inactive", 0);
        var riyadh = nowUtc.AddHours(3);
        if (Str(rule["startsAt"]) is { Length: > 0 } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var from) && nowUtc < from) return ("not_started", 0);
        if (Str(rule["endsAt"]) is { Length: > 0 } e && DateTime.TryParse(e, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var to) && nowUtc > to) return ("expired", 0);
        if (rule["activeDays"] is JsonArray days && days.Count > 0 && !days.Any(d => Num(d) == (int)riyadh.DayOfWeek)) return ("wrong_day", 0);
        if (rule["branchIds"] is JsonArray br && br.Count > 0 && !br.Any(b => Str(b) == branchId)) return ("wrong_branch", 0);
        if (rule["allowedRoleIds"] is JsonArray roles && roles.Count > 0 && roleId != Owner && !roles.Any(r => Str(r) == roleId)) return ("role_not_allowed", 0);
        if (grossH < Num(rule["minOrderH"])) return ("below_minimum", 0);
        var value = Num(rule["value"]);
        var max = Str(rule["type"]) == "percentage" ? (long)Math.Round(grossH * value / 10000.0) : value;
        var cap = Num(rule["maxAmountH"]);
        if (cap > 0) max = Math.Min(max, cap);
        return (null, Math.Min(max, grossH));
    }

    private static async Task<IResult> ApproveAsync(ApprovalRequest r, IDb db, IAuthStore store, IPasswordHasher hasher, ICurrentUser user,
        LivePermissions live, SigningKeyProvider keys, HttpContext http, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Identifier)) return Err(400, "identifier_required", "Enter the manager's username, email or mobile.", "أدخل اسم المستخدم أو البريد أو جوال المدير.");
        if (string.IsNullOrWhiteSpace(r.DiscountId) || r.AmountH <= 0) return Err(400, "bad_request", "Choose the discount first.", "اختر الخصم أولًا.");
        await using var conn = await store.OpenAsync(ct);
        var approver = await store.FindByIdentifierAsync(conn, r.Identifier.Trim(), ct);
        if (approver is null || approver.Status != "active") return Err(401, "approval_denied", "The manager's details are not correct.", "بيانات المدير غير صحيحة.");
        if (approver.UserId == user.UserId)
            return Err(403, "self_approval", "Someone else must approve: you cannot approve your own discount.", "يجب أن يوافق شخص آخر: لا يمكنك الموافقة على خصمك.");

        /* The approver proves it is them: their passkey (with the same 5-tries lock as sign-in) or their password. */
        var id = long.Parse(approver.UserId, CultureInfo.InvariantCulture);
        var pin = r.Passkey?.Trim() ?? "";
        if (pin.Length == 4)
        {
            var k = await conn.QuerySingleAsync<(string? Hash, string? Salt, int Failures, DateTime? LockedUntil)>(new CommandDefinition(
                "SELECT passkey_hash, passkey_salt, passkey_failures, passkey_locked_until_utc FROM core.app_user WHERE user_id = @Id", new { Id = id }, cancellationToken: ct));
            if (k.LockedUntil is { } until && until > DateTime.UtcNow) return Err(423, "passkey_locked", "Too many wrong passkeys. Try again later.", "محاولات خاطئة كثيرة. حاول لاحقًا.");
            if (string.IsNullOrEmpty(k.Hash) || string.IsNullOrEmpty(k.Salt) || !hasher.Verify(pin, k.Hash, k.Salt))
            {
                var f = k.Failures + 1;
                await conn.ExecuteAsync(new CommandDefinition("UPDATE core.app_user SET passkey_failures = @F, passkey_locked_until_utc = @L WHERE user_id = @Id",
                    new { F = f >= 5 ? 0 : f, L = f >= 5 ? DateTime.UtcNow.AddMinutes(15) : (DateTime?)null, Id = id }, cancellationToken: ct));
                return Err(401, "approval_denied", "The manager's details are not correct.", "بيانات المدير غير صحيحة.");
            }
        }
        else if (string.IsNullOrEmpty(r.Password) || approver.PasswordHash is null || approver.PasswordSalt is null || !hasher.Verify(r.Password, approver.PasswordHash, approver.PasswordSalt))
            return Err(401, "approval_denied", "The manager's details are not correct.", "بيانات المدير غير صحيحة.");

        var theirs = await live.ForAsync(http.RequestServices, approver.UserId, ct) ?? [];
        if (!LivePermissions.Grants(theirs, "discounts.approve"))
            return Err(403, "approver_not_allowed", "This person may not approve discounts.", "هذا الشخص لا يملك صلاحية الموافقة على الخصومات.");
        var branches = await store.BranchesAsync(conn, approver.UserId, ct);
        if (approver.RoleId != Owner && !string.IsNullOrEmpty(r.BranchId) && branches.Count > 0 && !branches.Contains(r.BranchId))
            return Err(403, "approver_branch", "This manager does not work at this branch.", "هذا المدير لا يعمل في هذا الفرع.");
        var rule = await RuleAsync(db, r.DiscountId, ct);
        if (rule is null) return Err(404, "discount_not_found", "This discount no longer exists.", "هذا الخصم لم يعد موجودًا.");

        var exp = DateTime.UtcNow.AddMinutes(10);
        var token = Token(keys, new { did = r.DiscountId, amt = r.AmountH, rq = user.UserId, ap = approver.UserId, apn = approver.NameEn, br = r.BranchId, exp = exp.ToString("O") });
        http.Items["AuditDetail"] = $"Discount {r.DiscountId} SAR {r.AmountH / 100.0:0.00} approved by {approver.Username} for user {user.UserId}. Reason: {r.Reason}";
        return Results.Ok(new { token, approverName = approver.NameEn, approverNameAr = approver.NameAr, amountH = r.AmountH, expiresAtUtc = exp });
    }

    /// <summary>Checks a sale before anything is written. Null = fine.</summary>
    public static async Task<IResult?> CheckAsync(JsonObject sale, List<JsonObject> lines, IDb db, ICurrentUser user, LivePermissions live, SigningKeyProvider keys, HttpContext http, CancellationToken ct)
    {
        /* R-05: a delivery our own driver takes needs someone to call and somewhere to go. Only when the till says so
           (older tills send no delivery block and are unchanged; a delivery app handles its own destination). */
        if (sale["orderType"]?.ToString() == "delivery" && sale["delivery"] is JsonObject delivery && delivery["by"]?.ToString() == "own")
        {
            var phoneDigits = new string((delivery["phone"]?.ToString() ?? "").Where(char.IsDigit).ToArray());
            if (phoneDigits.Length < 7 || (delivery["address"]?.ToString() ?? "").Trim().Length < 5)
                return Err(422, "delivery_contact_required", "Delivery by our driver needs the customer's phone and address.", "التوصيل بسائقنا يتطلب هاتف العميل وعنوانه.");
        }

        var mine = await live.ForAsync(http.RequestServices, user.UserId, ct) ?? new HashSet<string>(user.Permissions, StringComparer.OrdinalIgnoreCase);
        var offline = sale["offlineAt"] is not null;
        var discount = Num(sale["discountH"]);
        var gross = lines.Sum(l => (long)Math.Round(Num(l["unitPriceH"]) * (l["quantity"] is JsonValue q && q.TryGetValue<double>(out var qd) ? qd : 0)));

        /* ---- discounts */
        if (discount > 0)
        {
            if (!LivePermissions.Grants(mine, "pos.apply_discount"))
                return Err(403, "discount_not_allowed", "You may not apply discounts.", "لا تملك صلاحية تطبيق الخصومات.");
            var did = Str(sale["discountId"]);
            if (did is { } carried && carried.StartsWith("original:", StringComparison.Ordinal))
            {
                /* An edited paid order keeps the discount it was sold with — never more. */
                if (long.TryParse(carried["original:".Length..], out var orig))
                {
                    await using var c0 = await db.OpenAsync(ct);
                    var before = await db.Query(c0).Query("sales.sale").Where("sale_id", orig).Select("discount_h").FirstOrDefaultAsync<long?>(cancellationToken: ct);
                    if (before is null || discount > before.Value + 1)
                        return Err(422, "discount_too_large", "The edited order cannot have a larger discount than the original.", "لا يمكن أن يكون خصم الطلب المعدّل أكبر من الأصلي.");
                }
            }
            else if (!offline)
            {
                if (string.IsNullOrWhiteSpace(did)) return Err(422, "discount_rule_required", "Choose the discount from the list.", "اختر الخصم من القائمة.");
                var rule = await RuleAsync(db, did, ct);
                if (rule is null) return Err(422, "discount_not_found", "This discount no longer exists.", "هذا الخصم لم يعد موجودًا.");
                var (why, maxH) = Allowed(rule, gross, Str(sale["branchId"]), user.RoleId, DateTime.UtcNow);
                if (why is not null) return Err(422, "discount_not_allowed", $"This discount cannot be used now ({why}).", "لا يمكن استخدام هذا الخصم الآن.");
                if (discount > maxH + 1) return Err(422, "discount_too_large", "The discount is larger than the rule allows.", "الخصم أكبر مما تسمح به القاعدة.");
                var threshold = Num(rule["requiresApprovalAboveH"]);
                if (threshold > 0 && discount > threshold)
                {
                    var ap = Read(keys, Str(sale["discountApprovalToken"]));
                    var ok = ap is not null && Str(ap["did"]) == did && Num(ap["amt"]) >= discount && Str(ap["rq"]) == user.UserId && Str(ap["ap"]) != user.UserId
                             && DateTime.TryParse(Str(ap["exp"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var exp) && exp > DateTime.UtcNow;
                    if (!ok) return Err(403, "approval_required", "A manager has to approve this discount.", "يجب أن يوافق مدير على هذا الخصم.");
                    sale["discountApproval"] = new JsonObject { ["approverId"] = Str(ap!["ap"]), ["approverName"] = Str(ap["apn"]), ["amountH"] = discount, ["at"] = DateTime.UtcNow.ToString("O") };
                }
            }
            sale.Remove("discountApprovalToken");
        }

        /* ---- price overrides */
        var overridden = lines.Where(l => l["priceOverride"] is JsonObject).ToList();
        if (!offline && TenantSeeder.S(sale, "replacesInvoice") is null)
        {
            /* A line below its catalog price (with its options) without a declared override is treated as one. */
            var ids = lines.Where(l => l["priceOverride"] is null && l["components"] is not JsonArray { Count: > 0 })
                .Select(l => long.TryParse(Str(l["itemId"]), out var x) ? x : -1).Where(x => x > 0).Distinct().ToArray();
            if (ids.Length > 0)
            {
                await using var c1 = await db.OpenAsync(ct);
                var rows = (await db.Query(c1).Query("core.catalog_item").WhereIn("item_id", ids).Select("item_id", "price_h", "updated_at_utc").GetAsync(cancellationToken: ct))
                    .Cast<IDictionary<string, object?>>().ToDictionary(r => Convert.ToInt64(r["item_id"]), r => (Price: Convert.ToInt64(r["price_h"]), At: Convert.ToDateTime(r["updated_at_utc"])));
                foreach (var l in lines.Where(l => l["priceOverride"] is null && l["components"] is not JsonArray { Count: > 0 }))
                {
                    if (!long.TryParse(Str(l["itemId"]), out var itemId) || !rows.TryGetValue(itemId, out var cat)) continue;
                    if (DateTime.UtcNow - DateTime.SpecifyKind(cat.At, DateTimeKind.Utc) < TimeSpan.FromMinutes(10)) continue; /* price just changed: the cart may hold the old one */
                    var minDelta = (l["modifiers"] as JsonArray ?? []).OfType<JsonObject>().Sum(m => Math.Min(0, Num(m["priceDeltaH"])) * Math.Max(1, Num(m["quantity"])));
                    var lowest = cat.Price + minDelta; /* options that lower the price are allowed; anything lower is an override */
                    if (Num(l["unitPriceH"]) < lowest - 1) overridden.Add(l);
                }
            }
        }
        if (overridden.Count > 0)
        {
            if (!LivePermissions.Grants(mine, "pos.override_price"))
                return Err(403, "price_override_not_allowed", "You may not change prices. Ask a manager.", "لا تملك صلاحية تغيير الأسعار. اطلب من المدير.");
            if (overridden.Any(l => string.IsNullOrWhiteSpace(Str(l["priceOverride"]?["reason"]))))
                return Err(422, "price_override_reason", "Give a reason for each changed price.", "اكتب سببًا لكل سعر معدّل.");
            http.Items["AuditDetail"] = "Price override: " + string.Join("; ", overridden.Select(l =>
                $"{Str(l["nameEn"])} {Num(l["priceOverride"]?["originalH"]) / 100.0:0.00} → {Num(l["unitPriceH"]) / 100.0:0.00} ({Str(l["priceOverride"]?["reason"])})"));
        }
        return null;
    }
}
