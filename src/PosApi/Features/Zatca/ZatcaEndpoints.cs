using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Zatca;

/// <summary>
/// ZATCA phase 2 for the business (POSMAIN) and, through the same handlers, for Ayn acting for a client:
/// overview per branch, details, one-OTP connect, test invoice, documents with a send button, and the full log.
/// </summary>
public static class ZatcaEndpoints
{
    public sealed record ProfileBody(ZProfile? Profile, bool? OptedOut);
    public sealed record UnitBody(string Environment, string InvoiceTypes, ZUnitDetails Details);
    public sealed record ConnectBody(string? Otp);
    public sealed record SendAllBody(long? BranchId);

    public static void MapZatcaEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/zatca").WithTags("ZATCA").RequireRateLimiting("standard");
        var view = PermissionPolicy.For("zatca.view");
        var manage = PermissionPolicy.For("zatca.manage");

        g.MapGet("/status", (IDb db, CancellationToken ct) => StatusAsync(db, ct)).RequireAuthorization(view);
        g.MapGet("/overview", (IDb db, ZatcaService z, CancellationToken ct) => OverviewAsync(db, z, ct)).RequireAuthorization(view);
        g.MapPut("/profile", (ProfileBody b, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => SaveProfileAsync(b, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapPut("/units/{branchId:long}", (long branchId, UnitBody b, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => SaveUnitAsync(branchId, b, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapPost("/units/{branchId:long}/connect", (long branchId, ConnectBody b, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => ConnectAsync(branchId, b, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapPost("/units/{branchId:long}/test", (long branchId, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => TestAsync(branchId, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapPost("/units/{branchId:long}/reset", (long branchId, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => ResetAsync(branchId, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapGet("/documents", (IDb db, long? branchId, string? status, string? search, DateOnly? from, DateOnly? to, int? page, CancellationToken ct) =>
            DocumentsAsync(db, branchId, status, search, from, to, page, ct)).RequireAuthorization(view);
        g.MapGet("/documents/{docId:long}", (long docId, IDb db, CancellationToken ct) => DocumentAsync(docId, db, ct)).RequireAuthorization(view);
        g.MapPost("/documents/{docId:long}/send", (long docId, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => SendAsync(docId, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapPost("/documents/send-all", (SendAllBody b, IDb db, ZatcaService z, ICurrentUser u, CancellationToken ct) => SendAllAsync(b, db, z, u.Username, ct)).RequireAuthorization(manage);
        g.MapGet("/logs", (IDb db, long? branchId, long? docId, string? outcome, string? action, string? search, int? page, CancellationToken ct) =>
            LogsAsync(db, branchId, docId, outcome, action, search, page, ct)).RequireAuthorization(view);
        g.MapGet("/logs/{logId:long}", (long logId, IDb db, CancellationToken ct) => LogAsync(logId, db, ct)).RequireAuthorization(view);
    }

    /* ================================================================== status (dashboard, quick links) */

    internal static async Task<IResult> StatusAsync(IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return Results.Ok(await SummaryAsync(db, conn, ct));
    }

    /// <summary>
    /// state: opted_out | not_started | in_progress | live | attention. "attention" means something needs a person:
    /// a rejected or blocked document, a branch stopped at a failed step, or a certificate expiring within 30 days.
    /// </summary>
    internal static async Task<object> SummaryAsync(IDb db, System.Data.Common.DbConnection conn, CancellationToken ct)
    {
        var q = db.Query(conn);
        var profile = (await q.Query("core.zatca_profile").Where("profile_id", 1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        var branches = (await q.Query("core.branch").Where("is_active", true).Select("branch_id").GetAsync<long>(cancellationToken: ct)).ToList();
        var units = (await q.Query("core.zatca_unit").Select("branch_id", "step", "failed_step", "cert_expires_at_utc", "environment").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Where(u => branches.Contains(Convert.ToInt64(u["branch_id"]))).ToList();
        var counts = (await q.Query("sales.zatca_document").GroupBy("status").SelectRaw("status, COUNT(*) AS n").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToDictionary(r => (string)r["status"]!, r => Convert.ToInt64(r["n"]));
        var oldest = await q.Query("sales.zatca_document").WhereIn("status", new[] { "queued", "retrying", "unsigned", "sending" }).MinAsync<DateTime?>("issued_at_utc", cancellationToken: ct);
        long C(params string[] s) => s.Sum(k => counts.GetValueOrDefault(k));
        var live = units.Count(u => (string)u["step"]! == "live");
        var failedSteps = units.Count(u => u["failed_step"] is string);
        var expiring = units.Count(u => u["cert_expires_at_utc"] is DateTime e && e < DateTime.UtcNow.AddDays(30));
        var optedOut = profile is not null && Convert.ToBoolean(profile["opted_out"]);
        var attention = C("rejected", "blocked", "unsigned") > 0 || failedSteps > 0 || expiring > 0
            || (oldest is DateTime o && o < DateTime.UtcNow.AddHours(-20));
        var state = optedOut ? "opted_out"
            : attention && live > 0 ? "attention"
            : live > 0 && live >= branches.Count ? "live"
            : units.Count > 0 || profile is not null ? (attention ? "attention" : "in_progress")
            : "not_started";
        return new
        {
            state, optedOut, branchesTotal = branches.Count, branchesLive = live,
            environments = units.Where(u => (string)u["step"]! == "live").Select(u => (string)u["environment"]!).Distinct(),
            pending = C("queued", "retrying", "sending"), unsigned = C("unsigned"), rejected = C("rejected"), blocked = C("blocked"),
            warnings = C("warning"), reported = C("reported", "cleared", "warning"), failedSteps, expiringCertificates = expiring,
            oldestPendingHours = oldest is DateTime od ? Math.Round((DateTime.UtcNow - od).TotalHours, 1) : (double?)null,
        };
    }

    /* ================================================================== overview */

    internal static async Task<IResult> OverviewAsync(IDb db, ZatcaService z, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var (profile, optedOut, saved) = await z.ProfileAsync(conn, null, ct);
        var branches = (await q.Query("core.branch").OrderBy("branch_id").Select("branch_id", "code", "name_ar", "name_en", "address_en", "address_ar", "is_active").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var units = (await q.Query("core.zatca_unit").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
            .ToDictionary(u => Convert.ToInt64(u["branch_id"]));
        var counts = (await q.Query("sales.zatca_document").GroupBy("branch_id", "status").SelectRaw("branch_id, status, COUNT(*) AS n, MAX(answered_at_utc) AS last_at").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var company = (await q.Query("core.company").OrderBy("company_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        return Results.Ok(new
        {
            profile, profileSaved = saved, optedOut,
            profileErrors = saved ? Errors(ZatcaService.ValidateProfile(profile)) : new Dictionary<string, object>(),
            environments = ZatcaService.Environments, invoiceTypeOptions = ZatcaService.InvoiceTypeOptions,
            summary = await SummaryAsync(db, conn, ct),
            branches = branches.Select(b =>
            {
                var id = Convert.ToInt64(b["branch_id"]);
                units.TryGetValue(id, out var u);
                var mine = counts.Where(c => Convert.ToInt64(c["branch_id"]) == id).ToList();
                return new
                {
                    branchId = Id(id), code = b["code"] as string, nameEn = b["name_en"] as string, nameAr = b["name_ar"] as string,
                    isActive = Convert.ToBoolean(b["is_active"]),
                    unit = u is null ? null : UnitView(u),
                    suggested = u is null ? new ZUnitDetails { BranchName = b["name_en"] as string ?? "", City = company?["city"] as string ?? "", DeviceName = $"{b["name_en"]} counter" } : null,
                    counts = mine.ToDictionary(c => (string)c["status"]!, c => Convert.ToInt64(c["n"])),
                    lastAnsweredAtUtc = mine.Select(c => c["last_at"] as DateTime?).Max() is DateTime l ? DateTime.SpecifyKind(l, DateTimeKind.Utc) : (DateTime?)null,
                };
            }),
        });
    }

    internal static object UnitView(IDictionary<string, object?> u)
    {
        var step = (string)u["step"]!;
        return new
        {
            environment = (string)u["environment"]!, invoiceTypes = (string)u["invoice_types"]!, details = ZatcaService.UnitDetails(u), step,
            failedStep = u["failed_step"] as string, lastErrorEn = u["last_error_en"] as string, lastErrorAr = u["last_error_ar"] as string,
            certExpiresAtUtc = Utc(u["cert_expires_at_utc"]), liveSinceUtc = Utc(u["live_since_utc"]), icv = Convert.ToInt64(u["icv"]),
            checks = u["checks_json"] is string c ? JsonNode.Parse(c) : null, updatedAtUtc = Utc(u["updated_at_utc"]), updatedBy = u["updated_by"] as string,
            hasCompliance = u["compliance_json_enc"] is string, hasProduction = u["production_json_enc"] is string,
            /* The five steps the screen shows, in order: business details → branch → certificate → checks → live. */
            steps = new
            {
                details = true,
                certificate = step is "compliance" or "checks" or "live",
                checks = step is "checks" or "live",
                live = step == "live",
            },
        };
    }

    /* ================================================================== save */

    internal static async Task<IResult> SaveProfileAsync(ProfileBody body, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var (current, currentOptOut, saved) = await z.ProfileAsync(conn, null, ct);
        var profile = body.Profile is null ? current : body.Profile with
        {
            VatNumber = body.Profile.VatNumber.Trim(), CrNumber = body.Profile.CrNumber.Trim(),
            SellerNameAr = body.Profile.SellerNameAr.Trim(), SellerNameEn = body.Profile.SellerNameEn.Trim(),
        };
        var optedOut = body.OptedOut ?? currentOptOut;
        if (!optedOut && body.Profile is not null)
        {
            var errors = ZatcaService.ValidateProfile(profile);
            if (errors.Count > 0) return Invalid(errors);
        }
        var values = new Dictionary<string, object?>
        {
            ["details_json"] = JsonSerializer.Serialize(profile, ZatcaService.Json), ["opted_out"] = optedOut,
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
        };
        if (!saved) { values["profile_id"] = 1; await q.Query("core.zatca_profile").InsertAsync(values, cancellationToken: ct); }
        else await q.Query("core.zatca_profile").Where("profile_id", 1).UpdateAsync(values, cancellationToken: ct);
        /* The seller's identity is inside every certificate: if it changed, live branches must reconnect. */
        if (saved && (current.VatNumber != profile.VatNumber || current.SellerNameAr != profile.SellerNameAr || current.SellerNameEn != profile.SellerNameEn))
            await q.Query("core.zatca_unit").WhereNot("step", "details").UpdateAsync(new Dictionary<string, object?>
            {
                ["step"] = "details", ["failed_step"] = null, ["last_error_en"] = "The business name or VAT number changed. Reconnect this branch with a new OTP.",
                ["last_error_ar"] = "تغير اسم المنشأة أو الرقم الضريبي. أعد ربط هذا الفرع برمز تحقق جديد.", ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
            }, cancellationToken: ct);
        return await OverviewAsync(db, z, ct);
    }

    internal static async Task<IResult> SaveUnitAsync(long branchId, UnitBody body, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        if (!ZatcaService.Environments.Contains(body.Environment))
            return Results.Json(ApiError.Create("bad_environment", "Choose Developer sandbox, Simulation or Production.", "اختر بيئة المطورين أو المحاكاة أو الإنتاج."), statusCode: 422);
        if (!ZatcaService.InvoiceTypeOptions.Contains(body.InvoiceTypes))
            return Results.Json(ApiError.Create("bad_types", "Choose which invoices this branch issues.", "اختر أنواع الفواتير التي يصدرها هذا الفرع."), statusCode: 422);
        var d = body.Details with
        {
            BuildingNumber = body.Details.BuildingNumber.Trim(), PostalCode = body.Details.PostalCode.Trim(), AdditionalNumber = body.Details.AdditionalNumber.Trim(),
        };
        var errors = ZatcaService.ValidateUnit(d);
        if (errors.Count > 0) return Invalid(errors);
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        if (!await q.Query("core.branch").Where("branch_id", branchId).ExistsAsync(cancellationToken: ct))
            return Results.Json(ApiError.Create("not_found", "That branch does not exist.", "هذا الفرع غير موجود."), statusCode: 404);
        var existing = await z.UnitRowAsync(q, branchId, null, ct);
        var old = existing is null ? null : ZatcaService.UnitDetails(existing);
        d = d with { DeviceSerial = old?.DeviceSerial is { Length: > 0 } s ? s : $"1-Nazad|2-POS|3-{Guid.NewGuid()}" };
        /* What the certificate is built from changed: the branch must reconnect (a new OTP). */
        var changed = existing is null || (string)existing["environment"]! != body.Environment || (string)existing["invoice_types"]! != body.InvoiceTypes
            || JsonSerializer.Serialize(old, ZatcaService.Json) != JsonSerializer.Serialize(d, ZatcaService.Json);
        var values = new Dictionary<string, object?>
        {
            ["environment"] = body.Environment, ["invoice_types"] = body.InvoiceTypes, ["details_json"] = JsonSerializer.Serialize(d, ZatcaService.Json),
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
        };
        if (existing is null)
        {
            values["branch_id"] = branchId; values["step"] = "details"; values["icv"] = 0;
            await q.Query("core.zatca_unit").InsertAsync(values, cancellationToken: ct);
        }
        else
        {
            if (changed && (string)existing["step"]! != "details")
            {
                values["step"] = "details"; values["failed_step"] = null;
                values["last_error_en"] = "Details changed. Reconnect this branch with a new OTP to issue a new certificate.";
                values["last_error_ar"] = "تغيرت البيانات. أعد ربط هذا الفرع برمز تحقق جديد لإصدار شهادة جديدة.";
            }
            await q.Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(values, cancellationToken: ct);
        }
        return await OverviewAsync(db, z, ct);
    }

    internal static async Task<IResult> ConnectAsync(long branchId, ConnectBody body, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        try
        {
            var steps = await z.ConnectAsync(branchId, body.Otp, actor, ct);
            await using var conn = await db.OpenAsync(ct);
            var unit = await z.UnitRowAsync(db.Query(conn), branchId, null, ct);
            return Results.Ok(new { ok = steps.All(s => s.Ok), steps, unit = unit is null ? null : UnitView(unit) });
        }
        catch (ZatcaRuleException ex) { return Results.Json(ApiError.Create(ex.Code, ex.Message, ex.Ar), statusCode: ex.Status); }
    }

    internal static async Task<IResult> TestAsync(long branchId, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        try
        {
            var steps = await z.TestAsync(branchId, actor, ct);
            return Results.Ok(new { ok = steps.All(s => s.Ok), steps });
        }
        catch (ZatcaRuleException ex) { return Results.Json(ApiError.Create(ex.Code, ex.Message, ex.Ar), statusCode: ex.Status); }
    }

    internal static async Task<IResult> ResetAsync(long branchId, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await db.Query(conn).Query("core.zatca_unit").Where("branch_id", branchId).UpdateAsync(new Dictionary<string, object?>
        {
            ["step"] = "details", ["failed_step"] = null, ["last_error_en"] = null, ["last_error_ar"] = null, ["private_key_enc"] = null, ["csr_pem"] = null,
            ["compliance_json_enc"] = null, ["production_json_enc"] = null, ["checks_json"] = null, ["cert_expires_at_utc"] = null,
            ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = actor,
        }, cancellationToken: ct);
        return await OverviewAsync(db, z, ct);
    }

    /* ================================================================== documents */

    private static readonly string[] DocListColumns =
    [
        "doc_id", "doc_type", "doc_no", "sale_id", "branch_id", "environment", "invoice_kind", "uuid", "icv", "hash", "status", "attempts",
        "next_attempt_at_utc", "issued_at_utc", "signed_at_utc", "sent_at_utc", "answered_at_utc", "zatca_status", "side", "message_en", "message_ar",
        "warnings_json", "errors_json", "updated_at_utc",
    ];

    internal static async Task<IResult> DocumentsAsync(IDb db, long? branchId, string? status, string? search, DateOnly? from, DateOnly? to, int? page, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var query = db.Query(conn).Query("sales.zatca_document");
        if (branchId is not null) query.Where("branch_id", branchId);
        var groups = new Dictionary<string, string[]>
        {
            ["attention"] = ["rejected", "blocked", "unsigned"], ["waiting"] = ["queued", "retrying", "sending"], ["done"] = ["reported", "cleared", "warning"],
        };
        if (!string.IsNullOrWhiteSpace(status)) query.WhereIn("status", groups.TryGetValue(status, out var set) ? set : [status]);
        if (from is not null) query.Where("issued_at_utc", ">=", from.Value.ToDateTime(TimeOnly.MinValue).AddHours(-3));
        if (to is not null) query.Where("issued_at_utc", "<", to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue).AddHours(-3));
        if (long.TryParse(search, out var no)) query.Where(w => w.Where("doc_no", no).OrWhere("sale_id", no));
        var total = await query.Clone().CountAsync<long>(cancellationToken: ct);
        var p = Math.Max(1, page ?? 1);
        var rows = (await query.OrderByDesc("doc_id").Select(DocListColumns).Offset((p - 1) * 50).Limit(50).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return Results.Ok(new { total, page = p, pageSize = 50, items = rows.Select(DocView) });
    }

    internal static object DocView(IDictionary<string, object?> r)
    {
        var status = (string)r["status"]!;
        return new
        {
            docId = Id(Convert.ToInt64(r["doc_id"])), docType = (string)r["doc_type"]!, docNo = Id(Convert.ToInt64(r["doc_no"])), saleId = Id(Convert.ToInt64(r["sale_id"])),
            branchId = Id(Convert.ToInt64(r["branch_id"])), environment = r["environment"] as string, invoiceKind = r["invoice_kind"] as string,
            uuid = r["uuid"] as string, icv = r["icv"] is null ? (long?)null : Convert.ToInt64(r["icv"]), hash = r["hash"] as string, status,
            /* Where it is: 1 signed → 2 waiting to send → 3 sent → 4 ZATCA answered. "stuckAt" names the step it stopped at. */
            stage = status switch { "unsigned" => 0, "queued" => 2, "sending" => 3, "retrying" or "blocked" => 2, _ => 4 },
            stuckAt = status switch { "unsigned" => "sign", "retrying" => "send", "blocked" => "send", "rejected" => "zatca", _ => null },
            attempts = Convert.ToInt32(r["attempts"]), nextAttemptAtUtc = Utc(r["next_attempt_at_utc"]), issuedAtUtc = Utc(r["issued_at_utc"]),
            signedAtUtc = Utc(r["signed_at_utc"]), sentAtUtc = Utc(r["sent_at_utc"]), answeredAtUtc = Utc(r["answered_at_utc"]),
            zatcaStatus = r["zatca_status"] as string, side = r["side"] as string, messageEn = r["message_en"] as string, messageAr = r["message_ar"] as string,
            warnings = r["warnings_json"] is string w ? JsonNode.Parse(w) : null, errors = r["errors_json"] is string e ? JsonNode.Parse(e) : null,
            overdue = status is "queued" or "retrying" or "unsigned" or "blocked" && r["issued_at_utc"] is DateTime at && at < DateTime.UtcNow.AddHours(-20),
        };
    }

    internal static async Task<IResult> DocumentAsync(long docId, IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var r = await ZatcaService.DocAsync(q, docId, ct);
        if (r is null) return Results.Json(ApiError.Create("not_found", "That document was not found.", "لم يتم العثور على المستند."), statusCode: 404);
        var logs = (await q.Query("core.zatca_log").Where("doc_id", docId).OrderByDesc("log_id").Limit(50)
            .Select("log_id", "at_utc", "action", "http_status", "duration_ms", "outcome", "side", "message_en", "message_ar", "actor").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().Select(LogRow);
        return Results.Ok(new { document = DocView(r), xml = r["xml"] as string, clearedXml = r["cleared_xml"] as string, qr = r["qr"] as string, qrFields = QrFields(r["qr"] as string), logs });
    }

    /// <summary>The QR's tags in words, so a support person can compare with a scanner app.</summary>
    internal static object? QrFields(string? qr)
    {
        if (string.IsNullOrEmpty(qr)) return null;
        try
        {
            var tags = ZatcaSigner.ReadQr(qr);
            string T(int k) => tags.TryGetValue(k, out var v) ? Encoding.UTF8.GetString(v) : "";
            return new
            {
                phase = tags.ContainsKey(7) && tags.ContainsKey(8) ? 2 : 1, seller = T(1), vatNumber = T(2), timestamp = T(3), total = T(4), vat = T(5),
                hash = T(6), hasSignature = tags.ContainsKey(7), hasPublicKey = tags.ContainsKey(8), hasCertificateSignature = tags.ContainsKey(9),
            };
        }
        catch (FormatException) { return null; }
    }

    internal static async Task<IResult> SendAsync(long docId, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        var row = await z.SendAsync(docId, actor, manual: true, ct);
        return row is null ? Results.Json(ApiError.Create("not_found", "That document was not found.", "لم يتم العثور على المستند."), statusCode: 404)
            : Results.Ok(DocView(row));
    }

    internal static async Task<IResult> SendAllAsync(SendAllBody body, IDb db, ZatcaService z, string actor, CancellationToken ct)
    {
        List<long> ids;
        await using (var conn = await db.OpenAsync(ct))
        {
            var query = db.Query(conn).Query("sales.zatca_document").WhereIn("status", new[] { "queued", "retrying", "unsigned", "blocked" });
            if (body.BranchId is not null) query.Where("branch_id", body.BranchId);
            ids = (await query.OrderBy("branch_id").OrderBy("icv").OrderBy("doc_id").Select("doc_id").Limit(200).GetAsync<long>(cancellationToken: ct)).ToList();
        }
        var results = new List<object>();
        foreach (var id in ids)
        {
            var r = await z.SendAsync(id, actor, manual: true, ct);
            if (r is not null) results.Add(DocView(r));
        }
        return Results.Ok(new { sent = results.Count, items = results });
    }

    /* ================================================================== log */

    internal static async Task<IResult> LogsAsync(IDb db, long? branchId, long? docId, string? outcome, string? action, string? search, int? page, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var query = db.Query(conn).Query("core.zatca_log");
        if (branchId is not null) query.Where("branch_id", branchId);
        if (docId is not null) query.Where("doc_id", docId);
        if (!string.IsNullOrWhiteSpace(outcome)) query.Where("outcome", outcome);
        if (!string.IsNullOrWhiteSpace(action)) query.Where("action", action);
        if (!string.IsNullOrWhiteSpace(search)) query.WhereLike("doc_ref", $"%{search}%");
        var total = await query.Clone().CountAsync<long>(cancellationToken: ct);
        var p = Math.Max(1, page ?? 1);
        var rows = (await query.OrderByDesc("log_id").Select("log_id", "at_utc", "branch_id", "doc_id", "doc_ref", "action", "environment", "method", "url",
            "http_status", "duration_ms", "outcome", "side", "message_en", "message_ar", "actor").Offset((p - 1) * 50).Limit(50).GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>();
        return Results.Ok(new { total, page = p, pageSize = 50, items = rows.Select(LogRow) });
    }

    internal static async Task<IResult> LogAsync(long logId, IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var r = (await db.Query(conn).Query("core.zatca_log").Where("log_id", logId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (r is null) return Results.Json(ApiError.Create("not_found", "That log entry was not found.", "لم يتم العثور على السجل."), statusCode: 404);
        return Results.Ok(new { entry = LogRow(r), request = r["request_text"] as string, response = r["response_text"] as string });
    }

    private static object LogRow(IDictionary<string, object?> r) => new
    {
        logId = Id(Convert.ToInt64(r["log_id"])), atUtc = Utc(r["at_utc"]),
        branchId = r.TryGetValue("branch_id", out var b) && b is not null ? Id(Convert.ToInt64(b)) : null,
        docId = r.TryGetValue("doc_id", out var d) && d is not null ? Id(Convert.ToInt64(d)) : null,
        docRef = r.TryGetValue("doc_ref", out var dr) ? dr as string : null, action = (string)r["action"]!,
        environment = r.TryGetValue("environment", out var e) ? e as string : null, method = r.TryGetValue("method", out var m) ? m as string : null,
        url = r.TryGetValue("url", out var u) ? u as string : null, httpStatus = r["http_status"] is null ? (int?)null : Convert.ToInt32(r["http_status"]),
        durationMs = r["duration_ms"] is null ? (int?)null : Convert.ToInt32(r["duration_ms"]), outcome = (string)r["outcome"]!, side = r["side"] as string,
        messageEn = r["message_en"] as string, messageAr = r["message_ar"] as string, actor = r["actor"] as string,
    };

    /* ================================================================== helpers */

    private static IResult Invalid(Dictionary<string, (string En, string Ar)> errors) => Results.Json(new
    {
        code = "invalid", messageEn = "Some details need fixing.", messageAr = "بعض البيانات تحتاج تصحيحًا.",
        fieldErrors = errors.ToDictionary(e => e.Key, e => new[] { e.Value.En }),
        fieldErrorsAr = errors.ToDictionary(e => e.Key, e => new[] { e.Value.Ar }),
    }, statusCode: 422);

    private static Dictionary<string, object> Errors(Dictionary<string, (string En, string Ar)> e) =>
        e.ToDictionary(x => x.Key, x => (object)new { en = x.Value.En, ar = x.Value.Ar });

    private static string Id(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static DateTime? Utc(object? v) => v is DateTime d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
}
