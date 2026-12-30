using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Data;
using PosApi.Features.Catalog;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

/// <summary>
/// Reads uploaded menu files in the background, one at a time per server, so a 20-page PDF never holds a request open.
/// Jobs live in control.menu_job; a job is taken with a guarded update, so two servers never read the same file twice.
/// Each call reserves its worst-case cost first (budget), retries busy/5xx answers with growing waits, and writes the
/// real step it is on to the upload, which POSMAIN shows.
/// </summary>
public sealed class MenuWorker(IServiceProvider services, ILogger<MenuWorker> log) : BackgroundService
{
    public const int MaxAttempts = 3;
    private static readonly SemaphoreSlim Wake = new(0);

    /// <summary>Called when a file is queued, so it starts at once instead of at the next poll.</summary>
    public static void Nudge() { if (Wake.CurrentCount == 0) Wake.Release(); }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var control = services.GetRequiredService<ControlStore>();
        if (!control.Options.IsMulti) return;
        await Task.Delay(TimeSpan.FromSeconds(5), stop);
        var nextPurge = DateTime.UtcNow.AddMinutes(1);
        while (!stop.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextPurge)
            {
                nextPurge = DateTime.UtcNow.AddHours(6);
                try { await PurgeAsync(control, stop); } catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Menu worker: old files could not be deleted."); }
            }
            var worked = false;
            try { worked = await OneAsync(control, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) { log.LogWarning(ex, "Menu worker: a job could not be run."); }
            if (!worked) await Wake.WaitAsync(TimeSpan.FromSeconds(3), stop).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    /// <summary>Deletes uploaded files past the retention period (Ayn setting). The upload log and AI output stay.</summary>
    public async Task<int> PurgeAsync(ControlStore control, CancellationToken ct)
    {
        var cfg = await AiMenuSettings.ConfigAsync(control, ct);
        var before = DateTime.UtcNow.AddDays(-cfg.RetentionDays);
        var total = 0;
        foreach (var tenant in (await control.AllAsync(ct)).Where(t => t.Status is not ("deleted" or "provisioning")))
        {
            TenantContext.Current = tenant;
            try
            {
                using var scope = services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IDb>();
                await using var c = await db.OpenAsync(ct);
                var q = db.Query(c);
                var old = (await q.Query("core.menu_upload").Where("uploaded_at_utc", "<", before).Where("file_deleted", false)
                    .Select("upload_id").GetAsync<long>(cancellationToken: ct)).ToList();
                foreach (var chunk in old.Chunk(200))
                {
                    await q.Query("core.menu_upload_file").WhereIn("upload_id", chunk).DeleteAsync(cancellationToken: ct);
                    await q.Query("core.menu_upload").WhereIn("upload_id", chunk).UpdateAsync(new Dictionary<string, object?> { ["file_deleted"] = true }, cancellationToken: ct);
                }
                total += old.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogDebug(ex, "Menu file purge skipped for {Slug}.", tenant.Slug); }
            finally { TenantContext.Current = null; }
        }
        if (total > 0) log.LogInformation("Menu worker: deleted {Count} uploaded file(s) older than {Days} days.", total, cfg.RetentionDays);
        return total;
    }

    /// <summary>Takes one due job and runs it. Returns false when there was nothing to do.</summary>
    public async Task<bool> OneAsync(ControlStore control, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        long jobId, tenantId, uploadId; int attempts;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            /* A job whose server died mid-call goes back to the queue once its lock runs out. */
            await q.Query("control.menu_job").Where("status", "running").Where("locked_until_utc", "<", now)
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "queued" }, cancellationToken: ct);
            var next = (await q.Query("control.menu_job").Where("status", "queued").Where("next_at_utc", "<=", now).OrderBy("job_id").Limit(1)
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (next is null) return false;
            jobId = Convert.ToInt64(next["job_id"]); tenantId = Convert.ToInt64(next["tenant_id"]); uploadId = Convert.ToInt64(next["upload_id"]);
            attempts = Convert.ToInt32(next["attempts"]) + 1;
            var took = await q.Query("control.menu_job").Where("job_id", jobId).Where("status", "queued").UpdateAsync(new Dictionary<string, object?>
            {
                ["status"] = "running", ["attempts"] = attempts, ["locked_until_utc"] = now.AddMinutes(15),
            }, cancellationToken: ct);
            if (took == 0) return true;   // another server took it
        }

