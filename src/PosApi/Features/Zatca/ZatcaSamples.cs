using System.Text.Json.Nodes;

namespace PosApi.Features.Zatca;

/// <summary>
/// Sample documents covering what a till produces (cash, card, discounts, weights, B2B, returns, 0 % items), chained
/// ICV 1, 2, 3 … and signed. Used by "dotnet PosApi.dll --zatca-samples out cert.pem key.pem" to check our output
/// with ZATCA's own SDK validator, and by onboarding for the compliance checks.
/// </summary>
public static class ZatcaSamples
{
    public static readonly ZParty DemoSeller = new()
    {
        Name = "النور للقهوة المختصة والتحميص | Al Noor Specialty Coffee", VatNumber = "399999999900003", OtherId = "1010010000",
        Street = "الامير سلطان | Prince Sultan", BuildingNumber = "2322", District = "المربع | Al-Murabba", City = "الرياض | Riyadh", PostalCode = "23333",
    };

    public static readonly JsonObject DemoBuyer = new()
    {
        ["name"] = "شركة نماذج فاتورة المحدودة | Fatoora Samples LTD", ["vatNumber"] = "399999999800003", ["crNumber"] = "1010010001",
        ["street"] = "صلاح الدين | Salah Al-Din", ["buildingNumber"] = "1111", ["district"] = "المروج | Al-Murooj", ["city"] = "الرياض | Riyadh", ["postalCode"] = "12222",
    };

    /// <summary>Name → sale (or credit note referring to a sale). Amounts as the till computes them.</summary>
    public static List<(string Name, Func<long, string, DateTime, ZParty, ZDocument> Make)> All(string? zeroReasonCode = "VATEX-SA-35")
    {
        var cash = Sale([("قهوة عربية", "Arabic coffee", 2, 1500, 0), ("كيكة تمر", "Date cake", 1, 3800, 0)], 0, "cash");
        var card = Sale([("لاتيه", "Latte", 3, 1800, 300), ("حبوب قهوة 1 كجم", "Coffee beans 1 kg", 1.5, 9900, 0), ("ماء", "Water", 4, 100, 0)], 1250, "card");
        var odd = Sale([("قطعة", "Piece", 1, 101, 0), ("قطعة", "Piece", 7, 333, 0)], 0, "cash");
        var b2b = Sale([("تموين اجتماع", "Meeting catering", 10, 2500, 0), ("قهوة مختصة", "Specialty coffee", 12, 1900, 0)], 0, "credit");
        b2b["buyer"] = DemoBuyer.DeepClone();
        var named = Sale([("كابتشينو", "Cappuccino", 1, 1700, 0)], 0, "cash");
        named["buyer"] = new JsonObject { ["name"] = "محمد" };

        return
        [
            ("01_simplified_cash", (icv, pih, at, seller) => ZatcaMapper.FromSale(cash, seller, "1001", at, icv, pih, true, zeroReasonCode, null)),
            ("02_simplified_card_discount_weight", (icv, pih, at, seller) => ZatcaMapper.FromSale(card, seller, "1002", at, icv, pih, true, zeroReasonCode, null)),
            ("03_simplified_rounding", (icv, pih, at, seller) => ZatcaMapper.FromSale(odd, seller, "1003", at, icv, pih, true, zeroReasonCode, null)),
            ("04_simplified_named_customer", (icv, pih, at, seller) => ZatcaMapper.FromSale(named, seller, "1004", at, icv, pih, true, zeroReasonCode, null)),
            ("05_simplified_credit_note", (icv, pih, at, seller) => ZatcaMapper.FromCreditNote(Note(cash, 1, 0), cash, seller, "500001", "1001", at, icv, pih, false, zeroReasonCode, null)),
            ("06_simplified_debit_note", (icv, pih, at, seller) => ZatcaMapper.FromCreditNote(Note(cash, 1, 0), cash, seller, "600001", "1001", at, icv, pih, false, zeroReasonCode, null) with { Kind = "debit", Reason = "Price correction" }),
            ("07_standard_invoice", (icv, pih, at, seller) => ZatcaMapper.FromSale(b2b, seller, "1005", at, icv, pih, true, zeroReasonCode, null)),
            ("08_standard_credit_note", (icv, pih, at, seller) => ZatcaMapper.FromCreditNote(Note(b2b, 2, 0), b2b, seller, "500002", "1005", at, icv, pih, true, zeroReasonCode, null)),
            ("09_standard_debit_note", (icv, pih, at, seller) => ZatcaMapper.FromCreditNote(Note(b2b, 2, 0), b2b, seller, "600002", "1005", at, icv, pih, true, zeroReasonCode, null) with { Kind = "debit", Reason = "Price correction" }),
            ("10_simplified_zero_rated", (icv, pih, at, seller) => ZatcaMapper.FromSale(ZeroRated(), seller, "1006", at, icv, pih, true, zeroReasonCode, "Medicines and medical equipment")),
        ];
    }

