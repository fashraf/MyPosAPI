using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Data.Seeding;
using SqlKata.Execution;

namespace PosApi.Features.Catalog;

/// <summary>
/// The catalog on the engine-neutral layer. An item is returned whole: everything the front end saved (modifier
/// groups, combo slots, recipe, description) plus the authoritative columns (price, stock, status) laid over it.
/// The older flat fields (itemId, name, quantity, tracksStock, reorderLevel, isActive) are still included, so the
/// previous client keeps working.
/// </summary>
public static class CatalogEndpoints
{
    public static void MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/catalog").WithTags("Catalog").RequireAuthorization();

        g.MapGet("/items", ListAsync).RequireAuthorization(PermissionPolicy.For("products.view"));
        g.MapGet("/items/{itemId:long}", GetAsync).RequireAuthorization(PermissionPolicy.For("products.view"));
        g.MapPost("/items", (JsonObject body, IDb db, INumberSeries numbers, ICurrentUser user, HttpContext http, CancellationToken ct) => SaveAsync(null, body, db, numbers, user, ct, http))
            .RequireAuthorization(PermissionPolicy.For("products.create"));
        g.MapPut("/items/{itemId:long}", (long itemId, JsonObject body, IDb db, INumberSeries numbers, ICurrentUser user, CancellationToken ct) => SaveAsync(itemId, body, db, numbers, user, ct))
            .RequireAuthorization(PermissionPolicy.For("products.edit"));
        g.MapDelete("/items/{itemId:long}", DeleteAsync).RequireAuthorization(PermissionPolicy.For("products.delete"));
        g.MapGet("/categories", CategoriesAsync).RequireAuthorization(PermissionPolicy.For("products.view"));
        g.MapPut("/categories/{categoryId:long}", (long categoryId, JsonObject body, IDb db, INumberSeries numbers, CancellationToken ct) => SaveCategoryAsync(categoryId, body, db, numbers, ct)).RequireAuthorization(PermissionPolicy.For("products.edit"));
        g.MapPost("/categories", (JsonObject body, IDb db, INumberSeries numbers, CancellationToken ct) => SaveCategoryAsync(null, body, db, numbers, ct))
            .RequireAuthorization(PermissionPolicy.For("products.create"));
        g.MapGet("/print-groups", PrintGroupsAsync).RequireAuthorization(PermissionPolicy.For("products.view"));
    }

    private static async Task<IResult> ListAsync(
        IDb db, string? search, string? categoryId, string? kind, bool? activeOnly,
        int page = 1, int pageSize = 25, CancellationToken ct = default)
    {
        var paging = new PageQuery { Page = page <= 0 ? 1 : page, MaxPageSize = 2000, PageSize = Math.Clamp(pageSize, 1, 2000) };
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);

        SqlKata.Query Filtered()
        {
            var x = q.Query("core.catalog_item");
            if (activeOnly ?? true) x.Where("status", "active");
            if (long.TryParse(categoryId, out var cat)) x.Where("category_id", cat);
            if (!string.IsNullOrWhiteSpace(kind)) x.Where("kind", kind);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                x.Where(w => w.WhereLike("name_en", $"%{s}%").OrWhereLike("name_ar", $"%{s}%").OrWhere("sku", s).OrWhere("barcode", s));
            }
            return x;
        }

        var total = await Filtered().CountAsync<int>(cancellationToken: ct);
        var rows = await Filtered().OrderBy("kind", "name_en").Offset(paging.Offset).Limit(paging.PageSize).GetAsync(cancellationToken: ct);
        return Results.Ok(new PagedResult<JsonObject>
        {
            Items = rows.Select(r => CatalogRow.ToDocument((IDictionary<string, object?>)r)).ToList(),
            Page = paging.Page, PageSize = paging.PageSize, TotalCount = total,
        });
    }

    private static async Task<IResult> GetAsync(long itemId, IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        object? row = await db.Query(conn).Query("core.catalog_item").Where("item_id", itemId).FirstOrDefaultAsync(cancellationToken: ct);
        return row is null ? Results.NotFound() : Results.Ok(CatalogRow.ToDocument((IDictionary<string, object?>)row));
    }

    /// <summary>Create or replace an item with the whole document the editor produced.</summary>
    /// <summary>
    /// NQA-07: remove an item that was never used (a test or a mistake). Anything on an invoice, a credit note, a stock
    /// movement or inside a bundle is history: it is refused with the reason, and can only be deactivated.
    /// </summary>
    private static async Task<IResult> DeleteAsync(long itemId, IDb db, HttpContext http, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        if (!await q.Query("core.catalog_item").Where("item_id", itemId).ExistsAsync(cancellationToken: ct))
            return Results.Json(ApiError.Create("not_found", "This item no longer exists.", "هذا الصنف غير موجود."), statusCode: 404);
        var key = itemId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string? why = null;
        if (await q.Query("sales.sale_line").Where("item_id", itemId).ExistsAsync(cancellationToken: ct))
            why = "sold";
        /* R3-05: a part sold inside a bundle is on invoices too (in the line's components), not only as a line of its own. */
        else if (await q.Query("sales.sale_line").WhereLike("details_json", $"%\"itemId\":\"{key}\"%").ExistsAsync(cancellationToken: ct))
            why = "sold";
        else if (await q.Query("core.stock_movement").Where("item_id", itemId).ExistsAsync(cancellationToken: ct))
            why = "stock";
        else if (await q.Query("core.catalog_item").Where("is_combo", true).WhereNot("item_id", itemId)
                     .Where(w => w.WhereLike("details_json", $"%\"defaultItemId\":\"{key}\"%").OrWhereLike("details_json", $"%\"itemId\":\"{key}\"%"))
                     .ExistsAsync(cancellationToken: ct))
            why = "bundle";
        if (why is not null)
            return Results.Json(ApiError.Create("item_in_use",
                why switch
                {
                    "sold" => "This item is on invoices, so it is kept for your records. Deactivate it instead: it leaves the till and the list of active items.",
                    "stock" => "This item has stock history, so it is kept for your records. Deactivate it instead.",
                    _ => "This item is part of a bundle. Take it out of the bundle first, or deactivate it.",
                },
                why switch
                {
                    "sold" => "هذا الصنف موجود في فواتير، لذا يُحتفظ به في سجلاتك. أوقفه بدلًا من ذلك ليختفي من نقطة البيع.",
                    "stock" => "لهذا الصنف حركات مخزون، لذا يُحتفظ به في سجلاتك. أوقفه بدلًا من ذلك.",
                    _ => "هذا الصنف جزء من باقة. أخرجه من الباقة أولًا أو أوقفه.",
                }), statusCode: 409);
        await q.Query("core.catalog_item").Where("item_id", itemId).DeleteAsync(cancellationToken: ct);
        http.Items["AuditEntityId"] = key;
        return Results.NoContent();
    }

    private static async Task<IResult> SaveAsync(long? itemId, JsonObject body, IDb db, INumberSeries numbers, ICurrentUser user, CancellationToken ct, HttpContext? http = null)
    {
        /* A new item gets the next integer id; an id the client made up locally (not a number) is ignored. */
        long id = itemId ?? (long.TryParse(TenantSeeder.S(body, "id"), out var given) ? given : 0);
        if (TenantSeeder.S(body, "nameEn") is null && TenantSeeder.S(body, "nameAr") is null)
            return Results.Json(ApiError.Create("name_required", "Give the item a name.", "أدخل اسم الصنف."), statusCode: 422);
        if (body["priceH"] is not JsonValue p || !p.TryGetValue<double>(out var price) || price < 0)
            return Results.Json(ApiError.Create("bad_price", "The price must be zero or more.", "يجب أن يكون السعر صفرًا أو أكثر."), statusCode: 422);

        /* Stock moves through sales and stock adjustments only: an edit to the name or price must not overwrite a
           quantity a sale changed a moment ago. An adjustment says so with setStock. */
        var setStock = body["setStock"] is JsonValue ss && ss.TryGetValue<bool>(out var flag) && flag;
        body.Remove("setStock");
        var now = DateTime.UtcNow;
        string? clash = null;
        await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            /* NQA-22: a SKU or barcode names one item. A new or changed code that another item already uses is refused,
               so a scan can never add the wrong one. Old duplicates are left alone until someone edits the code. */
            foreach (var col in new[] { "sku", "barcode" })
            {
                var code = TenantSeeder.S(body, col)?.Trim();
                if (string.IsNullOrEmpty(code)) continue;
                var before = id > 0 ? await q.Query("core.catalog_item").Where("item_id", id).Select(col).FirstOrDefaultAsync<string?>(tx) : null;
                if (string.Equals(before?.Trim(), code, StringComparison.OrdinalIgnoreCase)) continue;
                var other = q.Query("core.catalog_item").WhereRaw($"lower({col}) = lower(?)", code);
                if (id > 0) other = other.WhereNot("item_id", id);
                if (await other.ExistsAsync(tx)) { clash = col; return 0; }
            }
            if (id <= 0) id = await numbers.NextAsync(conn, tx, "catalog_item");
            body["id"] = id.ToString();
            var row = CatalogRow.From(body, now);
            var exists = await q.Query("core.catalog_item").Where("item_id", id).ExistsAsync(tx);
            if (exists)
            {
                row.Remove("item_id"); row.Remove("created_at_utc");
                if (!setStock) row.Remove("stock_quantity");
                await q.Query("core.catalog_item").Where("item_id", id).UpdateAsync(row, tx);
            }
            else await q.Query("core.catalog_item").InsertAsync(row, tx);
            return 0;
        }, ct);
        if (clash is not null)
            return Results.Json(ApiError.Create(clash == "sku" ? "duplicate_sku" : "duplicate_barcode",
                clash == "sku" ? "Another item already uses this SKU. Give each item its own code." : "Another item already uses this barcode.",
                clash == "sku" ? "صنف آخر يستخدم هذا الرمز. اجعل لكل صنف رمزًا خاصًا." : "صنف آخر يستخدم هذا الباركود."), statusCode: 409);
        /* NQA-16: the audit names the record that was created. */
        if (http is not null) http.Items["AuditEntityId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return await GetAsync(id, db, ct);
    }

    private static async Task<IResult> CategoriesAsync(IDb db, bool? activeOnly, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var x = db.Query(conn).Query("core.category").OrderBy("sort_order", "name_en");
        if (activeOnly ?? true) x.Where("is_active", true);
        var rows = await x.GetAsync(cancellationToken: ct);
        return Results.Ok(rows.Select(r =>
        {
            var d = (IDictionary<string, object?>)r;
            var doc = Parse(d["details_json"]) ?? new JsonObject();
            doc["id"] = Convert.ToInt64(d["category_id"]).ToString(); doc["nameAr"] = (string)d["name_ar"]!; doc["nameEn"] = (string)d["name_en"]!;
            doc["name"] = (string)d["name_en"]!; doc["sortOrder"] = Convert.ToInt32(d["sort_order"]);
            doc["status"] = Convert.ToBoolean(d["is_active"]) ? "active" : "inactive";
            return doc;
        }));
    }

    private static async Task<IResult> SaveCategoryAsync(long? categoryIdIn, JsonObject body, IDb db, INumberSeries numbers, CancellationToken ct)
    {
        long categoryId = categoryIdIn ?? (long.TryParse(TenantSeeder.S(body, "id"), out var given) ? given : 0);
        /* A category without a name in either language is a blank row on every menu: refused (found by the RBAC matrix). */
        if (string.IsNullOrWhiteSpace(TenantSeeder.S(body, "nameAr")) && string.IsNullOrWhiteSpace(TenantSeeder.S(body, "nameEn")))
            return Results.Json(ApiError.Create("name_required", "Give the category a name.", "أدخل اسم الفئة."), statusCode: 422);
        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["name_ar"] = TenantSeeder.S(body, "nameAr") ?? TenantSeeder.S(body, "nameEn") ?? "",
            ["name_en"] = TenantSeeder.S(body, "nameEn") ?? TenantSeeder.S(body, "nameAr") ?? "",
            ["applies_to"] = TenantSeeder.S(body, "appliesTo"), ["sort_order"] = TenantSeeder.I(body, "sortOrder"),
            ["is_active"] = TenantSeeder.S(body, "status") != "inactive", ["details_json"] = body.ToJsonString(), ["updated_at_utc"] = now,
        };
        await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            if (categoryId <= 0) categoryId = await numbers.NextAsync(conn, tx, "category");
            body["id"] = categoryId.ToString();
            if (await q.Query("core.category").Where("category_id", categoryId).ExistsAsync(tx))
                await q.Query("core.category").Where("category_id", categoryId).UpdateAsync(row, tx);
            else
            {
                row["category_id"] = categoryId; row["created_at_utc"] = now;
                await q.Query("core.category").InsertAsync(row, tx);
            }
            return 0;
        }, ct);
        return Results.Ok(body);
    }

    private static async Task<IResult> PrintGroupsAsync(IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await db.Query(conn).Query("core.print_group").Where("is_active", true).OrderBy("sort_order").GetAsync(cancellationToken: ct);
        return Results.Ok(rows.Select(r =>
        {
            var d = (IDictionary<string, object?>)r;
            return new
            {
                id = Convert.ToInt64(d["print_group_id"]).ToString(), nameAr = d["name_ar"], nameEn = d["name_en"], name = d["name_en"],
                ticketTitle = d["ticket_title"], sortOrder = d["sort_order"], status = "active",
            };
        }));
    }

    internal static JsonObject? Parse(object? json) =>
        json is string s && !string.IsNullOrWhiteSpace(s) ? JsonNode.Parse(s) as JsonObject : null;
}

