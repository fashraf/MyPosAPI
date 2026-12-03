using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace PosApi.Features.Zatca;

/// <summary>A device certificate (CSID) as ZATCA issues it, with the parts the invoice signature needs.</summary>
public sealed class ZCertificate
{
    /// <summary>The certificate as Base64 DER text (what goes in ds:X509Certificate).</summary>
    public string Base64 { get; }
    public string IssuerName { get; }
    public string SerialNumber { get; }
    public byte[] PublicKeyDer { get; }
    public byte[] CertificateSignature { get; }
    public DateTime NotAfterUtc { get; }
    public string Subject { get; }

    public ZCertificate(string base64Der)
    {
        Base64 = base64Der.Trim();
        var cert = new X509CertificateParser().ReadCertificate(Convert.FromBase64String(Base64));
        using var dotnet = new System.Security.Cryptography.X509Certificates.X509Certificate2(Convert.FromBase64String(Base64));
        IssuerName = dotnet.Issuer;
        Subject = dotnet.Subject;
        SerialNumber = cert.SerialNumber.ToString();
        PublicKeyDer = Org.BouncyCastle.X509.SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(cert.GetPublicKey()).GetDerEncoded();
        CertificateSignature = cert.GetSignature();
        NotAfterUtc = cert.NotAfter.ToUniversalTime();
    }

    /// <summary>ZATCA returns binarySecurityToken as Base64 of the Base64 certificate text.</summary>
    public static ZCertificate FromToken(string binarySecurityToken) =>
        new(Encoding.UTF8.GetString(Convert.FromBase64String(binarySecurityToken.Trim())));
}

public sealed record SignedDocument(string Xml, string Hash, string QrBase64, string SignatureValue);

/// <summary>
/// ZATCA phase 2 signing (XAdES enveloped, ECDSA secp256k1), worked out against ZATCA's own SDK validator:
/// invoice hash = SHA-256 of the C14N document without UBLExtensions, cac:Signature and the QR reference;
/// signature = ECDSA-SHA256 over that hash; signed-properties and certificate digests = Base64 of the hex SHA-256.
/// </summary>
public static class ZatcaSigner
{
    /// <summary>PIH of the very first invoice of a device: Base64 of the hex SHA-256 of "0".</summary>
    public const string GenesisPih = "NWZlY2ViNjZmZmM4NmYzOGQ5NTI3ODZjNmQ2OTZjNzljMmRiYzIzOWRkNGU5MWI0NjcyOWQ3M2EyN2ZiNTdlOQ==";

    private const string Ds = "http://www.w3.org/2000/09/xmldsig#";

    public static SignedDocument Sign(ZDocument doc, ZCertificate cert, string privateKeyPem, DateTime? signingTimeLocal = null)
    {
        var unsigned = ZatcaInvoice.Build(doc);
        /* Hash the document in its final layout (removing the QR element leaves the whitespace around it, and ZATCA
           hashes that whitespace too), with stand-ins for the parts the hash leaves out. */
        var hash = InvoiceHash(unsigned
            .Replace(ZatcaInvoice.SignaturePlaceholder, "<ext:UBLExtensions/>")
            .Replace(ZatcaInvoice.QrPlaceholder, QrBlock("")));
        var signature = SignHash(Convert.FromBase64String(hash), privateKeyPem);
        var signingTime = (signingTimeLocal ?? doc.IssuedLocal).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var certDigest = HexDigest(cert.Base64);
        var signedPropsForHash = SignedProperties(signingTime, certDigest, cert.IssuerName, cert.SerialNumber, forHashing: true);
        var signedPropsDigest = HexDigest(signedPropsForHash);

        var qr = Qr(doc, hash, signature, cert);
        var extensions = Extensions(hash, signedPropsDigest, signature, cert.Base64,
            SignedProperties(signingTime, certDigest, cert.IssuerName, cert.SerialNumber, forHashing: false));
        var xml = unsigned
            .Replace(ZatcaInvoice.SignaturePlaceholder, extensions)
            .Replace(ZatcaInvoice.QrPlaceholder, QrBlock(qr));
        return new SignedDocument(xml, hash, qr, signature);
    }

