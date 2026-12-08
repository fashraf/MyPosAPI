using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Zatca;

/// <summary>The business as registered with ZATCA (same for every branch).</summary>
public sealed record ZProfile
{
    public string SellerNameAr { get; init; } = "";
    public string SellerNameEn { get; init; } = "";
    public string VatNumber { get; init; } = "";
    public string CrNumber { get; init; } = "";
    public string Industry { get; init; } = "Food and beverage";
    /// <summary>ZATCA reason for 0 % items (only needed when the menu has 0 % items).</summary>
    public string ZeroReasonCode { get; init; } = "";
    public string ZeroReason { get; init; } = "";
}

/// <summary>One branch's device: its national address and name as shown on the Fatoora portal.</summary>
public sealed record ZUnitDetails
{
    public string BranchName { get; init; } = "";
    public string Street { get; init; } = "";
    public string BuildingNumber { get; init; } = "";
    public string AdditionalNumber { get; init; } = "";
    public string District { get; init; } = "";
    public string City { get; init; } = "";
    public string PostalCode { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string DeviceSerial { get; init; } = "";
}

public sealed class ZatcaRuleException(int status, string code, string en, string ar) : Exception(en)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string Ar { get; } = ar;
}

/// <summary>What the till prints for one document.</summary>
public sealed record ZStamp(int Phase, string Qr, string? Uuid, long? Icv, string? Hash, string? Pih, string Kind, string Status, long? DocId, string? MessageEn, string? MessageAr);

