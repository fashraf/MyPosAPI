using System.Globalization;
using System.Security;
using System.Text;

namespace PosApi.Features.Zatca;

/// <summary>A seller or buyer as it appears on a ZATCA invoice.</summary>
public sealed record ZParty
{
    public string Name { get; init; } = "";
    public string VatNumber { get; init; } = "";
    /// <summary>Other seller/buyer ID (CRN for the seller), with its scheme.</summary>
    public string OtherId { get; init; } = "";
    public string OtherIdScheme { get; init; } = "CRN";
    public string Street { get; init; } = "";
    public string BuildingNumber { get; init; } = "";
    public string AdditionalNumber { get; init; } = "";
    public string District { get; init; } = "";
    public string City { get; init; } = "";
    public string PostalCode { get; init; } = "";
    public string Country { get; init; } = "SA";
}

/// <summary>One invoice line. Amounts in halalas, excluding VAT, after any discount.</summary>
public sealed record ZLine(string Name, decimal Quantity, long NetH, decimal Percent, string Category);

/// <summary>VAT for one category and rate.</summary>
public sealed record ZTax(string Category, decimal Percent, long TaxableH, long TaxH, string? ReasonCode = null, string? Reason = null);

/// <summary>Everything that goes into one ZATCA document (tax invoice, credit note or debit note).</summary>
public sealed record ZDocument
{
    /// <summary>invoice | credit | debit.</summary>
    public string Kind { get; init; } = "invoice";
    /// <summary>Simplified (B2C, reported) or standard (B2B, cleared).</summary>
    public bool Simplified { get; init; } = true;
    public string Number { get; init; } = "";
    public string Uuid { get; init; } = Guid.NewGuid().ToString();
    /// <summary>Issue date and time, Riyadh local time.</summary>
    public DateTime IssuedLocal { get; init; }
    public long Icv { get; init; }
    public string PreviousHash { get; init; } = ZatcaSigner.GenesisPih;
    /// <summary>Credit/debit notes: the invoice they correct, and why.</summary>
    public string? BillingReference { get; init; }
    public string? Reason { get; init; }
    public ZParty Seller { get; init; } = new();
    public ZParty? Buyer { get; init; }
    /// <summary>10 cash, 48 card, 30 credit transfer, 1 other.</summary>
    public string PaymentMeansCode { get; init; } = "10";
    public List<ZLine> Lines { get; init; } = [];
    public List<ZTax> Taxes { get; init; } = [];
    /// <summary>What the customer pays. Any difference to taxable + VAT is shown as a rounding amount.</summary>
    public long PayableH { get; init; }
}

/// <summary>Builds the UBL 2.1 XML ZATCA expects, in the exact layout the signature is computed on.</summary>
public static class ZatcaInvoice
{
    public const string SignaturePlaceholder = "<!--SIGNATURE-->";
    public const string QrPlaceholder = "<!--QR-->";

    public static string TypeCode(ZDocument d) => d.Kind switch { "credit" => "381", "debit" => "383", _ => "388" };

