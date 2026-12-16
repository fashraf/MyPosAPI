using System.Text.Json;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Features.Billing;
using PosApi.Tenancy;
using SqlKata.Execution;

namespace PosApi.Features.Legal;

/// <summary>One point of the ten-point summary: a fixed icon name (POSMAIN draws it), a short title and one sentence.</summary>
public sealed record SummaryPoint(string Icon, string TitleEn, string TitleAr, string En, string Ar);

public sealed record LegalDocBody(string? Version, string? TitleEn, string? TitleAr, string? BodyEn, string? BodyAr, List<SummaryPoint>? Summary, string? ChangeNote, bool? RequireAccept);
public sealed record AcceptBody(long? DocId);

/// <summary>
/// The terms of use: versioned in the control database, edited and published in Ayn, shown in POSMAIN at sign-in and
/// in its footer, with a ten-point summary. Every user accepts each version that asks for it once; the acceptance is
/// kept with the time, address and device. Version 1.0 (Arabic and English, as approved on 2026-12-16) is added on
/// first use. The cancellation policy is not a stored document: it is written from the policy settings
/// (see <see cref="Cancellation"/>) so the text people read and the amounts worked out can never disagree.
/// </summary>
public static class Legal
{
    public const string Terms = "terms";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly SemaphoreSlim SeedLock = new(1, 1);

    /// <summary>Icons POSMAIN knows how to draw for a summary point.</summary>
    public static readonly string[] Icons =
        ["contract", "store", "users", "card", "refund", "database", "lock", "ban", "scale", "landmark", "wifi", "receipt", "support", "bell", "shield", "clock"];

    public static readonly SummaryPoint[] DefaultSummary =
    [
        new("contract", "A binding agreement", "اتفاقية ملزمة",
            "Creating an account or using Nazad means you accept these terms. They are an electronic contract between you and Nazad AI (Riyadh).",
            "إنشاء حساب أو استخدام نزاد يعني موافقتك على هذه الشروط، وهي عقد إلكتروني بينك وبين شركة نزاد إيه آي (الرياض)."),
        new("store", "What you get", "ما تحصل عليه",
            "Point of sale, invoices, stock and a cloud dashboard. Many functions keep working offline and sync when you are back online.",
            "نقاط بيع وفواتير ومخزون ولوحة سحابية، وكثير من الوظائف تعمل دون إنترنت وتتزامن عند عودة الاتصال."),
        new("users", "Your account and staff", "حسابك وموظفوك",
            "The owner manages staff accounts and permissions. Keep passwords private: actions taken from your account are your responsibility.",
            "المالك يدير حسابات الموظفين وصلاحياتهم. حافظ على سرية كلمات المرور، فأنت مسؤول عما يتم من حسابك."),
        new("card", "Subscription and fees", "الاشتراك والرسوم",
            "Fees and VAT are due on their dates. New prices apply only when you renew. Unpaid fees can lead to the service being paused.",
            "الرسوم والضريبة مستحقة في مواعيدها، والأسعار الجديدة تطبق عند التجديد فقط، وعدم السداد قد يوقف الخدمة."),
        new("refund", "Cancelling", "الإلغاء",
            "You can cancel at any time from the Subscription page. Any refund follows the cancellation policy and is shown before you confirm.",
            "يمكنك الإلغاء في أي وقت من صفحة الاشتراك، وأي استرداد يتبع سياسة الإلغاء ويظهر لك قبل التأكيد."),
        new("database", "Your data is yours", "بياناتك ملكك",
            "Business data you enter stays yours. We back it up, and you can ask for a copy when you leave, within the retention period.",
            "البيانات التي تدخلها تبقى ملكك، ونحتفظ بنسخ احتياطية، ويمكنك طلب نسخة منها عند المغادرة خلال مدة الاحتفاظ."),
        new("lock", "Privacy and confidentiality", "الخصوصية والسرية",
            "Personal data is handled under Saudi Arabia's Personal Data Protection Law, and both sides keep confidential information private.",
            "تعالج البيانات الشخصية وفق نظام حماية البيانات الشخصية في المملكة، ويلتزم الطرفان بسرية المعلومات."),
        new("ban", "Fair use", "الاستخدام المشروع",
            "No unlawful use, hacking, copying or reselling the system. Serious misuse can end the service immediately.",
            "يُمنع الاستخدام غير النظامي أو الاختراق أو النسخ أو إعادة البيع، وقد تنهي الإساءة الجسيمة الخدمة فورًا."),
        new("scale", "Limits of liability", "حدود المسؤولية",
            "Nazad is not liable for indirect losses or your devices and internet. Its total liability is capped at the fees of the last 12 months.",
            "لا تتحمل نزاد الخسائر غير المباشرة أو أعطال أجهزتك والإنترنت، ومسؤوليتها الإجمالية بحد أقصى رسوم آخر ١٢ شهرًا."),
        new("landmark", "Saudi law and changes", "النظام السعودي والتعديلات",
            "Saudi law applies and disputes go to the Riyadh courts after 30 days of trying to settle. We tell you before material changes.",
            "تخضع الاتفاقية لأنظمة المملكة، وتُحال النزاعات إلى محاكم الرياض بعد ٣٠ يومًا من محاولة التسوية، ونبلغك قبل أي تعديل جوهري."),
    ];

