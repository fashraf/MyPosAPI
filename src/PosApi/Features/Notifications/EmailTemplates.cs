using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PosApi.Features.Notifications;

/// <summary>
/// Clean, table-based HTML emails that render the same in Gmail, Outlook and phone mail apps (inline styles only).
/// Arabic first, English under it; codes and numbers large and easy to copy.
/// </summary>
public static class EmailTemplates
{
    private const string Ink = "#111827", Quiet = "#6b7280", Line = "#e5e7eb", Soft = "#f9fafb", Brand = "#0f2030";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Sar(long h) => (h / 100m).ToString("#,0.00", CultureInfo.InvariantCulture);

    /// <summary>The frame every email shares.</summary>
    public static string Frame(string business, string titleAr, string titleEn, string bodyAr, string bodyEn, string? middle = null, string? preheader = null) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"></head>"
        + "<body style=\"margin:0;padding:0;background:#f3f4f6;font-family:Segoe UI,Tahoma,Arial,sans-serif;color:" + Ink + "\">"
        /* The line inbox lists show next to the subject. */
        + (preheader is null ? "" : "<div style=\"display:none;max-height:0;overflow:hidden;opacity:0\">" + E(preheader) + "</div>")
        + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#f3f4f6;padding:24px 12px\"><tr><td align=\"center\">"
        + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:560px;background:#ffffff;border:1px solid " + Line + ";border-radius:12px;overflow:hidden\">"
        + "<tr><td style=\"background:" + Brand + ";padding:16px 24px;color:#ffffff;font-size:16px;font-weight:600\">" + E(business) + "</td></tr>"
        /* A sign-in code comes first, right under the business name: nothing to scroll past while someone waits. */
        + (middle is not null && preheader is not null ? "<tr><td style=\"padding:22px 24px 6px\">" + middle + "</td></tr>" : "")
        + "<tr><td dir=\"rtl\" style=\"padding:24px 24px 8px;text-align:right\"><div style=\"font-size:20px;font-weight:700;margin-bottom:6px\">" + titleAr + "</div>"
        + "<div style=\"font-size:15px;line-height:1.8;color:" + Ink + "\">" + bodyAr + "</div></td></tr>"
        + (middle is null || preheader is not null ? "" : "<tr><td style=\"padding:8px 24px\">" + middle + "</td></tr>")
        + "<tr><td dir=\"ltr\" style=\"padding:8px 24px 24px;text-align:left;border-top:1px solid " + Line + "\"><div style=\"font-size:18px;font-weight:700;margin:14px 0 6px\">" + titleEn + "</div>"
        + "<div style=\"font-size:14px;line-height:1.7;color:" + Ink + "\">" + bodyEn + "</div></td></tr>"
        + "<tr><td style=\"background:" + Soft + ";padding:14px 24px;font-size:12px;color:" + Quiet + ";text-align:center\">" + E(business) + "<br><a href=\"https://nazadapp.com\" style=\"color:" + Quiet + ";text-decoration:none\">Powered by <b>Nazad</b> · مقدم من نزاد</a></td></tr>"
        + "</table></td></tr></table></body></html>";

    /// <summary>A big code in a box, easy to read and to copy: one tap selects exactly the digits (no spaces in the
    /// text itself; the gaps are only letter spacing), and the code is also the first word of the subject line, which is
    /// what phones offer to copy or autofill.</summary>
    public static string CodeBox(string code) =>
        "<div style=\"text-align:center;margin:8px 0\"><span style=\"display:inline-block;font-family:Consolas,Menlo,monospace;font-size:36px;font-weight:700;letter-spacing:8px;"
        + "padding:14px 18px 14px 26px;border:1px dashed #9ca3af;border-radius:10px;background:" + Soft + ";color:" + Ink + ";user-select:all;-webkit-user-select:all\">" + E(code) + "</span>"
        + "<div style=\"font-size:12px;color:" + Quiet + ";margin-top:6px\">اضغط على الرمز لتحديده ونسخه · Tap the code to select and copy it</div></div>";

