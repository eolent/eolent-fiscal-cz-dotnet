using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Eolent.FiscalCz.Tests;

internal static class HubFiles
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Hub");

    public static string Path_(params string[] parts) => Path.Combine([Root, .. parts]);

    public static JsonDocument Json(params string[] parts) => JsonDocument.Parse(File.ReadAllText(Path_(parts)));

    public static X509Certificate2 Cert(string name) => X509CertificateLoader.LoadCertificateFromFile(Path_("pki", name + ".cert.pem"));

    /// <summary>A certificate with its private key, from the hub's TEST-ONLY PKI.</summary>
    public static X509Certificate2 CertWithKey(string name) => X509Certificate2.CreateFromPemFile(Path_("pki", name + ".cert.pem"), Path_("pki", name + ".key.pem"));
}
