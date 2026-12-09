using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Features.Catalog;
using PosApi.Features.Notifications;
using PosApi.Observability;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

public sealed record ClientAiBody(bool? Enabled, int? MaxUploads, decimal? MonthlyBudgetUsd, bool? BudgetOverride);
public sealed record DeleteOtpBody(string? BranchId);
public sealed record DeleteMenuBody(string? BranchId, string? Otp, string? Reason, string? RequestId);
public sealed record ActualCostBody(decimal? ActualCostUsd);

/// <summary>
/// Ayn → AI Menu Import: platform settings and pricing, the dashboard (cards and the upload table across clients),
/// one upload's full record, each client's settings and imports (upload or add on their behalf), and menu deletion
/// (OTP by email, refused while kitchen orders are open, archived not erased, written to the audit log).
/// </summary>
public static class AynMenuEndpoints
{
    public static void MapAynMenuImport(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa/ai-menu").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));

        g.MapGet("/config", async (ControlStore control, CancellationToken ct) => Results.Ok(await ConfigViewAsync(control, ct)));
        g.MapPut("/config", async (JsonObject body, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            var current = AiMenuSettings.ToJson(await AiMenuSettings.ConfigAsync(control, ct));
            foreach (var (k, v) in body) current[k] = v?.DeepClone();
            AiMenuConfig next;
            try { next = current.Deserialize<AiMenuConfig>(AiMenuSettings.Json)!; }
            catch (JsonException) { return Fail(422, "validation_failed", "One of the values is not valid."); }
            var bad = Check(next);
            if (bad is not null) return Fail(422, "validation_failed", bad);
            next = next with { RequireReview = true };
            await Settings.PlatformSettings.SetAsync(control, AiMenuSettings.ConfigKey, JsonSerializer.Serialize(next, AiMenuSettings.Json), u.Username, ct);
            await control.LogAsync(null, "ai_menu_config", JsonSerializer.Serialize(body, AiMenuSettings.Json), u.Username, ct);
            return Results.Ok(await ConfigViewAsync(control, ct));
        });
        g.MapPut("/pricing", async (Dictionary<string, ModelPrice> body, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            foreach (var (k, p) in body)
                if (!k.StartsWith("claude-", StringComparison.Ordinal) || k.Length > 80 || p.In < 0 || p.Out < 0 || p.CacheRead < 0 || p.CacheWrite < 0 || p.In > 1000 || p.Out > 1000)
                    return Fail(422, "validation_failed", $"Check the prices for {k}: numbers from 0 to 1000 dollars per million tokens.");
            await Settings.PlatformSettings.SetAsync(control, AiMenuSettings.PricingKey, JsonSerializer.Serialize(body, AiMenuSettings.Json), u.Username, ct);
            await control.LogAsync(null, "ai_pricing", JsonSerializer.Serialize(body, AiMenuSettings.Json), u.Username, ct);
            return Results.Ok(await ConfigViewAsync(control, ct));
        });

        g.MapGet("/stats", StatsAsync);
        g.MapGet("/uploads", UploadsAsync);
        g.MapGet("/clients/{clientId:long}/uploads/{uploadId:long}", DetailAsync);
        g.MapGet("/clients/{clientId:long}/uploads/{uploadId:long}/file", (long clientId, long uploadId, ControlStore control, IDb db, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, async _ =>
            {
                var u = await MenuStore.UploadAsync(db, uploadId, ct);
                var bytes = u is null ? null : await MenuStore.FileAsync(db, uploadId, ct);
                if (u is null || bytes is null) return Fail(404, "not_found", "The file is no longer stored.");
                return Results.File(bytes, (string)u["file_type"]! is "application/pdf" or "image/jpeg" or "image/png" or "image/webp" ? (string)u["file_type"]! : "application/octet-stream", (string)u["file_name"]!);
            }));
        g.MapPut("/clients/{clientId:long}/uploads/{uploadId:long}/actual-cost", (long clientId, long uploadId, ActualCostBody b, ControlStore control, IDb db, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, async _ =>
            {
                if (b.ActualCostUsd is < 0 or > 10000) return Fail(422, "validation_failed", "Enter the billed cost in dollars.");
                await using (var c = await db.OpenAsync(ct))
                    await db.Query(c).Query("core.menu_upload").Where("upload_id", uploadId).UpdateAsync(new Dictionary<string, object?> { ["actual_cost_usd"] = b.ActualCostUsd }, cancellationToken: ct);
                await using (var cc = await control.OpenAsync(ct))
                    await control.Query(cc).Query("control.ai_usage").Where("tenant_id", clientId).Where("upload_id", uploadId).Where("status", "settled")
                        .UpdateAsync(new Dictionary<string, object?> { ["actual_usd"] = b.ActualCostUsd }, cancellationToken: ct);
                await control.LogAsync(clientId, "ai_actual_cost", $"upload {uploadId}: {b.ActualCostUsd}", u.Username, ct);
                return Results.NoContent();
            }));

        g.MapGet("/clients/{clientId:long}", ClientAsync);
        g.MapPut("/clients/{clientId:long}", async (long clientId, ClientAiBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (b.MaxUploads is < 0 or > 1000) return Fail(422, "validation_failed", "Allowed files: 0 to 1000.");
            if (b.MonthlyBudgetUsd is < 0 or > 100000) return Fail(422, "validation_failed", "Monthly budget: 0 to 100,000 dollars.");
            var before = await AiMenuSettings.ClientAsync(control, clientId, ct);
            await AiMenuSettings.SaveClientAsync(control, clientId, b.Enabled, b.MaxUploads, b.MonthlyBudgetUsd, b.BudgetOverride ?? false, u.Username, ct);
            await AuditAsync(control, clientId, "ai_menu_client", u.Username, JsonSerializer.Serialize(before, AiMenuSettings.Json), JsonSerializer.Serialize(b, AiMenuSettings.Json), null, "ok", null, ct);
            return Results.NoContent();
        });
        g.MapPost("/clients/{clientId:long}/uploads", (long clientId, UploadBody b, ControlStore control, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, _ => MenuImportEndpoints.UploadAsync(b, db, n, control, "Ayn: " + u.Username, null, true, ct)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(160L * 1024 * 1024));
        g.MapPost("/clients/{clientId:long}/batches", (long clientId, RowsBody b, ControlStore control, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, _ => MenuImportEndpoints.RowsAsync(b, db, n, "Ayn: " + u.Username, null, true, ct)));
        g.MapGet("/clients/{clientId:long}/batches/{batchId:long}", (long clientId, long batchId, ControlStore control, IDb db, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, _ => MenuImportEndpoints.BatchAsync(batchId, db, ct)));
        g.MapPost("/clients/{clientId:long}/batches/{batchId:long}/confirm", (long clientId, long batchId, JsonObject body, ControlStore control, IDb db, INumberSeries n, ICurrentUser u, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, async _ =>
            {
                var r = await MenuCommit.RunAsync(db, n, batchId, body, "Ayn: " + u.Username, ct);
                if (r.Status == 200) await control.LogAsync(clientId, "ai_menu_import", $"batch {batchId} imported on behalf of the client", u.Username, ct);
                return Results.Json(r.Body, statusCode: r.Status);
            }));
        g.MapPost("/clients/{clientId:long}/batches/{batchId:long}/retry", (long clientId, long batchId, ControlStore control, IDb db, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, async cl =>
            {
                var again = (await MenuStore.BatchUploadsAsync(db, batchId, ct)).Where(x => (string)x["processing_status"]! is "failed" or "blocked" or "waiting").Select(x => Convert.ToInt64(x["upload_id"])).ToList();
                if (again.Count == 0) return Fail(409, "nothing_to_retry", "Every file was read.");
                foreach (var id in again) await MenuStore.MarkAsync(db, id, "queued", "queued", null, ct);
                await MenuImportEndpoints.QueueAsync(control, cl.Id, again, ct);
                return await MenuImportEndpoints.BatchAsync(batchId, db, ct);
            }));
        g.MapPost("/clients/{clientId:long}/uploads/{uploadId:long}/rerun", RerunAsync);

        g.MapPost("/clients/{clientId:long}/menu/delete/otp", DeleteOtpAsync);
        g.MapPost("/clients/{clientId:long}/menu/delete", DeleteMenuAsync);
        g.MapGet("/clients/{clientId:long}/menu/summary", (long clientId, string? branchId, ControlStore control, IDb db, CancellationToken ct) =>
            InClientAsync(control, clientId, ct, async _ =>
            {
                var scope = ParseBranch(branchId);
                var counts = await CountMenuAsync(db, scope, ct);
                var open = await OpenOrdersAsync(db, null, null, scope, ct);
                return Results.Ok(new { categories = counts.Categories, items = counts.Items, variants = counts.Variants, openOrders = open });
            }));
    }

    private static IResult Fail(int status, string code, string en) => Results.Json(new { code, message = en, messageEn = en }, statusCode: status);

    private static async Task<IResult> InClientAsync(ControlStore control, long clientId, CancellationToken ct, Func<ObservabilityEndpoints.ClientRef, Task<IResult>> work)
    {
        var client = (await ObservabilityEndpoints.ClientsAsync(control, clientId, ct)).FirstOrDefault();
        if (client is null) return Fail(404, "not_found", "That client does not exist or is not set up yet.");
        TenantContext.Current = client.Tenant;
        try { return await work(client); }
        finally { TenantContext.Current = null; }
    }

    private static string? Check(AiMenuConfig c)
    {
        if (c.MaxUploads is < 0 or > 1000) return "Allowed files per client: 0 to 1000.";
        if (c.MaxFileMb is < 1 or > 32) return "Largest file: 1 to 32 MB (the AI service accepts up to 32 MB).";
        if (c.MaxPdfPages is < 1 or > 100) return "PDF pages: 1 to 100.";
        if (c.Formats.Count == 0 || c.Formats.Any(f => f is not ("jpg" or "jpeg" or "png" or "webp" or "pdf"))) return "Formats: choose from JPG, PNG, WEBP and PDF.";
        if (c.MonthlyBudgetUsd < 0 || c.ClientMonthlyBudgetUsd < 0) return "Budgets cannot be negative.";
        if (c.WarnPct is < 1 or > 100) return "Warning threshold: 1 to 100 %.";
        if (c.Rules.Length > 4000) return "Extra rules: up to 4,000 characters.";
        if (c.RetentionDays is < 7 or > 3650) return "Keep files: 7 to 3650 days.";
        return null;
    }

    private static async Task<object> ConfigViewAsync(ControlStore control, CancellationToken ct)
    {
        var cfg = await AiMenuSettings.ConfigAsync(control, ct);
        var (_, global) = await AiMenuSettings.SpentAsync(control, 0, DateTime.UtcNow, ct);
        return new
        {
            config = cfg, pricing = await AiMenuSettings.PricingAsync(control, ct), defaultPricing = AiMenuSettings.DefaultPricing,
            keySet = await MenuImport.KeyAsync(control, ct) is not null, model = await Settings.PlatformSettings.GetAsync(control, MenuImport.ModelSetting, ct) ?? MenuImport.DefaultModel,
            monthSpentUsd = global, promptVersion = AiMenuSettings.PromptVersion, schemaVersion = AiMenuSettings.SchemaVersion,
        };
    }

    /* ------------------------------------------------------------------ dashboard */

    private static async Task<IResult> StatsAsync(ControlStore control, IDb db, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var clients = await ObservabilityEndpoints.ClientsAsync(control, null, ct);
        var cfg = await AiMenuSettings.ConfigAsync(control, ct);
        await using var cc = await control.OpenAsync(ct);
        var settings = (await control.Query(cc).Query("control.ai_menu_client").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => Convert.ToInt64(r["tenant_id"]), r => r["enabled"] as bool?);
        var enabled = clients.Count(cl => settings.GetValueOrDefault(cl.Id) ?? cfg.DefaultClientEnabled);
        var usage = control.Query(cc).Query("control.ai_usage").Where("status", "settled");
        if (from is not null) usage.Where("at_utc", ">=", from);
        if (to is not null) usage.Where("at_utc", "<", to.Value.Date.AddDays(1));
        var u = (await usage.Select("estimated_usd", "actual_usd", "input_tokens", "output_tokens").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var (_, monthSpent) = await AiMenuSettings.SpentAsync(control, 0, DateTime.UtcNow, ct);

        var (ok, failed) = await ObservabilityEndpoints.EachAsync(db, clients, async (cl, conn) =>
        {
            var q = db.Query(conn).Query("core.menu_upload");
            if (from is not null) q.Where("uploaded_at_utc", ">=", from);
            if (to is not null) q.Where("uploaded_at_utc", "<", to.Value.Date.AddDays(1));
            var rows = (await q.Select("upload_id", "batch_id", "upload_method", "processing_status", "extracted_item_count", "manually_corrected_count", "extraction_confidence", "imported_at_utc")
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var batches = (await db.Query(conn).Query("core.menu_import").Select("batch_id", "status").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            /* Accuracy = AI items imported with no field changed ÷ AI items in imported batches. Measured, not guessed. */
            var importedAi = rows.Where(r => r["imported_at_utc"] is not null && (string)r["upload_method"]! is "image" or "pdf" or "camera").ToList();
            var aiItems = importedAi.Sum(r => Convert.ToInt32(r["extracted_item_count"]));
            var ids = importedAi.Select(r => r["batch_id"]).Distinct().ToArray();
            var changedItems = ids.Length == 0 ? 0 : (await db.Query(conn).Query("core.menu_correction").WhereIn("batch_id", ids).Select("item_key").Distinct().GetAsync<string>(cancellationToken: ct)).Count();
            return new
            {
                Files = rows.Count(r => Convert.ToBoolean(r["upload_method"] is "image" or "pdf" or "camera")),
                Imported = batches.Count(b => (string)b["status"]! == "imported"),
                Failed = rows.Count(r => (string)r["processing_status"]! == "failed"),
                Pending = batches.Count(b => (string)b["status"]! is "review" or "processing"),
                Items = rows.Where(r => (string)r["upload_method"]! is "image" or "pdf" or "camera").Sum(r => Convert.ToInt32(r["extracted_item_count"])),
                Corrected = rows.Sum(r => Convert.ToInt32(r["manually_corrected_count"])),
                AiItems = aiItems, Unchanged = Math.Max(0, aiItems - changedItems),
                Conf = rows.Where(r => r["extraction_confidence"] is not null).Select(r => Convert.ToDouble(r["extraction_confidence"])).ToList(),
            };
        }, ct);
        var aiItemsAll = ok.Sum(x => x.Value.AiItems);
        var confAll = ok.SelectMany(x => x.Value.Conf).ToList();
        return Results.Ok(new
        {
            clientsEnabled = enabled, clientsDisabled = clients.Count - enabled, files = ok.Sum(x => x.Value.Files),
            successfulImports = ok.Sum(x => x.Value.Imported), failedFiles = ok.Sum(x => x.Value.Failed), pendingReviews = ok.Sum(x => x.Value.Pending),
            itemsExtracted = ok.Sum(x => x.Value.Items), manuallyCorrected = ok.Sum(x => x.Value.Corrected),
            costUsd = u.Sum(r => r["actual_usd"] is { } a ? Convert.ToDecimal(a) : Convert.ToDecimal(r["estimated_usd"])),
            inputTokens = u.Sum(r => Convert.ToInt64(r["input_tokens"])), outputTokens = u.Sum(r => Convert.ToInt64(r["output_tokens"])),
            monthSpentUsd = monthSpent, monthBudgetUsd = cfg.MonthlyBudgetUsd,
            accuracy = aiItemsAll == 0 ? (double?)null : Math.Round((double)ok.Sum(x => x.Value.Unchanged) / aiItemsAll, 4), accuracyBasis = aiItemsAll,
            modelConfidence = confAll.Count == 0 ? (double?)null : Math.Round(confAll.Average(), 4),
            unreachable = failed,
        });
    }

    private static async Task<IResult> UploadsAsync(ControlStore control, IDb db, long? clientId, string? branchId, DateTime? from, DateTime? to, string? status,
        string? importType, string? model, bool? failedOnly, CancellationToken ct)
    {
        var clients = await ObservabilityEndpoints.ClientsAsync(control, clientId, ct);
        var (ok, failed) = await ObservabilityEndpoints.EachAsync(db, clients, async (cl, conn) =>
        {
            var q = db.Query(conn).Query("core.menu_upload").OrderByDesc("upload_id").Limit(500);
            if (long.TryParse(branchId, out var b)) q.Where("branch_id", b);
            if (from is not null) q.Where("uploaded_at_utc", ">=", from);
            if (to is not null) q.Where("uploaded_at_utc", "<", to.Value.Date.AddDays(1));
            if (!string.IsNullOrWhiteSpace(status)) q.Where("processing_status", status);
            if (importType is "product" or "service") q.Where("import_type", importType);
            if (!string.IsNullOrWhiteSpace(model)) q.Where("claude_model", model);
            if (failedOnly == true) q.Where(w => w.Where("processing_status", "failed").OrWhere("failed_item_count", ">", 0));
            var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var branches = (await db.Query(conn).Query("core.branch").Select("branch_id", "name_en").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .ToDictionary(r => Convert.ToInt64(r["branch_id"]), r => r["name_en"] as string);
            var batchIds = rows.Select(r => r["batch_id"]).Distinct().ToArray();
            var batchStatus = batchIds.Length == 0 ? new Dictionary<long, string>() : (await db.Query(conn).Query("core.menu_import").WhereIn("batch_id", batchIds).Select("batch_id", "status").GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().ToDictionary(r => Convert.ToInt64(r["batch_id"]), r => (string)r["status"]!);
            return rows.Select(r => new
            {
                clientId = cl.Id.ToString(CultureInfo.InvariantCulture), client = cl.Name,
                branch = r["branch_id"] is null ? null : branches.GetValueOrDefault(Convert.ToInt64(r["branch_id"])),
                batchStatus = batchStatus.GetValueOrDefault(Convert.ToInt64(r["batch_id"])), upload = MenuStore.Summary(r),
                uploadedAt = (DateTime)r["uploaded_at_utc"]!,
            }).ToList();
        }, ct);
        var all = ok.SelectMany(x => x.Value).OrderByDescending(x => x.uploadedAt).Take(1000).ToList();
        return Results.Ok(new { rows = all.Select(x => new { x.clientId, x.client, x.branch, x.batchStatus, x.upload }), unreachable = failed });
    }

    private static Task<IResult> DetailAsync(long clientId, long uploadId, ControlStore control, IDb db, CancellationToken ct) =>
        InClientAsync(control, clientId, ct, async cl =>
        {
            var u = await MenuStore.UploadAsync(db, uploadId, ct);
            if (u is null) return Fail(404, "not_found", "That upload does not exist.");
            var batchId = Convert.ToInt64(u["batch_id"]);
            var batch = await MenuStore.BatchAsync(db, batchId, ct);
            await using var c = await db.OpenAsync(ct);
            var corrections = (await db.Query(c).Query("core.menu_correction").Where("batch_id", batchId).OrderBy("correction_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .Where(r => r["upload_id"] is null || Convert.ToInt64(r["upload_id"]) == uploadId)
                .Select(r => new { itemKey = r["item_key"], field = r["field"], type = r["correction_type"], original = r["original_value"], final = r["final_value"], confidence = r["confidence"], by = r["corrected_by"], atUtc = r["corrected_at_utc"] });
            await using var cc = await control.OpenAsync(ct);
            var calls = (await control.Query(cc).Query("control.ai_usage").Where("tenant_id", cl.Id).Where("upload_id", uploadId).OrderBy("usage_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .Select(r => new { status = r["status"], model = r["model"], reservedUsd = r["reserved_usd"], estimatedUsd = r["estimated_usd"], actualUsd = r["actual_usd"], inputTokens = r["input_tokens"], outputTokens = r["output_tokens"], cacheReadTokens = r["cache_read_tokens"], cacheCreationTokens = r["cache_creation_tokens"], durationMs = r["duration_ms"], requestId = r["request_id"], atUtc = r["at_utc"] });
            return Results.Ok(new
            {
                client = cl.Name, upload = MenuStore.Summary(u),
                extraction = u["extraction_json"] is string e ? JsonNode.Parse(e) : null,
                raw = u["raw_response_json"] is string rr ? JsonNode.Parse(rr) : null,
                final = batch?["final_json"] is string f ? JsonNode.Parse(f) : null,
                batch = batch is null ? null : new { status = batch["status"], approvedBy = batch["approved_by"], approvedAtUtc = batch["approved_at_utc"], result = batch["result_json"] is string res ? JsonNode.Parse(res) : null },
                corrections, calls,
            });
        });

    /// <summary>Reads an already approved upload again with today's prompt, to compare (an evaluation run). Not saved to the catalog.</summary>
    private static Task<IResult> RerunAsync(long clientId, long uploadId, ControlStore control, IDb db, IHttpClientFactory http, CancellationToken ct) =>
        InClientAsync(control, clientId, ct, async cl =>
        {
            var u = await MenuStore.UploadAsync(db, uploadId, ct);
            var bytes = u is null ? null : await MenuStore.FileAsync(db, uploadId, ct);
            if (u is null || bytes is null) return Fail(404, "not_found", "The file is no longer stored.");
            var eff = await AiMenuSettings.EffectiveAsync(control, cl.Id, 0, ct);
            if (!eff.KeySet || eff.Config.KillSwitch) return Fail(409, "ai_off", "AI reading is not available (no key, or paused).");
            var pricing = await AiMenuSettings.PricingAsync(control, ct);
            var price = AiMenuSettings.PriceFor(pricing, eff.Model);
            var hold = await AiMenuSettings.ReserveAsync(control, cl.Id, uploadId, eff.Model, AiMenuSettings.Cost(price, MenuExtractor.EstimateInputTokens((string)u["file_type"]!, Convert.ToInt32(u["page_count"])), MenuExtractor.MaxOutputTokens, 0, 0), Convert.ToInt32(u["page_count"]), ct);
            if (hold is null) return Fail(409, "budget", "This month's AI budget is used up.");
            using var client = http.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(10);
            var res = await MenuExtractor.ReadAsync(client, (await MenuImport.KeyAsync(control, ct))!, eff.Model, bytes, (string)u["file_type"]!, (string)u["import_type"]!, eff.Config.Rules, ct);
            var cost = AiMenuSettings.Cost(price, res.InputTokens, res.OutputTokens, res.CacheRead, res.CacheWrite);
            if (res.InputTokens + res.OutputTokens > 0) await AiMenuSettings.SettleAsync(control, hold.UsageId, cl.Id, res.InputTokens, res.OutputTokens, res.CacheRead, res.CacheWrite, cost, res.Ms, res.RequestId, ct);
            else await AiMenuSettings.ReleaseAsync(control, hold.UsageId, ct);
            if (!res.Ok) return Fail(502, res.ErrorCode ?? "ai_failed", res.Error ?? "The AI service could not read the file.");
            var doc = await MenuExtractor.NormaliseAsync(res.Raw!, (string)u["import_type"]!, uploadId, 1, _ => Task.CompletedTask, ct);
            return Results.Ok(new { promptVersion = AiMenuSettings.PromptVersion, costUsd = cost, document = doc, original = u["extraction_json"] is string e ? JsonNode.Parse(e) : null });
        });

    private static Task<IResult> ClientAsync(long clientId, ControlStore control, IDb db, CancellationToken ct) =>
        InClientAsync(control, clientId, ct, async cl =>
        {
            var used = await MenuStore.UsedAsync(db, ct);
            var e = await AiMenuSettings.EffectiveAsync(control, cl.Id, used, ct);
            var own = await AiMenuSettings.ClientAsync(control, cl.Id, ct);
            await using var c = await db.OpenAsync(ct);
            var branches = (await db.Query(c).Query("core.branch").Select("branch_id", "name_en", "name_ar").OrderBy("branch_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .Select(r => new { id = Convert.ToInt64(r["branch_id"]).ToString(), nameEn = r["name_en"], nameAr = r["name_ar"] });
            List<object> history;
            try
            {
                history = (await db.Query(c).Query("core.menu_import").OrderByDesc("batch_id").Limit(50).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                    .Select(b => (object)new { batchId = Convert.ToInt64(b["batch_id"]).ToString(), branchId = b["branch_id"]?.ToString(), importType = b["import_type"], method = b["method"], status = b["status"], createdBy = b["created_by"], createdAtUtc = b["created_at_utc"], importedAtUtc = b["imported_at_utc"], result = b["result_json"] is string r ? JsonNode.Parse(r) : null }).ToList();
            }
            catch (Exception) { history = []; }
            return Results.Ok(new
            {
                client = cl.Name, own = new { enabled = own.Enabled, maxUploads = own.MaxUploads, monthlyBudgetUsd = own.MonthlyBudgetUsd, budgetOverride = own.Override },
                effective = new { enabled = e.Enabled, reason = e.Reason, maxUploads = e.MaxUploads, used, remaining = Math.Max(0, e.MaxUploads - used), budgetUsd = e.ClientBudget, spentUsd = e.ClientSpent, budgetBlocked = e.BudgetBlocked, warn = e.Warn },
                branches, history,
            });
        });

    /* ------------------------------------------------------------------ menu deletion */

    private sealed record Scope(bool All, long? BranchId);
    private static Scope ParseBranch(string? branchId) => long.TryParse(branchId, out var b) ? new(false, b) : new(true, null);
    private static string ScopeKey(long clientId, Scope s) => $"{clientId}:{(s.All ? "all" : s.BranchId!.Value.ToString(CultureInfo.InvariantCulture))}";

    private sealed record MenuCounts(int Categories, int Items, int Variants, List<long> ItemIds, List<long> CategoryIds);

    /// <summary>
    /// What a deletion would archive. Items belong to the business and sell in every branch; for one branch, only the
    /// items imported for that branch are in scope, so another branch's menu is never touched.
    /// </summary>
    private static async Task<MenuCounts> CountMenuAsync(IDb db, Scope scope, CancellationToken ct, System.Data.Common.DbConnection? conn = null, System.Data.Common.DbTransaction? tx = null)
    {
        System.Data.Common.DbConnection? own = null;
        var c = conn ?? (own = await db.OpenAsync(ct));
        try
        {
            var rows = (await db.Query(c).Query("core.catalog_item").WhereNot("status", "archived").Select("item_id", "category_id", "details_json").GetAsync(tx, cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().ToList();
            var mine = rows.Where(r => scope.All || (CatalogEndpoints.Parse(r["details_json"])?["import"]?["branchId"]?.ToString() == scope.BranchId!.Value.ToString(CultureInfo.InvariantCulture))).ToList();
            var variants = mine.Sum(r => (CatalogEndpoints.Parse(r["details_json"])?["modifierGroups"] as JsonArray ?? []).Where(g => g?["kind"]?.ToString() == "size").Sum(g => (g?["options"] as JsonArray)?.Count ?? 0));
            var itemIds = mine.Select(r => Convert.ToInt64(r["item_id"])).ToList();
            /* Categories: all of them for the whole business; for one branch, those left with no active item afterwards. */
            var cats = (await db.Query(c).Query("core.category").Where("is_active", true).Select("category_id").GetAsync<long>(tx, cancellationToken: ct)).ToList();
            var stillUsed = rows.Where(r => !itemIds.Contains(Convert.ToInt64(r["item_id"])) && r["category_id"] is not null).Select(r => Convert.ToInt64(r["category_id"])).ToHashSet();
            var catIds = scope.All ? cats : cats.Where(id => mine.Any(r => r["category_id"] is not null && Convert.ToInt64(r["category_id"]) == id) && !stillUsed.Contains(id)).ToList();
            return new MenuCounts(catIds.Count, itemIds.Count, variants, itemIds, catIds);
        }
        finally { if (own is not null) await own.DisposeAsync(); }
    }

    /// <summary>Kitchen orders not yet finished (open, preparing, ready) in scope.</summary>
    private static async Task<int> OpenOrdersAsync(IDb db, System.Data.Common.DbConnection? conn, System.Data.Common.DbTransaction? tx, Scope scope, CancellationToken ct)
    {
        System.Data.Common.DbConnection? own = null;
        var c = conn ?? (own = await db.OpenAsync(ct));
        try
        {
            var q = db.Query(c).Query("sales.kitchen_ticket as t").Join("sales.sale as s", "s.invoice_no", "t.invoice_no").WhereIn("t.status", new[] { "open", "preparing", "ready" });
            if (!scope.All) q.Where("s.branch_id", scope.BranchId);
            return await q.CountAsync<int>(transaction: tx, cancellationToken: ct);
        }
        finally { if (own is not null) await own.DisposeAsync(); }
    }

    private static async Task<IResult> DeleteOtpAsync(long clientId, DeleteOtpBody b, ControlStore control, IDb db, Notifier notifier, ICurrentUser u,
        IOptions<AuthOptions> auth, IHostEnvironment env, CancellationToken ct)
    {
        var scope = ParseBranch(b.BranchId);
        return await InClientAsync(control, clientId, ct, async cl =>
        {
            if (!scope.All)
            {
                await using var c0 = await db.OpenAsync(ct);
                if (!await db.Query(c0).Query("core.branch").Where("branch_id", scope.BranchId).ExistsAsync(cancellationToken: ct)) return Fail(422, "bad_branch", "That branch does not exist.");
            }
            var open = await OpenOrdersAsync(db, null, null, scope, ct);
            if (open > 0) return Fail(409, "open_orders", $"{open} kitchen order(s) are still open. Finish or cancel them first.");
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            await using (var cc = await control.OpenAsync(ct))
            {
                var q = control.Query(cc);
                /* A new code replaces any earlier unused one for the same action. */
                await q.Query("control.admin_otp").Where("admin_email", u.Username).Where("purpose", "menu_delete").WhereNull("used_at_utc")
                    .UpdateAsync(new Dictionary<string, object?> { ["used_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
                await q.Query("control.admin_otp").InsertAsync(new Dictionary<string, object?>
                {
                    ["admin_email"] = u.Username, ["purpose"] = "menu_delete", ["scope"] = ScopeKey(clientId, scope), ["code_hash"] = Hash(salt, code), ["salt"] = salt,
                    ["expires_at_utc"] = DateTime.UtcNow.AddMinutes(10), ["attempts"] = 0, ["created_at_utc"] = DateTime.UtcNow,
                }, cancellationToken: ct);
            }
            var counts = await CountMenuAsync(db, scope, ct);
            TenantContext.Current = null;   // a platform email, not the client's
            var html = "<p>Your code to archive the menu of <b>" + System.Net.WebUtility.HtmlEncode(cl.Name) + "</b> (" + (scope.All ? "all branches" : "branch " + scope.BranchId) + ") is:</p>" +
                       "<p style=\"font-size:28px;letter-spacing:6px\"><b>" + code + "</b></p><p>It is valid for 10 minutes. It archives " + counts.Items + " items and " + counts.Categories +
                       " categories. If you did not ask for this, ignore this email and tell the team.</p>";
            var sent = await notifier.EmailAsync("admin_otp", u.Username, "Nazad: code to delete a menu", html, "menu_archive:" + clientId.ToString(CultureInfo.InvariantCulture), ct);
            var devCode = auth.Value.UseFixedDevOtp && (env.IsDevelopment() || env.IsStaging());
            return Results.Ok(new { sentTo = Mask(u.Username), emailSent = sent.Ok, emailError = sent.Ok ? null : sent.Error, expiresInSeconds = 600, devFixedCodeAccepted = devCode, counts = new { counts.Categories, counts.Items, counts.Variants } });
        });
    }

    private static async Task<IResult> DeleteMenuAsync(long clientId, DeleteMenuBody b, ControlStore control, IDb db, INumberSeries numbers, ICurrentUser u,
        IOptions<AuthOptions> auth, IHostEnvironment env, HttpContext http, CancellationToken ct)
    {
        var scope = ParseBranch(b.BranchId);
        var requestId = (b.RequestId ?? "").Trim();
        var reason = (b.Reason ?? "").Trim();
        var ip = http.Connection.RemoteIpAddress?.ToString();
        if (requestId.Length is < 8 or > 80) return Fail(422, "request_id_required", "Missing request id.");
        if (reason.Length is < 5 or > 500) return Fail(422, "reason_required", "Write why the menu is being deleted (5 to 500 characters).");

        /* Same request twice (a double click, a retry after a timeout): answer with the first result, do nothing again. */
        await using (var cc = await control.OpenAsync(ct))
        {
            var done = (await control.Query(cc).Query("control.tenant_event").Where("tenant_id", clientId).Where("kind", "menu_delete").Where("label", requestId).Where("result", "success")
                .Select("after_value").GetAsync<string?>(cancellationToken: ct)).FirstOrDefault();
            if (done is not null) return Results.Ok(JsonNode.Parse(done));
        }

        var otpResult = await VerifyOtpAsync(control, u.Username, ScopeKey(clientId, scope), (b.Otp ?? "").Trim(), auth.Value.UseFixedDevOtp && (env.IsDevelopment() || env.IsStaging()) ? auth.Value.FixedDevOtp : null, ct);
        if (otpResult != "valid")
        {
            await AuditAsync(control, clientId, "menu_delete", u.Username, null, JsonSerializer.Serialize(new { requestId, branch = scope.All ? "all" : scope.BranchId?.ToString(), otp = otpResult }), reason, "refused", ip, ct, requestId + ":otp");
            return Fail(otpResult == "expired" ? 410 : 401, "otp_" + otpResult, otpResult switch
            {
                "expired" => "The code has expired. Ask for a new one.",
                "locked" => "Too many wrong codes. Ask for a new one.",
                "missing" => "Ask for a code first.",
                _ => "That code is not correct.",
            });
        }

        return await InClientAsync(control, clientId, ct, async cl =>
        {
            var now = DateTime.UtcNow;
            var outcome = await db.InTransactionAsync(async (conn, tx) =>
            {
                /* The same lock the kitchen takes when a new order arrives: no order can slip in between the check and the archive. */
                await numbers.NextAsync(conn, tx, "menu_guard");
                var open = await OpenOrdersAsync(db, conn, tx, scope, ct);
                if (open > 0) return (Open: open, Counts: (MenuCounts?)null);
                var counts = await CountMenuAsync(db, scope, ct, conn, tx);
                var q = db.Query(conn);
                foreach (var chunk in counts.ItemIds.Chunk(500))
                    await q.Query("core.catalog_item").WhereIn("item_id", chunk).UpdateAsync(new Dictionary<string, object?> { ["status"] = "archived", ["show_on_pos"] = false, ["updated_at_utc"] = now }, tx);
                foreach (var chunk in counts.CategoryIds.Chunk(500))
                    await q.Query("core.category").WhereIn("category_id", chunk).UpdateAsync(new Dictionary<string, object?> { ["is_active"] = false, ["updated_at_utc"] = now }, tx);
                return (Open: 0, Counts: (MenuCounts?)counts);
            }, ct);
            if (outcome.Counts is null)
            {
                await AuditAsync(control, clientId, "menu_delete", u.Username, null, JsonSerializer.Serialize(new { requestId, branch = scope.All ? "all" : scope.BranchId?.ToString(), otp = "valid", openOrders = outcome.Open }), reason, "blocked", ip, ct, requestId + ":blocked");
                return Fail(409, "open_orders", $"{outcome.Open} kitchen order(s) are still open. Finish or cancel them first. Nothing was changed.");
            }
            var c = outcome.Counts;
            var result = new JsonObject
            {
                ["requestId"] = requestId, ["client"] = cl.Name, ["branch"] = scope.All ? "all" : scope.BranchId!.Value.ToString(CultureInfo.InvariantCulture),
                ["categories"] = c.Categories, ["items"] = c.Items, ["variants"] = c.Variants, ["archivedAtUtc"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["by"] = u.Username, ["otp"] = "valid",
            };
            await AuditAsync(control, clientId, "menu_delete", u.Username, null, result.ToJsonString(), reason, "success", ip, ct, requestId);
            return Results.Ok(result);
        });
    }

    /// <summary>valid | wrong | expired | locked | missing. Five wrong tries end the code. The code itself is never stored or logged.</summary>
    private static async Task<string> VerifyOtpAsync(ControlStore control, string admin, string scope, string code, string? devCode, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        var row = (await q.Query("control.admin_otp").Where("admin_email", admin).Where("purpose", "menu_delete").Where("scope", scope).WhereNull("used_at_utc")
            .OrderByDesc("otp_id").Limit(1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return "missing";
        var id = Convert.ToInt64(row["otp_id"]);
        if ((DateTime)row["expires_at_utc"]! < DateTime.UtcNow) return "expired";
        if (Convert.ToInt32(row["attempts"]) >= 5) return "locked";
        var good = code.Length > 0 && (CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Hash((string)row["salt"]!, code)), Encoding.UTF8.GetBytes((string)row["code_hash"]!))
                   || (devCode is not null && code == devCode));
        /* Used once: a good code is spent in the same update that checks it is still unused. */
        if (good)
            return await q.Query("control.admin_otp").Where("otp_id", id).WhereNull("used_at_utc").UpdateAsync(new Dictionary<string, object?> { ["used_at_utc"] = DateTime.UtcNow }, cancellationToken: ct) == 1 ? "valid" : "missing";
        await q.Query("control.admin_otp").Where("otp_id", id).UpdateAsync(new Dictionary<string, object?> { ["attempts"] = Convert.ToInt32(row["attempts"]) + 1 }, cancellationToken: ct);
        return "wrong";
    }

    private static string Hash(string salt, string code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(salt + ":" + code)));
    private static string Mask(string email) => email.IndexOf('@') is var at and > 1 ? email[0] + new string('•', Math.Min(6, at - 1)) + email[at..] : email;

    private static async Task AuditAsync(ControlStore control, long clientId, string kind, string actor, string? before, string? after, string? reason, string result, string? ip, CancellationToken ct, string? label = null)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.tenant_event").InsertAsync(new Dictionary<string, object?>
        {
            ["tenant_id"] = clientId, ["kind"] = kind, ["detail"] = after is { Length: > 4000 } ? after[..4000] : after, ["actor"] = actor, ["at_utc"] = DateTime.UtcNow,
            ["label"] = label, ["before_value"] = before, ["after_value"] = after, ["reason"] = reason, ["result"] = result, ["ip"] = ip,
        }, cancellationToken: ct);
    }
}
