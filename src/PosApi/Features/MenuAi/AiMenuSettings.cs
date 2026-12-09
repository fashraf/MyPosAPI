using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Features.Catalog;
using PosApi.Features.Settings;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.MenuAi;

/// <summary>Platform-wide AI menu import settings (Ayn → Settings → AI). Stored as one JSON value.</summary>
public sealed record AiMenuConfig
{
    public bool Enabled { get; init; } = true;                 // the feature for the platform
    public bool KillSwitch { get; init; }                      // stops every Claude call at once
    public bool DefaultClientEnabled { get; init; } = true;    // clients without their own setting
    public int MaxUploads { get; init; } = 12;                 // files per client (photos and PDFs)
    public int MaxFileMb { get; init; } = 10;
    public int MaxPdfPages { get; init; } = 20;
    public List<string> Formats { get; init; } = ["jpg", "jpeg", "png", "webp", "pdf"];
    public bool AutoProcess { get; init; } = true;             // start reading as soon as a file arrives
    public bool RequireReview { get; init; } = true;           // always true in this release: nothing is saved unreviewed
    public decimal MonthlyBudgetUsd { get; init; } = 100m;     // all clients together
    public decimal ClientMonthlyBudgetUsd { get; init; } = 10m;
    public int WarnPct { get; init; } = 80;
    public bool BudgetOverride { get; init; }                  // allow calls past the hard limit (admin decision)
    public string Rules { get; init; } = "";                   // extra reading rules the admin writes, added to the prompt
    public int RetentionDays { get; init; } = 180;             // uploaded files are deleted after this; the log stays
}

/// <summary>Price per million tokens, USD. Updatable in Ayn; these are the defaults (Anthropic list prices, Dec 2026).</summary>
public sealed record ModelPrice(decimal In, decimal Out, decimal CacheRead, decimal CacheWrite);

public sealed record ClientAi(long TenantId, bool? Enabled, int? MaxUploads, decimal? MonthlyBudgetUsd, bool Override, string? WarnedMonth);

public static class AiMenuSettings
{
    public const string ConfigKey = "ai.menu.config", PricingKey = "ai.pricing", LockKey = "ai.budget.lock";
    public const string PromptVersion = "v2", SchemaVersion = "2";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static readonly IReadOnlyDictionary<string, ModelPrice> DefaultPricing = new Dictionary<string, ModelPrice>
    {
        ["claude-sonnet-5-5"] = new(2.00m, 10.00m, 0.10m, 2.50m),
        ["claude-sonnet-5"] = new(2.00m, 10.00m, 0.20m, 2.50m),
        ["claude-opus-5-5"] = new(4.00m, 20.00m, 0.20m, 5.00m),
        ["claude-haiku-5-5"] = new(0.10m, 0.50m, 0.01m, 0.125m),
    };

    public static async Task<AiMenuConfig> ConfigAsync(ControlStore control, CancellationToken ct)
    {
        var raw = await PlatformSettings.GetAsync(control, ConfigKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return new AiMenuConfig();
        try { return JsonSerializer.Deserialize<AiMenuConfig>(raw, Json) ?? new AiMenuConfig(); }
        catch (JsonException) { return new AiMenuConfig(); }
    }

    public static async Task<Dictionary<string, ModelPrice>> PricingAsync(ControlStore control, CancellationToken ct)
    {
        var all = new Dictionary<string, ModelPrice>(DefaultPricing);
        var raw = await PlatformSettings.GetAsync(control, PricingKey, ct);
        if (string.IsNullOrWhiteSpace(raw)) return all;
        try
        {
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, ModelPrice>>(raw, Json) ?? []) all[k] = v;
        }
        catch (JsonException) { /* keep the defaults */ }
        return all;
    }

    public static ModelPrice PriceFor(Dictionary<string, ModelPrice> pricing, string model) =>
        pricing.TryGetValue(model, out var p) ? p
        : pricing.FirstOrDefault(kv => model.StartsWith(kv.Key, StringComparison.Ordinal)).Value
          ?? pricing.GetValueOrDefault(MenuImport.DefaultModel) ?? new ModelPrice(2m, 10m, 0.1m, 2.5m);

    public static decimal Cost(ModelPrice p, long input, long output, long cacheRead, long cacheWrite) =>
        Math.Round((input * p.In + output * p.Out + cacheRead * p.CacheRead + cacheWrite * p.CacheWrite) / 1_000_000m, 6);

