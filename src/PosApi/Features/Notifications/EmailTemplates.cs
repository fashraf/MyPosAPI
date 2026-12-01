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
    public static string Frame(string business, string titleAr, string titleEn, string bodyAr, string bodyEn, string? middle = null) =>
        "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"></head>"
        + "<body style=\"margin:0;padding:0;background:#f3f4f6;font-family:Segoe UI,Tahoma,Arial,sans-serif;color:" + Ink + "\">"
        + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#f3f4f6;padding:24px 12px\"><tr><td align=\"center\">"
        + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:560px;background:#ffffff;border:1px solid " + Line + ";border-radius:12px;overflow:hidden\">"
        + "<tr><td style=\"background:" + Brand + ";padding:16px 24px;color:#ffffff;font-size:16px;font-weight:600\">" + E(business) + "</td></tr>"
        + "<tr><td dir=\"rtl\" style=\"padding:24px 24px 8px;text-align:right\"><div style=\"font-size:20px;font-weight:700;margin-bottom:6px\">" + titleAr + "</div>"
        + "<div style=\"font-size:15px;line-height:1.8;color:" + Ink + "\">" + bodyAr + "</div></td></tr>"
        + (middle is null ? "" : "<tr><td style=\"padding:8px 24px\">" + middle + "</td></tr>")
        + "<tr><td dir=\"ltr\" style=\"padding:8px 24px 24px;text-align:left;border-top:1px solid " + Line + "\"><div style=\"font-size:18px;font-weight:700;margin:14px 0 6px\">" + titleEn + "</div>"
        + "<div style=\"font-size:14px;line-height:1.7;color:" + Ink + "\">" + bodyEn + "</div></td></tr>"
        + "<tr><td style=\"background:" + Soft + ";padding:12px 24px;font-size:12px;color:" + Quiet + ";text-align:center\">Powered by Nazad · مدعوم من نزاد</td></tr>"
        + "</table></td></tr></table></body></html>";

    /// <summary>A big code in a box, easy to read and to copy (one tap selects it).</summary>
    public static string CodeBox(string code) =>
        "<div style=\"text-align:center;margin:8px 0\"><span style=\"display:inline-block;font-family:Consolas,Menlo,monospace;font-size:34px;font-weight:700;letter-spacing:10px;"
        + "padding:14px 22px;border:1px dashed #9ca3af;border-radius:10px;background:" + Soft + ";user-select:all;-webkit-user-select:all\">" + E(code) + "</span></div>";

    public static (string Subject, string Html) Otp(string business, string code, int minutes, bool reset) => reset
        ? ($"{code} is your password reset code · {business}",
           Frame(business, "رمز إعادة تعيين كلمة المرور", "Password reset code",
               $"استخدم الرمز التالي لتعيين كلمة مرور جديدة. صالح لمدة {minutes} دقائق.", $"Use this code to set a new password. It expires in {minutes} minutes. If you did not ask for it, ignore this email.", CodeBox(code)))
        : ($"{code} is your sign-in code · {business}",
           Frame(business, "رمز الدخول", "Your sign-in code",
               $"استخدم الرمز التالي لتسجيل الدخول. صالح لمدة {minutes} دقائق. لا تشاركه مع أحد.", $"Use this code to sign in. It expires in {minutes} minutes. Never share it with anyone.", CodeBox(code)));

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
