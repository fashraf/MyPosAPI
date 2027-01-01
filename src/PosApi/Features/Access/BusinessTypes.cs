using System.Globalization;
using System.Text;

namespace PosApi.Features.Access;

/// <summary>
/// HR-P0-03 / OPS-P0-03: one stable business-type id everywhere (sign-up, Ayn, menus, checkout rules, reports, the app).
/// Ayn accepted free text, so "Barber shop", "Café" or "professional_services" silently fell back to the generic
/// checkout (a required "Served by" became optional, a required customer was skipped). Every read and write goes through
/// <see cref="Canonical"/>; anything it cannot map is "other" — visible as such, never a guess. Must match
/// canonicalBusinessType in MyPOSFO src/config/menuByType.ts.
/// </summary>
public static class BusinessTypes
{
    public static readonly string[] All = ["restaurant", "cafe", "bakery", "retail", "grocery", "wholesale", "barber", "salon", "laundry", "repair", "professional", "education", "other"];

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["coffee"] = "cafe", ["coffee shop"] = "cafe", ["coffeeshop"] = "cafe", ["cafeteria"] = "cafe", ["مقهى"] = "cafe", ["كافيه"] = "cafe", ["كوفي"] = "cafe",
        ["مطعم"] = "restaurant", ["food"] = "restaurant", ["food truck"] = "restaurant",
        ["مخبز"] = "bakery", ["مخبوزات"] = "bakery", ["pastry"] = "bakery", ["patisserie"] = "bakery",
        ["retail shop"] = "retail", ["shop"] = "retail", ["store"] = "retail", ["متجر"] = "retail", ["تجزئة"] = "retail",
        ["supermarket"] = "grocery", ["minimarket"] = "grocery", ["بقالة"] = "grocery", ["سوبرماركت"] = "grocery",
        ["wholesaler"] = "wholesale", ["جملة"] = "wholesale", ["بيع بالجملة"] = "wholesale",
        ["barber shop"] = "barber", ["barbershop"] = "barber", ["barbers"] = "barber", ["حلاق"] = "barber", ["صالون حلاقة"] = "barber", ["حلاقة"] = "barber",
        ["beauty"] = "salon", ["beauty salon"] = "salon", ["spa"] = "salon", ["صالون"] = "salon", ["صالون تجميل"] = "salon", ["مشغل"] = "salon",
        ["dry cleaning"] = "laundry", ["dry cleaner"] = "laundry", ["laundromat"] = "laundry", ["مغسلة"] = "laundry", ["مغسلة ملابس"] = "laundry",
        ["repair shop"] = "repair", ["workshop"] = "repair", ["maintenance"] = "repair", ["ورشة"] = "repair", ["صيانة"] = "repair",
        ["professional services"] = "professional", ["services"] = "professional", ["consulting"] = "professional", ["خدمات"] = "professional", ["خدمات مهنية"] = "professional",
        ["training"] = "education", ["school"] = "education", ["academy"] = "education", ["تعليم"] = "education", ["تدريب"] = "education",
        ["others"] = "other", ["أخرى"] = "other", ["اخرى"] = "other",
    };

    /// <summary>Known type for any spelling (case, spaces, dashes, underscores, accents, Arabic); unknown → "other"; empty → null.</summary>
    public static string? Canonical(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        /* Accents off (café → cafe); Arabic letters are untouched. */
        var plain = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) plain.Append(ch);
        text = string.Join(' ', plain.ToString().Normalize(NormalizationForm.FormC).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (All.Contains(text)) return text;
        if (Aliases.TryGetValue(text, out var hit)) return hit;
        /* "barbers shop", "the laundry" …: a known word inside the text. */
        var words = text.Split(' ');
        foreach (var t in All) if (t != "other" && words.Contains(t)) return t;
        /* "صالون نسائي", "The barber shop", "مغسلة الأمل": a known alias inside the name (pairs of words first, then
           single words, with the Arabic article "ال" taken off). Same order as the front end. */
        var bare = words.Select(w => w.StartsWith("ال", StringComparison.Ordinal) && w.Length > 3 ? w[2..] : w).ToArray();
        foreach (var list in new[] { words, bare })
        {
            for (var i = 0; i + 1 < list.Length; i++) if (Aliases.TryGetValue($"{list[i]} {list[i + 1]}", out var pair)) return pair;
            foreach (var w in list) if (Aliases.TryGetValue(w, out var one)) return one;
        }
        return "other";
    }
}
