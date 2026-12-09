using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

public sealed record MenuFile(string? Name, string? MediaType, string? DataBase64);
public sealed record UploadBody(string? BranchId, string? ImportType, string? Method, List<MenuFile>? Files);
public sealed record RowsBody(string? BranchId, string? ImportType, string? Method, JsonObject? Document, string? FileName);

/// <summary>
/// POSMAIN's AI menu import: allowance and switches, upload (photo, PDF, camera), Excel and manual rows, status,
/// review draft, retry, confirm. Every limit is checked here, never only on the screen.
/// </summary>
public static class MenuImportEndpoints
{
    public static void MapMenuAiImport(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/catalog/import").WithTags("Catalog").RequireAuthorization(PermissionPolicy.For("products.create")).RequireRateLimiting("standard");
        g.MapGet("/config", ConfigAsync);
        g.MapPost("/uploads", (UploadBody b, IDb db, INumberSeries n, ControlStore control, ICurrentUser u, CancellationToken ct) =>
                UploadAsync(b, db, n, control, u.Username, u, false, ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(160L * 1024 * 1024));
        g.MapPost("/batches", (RowsBody b, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) => RowsAsync(b, db, n, u.Username, u, false, ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16L * 1024 * 1024));
        g.MapGet("/batches", async (IDb db, CancellationToken ct) => Results.Ok(await HistoryAsync(db, ct)));
        g.MapGet("/batches/{batchId:long}", (long batchId, IDb db, CancellationToken ct) => BatchAsync(batchId, db, ct));
        g.MapPut("/batches/{batchId:long}/draft", async (long batchId, JsonObject draft, IDb db, CancellationToken ct) =>
        {
            var b = await MenuStore.BatchAsync(db, batchId, ct);
            if (b is null) return NotFound();
            if ((string)b["status"]! == "imported") return Fail(409, "already_imported", "This import was already saved.", "تم حفظ هذا الاستيراد من قبل.");
            await using var c = await db.OpenAsync(ct);
            await db.Query(c).Query("core.menu_import").Where("batch_id", batchId).UpdateAsync(new Dictionary<string, object?> { ["draft_json"] = draft.ToJsonString() }, cancellationToken: ct);
            return Results.NoContent();
        });
        g.MapPost("/batches/{batchId:long}/retry", (long batchId, IDb db, ControlStore control, CancellationToken ct) => RetryAsync(batchId, db, control, ct));
        g.MapPost("/batches/{batchId:long}/cancel", async (long batchId, IDb db, CancellationToken ct) =>
        {
            var b = await MenuStore.BatchAsync(db, batchId, ct);
            if (b is null) return NotFound();
            if ((string)b["status"]! == "imported") return Fail(409, "already_imported", "This import was already saved.", "تم حفظ هذا الاستيراد من قبل.");
            await using var c = await db.OpenAsync(ct);
            await db.Query(c).Query("core.menu_import").Where("batch_id", batchId).UpdateAsync(new Dictionary<string, object?> { ["status"] = "cancelled" }, cancellationToken: ct);
            return Results.NoContent();
        });
        g.MapPost("/batches/{batchId:long}/confirm", async (long batchId, JsonObject body, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) =>
        {
            var r = await MenuCommit.RunAsync(db, n, batchId, body, u.Username, ct);
            return Results.Json(r.Body, statusCode: r.Status);
        });
        g.MapGet("/uploads/{uploadId:long}/file", (long uploadId, IDb db, CancellationToken ct) => FileAsync(uploadId, db, ct));
    }

    internal static IResult Fail(int status, string code, string en, string ar) => Results.Json(new { code, message = en, messageEn = en, messageAr = ar }, statusCode: status);
    private static IResult NotFound() => Fail(404, "not_found", "That import does not exist.", "هذا الاستيراد غير موجود.");

    private static async Task<IResult> ConfigAsync(IDb db, ControlStore control, CancellationToken ct)
    {
        var tenant = TenantContext.Current;
        var used = await MenuStore.UsedAsync(db, ct);
        if (tenant is null)
            return Results.Ok(new { aiEnabled = false, reason = "single_business", maxUploads = 0, used, remaining = 0, formats = Array.Empty<string>(), maxFileMb = 0, maxPdfPages = 0, budgetBlocked = false, requireReview = true });
        var e = await AiMenuSettings.EffectiveAsync(control, tenant.Id, used, ct);
        return Results.Ok(new
        {
            aiEnabled = e.Enabled, reason = e.Reason, reasonText = e.Enabled ? null : MenuWorker.ReasonText(e.Reason),
            maxUploads = e.MaxUploads, used, remaining = Math.Max(0, e.MaxUploads - used), formats = e.Config.Formats,
            maxFileMb = e.Config.MaxFileMb, maxPdfPages = e.Config.MaxPdfPages, budgetBlocked = e.BudgetBlocked, budgetWarn = e.Warn,
            requireReview = true, autoProcess = e.Config.AutoProcess,
        });
    }

    /// <summary>Stores the files, then queues them for reading. Shared with Ayn's "upload on behalf".</summary>
    public static async Task<IResult> UploadAsync(UploadBody b, IDb db, INumberSeries numbers, ControlStore control, string who, ICurrentUser? user, bool byAdmin, CancellationToken ct)
    {
        var tenant = TenantContext.Current;
        if (tenant is null) return Fail(409, "single_business", "AI menu reading needs the platform (multi-business) mode.", "قراءة القوائم بالذكاء الاصطناعي تتطلب وضع المنصة.");
        var importType = b.ImportType is "service" ? "service" : b.ImportType is "product" ? "product" : null;
        if (importType is null) return Fail(422, "import_type_required", "Choose products or services.", "اختر منتجات أو خدمات.");
        var method = b.Method is "image" or "pdf" or "camera" ? b.Method : null;
        if (method is null) return Fail(422, "method_required", "Choose photo, PDF or camera.", "اختر صورة أو PDF أو الكاميرا.");
        var branch = await BranchAsync(db, b.BranchId, user, ct);
        if (branch.Error is not null) return branch.Error;
        var files = b.Files ?? [];
        if (files.Count == 0) return Fail(422, "no_files", "Add at least one file.", "أضف ملفًا واحدًا على الأقل.");

        var used = await MenuStore.UsedAsync(db, ct);
        var eff = await AiMenuSettings.EffectiveAsync(control, tenant.Id, used, ct);
        if (!eff.Enabled) return Fail(409, "ai_off", MenuWorker.ReasonText(eff.Reason) + " Excel and manual entry still work.", "قراءة القوائم بالذكاء الاصطناعي غير متاحة. ما زال بإمكانك استخدام Excel أو الإدخال اليدوي.");
        if (used + files.Count > eff.MaxUploads)
            return Fail(409, "allowance_used", $"{used} of {eff.MaxUploads} files are used; {Math.Max(0, eff.MaxUploads - used)} left. Remove some files, or use Excel or manual entry.",
                $"تم استخدام {used} من {eff.MaxUploads} ملفًا؛ المتبقي {Math.Max(0, eff.MaxUploads - used)}. استخدم Excel أو الإدخال اليدوي.");

        var checkedFiles = new List<(string Name, byte[] Bytes, MenuExtractor.FileCheck Check)>();
        var hashes = new HashSet<string>();
        foreach (var f in files)
        {
            byte[] bytes;
            try { bytes = Convert.FromBase64String(f.DataBase64 ?? ""); } catch (FormatException) { return Fail(422, "bad_file", $"\"{MenuExtractor.SafeName(f.Name)}\" could not be read.", $"تعذرت قراءة \"{MenuExtractor.SafeName(f.Name)}\"."); }
            var chk = MenuExtractor.Check(bytes, f.Name, eff.Config);
            if (!chk.Ok) return Fail(422, chk.Code!, $"\"{MenuExtractor.SafeName(f.Name)}\": {chk.En}", $"\"{MenuExtractor.SafeName(f.Name)}\": {chk.Ar}");
            /* The same file twice in one upload is read once. */
            if (!hashes.Add(Convert.ToHexString(SHA256.HashData(bytes)))) continue;
            checkedFiles.Add((MenuExtractor.SafeName(f.Name), bytes, chk));
        }

        var now = DateTime.UtcNow;
        var queued = new List<long>();
        var outcome = await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            /* Serialises uploads for this business, so two at once cannot both take the last allowance. */
            await numbers.NextAsync(conn, tx, "menu_allowance_lock");
            var usedNow = await q.Query("core.menu_upload").Where("counts_to_allowance", true).WhereNot("processing_status", "rejected").CountAsync<int>(transaction: tx);
            if (usedNow + checkedFiles.Count > eff.MaxUploads) return -1L;
            var batchId = await numbers.NextAsync(conn, tx, "menu_import");
            await q.Query("core.menu_import").InsertAsync(new Dictionary<string, object?>
            {
                ["batch_id"] = batchId, ["branch_id"] = branch.Id, ["import_type"] = importType, ["method"] = method, ["status"] = "processing",
                ["created_by"] = who, ["created_by_admin"] = byAdmin, ["created_at_utc"] = now,
            }, tx);
            var no = 0;
            foreach (var (name, bytes, chk) in checkedFiles)
            {
                var uploadId = await numbers.NextAsync(conn, tx, "menu_upload");
                await q.Query("core.menu_upload").InsertAsync(new Dictionary<string, object?>
                {
                    ["upload_id"] = uploadId, ["batch_id"] = batchId, ["file_no"] = ++no, ["branch_id"] = branch.Id, ["file_id"] = Guid.NewGuid().ToString("N"),
                    ["file_name"] = name, ["file_type"] = chk.MediaType, ["file_size"] = bytes.LongLength, ["page_count"] = chk.Pages,
                    ["import_type"] = importType, ["upload_method"] = method, ["counts_to_allowance"] = true, ["uploaded_by"] = who,
                    ["uploaded_at_utc"] = now, ["processing_status"] = eff.Config.AutoProcess ? "queued" : "waiting", ["stage"] = eff.Config.AutoProcess ? "queued" : "uploaded",
                }, tx);
                await q.Query("core.menu_upload_file").InsertAsync(new Dictionary<string, object?> { ["upload_id"] = uploadId, ["content"] = bytes }, tx);
                queued.Add(uploadId);
            }
            return batchId;
        }, ct);
        if (outcome < 0) return Fail(409, "allowance_used", "The upload allowance was used up a moment ago.", "تم استهلاك الحد المسموح للتو.");
        if (eff.Config.AutoProcess) await QueueAsync(control, tenant.Id, queued, ct);
        return await BatchAsync(outcome, db, ct);
    }

    public static async Task QueueAsync(ControlStore control, long tenantId, IEnumerable<long> uploadIds, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        foreach (var id in uploadIds)
            await control.Query(c).Query("control.menu_job").InsertAsync(new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["upload_id"] = id, ["status"] = "queued", ["attempts"] = 0, ["next_at_utc"] = DateTime.UtcNow, ["created_at_utc"] = DateTime.UtcNow,
            }, cancellationToken: ct);
        MenuWorker.Nudge();
    }

    /// <summary>Excel or manual rows: the same review and save path as AI, without the allowance or the AI switch.</summary>
    public static async Task<IResult> RowsAsync(RowsBody b, IDb db, INumberSeries numbers, string who, ICurrentUser? user, bool byAdmin, CancellationToken ct)
    {
        var importType = b.ImportType is "service" ? "service" : "product";
        var method = b.Method is "excel" or "manual" ? b.Method : null;
        if (method is null) return Fail(422, "method_required", "Choose Excel or manual.", "اختر Excel أو الإدخال اليدوي.");
        var branch = await BranchAsync(db, b.BranchId, user, ct);
        if (branch.Error is not null) return branch.Error;
        var doc = b.Document ?? new JsonObject();
        var items = doc["items"] as JsonArray ?? [];
        if (items.Count > 2000) return Fail(422, "too_many_rows", "Up to 2,000 rows at a time.", "حتى 2000 صف في المرة.");
        var now = DateTime.UtcNow;
        var batchId = await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            var id = await numbers.NextAsync(conn, tx, "menu_import");
            var uploadId = await numbers.NextAsync(conn, tx, "menu_upload");
            /* Give every row and category a key, so corrections can point at them. */
            var n = 0;
            foreach (var c in (doc["categories"] as JsonArray ?? []).OfType<JsonObject>()) if (MenuExtractor.S(c, "key").Length == 0) c["key"] = $"c{uploadId}_{++n}";
            n = 0;
            foreach (var it in items.OfType<JsonObject>())
            {
                if (MenuExtractor.S(it, "key").Length == 0) it["key"] = $"i{uploadId}_{++n}";
                if (MenuExtractor.S(it, "kind") is not ("product" or "service")) it["kind"] = importType;
                it["source"] = method; it["uploadId"] = uploadId.ToString();
                it["variants"] ??= new JsonArray();
                MenuExtractor.Validate(it);
            }
            doc["schemaVersion"] = AiMenuSettings.SchemaVersion;
            await q.Query("core.menu_import").InsertAsync(new Dictionary<string, object?>
            {
                ["batch_id"] = id, ["branch_id"] = branch.Id, ["import_type"] = importType, ["method"] = method, ["status"] = "review",
                ["created_by"] = who, ["created_by_admin"] = byAdmin, ["created_at_utc"] = now,
            }, tx);
            var list = items.OfType<JsonObject>().ToList();
            await q.Query("core.menu_upload").InsertAsync(new Dictionary<string, object?>
            {
                ["upload_id"] = uploadId, ["batch_id"] = id, ["file_no"] = 1, ["branch_id"] = branch.Id, ["file_id"] = Guid.NewGuid().ToString("N"),
                ["file_name"] = MenuExtractor.SafeName(b.FileName ?? (method == "manual" ? "manual entry" : "menu.xlsx")),
                ["file_type"] = method == "manual" ? "manual" : "spreadsheet", ["file_size"] = 0, ["page_count"] = 0, ["import_type"] = importType,
                ["upload_method"] = method, ["counts_to_allowance"] = false, ["uploaded_by"] = who, ["uploaded_at_utc"] = now,
                ["processing_status"] = "ready", ["stage"] = "ready", ["processing_completed_at_utc"] = now,
                ["extraction_json"] = doc.ToJsonString(), ["extracted_category_count"] = (doc["categories"] as JsonArray)?.Count ?? 0,
                ["extracted_item_count"] = list.Count, ["extracted_variant_count"] = list.Sum(i => (i["variants"] as JsonArray)?.Count ?? 0),
                ["successful_item_count"] = list.Count(i => (string?)i["status"] == "ok"), ["failed_item_count"] = list.Count(i => (string?)i["status"] == "failed"),
                ["extraction_schema_version"] = AiMenuSettings.SchemaVersion,
            }, tx);
            return id;
        }, ct);
        return await BatchAsync(batchId, db, ct);
    }

    public static async Task<IResult> BatchAsync(long batchId, IDb db, CancellationToken ct)
    {
        var b = await MenuStore.BatchAsync(db, batchId, ct);
        if (b is null) return NotFound();
        var ups = await MenuStore.BatchUploadsAsync(db, batchId, ct);
        return Results.Ok(new
        {
            batchId = batchId.ToString(), branchId = b["branch_id"] is null ? null : Convert.ToInt64(b["branch_id"]).ToString(), importType = b["import_type"],
            method = b["method"], status = b["status"], createdBy = b["created_by"], createdByAdmin = b["created_by_admin"], createdAtUtc = b["created_at_utc"],
            approvedBy = b["approved_by"], importedAtUtc = b["imported_at_utc"],
            uploads = ups.Select(MenuStore.Summary),
            document = MenuStore.Merge(ups.Where(u => (string)u["processing_status"]! == "ready")),
            draft = b["draft_json"] is string d ? JsonNode.Parse(d) : null,
            result = b["result_json"] is string r ? JsonNode.Parse(r) : null,
        });
    }

    private static async Task<object> HistoryAsync(IDb db, CancellationToken ct)
    {
        try
        {
            await using var c = await db.OpenAsync(ct);
            var batches = (await db.Query(c).Query("core.menu_import").OrderByDesc("batch_id").Limit(100).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var ids = batches.Select(x => x["batch_id"]).ToArray();
            var ups = ids.Length == 0 ? [] : (await db.Query(c).Query("core.menu_upload").WhereIn("batch_id", ids)
                .Select("batch_id", "file_name", "extracted_item_count", "processing_status").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            return batches.Select(x =>
            {
                var mine = ups.Where(u => Convert.ToInt64(u["batch_id"]) == Convert.ToInt64(x["batch_id"])).ToList();
                return new
                {
                    batchId = Convert.ToInt64(x["batch_id"]).ToString(), branchId = x["branch_id"] is null ? null : Convert.ToInt64(x["branch_id"]).ToString(),
                    importType = x["import_type"], method = x["method"], status = x["status"], createdBy = x["created_by"], createdAtUtc = x["created_at_utc"],
                    importedAtUtc = x["imported_at_utc"], files = mine.Select(u => u["file_name"]), items = mine.Sum(u => Convert.ToInt32(u["extracted_item_count"])),
                    result = x["result_json"] is string r ? JsonNode.Parse(r) : null,
                };
            }).ToList();
        }
        catch (Exception) { return Array.Empty<object>(); }
    }

    private static async Task<IResult> RetryAsync(long batchId, IDb db, ControlStore control, CancellationToken ct)
    {
        var tenant = TenantContext.Current;
        var b = await MenuStore.BatchAsync(db, batchId, ct);
        if (b is null || tenant is null) return NotFound();
        if ((string)b["status"]! is "imported" or "cancelled") return Fail(409, "closed", "This import is closed.", "هذا الاستيراد مغلق.");
        var eff = await AiMenuSettings.EffectiveAsync(control, tenant.Id, 0, ct);
        if (!eff.Enabled) return Fail(409, "ai_off", MenuWorker.ReasonText(eff.Reason), "قراءة القوائم بالذكاء الاصطناعي غير متاحة.");
        var again = (await MenuStore.BatchUploadsAsync(db, batchId, ct)).Where(u => (string)u["processing_status"]! is "failed" or "blocked" or "waiting")
            .Select(u => Convert.ToInt64(u["upload_id"])).ToList();
        if (again.Count == 0) return Fail(409, "nothing_to_retry", "Every file was read.", "تمت قراءة جميع الملفات.");
        /* A retry is free for the allowance: the file was already counted. Cost is counted again (it is a new call). */
        foreach (var id in again) await MenuStore.MarkAsync(db, id, "queued", "queued", null, ct);
        await using (var c = await db.OpenAsync(ct))
            await db.Query(c).Query("core.menu_import").Where("batch_id", batchId).UpdateAsync(new Dictionary<string, object?> { ["status"] = "processing" }, cancellationToken: ct);
        await QueueAsync(control, tenant.Id, again, ct);
        return await BatchAsync(batchId, db, ct);
    }

    private static async Task<IResult> FileAsync(long uploadId, IDb db, CancellationToken ct)
    {
        var u = await MenuStore.UploadAsync(db, uploadId, ct);
        var bytes = u is null ? null : await MenuStore.FileAsync(db, uploadId, ct);
        if (u is null || bytes is null) return Fail(404, "not_found", "The file is no longer stored.", "الملف لم يعد محفوظًا.");
        var type = (string)u["file_type"]!;
        return Results.File(bytes, type is "application/pdf" or "image/jpeg" or "image/png" or "image/webp" ? type : "application/octet-stream", (string)u["file_name"]!);
    }

    private sealed record BranchPick(long? Id, IResult? Error);

    /// <summary>The branch must exist in this business and be one the user may work in. One branch: picked for them.</summary>
    private static async Task<BranchPick> BranchAsync(IDb db, string? branchId, ICurrentUser? user, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var ids = (await db.Query(c).Query("core.branch").Select("branch_id").GetAsync<long>(cancellationToken: ct)).ToList();
        if (string.IsNullOrWhiteSpace(branchId))
            return ids.Count == 1 ? new(ids[0], null) : new(null, Fail(422, "branch_required", "Choose the branch.", "اختر الفرع."));
        if (!long.TryParse(branchId, out var id) || !ids.Contains(id)) return new(null, Fail(422, "bad_branch", "That branch does not exist.", "هذا الفرع غير موجود."));
        if (user is not null && !user.CanSeeBranch(branchId)) return new(null, Fail(403, "branch_forbidden", "You cannot work in that branch.", "لا يمكنك العمل في هذا الفرع."));
        return new(id, null);
    }
}
