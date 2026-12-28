using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PosApi.Auth;
using PosApi.Features.Access;
using PosApi.Features.Billing;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.SuperAdmin;

/// <summary>
/// Ayn → Maintenance: Type features, Plan features, Feature lookup and Devices, on the platform's real data.
///
/// Two kinds of feature, kept apart:
///  - screens a business type can show (kitchen, collection, inventory…): control.type_menu, the same setting as
///    Ayn → Type menu, which POSMAIN reads; a type not set yet uses the recommendation for its industry;
///  - what a plan pays for (live sales, receipts, purchasing…): control.plan feature_keys and limits_json, the same
///    plans as Billing → Plans. A plan applies to every business type.
/// So "included" for a type + plan = the type's screens ∪ the plan's features.
///
/// Devices: the hardware register (control.hardware), with its lifecycle and each device's history.
/// </summary>
public static class MaintenanceEndpoints
{
    private sealed record Def(string Key, string Label, string Icon, string Blurb, string Scope, bool Core = false);

    /* Screens a business type can show (BusinessEndpoints.MenuEntries), as in Ayn → Type menu. */
    private static readonly Def[] Screens =
    [
        new("kitchen", "Kitchen", "ChefHat", "Kitchen display and tickets for prepared orders.", "type"),
        new("collection", "Collection & dispatch", "Package", "Orders waiting to be collected or sent out (laundry, repairs).", "type"),
        new("restaurant", "Business day", "CalendarClock", "Open and close the business day, with cash counts.", "type"),
        new("catalog", "Products & services", "ShoppingBag", "What the business sells, with prices and options.", "type"),
        new("inventory", "Inventory", "Boxes", "Stock levels, counts and movements.", "type"),
        new("ingredients", "Ingredients", "Wheat", "Recipes and the ingredients they use up.", "type"),
        new("vendors", "Vendors", "Truck", "Suppliers and what is bought from them.", "type"),
        new("customers", "Customers", "Users", "Customer accounts, history and credit.", "type"),
        new("discounts", "Discounts", "Percent", "Discount rules and coupons at the till.", "type"),
        new("finance", "Finance", "Calculator", "Expenses, ledger and reports.", "type"),
        new("zatca", "ZATCA e-invoices", "FileCheck", "E-invoices reported to ZATCA.", "type"),
        new("bills", "Bill builder", "Receipt", "The look of receipts and invoices.", "type"),
        new("devices", "Devices", "Smartphone", "Tills and printers of the business.", "type"),
    ];

    private static readonly (string Code, string Label)[] Types =
    [
        ("restaurant", "Restaurant"), ("cafe", "Café"), ("bakery", "Bakery"), ("retail", "Retail"), ("grocery", "Grocery"), ("wholesale", "Wholesale"),
        ("barber", "Barber"), ("salon", "Salon"), ("laundry", "Laundry"), ("repair", "Repair shop"), ("professional", "Professional services"),
        ("education", "Education"), ("other", "Other"),
    ];

    /* The built-in recommendation for a type not set in Ayn yet (same as Ayn → Type menu and POSMAIN). */
    private static HashSet<string> Recommended(string type)
    {
        var industry = type switch
        {
            "restaurant" or "cafe" or "bakery" => "food", "retail" or "grocery" or "wholesale" => "retail", "barber" or "salon" => "beauty",
            "laundry" => "laundry", "repair" or "professional" or "education" => "services", _ => "more",
        };
        string[] off = industry switch
        {
            "food" => [], "retail" or "beauty" or "services" => ["kitchen", "collection", "ingredients"], _ => ["kitchen", "ingredients"],
        };
        return Screens.Select(s => s.Key).Where(k => !off.Contains(k)).ToHashSet();
    }

    private static string Icon(string key) => key switch
    {
        "demo" => "PlayCircle", "pos" => "ShoppingCart", "receipts" => "Receipt", "past_sales" => "History", "inventory_expenses" => "Boxes",
        "owner_summary" => "BarChart3", "staff_permissions" => "ShieldCheck", "purchasing" => "Truck", "credit_sales" => "Wallet",
        "profit_reports" => "LineChart", "renewals_backup" => "CloudUpload", _ => "Sparkles",
    };

