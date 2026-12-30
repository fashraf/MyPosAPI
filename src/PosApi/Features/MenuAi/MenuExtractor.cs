using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PosApi.Features.MenuAi;

/// <summary>One answer from Claude for one file, with what it cost.</summary>
public sealed record Extraction(bool Ok, string? ErrorCode, string? Error, bool Retryable, JsonObject? Raw, long InputTokens, long OutputTokens,
    long CacheRead, long CacheWrite, long Ms, string? RequestId, bool Cut);

/// <summary>
/// Reads one menu file (photo or PDF) with Claude and turns the answer into the import document every method shares:
/// categories (optional) → items (product or service) → variants (free labels, each with its own price). Nothing here
/// saves to the catalog. The model is told not to invent anything and to say which fields it is unsure of.
/// </summary>
public static partial class MenuExtractor
{
    public const int MaxOutputTokens = 32000;
    private const int PromptTokens = 2500, TokensPerImage = 3500, TokensPerPdfPage = 4500;

    /* ------------------------------------------------------------------ file checks */

    public sealed record FileCheck(bool Ok, string? Code, string? En, string? Ar, string MediaType, int Pages, string Ext);

    /// <summary>Checks the bytes themselves (not just the name): type, size, PDF pages. The name is cleaned for storage.</summary>
    public static FileCheck Check(byte[] bytes, string? name, AiMenuConfig cfg)
    {
        var ext = Path.GetExtension(name ?? "").TrimStart('.').ToLowerInvariant();
        string? media = Sniff(bytes);
        FileCheck Bad(string code, string en, string ar) => new(false, code, en, ar, media ?? "", 0, ext);
        if (bytes.Length == 0) return Bad("empty_file", "The file is empty.", "الملف فارغ.");
        if (media is null) return Bad("bad_type", "Only JPG, PNG, WEBP photos and PDF files can be read.", "يمكن قراءة صور JPG وPNG وWEBP وملفات PDF فقط.");
        var kind = media == "application/pdf" ? "pdf" : media == "image/png" ? "png" : media == "image/webp" ? "webp" : "jpg";
        var allowed = cfg.Formats.Select(f => f.ToLowerInvariant()).ToHashSet();
        if (!allowed.Contains(kind) && !(kind == "jpg" && allowed.Contains("jpeg")))
            return Bad("format_off", $"{kind.ToUpperInvariant()} files are not accepted at the moment.", $"ملفات {kind.ToUpperInvariant()} غير مقبولة حاليًا.");
        if (ext.Length > 0 && ext != kind && !(kind == "jpg" && ext == "jpeg"))
            return Bad("type_mismatch", $"The file is named .{ext} but is really {kind.ToUpperInvariant()}. Rename it or export it again.", $"اسم الملف .{ext} لكنه فعليًا {kind.ToUpperInvariant()}.");
        if (bytes.Length > cfg.MaxFileMb * 1024L * 1024L)
            return Bad("file_too_large", $"Files can be up to {cfg.MaxFileMb} MB.", $"الحد الأقصى لحجم الملف {cfg.MaxFileMb} ميجابايت.");
        var pages = kind == "pdf" ? PdfPages(bytes) : 1;
        if (kind == "pdf" && pages == 0) return Bad("bad_pdf", "This PDF could not be opened.", "تعذر فتح ملف PDF.");
        if (pages > cfg.MaxPdfPages) return Bad("too_many_pages", $"PDFs can have up to {cfg.MaxPdfPages} pages (this one has {pages}).", $"الحد الأقصى {cfg.MaxPdfPages} صفحة (هذا الملف {pages}).");
        return new(true, null, null, null, media, pages, kind);
    }

    public static string? Sniff(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "image/webp";
        if (b.Length >= 5 && b[0] == '%' && b[1] == 'P' && b[2] == 'D' && b[3] == 'F' && b[4] == '-') return "application/pdf";
        return null;
    }

