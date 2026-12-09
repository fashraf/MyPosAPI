using System.Text.Json.Nodes;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

/// <summary>Reads and writes the import tables in the current client's database (TenantContext decides which).</summary>
public static class MenuStore
{
    public static async Task<IDictionary<string, object?>?> UploadAsync(IDb db, long uploadId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await db.Query(c).Query("core.menu_upload").Where("upload_id", uploadId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
    }

    public static async Task<IDictionary<string, object?>?> BatchAsync(IDb db, long batchId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await db.Query(c).Query("core.menu_import").Where("batch_id", batchId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
    }

    public static async Task<List<IDictionary<string, object?>>> BatchUploadsAsync(IDb db, long batchId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await db.Query(c).Query("core.menu_upload").Where("batch_id", batchId).OrderBy("file_no").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
    }

    public static async Task<byte[]?> FileAsync(IDb db, long uploadId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await db.Query(c).Query("core.menu_upload_file").Where("upload_id", uploadId).Select("content").FirstOrDefaultAsync<byte[]?>(cancellationToken: ct);
    }

    /// <summary>Files read by AI that count toward the allowance (Excel and manual rows never count).</summary>
    public static async Task<int> UsedAsync(IDb db, CancellationToken ct)
    {
        try
        {
            await using var c = await db.OpenAsync(ct);
            return await db.Query(c).Query("core.menu_upload").Where("counts_to_allowance", true).WhereNot("processing_status", "rejected").CountAsync<int>(cancellationToken: ct);
        }
        catch (Exception) { return 0; }   // tables not migrated yet on this client
    }

    private static async Task SetAsync(IDb db, long uploadId, Dictionary<string, object?> values, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await db.Query(c).Query("core.menu_upload").Where("upload_id", uploadId).UpdateAsync(values, cancellationToken: ct);
    }

    public static Task MarkAsync(IDb db, long uploadId, string status, string stage, string? error, CancellationToken ct) =>
        SetAsync(db, uploadId, new() { ["processing_status"] = status, ["stage"] = stage, ["processing_error"] = error is { Length: > 2000 } ? error[..2000] : error }, ct);

    public static Task StageAsync(IDb db, long uploadId, string stage, CancellationToken ct) => SetAsync(db, uploadId, new() { ["stage"] = stage }, ct);

    public static Task StartAsync(IDb db, long uploadId, string model, int attempts, CancellationToken ct) => SetAsync(db, uploadId, new()
    {
        ["processing_status"] = "processing", ["stage"] = "reading", ["processing_started_at_utc"] = DateTime.UtcNow, ["claude_model"] = model,
        ["attempts"] = attempts, ["processing_error"] = null, ["prompt_version"] = AiMenuSettings.PromptVersion, ["extraction_schema_version"] = AiMenuSettings.SchemaVersion,
    }, ct);

    /// <summary>Adds this call's tokens and cost to the upload (a retried file adds up every attempt).</summary>
    public static async Task UsageAsync(IDb db, long uploadId, Extraction r, decimal cost, CancellationToken ct)
    {
        var row = await UploadAsync(db, uploadId, ct);
        if (row is null) return;
        long L(string k) => Convert.ToInt64(row[k] ?? 0);
        await SetAsync(db, uploadId, new()
        {
            ["input_tokens"] = L("input_tokens") + r.InputTokens, ["output_tokens"] = L("output_tokens") + r.OutputTokens,
            ["cache_read_tokens"] = L("cache_read_tokens") + r.CacheRead, ["cache_creation_tokens"] = L("cache_creation_tokens") + r.CacheWrite,
            ["estimated_cost_usd"] = Convert.ToDecimal(row["estimated_cost_usd"] ?? 0m) + cost, ["duration_ms"] = L("duration_ms") + r.Ms,
            ["request_id"] = r.RequestId ?? row["request_id"],
        }, ct);
    }

    public static async Task ReadyAsync(IDb db, long uploadId, JsonObject doc, JsonObject raw, CancellationToken ct)
    {
        var items = ((JsonArray)doc["items"]!).OfType<JsonObject>().ToList();
        var confs = items.Select(i => i["confidence"]?["overall"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : (double?)null).Where(d => d is not null).Select(d => d!.Value).ToList();
        var errors = items.Where(i => ((JsonArray?)i["missing"])?.Count > 0)
            .Select(i => $"{MenuExtractor.S(i, "nameEn")} {MenuExtractor.S(i, "nameAr")}".Trim() + ": missing " + string.Join(", ", ((JsonArray)i["missing"]!).Select(x => x!.ToString()))).ToList();
        await SetAsync(db, uploadId, new()
        {
            ["processing_status"] = "ready", ["stage"] = "ready", ["processing_completed_at_utc"] = DateTime.UtcNow, ["processing_error"] = null,
            ["extraction_json"] = doc.ToJsonString(), ["raw_response_json"] = raw.ToJsonString(),
            ["extracted_category_count"] = ((JsonArray)doc["categories"]!).Count, ["extracted_item_count"] = items.Count,
            ["extracted_variant_count"] = items.Sum(i => ((JsonArray?)i["variants"])?.Count ?? 0),
            ["successful_item_count"] = items.Count(i => (string?)i["status"] == "ok"), ["failed_item_count"] = items.Count(i => (string?)i["status"] == "failed"),
            ["extraction_confidence"] = confs.Count == 0 ? null : (decimal)Math.Round(confs.Average(), 4),
            ["validation_errors"] = errors.Count == 0 ? null : string.Join("\n", errors.Take(200)),
        }, ct);
    }

    /// <summary>The batch moves to review once every file is done (read, failed or blocked).</summary>
    public static async Task RefreshBatchAsync(IDb db, long batchId, CancellationToken ct)
    {
        var ups = await BatchUploadsAsync(db, batchId, ct);
        var batch = await BatchAsync(db, batchId, ct);
        if (batch is null || (string)batch["status"]! is "imported" or "cancelled") return;
        var states = ups.Select(u => (string)u["processing_status"]!).ToList();
        var status = states.Any(s => s is "queued" or "processing") ? "processing"
            : states.Any(s => s == "ready") ? "review"
            : states.All(s => s == "blocked") ? "blocked" : "failed";
        await using var c = await db.OpenAsync(ct);
        await db.Query(c).Query("core.menu_import").Where("batch_id", batchId).UpdateAsync(new Dictionary<string, object?> { ["status"] = status }, cancellationToken: ct);
    }

    /// <summary>
    /// The batch's AI result as one document: every read file's categories (same name = one category) and items.
    /// Each file's own output stays unchanged in its row.
    /// </summary>
    public static JsonObject Merge(IEnumerable<IDictionary<string, object?>> uploads)
    {
        var cats = new JsonArray(); var items = new JsonArray(); var langs = new HashSet<string>(); var notes = new List<string>();
        var byName = new Dictionary<string, string>();
        string currency = "SAR";
        foreach (var u in uploads)
        {
            if (u["extraction_json"] is not string s || JsonNode.Parse(s) is not JsonObject doc) continue;
            currency = MenuExtractor.S(doc, "currency") is { Length: > 0 } cu ? cu : currency;
            foreach (var l in doc["languages"] as JsonArray ?? []) langs.Add(l!.ToString());
            if (MenuExtractor.S(doc, "notes") is { Length: > 0 } n) notes.Add(n);
            var remap = new Dictionary<string, string>();
            foreach (var c in (doc["categories"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var k = MenuText.Norm(MenuExtractor.S(c, "nameEn") is { Length: > 0 } en ? en : MenuExtractor.S(c, "nameAr"));
                if (byName.TryGetValue(k, out var existing)) { remap[(string)c["key"]!] = existing; continue; }
                byName[k] = (string)c["key"]!;
                cats.Add(c.DeepClone());
            }
            foreach (var it in (doc["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var copy = (JsonObject)it.DeepClone();
                copy["uploadId"] = Convert.ToInt64(u["upload_id"]).ToString();
                if (copy["categoryKey"] is JsonValue ck && remap.TryGetValue(ck.ToString(), out var to)) copy["categoryKey"] = to;
                items.Add(copy);
            }
        }
        return new JsonObject
        {
            ["schemaVersion"] = AiMenuSettings.SchemaVersion, ["currency"] = currency, ["notes"] = string.Join(" ", notes),
            ["languages"] = new JsonArray(langs.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()), ["categories"] = cats, ["items"] = items,
        };
    }

    /// <summary>The fields Ayn's upload table and POSMAIN's history show.</summary>
    public static object Summary(IDictionary<string, object?> u) => new
    {
        uploadId = Convert.ToInt64(u["upload_id"]).ToString(), batchId = Convert.ToInt64(u["batch_id"]).ToString(), fileNo = u["file_no"],
        branchId = u["branch_id"] is null ? null : Convert.ToInt64(u["branch_id"]).ToString(), fileId = u["file_id"], fileName = u["file_name"],
        fileType = u["file_type"], fileSize = u["file_size"], pages = u["page_count"], importType = u["import_type"], method = u["upload_method"],
        countsToAllowance = u["counts_to_allowance"], uploadedBy = u["uploaded_by"], uploadedAtUtc = u["uploaded_at_utc"],
        startedAtUtc = u["processing_started_at_utc"], completedAtUtc = u["processing_completed_at_utc"], status = u["processing_status"], stage = u["stage"],
        attempts = u["attempts"], model = u["claude_model"], inputTokens = u["input_tokens"], outputTokens = u["output_tokens"],
        cacheReadTokens = u["cache_read_tokens"], cacheCreationTokens = u["cache_creation_tokens"], estimatedCostUsd = u["estimated_cost_usd"],
        actualCostUsd = u["actual_cost_usd"], durationMs = u["duration_ms"], categories = u["extracted_category_count"], items = u["extracted_item_count"],
        variants = u["extracted_variant_count"], successful = u["successful_item_count"], failed = u["failed_item_count"],
        corrected = u["manually_corrected_count"], confidence = u["extraction_confidence"], validationErrors = u["validation_errors"],
        error = u["processing_error"], approvedBy = u["approved_by"], approvedAtUtc = u["approved_at_utc"], importedAtUtc = u["imported_at_utc"],
        promptVersion = u["prompt_version"], schemaVersion = u["extraction_schema_version"], requestId = u["request_id"], fileDeleted = u["file_deleted"],
    };
}
