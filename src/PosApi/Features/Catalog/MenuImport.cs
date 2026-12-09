using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Features.Settings;
using PosApi.Tenancy;

namespace PosApi.Features.Catalog;

public sealed record MenuPhoto(string? MediaType, string? DataBase64, string? Name);
public sealed record ReadPhotosBody(List<MenuPhoto>? Images, string? Hint);
public sealed record AiSettingsBody(string? ApiKey, string? Model, bool? Clear);

/// <summary>
/// Menu import, the part that needs the server: reading photos of a printed menu with Claude vision (Arabic + English,
/// sections → categories, prices). Nothing is saved here. POSMAIN shows the rows for checking, matches them against
/// the catalog (SKU/barcode, then name), asks overwrite or skip, and saves through the normal catalog endpoints.
/// The Anthropic key is set once in Ayn → Settings → AI and kept encrypted in the control database.
/// </summary>
public static class MenuImport
{
    public const string KeySetting = "ai.anthropic_key_enc", ModelSetting = "ai.model", DefaultModel = "claude-sonnet-5-5";
    private const string Purpose = "ai";
    public const int MaxImages = 4, MaxImageBytes = 5 * 1024 * 1024;
    private static readonly string[] Media = ["image/jpeg", "image/png", "image/webp", "image/gif"];

