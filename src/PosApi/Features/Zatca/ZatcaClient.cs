using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Zatca;

/// <summary>What one call to ZATCA came back with, in plain words, and whose side any problem is on.</summary>
public sealed record ZAnswer
{
    public bool Ok { get; init; }
    /// <summary>Accepted with warnings (reported or cleared, but ZATCA flagged something).</summary>
    public bool Warning { get; init; }
    public int? Http { get; init; }
    public JsonNode? Body { get; init; }
    /// <summary>ours (data or setup on this side) | zatca (their system) | network | setup (certificate).</summary>
    public string? Side { get; init; }
    /// <summary>Worth trying again later without changing anything.</summary>
    public bool Retry { get; init; }
    public string MessageEn { get; init; } = "";
    public string MessageAr { get; init; } = "";
    public List<string> Errors { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public long LogId { get; init; }
}

/// <summary>
/// Calls to ZATCA's Fatoora API (developer portal, simulation, production). Every call is written to core.zatca_log
/// with what was sent (never the secret) and what came back, so any problem can be traced.
/// </summary>
public sealed class ZatcaClient(IDb db, IConfiguration config, ILogger<ZatcaClient> logger)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public static readonly IReadOnlyDictionary<string, string> BaseUrls = ZatcaOnboarding.BaseUrls;

    public string BaseUrl(string environment) =>
        config["Zatca:EmulatorUrl"] is { Length: > 0 } emulator ? emulator.TrimEnd('/') + "/" + environment : BaseUrls[environment];

    public sealed record LogContext(long? BranchId, long? DocId, string? DocRef, string Action, string Environment, string? Actor);

    public Task<ZAnswer> ComplianceCsidAsync(string environment, string csrPem, string otp, LogContext log, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"{BaseUrl(environment)}/compliance",
            new JsonObject { ["csr"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(csrPem)) }, null, new() { ["OTP"] = otp }, log, ct);

    public Task<ZAnswer> ComplianceCheckAsync(string environment, (string Token, string Secret) auth, SignedDocument doc, string uuid, LogContext log, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"{BaseUrl(environment)}/compliance/invoices", Payload(doc, uuid), auth, null, log, ct);

    public Task<ZAnswer> ProductionCsidAsync(string environment, (string Token, string Secret) auth, string requestId, LogContext log, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"{BaseUrl(environment)}/production/csids", new JsonObject { ["compliance_request_id"] = requestId }, auth, null, log, ct);

    public Task<ZAnswer> ReportAsync(string environment, (string Token, string Secret) auth, string xml, string hash, string uuid, LogContext log, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"{BaseUrl(environment)}/invoices/reporting/single", Payload(xml, hash, uuid), auth, new() { ["Clearance-Status"] = "0" }, log, ct);

    public Task<ZAnswer> ClearAsync(string environment, (string Token, string Secret) auth, string xml, string hash, string uuid, LogContext log, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"{BaseUrl(environment)}/invoices/clearance/single", Payload(xml, hash, uuid), auth, new() { ["Clearance-Status"] = "1" }, log, ct);

    private static JsonObject Payload(SignedDocument d, string uuid) => Payload(d.Xml, d.Hash, uuid);