    /// <summary>Counts page objects. Good enough to enforce a limit; a broken PDF gives 0.</summary>
    public static int PdfPages(byte[] b)
    {
        var text = Encoding.Latin1.GetString(b);
        if (!text.Contains("%%EOF", StringComparison.Ordinal)) return 0;
        var count = PageRegex().Matches(text).Count;
        return count == 0 ? 1 : count;
    }

    [GeneratedRegex(@"/Type\s*/Page(?![a-zA-Z])")]
    private static partial Regex PageRegex();

    public static string SafeName(string? name)
    {
        var n = Path.GetFileName(name ?? "menu");
        n = UnsafeChars().Replace(n, "_").Trim('.', ' ', '_');
        if (n.Length == 0) n = "menu";
        return n.Length > 120 ? n[^120..] : n;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}._ -]")]
    private static partial Regex UnsafeChars();

    public static int EstimateInputTokens(string media, int pages) => PromptTokens + (media == "application/pdf" ? pages * TokensPerPdfPage : TokensPerImage);

    /* ------------------------------------------------------------------ the call */

    public static async Task<Extraction> ReadAsync(HttpClient client, string key, string model, byte[] bytes, string media, string importType, string? rules, CancellationToken ct)
    {
        var b64 = Convert.ToBase64String(bytes);
        var block = media == "application/pdf"
            ? new JsonObject { ["type"] = "document", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = media, ["data"] = b64 } }
            : new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = media, ["data"] = b64 } };
        var ask = importType == "service"
            ? "This file is a price list of SERVICES (e.g. a laundry, car wash, barber, salon). Set kind = \"service\" unless an entry is clearly a physical product for sale."
            : "This file is a menu or price list of PRODUCTS (e.g. food, drinks, goods). Set kind = \"product\" unless an entry is clearly a service.";
        var system = new JsonArray(new JsonObject
        {
            ["type"] = "text", ["text"] = Prompt + (string.IsNullOrWhiteSpace(rules) ? "" : "\n\nExtra rules from the platform:\n" + rules.Trim()),
            ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
        });
        var request = new JsonObject
        {
            ["model"] = model, ["max_tokens"] = MaxOutputTokens, ["system"] = system,
            ["tools"] = new JsonArray(JsonNode.Parse(ToolSchema)),
            ["tool_choice"] = new JsonObject { ["type"] = "tool", ["name"] = "menu_extraction" },
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user", ["content"] = new JsonArray(block, new JsonObject { ["type"] = "text", ["text"] = ask + " Read every entry and return it with the menu_extraction tool." }),
            }),
        };
        var watch = Stopwatch.StartNew();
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
            return new(false, "ai_unreachable", "The AI service did not answer.", true, null, 0, 0, 0, 0, watch.ElapsedMilliseconds, null, false);
        }
        using (res)
        {
            var requestId = res.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                var code = (int)res.StatusCode;
                var (c, en, retry) = code switch
                {
                    401 or 403 => ("ai_key_refused", "Reading the file is not available right now (platform setting). Try again later, or use Excel.", false),
                    429 or 529 or 503 => ("ai_busy", "The AI service is busy.", true),
                    >= 500 => ("ai_failed", "The AI service had an error.", true),
                    _ => ("ai_rejected", "The AI service could not read this file.", false),
                };
                return new(false, c, en, retry, null, 0, 0, 0, 0, watch.ElapsedMilliseconds, requestId, false);
            }
            try
            {
                var doc = JsonNode.Parse(text);
                var usage = doc?["usage"];
                long U(string k) => usage?[k] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
                var input = doc?["content"]?.AsArray().FirstOrDefault(x => x?["type"]?.GetValue<string>() == "tool_use")?["input"] as JsonObject;
                var cut = doc?["stop_reason"]?.GetValue<string>() == "max_tokens";
                if (input is null)
                    return new(false, "ai_no_answer", "The AI answer had no menu in it.", false, null, U("input_tokens"), U("output_tokens"), U("cache_read_input_tokens"), U("cache_creation_input_tokens"), watch.ElapsedMilliseconds, requestId, cut);
                return new(true, null, null, false, (JsonObject)input.DeepClone(), U("input_tokens"), U("output_tokens"), U("cache_read_input_tokens"), U("cache_creation_input_tokens"), watch.ElapsedMilliseconds, requestId, cut);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                return new(false, "ai_bad_answer", "The AI answer could not be understood.", true, null, 0, 0, 0, 0, watch.ElapsedMilliseconds, requestId, false);
            }
        }
    }

    /* ------------------------------------------------------------------ normalising */

    /// <summary>Where one validation step stands; written to the upload as the stage moves on.</summary>
    public static readonly string[] Stages = ["uploaded", "queued", "reading", "languages", "categories", "items", "prices", "validating", "preparing", "ready"];

    /// <summary>
    /// Turns the model's answer into the shared import document. Runs real checks only (languages present, categories,
    /// items, prices and sizes), calling <paramref name="stage"/> as each starts. Nothing is invented: a missing value
    /// stays missing and the item is flagged for review.
    /// </summary>
    public static async Task<JsonObject> NormaliseAsync(JsonObject raw, string importType, long uploadId, int fileNo, Func<string, Task> stage, CancellationToken ct)
    {
        var items = raw["items"] as JsonArray ?? [];
        ct.ThrowIfCancellationRequested();
        await stage("languages");
        bool HasArabic(string s) => s.Any(ch => ch is >= '؀' and <= 'ۿ');
        var allText = string.Join(" ", items.Select(i => $"{S(i, "name_en")} {S(i, "name_ar")}"));
        var languages = new JsonArray();
        if (allText.Any(char.IsAsciiLetter)) languages.Add("en");
        if (HasArabic(allText)) languages.Add("ar");

        await stage("categories");
        var categories = new JsonArray();
        var catKeys = new Dictionary<string, string>();
        foreach (var it in items)
        {
            var en = S(it, "category_en"); var ar = S(it, "category_ar");
            if (en.Length == 0 && ar.Length == 0) continue;
            var k = MenuText.Norm(en.Length > 0 ? en : ar);
            if (catKeys.ContainsKey(k)) continue;
            var key = $"c{uploadId}_{catKeys.Count + 1}";
            catKeys[k] = key;
            var translated = Strings(it, "translated").Where(x => x.StartsWith("category_", StringComparison.Ordinal)).Select(x => x == "category_en" ? "nameEn" : "nameAr");
            categories.Add(new JsonObject { ["key"] = key, ["nameEn"] = en, ["nameAr"] = ar, ["translated"] = Arr(translated) });
        }

        await stage("items");
        var outItems = new JsonArray();
        var n = 0;
        foreach (var it in items)
        {
            if (it is not JsonObject o) continue;
            n++;
            var en = S(o, "category_en"); var ar = S(o, "category_ar");
            var catKey = en.Length == 0 && ar.Length == 0 ? null : catKeys[MenuText.Norm(en.Length > 0 ? en : ar)];
            var kind = S(o, "kind") is "service" or "product" ? S(o, "kind") : importType;
            var variants = new JsonArray();
            var vn = 0;
            foreach (var v in o["variants"] as JsonArray ?? [])
            {
                if (v is not JsonObject vo) continue;
                var le = S(vo, "label_en"); var la = S(vo, "label_ar");
                if (le.Length == 0 && la.Length == 0) continue;
                variants.Add(new JsonObject { ["key"] = $"v{++vn}", ["labelEn"] = le, ["labelAr"] = la, ["price"] = Num(vo, "price") });
            }
            var conf = o["confidence"] as JsonObject;
            outItems.Add(new JsonObject
            {
                ["key"] = $"i{uploadId}_{n}", ["categoryKey"] = catKey, ["kind"] = kind,
                ["nameEn"] = S(o, "name_en"), ["nameAr"] = S(o, "name_ar"),
                ["descriptionEn"] = S(o, "description_en"), ["descriptionAr"] = S(o, "description_ar"),
                ["price"] = Num(o, "price"), ["variants"] = variants,
                ["variantGroupEn"] = S(o, "variant_group_en"), ["variantGroupAr"] = S(o, "variant_group_ar"),
                ["originalText"] = S(o, "original_text"), ["page"] = o["page"] is JsonValue pv && pv.TryGetValue<int>(out var p) ? p : 1, ["file"] = fileNo,
                ["translated"] = Arr(Strings(o, "translated").Select(x => x switch { "name_en" => "nameEn", "name_ar" => "nameAr", "description_en" => "descriptionEn", "description_ar" => "descriptionAr", _ => x })),
                ["uncertain"] = Arr(Strings(o, "uncertain_fields").Select(x => x switch { "name_en" => "nameEn", "name_ar" => "nameAr", "category" => "category", "variants" => "variants", _ => x })),
                ["confidence"] = new JsonObject
                {
                    ["name"] = Conf(conf, "name"), ["price"] = Conf(conf, "price"), ["category"] = Conf(conf, "category"), ["overall"] = Conf(conf, "overall"),
                },
                ["possibleCombo"] = o["possible_combo"] is JsonValue pc && pc.TryGetValue<bool>(out var pcb) && pcb,
                ["source"] = "ai",
            });
        }

        await stage("prices");
        foreach (var it in outItems.OfType<JsonObject>())
        {
            var vars = (JsonArray)it["variants"]!;
            /* One price per variant: the base price is the lowest; with one variant only it is just the price. */
            if (vars.Count == 1 && it["price"] is null) { it["price"] = vars[0]!["price"]?.DeepClone(); vars.Clear(); }
        }

        await stage("validating");
        foreach (var it in outItems.OfType<JsonObject>()) Validate(it);

        await stage("preparing");
        return new JsonObject
        {
            ["schemaVersion"] = AiMenuSettings.SchemaVersion, ["currency"] = S(raw, "currency") is { Length: > 0 } cur ? cur : "SAR",
            ["notes"] = S(raw, "notes"), ["languages"] = languages, ["categories"] = categories, ["items"] = outItems,
        };
    }

    /// <summary>Sets an item's status and missing fields. Used after reading and again on the person's edits.</summary>
    public static void Validate(JsonObject it)
    {
        var missing = new JsonArray();
        var en = S(it, "nameEn"); var ar = S(it, "nameAr");
        if (en.Length == 0) missing.Add("nameEn");
        if (ar.Length == 0) missing.Add("nameAr");
        var vars = it["variants"] as JsonArray ?? [];
        var price = Num(it, "price");
        if (vars.Count == 0 && price is null) missing.Add("price");
        foreach (var v in vars.OfType<JsonObject>()) if (Num(v, "price") is null) { missing.Add("variants"); break; }
        it["missing"] = missing;
        var uncertain = (it["uncertain"] as JsonArray)?.Count ?? 0;
        var overall = it["confidence"]?["overall"] is JsonValue c && c.TryGetValue<double>(out var d) ? d : (double?)null;
        it["status"] = en.Length == 0 && ar.Length == 0 ? "failed"
            : missing.Count > 0 || uncertain > 0 || (overall is { } o && o < 0.7) || ((it["translated"] as JsonArray)?.Count ?? 0) > 0 ? "review" : "ok";
    }

    internal static string S(JsonNode? o, string k) => (o?[k] as JsonValue)?.ToString().Trim() ?? "";

    internal static double? Num(JsonNode? o, string k) =>
        o?[k] is JsonValue v && (v.TryGetValue<double>(out var d) || double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) && d >= 0 ? Math.Round(d, 2) : null;

    private static double? Conf(JsonObject? c, string k) => c?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? Math.Clamp(Math.Round(d, 2), 0, 1) : null;
    private static IEnumerable<string> Strings(JsonNode? o, string k) => (o?[k] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0);
    private static JsonArray Arr(IEnumerable<string> v) => new(v.Distinct().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    private const string Prompt = """
        You read printed menus and price lists for businesses in Saudi Arabia (restaurants, cafés, shops, laundries, car washes, barbers, salons and others) and return every entry with the menu_extraction tool.

        Rules:
        - Never invent anything: no items, prices, sizes, sections or descriptions that are not printed. When a value is not printed, leave it out and add the field to uncertain_fields.
        - One entry per item or service. When an item has several options with their own prices (sizes like Small / Large, or types like Shirt / Suit, Sedan / SUV, Adult / Child), keep ONE entry and list each option in variants with its own price. Do not make separate entries per option. Use the labels exactly as printed. variant_group_en / variant_group_ar = what the options are (e.g. "Size" / "الحجم", "Vehicle type" / "نوع السيارة"); leave empty if unclear.
        - price = the item's single price. When the item has variants, leave price out (the variant prices carry it).
        - category_en / category_ar = the section heading the entry sits under, as printed. No heading: leave both empty. Categories are optional.
        - Names exactly as printed in both languages when both are printed. When only one language is printed, write the other yourself and list that field in translated (e.g. ["name_ar"]).
        - description_en / description_ar = the short line under the name, only if printed.
        - original_text = the entry's text as printed (name, price, sizes), so a person can check it.
        - page = the page or photo number the entry is on (1 for a single photo).
        - confidence = how sure you are, 0 to 1, of the name, the price(s), the category, and overall. Be honest: blurry, cut-off or handwritten text means a low number.
        - uncertain_fields = every field you could not read with confidence or that is missing (name_en, name_ar, price, variants, category).
        - possible_combo = true when the entry looks like a meal, bundle or package of other items (e.g. "Burger meal: burger + fries + drink"). Still return it as one normal entry.
        - Skip add-ons and extras lists (e.g. "Extra cheese +2"); they are not imported in this release. Mention them in notes.
        - Skip headings with no price, offers text, phone numbers, addresses and logos.
        - Prices: numbers only, in the menu's currency (normally SAR). Arabic-Indic digits (٠١٢٣٤٥٦٧٨٩) are read as normal digits.
        """;

    private const string ToolSchema = """
        {"name":"menu_extraction","description":"Every entry read from the menu or price list.","input_schema":{"type":"object","required":["items"],"properties":{
          "currency":{"type":"string","description":"Currency printed, e.g. SAR"},
          "notes":{"type":"string","description":"Anything the person should know: blurry or cut-off parts, add-on lists that were skipped"},
          "items":{"type":"array","items":{"type":"object","required":["name_en","name_ar","confidence"],"properties":{
            "kind":{"type":"string","enum":["product","service"]},
            "category_en":{"type":"string"},"category_ar":{"type":"string"},
            "name_en":{"type":"string"},"name_ar":{"type":"string"},
            "description_en":{"type":"string"},"description_ar":{"type":"string"},
            "price":{"type":"number"},
            "variant_group_en":{"type":"string"},"variant_group_ar":{"type":"string"},
            "variants":{"type":"array","items":{"type":"object","required":["label_en","label_ar"],"properties":{
              "label_en":{"type":"string"},"label_ar":{"type":"string"},"price":{"type":"number"}}}},
            "original_text":{"type":"string"},"page":{"type":"integer"},
            "translated":{"type":"array","items":{"type":"string","enum":["name_en","name_ar","category_en","category_ar","description_en","description_ar"]}},
            "uncertain_fields":{"type":"array","items":{"type":"string","enum":["name_en","name_ar","price","variants","category"]}},
            "confidence":{"type":"object","properties":{"name":{"type":"number"},"price":{"type":"number"},"category":{"type":"number"},"overall":{"type":"number"}}},
            "possible_combo":{"type":"boolean"}}}}}}}
        """;
}

/// <summary>Text matching shared by duplicate checks (same rules as POSMAIN's importModel.norm).</summary>
public static class MenuText
{
    public static string Norm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch0 in s.Trim().ToLowerInvariant())
        {
            var ch = ch0;
            if (ch is >= 'ً' and <= 'ْ' or 'ٰ' or 'ـ') continue;   // harakat, superscript alef, tatweel
            if (ch is 'أ' or 'إ' or 'آ' or 'ٱ') ch = 'ا';
            else if (ch is 'ى' or 'ئ') ch = 'ي';
            else if (ch == 'ة') ch = 'ه';
            else if (ch == 'ؤ') ch = 'و';
            else if (ch is >= '٠' and <= '٩') ch = (char)('0' + (ch - '٠'));
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');                           // punctuation and spaces → one space
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
