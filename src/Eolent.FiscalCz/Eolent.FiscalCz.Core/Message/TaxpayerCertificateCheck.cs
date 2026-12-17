using System.Security.Cryptography.X509Certificates;

namespace Eolent.FiscalCz.Message;

/// <summary>The local check of the taxpayer's certificate before a call (PRD T5): not expired, and the common name is the taxpayer's EIC.</summary>
public static class TaxpayerCertificateCheck
{
    /// <summary>Returns null when the certificate is fine, otherwise <c>expired</c> or <c>commonName</c>.</summary>
    public static string? Check(X509Certificate2 certificate, string eic, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (now < certificate.NotBefore || now > certificate.NotAfter)
        {
            return "expired";
        }

        return certificate.GetNameInfo(X509NameType.SimpleName, false) == eic ? null : "commonName";
    }
}
