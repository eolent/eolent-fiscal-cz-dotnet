using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;

namespace Eolent.FiscalCz.Message;

/// <summary>The result of checking the signature of an envelope.</summary>
/// <param name="Ok">Whether the digest and the signature verify.</param>
/// <param name="Reason">Why not: <c>notXml</c>, <c>structure</c>, <c>reference</c>, <c>digest</c> or <c>signature</c>.</param>
/// <param name="Signer">The certificate of the token, when there was one.</param>
public sealed record EnvelopeCheck(bool Ok, string? Reason, X509Certificate2? Signer);

/// <summary>Checks the signature of a request or of an answer: the body's digest and the signature over SignedInfo, with the key of the token's certificate.</summary>
public static class EnvelopeVerifier
{
    /// <summary>The Exclusive C14N form of the soap:Body of an envelope, or null when it has none.</summary>
    public static string? CanonicalBody(string envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var body = Xml.Find(Xml.Load(envelope), "Body");
        return body is null ? null : Xml.Canonical(body);
    }

    /// <summary>Checks the digest and the signature of an envelope.</summary>
    public static EnvelopeCheck Verify(string envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        XmlDocument doc;
        try
        {
            doc = Xml.Load(envelope);
        }
        catch (XmlException)
        {
            return new EnvelopeCheck(false, "notXml", null);
        }

        var body = Xml.Find(doc, "Body");
        var signature = Xml.Find(doc, "Signature");
        var token = Xml.Find(doc, "BinarySecurityToken");
        var signedInfo = signature is null ? null : Xml.Find(signature, "SignedInfo");
        var reference = signedInfo is null ? null : Xml.Find(signedInfo, "Reference");
        var digestValue = reference is null ? null : Xml.Find(reference, "DigestValue");
        var signatureValue = signature is null ? null : Xml.Find(signature, "SignatureValue");
        if (body is null || token is null || signedInfo is null || reference is null || digestValue is null || signatureValue is null)
        {
            return new EnvelopeCheck(false, "structure", null);
        }

        X509Certificate2 signer;
        try
        {
            signer = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(token.InnerText.Trim()));
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return new EnvelopeCheck(false, "structure", null);
        }

        if (reference.GetAttribute("URI") != "#" + body.GetAttribute("Id", EetNames.Wsu))
        {
            return new EnvelopeCheck(false, "reference", signer);
        }

        if (Xml.Sha256Base64(Xml.Canonical(body)) != digestValue.InnerText.Trim())
        {
            return new EnvelopeCheck(false, "digest", signer);
        }

        using var rsa = signer.GetRSAPublicKey();
        byte[] sig;
        try
        {
            sig = Convert.FromBase64String(signatureValue.InnerText.Trim());
        }
        catch (FormatException)
        {
            return new EnvelopeCheck(false, "signature", signer);
        }

        var ok = rsa is not null && rsa.VerifyData(Encoding.UTF8.GetBytes(Xml.Canonical(signedInfo)), sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return new EnvelopeCheck(ok, ok ? null : "signature", signer);
    }
}
