using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Eolent.FiscalCz.Message;

/// <summary>Builds the soap:Body of an attempt and signs it: WS-Security, an XML Signature of the body only, Exclusive C14N, SHA-256 and RSA-SHA256 (PKCS#1 v1.5, which is deterministic).</summary>
public static class EetRequestSigner
{
    /// <summary>The soap:Body of one attempt, as the vectors write it.</summary>
    public static string BodyXml(AttemptHeader header, SaleValues sale)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(sale);
        var h = new StringBuilder()
            .Append(CultureAttr("uuid_zpravy", header.UuidZpravy))
            .Append(CultureAttr("dat_odesl", Xml.Time(header.DatOdesl)))
            .Append(CultureAttr("prvni_zaslani", header.PrvniZaslani ? "true" : "false"))
            .Append(CultureAttr("overeni", header.Overeni ? "true" : "false"));
        var d = new StringBuilder()
            .Append(CultureAttr("eic_popl", sale.EicPopl))
            .Append(CultureAttr("id_jednotky", sale.IdJednotky.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Append(CultureAttr("id_pokl", sale.IdPokl))
            .Append(CultureAttr("porad_cis", sale.PoradCis))
            .Append(CultureAttr("dat_trzby", Xml.Time(sale.DatTrzby)))
            .Append(CultureAttr("celk_trzba", Xml.Amount(sale.CelkTrzba)));
        return $"<soap:Body xmlns:soap=\"{EetNames.Soap}\" xmlns:wsu=\"{EetNames.Wsu}\" wsu:Id=\"{EetNames.BodyId}\">" +
            $"<eet:Trzba xmlns:eet=\"{EetNames.Namespace}\"><eet:Hlavicka{h}/><eet:Data{d}/></eet:Trzba></soap:Body>";
    }

    /// <summary>Signs a body (see <see cref="BodyXml"/>) with the taxpayer's certificate, which must carry its private key.</summary>
    public static SignedRequest Sign(string bodyXml, X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(bodyXml);
        ArgumentNullException.ThrowIfNull(certificate);
        using var rsa = certificate.GetRSAPrivateKey() ?? throw new ArgumentException("The certificate has no RSA private key.", nameof(certificate));

        var envelopeDoc = Xml.Load($"<soap:Envelope xmlns:soap=\"{EetNames.Soap}\" xmlns:wsu=\"{EetNames.Wsu}\">{bodyXml}</soap:Envelope>");
        var canonicalBody = Xml.Canonical(Xml.Find(envelopeDoc, "Body")!);
        var digest = Xml.Sha256Base64(canonicalBody);

        var signedInfo = $"<ds:SignedInfo xmlns:ds=\"{EetNames.Ds}\"><ds:CanonicalizationMethod Algorithm=\"{EetNames.ExcC14N}\"></ds:CanonicalizationMethod>" +
            $"<ds:SignatureMethod Algorithm=\"{EetNames.RsaSha256}\"></ds:SignatureMethod><ds:Reference URI=\"#{EetNames.BodyId}\">" +
            $"<ds:Transforms><ds:Transform Algorithm=\"{EetNames.ExcC14N}\"></ds:Transform></ds:Transforms>" +
            $"<ds:DigestMethod Algorithm=\"{EetNames.Sha256}\"></ds:DigestMethod><ds:DigestValue>{digest}</ds:DigestValue></ds:Reference></ds:SignedInfo>";
        var canonicalSignedInfo = Xml.Canonical(Xml.Load(signedInfo).DocumentElement!);
        var signatureValue = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(canonicalSignedInfo), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var certificateBase64 = Convert.ToBase64String(certificate.RawData);
        var signedInfoInSignature = signedInfo.Replace($" xmlns:ds=\"{EetNames.Ds}\"", string.Empty, StringComparison.Ordinal);

        var envelope = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            $"<soap:Envelope xmlns:soap=\"{EetNames.Soap}\" xmlns:wsu=\"{EetNames.Wsu}\"><soap:Header>" +
            $"<wsse:Security xmlns:wsse=\"{EetNames.Wsse}\" soap:mustUnderstand=\"1\">" +
            $"<wsse:BinarySecurityToken EncodingType=\"{EetNames.Base64Binary}\" ValueType=\"{EetNames.X509Token}\" wsu:Id=\"{EetNames.TokenId}\">{certificateBase64}</wsse:BinarySecurityToken>" +
            $"<ds:Signature xmlns:ds=\"{EetNames.Ds}\">{signedInfoInSignature}<ds:SignatureValue>{signatureValue}</ds:SignatureValue>" +
            $"<ds:KeyInfo><wsse:SecurityTokenReference><wsse:Reference URI=\"#{EetNames.TokenId}\" ValueType=\"{EetNames.X509Token}\"></wsse:Reference></wsse:SecurityTokenReference></ds:KeyInfo></ds:Signature>" +
            $"</wsse:Security></soap:Header>{bodyXml}</soap:Envelope>";
        return new SignedRequest(envelope, canonicalBody, digest, canonicalSignedInfo, signatureValue);
    }

    private static string CultureAttr(string name, string value) => $" {name}=\"{Xml.Escape(value)}\"";
}