    private static string Blurb(string key) => key switch
    {
        "demo" => "Try the system with sample data.", "pos" => "Ring up sales and take payment.", "receipts" => "Receipts, returns and closing a shift.",
        "past_sales" => "Look up earlier sales.", "inventory_expenses" => "Basic stock and expenses.", "owner_summary" => "A daily summary for the owner, and data export.",
        "staff_permissions" => "Fine-grained permissions for staff.", "purchasing" => "Purchases, suppliers and stock counts.", "credit_sales" => "Sell on credit and collect later.",
        "profit_reports" => "Profit and commission reports.", "renewals_backup" => "Renewal reminders and cloud backup.", _ => "",
    };

    private static IEnumerable<Def> Catalogue() =>
        Plans.Catalogue.Select(f => new Def(f.Key, f.En, Icon(f.Key), Blurb(f.Key), "plan", Plans.Base.Contains(f.Key))).Concat(Screens);

    public static void MapMaintenanceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sa").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdminEndpoints.Role));

        g.MapGet("/features", () => Results.Ok(Catalogue().Select(d => new
        {
            key = d.Key, label = d.Label, icon = d.Icon, blurb = d.Blurb, scope = d.Scope, core = d.Core,
        })));
        g.MapGet("/features/by-type", async (ControlStore control, CancellationToken ct) =>
        {
            var menus = await MenusAsync(control, ct);
            var planKeys = Plans.Catalogue.Select(f => f.Key).ToList();
            return Results.Ok(Keep(Types.ToDictionary(t => t.Label, t => menus[t.Code].Concat(planKeys).ToList())));
        });
        g.MapGet("/features/matrix", MatrixAsync);
        g.MapGet("/features/orphans", async (string? type, string? plan, ControlStore control, CancellationToken ct) =>
        {
            /* A plan pays for plan features only, which every type allows; screens come from the type. Nothing can be orphaned. */
            await Task.CompletedTask;
            return Results.Ok(Array.Empty<string>());
        });
        g.MapPut("/features/types/{type}", SaveTypeAsync);
        g.MapPut("/features/plans/{code}", SavePlanAsync);