    /// <summary>The unsigned document: placeholders where the UBL extensions and QR go.</summary>
    public static string Build(ZDocument d)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<Invoice xmlns=\"urn:oasis:names:specification:ubl:schema:xsd:Invoice-2\" xmlns:cac=\"urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2\" xmlns:cbc=\"urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2\" xmlns:ext=\"urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2\">");
        sb.Append(SignaturePlaceholder).Append('\n');
        sb.Append("    <cbc:ProfileID>reporting:1.0</cbc:ProfileID>\n");
        sb.Append("    <cbc:ID>").Append(X(d.Number)).Append("</cbc:ID>\n");
        sb.Append("    <cbc:UUID>").Append(d.Uuid).Append("</cbc:UUID>\n");
        sb.Append("    <cbc:IssueDate>").Append(d.IssuedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("</cbc:IssueDate>\n");
        sb.Append("    <cbc:IssueTime>").Append(d.IssuedLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("</cbc:IssueTime>\n");
        sb.Append("    <cbc:InvoiceTypeCode name=\"").Append(d.Simplified ? "0200000" : "0100000").Append("\">").Append(TypeCode(d)).Append("</cbc:InvoiceTypeCode>\n");
        sb.Append("    <cbc:DocumentCurrencyCode>SAR</cbc:DocumentCurrencyCode>\n");
        sb.Append("    <cbc:TaxCurrencyCode>SAR</cbc:TaxCurrencyCode>\n");
        if (d.Kind != "invoice")
        {
            sb.Append("    <cac:BillingReference>\n        <cac:InvoiceDocumentReference>\n            <cbc:ID>")
              .Append(X(d.BillingReference ?? "")).Append("</cbc:ID>\n        </cac:InvoiceDocumentReference>\n    </cac:BillingReference>\n");
        }
        sb.Append("    <cac:AdditionalDocumentReference>\n        <cbc:ID>ICV</cbc:ID>\n        <cbc:UUID>").Append(d.Icv.ToString(CultureInfo.InvariantCulture)).Append("</cbc:UUID>\n    </cac:AdditionalDocumentReference>\n");
        sb.Append("    <cac:AdditionalDocumentReference>\n        <cbc:ID>PIH</cbc:ID>\n        <cac:Attachment>\n            <cbc:EmbeddedDocumentBinaryObject mimeCode=\"text/plain\">")
          .Append(d.PreviousHash).Append("</cbc:EmbeddedDocumentBinaryObject>\n        </cac:Attachment>\n    </cac:AdditionalDocumentReference>\n");
        sb.Append(QrPlaceholder);
        sb.Append("    <cac:Signature>\n        <cbc:ID>urn:oasis:names:specification:ubl:signature:Invoice</cbc:ID>\n        <cbc:SignatureMethod>urn:oasis:names:specification:ubl:dsig:enveloped:xades</cbc:SignatureMethod>\n    </cac:Signature>\n");

        sb.Append("    <cac:AccountingSupplierParty>\n        <cac:Party>\n");
        Party(sb, d.Seller, seller: true);
        sb.Append("        </cac:Party>\n    </cac:AccountingSupplierParty>\n");
        sb.Append("    <cac:AccountingCustomerParty>\n");
        if (d.Buyer is { } b && (b.Name.Length > 0 || b.VatNumber.Length > 0))
        {
            sb.Append("        <cac:Party>\n");
            Party(sb, b, seller: false);
            sb.Append("        </cac:Party>\n");
        }
        sb.Append("    </cac:AccountingCustomerParty>\n");
        if (!d.Simplified)
            sb.Append("    <cac:Delivery>\n        <cbc:ActualDeliveryDate>").Append(d.IssuedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append("</cbc:ActualDeliveryDate>\n    </cac:Delivery>\n");
        sb.Append("    <cac:PaymentMeans>\n        <cbc:PaymentMeansCode>").Append(d.PaymentMeansCode).Append("</cbc:PaymentMeansCode>\n");
        if (d.Kind != "invoice")
            sb.Append("        <cbc:InstructionNote>").Append(X(string.IsNullOrWhiteSpace(d.Reason) ? "Returned items" : d.Reason)).Append("</cbc:InstructionNote>\n");
        sb.Append("    </cac:PaymentMeans>\n");

        var taxTotal = d.Taxes.Sum(t => t.TaxH);
        var taxable = d.Lines.Sum(l => l.NetH);
        sb.Append("    <cac:TaxTotal>\n        <cbc:TaxAmount currencyID=\"SAR\">").Append(A(taxTotal)).Append("</cbc:TaxAmount>\n    </cac:TaxTotal>\n");
        sb.Append("    <cac:TaxTotal>\n        <cbc:TaxAmount currencyID=\"SAR\">").Append(A(taxTotal)).Append("</cbc:TaxAmount>\n");
        foreach (var t in d.Taxes)
        {
            sb.Append("        <cac:TaxSubtotal>\n");
            sb.Append("            <cbc:TaxableAmount currencyID=\"SAR\">").Append(A(t.TaxableH)).Append("</cbc:TaxableAmount>\n");
            sb.Append("            <cbc:TaxAmount currencyID=\"SAR\">").Append(A(t.TaxH)).Append("</cbc:TaxAmount>\n");
            sb.Append("            <cac:TaxCategory>\n");
            sb.Append("                <cbc:ID schemeID=\"UN/ECE 5305\" schemeAgencyID=\"6\">").Append(t.Category).Append("</cbc:ID>\n");
            sb.Append("                <cbc:Percent>").Append(P(t.Percent)).Append("</cbc:Percent>\n");
            if (t.Category != "S")
            {
                sb.Append("                <cbc:TaxExemptionReasonCode>").Append(X(t.ReasonCode ?? "")).Append("</cbc:TaxExemptionReasonCode>\n");
                sb.Append("                <cbc:TaxExemptionReason>").Append(X(t.Reason ?? "")).Append("</cbc:TaxExemptionReason>\n");
            }
            sb.Append("                <cac:TaxScheme>\n                    <cbc:ID schemeID=\"UN/ECE 5153\" schemeAgencyID=\"6\">VAT</cbc:ID>\n                </cac:TaxScheme>\n");
            sb.Append("            </cac:TaxCategory>\n        </cac:TaxSubtotal>\n");
        }
        sb.Append("    </cac:TaxTotal>\n");

        var inclusive = taxable + taxTotal;
        var rounding = d.PayableH - inclusive;
        sb.Append("    <cac:LegalMonetaryTotal>\n");
        sb.Append("        <cbc:LineExtensionAmount currencyID=\"SAR\">").Append(A(taxable)).Append("</cbc:LineExtensionAmount>\n");
        sb.Append("        <cbc:TaxExclusiveAmount currencyID=\"SAR\">").Append(A(taxable)).Append("</cbc:TaxExclusiveAmount>\n");
        sb.Append("        <cbc:TaxInclusiveAmount currencyID=\"SAR\">").Append(A(inclusive)).Append("</cbc:TaxInclusiveAmount>\n");
        sb.Append("        <cbc:AllowanceTotalAmount currencyID=\"SAR\">0.00</cbc:AllowanceTotalAmount>\n");
        sb.Append("        <cbc:PrepaidAmount currencyID=\"SAR\">0.00</cbc:PrepaidAmount>\n");
        if (rounding != 0) sb.Append("        <cbc:PayableRoundingAmount currencyID=\"SAR\">").Append(A(rounding)).Append("</cbc:PayableRoundingAmount>\n");
        sb.Append("        <cbc:PayableAmount currencyID=\"SAR\">").Append(A(d.PayableH)).Append("</cbc:PayableAmount>\n");
        sb.Append("    </cac:LegalMonetaryTotal>\n");

        var n = 0;
        foreach (var l in d.Lines)
        {
            var (price, allowance) = PriceFor(l.NetH, l.Quantity);
            var lineVat = (long)Math.Round(l.NetH * l.Percent / 100m, 0, MidpointRounding.AwayFromZero);
            sb.Append("    <cac:InvoiceLine>\n");
            sb.Append("        <cbc:ID>").Append(++n).Append("</cbc:ID>\n");
            sb.Append("        <cbc:InvoicedQuantity unitCode=\"PCE\">").Append(Q(l.Quantity)).Append("</cbc:InvoicedQuantity>\n");
            sb.Append("        <cbc:LineExtensionAmount currencyID=\"SAR\">").Append(A(l.NetH)).Append("</cbc:LineExtensionAmount>\n");
            if (allowance > 0)
            {
                /* A line-level allowance absorbs what a 2-decimal unit price cannot express (ZATCA allows no price-level charge). */
                sb.Append("        <cac:AllowanceCharge>\n            <cbc:ChargeIndicator>false</cbc:ChargeIndicator>\n");
                sb.Append("            <cbc:AllowanceChargeReason>discount</cbc:AllowanceChargeReason>\n");
                sb.Append("            <cbc:Amount currencyID=\"SAR\">").Append(A(allowance)).Append("</cbc:Amount>\n        </cac:AllowanceCharge>\n");
            }
            sb.Append("        <cac:TaxTotal>\n            <cbc:TaxAmount currencyID=\"SAR\">").Append(A(lineVat)).Append("</cbc:TaxAmount>\n");
            sb.Append("            <cbc:RoundingAmount currencyID=\"SAR\">").Append(A(l.NetH + lineVat)).Append("</cbc:RoundingAmount>\n        </cac:TaxTotal>\n");
            sb.Append("        <cac:Item>\n            <cbc:Name>").Append(X(l.Name)).Append("</cbc:Name>\n");
            sb.Append("            <cac:ClassifiedTaxCategory>\n                <cbc:ID>").Append(l.Category).Append("</cbc:ID>\n");
            sb.Append("                <cbc:Percent>").Append(P(l.Percent)).Append("</cbc:Percent>\n");
            sb.Append("                <cac:TaxScheme>\n                    <cbc:ID>VAT</cbc:ID>\n                </cac:TaxScheme>\n            </cac:ClassifiedTaxCategory>\n        </cac:Item>\n");
            sb.Append("        <cac:Price>\n            <cbc:PriceAmount currencyID=\"SAR\">").Append(price.ToString("0.00", CultureInfo.InvariantCulture)).Append("</cbc:PriceAmount>\n");
            sb.Append("        </cac:Price>\n");
            sb.Append("    </cac:InvoiceLine>\n");
        }
        sb.Append("</Invoice>");
        return sb.ToString();
    }

    /// <summary>
    /// A 2-decimal unit price such that ZATCA's line check (BR-KSA-EN16931-11: net = qty × price − allowance, ±0.01)
    /// holds: the rounded price when it is close enough, otherwise the price rounded up with the gap as an allowance.
    /// </summary>
    public static (decimal Price, long AllowanceH) PriceFor(long netH, decimal qty)
    {
        if (qty <= 0) return (0m, 0);
        var net = netH / 100m;
        var p = Math.Round(net / qty, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(Ext(qty, p) - net) <= 0.01m) return (p, 0);
        p = Math.Ceiling(net / qty * 100m) / 100m;
        var allowance = (long)Math.Round((Ext(qty, p) - net) * 100m);
        return (p, Math.Max(0, allowance));
    }

    /// <summary>qty × price the way ZATCA's rule computes it (truncated to 3 decimals, then rounded to 2).</summary>
    private static decimal Ext(decimal qty, decimal price) => Math.Round(Math.Floor(qty * price * 1000m) / 1000m, 2, MidpointRounding.AwayFromZero);

    private static void Party(StringBuilder sb, ZParty p, bool seller)
    {
        if (p.OtherId.Length > 0)
            sb.Append("            <cac:PartyIdentification>\n                <cbc:ID schemeID=\"").Append(X(p.OtherIdScheme)).Append("\">").Append(X(p.OtherId)).Append("</cbc:ID>\n            </cac:PartyIdentification>\n");
        if (seller || p.Street.Length > 0 || p.City.Length > 0)
        {
            sb.Append("            <cac:PostalAddress>\n");
            if (p.Street.Length > 0) sb.Append("                <cbc:StreetName>").Append(X(p.Street)).Append("</cbc:StreetName>\n");
            if (p.AdditionalNumber.Length > 0) sb.Append("                <cbc:AdditionalStreetName>").Append(X(p.AdditionalNumber)).Append("</cbc:AdditionalStreetName>\n");
            if (p.BuildingNumber.Length > 0) sb.Append("                <cbc:BuildingNumber>").Append(X(p.BuildingNumber)).Append("</cbc:BuildingNumber>\n");
            if (p.District.Length > 0) sb.Append("                <cbc:CitySubdivisionName>").Append(X(p.District)).Append("</cbc:CitySubdivisionName>\n");
            if (p.City.Length > 0) sb.Append("                <cbc:CityName>").Append(X(p.City)).Append("</cbc:CityName>\n");
            if (p.PostalCode.Length > 0) sb.Append("                <cbc:PostalZone>").Append(X(p.PostalCode)).Append("</cbc:PostalZone>\n");
            sb.Append("                <cac:Country>\n                    <cbc:IdentificationCode>").Append(X(p.Country)).Append("</cbc:IdentificationCode>\n                </cac:Country>\n");
            sb.Append("            </cac:PostalAddress>\n");
        }
        if (p.VatNumber.Length > 0)
            sb.Append("            <cac:PartyTaxScheme>\n                <cbc:CompanyID>").Append(X(p.VatNumber)).Append("</cbc:CompanyID>\n                <cac:TaxScheme>\n                    <cbc:ID>VAT</cbc:ID>\n                </cac:TaxScheme>\n            </cac:PartyTaxScheme>\n");
        else
            sb.Append("            <cac:PartyTaxScheme>\n                <cac:TaxScheme>\n                    <cbc:ID>VAT</cbc:ID>\n                </cac:TaxScheme>\n            </cac:PartyTaxScheme>\n");
        sb.Append("            <cac:PartyLegalEntity>\n                <cbc:RegistrationName>").Append(X(p.Name)).Append("</cbc:RegistrationName>\n            </cac:PartyLegalEntity>\n");
    }

    public static string A(long halalas) => (halalas / 100m).ToString("0.00", CultureInfo.InvariantCulture);
    private static string P(decimal p) => p.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Q(decimal q) => q.ToString("0.000000", CultureInfo.InvariantCulture);
    private static string X(string s) => SecurityElement.Escape(s) ?? "";
}
