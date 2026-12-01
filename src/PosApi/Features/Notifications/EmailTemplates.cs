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
