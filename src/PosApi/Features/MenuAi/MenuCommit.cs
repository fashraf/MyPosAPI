using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Data;
using PosApi.Features.Catalog;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

/// <summary>
/// Saves a reviewed import into the existing catalog, in one transaction: categories (optional; same name reuses the
/// existing one), items, and variants as the item's size option group (required, one choice, each with its own price;
/// the item's base price is the lowest). Nothing is overwritten unless the person chose "update" for that item, and an
/// item that looks like an existing one is refused until the person confirms it. The same request id twice saves once.
/// </summary>
public static class MenuCommit
{
    public sealed record Outcome(int Status, object Body);

    public static async Task<Outcome> RunAsync(IDb db, INumberSeries numbers, long batchId, JsonObject body, string who, CancellationToken ct)
    {
        var requestId = MenuExtractor.S(body, "requestId");
        if (requestId.Length is 0 or > 80) return Fail(422, "request_id_required", "Missing request id.", "معرف الطلب مفقود.");
        var doc = body["document"] as JsonObject;
        if (doc is null) return Fail(422, "document_required", "Nothing to import.", "لا يوجد شيء للاستيراد.");
        var batch = await MenuStore.BatchAsync(db, batchId, ct);
        if (batch is null) return Fail(404, "not_found", "That import does not exist.", "هذا الاستيراد غير موجود.");
        if ((string)batch["status"]! == "imported")
            return (batch["request_id"] as string) == requestId && batch["result_json"] is string done
                ? new(200, JsonNode.Parse(done)!)
                : Fail(409, "already_imported", "This import was already saved.", "تم حفظ هذا الاستيراد من قبل.");
        if ((string)batch["status"]! is not ("review" or "blocked" or "failed"))
            return Fail(409, "not_ready", "The files are still being read.", "ما زالت الملفات قيد القراءة.");
        var prepare = body["requiresPreparation"] is JsonValue rp && rp.TryGetValue<bool>(out var rpb) && rpb;

        /* ---- check every row the person kept */
        var items = (doc["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var cats = (doc["categories"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(c => MenuExtractor.S(c, "key"), c => c);
        var keep = items.Where(i => Action(i) != "skip").ToList();
        if (keep.Count == 0) return Fail(422, "nothing_selected", "Every row is skipped. Keep at least one item.", "جميع الصفوف متروكة. أبقِ صنفًا واحدًا على الأقل.");
        var problems = new JsonArray();
        foreach (var it in keep)
        {
            var key = MenuExtractor.S(it, "key");
            if (MenuExtractor.S(it, "nameEn").Length == 0 && MenuExtractor.S(it, "nameAr").Length == 0) problems.Add(Problem(key, "name", "Give the item a name."));
            var vars = Variants(it);
            if (vars.Count == 0 && MenuExtractor.Num(it, "price") is null) problems.Add(Problem(key, "price", "Enter a price."));
            if (vars.Any(v => v.Price is null)) problems.Add(Problem(key, "variants", "Every option needs a price."));
            if (vars.Any(v => v.En.Length == 0 && v.Ar.Length == 0)) problems.Add(Problem(key, "variants", "Every option needs a name."));
            if (vars.Select(v => MenuText.Norm(v.En.Length > 0 ? v.En : v.Ar)).Distinct().Count() != vars.Count) problems.Add(Problem(key, "variants", "Two options have the same name."));
            if (MenuExtractor.S(it, "kind") is not ("product" or "service")) problems.Add(Problem(key, "kind", "Choose product or service."));
            if (Action(it) == "update" && !long.TryParse(MenuExtractor.S(it, "matchItemId"), out _)) problems.Add(Problem(key, "match", "Choose the item to update."));
        }
        if (problems.Count > 0)
            return new(422, new { code = "rows_invalid", message = "Some rows need fixing before saving.", messageEn = "Some rows need fixing before saving.", messageAr = "بعض الصفوف تحتاج إلى تصحيح قبل الحفظ.", problems });

        await using (var c0 = await db.OpenAsync(ct))
        {
            /* ---- duplicates: never added silently */
            var existing = (await db.Query(c0).Query("core.catalog_item").WhereNot("status", "archived")
                .Select("item_id", "kind", "name_en", "name_ar", "sku", "barcode").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var dupes = new JsonArray();
            var seen = new Dictionary<string, string>();
            foreach (var it in keep.Where(i => Action(i) == "new"))
            {
                var key = MenuExtractor.S(it, "key");
                var en = MenuText.Norm(MenuExtractor.S(it, "nameEn")); var ar = MenuText.Norm(MenuExtractor.S(it, "nameAr"));
                var sku = MenuExtractor.S(it, "sku"); var barcode = MenuExtractor.S(it, "barcode");
                /* Two rows in this import with the same name are a mistake too. */
                foreach (var n in new[] { en, ar }.Where(n => n.Length > 0))
                {
                    if (seen.TryGetValue(n, out var other) && other != key) problems.Add(Problem(key, "name", "Another row in this import has the same name."));
                    seen[n] = key;
                }
                if (it["confirmedDuplicate"] is JsonValue cd && cd.TryGetValue<bool>(out var ok) && ok) continue;
                var hit = existing.FirstOrDefault(e => sku.Length > 0 && (e["sku"] as string) == sku) is { } bySku ? (bySku, "sku")
                    : existing.FirstOrDefault(e => barcode.Length > 0 && (e["barcode"] as string) == barcode) is { } byBc ? (byBc, "barcode")
                    : existing.FirstOrDefault(e => (en.Length > 0 && MenuText.Norm(e["name_en"] as string) == en) || (ar.Length > 0 && MenuText.Norm(e["name_ar"] as string) == ar)) is { } byName ? (byName, "name")
                    : ((IDictionary<string, object?>?)null, "");
                if (hit.Item1 is { } m)
                    dupes.Add(new JsonObject { ["key"] = key, ["itemId"] = Convert.ToInt64(m["item_id"]).ToString(), ["nameEn"] = m["name_en"] as string, ["nameAr"] = m["name_ar"] as string, ["matchedBy"] = hit.Item2 });
            }
            if (problems.Count > 0)
                return new(422, new { code = "rows_invalid", message = "Some rows need fixing before saving.", messageEn = "Some rows need fixing before saving.", messageAr = "بعض الصفوف تحتاج إلى تصحيح قبل الحفظ.", problems });
            if (dupes.Count > 0)
                return new(409, new { code = "duplicates", message = "Some items already exist. Choose skip, update or add anyway for each.", messageEn = "Some items already exist. Choose skip, update or add anyway for each.", messageAr = "بعض الأصناف موجودة. اختر التخطي أو التحديث أو الإضافة لكل منها.", duplicates = dupes });
        }

        var uploads = await MenuStore.BatchUploadsAsync(db, batchId, ct);
        var ai = MenuStore.Merge(uploads);
        var aiItems = (ai["items"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(i => MenuExtractor.S(i, "key"), i => i);
        var aiCats = (ai["categories"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(c => MenuExtractor.S(c, "key"), c => c);
        var branchId = batch["branch_id"] is null ? (long?)null : Convert.ToInt64(batch["branch_id"]);
        var method = (string)batch["method"]!;
        var now = DateTime.UtcNow;
        var stamp = now.ToString("O", CultureInfo.InvariantCulture);

        var result = await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            /* Categories: reuse one with the same name; otherwise create it. */
            var existingCats = (await q.Query("core.category").Select("category_id", "name_en", "name_ar").GetAsync(tx)).Cast<IDictionary<string, object?>>().ToList();
            var catIds = new Dictionary<string, long>();
            int catsCreated = 0, catsReused = 0;
            foreach (var key in keep.Select(i => MenuExtractor.S(i, "categoryKey")).Where(k => k.Length > 0).Distinct())
            {
                if (!cats.TryGetValue(key, out var cat)) continue;
                if (long.TryParse(MenuExtractor.S(cat, "existingId"), out var given) && existingCats.Any(e => Convert.ToInt64(e["category_id"]) == given)) { catIds[key] = given; catsReused++; continue; }
                var en = MenuExtractor.S(cat, "nameEn"); var ar = MenuExtractor.S(cat, "nameAr");
                if (en.Length == 0 && ar.Length == 0) continue;
                var match = existingCats.FirstOrDefault(e => (en.Length > 0 && MenuText.Norm(e["name_en"] as string) == MenuText.Norm(en)) || (ar.Length > 0 && MenuText.Norm(e["name_ar"] as string) == MenuText.Norm(ar)));
                if (match is not null) { catIds[key] = Convert.ToInt64(match["category_id"]); catsReused++; continue; }
                var id = await numbers.NextAsync(conn, tx, "category");
                var catDoc = new JsonObject { ["id"] = id.ToString(), ["nameEn"] = en.Length > 0 ? en : ar, ["nameAr"] = ar.Length > 0 ? ar : en, ["status"] = "active", ["source"] = method == "manual" ? "manual" : method == "excel" ? "excel" : "ai" };
                await q.Query("core.category").InsertAsync(new Dictionary<string, object?>
                {
                    ["category_id"] = id, ["name_en"] = en.Length > 0 ? en : ar, ["name_ar"] = ar.Length > 0 ? ar : en, ["applies_to"] = null,
                    ["sort_order"] = existingCats.Count + catsCreated + 1, ["is_active"] = true, ["details_json"] = catDoc.ToJsonString(),
                    ["created_at_utc"] = now, ["updated_at_utc"] = now,
                }, tx);
                existingCats.Add(new Dictionary<string, object?> { ["category_id"] = id, ["name_en"] = en, ["name_ar"] = ar });
                catIds[key] = id; catsCreated++;
            }

            int created = 0, updated = 0, variants = 0;
            var ids = new JsonArray();
            foreach (var it in keep)
            {
                var key = MenuExtractor.S(it, "key");
                long? categoryId = catIds.TryGetValue(MenuExtractor.S(it, "categoryKey"), out var cid) ? cid : null;
                var vars = Variants(it);
                variants += vars.Count;
                var basePrice = vars.Count > 0 ? vars.Min(v => v.Price!.Value) : MenuExtractor.Num(it, "price")!.Value;
                var source = MenuExtractor.S(it, "source") is { Length: > 0 } src ? src : method is "excel" or "manual" ? method : "ai";
                var trace = new JsonObject { ["source"] = source, ["batchId"] = batchId.ToString(), ["uploadId"] = MenuExtractor.S(it, "uploadId"), ["branchId"] = branchId?.ToString(), ["importedAtUtc"] = stamp, ["importedBy"] = who };
                if (Action(it) == "update")
                {
                    var itemId = long.Parse(MenuExtractor.S(it, "matchItemId"), CultureInfo.InvariantCulture);
                    var row = (await q.Query("core.catalog_item").Where("item_id", itemId).GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault();
                    if (row is null) continue;
                    var d = CatalogRow.ToDocument(row);
                    if (MenuExtractor.S(it, "nameEn") is { Length: > 0 } ne) d["nameEn"] = ne;
                    if (MenuExtractor.S(it, "nameAr") is { Length: > 0 } na) d["nameAr"] = na;
                    if (MenuExtractor.S(it, "descriptionEn") is { Length: > 0 } de) d["description"] = de;
                    if (MenuExtractor.S(it, "descriptionAr") is { Length: > 0 } da) d["descriptionAr"] = da;
                    if (categoryId is not null) d["categoryId"] = categoryId.Value.ToString();
                    d["priceH"] = ToH(basePrice);
                    if (MenuExtractor.Num(it, "cost") is { } cost) d["costH"] = ToH(cost);
                    if (MenuExtractor.S(it, "sku") is { Length: > 0 } sk) d["sku"] = sk;
                    if (MenuExtractor.S(it, "barcode") is { Length: > 0 } bc) d["barcode"] = bc;
                    /* Replace only the size options; other option groups the owner built stay. */
                    var groups = new JsonArray((d["modifierGroups"] as JsonArray ?? []).Where(g => g?["kind"]?.ToString() != "size").Select(g => g!.DeepClone()).ToArray());
                    if (vars.Count > 0) groups.Insert(0, SizeGroup(it, vars, basePrice, itemId));
                    d["modifierGroups"] = groups;
                    d["import"] = trace; d["updatedAt"] = stamp;
                    var upd = CatalogRow.From(Reparse(d), now);
                    upd.Remove("item_id"); upd.Remove("created_at_utc"); upd.Remove("stock_quantity");
                    await q.Query("core.catalog_item").Where("item_id", itemId).UpdateAsync(upd, tx);
                    ids.Add(new JsonObject { ["key"] = key, ["itemId"] = itemId.ToString(), ["action"] = "updated" });
                    updated++;
                }
                else
                {
                    var id = await numbers.NextAsync(conn, tx, "catalog_item");
                    var kind = MenuExtractor.S(it, "kind");
                    var en = MenuExtractor.S(it, "nameEn"); var ar = MenuExtractor.S(it, "nameAr");
                    var stock = MenuExtractor.Num(it, "stock");
                    var d = new JsonObject
                    {
                        ["id"] = id.ToString(), ["kind"] = kind, ["nameEn"] = en.Length > 0 ? en : ar, ["nameAr"] = ar.Length > 0 ? ar : en,
                        ["categoryId"] = categoryId?.ToString(), ["description"] = MenuExtractor.S(it, "descriptionEn") is { Length: > 0 } dEn ? dEn : MenuExtractor.S(it, "descriptionAr"),
                        ["descriptionAr"] = MenuExtractor.S(it, "descriptionAr"), ["imageUrl"] = null, ["priceH"] = ToH(basePrice),
                        ["costH"] = ToH(MenuExtractor.Num(it, "cost") ?? 0), ["showOnPos"] = true, ["requiresPreparation"] = kind == "product" && prepare,
                        ["printGroupId"] = null, ["status"] = "active",
                        ["modifierGroups"] = vars.Count > 0 ? new JsonArray(SizeGroup(it, vars, basePrice, id)) : new JsonArray(),
                        ["import"] = trace, ["createdAt"] = stamp, ["updatedAt"] = stamp,
                    };
                    if (kind == "product")
                    {
                        d["sku"] = MenuExtractor.S(it, "sku"); d["barcode"] = MenuExtractor.S(it, "barcode"); d["vendorId"] = null; d["unit"] = "piece";
                        d["trackInventory"] = stock is not null; d["stockQuantity"] = stock ?? 0; d["minStockLevel"] = 0;
                    }
                    else { d["durationMinutes"] = null; d["providerId"] = null; }
                    await q.Query("core.catalog_item").InsertAsync(CatalogRow.From(Reparse(d), now), tx);
                    ids.Add(new JsonObject { ["key"] = key, ["itemId"] = id.ToString(), ["action"] = "created" });
                    created++;
                }
            }

            /* ---- what the person changed after the AI read it (the AI output itself is never touched) */
            var corrections = 0;
            var perUpload = new Dictionary<string, int>();
            foreach (var it in items)
            {
                var key = MenuExtractor.S(it, "key");
                if (!aiItems.TryGetValue(key, out var orig))
                {
                    if (method is not ("excel" or "manual") && Action(it) != "skip")
                        corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, null, key, "item", "added", null, Label(it), null, who, now, ct);
                    continue;
                }
                var up = MenuExtractor.S(orig, "uploadId");
                long? upId = long.TryParse(up, out var u) ? u : null;
                var before = corrections;
                if (Action(it) == "skip")
                    corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, upId, key, "item", "removed", Label(orig), null, Conf(orig, "overall"), who, now, ct);
                else
                {
                    foreach (var f in new[] { "nameEn", "nameAr", "descriptionEn", "descriptionAr", "kind" })
                        if (MenuExtractor.S(orig, f) != MenuExtractor.S(it, f))
                            corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, upId, key, f, "changed", MenuExtractor.S(orig, f), MenuExtractor.S(it, f), Conf(orig, f.StartsWith("name", StringComparison.Ordinal) ? "name" : "overall"), who, now, ct);
                    if (MenuExtractor.Num(orig, "price") != MenuExtractor.Num(it, "price"))
                        corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, upId, key, "price", "changed", Str(MenuExtractor.Num(orig, "price")), Str(MenuExtractor.Num(it, "price")), Conf(orig, "price"), who, now, ct);
                    var cBefore = CategoryName(aiCats, MenuExtractor.S(orig, "categoryKey")); var cAfter = CategoryName(cats, MenuExtractor.S(it, "categoryKey"));
                    if (cBefore != cAfter) corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, upId, key, "category", "changed", cBefore, cAfter, Conf(orig, "category"), who, now, ct);
                    var vBefore = VariantText(Variants(orig)); var vAfter = VariantText(Variants(it));
                    if (vBefore != vAfter) corrections += await CorrectionAsync(q, tx, numbers, conn, batchId, upId, key, "variants", "changed", vBefore, vAfter, Conf(orig, "price"), who, now, ct);
                }
                if (corrections > before && up.Length > 0) perUpload[up] = perUpload.GetValueOrDefault(up) + 1;
            }

            var outcome = new JsonObject
            {
                ["batchId"] = batchId.ToString(), ["created"] = created, ["updated"] = updated, ["skipped"] = items.Count - keep.Count,
                ["categoriesCreated"] = catsCreated, ["categoriesReused"] = catsReused, ["variants"] = variants, ["corrections"] = corrections, ["items"] = ids,
            };
            await q.Query("core.menu_import").Where("batch_id", batchId).UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = "imported", ["final_json"] = doc.ToJsonString(), ["result_json"] = outcome.ToJsonString(), ["approved_by"] = who,
                ["approved_at_utc"] = now, ["imported_at_utc"] = now, ["request_id"] = requestId,
            }, tx);
            foreach (var upl in uploads)
            {
                var uid = Convert.ToInt64(upl["upload_id"]).ToString(CultureInfo.InvariantCulture);
                await q.Query("core.menu_upload").Where("upload_id", upl["upload_id"]).UpdateAsync(new Dictionary<string, object?>
                {
                    ["approved_by"] = who, ["approved_at_utc"] = now, ["imported_at_utc"] = now, ["manually_corrected_count"] = perUpload.GetValueOrDefault(uid),
                }, tx);
            }
            return outcome;
        }, ct);
        return new(200, result);
    }

    /* ------------------------------------------------------------------ helpers */

    public sealed record Variant(string Key, string En, string Ar, double? Price);

    public static List<Variant> Variants(JsonObject it) => (it["variants"] as JsonArray ?? []).OfType<JsonObject>()
        .Select(v => new Variant(MenuExtractor.S(v, "key"), MenuExtractor.S(v, "labelEn"), MenuExtractor.S(v, "labelAr"), MenuExtractor.Num(v, "price"))).ToList();

    private static JsonObject SizeGroup(JsonObject it, List<Variant> vars, double basePrice, long itemId)
    {
        var gEn = MenuExtractor.S(it, "variantGroupEn"); var gAr = MenuExtractor.S(it, "variantGroupAr");
        var options = new JsonArray();
        var n = 0;
        foreach (var v in vars)
            options.Add(new JsonObject
            {
                ["id"] = $"opt-{itemId}-{++n}", ["nameEn"] = v.En.Length > 0 ? v.En : v.Ar, ["nameAr"] = v.Ar.Length > 0 ? v.Ar : v.En,
                ["priceDeltaH"] = ToH(v.Price!.Value) - ToH(basePrice),
            });
        return new JsonObject
        {
            ["id"] = $"size-{itemId}", ["nameEn"] = gEn.Length > 0 ? gEn : "Option", ["nameAr"] = gAr.Length > 0 ? gAr : "الخيار",
            ["required"] = true, ["multiple"] = false, ["kind"] = "size", ["options"] = options,
        };
    }

    /* CatalogRow reads numbers as doubles; a number set from C# (a long) does not convert, so go through JSON text,
       the same shape the catalog endpoints receive from POSMAIN. */
    private static JsonObject Reparse(JsonObject d) => (JsonObject)JsonNode.Parse(d.ToJsonString())!;

    private static string Action(JsonObject it) => MenuExtractor.S(it, "action") is "update" or "skip" ? MenuExtractor.S(it, "action") : it["remove"] is JsonValue r && r.TryGetValue<bool>(out var b) && b ? "skip" : "new";
    private static long ToH(double sar) => (long)Math.Round((decimal)sar * 100m, MidpointRounding.AwayFromZero);
    private static string? Str(double? v) => v?.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Label(JsonObject it) => $"{MenuExtractor.S(it, "nameEn")} / {MenuExtractor.S(it, "nameAr")}";
    private static decimal? Conf(JsonObject it, string k) => it["confidence"]?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (decimal)d : null;
    private static string VariantText(List<Variant> v) => string.Join(" | ", v.Select(x => $"{x.En}/{x.Ar}={Str(x.Price)}"));
    private static string CategoryName(Dictionary<string, JsonObject> cats, string key) =>
        cats.TryGetValue(key, out var c) ? $"{MenuExtractor.S(c, "nameEn")} / {MenuExtractor.S(c, "nameAr")}" : "";

    private static async Task<int> CorrectionAsync(QueryFactory q, System.Data.Common.DbTransaction tx, INumberSeries numbers, System.Data.Common.DbConnection conn,
        long batchId, long? uploadId, string key, string field, string type, string? from, string? to, decimal? conf, string who, DateTime now, CancellationToken ct)
    {
        string? Cut(string? s) => s is { Length: > 4000 } ? s[..4000] : s;
        await q.Query("core.menu_correction").InsertAsync(new Dictionary<string, object?>
        {
            ["correction_id"] = await numbers.NextAsync(conn, tx, "menu_correction"), ["batch_id"] = batchId, ["upload_id"] = uploadId, ["item_key"] = key,
            ["field"] = field, ["correction_type"] = type, ["original_value"] = Cut(from), ["final_value"] = Cut(to), ["confidence"] = conf,
            ["corrected_by"] = who, ["corrected_at_utc"] = now,
        }, tx, cancellationToken: ct);
        return 1;
    }

    private static JsonObject Problem(string key, string field, string en) => new() { ["key"] = key, ["field"] = field, ["message"] = en };

    private static Outcome Fail(int status, string code, string en, string ar) => new(status, new { code, message = en, messageEn = en, messageAr = ar });
}
