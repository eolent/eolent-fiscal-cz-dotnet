using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Eolent.FiscalCz.Domain;
using Eolent.Kernel.Settings;

namespace Eolent.FiscalCz.Application.Settings;

/// <summary>The two secret columns of a taxpayer (PRD C3, ADR 0026): the PKCS#12 file and its password, each protected under a purpose that names the module, the entity, the property and the taxpayer's id.</summary>
public static class FiscalCzSecretColumns
{
    /// <summary>The certificate file.</summary>
    public static readonly SecretColumn Certificate = new("fiscal-cz", "Taxpayer", nameof(Taxpayer.CertificateProtected), "fiscalcz_taxpayer", "Id", true, []);

    /// <summary>The certificate's password.</summary>
    public static readonly SecretColumn CertificatePassword = new("fiscal-cz", "Taxpayer", nameof(Taxpayer.CertificatePasswordProtected), "fiscalcz_taxpayer", "Id", true, []);
}

/// <summary>Why a certificate was refused. The text never holds the file or the password.</summary>
public enum CertificateProblem
{
    /// <summary>The file cannot be read with the password.</summary>
    Unreadable = 0,

    /// <summary>The file holds no private key, so nothing could be signed.</summary>
    NoPrivateKey,
}

/// <summary>Protects the certificate and its password into a taxpayer row, and reads them back for the sender. Nothing here returns, logs or throws a secret.</summary>
public sealed class TaxpayerCertificates
{
    private readonly RecordSecret _secrets;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public TaxpayerCertificates(RecordSecret secrets, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(time);
        _secrets = secrets;
        _time = time;
    }

    /// <summary>Checks the file and its password, then stores both protected on the taxpayer, with the public facts the expiry job needs. Returns null when it worked, else why not. The alert marks are cleared: a new certificate is warned about afresh.</summary>
    public CertificateProblem? Set(Taxpayer taxpayer, byte[] pkcs12, string password)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        ArgumentNullException.ThrowIfNull(pkcs12);
        ArgumentNullException.ThrowIfNull(password);
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12(pkcs12, password);
        }
        catch (CryptographicException)
        {
            return CertificateProblem.Unreadable;
        }

        using (certificate)
        {
            if (!certificate.HasPrivateKey)
            {
                return CertificateProblem.NoPrivateKey;
            }

            taxpayer.CertificateProtected = _secrets.Protect(FiscalCzSecretColumns.Certificate, taxpayer.Id, Convert.ToBase64String(pkcs12));
            taxpayer.CertificatePasswordProtected = _secrets.Protect(FiscalCzSecretColumns.CertificatePassword, taxpayer.Id, password);
            taxpayer.CertificateSetAt = _time.GetUtcNow();
            taxpayer.CertificateNotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            taxpayer.ExpiryAlertDays = null;
            return null;
        }
    }

    /// <summary>Removes the certificate and its password.</summary>
    public static void Clear(Taxpayer taxpayer)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        taxpayer.CertificateProtected = null;
        taxpayer.CertificatePasswordProtected = null;
        taxpayer.CertificateSetAt = null;
        taxpayer.CertificateNotAfter = null;
        taxpayer.ExpiryAlertDays = null;
    }

    /// <summary>Whether a certificate is stored.</summary>
    public static bool IsSet(Taxpayer taxpayer)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        return taxpayer.CertificateProtected is not null && taxpayer.CertificatePasswordProtected is not null;
    }

    /// <summary>Opens the stored certificate for signing, or null when none is stored or it cannot be read (its key is gone, or the text belongs to another row). The caller disposes it.</summary>
    public X509Certificate2? Load(Taxpayer taxpayer)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        if (!IsSet(taxpayer))
        {
            return null;
        }

        var file = _secrets.Reveal(FiscalCzSecretColumns.Certificate, taxpayer.Id, taxpayer.CertificateProtected!);
        var password = _secrets.Reveal(FiscalCzSecretColumns.CertificatePassword, taxpayer.Id, taxpayer.CertificatePasswordProtected!);
        if (file is null || password is null)
        {
            return null;
        }

        try
        {
            return X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(file), password);
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