    public static (string Subject, string Html) Otp(string business, string code, int minutes, bool reset, DateTime? expiresAtUtc = null)
    {
        /* Riyadh time for "valid until". */
        var until = expiresAtUtc is null ? "" : expiresAtUtc.Value.AddHours(3).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var untilAr = until.Length > 0 ? $" (حتى {until})" : "";
        var untilEn = until.Length > 0 ? $" (until {until} Riyadh time)" : "";
        return reset
            ? ($"{code} is your password reset code · {business}",
               Frame(business, "رمز إعادة تعيين كلمة المرور", "Password reset code",
                   $"استخدم هذا الرمز لتعيين كلمة مرور جديدة لحسابك في <b>{E(business)}</b>. صالح لمدة {minutes} دقائق{untilAr}.",
                   $"Use this code to set a new password for your <b>{E(business)}</b> account. It expires in {minutes} minutes{untilEn}. If you did not ask for it, ignore this email.", CodeBox(code), $"{code} · {business}"))
            : ($"{code} is your sign-in code · {business}",
               Frame(business, "رمز الدخول", "Your sign-in code",
                   $"استخدم هذا الرمز لتسجيل الدخول إلى <b>{E(business)}</b>. صالح لمدة {minutes} دقائق{untilAr}. لا تشاركه مع أحد.",
                   $"Use this code to sign in to <b>{E(business)}</b>. It expires in {minutes} minutes{untilEn}. Never share it with anyone.", CodeBox(code), $"{code} · {business}"));
    }

    /// <summary>What a new client gets: shown in the activation email, two per row, English with Arabic under it.</summary>
    private static readonly (string Icon, string Tint, string En, string EnLine, string Ar, string ArLine)[] Features =
    [
        ("🧾", "#e0f2fe", "Point of Sale & Orders", "Fast checkout, dine-in tables, takeaway and delivery, split bills and every payment type.",
                           "نقطة البيع والطلبات", "دفع سريع، طاولات داخلية، سفري وتوصيل، تقسيم الفاتورة وكل طرق الدفع."),
        ("🚚", "#fef3c7", "Logistics & Dispatch", "Kitchen screens, collection and dispatch boards, drivers and live order status.",
                           "الخدمات اللوجستية والتوصيل", "شاشات المطبخ، لوحات الاستلام والتوصيل، السائقون وحالة الطلب لحظيًا."),
        ("👥", "#ede9fe", "User Management", "Roles and permissions, branch access, quick passkey sign-in on the till.",
                           "إدارة المستخدمين", "الأدوار والصلاحيات، الوصول حسب الفرع، ودخول سريع برمز على نقطة البيع."),
        ("📦", "#dcfce7", "Inventory & Ingredients", "Stock in every branch, recipes, receiving, vendors and low-stock alerts.",
                           "المخزون والمكونات", "مخزون كل فرع، الوصفات، الاستلام، الموردون وتنبيهات نقص المخزون."),
        ("📊", "#fee2e2", "Finance & Reports", "Live dashboard, sales, profit and loss, sessions and cash-up reports.",
                           "المالية والتقارير", "لوحة مباشرة، المبيعات، الأرباح والخسائر، الورديات وتقارير إقفال الصندوق."),
        ("🏛️", "#e0e7ff", "ZATCA e-Invoicing", "Phase 2 ready: QR invoices, credit notes and reporting handled for you.",
                           "الفوترة الإلكترونية (زاتكا)", "جاهز للمرحلة الثانية: فواتير برمز QR وإشعارات دائنة وإرسال تلقائي."),
        ("❤️", "#fce7f3", "Customers & Offers", "Customer profiles, discounts, combos and promotions that apply themselves.",
                           "العملاء والعروض", "ملفات العملاء، الخصومات، الوجبات المجمعة والعروض التي تُطبَّق تلقائيًا."),
        ("📱", "#f1f5f9", "Branches & Mobile App", "Every branch in one place, POS on Android phones, keeps selling offline.",
                           "الفروع وتطبيق الجوال", "كل الفروع في مكان واحد، نقطة بيع على جوالات أندرويد، وتعمل دون اتصال."),
    ];