    private static JsonObject Payload(string xml, string hash, string uuid) => new()
    {
        ["invoiceHash"] = hash, ["uuid"] = uuid, ["invoice"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)),
    };

    private async Task<ZAnswer> SendAsync(HttpMethod method, string url, JsonObject body, (string Token, string Secret)? auth,
        Dictionary<string, string>? headers, LogContext log, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("Accept-Version", "V2");
        req.Headers.Add("Accept-Language", "en");
        if (auth is { } a)
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{a.Token}:{a.Secret}")));
        foreach (var (k, v) in headers ?? []) req.Headers.Add(k, v);

        var watch = Stopwatch.StartNew();
        int? status = null; string? text = null; Exception? failure = null;
        try
        {
            using var res = await Http.SendAsync(req, ct);
            status = (int)res.StatusCode;
            text = await res.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            failure = ex;
        }
        watch.Stop();

        var answer = Interpret(log.Action, status, text, failure);
        var requestText = LoggedRequest(body, headers, auth is not null);
        answer = answer with { LogId = await WriteLogAsync(log, method.Method, url, requestText, text ?? failure?.Message, status, (int)watch.ElapsedMilliseconds, answer, ct) };
        return answer;
    }

    /* ------------------------------------------------------------------ plain-words interpretation */

    public static ZAnswer Interpret(string action, int? status, string? text, Exception? failure)
    {
        if (failure is not null)
            return new ZAnswer
            {
                Side = "network", Retry = true,
                MessageEn = "Could not reach ZATCA (no answer from their server). Nothing to fix on the invoice: we try again automatically.",
                MessageAr = "تعذر الوصول إلى هيئة الزكاة (لا رد من خادمها). لا يلزم تعديل الفاتورة: سنعيد المحاولة تلقائيًا.",
            };
        JsonNode? body = null;
        try { body = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { }
        var errors = Messages(body, "errorMessages");
        var warnings = Messages(body, "warningMessages");
        foreach (var e in (body?["errors"] as JsonArray ?? []).OfType<JsonNode>()) errors.Add(Describe(e));
        if (body?["errorMessage"] is JsonNode em) errors.Add($"{body["errorCode"]}: {em}".Trim(' ', ':'));

        string first = errors.FirstOrDefault() ?? body?["message"]?.ToString() ?? body?["dispositionMessage"]?.ToString() ?? text ?? "";
        if (first.Length > 600) first = first[..600];

        if (status is >= 200 and < 300)
        {
            var warn = status == 202 || warnings.Count > 0;
            var (en, ar) = action switch
            {
                "report" => warn ? ("Reported to ZATCA, with warnings.", "تم الإبلاغ لهيئة الزكاة مع تحذيرات.") : ("Reported to ZATCA.", "تم الإبلاغ لهيئة الزكاة."),
                "clear" => warn ? ("Cleared by ZATCA, with warnings.", "اعتمدتها هيئة الزكاة مع تحذيرات.") : ("Cleared by ZATCA.", "اعتمدتها هيئة الزكاة."),
                "csid" => ("Compliance certificate received.", "تم استلام شهادة الامتثال."),
                "production" => ("Production certificate received. The branch is live.", "تم استلام شهادة الإنتاج. الفرع متصل."),
                _ => warn ? ("Passed, with warnings.", "نجح مع تحذيرات.") : ("Passed.", "نجح."),
            };
            if (warn && warnings.Count > 0)
            {
                var (wen, war) = Explain(warnings[0]);
                en += " " + wen; ar += " " + war;
            }
            /* Compliance checks answer 200 with an ERROR status when the document fails. */
            var vs = body?["validationResults"]?["status"]?.ToString();
            if (vs == "ERROR" || (action == "check" && errors.Count > 0))
                return new ZAnswer { Http = status, Body = body, Side = "ours", Errors = errors, Warnings = warnings,
                    MessageEn = $"ZATCA did not accept the document: {first}", MessageAr = $"لم تقبل هيئة الزكاة المستند: {first}" };
            return new ZAnswer { Ok = true, Warning = warn, Http = status, Body = body, Errors = errors, Warnings = warnings, MessageEn = en, MessageAr = ar };
        }

        return status switch
        {
            401 or 403 => new ZAnswer
            {
                Http = status, Body = body, Side = "setup", Errors = errors,
                MessageEn = action is "csid"
                    ? "ZATCA did not accept the request. Check the OTP and the business details, then try again."
                    : "ZATCA did not accept this branch's certificate (expired, revoked or for another environment). Reconnect the branch with a new OTP.",
                MessageAr = action is "csid"
                    ? "لم تقبل هيئة الزكاة الطلب. تحقق من رمز التحقق وبيانات المنشأة ثم أعد المحاولة."
                    : "لم تقبل هيئة الزكاة شهادة هذا الفرع (منتهية أو ملغاة أو لبيئة أخرى). أعد ربط الفرع برمز تحقق جديد.",
            },
            409 when first.Contains("already", StringComparison.OrdinalIgnoreCase) || action is "report" or "clear" => new ZAnswer
            {
                Ok = true, Http = status, Body = body, Errors = errors,
                MessageEn = "ZATCA already has this invoice (it was sent before).", MessageAr = "الفاتورة موجودة لدى هيئة الزكاة (أُرسلت من قبل).",
            },
            429 => new ZAnswer
            {
                Http = status, Body = body, Side = "zatca", Retry = true,
                MessageEn = "ZATCA is busy (too many requests). Nothing to fix: we try again shortly.",
                MessageAr = "هيئة الزكاة مشغولة (طلبات كثيرة). لا يلزم أي تعديل: سنعيد المحاولة قريبًا.",
            },
            >= 500 => new ZAnswer
            {
                Http = status, Body = body, Side = "zatca", Retry = true,
                MessageEn = $"ZATCA's system is not responding properly right now (error {status}). Nothing is wrong on your side: we try again automatically.",
                MessageAr = $"نظام هيئة الزكاة لا يستجيب بشكل سليم الآن (خطأ {status}). لا يوجد خطأ من جهتك: سنعيد المحاولة تلقائيًا.",
            },
            303 => new ZAnswer
            {
                Http = status, Body = body, Side = "zatca", Retry = true,
                MessageEn = "ZATCA has clearance switched off for now and asks for reporting instead. We report it.",
                MessageAr = "أوقفت هيئة الزكاة الاعتماد مؤقتًا وتطلب الإبلاغ بدلًا منه. سنبلغ عنها.",
            },
            _ => new ZAnswer
            {
                Http = status, Body = body, Side = "ours", Errors = errors, Warnings = warnings,
                MessageEn = action is "csid" && first.Contains("OTP", StringComparison.OrdinalIgnoreCase)
                    ? "The OTP is wrong or has expired (it lasts one hour). Create a new OTP on the Fatoora portal and try again."
                    : $"ZATCA refused it: {first}",
                MessageAr = action is "csid" && first.Contains("OTP", StringComparison.OrdinalIgnoreCase)
                    ? "رمز التحقق خاطئ أو منتهي (صالح لساعة واحدة). أنشئ رمزًا جديدًا من بوابة فاتورة وأعد المحاولة."
                    : $"رفضت هيئة الزكاة الطلب: {first}",
            },
        };
    }

    /// <summary>ZATCA's most common warnings in plain words, with what to change; the rule's own text otherwise.</summary>
    public static (string En, string Ar) Explain(string message)
    {
        if (message.Contains("BR-KSA-F-13", StringComparison.Ordinal))
            return ("[BR-KSA-F-13] The CR number in ZATCA setup looks like a placeholder (e.g. 1234567890). Enter the real CR in ZATCA setup → Business details; no reconnection is needed. The invoice was still accepted.",
                "[BR-KSA-F-13] رقم السجل التجاري في إعداد زاتكا يبدو تجريبيًا (مثل 1234567890). أدخل الرقم الحقيقي في إعداد زاتكا ← بيانات المنشأة؛ لا حاجة لإعادة الربط. قُبلت الفاتورة رغم ذلك.");
        if (message.Contains("BR-KSA-F-12", StringComparison.Ordinal))
            return ("[BR-KSA-F-12] The CR number has a space in it. Remove it in ZATCA setup → Business details.", "[BR-KSA-F-12] في رقم السجل مسافة. احذفها في إعداد زاتكا ← بيانات المنشأة.");
        return (message, message);
    }

    private static List<string> Messages(JsonNode? body, string key) =>
        (body?["validationResults"]?[key] as JsonArray ?? []).OfType<JsonNode>().Select(Describe).ToList();

    private static string Describe(JsonNode n)
    {
        if (n is JsonValue) return n.ToString();
        var code = n["code"]?.ToString();
        var message = n["message"]?.ToString() ?? n.ToJsonString();
        return string.IsNullOrEmpty(code) || message.Contains(code, StringComparison.Ordinal) ? message : $"{code}: {message}";
    }

    /* ------------------------------------------------------------------ log */

    private static string LoggedRequest(JsonObject body, Dictionary<string, string>? headers, bool authed)
    {
        var copy = (JsonObject)body.DeepClone();
        /* The invoice is shown decoded (readable XML) so the log reads on its own; secrets never appear. */
        if (copy["invoice"] is JsonValue inv && inv.TryGetValue<string>(out var b64))
        {
            try { copy["invoice"] = Encoding.UTF8.GetString(Convert.FromBase64String(b64)); } catch (FormatException) { }
        }
        if (copy["csr"] is JsonValue csr && csr.TryGetValue<string>(out var c))
        {
            try { copy["csr"] = Encoding.UTF8.GetString(Convert.FromBase64String(c)); } catch (FormatException) { }
        }
        var h = new JsonObject { ["Accept-Version"] = "V2", ["Accept-Language"] = "en" };
        foreach (var (k, v) in headers ?? []) h[k] = k == "OTP" ? new string('•', v.Length) : v;
        if (authed) h["Authorization"] = "Basic •••• (device certificate)";
        return new JsonObject { ["headers"] = h, ["body"] = copy }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public async Task<long> WriteLogAsync(LogContext log, string? method, string? url, string? request, string? response, int? status, int? ms, ZAnswer answer, CancellationToken ct)
    {
        try
        {
            await using var conn = await db.OpenAsync(ct);
            var values = new Dictionary<string, object?>
            {
                ["at_utc"] = DateTime.UtcNow, ["branch_id"] = log.BranchId, ["doc_id"] = log.DocId, ["doc_ref"] = Cut(log.DocRef, 60),
                ["action"] = log.Action, ["environment"] = log.Environment, ["method"] = method, ["url"] = Cut(url, 400),
                ["request_text"] = Cut(request, 400_000), ["response_text"] = Cut(response, 400_000), ["http_status"] = status, ["duration_ms"] = ms,
                ["outcome"] = answer.Ok ? (answer.Warning ? "warning" : "ok") : "error", ["side"] = answer.Side,
                ["message_en"] = Cut(answer.MessageEn, 2000), ["message_ar"] = Cut(answer.MessageAr, 2000), ["actor"] = Cut(log.Actor, 120),
            };
            return await db.Query(conn).Query("core.zatca_log").InsertGetIdAsync<long>(values, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write the ZATCA log");
            return 0;
        }
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;
}