    /// <summary>The three (simplified) or six (standard too) documents ZATCA asks for before it issues the production certificate.</summary>
    public static List<(string Name, ZDocument Doc)> ComplianceSet(ZParty seller, string invoiceTypes, DateTime at, ref long icv, ref string pih,
        ZCertificate cert, string keyPem, out List<SignedDocument> signed)
    {
        var all = All(null).ToDictionary(x => x.Name, x => x.Make);
        var names = new List<string>();
        if (invoiceTypes.Length >= 2 && invoiceTypes[1] == '1') names.AddRange(["01_simplified_cash", "05_simplified_credit_note", "06_simplified_debit_note"]);
        if (invoiceTypes.Length >= 1 && invoiceTypes[0] == '1') names.AddRange(["07_standard_invoice", "08_standard_credit_note", "09_standard_debit_note"]);
        var result = new List<(string, ZDocument)>();
        signed = [];
        foreach (var name in names)
        {
            var doc = all[name](icv, pih, at, seller) with { Number = "TEST-" + name[..2] + "-" + DateTime.UtcNow.ToString("HHmmss") };
            var s = ZatcaSigner.Sign(doc, cert, keyPem);
            result.Add((name, doc));
            signed.Add(s);
            pih = s.Hash; icv++;
        }
        return result;
    }

    private static JsonObject Sale(IEnumerable<(string Ar, string En, double Qty, long UnitH, long DiscountH)> lines, long invoiceDiscountH, string method)
    {
        var arr = new JsonArray();
        var amounts = new List<long>();
        var n = 0;
        foreach (var l in lines)
        {
            arr.Add(new JsonObject
            {
                ["id"] = $"L{++n}", ["itemId"] = n.ToString(), ["nameAr"] = l.Ar, ["nameEn"] = l.En, ["quantity"] = l.Qty,
                ["unitPriceH"] = l.UnitH, ["discountH"] = l.DiscountH,
            });
            amounts.Add((long)Math.Round(l.UnitH * l.Qty) - l.DiscountH);
        }
        /* The till's own sums (prices include 15 % VAT): tax = round(gross × 15 / 115), net = gross − tax. */
        var gross = amounts.Sum() - invoiceDiscountH;
        var tax = (long)Math.Round(gross * 15m / 115m, 0, MidpointRounding.AwayFromZero);
        return new JsonObject
        {
            ["lines"] = arr, ["discountH"] = invoiceDiscountH, ["subtotalH"] = gross - tax, ["taxH"] = tax, ["totalH"] = gross,
            ["payments"] = new JsonArray(new JsonObject { ["method"] = method, ["amountH"] = gross }),
            ["tax"] = new JsonObject
            {
                ["enabled"] = true, ["inclusive"] = true, ["name"] = "VAT",
                ["lines"] = new JsonArray(new JsonObject { ["label"] = "VAT 15%", ["name"] = "VAT", ["percent"] = 15, ["taxableH"] = gross - tax, ["taxH"] = tax }),
            },
        };
    }

    private static JsonObject ZeroRated()
    {
        var sale = Sale([("قهوة", "Coffee", 1, 1150, 0), ("دواء", "Medicine", 1, 2000, 0)], 0, "cash");
        var lines = (JsonArray)sale["lines"]!;
        lines[0]!["taxRateId"] = "std"; lines[1]!["taxRateId"] = "zero";
        sale["subtotalH"] = 1000 + 2000; sale["taxH"] = 150; sale["totalH"] = 3150;
        sale["tax"]!["lines"] = new JsonArray(
            new JsonObject { ["label"] = "VAT 15%", ["percent"] = 15, ["taxableH"] = 1000, ["taxH"] = 150, ["rateId"] = "std" },
            new JsonObject { ["label"] = "VAT 0%", ["percent"] = 0, ["taxableH"] = 2000, ["taxH"] = 0, ["rateId"] = "zero" });
        sale["payments"] = new JsonArray(new JsonObject { ["method"] = "cash", ["amountH"] = 3150 });
        return sale;
    }

