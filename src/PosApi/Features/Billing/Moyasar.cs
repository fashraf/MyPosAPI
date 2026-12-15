using System.Data.Common;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Billing;

/// <summary>One step of a subscription payment, as stored in control.billing_event.</summary>
public sealed record BillingStep(long? InvoiceId, long? TenantId, string Side, string Kind, bool Ok = true, int? Http = null,
    string? MoyasarInvoiceId = null, string? PaymentId = null, string? PaymentStatus = null, string? Method = null, string? Brand = null,
    string? Masked = null, string? Reference = null, string? AuthCode = null, long? AmountH = null, string? Message = null, string? Detail = null, string? Actor = null,
    string? ResponseCode = null, bool RealCard = false);

/// <summary>What we keep of a Moyasar payment (no card number beyond Moyasar's own masked form, no tokens).</summary>
public sealed record MoyasarPayment(string Id, string? Status, long Amount, string? Currency, string? Description, string? Method, string? Brand,
    string? Masked, string? Reference, string? AuthCode, string? Message, long? FeeH, string? InvoiceId, string? MetaInvoice,
    string? ResponseCode = null, string? Issuer = null)
{
    public static MoyasarPayment From(JsonNode p)
    {
        var s = p["source"];
        string? Str(JsonNode? n, string k) => n?[k] is JsonValue v ? v.ToString() : null;
        long? Num(JsonNode? n, string k) { try { return n?[k] is JsonValue v ? v.GetValue<long>() : null; } catch (Exception e) when (e is FormatException or InvalidOperationException) { return null; } }
        return new MoyasarPayment(Str(p, "id") ?? "", Str(p, "status"), Num(p, "amount") ?? 0, Str(p, "currency"), Str(p, "description"),
            Str(s, "type"), Str(s, "company"), Str(s, "number") ?? Str(s, "mobile"), Str(s, "reference_number") ?? Str(s, "gateway_id"),
            Str(s, "authorization_code"), Str(s, "message"), Num(p, "fee"), Str(p, "invoice_id"), Str(p["metadata"], "nazad_invoice"),
            Str(s, "response_code"), Str(s, "issuer_name"));
    }

    public BillingStep Step(long? invoiceId, long? tenantId, string side, string kind, bool ok, int? http, string? detail, string? actor) =>
        new(invoiceId, tenantId, side, kind, ok, http, InvoiceId, Id, Status, Method, Brand, Masked, Reference, AuthCode, Amount, Message, detail, actor,
            ResponseCode, !string.IsNullOrEmpty(Issuer));
}

/// <summary>A call to Moyasar's API: the answer, and the steps written to the payment timeline.</summary>
public sealed record MoyasarCall(bool Ok, int Http, JsonNode? Body, string? Error);

/// <summary>
/// Talks to Moyasar (secret key as the Basic-auth user, empty password) and writes every request and answer to the
/// payment timeline, with secrets removed. A timeline write never breaks a payment.
/// </summary>
public static class Moyasar
{
    static string Base() => (Environment.GetEnvironmentVariable("MOYASAR_BASE_URL") ?? "https://api.moyasar.com").TrimEnd('/');