    private static string QrBlock(string qr) =>
        "    <cac:AdditionalDocumentReference>\n        <cbc:ID>QR</cbc:ID>\n        <cac:Attachment>\n            <cbc:EmbeddedDocumentBinaryObject mimeCode=\"text/plain\">"
        + qr + "</cbc:EmbeddedDocumentBinaryObject>\n        </cac:Attachment>\n    </cac:AdditionalDocumentReference>\n";

    /// <summary>Hash of an invoice XML, the way ZATCA computes it (whatever extensions/QR it carries).</summary>
    public static string InvoiceHash(string xml)
    {
        var dom = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        dom.LoadXml(xml);
        var ns = new XmlNamespaceManager(dom.NameTable);
        ns.AddNamespace("ext", "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2");
        ns.AddNamespace("cac", "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2");
        ns.AddNamespace("cbc", "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2");
        foreach (var path in new[] { "//ext:UBLExtensions", "//cac:Signature", "//cac:AdditionalDocumentReference[normalize-space(cbc:ID)='QR']" })
            foreach (XmlNode node in dom.SelectNodes(path, ns)!.Cast<XmlNode>().ToList())
                node.ParentNode!.RemoveChild(node);
        var c14n = new XmlDsigC14NTransform(false);
        c14n.LoadInput(dom);
        using var stream = (Stream)c14n.GetOutput(typeof(Stream));
        return Convert.ToBase64String(SHA256.HashData(stream));
    }