    public static void MapMenuImport(this IEndpointRouteBuilder app)
    {
        var sa = app.MapGroup("/api/sa/settings/ai").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        sa.MapGet("", async (ControlStore control, CancellationToken ct) => Results.Ok(await StateAsync(control, ct)));
        sa.MapPut("", async (AiSettingsBody b, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (b.Clear == true) await PlatformSettings.SetAsync(control, KeySetting, null, u.Username, ct);
            else if (!string.IsNullOrWhiteSpace(b.ApiKey))
            {
                var key = b.ApiKey.Trim();
                if (!key.StartsWith("sk-ant-", StringComparison.Ordinal) || key.Length < 30)
                    return Results.Json(new { code = "validation_failed", field = "apiKey", message = "That does not look like an Anthropic API key (it starts with sk-ant-).", messageEn = "That does not look like an Anthropic API key (it starts with sk-ant-)." }, statusCode: 422);
                await PlatformSettings.SetAsync(control, KeySetting, SecretBox.Protect(key, control.Configuration, Purpose), u.Username, ct);
            }
            if (b.Model is { } m)
            {
                m = m.Trim();
                if (m.Length is 0 or > 80 || !m.StartsWith("claude-", StringComparison.Ordinal))
                    return Results.Json(new { code = "validation_failed", field = "model", message = "Model names start with claude-.", messageEn = "Model names start with claude-." }, statusCode: 422);
                await PlatformSettings.SetAsync(control, ModelSetting, m, u.Username, ct);
            }
            return Results.Ok(await StateAsync(control, ct));
        });

        var g = app.MapGroup("/api/catalog/import").WithTags("Catalog").RequireAuthorization().RequireRateLimiting("standard");
        g.MapGet("/capabilities", async (ControlStore control, CancellationToken ct) =>
            Results.Ok(new { photos = await KeyAsync(control, ct) is not null, maxImages = MaxImages }))
            .RequireAuthorization(PermissionPolicy.For("products.create"));
        g.MapPost("/read-photos", ReadPhotosAsync).RequireAuthorization(PermissionPolicy.For("products.create"))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32L * 1024 * 1024));
    }

    private static async Task<object> StateAsync(ControlStore control, CancellationToken ct)
    {
        var key = await KeyAsync(control, ct);
        return new { keySet = key is not null, keyEnd = key is null ? null : key[^4..], model = await PlatformSettings.GetAsync(control, ModelSetting, ct) ?? DefaultModel, defaultModel = DefaultModel };
    }

    private static async Task<string?> KeyAsync(ControlStore control, CancellationToken ct)
    {
        var enc = await PlatformSettings.GetAsync(control, KeySetting, ct);
        if (string.IsNullOrEmpty(enc)) return null;
        try { return SecretBox.Unprotect(enc, control.Configuration, Purpose); } catch (Exception) { return null; }
    }

    private static IResult Fail(int status, string code, string en, string ar) =>
        Results.Json(new { code, message = en, messageEn = en, messageAr = ar }, statusCode: status);

    private static async Task<IResult> ReadPhotosAsync(ReadPhotosBody body, ControlStore control, IHttpClientFactory http, ILoggerFactory logs, CancellationToken ct)
    {
        var log = logs.CreateLogger("MenuImport");
        var images = body.Images ?? [];
        if (images.Count == 0) return Fail(422, "no_images", "Add at least one photo of the menu.", "أضف صورة واحدة على الأقل للقائمة.");
        if (images.Count > MaxImages) return Fail(422, "too_many_images", $"Up to {MaxImages} photos at a time.", $"حتى {MaxImages} صور في المرة.");
        var key = await KeyAsync(control, ct);
        if (key is null) return Fail(409, "photos_not_enabled", "Reading menu photos is not switched on for this platform yet. Use the Excel file, or ask Nazad support.", "قراءة صور القائمة غير مفعلة بعد. استخدم ملف Excel أو تواصل مع دعم نزاد.");
        var content = new JsonArray();
        foreach (var img in images)
        {
            var media = (img.MediaType ?? "").ToLowerInvariant();
            if (!Media.Contains(media)) return Fail(422, "bad_image", $"\"{img.Name}\" is not a photo (JPEG, PNG or WebP).", $"\"{img.Name}\" ليست صورة (JPEG أو PNG أو WebP).");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(img.DataBase64 ?? ""); } catch (FormatException) { return Fail(422, "bad_image", $"\"{img.Name}\" could not be read.", $"تعذرت قراءة \"{img.Name}\"."); }
            if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return Fail(422, "image_too_large", $"\"{img.Name}\" is larger than 5 MB.", $"\"{img.Name}\" أكبر من 5 ميجابايت.");
            content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = media, ["data"] = img.DataBase64 } });
        }
        content.Add(new JsonObject { ["type"] = "text", ["text"] = Prompt + (string.IsNullOrWhiteSpace(body.Hint) ? "" : "\n\nAbout this business: " + body.Hint.Trim()[..Math.Min(200, body.Hint.Trim().Length)]) });
        var model = await PlatformSettings.GetAsync(control, ModelSetting, ct) ?? DefaultModel;
        var request = new JsonObject
        {
            ["model"] = model, ["max_tokens"] = 16000,
            ["tools"] = new JsonArray(JsonNode.Parse(ToolSchema)),
            ["tool_choice"] = new JsonObject { ["type"] = "tool", ["name"] = "menu_items" },
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
        };
        var watch = Stopwatch.StartNew();
        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(150);
        var baseUrl = (Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") ?? "https://api.anthropic.com").TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/v1/messages")
        { Content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Add("x-api-key", key);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        HttpResponseMessage res;
        try { res = await client.SendAsync(req, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Menu photo read: no answer from the AI service.");
            return Fail(502, "ai_unreachable", "The photo reader did not answer. Try again in a minute, or use the Excel file.", "لم يستجب قارئ الصور. حاول بعد دقيقة أو استخدم ملف Excel.");
        }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("Menu photo read refused: {Status} {Body}", (int)res.StatusCode, text.Length > 300 ? text[..300] : text);
                return (int)res.StatusCode switch
                {
                    401 or 403 => Fail(502, "ai_key_refused", "The photo reader's key was refused. Ask Nazad support to check Ayn → Settings → AI.", "رُفض مفتاح قارئ الصور. اطلب من دعم نزاد التحقق من الإعدادات."),
                    429 or 529 => Fail(503, "ai_busy", "The photo reader is busy. Try again in a minute.", "قارئ الصور مشغول. حاول بعد دقيقة."),
                    _ => Fail(502, "ai_failed", "The photo could not be read. Try a clearer photo, or use the Excel file.", "تعذرت قراءة الصورة. جرب صورة أوضح أو استخدم ملف Excel."),
                };
            }
            JsonNode? input = null; long inTok = 0, outTok = 0; string? stop = null;
            try
            {
                var doc = JsonNode.Parse(text);
                stop = doc?["stop_reason"]?.GetValue<string>();
                inTok = doc?["usage"]?["input_tokens"]?.GetValue<long>() ?? 0; outTok = doc?["usage"]?["output_tokens"]?.GetValue<long>() ?? 0;
                input = doc?["content"]?.AsArray().FirstOrDefault(c => c?["type"]?.GetValue<string>() == "tool_use")?["input"];
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { log.LogWarning(ex, "Menu photo read: answer not understood."); }
            var items = new JsonArray();
            foreach (var it in input?["items"]?.AsArray() ?? [])
            {
                if (it is not JsonObject o) continue;
                string S(string k) => (o[k] as JsonValue)?.ToString().Trim() ?? "";
                if (S("name_en").Length == 0 && S("name_ar").Length == 0) continue;
                var price = o["price"] is JsonValue pv && pv.TryGetValue<double>(out var pd) && pd >= 0 ? Math.Round(pd, 2) : (double?)null;
                items.Add(new JsonObject
                {
                    ["categoryEn"] = S("category_en"), ["categoryAr"] = S("category_ar"), ["nameEn"] = S("name_en"), ["nameAr"] = S("name_ar"),
                    ["description"] = S("description"), ["price"] = price, ["page"] = o["photo"] is JsonValue ph && ph.TryGetValue<int>(out var pn) ? pn : 1,
                    ["translated"] = new JsonArray((o["translated"]?.AsArray() ?? []).Select(x => (JsonNode?)JsonValue.Create(x?.ToString())).ToArray()),
                    ["unclear"] = o["unclear"] is JsonValue u && u.TryGetValue<bool>(out var ub) && ub,
                });
            }
            log.LogInformation("Menu photos read: {Images} photo(s), {Items} items, {In}/{Out} tokens, {Ms} ms, model {Model}.", images.Count, items.Count, inTok, outTok, watch.ElapsedMilliseconds, model);
            return Results.Ok(new
            {
                items, currency = (input?["currency"] as JsonValue)?.ToString(), notes = (input?["notes"] as JsonValue)?.ToString(),
                cut = stop == "max_tokens", ms = watch.ElapsedMilliseconds,
            });
        }
    }

    private const string Prompt = """
        These are photos of a printed menu or price list from a business in Saudi Arabia. Read every item on them and return them with the menu_items tool.
        Rules:
        - One entry per item and price. An item with several sizes or prices (Small / Large, half / full) becomes one entry per size, with the size added to both names, e.g. "Latte (Large)" / "لاتيه (كبير)".
        - category_en / category_ar = the section heading the item sits under, as printed. No heading: leave empty.
        - Names exactly as printed, in both languages when both are printed. When only one language is printed, write the other yourself and list that field in "translated" (e.g. ["name_ar"], ["category_en"]).
        - price = the number only, in the menu's currency (normally SAR). No price printed: leave it out.
        - description = the short line under the name, if any (one language is enough).
        - photo = which photo (1, 2, …) the item is on.
        - unclear = true when you could not read the name or price with confidence.
        - Do not invent items, prices or sections. Skip headings, offers text, phone numbers and logos.
        """;

    private const string ToolSchema = """
        {"name":"menu_items","description":"Every item read from the menu photos.","input_schema":{"type":"object","required":["items"],"properties":{
          "currency":{"type":"string","description":"Currency printed on the menu, e.g. SAR"},
          "notes":{"type":"string","description":"Anything the person should know, e.g. a photo was blurry or cut off"},
          "items":{"type":"array","items":{"type":"object","required":["name_en","name_ar"],"properties":{
            "category_en":{"type":"string"},"category_ar":{"type":"string"},
            "name_en":{"type":"string"},"name_ar":{"type":"string"},
            "description":{"type":"string"},"price":{"type":"number"},"photo":{"type":"integer"},
            "translated":{"type":"array","items":{"type":"string","enum":["name_en","name_ar","category_en","category_ar"]}},
            "unclear":{"type":"boolean"}}}}}}}
        """;
}