    static string Seed(string name)
    {
        using var s = typeof(Legal).Assembly.GetManifestResourceStream("legal." + name)
            ?? throw new InvalidOperationException("Missing embedded " + name);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>Adds version 1.0 of the terms the first time they are asked for.</summary>
    static async Task EnsureSeedAsync(ControlStore control, CancellationToken ct)
    {
        await using (var c0 = await control.OpenAsync(ct))
            if (await control.Query(c0).Query("control.legal_doc").Where("kind", Terms).CountAsync<long>(cancellationToken: ct) > 0) return;
        await SeedLock.WaitAsync(ct);
        try
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            if (await q.Query("control.legal_doc").Where("kind", Terms).CountAsync<long>(cancellationToken: ct) > 0) return;
            var now = DateTime.UtcNow;
            await q.Query("control.legal_doc").InsertAsync(new Dictionary<string, object?>
            {
                ["kind"] = Terms, ["version"] = "1.0", ["status"] = "published", ["title_en"] = "Nazad Terms of Use", ["title_ar"] = "اتفاقية استخدام نزاد",
                ["body_en"] = Seed("terms-v1-english.md"), ["body_ar"] = Seed("terms-v1-arabic.md"), ["summary_json"] = JsonSerializer.Serialize(DefaultSummary, Json),
                ["change_note"] = "First version", ["require_accept"] = true, ["published_at_utc"] = now, ["published_by"] = "seed",
                ["created_at_utc"] = now, ["updated_at_utc"] = now, ["updated_by"] = "seed",
            }, cancellationToken: ct);
        }
        finally { SeedLock.Release(); }
    }