    /// <summary>A return of <paramref name="quantity"/> of line <paramref name="lineIndex"/>, priced like the till does.</summary>
    private static JsonObject Note(JsonObject sale, double quantity, int lineIndex)
    {
        var line = (JsonObject)sale["lines"]![lineIndex]!;
        var unit = line["unitPriceH"]!.GetValue<long>();
        var gross = (long)Math.Round(unit * quantity);
        var tax = (long)Math.Round(gross * 15m / 115m, 0, MidpointRounding.AwayFromZero);
        return new JsonObject
        {
            ["lines"] = new JsonArray(new JsonObject
            {
                ["saleLineId"] = line["id"]!.GetValue<string>(), ["nameAr"] = line["nameAr"]!.GetValue<string>(), ["nameEn"] = line["nameEn"]!.GetValue<string>(),
                ["quantity"] = quantity, ["unitPriceH"] = unit,
            }),
            ["reason"] = "customer_changed_mind", ["subtotalH"] = gross - tax, ["taxH"] = tax, ["totalH"] = gross, ["refundMethod"] = "cash",
        };
    }

    /// <summary>CLI: random tills sales (prices, weights, line and invoice discounts) to shake out rounding cases.</summary>
    public static int WriteRandom(string outDir, string certPem, string keyPem, int count, int seed)
    {
        Directory.CreateDirectory(outDir);
        var cert = new ZCertificate(string.Concat(File.ReadAllLines(certPem).Where(l => !l.StartsWith("-----", StringComparison.Ordinal))).Trim());
        var key = File.ReadAllText(keyPem);
        if (!key.Contains("BEGIN", StringComparison.Ordinal)) key = $"-----BEGIN EC PRIVATE KEY-----\n{key.Trim()}\n-----END EC PRIVATE KEY-----\n";
        var at = ZatcaService.Riyadh(DateTime.UtcNow.AddMinutes(-5));
        var rnd = new Random(seed);
        long icv = 1; var pih = ZatcaSigner.GenesisPih;
        var rounded = 0;
        for (var i = 1; i <= count; i++)
        {
            var lines = Enumerable.Range(0, rnd.Next(1, 7)).Select(_ =>
            {
                var weighed = rnd.Next(5) == 0;
                double qty = weighed ? Math.Round(rnd.NextDouble() * 3 + 0.1, 3) : rnd.Next(1, 12);
                long unit = rnd.Next(1, 40000);
                long disc = rnd.Next(4) == 0 ? rnd.Next(0, (int)Math.Max(1, unit * qty / 4)) : 0;
                return ("صنف", "Item " + rnd.Next(1000), qty, unit, disc);
            }).ToList();
            var gross = lines.Sum(l => (long)Math.Round(l.unit * l.qty) - l.disc);
            var invDisc = rnd.Next(3) == 0 ? rnd.Next(0, (int)Math.Max(1, gross / 5)) : 0;
            var sale = Sale(lines, invDisc, rnd.Next(2) == 0 ? "cash" : "card");
            var doc = ZatcaMapper.FromSale(sale, DemoSeller, (2000 + i).ToString(), at, icv, pih, true, null, null);
            if (doc.PayableH != doc.Lines.Sum(l => l.NetH) + doc.Taxes.Sum(t => t.TaxH)) rounded++;
            var signed = ZatcaSigner.Sign(doc, cert, key);
            File.WriteAllText(Path.Combine(outDir, $"r{i:000}.xml"), signed.Xml);
            File.WriteAllText(Path.Combine(outDir, $"r{i:000}.pih"), pih);
            pih = signed.Hash; icv++;
        }
        Console.WriteLine($"{count} written, {rounded} with a rounding amount");
        return 0;
    }

    /// <summary>CLI: write every sample, signed with the given certificate and key, chained from the genesis hash.</summary>
    public static int WriteAll(string outDir, string certPem, string keyPem)
    {
        Directory.CreateDirectory(outDir);
        var certText = string.Concat(File.ReadAllLines(certPem).Where(l => !l.StartsWith("-----", StringComparison.Ordinal))).Trim();
        var cert = new ZCertificate(certText);
        var key = File.ReadAllText(keyPem);
        if (!key.Contains("BEGIN", StringComparison.Ordinal)) key = $"-----BEGIN EC PRIVATE KEY-----\n{key.Trim()}\n-----END EC PRIVATE KEY-----\n";
        var at = ZatcaService.Riyadh(DateTime.UtcNow.AddMinutes(-5));
        long icv = 1; var pih = ZatcaSigner.GenesisPih;
        foreach (var (name, make) in All())
        {
            var doc = make(icv, pih, at, DemoSeller);
            var signed = ZatcaSigner.Sign(doc, cert, key);
            File.WriteAllText(Path.Combine(outDir, name + ".xml"), signed.Xml);
            File.WriteAllText(Path.Combine(outDir, name + ".pih"), pih);
            Console.WriteLine($"{name}: icv {icv} hash {signed.Hash}");
            pih = signed.Hash; icv++;
        }
        return 0;
    }
}