        g.MapGet("/devices", (ControlStore control, CancellationToken ct) => DevicesAsync(control, null, ct));
        g.MapGet("/clients/{id:long}/hardware", (long id, ControlStore control, CancellationToken ct) => DevicesAsync(control, id, ct));
        g.MapGet("/devices/warranty", async (int? days, ControlStore control, CancellationToken ct) =>
        {
            var list = await ListAsync(control, null, ct);
            var limit = days ?? 90;
            return Results.Ok(list.Where(d => d.Status != "retired" && d.WarrantyEndsOn is not null)
                .Select(d => new { device = d, left = (int)Math.Round((d.WarrantyEndsOn!.Value.ToDateTime(TimeOnly.MinValue) - DateTime.UtcNow.Date).TotalDays) })
                .Where(x => x.left <= limit).OrderBy(x => x.left).Select(x => Shape(x.device, x.left)));
        });
        g.MapGet("/devices/{id}/history", HistoryAsync);
        g.MapPost("/devices", SaveDeviceAsync);
        g.MapPost("/devices/{id}/status", MoveAsync);
    }

    /* ══════════════════════════════════════ features ══ */

    /// <summary>Each type's screens: its saved menu, else the recommendation.</summary>
    private static async Task<Dictionary<string, List<string>>> MenusAsync(ControlStore control, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var rows = (await control.Query(c).Query("control.type_menu").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => ((string)r["business_type"]!).ToLowerInvariant(), r => r["menu_json"] as string);
        var outp = new Dictionary<string, List<string>>();
        foreach (var (code, _) in Types)
        {
            var on = Recommended(code);
            if (rows.TryGetValue(code, out var json) && json is not null && JsonNode.Parse(json) is JsonObject menu)
                foreach (var (k, v) in menu)
                    if (v is JsonValue jv && jv.TryGetValue<bool>(out var b)) { if (b) on.Add(k); else on.Remove(k); }
            outp[code] = Screens.Select(s => s.Key).Where(on.Contains).ToList();
        }
        return outp;
    }

    private static string? TypeCode(string label) =>
        Types.FirstOrDefault(t => string.Equals(t.Label, label, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Code, label, StringComparison.OrdinalIgnoreCase)).Code;

    private static async Task<IResult> MatrixAsync(ControlStore control, CancellationToken ct)
    {
        var menus = await MenusAsync(control, ct);
        await using var c = await control.OpenAsync(ct);
        var plans = (await control.Query(c).Query("control.plan").OrderBy("sort").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var outp = new Dictionary<string, Dictionary<string, object>>();
        foreach (var (code, label) in Types)
        {
            var perPlan = new Dictionary<string, object>();
            foreach (var p in plans)
            {
                var keys = PlanKeys(p["feature_keys"] as string);
                var limits = Limits(p["limits_json"] as string);
                var trial = p["is_trial"] is true;
                var monthly = p["monthly_h"] is null ? (long?)null : Convert.ToInt64(p["monthly_h"], CultureInfo.InvariantCulture);
                perPlan[(string)p["code"]!] = new
                {
                    name = p["name"] as string, planFeatures = keys,
                    features = menus[code].Concat(keys).Distinct().ToList(),
                    users = limits.GetValueOrDefault("users"), devices = limits.GetValueOrDefault("devices") ?? limits.GetValueOrDefault("registers"),
                    branches = limits.GetValueOrDefault("branches"),
                    duration = trial ? (p["trial_days"] is null ? 15 : Convert.ToInt32(p["trial_days"], CultureInfo.InvariantCulture)) : 1,
                    durationUnit = trial ? "days" : "months",
                    amountH = trial ? 0 : monthly, annualH = p["annual_h"] is null ? (long?)null : Convert.ToInt64(p["annual_h"], CultureInfo.InvariantCulture),
                    currency = "SAR", status = p["is_active"] is true ? "active" : "inactive",
                    customBilling = !trial && monthly is null, autoRenew = !trial, renewalNoticeDays = 30, trial,
                };
            }
            outp[label] = perPlan;
        }
        return Results.Ok(Keep(outp));
    }

    /* Business types and plan codes are names, not properties: kept as written (the API's JSON settings would lower-case them). */
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonNode? Keep<T>(T value) => JsonSerializer.SerializeToNode(value, Web);

    private static List<string> PlanKeys(string? json)
    {
        var known = Plans.Catalogue.Select(f => f.Key).ToHashSet();
        var keys = string.IsNullOrWhiteSpace(json) ? [] : (JsonSerializer.Deserialize<List<string>>(json) ?? []);
        return Plans.Base.Concat(keys).Where(known.Contains).Distinct().ToList();
    }

    private static Dictionary<string, int?> Limits(string? json)
    {
        var d = new Dictionary<string, int?>();
        if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o) return d;
        foreach (var (k, v) in o) d[k] = v is JsonValue jv && jv.TryGetValue<int>(out var n) ? n : null;
        return d;
    }

    public sealed record TypeBody(List<string>? Features);

    /// <summary>Type features → the type's menu (Ayn → Type menu, read by POSMAIN). Plan features are not part of a type.</summary>
    private static async Task<IResult> SaveTypeAsync(string type, TypeBody body, ControlStore control, ICurrentUser u, HttpContext h, CancellationToken ct)
    {
        var code = TypeCode(type);
        if (code is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["type"] = ["Unknown business type."] });
        var want = (body.Features ?? []).ToHashSet();
        var before = (await MenusAsync(control, ct))[code];
        var menu = new JsonObject();
        foreach (var s in Screens) menu[s.Key] = want.Contains(s.Key);
        await using var c = await control.OpenAsync(ct);
        var values = new Dictionary<string, object?> { ["menu_json"] = menu.ToJsonString(), ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = u.Username };
        var n = await control.Query(c).Query("control.type_menu").Where("business_type", code).UpdateAsync(values, cancellationToken: ct);
        if (n == 0) { values["business_type"] = code; await control.Query(c).Query("control.type_menu").InsertAsync(values, cancellationToken: ct); }
        var after = Screens.Select(s => s.Key).Where(want.Contains).ToList();
        string Names(IEnumerable<string> keys) => string.Join(", ", keys.Select(k => Screens.First(s => s.Key == k).Label));
        var audit = await ConsoleEndpoints.Record(control, null, "type.menu", string.Concat("Type features · ", Types.First(t => t.Code == code).Label),
            Cap(Names(before)), Cap(Names(after)), null, u, h, ct);
        return Results.Ok(new { saved = true, features = after, audit });
    }

    public sealed record PlanFeaturesBody(List<string>? Features, int? Users, int? Devices, int? Branches, string? Status, string? Reason);

    /// <summary>
    /// Plan features → the plan's features and limits (Billing → Plans). Prices stay in Billing → Prices, which keeps
    /// their history. Applies to every business type.
    /// </summary>
    private static async Task<IResult> SavePlanAsync(string code, PlanFeaturesBody body, ControlStore control, ICurrentUser u, HttpContext h, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        var p = (await control.Query(c).Query("control.plan").Where("code", code).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (p is null) return Results.NotFound();
        var errors = new Dictionary<string, string[]>();
        foreach (var (k, v) in new[] { ("users", body.Users), ("devices", body.Devices), ("branches", body.Branches) })
            if (v is < 1 or > 100000) errors[k] = ["At least 1, or empty for unlimited."];
        if (body.Status is not null and not ("active" or "inactive")) errors["status"] = ["active or inactive."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var known = Plans.Catalogue.Select(f => f.Key).ToHashSet();
        var keys = Plans.Base.Concat((body.Features ?? []).Where(known.Contains)).Distinct().ToList();
        var oldKeys = PlanKeys(p["feature_keys"] as string);
        var limits = JsonNode.Parse(p["limits_json"] as string ?? "{}") as JsonObject ?? new JsonObject();
        var oldLimits = limits.ToJsonString();
        limits["users"] = body.Users; limits["branches"] = body.Branches; limits["devices"] = body.Devices;
        if (limits.ContainsKey("registers")) limits["registers"] = body.Devices;
        var active = body.Status is null ? p["is_active"] is true : body.Status == "active";
        await control.Query(c).Query("control.plan").Where("code", code).UpdateAsync(new Dictionary<string, object?>
        {
            ["feature_keys"] = JsonSerializer.Serialize(keys), ["limits_json"] = limits.ToJsonString(), ["is_active"] = active,
        }, cancellationToken: ct);
        var audit = new List<object>();
        string Names(IEnumerable<string> ks) => string.Join(", ", ks.Select(k => Plans.Catalogue.First(f => f.Key == k).En));
        if (!oldKeys.SequenceEqual(keys))
            audit.Add(await ConsoleEndpoints.Record(control, null, "plan.features", $"Plan {code} · features", Cap(Names(oldKeys)), Cap(Names(keys)), body.Reason, u, h, ct));
        if (oldLimits != limits.ToJsonString())
            audit.Add(await ConsoleEndpoints.Record(control, null, "plan.limits", $"Plan {code} · limits", Cap(oldLimits), Cap(limits.ToJsonString()), body.Reason, u, h, ct));
        if ((p["is_active"] is true) != active)
            audit.Add(await ConsoleEndpoints.Record(control, null, "plan.status", $"Plan {code} · status", p["is_active"] is true ? "active" : "inactive", active ? "active" : "inactive", body.Reason, u, h, ct));
        control.Forget();
        return Results.Ok(new { saved = audit.Count > 0, audit });
    }

    private static string? Cap(string? v) => v is { Length: > 400 } ? v[..397] + "…" : v;

    /* ══════════════════════════════════════ hardware register ══ */

    private static readonly Dictionary<string, string[]> Next = new()
    {
        ["available"] = ["assigned", "retired"], ["assigned"] = ["active", "available", "retired"],
        ["active"] = ["suspended", "available", "retired"], ["suspended"] = ["active", "available", "retired"], ["retired"] = [],
    };
    private static bool NeedsClient(string s) => s is "assigned" or "active" or "suspended";

    private sealed record Hw(long Id, string Serial, string Name, string? Manufacturer, string? Model, string? Type, string? Os, string? Mac, string? Imei,
        DateOnly? PurchasedOn, DateOnly? WarrantyEndsOn, string Status, long? ClientId, string? ClientName, string? BranchName, string? TerminalId,
        DateOnly? InstalledOn, string? Notes, DateTime? LastOnlineAt);

    private static string HwId(long id) => "DEV-" + id.ToString(CultureInfo.InvariantCulture);
    private static long? ParseId(string id) => long.TryParse(id.StartsWith("DEV-", StringComparison.OrdinalIgnoreCase) ? id[4..] : id, out var n) ? n : null;
    private static DateOnly? Date(object? v) => v switch { DateTime d => DateOnly.FromDateTime(d), DateOnly d => d, _ => null };

    private static async Task<List<Hw>> ListAsync(ControlStore control, long? tenant, CancellationToken ct, long? only = null)
    {
        await using var c = await control.OpenAsync(ct);
        var q = control.Query(c).Query("control.hardware").OrderByDesc("hardware_id");
        if (tenant is not null) q = q.Where("tenant_id", tenant.Value);
        if (only is not null) q = q.Where("hardware_id", only.Value);
        var rows = (await q.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
        var names = (await control.Query(c).Query("control.tenant").Select("tenant_id", "name").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(r => Convert.ToInt64(r["tenant_id"], CultureInfo.InvariantCulture), r => r["name"] as string);
        /* Last seen online: the till it is paired with (control.device_health). */
        var terminals = rows.Select(r => r["terminal_id"] as string).Where(t => t is not null).Distinct().ToArray();
        var seen = terminals.Length == 0 ? new Dictionary<string, DateTime>() :
            (await control.Query(c).Query("control.device_health").WhereIn("device_id", terminals).Select("device_id", "last_seen_utc").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().GroupBy(r => (string)r["device_id"]!).ToDictionary(g => g.Key, g => g.Max(r => (DateTime)r["last_seen_utc"]!));
        return rows.Select(r =>
        {
            long? tid = r["tenant_id"] is null ? null : Convert.ToInt64(r["tenant_id"], CultureInfo.InvariantCulture);
            var term = r["terminal_id"] as string;
            return new Hw(Convert.ToInt64(r["hardware_id"], CultureInfo.InvariantCulture), (string)r["serial"]!, (string)r["name"]!, r["manufacturer"] as string,
                r["model"] as string, r["device_type"] as string, r["os"] as string, r["mac_address"] as string, r["imei"] as string,
                Date(r["purchased_on"]), Date(r["warranty_ends_on"]), (string)r["status"]!, tid, tid is null ? null : names.GetValueOrDefault(tid.Value),
                r["branch_name"] as string, term, Date(r["installed_on"]), r["notes"] as string,
                term is not null && seen.TryGetValue(term, out var at) ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null);
        }).ToList();
    }

    private static object Shape(Hw d, int? daysOfWarranty = null)
    {
        static string? D(DateOnly? v) => v?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var months = d.PurchasedOn is { } p && d.WarrantyEndsOn is { } w ? (int)Math.Round((w.DayNumber - p.DayNumber) / 30.0) : (int?)null;
        return new
        {
            id = HwId(d.Id), serial = d.Serial, name = d.Name, manufacturer = d.Manufacturer, model = d.Model, type = d.Type, os = d.Os,
            macAddress = d.Mac, imei = d.Imei, purchasedOn = D(d.PurchasedOn), warrantyEndsOn = D(d.WarrantyEndsOn), warrantyMonths = months,
            status = d.Status, clientId = d.ClientId?.ToString(CultureInfo.InvariantCulture), clientName = d.ClientName, branchId = (string?)null, branchName = d.BranchName,
            terminalId = d.TerminalId, installedOn = D(d.InstalledOn), lastOnlineAt = d.LastOnlineAt, notes = d.Notes ?? "", daysOfWarranty,
        };
    }

    private static async Task<IResult> DevicesAsync(ControlStore control, long? tenant, CancellationToken ct) =>
        Results.Ok((await ListAsync(control, tenant, ct)).Select(d => Shape(d)));

    private static async Task<IResult> HistoryAsync(string id, ControlStore control, CancellationToken ct)
    {
        if (ParseId(id) is not { } n) return Results.NotFound();
        await using var c = await control.OpenAsync(ct);
        var rows = await control.Query(c).Query("control.hardware_event").Where("hardware_id", n).OrderByDesc("event_id").Limit(200).GetAsync(cancellationToken: ct);
        return Results.Ok(rows.Cast<IDictionary<string, object?>>().Select(r => new
        {
            at = DateTime.SpecifyKind((DateTime)r["at_utc"]!, DateTimeKind.Utc), @event = r["event"] as string, detail = r["detail"] as string, by = r["actor"] as string,
        }));
    }

    private static async Task Event(ControlStore control, long id, string ev, string? detail, string actor, CancellationToken ct)
    {
        await using var c = await control.OpenAsync(ct);
        await control.Query(c).Query("control.hardware_event").InsertAsync(new Dictionary<string, object?>
        {
            ["hardware_id"] = id, ["event"] = ev, ["detail"] = Cap(detail), ["actor"] = actor, ["at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);
    }

    private static string? S(JsonObject b, string k, int max) =>
        b[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? (s.Trim().Length > max ? s.Trim()[..max] : s.Trim()) : null;

    /// <summary>Add or change a device. Its state changes go through /status (the lifecycle), except on creation.</summary>
    private static async Task<IResult> SaveDeviceAsync(JsonObject b, ControlStore control, ICurrentUser u, HttpContext h, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var serial = S(b, "serial", 60)?.ToUpperInvariant();
        var name = S(b, "name", 160);
        var mac = S(b, "macAddress", 17)?.ToUpperInvariant();
        var imei = S(b, "imei", 15);
        DateOnly? Day(string k) => S(b, k, 10) is { } s && DateOnly.TryParseExact(s, "yyyy-MM-dd", out var d) ? d : null;
        var purchased = Day("purchasedOn"); var warranty = Day("warrantyEndsOn"); var installed = Day("installedOn");
        if (serial is null) errors["serial"] = ["A serial number is required."];
        if (name is null) errors["name"] = ["A name is required."];
        if (mac is not null && !Regex.IsMatch(mac, "^([0-9A-F]{2}:){5}[0-9A-F]{2}$")) errors["macAddress"] = ["A MAC address looks like A4:B2:19:C4:7E:01."];
        if (imei is not null && !Regex.IsMatch(imei, @"^\d{15}$")) errors["imei"] = ["An IMEI is 15 digits."];
        if (purchased is not null && warranty is not null && warranty < purchased) errors["warrantyEndsOn"] = ["Warranty ends before it was bought."];
        long? tenant = b["clientId"]?.ToString() is { Length: > 0 } cs && long.TryParse(cs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tn) ? tn : null;
        var existingId = S(b, "id", 30) is { } ids ? ParseId(ids) : null;
        var existing = existingId is null ? null : (await ListAsync(control, null, ct, existingId)).FirstOrDefault();
        var status = existing?.Status ?? S(b, "status", 20) ?? "available";
        if (!Next.ContainsKey(status)) errors["status"] = ["Unknown status."];
        /* Picking a client for a device in stock gives it to them: it becomes assigned. A retired one stays out of service. */
        var assigning = status == "available" && tenant is not null;
        if (assigning) status = "assigned";
        if (NeedsClient(status) && tenant is null) errors["clientId"] = ["A device that is assigned or active belongs to a client."];
        if (status == "retired") tenant = null;
        await using var c = await control.OpenAsync(ct);
        if (tenant is not null && !await control.Query(c).Query("control.tenant").Where("tenant_id", tenant.Value).ExistsAsync())
            errors["clientId"] = ["That client does not exist."];
        if (serial is not null && await control.Query(c).Query("control.hardware").Where("serial", serial)
                .When(existing is not null, q => q.Where("hardware_id", "<>", existing!.Id)).ExistsAsync())
            errors["serial"] = ["Another device already has this serial number."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var now = DateTime.UtcNow;
        var values = new Dictionary<string, object?>
        {
            ["serial"] = serial, ["name"] = name, ["manufacturer"] = S(b, "manufacturer", 80), ["model"] = S(b, "model", 80), ["device_type"] = S(b, "type", 40),
            ["os"] = S(b, "os", 60), ["mac_address"] = mac, ["imei"] = imei, ["purchased_on"] = purchased?.ToDateTime(TimeOnly.MinValue),
            ["warranty_ends_on"] = warranty?.ToDateTime(TimeOnly.MinValue), ["tenant_id"] = tenant, ["branch_name"] = tenant is null ? null : S(b, "branchName", 160),
            ["terminal_id"] = tenant is null ? null : S(b, "terminalId", 64), ["installed_on"] = installed?.ToDateTime(TimeOnly.MinValue),
            ["notes"] = S(b, "notes", 1000), ["updated_at_utc"] = now, ["updated_by"] = u.Username,
        };
        long id;
        if (existing is null)
        {
            values["status"] = status; values["created_at_utc"] = now;
            id = await control.Query(c).Query("control.hardware").InsertGetIdAsync<long>(values, cancellationToken: ct);
            await Event(control, id, "Received into stock", serial, u.Username, ct);
            if (tenant is not null) await Event(control, id, "Assigned to client", values["branch_name"] as string, u.Username, ct);
            await ConsoleEndpoints.Record(control, tenant, "device.add", $"Device added · {name}", null, serial, null, u, h, ct);
        }
        else
        {
            id = existing.Id;
            if (assigning) values["status"] = "assigned";
            await control.Query(c).Query("control.hardware").Where("hardware_id", id).UpdateAsync(values, cancellationToken: ct);
            if (assigning) await Event(control, id, "Assigned to client", values["branch_name"] as string, u.Username, ct);
            var changed = new List<string>();
            void Diff(string label, string? a, string? z) { if ((a ?? "") != (z ?? "")) changed.Add($"{label}: {a ?? "—"} → {z ?? "—"}"); }
            Diff("Serial", existing.Serial, serial); Diff("Name", existing.Name, name); Diff("MAC", existing.Mac, mac); Diff("IMEI", existing.Imei, imei);
            Diff("Warranty", existing.WarrantyEndsOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), warranty?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Diff("Client", existing.ClientId?.ToString(CultureInfo.InvariantCulture), tenant?.ToString(CultureInfo.InvariantCulture));
            Diff("Branch", existing.BranchName, values["branch_name"] as string);
            if (changed.Count > 0)
            {
                await Event(control, id, "Details changed", string.Join("; ", changed), u.Username, ct);
                await ConsoleEndpoints.Record(control, tenant ?? existing.ClientId, "device.save", $"Device changed · {name}", null, Cap(string.Join("; ", changed)), null, u, h, ct);
            }
        }
        return Results.Ok(Shape((await ListAsync(control, null, ct, id)).First()));
    }

    public sealed record MoveBody(string? To, string? Reason);

    private static async Task<IResult> MoveAsync(string id, MoveBody body, ControlStore control, ICurrentUser u, HttpContext h, CancellationToken ct)
    {
        if (ParseId(id) is not { } n || (await ListAsync(control, null, ct, n)).FirstOrDefault() is not { } d) return Results.NotFound();
        var to = body.To ?? "";
        if (!Next.GetValueOrDefault(d.Status, []).Contains(to))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = [$"A {d.Status} device cannot become {to}."] });
        if (NeedsClient(to) && d.ClientId is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["to"] = ["Assign the device to a client first (Edit)."] });
        if (to is "suspended" or "retired" && string.IsNullOrWhiteSpace(body.Reason))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = ["Say why."] });
        var values = new Dictionary<string, object?> { ["status"] = to, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = u.Username };
        /* Back to stock or out of service: no longer at a client. */
        if (to is "available" or "retired") { values["tenant_id"] = null; values["branch_name"] = null; values["terminal_id"] = null; }
        if (to == "active" && d.InstalledOn is null) values["installed_on"] = DateTime.UtcNow.Date;
        await using (var c = await control.OpenAsync(ct))
            await control.Query(c).Query("control.hardware").Where("hardware_id", n).Where("status", d.Status).UpdateAsync(values, cancellationToken: ct);
        var label = char.ToUpperInvariant(to[0]) + to[1..];
        await Event(control, n, label, body.Reason ?? d.ClientName, u.Username, ct);
        await ConsoleEndpoints.Record(control, d.ClientId, "device.status", $"Device {label.ToLowerInvariant()} · {d.Name}", d.Status, to, body.Reason, u, h, ct);
        return Results.Ok(Shape((await ListAsync(control, null, ct, n)).First()));
    }
}