    public static string Month(DateTime utc) => utc.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static async Task<ClientAi> ClientAsync(ControlStore control, long tenantId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var r = (await control.Query(c).Query("control.ai_menu_client").Where("tenant_id", tenantId).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        return r is null ? new ClientAi(tenantId, null, null, null, false, null)
            : new ClientAi(tenantId, r["enabled"] as bool?, r["max_uploads"] is null ? null : Convert.ToInt32(r["max_uploads"]),
                r["monthly_budget_usd"] is null ? null : Convert.ToDecimal(r["monthly_budget_usd"]), Convert.ToBoolean(r["budget_override"]), r["warned_month"] as string);
    }

    public static async Task SaveClientAsync(ControlStore control, long tenantId, bool? enabled, int? maxUploads, decimal? budget, bool overrideBudget, string? who, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var row = new Dictionary<string, object?>
        {
            ["enabled"] = enabled, ["max_uploads"] = maxUploads, ["monthly_budget_usd"] = budget, ["budget_override"] = overrideBudget,
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
        };
        var q = control.Query(c).Query("control.ai_menu_client");
        if (await q.Clone().Where("tenant_id", tenantId).UpdateAsync(row, cancellationToken: ct) == 0)
        {
            row["tenant_id"] = tenantId;
            await q.InsertAsync(row, cancellationToken: ct);
        }
    }

    /// <summary>What a client may do right now, worked out on the server. The screen only shows it.</summary>
    public sealed record Effective(bool KeySet, bool Enabled, string? Reason, int MaxUploads, int Used, decimal ClientBudget, decimal ClientSpent,
        decimal GlobalBudget, decimal GlobalSpent, bool BudgetBlocked, bool Warn, AiMenuConfig Config, string Model);

    public static async Task<Effective> EffectiveAsync(ControlStore control, long tenantId, int usedUploads, CancellationToken ct)
    {
        var cfg = await ConfigAsync(control, ct);
        var cl = await ClientAsync(control, tenantId, ct);
        var keySet = await MenuImport.KeyAsync(control, ct) is not null;
        var model = await PlatformSettings.GetAsync(control, MenuImport.ModelSetting, ct) ?? MenuImport.DefaultModel;
        var (clientSpent, globalSpent) = await SpentAsync(control, tenantId, DateTime.UtcNow, ct);
        var clientBudget = cl.MonthlyBudgetUsd ?? cfg.ClientMonthlyBudgetUsd;
        var over = !cfg.BudgetOverride && !cl.Override && (clientSpent >= clientBudget || globalSpent >= cfg.MonthlyBudgetUsd);
        var warn = clientBudget > 0 && clientSpent >= clientBudget * cfg.WarnPct / 100m;
        string? reason = !cfg.Enabled ? "feature_off" : cfg.KillSwitch ? "kill_switch" : !(cl.Enabled ?? cfg.DefaultClientEnabled) ? "client_off" : !keySet ? "no_key" : null;
        return new Effective(keySet, reason is null, reason, cl.MaxUploads ?? cfg.MaxUploads, usedUploads, clientBudget, clientSpent,
            cfg.MonthlyBudgetUsd, globalSpent, over, warn, cfg, model);
    }

    /// <summary>This month's spend (settled cost, plus money held for calls still running).</summary>
    public static async Task<(decimal Client, decimal Global)> SpentAsync(ControlStore control, long tenantId, DateTime now, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        return await SpentAsync(control, c, null, tenantId, Month(now), ct);
    }

    private static async Task<(decimal Client, decimal Global)> SpentAsync(ControlStore control, System.Data.Common.DbConnection c, System.Data.Common.DbTransaction? tx, long tenantId, string month, CancellationToken ct)
    {
        var rows = (await control.Query(c).Query("control.ai_usage").Where("month", month).WhereIn("status", new[] { "reserved", "settled" })
            .Select("tenant_id", "status", "reserved_usd", "estimated_usd", "actual_usd").GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        decimal Amount(IDictionary<string, object?> r) => (string)r["status"]! == "reserved" ? Convert.ToDecimal(r["reserved_usd"])
            : r["actual_usd"] is { } a ? Convert.ToDecimal(a) : Convert.ToDecimal(r["estimated_usd"]);
        var global = rows.Sum(Amount);
        var client = rows.Where(r => Convert.ToInt64(r["tenant_id"]) == tenantId).Sum(Amount);
        return (client, global);
    }

    public sealed record Reservation(long UsageId, decimal Reserved);

    /// <summary>
    /// Holds the worst-case cost of one call before it is made. Runs under a row lock on one control row, so two
    /// workers (or two servers) cannot both spend the last dollar. Returns null when the budget is used up.
    /// </summary>
    public static async Task<Reservation?> ReserveAsync(ControlStore control, long tenantId, long uploadId, string model, decimal worstCase, int pages, CancellationToken ct)
    {
        var cfg = await ConfigAsync(control, ct);
        var cl = await ClientAsync(control, tenantId, ct);
        await using var c = await control.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var q = control.Query(c);
        /* Take the lock: an update on the lock row waits for any other reservation in progress. */
        await q.Query("control.platform_setting").Where("setting_key", LockKey).UpdateAsync(new Dictionary<string, object?> { ["updated_at_utc"] = DateTime.UtcNow }, tx, cancellationToken: ct);
        var month = Month(DateTime.UtcNow);
        var (client, global) = await SpentAsync(control, c, tx, tenantId, month, ct);
        var clientBudget = cl.MonthlyBudgetUsd ?? cfg.ClientMonthlyBudgetUsd;
        var allowed = cfg.BudgetOverride || cl.Override || (client + worstCase <= clientBudget && global + worstCase <= cfg.MonthlyBudgetUsd);
        if (!allowed) { await tx.RollbackAsync(ct); return null; }
        var id = await q.Query("control.ai_usage").InsertGetIdAsync<long>(new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["upload_id"] = uploadId, ["feature"] = "menu_import", ["month"] = month, ["status"] = "reserved",
            ["model"] = model, ["reserved_usd"] = worstCase, ["pages"] = pages, ["at_utc"] = DateTime.UtcNow,
        }, tx, cancellationToken: ct);
        await tx.CommitAsync(ct);
        return new Reservation(id, worstCase);
    }

    public static async Task SettleAsync(ControlStore control, long usageId, long tenantId, long input, long output, long cacheRead, long cacheWrite, decimal cost, long ms, string? requestId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.ai_usage").Where("usage_id", usageId).UpdateAsync(new Dictionary<string, object?>
        {
            ["status"] = "settled", ["estimated_usd"] = cost, ["input_tokens"] = input, ["output_tokens"] = output,
            ["cache_read_tokens"] = cacheRead, ["cache_creation_tokens"] = cacheWrite, ["duration_ms"] = ms, ["request_id"] = requestId,
        }, cancellationToken: ct);
        await WarnIfNeededAsync(control, tenantId, ct);
    }

