using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PosApi.Features.Store;

/// <summary>
/// Server checks for the modules still kept as one document in the shared store (NQA-11, NQA-12, NQA-13): the screens
/// check too, but a client must never be the only guard. Only records that are new or changed in this save are checked,
/// so an older record that predates a rule never blocks unrelated work; it is caught the next time it is edited.
/// </summary>
public static partial class SliceRules
{
    public sealed record Problem(string Code, string En, string Ar);

    [GeneratedRegex(@"^\+?[0-9][0-9 \-]{7,18}[0-9]$")]
    private static partial Regex PhoneRule();

    [GeneratedRegex(@"^3[0-9]{13}3$")]
    private static partial Regex VatRule();

    public static bool PhoneOk(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return true;
        var digits = phone.Count(char.IsAsciiDigit);
        return PhoneRule().IsMatch(phone.Trim()) && digits is >= 9 and <= 15;
    }

    public static bool VatOk(string? vat) => string.IsNullOrWhiteSpace(vat) || VatRule().IsMatch(vat.Trim());

    public static Problem? Check(string slice, JsonNode? next, JsonNode? current) => slice switch
    {
        "discounts" => Each(next?["discounts"], current?["discounts"], Discount),
        "inventory" => Each(next?["vendors"], current?["vendors"], Vendor),
        "salesExtras" => Each(next?["customers"], current?["customers"], Customer),
        _ => null,
    };

    private static Problem? Each(JsonNode? list, JsonNode? before, Func<JsonObject, Problem?> rule)
    {
        if (list is not JsonArray items) return null;
        var old = new Dictionary<string, string>(StringComparer.Ordinal);
        if (before is JsonArray prev)
            foreach (var p in prev.OfType<JsonObject>())
                if (p["id"]?.ToString() is { } id) old[id] = p.ToJsonString();
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = item["id"]?.ToString();
            if (id is not null && old.TryGetValue(id, out var was) && was == item.ToJsonString()) continue;
            if (rule(item) is { } problem) return problem;
        }
        return null;
    }

    private static decimal Num(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : o[key] is JsonValue s && decimal.TryParse(s.ToString(), out var p) ? p : 0m;

    private static Problem? Discount(JsonObject d)
    {
        var value = Num(d, "value");
        if (value <= 0) return new("bad_discount", "A discount needs a value above zero.", "يجب أن تكون قيمة الخصم أكبر من صفر.");
        if (d["type"]?.ToString() == "percentage" && value > 10000)
            return new("bad_discount", "A percentage discount must be between 0 and 100%.", "يجب أن تكون نسبة الخصم بين 0 و100٪.");
        if (Num(d, "maxAmountH") < 0 || Num(d, "minOrderH") < 0)
            return new("bad_discount", "A discount's minimum and maximum cannot be negative.", "لا يمكن أن يكون الحد الأدنى أو الأقصى للخصم سالبًا.");
        return null;
    }

    private static Problem? Vendor(JsonObject v)
    {
        if (!PhoneOk(v["phone"]?.ToString()))
            return new("bad_phone", "The vendor's phone number is not valid (9 to 15 digits).", "رقم جوال المورد غير صحيح (من 9 إلى 15 رقمًا).");
        if (!VatOk(v["vatNumber"]?.ToString()))
            return new("bad_vat", "A VAT number has 15 digits, starting and ending with 3.", "الرقم الضريبي 15 رقمًا يبدأ وينتهي بالرقم 3.");
        return null;
    }

    private static Problem? Customer(JsonObject c)
    {
        if (!PhoneOk(c["phone"]?.ToString()))
            return new("bad_phone", "The customer's phone number is not valid (9 to 15 digits).", "رقم جوال العميل غير صحيح (من 9 إلى 15 رقمًا).");
        if (!VatOk(c["vatNumber"]?.ToString()))
            return new("bad_vat", "A VAT number has 15 digits, starting and ending with 3.", "الرقم الضريبي 15 رقمًا يبدأ وينتهي بالرقم 3.");
        if (Num(c, "creditLimitH") < 0)
            return new("bad_credit", "A credit limit cannot be negative.", "لا يمكن أن يكون حد الائتمان سالبًا.");
        return null;
    }
}
