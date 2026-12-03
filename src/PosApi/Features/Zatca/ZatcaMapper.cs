using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PosApi.Features.Zatca;

/// <summary>Turns the till's sale and credit-note documents into ZATCA documents, amounts matching the receipt.</summary>
public static partial class ZatcaMapper
{
    [GeneratedRegex(@"^3\d{13}3$")] private static partial Regex VatRx();

    public static bool IsVatNumber(string? v) => v is not null && VatRx().IsMatch(v);

    /// <summary>Why a sale cannot be signed, in plain words; null when it can.</summary>
    public sealed class MapException(string en, string ar) : Exception(en)
    {
        public string Ar { get; } = ar;
    }

    private sealed record Group(decimal Percent, long TaxableH, long TaxH, string? RateId);

    public static ZDocument FromSale(JsonObject sale, ZParty seller, string number, DateTime issuedLocal, long icv, string pih,
        bool allowStandard, string? zeroReasonCode, string? zeroReason)
    {
        var lines = (sale["lines"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var groups = Groups(sale);
        var inclusive = sale["tax"]?["inclusive"]?.GetValue<bool>() ?? true;

        /* Same split as the till: line amount, minus its share of the invoice discount (remainder to the biggest line). */
        var amounts = lines.Select(l => Math.Max(0L, (long)Math.Round(Num(l, "unitPriceH") * Num(l, "quantity")) - (long)Math.Round(Num(l, "discountH")))).ToList();
        var gross = amounts.Sum();
        var discount = Math.Min(Math.Max(0L, (long)Math.Round(Num(sale, "discountH"))), gross);
        var shares = amounts.Select(a => gross > 0 ? discount * a / gross : 0).ToList();
        var rest = discount - shares.Sum();
        if (rest > 0 && amounts.Count > 0) shares[amounts.IndexOf(amounts.Max())] += rest;

        var zLines = new List<(string Name, decimal Qty, long Amount, Group G)>();
        for (var i = 0; i < lines.Count; i++)
            zLines.Add((Name(lines[i]), (decimal)Num(lines[i], "quantity"), amounts[i] - shares[i], GroupFor(lines[i], groups)));

        var doc = Build(zLines, groups, inclusive, zeroReasonCode, zeroReason);
        var buyer = Buyer(sale);
        var standard = allowStandard && buyer is not null && IsVatNumber(buyer.VatNumber);
        return new ZDocument
        {
            Kind = "invoice", Simplified = !standard, Number = number, IssuedLocal = issuedLocal, Icv = icv, PreviousHash = pih,
            Seller = seller, Buyer = buyer, PaymentMeansCode = PaymentCode(sale), Lines = doc.Lines, Taxes = doc.Taxes,
            PayableH = (long)Math.Round(Num(sale, "totalH")),
        };
    }

    public static ZDocument FromCreditNote(JsonObject note, JsonObject sale, ZParty seller, string number, string originalNumber,
        DateTime issuedLocal, long icv, string pih, bool standard, string? zeroReasonCode, string? zeroReason)
    {
        var groups = Groups(sale);
        var noteLines = (note["lines"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var saleLines = (sale["lines"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var subtotal = (long)Math.Round(Num(note, "subtotalH"));
        var tax = (long)Math.Round(Num(note, "taxH"));
        var total = (long)Math.Round(Num(note, "totalH"));

        /* Each returned line keeps its original rate; the note's net is spread over its lines by value. */
        var values = noteLines.Select(l => (long)Math.Round(Num(l, "unitPriceH") * Num(l, "quantity"))).ToList();
        var lineGroups = noteLines.Select(l =>
        {
            var original = saleLines.FirstOrDefault(s => S(s, "id") == S(l, "saleLineId")) ?? l;
            return GroupFor(original, groups);
        }).ToList();
        var byGroup = lineGroups.Distinct().ToList();
        List<Group> noteGroups;
        if (byGroup.Count <= 1)
            noteGroups = [new Group(byGroup.FirstOrDefault()?.Percent ?? 15m, subtotal, tax, byGroup.FirstOrDefault()?.RateId)];
        else
        {
            /* Several rates: split the net and VAT by each rate's share of the value returned. */
            var totalValue = Math.Max(1, values.Sum());
            noteGroups = byGroup.Select(g =>
            {
                var v = values.Where((_, i) => lineGroups[i] == g).Sum();
                return new Group(g.Percent, subtotal * v / totalValue, tax * v / totalValue, g.RateId);
            }).ToList();
            var gap = subtotal - noteGroups.Sum(g => g.TaxableH); var tgap = tax - noteGroups.Sum(g => g.TaxH);
            noteGroups[0] = noteGroups[0] with { TaxableH = noteGroups[0].TaxableH + gap, TaxH = noteGroups[0].TaxH + tgap };
        }
        var zLines = noteLines.Select((l, i) => (Name(l), (decimal)Num(l, "quantity"), values[i],
            noteGroups.First(g => g.RateId == lineGroups[i].RateId && g.Percent == lineGroups[i].Percent))).ToList();
        /* The note is in net already: build from net amounts. */
        var doc = Build(zLines, noteGroups, inclusive: false, zeroReasonCode, zeroReason, scaleToTaxable: true);
        return new ZDocument
        {
            Kind = "credit", Simplified = !standard, Number = number, IssuedLocal = issuedLocal, Icv = icv, PreviousHash = pih,
            BillingReference = originalNumber, Reason = ReasonText(note), Seller = seller, Buyer = Buyer(sale),
            PaymentMeansCode = S(note, "refundMethod") switch { "card" => "48", "credit" => "30", _ => "10" },
            Lines = doc.Lines, Taxes = doc.Taxes, PayableH = total,
        };
    }

    /// <summary>Per rate: lines' net amounts that add up exactly to the rate's taxable amount, and its VAT.</summary>
    private static (List<ZLine> Lines, List<ZTax> Taxes) Build(List<(string Name, decimal Qty, long Amount, Group G)> lines, List<Group> groups,
        bool inclusive, string? zeroReasonCode, string? zeroReason, bool scaleToTaxable = false)
    {
        var zLines = new List<ZLine>();
        var taxes = new List<ZTax>();
        foreach (var g in groups)
        {
            var mine = lines.Where(l => ReferenceEquals(l.G, g) || l.G == g).ToList();
            if (mine.Count == 0) continue;
            var category = g.Percent > 0 ? "S" : "Z";
            if (category == "Z" && string.IsNullOrWhiteSpace(zeroReasonCode))
                throw new MapException("Some items are at 0% VAT. Choose the ZATCA reason for 0% items in ZATCA settings.",
                    "بعض الأصناف بنسبة ضريبة 0٪. اختر سبب هيئة الزكاة للأصناف بنسبة 0٪ في إعدادات زاتكا.");
            List<long> nets;
            if (scaleToTaxable)
            {
                var sum = Math.Max(1, mine.Sum(l => l.Amount));
                nets = mine.Select(l => g.TaxableH * l.Amount / sum).ToList();
            }
            else
                nets = mine.Select(l => inclusive ? (long)Math.Round(l.Amount * 100m / (100m + g.Percent), 0, MidpointRounding.AwayFromZero) : l.Amount).ToList();
            var gap = g.TaxableH - nets.Sum();
            if (gap != 0) { var big = nets.IndexOf(nets.Max()); nets[big] += gap; }
            for (var i = 0; i < mine.Count; i++)
                zLines.Add(new ZLine(mine[i].Name, mine[i].Qty, nets[i], g.Percent, category));
            /* ZATCA checks VAT = taxable × rate exactly; any halala the till rounded differently goes to the rounding amount. */
            var vat = (long)Math.Round(g.TaxableH * g.Percent / 100m, 0, MidpointRounding.AwayFromZero);
            taxes.Add(new ZTax(category, g.Percent, g.TaxableH, vat, category == "Z" ? zeroReasonCode : null, category == "Z" ? (zeroReason ?? zeroReasonCode) : null));
        }
        return (zLines, taxes);
    }

    private static List<Group> Groups(JsonObject sale)
    {
        var tax = sale["tax"] as JsonObject;
        if (tax?["enabled"]?.GetValue<bool>() == false || tax?["lines"] is not JsonArray arr || arr.Count == 0)
        {
            /* Older sales without a snapshot: one 15 % rate on the sale's own totals. */
            return [new Group(15m, (long)Math.Round(Num(sale, "subtotalH")), (long)Math.Round(Num(sale, "taxH")), null)];
        }
        return arr.OfType<JsonObject>().GroupBy(l => (P: (decimal)Num(l, "percent"), R: S(l, "rateId")))
            .Select(g => new Group(g.Key.P, (long)g.Sum(x => Math.Round(Num(x, "taxableH"))), (long)g.Sum(x => Math.Round(Num(x, "taxH"))), g.Key.R))
            .ToList();
    }

    private static Group GroupFor(JsonObject line, List<Group> groups)
    {
        if (groups.Count == 1) return groups[0];
        var rate = S(line, "taxRateId");
        return groups.FirstOrDefault(g => g.RateId is not null && g.RateId == rate)
            ?? groups.FirstOrDefault(g => g.Percent > 0) ?? groups[0];
    }

    private static ZParty? Buyer(JsonObject sale)
    {
        if (sale["buyer"] is not JsonObject b) return null;
        var name = S(b, "name") ?? "";
        if (name.Length == 0 && S(b, "vatNumber") is null) return null;
        return new ZParty
        {
            Name = name, VatNumber = S(b, "vatNumber") ?? "", OtherId = S(b, "crNumber") ?? "", OtherIdScheme = "CRN",
            Street = S(b, "street") ?? "", BuildingNumber = S(b, "buildingNumber") ?? "", District = S(b, "district") ?? "",
            City = S(b, "city") ?? "", PostalCode = S(b, "postalCode") ?? "", Country = S(b, "country") ?? "SA",
        };
    }

    private static string PaymentCode(JsonObject sale)
    {
        var main = (sale["payments"] as JsonArray ?? []).OfType<JsonObject>().OrderByDescending(p => Num(p, "amountH")).FirstOrDefault();
        return S(main, "method") switch { "card" => "48", "credit" => "30", "cash" => "10", _ => "10" };
    }

    private static string ReasonText(JsonObject note)
    {
        var free = S(note, "note");
        var reason = S(note, "reason") ?? "other";
        var text = reason switch
        {
            "damaged" => "Damaged item returned",
            "wrong_item" => "Wrong item",
            "customer_changed_mind" => "Customer changed mind",
            "quality" => "Quality issue",
            "cancelled" => "Order cancelled",
            _ => "Returned items",
        };
        return string.IsNullOrWhiteSpace(free) ? text : $"{text}: {free}";
    }

    private static string Name(JsonObject l)
    {
        var ar = S(l, "nameAr"); var en = S(l, "nameEn");
        var name = string.IsNullOrWhiteSpace(ar) ? en : string.IsNullOrWhiteSpace(en) || ar == en ? ar : $"{ar} | {en}";
        return string.IsNullOrWhiteSpace(name) ? "Item" : name!;
    }

    internal static string? S(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s
        : n?[k] is JsonValue v2 && v2.TryGetValue<long>(out var l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

    internal static double Num(JsonNode? n, string k)
    {
        if (n?[k] is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return double.TryParse(v.ToJsonString().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : 0;
    }
}