        var tenant = (await control.AllAsync(ct)).FirstOrDefault(t => t.Id == tenantId);
        if (tenant is null) { await FinishJobAsync(control, jobId, "failed", "client not found", null, ct); return true; }
        TenantContext.Current = tenant;
        try
        {
            using var scope = services.CreateScope();
            var (status, error, retryIn) = await ProcessAsync(scope.ServiceProvider, control, tenantId, uploadId, attempts, ct);
            await FinishJobAsync(control, jobId, status, error, retryIn, ct);
        }
        finally { TenantContext.Current = null; }
        return true;
    }

    private static async Task FinishJobAsync(ControlStore control, long jobId, string status, string? error, TimeSpan? retryIn, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.menu_job").Where("job_id", jobId).UpdateAsync(new Dictionary<string, object?>
        {
            ["status"] = retryIn is null ? status : "queued", ["locked_until_utc"] = null, ["last_error"] = error is { Length: > 1000 } ? error[..1000] : error,
            ["next_at_utc"] = DateTime.UtcNow.Add(retryIn ?? TimeSpan.Zero),
        }, cancellationToken: ct);
    }

    /// <summary>Reads one file. Returns the job's outcome; a retry time when the AI was busy and attempts are left.</summary>
    private async Task<(string Status, string? Error, TimeSpan? RetryIn)> ProcessAsync(IServiceProvider sp, ControlStore control, long tenantId, long uploadId, int attempts, CancellationToken ct)
    {
        var db = sp.GetRequiredService<IDb>();
        var http = sp.GetRequiredService<IHttpClientFactory>();
        var row = await MenuStore.UploadAsync(db, uploadId, ct);
        if (row is null) return ("failed", "upload not found", null);
        if ((string)row["processing_status"]! is "ready" or "imported") return ("done", null, null);
        var batchId = Convert.ToInt64(row["batch_id"]);

        var eff = await AiMenuSettings.EffectiveAsync(control, tenantId, 0, ct);
        if (!eff.Enabled)
        {
            await MenuStore.MarkAsync(db, uploadId, "blocked", "queued", ReasonText(eff.Reason), ct);
            await MenuStore.RefreshBatchAsync(db, batchId, ct);
            return ("done", eff.Reason, null);
        }
        var bytes = await MenuStore.FileAsync(db, uploadId, ct);
        if (bytes is null) { await MenuStore.MarkAsync(db, uploadId, "failed", "uploaded", "The file is no longer stored.", ct); await MenuStore.RefreshBatchAsync(db, batchId, ct); return ("failed", "file missing", null); }
        var media = (string)row["file_type"]!;
        var pages = Convert.ToInt32(row["page_count"]);
        var pricing = await AiMenuSettings.PricingAsync(control, ct);
        var price = AiMenuSettings.PriceFor(pricing, eff.Model);
        var worst = AiMenuSettings.Cost(price, MenuExtractor.EstimateInputTokens(media, pages), MenuExtractor.MaxOutputTokens, 0, 0);
        var hold = await AiMenuSettings.ReserveAsync(control, tenantId, uploadId, eff.Model, worst, pages, ct);
        if (hold is null)
        {
            await MenuStore.MarkAsync(db, uploadId, "blocked", "queued", "This month's AI budget is used up. The file is kept; it will be read when the budget is raised. Excel and manual entry still work.", ct);
            await MenuStore.RefreshBatchAsync(db, batchId, ct);
            return ("done", "budget", null);
        }

        await MenuStore.StartAsync(db, uploadId, eff.Model, attempts, ct);
        var key = await MenuImport.KeyAsync(control, ct);
        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromMinutes(10);
        var res = await MenuExtractor.ReadAsync(client, key!, eff.Model, bytes, media, (string)row["import_type"]!, eff.Config.Rules, ct);
        var cost = AiMenuSettings.Cost(price, res.InputTokens, res.OutputTokens, res.CacheRead, res.CacheWrite);
        if (res.InputTokens + res.OutputTokens > 0)
            await AiMenuSettings.SettleAsync(control, hold.UsageId, tenantId, res.InputTokens, res.OutputTokens, res.CacheRead, res.CacheWrite, cost, res.Ms, res.RequestId, ct);
        else await AiMenuSettings.ReleaseAsync(control, hold.UsageId, ct);
        await MenuStore.UsageAsync(db, uploadId, res, cost, ct);

        if (!res.Ok)
        {
            log.LogWarning("Menu read failed for upload {Upload} (client {Tenant}): {Code}, attempt {Attempt}.", uploadId, tenantId, res.ErrorCode, attempts);
            if (res.Retryable && attempts < MaxAttempts)
            {
                var wait = TimeSpan.FromSeconds(15 * Math.Pow(2, attempts - 1));
                await MenuStore.MarkAsync(db, uploadId, "queued", "queued", $"{res.Error} Trying again in {(int)wait.TotalSeconds} seconds (attempt {attempts + 1} of {MaxAttempts}).", ct);
                return ("queued", res.ErrorCode, wait);
            }
            await MenuStore.MarkAsync(db, uploadId, "failed", "reading", res.Error + (res.Retryable ? " Tried 3 times. Press Retry to try again." : ""), ct);
            await MenuStore.RefreshBatchAsync(db, batchId, ct);
            return ("failed", res.ErrorCode, null);
        }

        var fileNo = Convert.ToInt32(row["file_no"] ?? 1);
        var doc = await MenuExtractor.NormaliseAsync(res.Raw!, (string)row["import_type"]!, uploadId, fileNo, s => MenuStore.StageAsync(db, uploadId, s, ct), ct);
        if (res.Cut) doc["notes"] = ((string?)doc["notes"] ?? "") + " The menu was too long to read in one go; the last items may be missing. Split the file and upload the rest.";
        await MenuStore.ReadyAsync(db, uploadId, doc, res.Raw!, ct);
        await MenuStore.RefreshBatchAsync(db, batchId, ct);
        log.LogInformation("Menu read: upload {Upload}, {Items} items, {In}/{Out} tokens, ${Cost}, {Ms} ms.", uploadId, ((JsonArray)doc["items"]!).Count,
            res.InputTokens, res.OutputTokens, cost.ToString("0.0000", CultureInfo.InvariantCulture), res.Ms);
        return ("done", null, null);
    }

    public static string ReasonText(string? reason) => reason switch
    {
        /* NQA-09: said in the owner's terms; which provider or key sits behind it is the platform's business (Ayn shows it). */
        "feature_off" or "kill_switch" or "no_key" => "Reading photos and PDFs is not available right now. Excel and typing your items still work.",
        "client_off" => "Reading photos and PDFs is not switched on for your business. Excel and typing your items still work.",
        _ => "Reading photos and PDFs is not available right now. Excel and typing your items still work.",
    };
}