    public static async Task<MoyasarCall> CallAsync(ControlStore control, HttpClient http, HttpMethod method, string path, string secret, JsonObject? body,
        long? invoiceId, long? tenantId, string actor, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, Base() + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(secret + ":")));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        await Log.AddAsync(control, new BillingStep(invoiceId, tenantId, "nazad", "moyasar.request", Message: $"{method.Method} {path}",
            Detail: body is null ? null : Log.Clean(body.ToJsonString()), Actor: actor), ct);
        try
        {
            using var res = await http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? j = null;
            try { j = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { j = null; }
            var code = (int)res.StatusCode;
            string? error = null;
            if (!res.IsSuccessStatusCode)
            {
                var said = j?["message"]?.ToString();
                var errors = j?["errors"]?.ToJsonString();
                error = code switch
                {
                    401 => "Moyasar refused the secret key. In Ayn → Billing → Moyasar & rules, paste the secret key again (sk_test_… or sk_live_…) and press Test connection.",
                    _ => $"Moyasar answered {code}.",
                } + (string.IsNullOrEmpty(said) ? "" : $" Moyasar: \"{said}\"") + (errors is { Length: > 2 } ? $" {errors}" : "");
            }
            /* A payment Moyasar returns as failed is a failed step, even though the call itself worked. */
            var step = j is JsonObject o && o["id"] is not null && o["source"] is not null
                ? MoyasarPayment.From(o).Step(invoiceId, tenantId, "moyasar", "moyasar.response", res.IsSuccessStatusCode && o["status"]?.ToString() is not ("failed" or "voided" or "canceled"), code, Log.Clean(text), actor) with { Message = error ?? MoyasarPayment.From(o).Message }
                : new BillingStep(invoiceId, tenantId, "moyasar", "moyasar.response", res.IsSuccessStatusCode, code, MoyasarInvoiceId: j?["id"]?.ToString() is { } id && path.StartsWith("/v1/invoices", StringComparison.Ordinal) ? id : null,
                    PaymentStatus: j?["status"]?.ToString(), Message: error, Detail: Log.Clean(text), Actor: actor);
            await Log.AddAsync(control, step, ct);
            return new MoyasarCall(res.IsSuccessStatusCode, code, j, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            var msg = ex is TaskCanceledException ? "Moyasar did not answer in time." : "Moyasar could not be reached.";
            await Log.AddAsync(control, new BillingStep(invoiceId, tenantId, "nazad", "error", false, Message: msg + " " + ex.Message, Actor: actor), ct);
            return new MoyasarCall(false, 0, null, msg);
        }
    }

    public static async Task<(bool Ok, MoyasarPayment? Payment, string? Error)> PaymentAsync(ControlStore control, HttpClient http, string secret, string paymentId,
        long? invoiceId, long? tenantId, string actor, CancellationToken ct)
    {
        var r = await CallAsync(control, http, HttpMethod.Get, "/v1/payments/" + Uri.EscapeDataString(paymentId), secret, null, invoiceId, tenantId, actor, ct);
        return r.Ok && r.Body is JsonObject o ? (true, MoyasarPayment.From(o), null) : (false, null, r.Error ?? "Moyasar did not return the payment.");
    }

    /// <summary>Is this secret key accepted? Lists one payment (read-only).</summary>
    public static async Task<(bool Ok, int Http, string Message)> TestAsync(ControlStore control, HttpClient http, string secret, string actor, CancellationToken ct)
    {
        var r = await CallAsync(control, http, HttpMethod.Get, "/v1/payments?page=1", secret, null, null, null, actor, ct);
        var mode = secret.StartsWith("sk_live_", StringComparison.Ordinal) ? "live" : "test";
        return r.Ok ? (true, r.Http, $"Moyasar accepted the {mode} secret key.") : (false, r.Http, r.Error ?? "Moyasar could not be reached.");
    }
}

/// <summary>The payment timeline (control.billing_event).</summary>
public static class Log
{
    /* Stored for people to read in Ayn: keep Arabic and symbols as they are (it is shown as text, never as HTML). */
    static readonly JsonSerializerOptions Readable = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly string[] Hidden = ["secret_token", "secret", "api_key", "token", "password", "authorization", "cvc", "cvv"];