/// <summary>
/// ZATCA phase 2 for every branch: connect (key, CSR, compliance certificate, the compliance checks, production
/// certificate) with one OTP, sign each invoice and credit note in the same transaction that creates it, then report
/// (simplified) or clear (standard) it, retrying what can be retried and explaining what cannot.
/// </summary>
public sealed class ZatcaService(IDb db, IConfiguration config, ZatcaClient client, ILogger<ZatcaService> logger)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly string[] Environments = ["sandbox", "simulation", "production"];
    public static readonly string[] InvoiceTypeOptions = ["0100", "1100", "1000"];

    /// <summary>Saudi time (no daylight saving): what the receipt and ZATCA show.</summary>
    public static DateTime Riyadh(DateTime utc) => DateTime.SpecifyKind(utc.AddHours(3), DateTimeKind.Unspecified);

    /* ================================================================== profile and units */

    public async Task<(ZProfile Profile, bool OptedOut, bool Saved)> ProfileAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        var q = db.Query(conn);
        var row = (await q.Query("core.zatca_profile").Where("profile_id", 1).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is not null)
            return (JsonSerializer.Deserialize<ZProfile>((string)row["details_json"]!, Json) ?? new(), Convert.ToBoolean(row["opted_out"]), true);
        /* Not saved yet: start from the company profile so most fields are already filled. */
        var company = (await q.Query("core.company").OrderBy("company_id").GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        return (new ZProfile
        {
            SellerNameAr = company?["name_ar"] as string ?? "", SellerNameEn = company?["name_en"] as string ?? "",
            VatNumber = company?["vat_number"] as string ?? "", CrNumber = company?["cr_number"] as string ?? "",
        }, false, false);
    }

    public static Dictionary<string, (string En, string Ar)> ValidateProfile(ZProfile p)
    {
        var e = new Dictionary<string, (string, string)>();
        if (string.IsNullOrWhiteSpace(p.SellerNameAr) && string.IsNullOrWhiteSpace(p.SellerNameEn))
            e["sellerNameAr"] = ("Enter the business name exactly as registered with ZATCA.", "أدخل اسم المنشأة كما هو مسجل لدى هيئة الزكاة.");
        if (!ZatcaMapper.IsVatNumber(p.VatNumber)) e["vatNumber"] = ("15 digits, starting and ending with 3 (from your VAT certificate).", "15 رقمًا تبدأ وتنتهي بالرقم 3 (من شهادة التسجيل الضريبي).");
        if (!System.Text.RegularExpressions.Regex.IsMatch(p.CrNumber ?? "", @"^\d{10}$")) e["crNumber"] = ("10 digits (commercial registration).", "10 أرقام (السجل التجاري).");
        else if (LooksLikePlaceholder(p.CrNumber!))
            e["crNumber"] = ("This looks like a placeholder (e.g. 1234567890 or 1111111111). ZATCA flags it on every invoice (BR-KSA-F-13): enter the real CR number.",
                "يبدو رقمًا تجريبيًا (مثل 1234567890 أو 1111111111). تنبّه عليه هيئة الزكاة في كل فاتورة (BR-KSA-F-13): أدخل رقم السجل الحقيقي.");
        if (string.IsNullOrWhiteSpace(p.Industry)) e["industry"] = ("Enter your business activity, e.g. Restaurant.", "أدخل نشاط المنشأة، مثل مطعم.");
        return e;
    }

    /// <summary>ZATCA's BR-KSA-F-13: a numeric seller/buyer ID holding a run of 8 ascending, descending or repeated digits.</summary>
    public static bool LooksLikePlaceholder(string id) =>
        System.Text.RegularExpressions.Regex.IsMatch(id.Trim(), @"^\d+$")
        && System.Text.RegularExpressions.Regex.IsMatch(id.Trim(), @"01234567|12345678|23456789|76543210|87654321|98765432|(\d)\1{7}");

    public static Dictionary<string, (string En, string Ar)> ValidateUnit(ZUnitDetails d)
    {
        var e = new Dictionary<string, (string, string)>();
        static bool Digits(string? s, int n) => s is not null && s.Length == n && s.All(char.IsDigit);
        if (!Digits(d.BuildingNumber, 4)) e["buildingNumber"] = ("4 digits, from the branch's national address.", "4 أرقام من العنوان الوطني للفرع.");
        if (string.IsNullOrWhiteSpace(d.Street)) e["street"] = ("Enter the street.", "أدخل الشارع.");
        if (string.IsNullOrWhiteSpace(d.District)) e["district"] = ("Enter the district.", "أدخل الحي.");
        if (string.IsNullOrWhiteSpace(d.City)) e["city"] = ("Enter the city.", "أدخل المدينة.");
        if (!Digits(d.PostalCode, 5)) e["postalCode"] = ("5 digits.", "5 أرقام.");
        if (!string.IsNullOrEmpty(d.AdditionalNumber) && !Digits(d.AdditionalNumber, 4)) e["additionalNumber"] = ("4 digits, or leave it empty.", "4 أرقام أو اتركه فارغًا.");
        if (string.IsNullOrWhiteSpace(d.DeviceName)) e["deviceName"] = ("Name this branch's device, e.g. Olaya counter.", "سمِّ جهاز هذا الفرع، مثل كاشير العليا.");
        return e;
    }

    public async Task<IDictionary<string, object?>?> UnitRowAsync(QueryFactory q, long branchId, DbTransaction? tx, CancellationToken ct) =>
        (await q.Query("core.zatca_unit").Where("branch_id", branchId).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();

    public static ZUnitDetails UnitDetails(IDictionary<string, object?> row) => JsonSerializer.Deserialize<ZUnitDetails>((string)row["details_json"]!, Json) ?? new();

    public static ZParty Seller(ZProfile p, ZUnitDetails u) => new()
    {
        Name = string.IsNullOrWhiteSpace(p.SellerNameAr) ? p.SellerNameEn : p.SellerNameAr,
        VatNumber = p.VatNumber, OtherId = p.CrNumber, OtherIdScheme = "CRN",
        Street = u.Street, BuildingNumber = u.BuildingNumber, AdditionalNumber = u.AdditionalNumber,
        District = u.District, City = u.City, PostalCode = u.PostalCode,
    };

    private (string Token, string Secret) Creds(object? enc)
    {
        var n = JsonNode.Parse(ZatcaOnboarding.Unprotect((string)enc!, config))!;
        return (n["binarySecurityToken"]!.ToString(), n["secret"]?.ToString() ?? "");
    }

    private JsonNode CredNode(object? enc) => JsonNode.Parse(ZatcaOnboarding.Unprotect((string)enc!, config))!;

    /* ================================================================== connect (one OTP) */

    public sealed record StepResult(string Step, bool Ok, string MessageEn, string MessageAr, long? LogId = null);

    /// <summary>
    /// Runs every remaining step for a branch: key and CSR plus compliance certificate (needs the OTP), the compliance
    /// checks, then the production certificate. Stops at the first failure with a plain message; calling again
    /// continues from where it stopped (a new OTP is only needed when the certificate step itself failed).
    /// </summary>
    public async Task<List<StepResult>> ConnectAsync(long branchId, string? otp, string actor, CancellationToken ct)
    {
        var results = new List<StepResult>();
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var (profile, _, saved) = await ProfileAsync(conn, null, ct);
        if (!saved || ValidateProfile(profile).Count > 0)
            throw new ZatcaRuleException(409, "profile_incomplete", "Fill in the business details (step 1) first.", "أكمل بيانات المنشأة (الخطوة 1) أولًا.");
        var row = await UnitRowAsync(q, branchId, null, ct)
            ?? throw new ZatcaRuleException(409, "unit_missing", "Save this branch's address and device name (step 2) first.", "احفظ عنوان الفرع واسم الجهاز (الخطوة 2) أولًا.");
        var details = UnitDetails(row);
        if (ValidateUnit(details).Count > 0)
            throw new ZatcaRuleException(409, "unit_incomplete", "Complete this branch's address (step 2) first.", "أكمل عنوان الفرع (الخطوة 2) أولًا.");
        var env = (string)row["environment"]!;
        var types = (string)row["invoice_types"]!;
        var step = (string)row["step"]!;
        var log = new ZatcaClient.LogContext(branchId, null, null, "csid", env, actor);

        /* Step 3: key, CSR and compliance certificate. A new OTP always starts here (a fresh key). */
        if (!string.IsNullOrWhiteSpace(otp) || step == "details")
        {
            var code = (otp ?? "").Trim();
            if (code.Length is < 4 or > 10 || !code.All(char.IsDigit))
                throw new ZatcaRuleException(422, "bad_otp", "Enter the OTP from the Fatoora portal (6 digits).", "أدخل رمز التحقق من بوابة فاتورة (6 أرقام).");
            var csrDetails = new ZatcaDetails
            {
                SellerNameAr = profile.SellerNameAr, SellerNameEn = profile.SellerNameEn, VatNumber = profile.VatNumber, CrNumber = profile.CrNumber,
                BuildingNumber = details.BuildingNumber, Street = details.Street, District = details.District, City = details.City,
                PostalCode = details.PostalCode, BranchName = details.BranchName, Industry = profile.Industry, DeviceName = details.DeviceName,
                DeviceSerial = details.DeviceSerial, InvoiceTypes = types,
            };
            var (key, csr) = ZatcaOnboarding.CreateCsr(csrDetails, env);
            await client.WriteLogAsync(log with { Action = "setup" }, null, null, csr, null, null, null,
                new ZAnswer { Ok = true, MessageEn = "New device key and certificate request (CSR) created.", MessageAr = "تم إنشاء مفتاح الجهاز وطلب الشهادة (CSR)." }, ct);
            var answer = await client.ComplianceCsidAsync(env, csr, code, log, ct);
            if (!answer.Ok || answer.Body?["binarySecurityToken"] is null)
            {
                await FailAsync(q, branchId, "compliance", answer, ct);
                results.Add(new("compliance", false, answer.MessageEn, answer.MessageAr, answer.LogId));
                return results;
            }
            var keep = new JsonObject
            {
                ["requestID"] = answer.Body["requestID"]?.ToString(), ["binarySecurityToken"] = answer.Body["binarySecurityToken"]!.ToString(),
                ["secret"] = answer.Body["secret"]?.ToString(), ["receivedAtUtc"] = DateTime.UtcNow,
            };
            await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?>
            {
                ["private_key_enc"] = ZatcaOnboarding.Protect(key, config), ["csr_pem"] = csr, ["compliance_json_enc"] = ZatcaOnboarding.Protect(keep.ToJsonString(), config),
                ["production_json_enc"] = null, ["checks_json"] = null, ["step"] = "compliance", ["failed_step"] = null,
                ["last_error_en"] = null, ["last_error_ar"] = null, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
            }, cancellationToken: ct);
            results.Add(new("compliance", true, "Compliance certificate received from ZATCA.", "تم استلام شهادة الامتثال من هيئة الزكاة.", answer.LogId));
            row = (await UnitRowAsync(q, branchId, null, ct))!;
            step = "compliance";
        }
        else if (step == "live")
        {
            results.Add(new("live", true, "This branch is already live.", "هذا الفرع متصل بالفعل."));
            return results;
        }

        /* Step 4: the compliance checks — one sample of every document type this device will issue. */
        if (step == "compliance")
        {
            var compliance = CredNode(row["compliance_json_enc"]);
            var cert = ZCertificate.FromToken(compliance["binarySecurityToken"]!.ToString());
            var keyPem = ZatcaOnboarding.Unprotect((string)row["private_key_enc"]!, config);
            long icv = 1; var pih = ZatcaSigner.GenesisPih;
            var seller = Seller(profile, details);
            var docs = ZatcaSamples.ComplianceSet(seller, types, Riyadh(DateTime.UtcNow.AddMinutes(-1)), ref icv, ref pih, cert, keyPem, out var signed);
            var checks = new JsonArray();
            var allOk = true;
            for (var i = 0; i < docs.Count; i++)
            {
                var (name, doc) = docs[i];
                var label = CheckLabel(name);
                var answer = await client.ComplianceCheckAsync(env, (compliance["binarySecurityToken"]!.ToString(), compliance["secret"]!.ToString()), signed[i], doc.Uuid,
                    log with { Action = "check", DocRef = label.En }, ct);
                checks.Add(new JsonObject { ["name"] = name, ["labelEn"] = label.En, ["labelAr"] = label.Ar, ["ok"] = answer.Ok, ["warning"] = answer.Warning,
                    ["messageEn"] = answer.MessageEn, ["messageAr"] = answer.MessageAr, ["logId"] = answer.LogId });
                results.Add(new($"check:{name}", answer.Ok, $"{label.En}: {answer.MessageEn}", $"{label.Ar}: {answer.MessageAr}", answer.LogId));
                if (!answer.Ok) { allOk = false; await FailAsync(q, branchId, "checks", answer with { MessageEn = $"{label.En}: {answer.MessageEn}", MessageAr = $"{label.Ar}: {answer.MessageAr}" }, ct); break; }
            }
            await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?>
            {
                ["checks_json"] = checks.ToJsonString(), ["step"] = allOk ? "checks" : "compliance", ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
            }, cancellationToken: ct);
            if (!allOk) return results;
            step = "checks";
        }

        /* Step 5: the production certificate. */
        if (step == "checks")
        {
            var compliance = CredNode(row["compliance_json_enc"]);
            var answer = await client.ProductionCsidAsync(env, (compliance["binarySecurityToken"]!.ToString(), compliance["secret"]!.ToString()),
                compliance["requestID"]?.ToString() ?? "", log with { Action = "production" }, ct);
            if (!answer.Ok || answer.Body?["binarySecurityToken"] is null)
            {
                await FailAsync(q, branchId, "production", answer, ct);
                results.Add(new("production", false, answer.MessageEn, answer.MessageAr, answer.LogId));
                return results;
            }
            var token = answer.Body["binarySecurityToken"]!.ToString();
            DateTime? expires = null;
            try { expires = ZCertificate.FromToken(token).NotAfterUtc; } catch (Exception ex) { logger.LogWarning(ex, "Could not read the production certificate expiry"); }
            var keep = new JsonObject { ["requestID"] = answer.Body["requestID"]?.ToString(), ["binarySecurityToken"] = token, ["secret"] = answer.Body["secret"]?.ToString(), ["receivedAtUtc"] = DateTime.UtcNow };
            await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?>
            {
                ["production_json_enc"] = ZatcaOnboarding.Protect(keep.ToJsonString(), config), ["cert_expires_at_utc"] = expires,
                ["step"] = "live", ["live_since_utc"] = DateTime.UtcNow, ["icv"] = 0, ["last_hash"] = ZatcaSigner.GenesisPih,
                ["failed_step"] = null, ["last_error_en"] = null, ["last_error_ar"] = null, ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
            }, cancellationToken: ct);
            /* Documents that were waiting for a working certificate go back in the queue. */
            await q.Query("sales.zatca_document").Where("branch_id", branchId).Where("status", "blocked")
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "queued", ["next_attempt_at_utc"] = DateTime.UtcNow, ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
            results.Add(new("production", true, "Production certificate received. This branch now signs and reports every invoice.", "تم استلام شهادة الإنتاج. يوقّع هذا الفرع الآن كل فاتورة ويبلغ عنها.", answer.LogId));
        }
        return results;
    }

    private static (string En, string Ar) CheckLabel(string name) => name switch
    {
        "01_simplified_cash" => ("Simplified invoice", "فاتورة مبسطة"),
        "05_simplified_credit_note" => ("Simplified credit note", "إشعار دائن مبسط"),
        "06_simplified_debit_note" => ("Simplified debit note", "إشعار مدين مبسط"),
        "07_standard_invoice" => ("Standard tax invoice", "فاتورة ضريبية"),
        "08_standard_credit_note" => ("Standard credit note", "إشعار دائن"),
        "09_standard_debit_note" => ("Standard debit note", "إشعار مدين"),
        _ => (name, name),
    };

    private static async Task FailAsync(QueryFactory q, long branchId, string step, ZAnswer a, CancellationToken ct) =>
        await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?>
        {
            ["failed_step"] = step, ["last_error_en"] = Cut(a.MessageEn, 1900), ["last_error_ar"] = Cut(a.MessageAr, 1900), ["updated_at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);

    /* ================================================================== test */

    /// <summary>
    /// "Send a test invoice": a sample simplified invoice with this branch's real details, signed by its certificate,
    /// checked here (hash, signature, QR) and then by ZATCA's compliance check (nothing is recorded as a real sale).
    /// </summary>
    public async Task<List<StepResult>> TestAsync(long branchId, string actor, CancellationToken ct)
    {
        var results = new List<StepResult>();
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var row = await UnitRowAsync(q, branchId, null, ct);
        if (row?["compliance_json_enc"] is null || row["private_key_enc"] is null)
            throw new ZatcaRuleException(409, "not_connected", "Connect this branch first (step 3).", "اربط هذا الفرع أولًا (الخطوة 3).");
        var (profile, _, _) = await ProfileAsync(conn, null, ct);
        var details = UnitDetails(row);
        var env = (string)row["environment"]!;
        var compliance = CredNode(row["compliance_json_enc"]);
        var certText = (row["production_json_enc"] is not null ? CredNode(row["production_json_enc"]) : compliance)["binarySecurityToken"]!.ToString();
        var cert = ZCertificate.FromToken(compliance["binarySecurityToken"]!.ToString());
        var keyPem = ZatcaOnboarding.Unprotect((string)row["private_key_enc"]!, config);
        long icv = 1; var pih = ZatcaSigner.GenesisPih;
        var docs = ZatcaSamples.ComplianceSet(Seller(profile, details), "0100", Riyadh(DateTime.UtcNow.AddMinutes(-1)), ref icv, ref pih, cert, keyPem, out var signed);
        var (_, doc) = docs[0];
        var s = signed[0];

        var check = SelfCheck(s.Xml, cert);
        var log = new ZatcaClient.LogContext(branchId, null, "Test invoice", "test", env, actor);
        await client.WriteLogAsync(log, null, null, s.Xml, string.Join("\n", check.Select(c => $"{(c.Ok ? "✓" : "✗")} {c.En}")), null, null,
            new ZAnswer { Ok = check.All(c => c.Ok), Side = check.All(c => c.Ok) ? null : "ours",
                MessageEn = check.All(c => c.Ok) ? "Test invoice built and signed; local checks passed." : "Test invoice failed a local check.",
                MessageAr = check.All(c => c.Ok) ? "تم إنشاء فاتورة الاختبار وتوقيعها؛ نجحت الفحوص المحلية." : "فشلت فاتورة الاختبار في فحص محلي." }, ct);
        results.AddRange(check.Select(c => new StepResult("local", c.Ok, c.En, c.Ar)));
        if (check.Any(c => !c.Ok)) return results;

        var live = (string)row["step"]! == "live";
        if (live && row["cert_expires_at_utc"] is DateTime until)
            results.Add(new("local", until > DateTime.UtcNow, $"Production certificate valid until {until:dd MMM yyyy}.", $"شهادة الإنتاج سارية حتى {until:yyyy-MM-dd}."));
        var answer = await client.ComplianceCheckAsync(env, (compliance["binarySecurityToken"]!.ToString(), compliance["secret"]!.ToString()), s, doc.Uuid, log, ct);
        if (live && answer.Http is 401 or 403)
        {
            /* Once a branch has its production certificate, ZATCA no longer answers test calls made with the compliance
               certificate (that is how ZATCA works, not a fault). The branch's real invoices are the proof. */
            var last = (await q.Query("sales.zatca_document").Where("branch_id", branchId).WhereIn("status", new[] { "reported", "cleared", "warning" })
                .OrderByDesc("answered_at_utc").Select("doc_no", "answered_at_utc").Limit(1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            results.Add(new("zatca", true,
                last is null
                    ? "ZATCA's test service is closed for this branch now that it is live (normal). Make a sale: it is reported to ZATCA within a minute and shows in ZATCA Detail."
                    : $"ZATCA's test service is closed for this branch now that it is live (normal). Its last real invoice, {last["doc_no"]}, was accepted by ZATCA.",
                last is null
                    ? "خدمة الاختبار لدى هيئة الزكاة مغلقة لهذا الفرع بعد ربطه بالإنتاج (أمر طبيعي). أتمّ عملية بيع: تُبلغ خلال دقيقة وتظهر في تفاصيل زاتكا."
                    : $"خدمة الاختبار لدى هيئة الزكاة مغلقة لهذا الفرع بعد ربطه بالإنتاج (أمر طبيعي). آخر فاتورة حقيقية {last["doc_no"]} قبلتها الهيئة.",
                answer.LogId));
            return results;
        }
        results.Add(new("zatca", answer.Ok, answer.Ok ? $"ZATCA checked the test invoice: {answer.MessageEn}" : answer.MessageEn,
            answer.Ok ? $"فحصت هيئة الزكاة فاتورة الاختبار: {answer.MessageAr}" : answer.MessageAr, answer.LogId));
        _ = certText;
        return results;
    }

    public sealed record Check(bool Ok, string En, string Ar);

    /// <summary>Re-reads a signed invoice the way ZATCA does: hash, signature, certificate digest and QR tags.</summary>
    public static List<Check> SelfCheck(string xml, ZCertificate cert)
    {
        var list = new List<Check>();
        var hash = ZatcaSigner.InvoiceHash(xml);
        var digest = Between(xml, "<ds:DigestValue>", "</ds:DigestValue>");
        list.Add(new(hash == digest, "Invoice hash matches the signed content.", "بصمة الفاتورة تطابق المحتوى الموقّع."));
        var sig = Between(xml, "<ds:SignatureValue>", "</ds:SignatureValue>");
        var sigOk = false;
        try { sigOk = ZatcaSigner.VerifyHash(Convert.FromBase64String(hash), sig, cert.PublicKeyDer); } catch { /* reported below */ }
        list.Add(new(sigOk, "Signature verifies with the branch certificate.", "التوقيع صحيح بشهادة الفرع."));
        var qrText = Between(xml, "<cbc:ID>QR</cbc:ID>", "</cac:AdditionalDocumentReference>");
        var qr = Between(qrText, "mimeCode=\"text/plain\">", "</cbc:EmbeddedDocumentBinaryObject>");
        var tags = string.IsNullOrEmpty(qr) ? new Dictionary<int, byte[]>() : ZatcaSigner.ReadQr(qr);
        var phase2 = tags.ContainsKey(6) && tags.ContainsKey(7) && tags.ContainsKey(8) && System.Text.Encoding.UTF8.GetString(tags[6]) == hash;
        list.Add(new(phase2, "QR carries the phase 2 fields (hash, signature, public key, certificate signature).", "رمز QR يحتوي حقول المرحلة الثانية (البصمة والتوقيع والمفتاح العام وتوقيع الشهادة)."));
        return list;
    }

    private static string Between(string s, string a, string b)
    {
        var i = s.IndexOf(a, StringComparison.Ordinal);
        if (i < 0) return "";
        i += a.Length;
        var j = s.IndexOf(b, i, StringComparison.Ordinal);
        return j < 0 ? "" : s[i..j];
    }

    /* ================================================================== signing at the till */

    /// <summary>
    /// Signs a sale or credit note inside its own transaction when the branch is live, and records it for reporting.
    /// A branch that is not connected gets the phase 1 QR. A sale is never stopped by ZATCA: if it cannot be signed
    /// now (e.g. a 0 % item without a reason), it is recorded as "not signed" with the reason, and signed later.
    /// </summary>
    public async Task<ZStamp> StampAsync(QueryFactory q, DbTransaction tx, long branchId, string docType, long docNo, long saleId,
        JsonObject sale, JsonObject? note, string? originalInvoiceNo, DateTime issuedUtc, long totalH, long vatH, CancellationToken ct)
    {
        var profileRow = (await q.Query("core.zatca_profile").Where("profile_id", 1).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var unit = await UnitRowAsync(q, branchId, tx, ct);
        var profile = profileRow is null ? null : JsonSerializer.Deserialize<ZProfile>((string)profileRow["details_json"]!, Json);
        var local = Riyadh(issuedUtc);
        if (unit is null || (string)unit["step"]! != "live" || profile is null)
        {
            var company = (await q.Query("core.company").OrderBy("company_id").GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            var seller = profile is not null ? (profile.SellerNameAr.Length > 0 ? profile.SellerNameAr : profile.SellerNameEn)
                : company?["name_ar"] as string ?? company?["name_en"] as string ?? "";
            var vat = profile?.VatNumber ?? company?["vat_number"] as string ?? "";
            return new ZStamp(1, ZatcaSigner.SimpleQr(seller, vat, local, totalH, vatH), null, null, null, null, "simplified", "not_connected", null, null, null);
        }

        var env = (string)unit["environment"]!;
        var source = new JsonObject { ["sale"] = sale.DeepClone(), ["note"] = note?.DeepClone(), ["originalInvoiceNo"] = originalInvoiceNo };
        var kindGuess = ZatcaMapper.IsVatNumber(ZatcaMapper.S(sale["buyer"], "vatNumber")) && ((string)unit["invoice_types"]!)[0] == '1' ? "standard" : "simplified";
        var docId = await q.Query("sales.zatca_document").InsertGetIdAsync<long>(new Dictionary<string, object?>
        {
            ["doc_type"] = docType, ["doc_no"] = docNo, ["sale_id"] = saleId, ["branch_id"] = branchId, ["environment"] = env, ["invoice_kind"] = kindGuess,
            ["status"] = "unsigned", ["issued_at_utc"] = issuedUtc, ["source_json"] = source.ToJsonString(), ["next_attempt_at_utc"] = DateTime.UtcNow,
            ["updated_at_utc"] = DateTime.UtcNow,
        }, tx, cancellationToken: ct);
        try
        {
            var stamp = await SignAsync(q, tx, docId, unit, profile, branchId, docType, docNo, source, issuedUtc, ct);
            return stamp;
        }
        catch (ZatcaMapper.MapException ex)
        {
            await q.Query("sales.zatca_document").Where("doc_id", docId).UpdateAsync(new Dictionary<string, object?>
            {
                ["side"] = "ours", ["message_en"] = Cut(ex.Message, 1900), ["message_ar"] = Cut(ex.Ar, 1900), ["updated_at_utc"] = DateTime.UtcNow,
            }, tx, cancellationToken: ct);
            var seller = profile.SellerNameAr.Length > 0 ? profile.SellerNameAr : profile.SellerNameEn;
            return new ZStamp(1, ZatcaSigner.SimpleQr(seller, profile.VatNumber, local, totalH, vatH), null, null, null, null, kindGuess, "unsigned", docId, ex.Message, ex.Ar);
        }
    }

    /// <summary>Takes the branch's next ICV (the UPDATE locks the device row until the transaction ends), signs, stores.</summary>
    private async Task<ZStamp> SignAsync(QueryFactory q, DbTransaction tx, long docId, IDictionary<string, object?> unit, ZProfile profile, long branchId,
        string docType, long docNo, JsonObject source, DateTime issuedUtc, CancellationToken ct)
    {
        await q.Query("core.zatca_unit").Where("branch_id", branchId).Where("step", "live").IncrementAsync("icv", 1, tx, cancellationToken: ct);
        unit = (await UnitRowAsync(q, branchId, tx, ct))!;
        var icv = Convert.ToInt64(unit["icv"]);
        var pih = unit["last_hash"] as string ?? ZatcaSigner.GenesisPih;
        var details = UnitDetails(unit);
        var types = (string)unit["invoice_types"]!;
        var seller = Seller(profile, details);
        var local = Riyadh(issuedUtc);
        var sale = (JsonObject)source["sale"]!;
        var note = source["note"] as JsonObject;
        var number = docNo.ToString(CultureInfo.InvariantCulture);
        ZDocument doc;
        if (docType == "invoice")
            doc = ZatcaMapper.FromSale(sale, seller, number, local, icv, pih, types[0] == '1', NullIfEmpty(profile.ZeroReasonCode), NullIfEmpty(profile.ZeroReason));
        else
        {
            var original = ZatcaMapper.S(source, "originalInvoiceNo") ?? "";
            var standard = types[0] == '1' && ZatcaMapper.IsVatNumber(ZatcaMapper.S(sale["buyer"], "vatNumber"));
            doc = ZatcaMapper.FromCreditNote(note ?? CancelNote(sale), sale, seller, number, original, local, icv, pih, standard,
                NullIfEmpty(profile.ZeroReasonCode), NullIfEmpty(profile.ZeroReason));
        }
        if (types[1] != '1' && doc.Simplified)
            throw new ZatcaMapper.MapException("This branch is registered for standard (B2B) invoices only, and this sale has no VAT-registered customer.",
                "هذا الفرع مسجل للفواتير الضريبية فقط، وهذه العملية بدون عميل مسجل ضريبيًا.");
        var prod = CredNode(unit["production_json_enc"]);
        var cert = ZCertificate.FromToken(prod["binarySecurityToken"]!.ToString());
        var keyPem = ZatcaOnboarding.Unprotect((string)unit["private_key_enc"]!, config);
        var signed = ZatcaSigner.Sign(doc, cert, keyPem);
        await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?> { ["last_hash"] = signed.Hash, ["updated_at_utc"] = DateTime.UtcNow }, tx, cancellationToken: ct);
        await q.Query("sales.zatca_document").Where("doc_id", docId).UpdateAsync(new Dictionary<string, object?>
        {
            ["invoice_kind"] = doc.Simplified ? "simplified" : "standard", ["uuid"] = doc.Uuid, ["icv"] = icv, ["pih"] = pih, ["hash"] = signed.Hash,
            ["qr"] = signed.QrBase64, ["xml"] = signed.Xml, ["status"] = "queued", ["signed_at_utc"] = DateTime.UtcNow, ["next_attempt_at_utc"] = DateTime.UtcNow,
            ["side"] = null, ["message_en"] = "Signed. Waiting to be sent to ZATCA.", ["message_ar"] = "تم التوقيع. بانتظار الإرسال لهيئة الزكاة.", ["updated_at_utc"] = DateTime.UtcNow,
        }, tx, cancellationToken: ct);
        return new ZStamp(2, signed.QrBase64, doc.Uuid, icv, signed.Hash, pih, doc.Simplified ? "simplified" : "standard", "queued", docId, null, null);
    }

    /// <summary>A cancelled sale, as a credit note for its full amount.</summary>
    public static JsonObject CancelNote(JsonObject sale) => new()
    {
        ["lines"] = new JsonArray((sale["lines"] as JsonArray ?? []).OfType<JsonObject>().Select(l => (JsonNode)new JsonObject
        {
            ["saleLineId"] = l["id"]?.DeepClone(), ["nameAr"] = l["nameAr"]?.DeepClone(), ["nameEn"] = l["nameEn"]?.DeepClone(),
            ["quantity"] = l["quantity"]?.DeepClone(), ["unitPriceH"] = l["unitPriceH"]?.DeepClone(),
        }).ToArray()),
        ["reason"] = "cancelled", ["note"] = sale["voidReason"]?.DeepClone(),
        ["subtotalH"] = sale["subtotalH"]?.DeepClone(), ["taxH"] = sale["taxH"]?.DeepClone(), ["totalH"] = sale["totalH"]?.DeepClone(),
        ["refundMethod"] = (sale["payments"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["method"]?.DeepClone() ?? "cash",
    };

    /* ================================================================== sending */

    private static readonly string[] Sendable = ["queued", "retrying", "unsigned"];
    private static readonly string[] ManualSendable = ["queued", "retrying", "unsigned", "rejected", "blocked", "sending"];

    /// <summary>Sends one document (report or clear). Manual sends also retry rejected and blocked ones.</summary>
    public async Task<IDictionary<string, object?>?> SendAsync(long docId, string actor, bool manual, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var row = (await q.Query("sales.zatca_document").Where("doc_id", docId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null) return null;
        var status = (string)row["status"]!;
        var stale = status == "sending" && row["updated_at_utc"] is DateTime at && at < DateTime.UtcNow.AddMinutes(-5);
        if (!(manual ? ManualSendable : Sendable).Contains(status) && !stale) return row;

        /* Claim it, so the worker and a button press never send it twice at once. */
        var claimed = await q.Query("sales.zatca_document").Where("doc_id", docId).Where("status", status)
            .UpdateAsync(new Dictionary<string, object?> { ["status"] = "sending", ["updated_at_utc"] = DateTime.UtcNow }, cancellationToken: ct);
        if (claimed == 0) return row;

        var branchId = Convert.ToInt64(row["branch_id"]);
        var docRef = $"{((string)row["doc_type"]! == "invoice" ? "Invoice" : "Credit note")} {row["doc_no"]}";
        var unit = await UnitRowAsync(q, branchId, null, ct);
        if (unit is null || (string)unit["step"]! != "live" || unit["production_json_enc"] is null)
        {
            await SetAsync(q, docId, "blocked", "setup", "This branch is not connected to ZATCA. Connect it (ZATCA setup) and the invoice is sent.",
                "هذا الفرع غير مربوط بهيئة الزكاة. اربطه (إعداد زاتكا) وستُرسل الفاتورة.", null, ct);
            return await DocAsync(q, docId, ct);
        }

        /* Not signed yet (it could not be when it was created): sign now, with the branch's next number in the chain. */
        if (row["xml"] is null)
        {
            try
            {
                await db.InTransactionAsync(async (c2, tx) =>
                {
                    var q2 = db.Query(c2);
                    var profileRow = (await q2.Query("core.zatca_profile").Where("profile_id", 1).GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
                    var profile = JsonSerializer.Deserialize<ZProfile>((string)profileRow["details_json"]!, Json)!;
                    var source = JsonNode.Parse((string)row["source_json"]!)!.AsObject();
                    var stamp = await SignAsync(q2, tx, docId, unit, profile, branchId, (string)row["doc_type"]!, Convert.ToInt64(row["doc_no"]), source,
                        DateTime.SpecifyKind(Convert.ToDateTime(row["issued_at_utc"]), DateTimeKind.Utc), ct);
                    await UpdateSaleStampAsync(q2, tx, row, stamp, ct);
                    return 0;
                }, ct);
            }
            catch (ZatcaMapper.MapException ex)
            {
                await SetAsync(q, docId, "unsigned", "ours", ex.Message, ex.Ar, null, ct);
                await client.WriteLogAsync(new(branchId, docId, docRef, "sign", (string)row["environment"]!, actor), null, null, null, null, null, null,
                    new ZAnswer { Side = "ours", MessageEn = ex.Message, MessageAr = ex.Ar }, ct);
                return await DocAsync(q, docId, ct);
            }
            row = (await DocAsync(q, docId, ct))!;
        }

        var env = (string)row["environment"]!;
        var auth = Creds(unit["production_json_enc"]);
        var log = new ZatcaClient.LogContext(branchId, docId, docRef, "report", env, actor);
        var standard = (string)row["invoice_kind"]! == "standard";
        await q.Query("sales.zatca_document").Where("doc_id", docId).UpdateAsync(new Dictionary<string, object?>
            { ["sent_at_utc"] = DateTime.UtcNow, ["attempts"] = Convert.ToInt32(row["attempts"]) + 1 }, cancellationToken: ct);
        var answer = standard
            ? await client.ClearAsync(env, auth, (string)row["xml"]!, (string)row["hash"]!, (string)row["uuid"]!, log with { Action = "clear" }, ct)
            : await client.ReportAsync(env, auth, (string)row["xml"]!, (string)row["hash"]!, (string)row["uuid"]!, log, ct);
        if (standard && answer.Http == 303)
            answer = await client.ReportAsync(env, auth, (string)row["xml"]!, (string)row["hash"]!, (string)row["uuid"]!, log, ct);

        var attempts = Convert.ToInt32(row["attempts"]) + 1;
        var values = new Dictionary<string, object?>
        {
            ["answered_at_utc"] = DateTime.UtcNow, ["zatca_status"] = answer.Body?["reportingStatus"]?.ToString() ?? answer.Body?["clearanceStatus"]?.ToString(),
            ["warnings_json"] = answer.Warnings.Count > 0 ? JsonSerializer.Serialize(answer.Warnings) : null,
            ["errors_json"] = answer.Errors.Count > 0 ? JsonSerializer.Serialize(answer.Errors) : null,
        };
        string newStatus;
        if (answer.Ok)
        {
            newStatus = answer.Warning ? "warning" : standard ? "cleared" : "reported";
            if (standard && answer.Body?["clearedInvoice"]?.ToString() is { Length: > 0 } cleared)
            {
                var clearedXml = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cleared));
                values["cleared_xml"] = clearedXml;
                var clearedQr = Between(Between(clearedXml, "<cbc:ID>QR</cbc:ID>", "</cac:AdditionalDocumentReference>"), "mimeCode=\"text/plain\">", "</cbc:EmbeddedDocumentBinaryObject>");
                if (clearedQr.Length > 0) values["qr"] = clearedQr;
            }
            values["next_attempt_at_utc"] = null;
        }
        else if (answer.Retry)
        {
            newStatus = "retrying";
            values["next_attempt_at_utc"] = DateTime.UtcNow.Add(Backoff(attempts));
        }
        else
        {
            newStatus = answer.Side == "setup" ? "blocked" : "rejected";
            values["next_attempt_at_utc"] = null;
        }
        await SetAsync(q, docId, newStatus, answer.Ok ? null : answer.Side, answer.MessageEn, answer.MessageAr, values, ct);
        var updated = (await DocAsync(q, docId, ct))!;
        await UpdateSaleStatusAsync(q, updated, ct);
        return updated;
    }

    public static TimeSpan Backoff(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromMinutes(1), 2 => TimeSpan.FromMinutes(3), 3 => TimeSpan.FromMinutes(10),
        4 => TimeSpan.FromMinutes(30), 5 => TimeSpan.FromHours(1), _ => TimeSpan.FromHours(2),
    };

    private static async Task SetAsync(QueryFactory q, long docId, string status, string? side, string en, string ar, Dictionary<string, object?>? extra, CancellationToken ct)
    {
        var values = extra ?? new Dictionary<string, object?>();
        values["status"] = status; values["side"] = side; values["message_en"] = Cut(en, 1900); values["message_ar"] = Cut(ar, 1900);
        values["updated_at_utc"] = DateTime.UtcNow;
        await q.Query("sales.zatca_document").Where("doc_id", docId).UpdateAsync(values, cancellationToken: ct);
    }

    public static async Task<IDictionary<string, object?>?> DocAsync(QueryFactory q, long docId, CancellationToken ct) =>
        (await q.Query("sales.zatca_document").Where("doc_id", docId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();

    /// <summary>Keeps the sale's own copy (what the till reprints) in step: QR and where it stands with ZATCA.</summary>
    private static async Task UpdateSaleStatusAsync(QueryFactory q, IDictionary<string, object?> doc, CancellationToken ct)
    {
        if ((string)doc["doc_type"]! != "invoice") return;
        var saleId = Convert.ToInt64(doc["sale_id"]);
        var sale = (await q.Query("sales.sale").Where("sale_id", saleId).Select("document_json").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (sale?["document_json"] is not string text) return;
        var json = JsonNode.Parse(text)!.AsObject();
        var z = json["zatca"] as JsonObject ?? new JsonObject();
        z["reportingStatus"] = (string)doc["status"]!;
        z["reportedAt"] = doc["answered_at_utc"] is DateTime t ? DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("O") : null;
        if (doc["qr"] is string qr) z["qrBase64"] = qr;
        z["messages"] = new JsonArray(new[] { doc["message_en"] as string }.Where(m => m is not null).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        json["zatca"] = z;
        await q.Query("sales.sale").Where("sale_id", saleId).UpdateAsync(new Dictionary<string, object?>
        {
            ["document_json"] = json.ToJsonString(), ["zatca_qr"] = doc["qr"] as string ?? "", ["updated_at_utc"] = DateTime.UtcNow,
        }, cancellationToken: ct);
    }

    private static async Task UpdateSaleStampAsync(QueryFactory q, DbTransaction tx, IDictionary<string, object?> doc, ZStamp stamp, CancellationToken ct)
    {
        if ((string)doc["doc_type"]! != "invoice") return;
        var saleId = Convert.ToInt64(doc["sale_id"]);
        var sale = (await q.Query("sales.sale").Where("sale_id", saleId).Select("document_json").GetAsync(tx, cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (sale?["document_json"] is not string text) return;
        var json = JsonNode.Parse(text)!.AsObject();
        json["zatca"] = StampJson(stamp, json["zatca"] as JsonObject);
        await q.Query("sales.sale").Where("sale_id", saleId).UpdateAsync(new Dictionary<string, object?>
        {
            ["document_json"] = json.ToJsonString(), ["zatca_uuid"] = stamp.Uuid ?? "", ["zatca_icv"] = stamp.Icv ?? 0, ["zatca_pih"] = stamp.Pih ?? "",
            ["zatca_hash"] = stamp.Hash ?? "", ["zatca_qr"] = stamp.Qr, ["updated_at_utc"] = DateTime.UtcNow,
        }, tx, cancellationToken: ct);
    }

    /// <summary>The "zatca" object the till keeps on a sale.</summary>
    public static JsonObject StampJson(ZStamp s, JsonObject? existing = null)
    {
        var z = existing ?? new JsonObject();
        z["phase"] = s.Phase; z["qrBase64"] = s.Qr; z["uuid"] = s.Uuid ?? ""; z["icv"] = s.Icv ?? 0; z["invoiceHash"] = s.Hash ?? "";
        z["previousInvoiceHash"] = s.Pih ?? ""; z["invoiceType"] = s.Kind; z["reportingStatus"] = s.Status; z["reportedAt"] = null;
        z["documentId"] = s.DocId; z["messages"] = new JsonArray(new[] { s.MessageEn }.Where(m => m is not null).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        return z;
    }

    /// <summary>After the transaction that created it commits: send straight away, without holding up the till.</summary>
    public void SendSoon(long? docId, string actor)
    {
        if (docId is not long id) return;
        var tenant = PosApi.Tenancy.TenantContext.Current;
        _ = Task.Run(async () =>
        {
            PosApi.Tenancy.TenantContext.Current = tenant;
            try { await SendAsync(id, actor, manual: false, CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "ZATCA send of document {DocId} failed; the worker retries it", id); }
            finally { PosApi.Tenancy.TenantContext.Current = null; }
        });
    }

    /// <summary>One round for the current client: everything due, oldest first, in each branch's ICV order.</summary>
    public async Task<int> SendDueAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var due = (await q.Query("sales.zatca_document")
            .Where(w => w.WhereIn("status", Sendable).Where(x => x.WhereNull("next_attempt_at_utc").OrWhere("next_attempt_at_utc", "<=", DateTime.UtcNow))
                .OrWhere(x => x.Where("status", "sending").Where("updated_at_utc", "<", DateTime.UtcNow.AddMinutes(-5))))
            .OrderBy("branch_id").OrderBy("icv").OrderBy("doc_id").Select("doc_id").Limit(100).GetAsync<long>(cancellationToken: ct)).ToList();
        var sent = 0;
        foreach (var id in due)
        {
            if (ct.IsCancellationRequested) break;
            await SendAsync(id, "Automatic", manual: false, ct);
            sent++;
        }
        return sent;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static string? Cut(string? s, int max) => s is null ? null : s.Length > max ? s[..max] : s;
}
