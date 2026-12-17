using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Eolent.FiscalCz.Message;

namespace Eolent.FiscalCz.Tests;

/// <summary>Builds the answers of the hub's authority-answers.json the way the hub's fake authority does, signed with the TEST authority key.</summary>
internal static class AnswerFixtures
{
    public const string RequestUuid = "5f0d6c1e-8a43-4b6e-9c52-3d1a7e9b0f01";
    public static readonly DateTimeOffset Now = new(2027, 1, 5, 10, 31, 0, TimeSpan.FromHours(1));

    public static JsonDocument Answers() => HubFiles.Json("vectors", "authority-answers.json");

    public static JsonElement Answer(JsonDocument doc, string id) => doc.RootElement.GetProperty("answers").EnumerateArray().Single(a => a.GetProperty("id").GetString() == id);

    public static AuthorityTrust Trust() => new([HubFiles.Cert("test-root")], [HubFiles.Cert("test-intermediate")], "EOLENT TEST ONLY Authority Signer");

    /// <summary>The envelope of a scripted answer; the attempt's uuid is used unless the answer names its own.</summary>
    public static string Envelope(JsonElement entry, string requestUuid = RequestUuid)
    {
        var a = entry.GetProperty("answer");
        var isAck = a.GetProperty("kind").GetString() == "ack";
        var uuid = a.TryGetProperty("uuid", out var u) ? u.GetString() : requestUuid;
        var stamp = isAck ? "dat_prij" : "dat_odmit";
        var header = $"<eet:Hlavicka{(uuid is null ? string.Empty : $" uuid_zpravy=\"{uuid}\"")} {stamp}=\"2027-01-05T10:30:15+01:00\"/>";
        var test = a.TryGetProperty("test", out var t) && t.GetBoolean() ? " test=\"true\"" : string.Empty;
        var core = isAck
            ? $"<eet:Potvrzeni pok=\"{a.GetProperty("pok").GetString()}\"{test}/>"
            : $"<eet:Chyba kod=\"{a.GetProperty("code").GetInt32()}\"{test}>{a.GetProperty("text").GetString()}</eet:Chyba>";
        var warnings = string.Concat(a.GetProperty("warnings").EnumerateArray().Select(w => $"<eet:Varovani kod_varov=\"{w.GetInt32()}\">warning {w.GetInt32()}</eet:Varovani>"));
        var body = $"<soap:Body xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:wsu=\"http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd\" wsu:Id=\"id-body\">" +
            $"<eet:Odpoved xmlns:eet=\"{EetNames.Namespace}\">{header}{core}{warnings}</eet:Odpoved></soap:Body>";
        if (!isAck)
        {
            return $"<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">{body}</soap:Envelope>";
        }

        var signer = entry.TryGetProperty("signer", out var s) ? s.GetString()! : "authority-signer";
        using X509Certificate2 cert = HubFiles.CertWithKey(signer);
        return EetRequestSigner.Sign(body, cert).Envelope;
    }
}