    public static async Task AddAsync(ControlStore control, BillingStep s, CancellationToken ct)
    {
        try
        {
            /* A failed step says why, whose side, and the fix (PaymentDiagnosis); the invoice keeps the latest reason. */
            Diagnosis? d = null;
            if (!s.Ok)
            {
                var cfg = await Plans.ConfigAsync(control, ct);
                d = PaymentDiagnosis.Explain(s.Message, s.ResponseCode, s.Method, cfg.Mode != "live", s.RealCard, s.Http);
            }
            await using var c = await control.OpenAsync(ct);
            if (s.InvoiceId is { } inv)
            {
                var q = control.Query(c).Query("control.billing_invoice").Where("invoice_id", inv).WhereNot("status", "paid");
                if (d is not null)
                    await q.Clone().UpdateAsync(new Dictionary<string, object?> { ["failure_code"] = d.Code, ["failure_side"] = d.Side, ["failed_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
                else if (s.Kind == "customer.completed")
                    await q.Clone().IncrementAsync("attempts", 1, cancellationToken: ct);
            }
            await control.Query(c).Query("control.billing_event").InsertAsync(new Dictionary<string, object?>
            {
                ["diag_code"] = d?.Code, ["diag_side"] = d?.Side, ["response_code"] = Cut(s.ResponseCode, 10),
                ["invoice_id"] = s.InvoiceId, ["tenant_id"] = s.TenantId, ["at_utc"] = DateTime.UtcNow, ["side"] = s.Side, ["kind"] = Cut(s.Kind, 40), ["ok"] = s.Ok,
                ["http_status"] = s.Http, ["moyasar_invoice_id"] = Cut(s.MoyasarInvoiceId, 80), ["moyasar_payment_id"] = Cut(s.PaymentId, 80), ["payment_status"] = Cut(s.PaymentStatus, 20),
                ["payment_method"] = Cut(s.Method, 20), ["card_brand"] = Cut(s.Brand, 30), ["card_masked"] = Cut(s.Masked, 40), ["gateway_reference"] = Cut(s.Reference, 80),
                ["auth_code"] = Cut(s.AuthCode, 40), ["amount_h"] = s.AmountH, ["message"] = Cut(s.Message, 500), ["detail"] = Cut(s.Detail, 8000), ["actor"] = Cut(s.Actor, 200),
            }, cancellationToken: ct);
        }
        catch (DbException) { /* the timeline is a record; a payment never fails because of it */ }
        catch (InvalidOperationException) { }
    }

    static string? Cut(string? v, int n) => v is null ? null : v.Length <= n ? v : v[..n];

    /// <summary>JSON with secrets and tokens replaced by "•••".</summary>
    public static string? Clean(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var n = JsonNode.Parse(json);
            Scrub(n);
            return Cut(n?.ToJsonString(Readable), 7900);
        }
        catch (JsonException) { return Cut(json, 2000); }
    }

    static void Scrub(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var k in o.Select(p => p.Key).ToList())
                {
                    if (Hidden.Any(h => k.Equals(h, StringComparison.OrdinalIgnoreCase))) o[k] = "•••";
                    else Scrub(o[k]);
                }
                break;
            case JsonArray a:
                foreach (var x in a) Scrub(x);
                break;
        }
    }

    /// <summary>Times are stored in UTC without a zone: send them marked as UTC so browsers show local time correctly.</summary>
    public static object? Utc(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : v;

    public static object View(IDictionary<string, object?> r, bool full) => new
    {
        id = Convert.ToInt64(r["event_id"]).ToString(CultureInfo.InvariantCulture), invoiceId = r["invoice_id"] is null ? null : Convert.ToInt64(r["invoice_id"]).ToString(CultureInfo.InvariantCulture),
        tenantId = r["tenant_id"] is null ? null : Convert.ToInt64(r["tenant_id"]).ToString(CultureInfo.InvariantCulture),
        atUtc = Utc(r["at_utc"]), side = r["side"], kind = r["kind"], ok = r["ok"], httpStatus = r["http_status"], moyasarInvoiceId = r["moyasar_invoice_id"], paymentId = r["moyasar_payment_id"],
        paymentStatus = r["payment_status"], method = r["payment_method"], brand = r["card_brand"], masked = r["card_masked"], reference = r["gateway_reference"],
        authCode = r["auth_code"], amountH = r["amount_h"], message = r["message"], detail = full ? r["detail"] : null, actor = full ? r["actor"] : null,
        responseCode = r.TryGetValue("response_code", out var rc) ? rc : null,
        diagnosis = r.TryGetValue("diag_code", out var dc) && dc is string code ? DiagnosisView(code, full) : null,
    };

    /// <summary>The reason as shown: support sees why and the fix; the business owner sees the plain sentence.</summary>
    public static object DiagnosisView(string code, bool full)
    {
        var d = PaymentDiagnosis.Of(code);
        return full
            ? new { d.Code, d.Side, sideName = PaymentDiagnosis.SideName(d.Side), d.Title, d.Why, d.Fix, d.CustomerEn, d.CustomerAr, d.Retry }
            : new { d.Code, d.Side, d.CustomerEn, d.CustomerAr, d.Retry };
    }
}