    public static async Task ReleaseAsync(ControlStore control, long usageId, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.ai_usage").Where("usage_id", usageId).Where("status", "reserved")
            .UpdateAsync(new Dictionary<string, object?> { ["status"] = "released" }, cancellationToken: ct);
    }

    /// <summary>Crossing the warning line (80 % by default) once a month: a notification in Ayn.</summary>
    private static async Task WarnIfNeededAsync(ControlStore control, long tenantId, CancellationToken ct)
    {
        var cfg = await ConfigAsync(control, ct);
        var cl = await ClientAsync(control, tenantId, ct);
        var month = Month(DateTime.UtcNow);
        if (cl.WarnedMonth == month) return;
        var (client, _) = await SpentAsync(control, tenantId, DateTime.UtcNow, ct);
        var budget = cl.MonthlyBudgetUsd ?? cfg.ClientMonthlyBudgetUsd;
        if (budget <= 0 || client < budget * cfg.WarnPct / 100m) return;
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c);
        if (await q.Query("control.ai_menu_client").Where("tenant_id", tenantId).UpdateAsync(new Dictionary<string, object?> { ["warned_month"] = month }, cancellationToken: ct) == 0)
            await q.Query("control.ai_menu_client").InsertAsync(new Dictionary<string, object?> { ["tenant_id"] = tenantId, ["budget_override"] = false, ["warned_month"] = month, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        var pct = (int)Math.Round(client * 100m / budget);
        await q.Query("control.notification").InsertAsync(new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["kind"] = "ai_budget", ["severity"] = pct >= 100 ? "critical" : "warning",
            ["title"] = $"AI menu import: {pct}% of this month's budget used",
            ["body"] = $"${client.ToString("0.00", CultureInfo.InvariantCulture)} of ${budget.ToString("0.00", CultureInfo.InvariantCulture)}. At 100% new menu readings stop; Excel and manual entry keep working.",
            ["is_read"] = false, ["at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);
    }

    public static JsonObject ToJson(AiMenuConfig c) => JsonSerializer.SerializeToNode(c, Json)!.AsObject();
}