    /// <summary>ECDSA (secp256k1) over SHA-256 of the 32 hash bytes, DER-encoded, Base64.</summary>
    public static string SignHash(byte[] hash, string privateKeyPem)
    {
        var signer = SignerUtilities.GetSigner("SHA-256withECDSA");
        signer.Init(true, PrivateKey(privateKeyPem));
        signer.BlockUpdate(hash, 0, hash.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    public static bool VerifyHash(byte[] hash, string signatureBase64, byte[] publicKeyDer)
    {
        var verifier = SignerUtilities.GetSigner("SHA-256withECDSA");
        verifier.Init(false, PublicKeyFactory.CreateKey(publicKeyDer));
        verifier.BlockUpdate(hash, 0, hash.Length);
        return verifier.VerifySignature(Convert.FromBase64String(signatureBase64));
    }

    private static ECPrivateKeyParameters PrivateKey(string pem)
    {
        using var reader = new StringReader(pem);
        var obj = new PemReader(reader).ReadObject();
        return obj switch
        {
            Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair pair => (ECPrivateKeyParameters)pair.Private,
            ECPrivateKeyParameters key => key,
            _ => throw new InvalidOperationException("The device key could not be read."),
        };
    }

    /// <summary>Base64 of the hex SHA-256 of a text (ZATCA's digest form for certificate and signed properties).</summary>
    public static string HexDigest(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()));

    /* ------------------------------------------------------------------ QR (TLV, tags 1–9) */

    public static string Qr(ZDocument doc, string hash, string signature, ZCertificate cert)
    {
        var timestamp = doc.IssuedLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var tax = doc.Taxes.Sum(t => t.TaxH);
        var parts = new List<byte[]>
        {
            Encoding.UTF8.GetBytes(doc.Seller.Name),
            Encoding.UTF8.GetBytes(doc.Seller.VatNumber),
            Encoding.UTF8.GetBytes(timestamp),
            Encoding.UTF8.GetBytes(ZatcaInvoice.A(doc.PayableH)),       // amount due (BT-115): what the receipt shows
            Encoding.UTF8.GetBytes(ZatcaInvoice.A(tax)),
            Encoding.UTF8.GetBytes(hash),
            Encoding.UTF8.GetBytes(signature),
            cert.PublicKeyDer,
        };
        if (doc.Simplified) parts.Add(cert.CertificateSignature);
        return Convert.ToBase64String(Tlv(parts));
    }

    /// <summary>Phase 1 QR (tags 1–5) for a business that is not connected to ZATCA yet.</summary>
    public static string SimpleQr(string seller, string vat, DateTime issuedLocal, long totalH, long vatH) =>
        Convert.ToBase64String(Tlv([
            Encoding.UTF8.GetBytes(seller), Encoding.UTF8.GetBytes(vat),
            Encoding.UTF8.GetBytes(issuedLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
            Encoding.UTF8.GetBytes(ZatcaInvoice.A(totalH)), Encoding.UTF8.GetBytes(ZatcaInvoice.A(vatH)),
        ]));

    private static byte[] Tlv(IReadOnlyList<byte[]> values)
    {
        var bytes = new List<byte>();
        for (var i = 0; i < values.Count; i++)
        {
            var v = values[i];
            if (v.Length > 255) v = v[..255];
            bytes.Add((byte)(i + 1));
            bytes.Add((byte)v.Length);
            bytes.AddRange(v);
        }
        return bytes.ToArray();
    }

    /// <summary>Reads a QR back into its tags (for the log and the self-check).</summary>
    public static Dictionary<int, byte[]> ReadQr(string base64)
    {
        var all = Convert.FromBase64String(base64);
        var tags = new Dictionary<int, byte[]>();
        for (var i = 0; i + 1 < all.Length;)
        {
            int tag = all[i], len = all[i + 1];
            if (i + 2 + len > all.Length) break;
            tags[tag] = all[(i + 2)..(i + 2 + len)];
            i += 2 + len;
        }
        return tags;
    }

    /* ------------------------------------------------------------------ XAdES block */

    /// <summary>
    /// The signed properties. For hashing, ZATCA's validator serializes the element on its own (dom4j asXML): the xades
    /// namespace on the element, the ds namespace on each ds element, DigestMethod self-closed. Same whitespace as the
    /// document, so the digest matches what it recomputes.
    /// </summary>
    private static string SignedProperties(string signingTime, string certDigest, string issuer, string serial, bool forHashing)
    {
        var xadesNs = forHashing ? " xmlns:xades=\"http://uri.etsi.org/01903/v1.3.2#\"" : "";
        var dsNs = forHashing ? $" xmlns:ds=\"{Ds}\"" : "";
        const string i = "                                ";
        return $"<xades:SignedProperties{xadesNs} Id=\"xadesSignedProperties\">\n"
            + $"{i}    <xades:SignedSignatureProperties>\n"
            + $"{i}        <xades:SigningTime>{signingTime}</xades:SigningTime>\n"
            + $"{i}        <xades:SigningCertificate>\n"
            + $"{i}            <xades:Cert>\n"
            + $"{i}                <xades:CertDigest>\n"
            + $"{i}                    <ds:DigestMethod{dsNs} Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"/>\n"
            + $"{i}                    <ds:DigestValue{dsNs}>{certDigest}</ds:DigestValue>\n"
            + $"{i}                </xades:CertDigest>\n"
            + $"{i}                <xades:IssuerSerial>\n"
            + $"{i}                    <ds:X509IssuerName{dsNs}>{System.Security.SecurityElement.Escape(issuer)}</ds:X509IssuerName>\n"
            + $"{i}                    <ds:X509SerialNumber{dsNs}>{serial}</ds:X509SerialNumber>\n"
            + $"{i}                </xades:IssuerSerial>\n"
            + $"{i}            </xades:Cert>\n"
            + $"{i}        </xades:SigningCertificate>\n"
            + $"{i}    </xades:SignedSignatureProperties>\n"
            + $"{i}</xades:SignedProperties>";
    }

    private static string Extensions(string hash, string signedPropsDigest, string signature, string certBase64, string signedProps) =>
        "<ext:UBLExtensions>\n"
        + "    <ext:UBLExtension>\n"
        + "        <ext:ExtensionURI>urn:oasis:names:specification:ubl:dsig:enveloped:xades</ext:ExtensionURI>\n"
        + "        <ext:ExtensionContent>\n"
        + "            <sig:UBLDocumentSignatures xmlns:sig=\"urn:oasis:names:specification:ubl:schema:xsd:CommonSignatureComponents-2\" xmlns:sac=\"urn:oasis:names:specification:ubl:schema:xsd:SignatureAggregateComponents-2\" xmlns:sbc=\"urn:oasis:names:specification:ubl:schema:xsd:SignatureBasicComponents-2\">\n"
        + "                <sac:SignatureInformation>\n"
        + "                    <cbc:ID>urn:oasis:names:specification:ubl:signature:1</cbc:ID>\n"
        + "                    <sbc:ReferencedSignatureID>urn:oasis:names:specification:ubl:signature:Invoice</sbc:ReferencedSignatureID>\n"
        + $"                    <ds:Signature xmlns:ds=\"{Ds}\" Id=\"signature\">\n"
        + "                        <ds:SignedInfo>\n"
        + "                            <ds:CanonicalizationMethod Algorithm=\"http://www.w3.org/2006/12/xml-c14n11\"/>\n"
        + "                            <ds:SignatureMethod Algorithm=\"http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256\"/>\n"
        + "                            <ds:Reference Id=\"invoiceSignedData\" URI=\"\">\n"
        + "                                <ds:Transforms>\n"
        + "                                    <ds:Transform Algorithm=\"http://www.w3.org/TR/1999/REC-xpath-19991116\">\n"
        + "                                        <ds:XPath>not(//ancestor-or-self::ext:UBLExtensions)</ds:XPath>\n"
        + "                                    </ds:Transform>\n"
        + "                                    <ds:Transform Algorithm=\"http://www.w3.org/TR/1999/REC-xpath-19991116\">\n"
        + "                                        <ds:XPath>not(//ancestor-or-self::cac:Signature)</ds:XPath>\n"
        + "                                    </ds:Transform>\n"
        + "                                    <ds:Transform Algorithm=\"http://www.w3.org/TR/1999/REC-xpath-19991116\">\n"
        + "                                        <ds:XPath>not(//ancestor-or-self::cac:AdditionalDocumentReference[cbc:ID='QR'])</ds:XPath>\n"
        + "                                    </ds:Transform>\n"
        + "                                    <ds:Transform Algorithm=\"http://www.w3.org/2006/12/xml-c14n11\"/>\n"
        + "                                </ds:Transforms>\n"
        + "                                <ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"/>\n"
        + $"                                <ds:DigestValue>{hash}</ds:DigestValue>\n"
        + "                            </ds:Reference>\n"
        + "                            <ds:Reference Type=\"http://www.w3.org/2000/09/xmldsig#SignatureProperties\" URI=\"#xadesSignedProperties\">\n"
        + "                                <ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"/>\n"
        + $"                                <ds:DigestValue>{signedPropsDigest}</ds:DigestValue>\n"
        + "                            </ds:Reference>\n"
        + "                        </ds:SignedInfo>\n"
        + $"                        <ds:SignatureValue>{signature}</ds:SignatureValue>\n"
        + "                        <ds:KeyInfo>\n"
        + "                            <ds:X509Data>\n"
        + $"                                <ds:X509Certificate>{certBase64}</ds:X509Certificate>\n"
        + "                            </ds:X509Data>\n"
        + "                        </ds:KeyInfo>\n"
        + "                        <ds:Object>\n"
        + "                            <xades:QualifyingProperties xmlns:xades=\"http://uri.etsi.org/01903/v1.3.2#\" Target=\"signature\">\n"
        + "                                " + signedProps + "\n"
        + "                            </xades:QualifyingProperties>\n"
        + "                        </ds:Object>\n"
        + "                    </ds:Signature>\n"
        + "                </sac:SignatureInformation>\n"
        + "            </sig:UBLDocumentSignatures>\n"
        + "        </ext:ExtensionContent>\n"
        + "    </ext:UBLExtension>\n"
        + "</ext:UBLExtensions>";
}