/// <summary>Maps a catalog item document to its row and back.</summary>
public static class CatalogRow
{
    public static Dictionary<string, object?> From(JsonObject item, DateTime now)
    {
        string? S(string k) => TenantSeeder.S(item, k);
        bool B(string k, bool fallback) => item[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        decimal D(string k) => item[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (decimal)d : 0m;
        long L(string k) => item[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)Math.Round(d) : 0L;
        static long? N(string? v) => long.TryParse(v, out var n) ? n : null;
        var isCombo = item["combo"] is JsonObject c && c["slots"] is JsonArray slots && slots.Count > 0;

        return new Dictionary<string, object?>
        {
            ["item_id"] = long.Parse(S("id")!), ["kind"] = S("kind") ?? "product",
            ["name_ar"] = S("nameAr") ?? S("nameEn") ?? "", ["name_en"] = S("nameEn") ?? S("nameAr") ?? "",
            ["category_id"] = N(S("categoryId")), ["print_group_id"] = N(S("printGroupId")),
            ["sku"] = S("sku"), ["barcode"] = S("barcode"), ["price_h"] = L("priceH"), ["cost_h"] = L("costH"),
            ["tax_rate_id"] = S("taxRateId"), ["show_on_pos"] = B("showOnPos", true),
            ["requires_preparation"] = B("requiresPreparation", false), ["track_inventory"] = B("trackInventory", false),
            ["stock_quantity"] = D("stockQuantity"), ["min_stock_level"] = D("minStockLevel"), ["unit"] = S("unit"),
            ["is_combo"] = isCombo, ["status"] = S("status") ?? "active",
            ["details_json"] = item.ToJsonString(), ["created_at_utc"] = now, ["updated_at_utc"] = now,
        };
    }

    public static JsonObject ToDocument(IDictionary<string, object?> r)
    {
        var doc = CatalogEndpoints.Parse(r["details_json"]) ?? new JsonObject();
        var id = Convert.ToInt64(r["item_id"]).ToString();
        var nameEn = (string)r["name_en"]!;
        var active = (string)r["status"]! == "active";
        var stock = Convert.ToDecimal(r["stock_quantity"]);
        /* Columns win: price, stock and status may have changed since the document was saved (a sale moves stock). */
        doc["id"] = id; doc["kind"] = (string)r["kind"]!;
        doc["nameAr"] = (string)r["name_ar"]!; doc["nameEn"] = nameEn;
        doc["categoryId"] = r["category_id"] is null ? null : Convert.ToInt64(r["category_id"]).ToString();
        doc["printGroupId"] = r["print_group_id"] is null ? null : Convert.ToInt64(r["print_group_id"]).ToString();
        doc["priceH"] = Convert.ToInt64(r["price_h"]); doc["costH"] = Convert.ToInt64(r["cost_h"]);
        doc["status"] = (string)r["status"]!; doc["showOnPos"] = Convert.ToBoolean(r["show_on_pos"]);
        doc["requiresPreparation"] = Convert.ToBoolean(r["requires_preparation"]);
        if ((string)r["kind"]! == "product")
        {
            doc["trackInventory"] = Convert.ToBoolean(r["track_inventory"]);
            doc["stockQuantity"] = (double)stock;
            doc["minStockLevel"] = (double)Convert.ToDecimal(r["min_stock_level"]);
            doc["sku"] = r["sku"] as string ?? ""; doc["barcode"] = r["barcode"] as string ?? "";
        }
        /* Older flat fields, kept for the previous client. */
        doc["itemId"] = id; doc["name"] = nameEn; doc["quantity"] = (double)stock;
        doc["tracksStock"] = Convert.ToBoolean(r["track_inventory"]);
        doc["reorderLevel"] = (int)Convert.ToDecimal(r["min_stock_level"]); doc["isActive"] = active;
        return doc;
    }
}