    /// <summary>The kinds of business Nazad runs end to end. Shown in the activation email; the one matching the sign-up leads.</summary>
    private static readonly (string Id, string[] Types, string Icon, string En, string EnShort, string Ar, string ArShort, string[] EnPoints, string[] ArPoints)[] Industries =
    [
        ("food", ["restaurant", "cafe", "bakery"], "🍽️", "Restaurants & cafés", "Tables, kitchen, delivery", "المطاعم والمقاهي", "طاولات، مطبخ، توصيل",
            ["Dine-in tables, takeaway and delivery in one till", "Kitchen screens with timers, then collection and drivers", "Recipes take ingredients out of stock as you sell"],
            ["الصالة والسفري والتوصيل في نقطة بيع واحدة", "شاشات مطبخ بمؤقتات ثم الاستلام والسائقون", "الوصفات تخصم المكونات من المخزون مع كل بيع"]),
        ("retail", ["retail", "grocery", "wholesale"], "🛍️", "Retail & grocery", "Barcodes, stock, suppliers", "التجزئة والبقالة", "باركود، مخزون، موردون",
            ["Scan barcodes and sell in seconds", "Stock per branch with receiving, counts and low-stock alerts", "Vendors, purchase bills and what you owe them"],
            ["امسح الباركود وبِع في ثوانٍ", "مخزون لكل فرع مع الاستلام والجرد وتنبيهات النقص", "الموردون وفواتير الشراء والمستحقات"]),
        ("beauty", ["barber", "salon"], "💈", "Barbers & salons", "Services, staff, quick checkout", "الحلاقة والصالونات", "خدمات، موظفون، دفع سريع",
            ["Your services and prices on one tap-to-sell screen", "Each sale linked to the staff member who served", "Customer profiles and offers that bring them back"],
            ["خدماتك وأسعارها في شاشة بيع بلمسة", "كل عملية مرتبطة بالموظف الذي قدّم الخدمة", "ملفات العملاء وعروض تعيدهم إليك"]),
        ("laundry", ["laundry"], "🧺", "Laundry & dry cleaning", "Tickets, ready, pickup", "المغاسل والتنظيف الجاف", "تذاكر، جاهزية، استلام",
            ["A numbered ticket for every customer order", "Track each order from received to ready to collected", "Pay now or on pickup, with customer credit"],
            ["تذكرة مرقّمة لكل طلب عميل", "تتبّع الطلب من الاستلام إلى الجاهزية ثم التسليم", "الدفع الآن أو عند الاستلام مع رصيد العميل"]),
        ("services", ["repair", "professional", "education"], "🛠️", "Repair & services", "Jobs, parts, invoices", "الصيانة والخدمات", "أعمال، قطع، فواتير",
            ["Sell services and parts on the same invoice", "Customer history for every job", "ZATCA invoices and credit notes handled for you"],
            ["بِع الخدمات والقطع في الفاتورة نفسها", "سجل العميل لكل عمل", "فواتير زاتكا والإشعارات الدائنة تلقائيًا"]),
        ("more", [], "✨", "And more", "Any shop, end to end", "والمزيد", "أي نشاط، من البداية للنهاية",
            ["Sell, stock, team and finance in one system", "Every branch and device in one place", "Arabic and English, online or offline"],
            ["البيع والمخزون والفريق والمالية في نظام واحد", "كل الفروع والأجهزة في مكان واحد", "بالعربية والإنجليزية، متصلًا أو دون اتصال"]),
    ];