    public static async Task<IDictionary<string, object?>?> PublishedAsync(ControlStore control, string kind, CancellationToken ct)
    {
        if (kind == Terms) await EnsureSeedAsync(control, ct);
        await using var c = await control.OpenAsync(ct);
        return (await control.Query(c).Query("control.legal_doc").Where("kind", kind).Where("status", "published").OrderByDesc("doc_id").Limit(1)
            .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
    }

    public static List<SummaryPoint> SummaryOf(object? raw)
    {
        if (raw is not string s || string.IsNullOrWhiteSpace(s)) return [];
        try { return JsonSerializer.Deserialize<List<SummaryPoint>>(s, Json) ?? []; } catch (JsonException) { return []; }
    }

    public static object View(IDictionary<string, object?> r, bool body = true) => new
    {
        docId = Convert.ToInt64(r["doc_id"]), kind = r["kind"], version = r["version"], status = r["status"],
        titleEn = r["title_en"], titleAr = r["title_ar"],
        bodyEn = body ? r["body_en"] : null, bodyAr = body ? r["body_ar"] : null,
        summary = SummaryOf(r["summary_json"]), changeNote = r["change_note"], requireAccept = r["require_accept"] is true,
        publishedAtUtc = r["published_at_utc"], publishedBy = r["published_by"], updatedAtUtc = r["updated_at_utc"], updatedBy = r["updated_by"],
    };

    public static void MapLegal(this IEndpointRouteBuilder app)
    {
        /* Anyone (the sign-in page shows them before signing in). */
        app.MapGet("/api/legal/terms", async (ControlStore control, CancellationToken ct) =>
        {
            var d = await PublishedAsync(control, Terms, ct);
            return d is null ? Results.NotFound() : Results.Ok(View(d));
        }).AllowAnonymous().RequireRateLimiting("standard").WithTags("Legal");
        app.MapGet("/api/legal/cancellation", async (ControlStore control, CancellationToken ct) =>
            Results.Ok(Cancellation.PolicyDocument(await Cancellation.PolicyAsync(control, ct))))
            .AllowAnonymous().RequireRateLimiting("standard").WithTags("Legal");

        /* The signed-in user: which version is current and whether they accepted it. */
        var b = app.MapGroup("/api/business/legal").WithTags("Legal").RequireAuthorization().RequireRateLimiting("standard");
        b.MapGet("", async (ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            var d = await PublishedAsync(control, Terms, ct);
            if (d is null) return Results.Ok(new { terms = (object?)null, accepted = true, mustAccept = false });
            var t = TenantContext.Current;
            DateTime? at = null;
            if (t is not null && long.TryParse(u.UserId, out var uid))
            {
                await using var c = await control.OpenAsync(ct);
                at = (await control.Query(c).Query("control.legal_acceptance").Where("tenant_id", t.Id).Where("user_id", uid).Where("doc_id", d["doc_id"])
                    .Select("accepted_at_utc").GetAsync<DateTime?>(cancellationToken: ct)).FirstOrDefault();
            }
            var accepted = at is not null || t is null;
            return Results.Ok(new
            {
                terms = View(d, body: false), accepted, acceptedAtUtc = at,
                mustAccept = !accepted && d["require_accept"] is true,
            });
        });
        b.MapPost("/accept", async (AcceptBody body, ControlStore control, ICurrentUser u, HttpContext http, CancellationToken ct) =>
        {
            var t = TenantContext.Current;
            var d = await PublishedAsync(control, Terms, ct);
            if (d is null || t is null) return Results.Ok(new { accepted = true });
            /* Only the version on screen can be accepted: if a newer one was published meanwhile, show that one. */
            if (body.DocId is { } id && id != Convert.ToInt64(d["doc_id"]))
                return BillingEndpoints.Fail(409, "terms_changed", "A newer version of the terms was just published. Please read it.", "صدر إصدار أحدث من الشروط للتو، يرجى الاطلاع عليه.");
            if (!long.TryParse(u.UserId, out var uid)) return Results.Ok(new { accepted = true });
            var now = DateTime.UtcNow;
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var exists = await q.Query("control.legal_acceptance").Where("tenant_id", t.Id).Where("user_id", uid).Where("doc_id", d["doc_id"]).CountAsync<long>(cancellationToken: ct) > 0;
            if (!exists)
                await q.Query("control.legal_acceptance").InsertAsync(new Dictionary<string, object?>
                {
                    ["tenant_id"] = t.Id, ["user_id"] = uid, ["username"] = u.Username, ["doc_id"] = d["doc_id"], ["kind"] = Terms, ["version"] = d["version"],
                    ["accepted_at_utc"] = now, ["ip"] = http.Connection.RemoteIpAddress?.ToString(),
                    ["user_agent"] = Trim(http.Request.Headers.UserAgent.ToString(), 300),
                }, cancellationToken: ct);
            return Results.Ok(new { accepted = true, acceptedAtUtc = now });
        });

        /* Ayn: versions, editing a draft, publishing, who accepted. */
        var a = app.MapGroup("/api/sa/legal").WithTags("Ayn").RequireRateLimiting("standard")
            .RequireAuthorization(p => p.RequireRole(SuperAdmin.SuperAdminEndpoints.Role));
        a.MapGet("", async (ControlStore control, CancellationToken ct) =>
        {
            await EnsureSeedAsync(control, ct);
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var docs = (await q.Query("control.legal_doc").Where("kind", Terms).OrderByDesc("doc_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            var counts = (await q.Query("control.legal_acceptance").Select("doc_id").SelectRaw("COUNT(*) AS n").SelectRaw("COUNT(DISTINCT tenant_id) AS clients")
                .GroupBy("doc_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>()
                .ToDictionary(r => Convert.ToInt64(r["doc_id"]), r => (Users: Convert.ToInt64(r["n"]), Clients: Convert.ToInt64(r["clients"])));
            var tenants = await q.Query("control.tenant").Where("status", "active").CountAsync<long>(cancellationToken: ct);
            return Results.Ok(new
            {
                icons = Icons, activeClients = tenants,
                versions = docs.Select(d =>
                {
                    var n = counts.GetValueOrDefault(Convert.ToInt64(d["doc_id"]));
                    return new { doc = View(d, body: false), acceptedUsers = n.Users, acceptedClients = n.Clients };
                }),
            });
        });
        a.MapGet("/{docId:long}", async (long docId, ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var d = (await control.Query(c).Query("control.legal_doc").Where("doc_id", docId).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().FirstOrDefault();
            return d is null ? Results.NotFound() : Results.Ok(View(d));
        });
        a.MapGet("/{docId:long}/acceptances", async (long docId, ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var rows = (await q.Query("control.legal_acceptance as a").LeftJoin("control.tenant as t", "t.tenant_id", "a.tenant_id").Where("a.doc_id", docId)
                .Select("a.tenant_id", "t.name", "a.username", "a.accepted_at_utc", "a.ip", "a.user_agent").OrderByDesc("a.accepted_at_utc").Limit(1000)
                .GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
            return Results.Ok(rows.Select(r => new { tenantId = r["tenant_id"], client = r["name"], username = r["username"], acceptedAtUtc = r["accepted_at_utc"], ip = r["ip"], device = r["user_agent"] }));
        });
        /* A new draft, copied from the newest version. */
        a.MapPost("", async (ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            await EnsureSeedAsync(control, ct);
            await using var c = await control.OpenAsync(ct);
            var q = control.Query(c);
            var draft = (await q.Query("control.legal_doc").Where("kind", Terms).Where("status", "draft").Select("doc_id").GetAsync<long>(cancellationToken: ct)).FirstOrDefault();
            if (draft > 0) return Results.Ok(new { docId = draft });
            var last = (await q.Query("control.legal_doc").Where("kind", Terms).OrderByDesc("doc_id").Limit(1).GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().First();
            var now = DateTime.UtcNow;
            var id = await q.Query("control.legal_doc").InsertGetIdAsync<long>(new Dictionary<string, object?>
            {
                ["kind"] = Terms, ["version"] = NextVersion(last["version"] as string), ["status"] = "draft", ["title_en"] = last["title_en"], ["title_ar"] = last["title_ar"],
                ["body_en"] = last["body_en"], ["body_ar"] = last["body_ar"], ["summary_json"] = last["summary_json"], ["require_accept"] = true,
                ["created_at_utc"] = now, ["updated_at_utc"] = now, ["updated_by"] = u.Username,
            }, cancellationToken: ct);
            return Results.Ok(new { docId = id });
        });
        a.MapPut("/{docId:long}", async (long docId, LegalDocBody body, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (Invalid(body) is { } err) return Fail(err);
            await using var c = await control.OpenAsync(ct);
            var n = await control.Query(c).Query("control.legal_doc").Where("doc_id", docId).Where("status", "draft").UpdateAsync(Row(body, u.Username), cancellationToken: ct);
            return n == 0 ? Fail("Only a draft can be changed. Start a new version to change published terms.") : Results.Ok(new { saved = true });
        });
        a.MapPost("/{docId:long}/publish", async (long docId, LegalDocBody body, ControlStore control, ICurrentUser u, CancellationToken ct) =>
        {
            if (Invalid(body) is { } err) return Fail(err);
            await using var c = await control.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            var q = control.Query(c);
            var row = Row(body, u.Username);
            row["status"] = "published"; row["published_at_utc"] = DateTime.UtcNow; row["published_by"] = u.Username;
            row["require_accept"] = body.RequireAccept ?? true;
            if (await q.Query("control.legal_doc").Where("doc_id", docId).Where("status", "draft").UpdateAsync(row, tx, cancellationToken: ct) == 0)
            {
                await tx.RollbackAsync(ct);
                return Fail("Only a draft can be published.");
            }
            await q.Query("control.legal_doc").Where("kind", Terms).Where("status", "published").Where("doc_id", "<>", docId)
                .UpdateAsync(new Dictionary<string, object?> { ["status"] = "archived" }, tx, cancellationToken: ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { published = true });
        });
        a.MapDelete("/{docId:long}", async (long docId, ControlStore control, CancellationToken ct) =>
        {
            await using var c = await control.OpenAsync(ct);
            var n = await control.Query(c).Query("control.legal_doc").Where("doc_id", docId).Where("status", "draft").DeleteAsync(cancellationToken: ct);
            return n == 0 ? Fail("Only a draft can be deleted.") : Results.Ok(new { deleted = true });
        });
    }

    static Dictionary<string, object?> Row(LegalDocBody b, string who) => new()
    {
        ["version"] = b.Version!.Trim(), ["title_en"] = b.TitleEn!.Trim(), ["title_ar"] = b.TitleAr!.Trim(),
        ["body_en"] = b.BodyEn!.Replace("\r\n", "\n").Trim() + "\n", ["body_ar"] = b.BodyAr!.Replace("\r\n", "\n").Trim() + "\n",
        ["summary_json"] = JsonSerializer.Serialize((b.Summary ?? []).Select(p => p with
        {
            Icon = Icons.Contains(p.Icon) ? p.Icon : "contract",
            TitleEn = p.TitleEn.Trim(), TitleAr = p.TitleAr.Trim(), En = p.En.Trim(), Ar = p.Ar.Trim(),
        }), Json),
        ["change_note"] = string.IsNullOrWhiteSpace(b.ChangeNote) ? null : Trim(b.ChangeNote.Trim(), 400),
        ["updated_at_utc"] = DateTime.UtcNow, ["updated_by"] = who,
    };

    static string? Invalid(LegalDocBody b)
    {
        if (string.IsNullOrWhiteSpace(b.Version) || b.Version.Trim().Length > 20) return "Give the version a short number, e.g. 1.1.";
        if (string.IsNullOrWhiteSpace(b.TitleEn) || string.IsNullOrWhiteSpace(b.TitleAr)) return "Both titles (English and Arabic) are needed.";
        if (string.IsNullOrWhiteSpace(b.BodyEn) || string.IsNullOrWhiteSpace(b.BodyAr)) return "Both texts (English and Arabic) are needed.";
        if (b.BodyEn.Length > 300_000 || b.BodyAr.Length > 300_000) return "The text is too long (300,000 characters at most).";
        var points = b.Summary ?? [];
        if (points.Count is < 1 or > 12) return "The summary needs 1 to 12 points (10 is best).";
        if (points.Any(p => string.IsNullOrWhiteSpace(p.TitleEn) || string.IsNullOrWhiteSpace(p.TitleAr) || string.IsNullOrWhiteSpace(p.En) || string.IsNullOrWhiteSpace(p.Ar)))
            return "Every summary point needs a title and a sentence in English and Arabic.";
        if (points.Any(p => p.En.Length > 300 || p.Ar.Length > 300)) return "Keep each summary point under 300 characters.";
        return null;
    }

    static string NextVersion(string? v)
    {
        var parts = (v ?? "1.0").Split('.');
        return parts.Length == 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) ? $"{major}.{minor + 1}" : (v ?? "1") + ".1";
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
    static IResult Fail(string en) => Results.Json(new { code = "validation_failed", message = en, messageEn = en }, statusCode: 422);
}