    private static string IndustrySection(string? businessType)
    {
        var type = (businessType ?? "").Trim().ToLowerInvariant();
        var mine = Industries.FirstOrDefault(i => i.Types.Contains(type));
        if (mine.Id is null) mine = Industries[^1];
        var sb = new StringBuilder();
        /* Made for you: the industry the owner picked, both languages side by side. */
        sb.Append("<tr><td class=\"pad\" style=\"padding:14px 28px 4px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border:1px solid #c7d2fe;background:#eef2ff;border-radius:12px\"><tr>")
          .Append("<td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"ltr\" style=\"padding:14px 16px\"><div style=\"font-size:20px\">").Append(mine.Icon).Append("</div>")
          .Append("<div style=\"font-size:15px;font-weight:700;color:#1e3a8a;margin:4px 0 6px\">Made for ").Append(E(mine.Id == "more" ? "your business" : mine.En.ToLowerInvariant())).Append("</div>");
        foreach (var p in mine.EnPoints) sb.Append("<div style=\"font-size:12px;line-height:1.7;color:").Append(Ink).Append("\">✓ ").Append(E(p)).Append("</div>");
        sb.Append("</td><td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"rtl\" style=\"padding:14px 16px;text-align:right\"><div style=\"font-size:20px\">&nbsp;</div>")
          .Append("<div style=\"font-size:15px;font-weight:700;color:#1e3a8a;margin:4px 0 6px\">").Append(E(mine.Id == "more" ? "مصمَّم لمنشأتك" : "صُمِّم لقطاع " + mine.Ar)).Append("</div>");
        foreach (var p in mine.ArPoints) sb.Append("<div style=\"font-size:12px;line-height:1.9;color:").Append(Ink).Append("\">✓ ").Append(E(p)).Append("</div>");
        sb.Append("</td></tr></table></td></tr>");
        /* Not only restaurants: every kind of business, three to a row. */
        sb.Append("<tr><td class=\"pad\" style=\"padding:14px 22px 0\"><div style=\"font-size:12px;font-weight:700;letter-spacing:1.2px;text-transform:uppercase;color:").Append(Quiet)
          .Append(";padding:0 6px 6px\">One system for every business · نظام واحد لكل الأنشطة</div><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\">");
        for (var i = 0; i < Industries.Length; i += 3)
        {
            sb.Append("<tr>");
            for (var j = i; j < i + 3 && j < Industries.Length; j++)
            {
                var x = Industries[j];
                var on = x.Id == mine.Id;
                sb.Append("<td class=\"fcol\" width=\"33%\" valign=\"top\" style=\"padding:5px\"><div style=\"border:1px solid ").Append(on ? "#1e3a8a" : Line)
                  .Append(";border-radius:10px;padding:10px;text-align:center;background:").Append(on ? "#eef2ff" : "#ffffff").Append("\"><div style=\"font-size:20px\">").Append(x.Icon).Append("</div>")
                  .Append("<div dir=\"ltr\" style=\"font-size:12px;font-weight:700;color:").Append(Ink).Append("\">").Append(E(x.En)).Append("</div>")
                  .Append("<div dir=\"ltr\" style=\"font-size:11px;color:").Append(Quiet).Append("\">").Append(E(x.EnShort)).Append("</div>")
                  .Append("<div dir=\"rtl\" style=\"font-size:12px;font-weight:700;color:").Append(Ink).Append(";margin-top:4px\">").Append(E(x.Ar)).Append("</div>")
                  .Append("<div dir=\"rtl\" style=\"font-size:11px;color:").Append(Quiet).Append("\">").Append(E(x.ArShort)).Append("</div></div></td>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</table></td></tr>");
        return sb.ToString();
    }

    private static string FeatureCell((string Icon, string Tint, string En, string EnLine, string Ar, string ArLine) f) =>
        "<td class=\"fcol\" width=\"50%\" valign=\"top\" style=\"padding:6px\">"
        + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border:1px solid " + Line + ";border-radius:10px;background:#ffffff\"><tr><td style=\"padding:14px\">"
        + "<div style=\"width:36px;height:36px;line-height:36px;text-align:center;border-radius:9px;background:" + f.Tint + ";font-size:18px;margin-bottom:8px\">" + f.Icon + "</div>"
        + "<div dir=\"ltr\" style=\"font-size:14px;font-weight:700;color:" + Ink + "\">" + E(f.En) + "</div>"
        + "<div dir=\"ltr\" style=\"font-size:12px;line-height:1.55;color:" + Quiet + ";margin-top:2px\">" + E(f.EnLine) + "</div>"
        + "<div dir=\"rtl\" style=\"text-align:right;border-top:1px dashed " + Line + ";margin-top:9px;padding-top:8px;font-size:14px;font-weight:700;color:" + Ink + "\">" + E(f.Ar) + "</div>"
        + "<div dir=\"rtl\" style=\"text-align:right;font-size:12px;line-height:1.7;color:" + Quiet + ";margin-top:2px\">" + E(f.ArLine) + "</div>"
        + "</td></tr></table></td>";

    /// <summary>
    /// The sign-up email: the activation code first (someone is waiting on the code screen), then what activates with it,
    /// as a two-column grid of feature cards, each in English and Arabic. Stacks to one column on phones.
    /// </summary>
    public static (string Subject, string Html) SignUp(string business, string ownerName, string code, int minutes, DateTime expiresAtUtc, int trialDays, string? businessType = null)
    {
        var until = expiresAtUtc.AddHours(3).ToString("HH:mm", CultureInfo.InvariantCulture);
        var grid = new StringBuilder();
        for (var i = 0; i < Features.Length; i += 2)
            grid.Append("<tr>").Append(FeatureCell(Features[i])).Append(i + 1 < Features.Length ? FeatureCell(Features[i + 1]) : "<td class=\"fcol\" width=\"50%\"></td>").Append("</tr>");

        var html =
            "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<style>@media only screen and (max-width:520px){.fcol{display:block!important;width:100%!important;box-sizing:border-box}.pad{padding-left:16px!important;padding-right:16px!important}}</style></head>"
            + "<body style=\"margin:0;padding:0;background:#eef2f7;font-family:Segoe UI,Tahoma,Arial,sans-serif;color:" + Ink + "\">"
            + "<div style=\"display:none;max-height:0;overflow:hidden;opacity:0\">" + E($"{code} · Activate {business} · {trialDays}-day free trial") + "</div>"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#eef2f7;padding:24px 10px\"><tr><td align=\"center\">"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:620px;background:#ffffff;border-radius:14px;overflow:hidden;border:1px solid " + Line + "\">"
            /* Header: the platform, since the business is brand new. */
            + "<tr><td class=\"pad\" style=\"background:linear-gradient(135deg,#0f2030,#1e3a8a);background-color:#0f2030;padding:26px 28px;color:#ffffff\">"
            + "<div style=\"font-size:22px;font-weight:800;letter-spacing:.5px\">Nazad <span style=\"font-weight:400;opacity:.75\">· نزاد</span></div>"
            + "<div style=\"font-size:13px;opacity:.8;margin-top:4px\">More than a POS — your whole business, one place · أكثر من نقطة بيع</div></td></tr>"
            /* The code. */
            + "<tr><td class=\"pad\" style=\"padding:26px 28px 8px;text-align:center\">"
            + "<div style=\"font-size:13px;color:" + Quiet + "\">Your activation code · رمز التفعيل</div>"
            + CodeBox(code)
            + "<div style=\"font-size:12px;color:" + Quiet + "\">Valid for " + minutes + " minutes (until " + until + " Riyadh time) · صالح لمدة " + minutes + " دقائق (حتى " + until + ")</div></td></tr>"
            /* Welcome, both languages side by side. */
            + "<tr><td class=\"pad\" style=\"padding:18px 22px 4px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>"
            + "<td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"ltr\" style=\"padding:6px\"><div style=\"font-size:18px;font-weight:700\">Welcome, " + E(ownerName) + "</div>"
            + "<div style=\"font-size:13px;line-height:1.7;color:" + Ink + ";margin-top:4px\">Enter the code to activate <b>" + E(business) + "</b>. Your business gets its own private space and every feature below is switched on.</div></td>"
            + "<td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"rtl\" style=\"padding:6px;text-align:right\"><div style=\"font-size:18px;font-weight:700\">أهلًا " + E(ownerName) + "</div>"
            + "<div style=\"font-size:13px;line-height:1.9;color:" + Ink + ";margin-top:4px\">أدخل الرمز لتفعيل <b>" + E(business) + "</b>. تحصل منشأتك على مساحة خاصة بها وتُفعَّل جميع المزايا أدناه.</div></td>"
            + "</tr></table></td></tr>"
            /* Trial banner. */
            + "<tr><td class=\"pad\" style=\"padding:10px 28px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#ecfdf5;border:1px solid #a7f3d0;border-radius:10px\"><tr>"
            + "<td dir=\"ltr\" style=\"padding:12px 14px;font-size:13px;color:#065f46\"><b>🎁 " + trialDays + "-day free trial</b> of every feature. No card needed.</td>"
            + "<td dir=\"rtl\" style=\"padding:12px 14px;font-size:13px;color:#065f46;text-align:right\"><b>تجربة مجانية " + trialDays + " يومًا</b> لكل المزايا، دون بطاقة.</td></tr></table></td></tr>"
            /* Made for this kind of business, and every other kind. */
            + IndustrySection(businessType)
            /* Features. */
            + "<tr><td class=\"pad\" style=\"padding:16px 22px 4px\"><div style=\"font-size:12px;font-weight:700;letter-spacing:1.2px;text-transform:uppercase;color:" + Quiet + ";padding:0 6px 6px\">What activates · ما الذي يُفعَّل</div>"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\">" + grid + "</table></td></tr>"
            /* Next. */
            + "<tr><td class=\"pad\" style=\"padding:14px 28px 24px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:" + Soft + ";border-radius:10px\"><tr>"
            + "<td class=\"fcol\" width=\"50%\" dir=\"ltr\" style=\"padding:12px 14px;font-size:12px;line-height:1.7;color:" + Quiet + "\">After you sign in, tap the <b style=\"color:#1e3a8a\">?</b> Help button at the top right for a short tour of each screen.</td>"
            + "<td class=\"fcol\" width=\"50%\" dir=\"rtl\" style=\"padding:12px 14px;font-size:12px;line-height:1.9;color:" + Quiet + ";text-align:right\">بعد الدخول، اضغط زر المساعدة <b style=\"color:#1e3a8a\">؟</b> أعلى الشاشة لجولة قصيرة في كل شاشة.</td>"
            + "</tr></table>"
            + "<div style=\"font-size:11px;color:#9ca3af;text-align:center;margin-top:14px\">If you did not sign up, ignore this email; nothing is created without the code. · إذا لم تقم بالتسجيل فتجاهل هذه الرسالة.</div></td></tr>"
            + "<tr><td style=\"background:" + Soft + ";padding:14px 24px;font-size:12px;color:" + Quiet + ";text-align:center\"><a href=\"https://nazadapp.com\" style=\"color:" + Quiet + ";text-decoration:none\">Powered by <b>Nazad</b> · مقدم من نزاد</a></td></tr>"
            + "</table></td></tr></table></body></html>";
        return ($"{code} is your activation code · {business}", html);
    }

    /// <summary>The welcome email once a business is activated: same design as the sign-up email, with a button in instead of a code.</summary>
    public static (string Subject, string Html) Welcome(string business, string ownerName, string signInAs, string openUrl, int trialDays, DateTime? trialEndsUtc, string? businessType = null)
    {
        var ends = trialEndsUtc?.AddHours(3).ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        var endsAr = trialEndsUtc?.AddHours(3).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        var grid = new StringBuilder();
        for (var i = 0; i < Features.Length; i += 2)
            grid.Append("<tr>").Append(FeatureCell(Features[i])).Append(i + 1 < Features.Length ? FeatureCell(Features[i + 1]) : "<td class=\"fcol\" width=\"50%\"></td>").Append("</tr>");

        var html =
            "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
            + "<style>@media only screen and (max-width:520px){.fcol{display:block!important;width:100%!important;box-sizing:border-box}.pad{padding-left:16px!important;padding-right:16px!important}}</style></head>"
            + "<body style=\"margin:0;padding:0;background:#eef2f7;font-family:Segoe UI,Tahoma,Arial,sans-serif;color:" + Ink + "\">"
            + "<div style=\"display:none;max-height:0;overflow:hidden;opacity:0\">" + E($"{business} is ready · {trialDays}-day free trial of every feature") + "</div>"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#eef2f7;padding:24px 10px\"><tr><td align=\"center\">"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:620px;background:#ffffff;border-radius:14px;overflow:hidden;border:1px solid " + Line + "\">"
            /* Header: the platform, since the business is brand new. */
            + "<tr><td class=\"pad\" style=\"background:linear-gradient(135deg,#0f2030,#1e3a8a);background-color:#0f2030;padding:26px 28px;color:#ffffff\">"
            + "<div style=\"font-size:22px;font-weight:800;letter-spacing:.5px\">Nazad <span style=\"font-weight:400;opacity:.75\">· نزاد</span></div>"
            + "<div style=\"font-size:13px;opacity:.8;margin-top:4px\">More than a POS — your whole business, one place · أكثر من نقطة بيع</div></td></tr>"
            /* Ready: one button in. */
            + "<tr><td class=\"pad\" style=\"padding:26px 28px 8px;text-align:center\">"
            + "<div style=\"width:56px;height:56px;line-height:56px;margin:0 auto;border-radius:50%;background:#dcfce7;color:#15803d;font-size:28px;font-weight:700\">✓</div>"
            + "<div style=\"font-size:20px;font-weight:800;margin-top:10px\">" + E(business) + " is ready</div>"
            + "<div dir=\"rtl\" style=\"font-size:16px;font-weight:700;margin-top:2px\">منشأتك جاهزة</div>"
            + "<a href=\"" + E(openUrl) + "\" style=\"display:inline-block;margin:16px 0 8px;background:#1e3a8a;color:#ffffff;text-decoration:none;font-weight:700;font-size:15px;padding:12px 26px;border-radius:10px\">Open Nazad · افتح نزاد</a>"
            + "<div style=\"font-size:12px;color:" + Quiet + "\">Sign in with · سجّل الدخول بـ <b dir=\"ltr\">" + E(signInAs) + "</b></div></td></tr>"
            /* Welcome, both languages side by side. */
            + "<tr><td class=\"pad\" style=\"padding:18px 22px 4px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>"
            + "<td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"ltr\" style=\"padding:6px\"><div style=\"font-size:18px;font-weight:700\">Welcome, " + E(ownerName) + "</div>"
            + "<div style=\"font-size:13px;line-height:1.7;color:" + Ink + ";margin-top:4px\"><b>" + E(business) + "</b> is active with its own private space. Every feature below is switched on, and the welcome tour starts the first time you sign in.</div></td>"
            + "<td class=\"fcol\" width=\"50%\" valign=\"top\" dir=\"rtl\" style=\"padding:6px;text-align:right\"><div style=\"font-size:18px;font-weight:700\">أهلًا " + E(ownerName) + "</div>"
            + "<div style=\"font-size:13px;line-height:1.9;color:" + Ink + ";margin-top:4px\">تم تفعيل <b>" + E(business) + "</b> بمساحة خاصة بها. جميع المزايا أدناه مفعّلة، وتبدأ جولة الترحيب عند أول دخول.</div></td>"
            + "</tr></table></td></tr>"
            /* Trial banner. */
            + "<tr><td class=\"pad\" style=\"padding:10px 28px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#ecfdf5;border:1px solid #a7f3d0;border-radius:10px\"><tr>"
            + "<td dir=\"ltr\" style=\"padding:12px 14px;font-size:13px;color:#065f46\"><b>🎁 " + trialDays + "-day free trial</b> of every feature" + (ends is null ? "" : " until " + ends) + ". No card needed.</td>"
            + "<td dir=\"rtl\" style=\"padding:12px 14px;font-size:13px;color:#065f46;text-align:right\"><b>تجربة مجانية " + trialDays + " يومًا</b> لكل المزايا" + (endsAr is null ? "" : " حتى " + endsAr) + "، دون بطاقة.</td></tr></table></td></tr>"
            /* Made for this kind of business, and every other kind. */
            + IndustrySection(businessType)
            /* Features. */
            + "<tr><td class=\"pad\" style=\"padding:16px 22px 4px\"><div style=\"font-size:12px;font-weight:700;letter-spacing:1.2px;text-transform:uppercase;color:" + Quiet + ";padding:0 6px 6px\">What is switched on · المزايا المفعّلة</div>"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\">" + grid + "</table></td></tr>"
            /* Next. */
            + "<tr><td class=\"pad\" style=\"padding:14px 28px 24px\"><table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:" + Soft + ";border-radius:10px\"><tr>"
            + "<td class=\"fcol\" width=\"50%\" dir=\"ltr\" style=\"padding:12px 14px;font-size:12px;line-height:1.7;color:" + Quiet + "\">After you sign in, tap the <b style=\"color:#1e3a8a\">?</b> Help button at the top right for a short tour of each screen.</td>"
            + "<td class=\"fcol\" width=\"50%\" dir=\"rtl\" style=\"padding:12px 14px;font-size:12px;line-height:1.9;color:" + Quiet + ";text-align:right\">بعد الدخول، اضغط زر المساعدة <b style=\"color:#1e3a8a\">؟</b> أعلى الشاشة لجولة قصيرة في كل شاشة.</td>"
            + "</tr></table>"
            + "<div style=\"font-size:11px;color:#9ca3af;text-align:center;margin-top:14px\">You receive this because this business was created on Nazad. · وصلتك هذه الرسالة لأن هذه المنشأة أُنشئت على نزاد.</div></td></tr>"
            + "<tr><td style=\"background:" + Soft + ";padding:14px 24px;font-size:12px;color:" + Quiet + ";text-align:center\"><a href=\"https://nazadapp.com\" style=\"color:" + Quiet + ";text-decoration:none\">Powered by <b>Nazad</b> · مقدم من نزاد</a></td></tr>"
            + "</table></td></tr></table></body></html>";
        return ($"Welcome to Nazad · {business} is ready", html);
    }

    public static (string Subject, string Html) Test(string business, string account) =>
        ($"Test email · {business}", Frame(business, "البريد يعمل", "Email is working",
            "هذه رسالة تجريبية من نقطة البيع.", $"This is a test message. Sent through: {E(account)}."));

    /// <summary>Order events: new (with or without the receipt), edited, cancelled, delivered, refunded.</summary>
    public static (string Subject, string Html) Order(string business, string kind, JsonObject sale, bool receipt, string? note = null)
    {
        string S(string k) => sale[k]?.ToString() ?? "";
        long L(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)Math.Round(d) : 0;
        var inv = S("invoiceNumber"); var ord = S("orderNo"); var total = L(sale, "totalH");
        var (ar, en, subjectWord) = kind switch
        {
            "edited" => ("تم تعديل طلب", "Order edited", "Order edited"),
            "cancelled" => ("تم إلغاء طلب", "Order cancelled", "Order cancelled"),
            "delivered" => ("تم تسليم الطلب", "Order delivered", "Order delivered"),
            "refund" => ("تم إرجاع مبلغ", "Refund issued", "Refund"),
            _ => ("طلب جديد", "New order", "New order"),
        };
        var facts = $"الطلب <b>#{E(ord)}</b> · الفاتورة <b>{E(inv)}</b> · الإجمالي <b>{Sar(total)} ر.س</b>";
        var factsEn = $"Order <b>#{E(ord)}</b> · invoice <b>{E(inv)}</b> · total <b>SAR {Sar(total)}</b>";
        if (!string.IsNullOrWhiteSpace(note)) { facts += $"<br>{E(note)}"; factsEn += $"<br>{E(note)}"; }
        return ($"{subjectWord} #{ord} · invoice {inv} · SAR {Sar(total)} · {business}",
            Frame(business, ar, en, facts, factsEn, receipt ? Receipt(sale) : null));
    }

    /// <summary>The receipt as a simple table: items, quantities, amounts, VAT, total, how it was paid.</summary>
    public static string Receipt(JsonObject sale)
    {
        long L(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)Math.Round(d) : 0;
        decimal Q(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (decimal)d : 0m;
        var sb = new StringBuilder();
        sb.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border:1px solid " + Line + ";border-radius:10px;font-size:14px\">");
        sb.Append("<tr style=\"background:" + Soft + "\"><td style=\"padding:8px 12px;color:" + Quiet + "\">Item · الصنف</td><td style=\"padding:8px 12px;color:" + Quiet + ";text-align:center\">Qty</td><td style=\"padding:8px 12px;color:" + Quiet + ";text-align:right\">SAR</td></tr>");
        foreach (var line in (sale["lines"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var q = Q(line, "quantity"); var amount = (long)Math.Round(L(line, "unitPriceH") * q) - L(line, "discountH");
            var mods = string.Join(", ", (line["modifiers"] as JsonArray ?? []).OfType<JsonObject>().Select(m => m["nameEn"]?.ToString()).Where(x => !string.IsNullOrEmpty(x)));
            sb.Append("<tr><td style=\"padding:8px 12px;border-top:1px solid " + Line + "\">" + E(line["nameEn"]?.ToString()) + "<div dir=\"rtl\" style=\"color:" + Quiet + ";font-size:12px\">" + E(line["nameAr"]?.ToString()) + "</div>"
                + (mods.Length > 0 ? "<div style=\"color:" + Quiet + ";font-size:12px\">" + E(mods) + "</div>" : "") + "</td>"
                + "<td style=\"padding:8px 12px;border-top:1px solid " + Line + ";text-align:center\">" + q.ToString("0.##", CultureInfo.InvariantCulture) + "</td>"
                + "<td style=\"padding:8px 12px;border-top:1px solid " + Line + ";text-align:right;font-family:Consolas,Menlo,monospace\">" + Sar(amount) + "</td></tr>");
        }
        void Row(string label, long h, bool bold = false) => sb.Append("<tr><td colspan=\"2\" style=\"padding:6px 12px;border-top:1px solid " + Line + (bold ? ";font-weight:700" : ";color:" + Quiet) + "\">" + label + "</td>"
            + "<td style=\"padding:6px 12px;border-top:1px solid " + Line + ";text-align:right;font-family:Consolas,Menlo,monospace" + (bold ? ";font-weight:700" : "") + "\">" + Sar(h) + "</td></tr>");
        if (L(sale, "discountH") > 0) Row("Discount · الخصم", -L(sale, "discountH"));
        Row("Before VAT · قبل الضريبة", L(sale, "subtotalH"));
        Row("VAT · الضريبة", L(sale, "taxH"));
        Row("Total · الإجمالي", L(sale, "totalH"), true);
        var paid = string.Join(" + ", (sale["payments"] as JsonArray ?? []).OfType<JsonObject>().Select(p => $"{p["method"]} {Sar(L(p, "amountH"))}"));
        if (paid.Length > 0) sb.Append("<tr><td colspan=\"3\" style=\"padding:8px 12px;border-top:1px solid " + Line + ";color:" + Quiet + ";font-size:12px\">Paid · الدفع: " + E(paid) + "</td></tr>");
        sb.Append("</table>");
        return sb.ToString();
    }

    public static string PlainText(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<(br|/tr|/div|/p)[^>]*>", "\n", RegexOptions.IgnoreCase), "<[^>]+>", " ")).Trim();
}
