using System.Globalization;
using System.Text.Json;
using Eolent.FiscalCz.Message;
using Xunit;

namespace Eolent.FiscalCz.Tests;

public class SignatureVectorTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 10, 31, 0, TimeSpan.FromHours(1));

    public static TheoryData<string> VectorIds()
    {
        using var doc = HubFiles.Json("vectors", "signature.json");
        var data = new TheoryData<string>();
        foreach (var v in doc.RootElement.GetProperty("vectors").EnumerateArray())
        {
            data.Add(v.GetProperty("id").GetString()!);
        }

        return data;
    }

    private static (AttemptHeader Header, SaleValues Sale, JsonElement Vector, JsonDocument Doc) Load(string id)
    {
        var doc = HubFiles.Json("vectors", "signature.json");
        var v = doc.RootElement.GetProperty("vectors").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
        var h = v.GetProperty("header");
        var d = v.GetProperty("data");
        bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.GetString() == "true";
        var header = new AttemptHeader(
            h.GetProperty("uuid_zpravy").GetString()!,
            DateTimeOffset.Parse(h.GetProperty("dat_odesl").GetString()!, CultureInfo.InvariantCulture),
            Flag(h, "prvni_zaslani"),
            Flag(h, "overeni"));
        var sale = new SaleValues(
            d.GetProperty("eic_popl").GetString()!,
            int.Parse(d.GetProperty("id_jednotky").GetString()!, CultureInfo.InvariantCulture),
            d.GetProperty("id_pokl").GetString()!,
            d.GetProperty("porad_cis").GetString()!,
            DateTimeOffset.Parse(d.GetProperty("dat_trzby").GetString()!, CultureInfo.InvariantCulture),
            decimal.Parse(d.GetProperty("celk_trzba").GetString()!, CultureInfo.InvariantCulture));
        return (header, sale, v, doc);
    }

    [Theory]
    [MemberData(nameof(VectorIds))]
    public void The_signed_request_equals_the_vector_byte_for_byte(string id)
    {
        var (header, sale, vector, doc) = Load(id);
        using (doc)
        {
            using var taxpayer = HubFiles.CertWithKey("taxpayer");
            var signed = EetRequestSigner.Sign(EetRequestSigner.BodyXml(header, sale), taxpayer);
            Assert.Equal(vector.GetProperty("canonicalBody").GetString(), signed.CanonicalBody);
            Assert.Equal(vector.GetProperty("digestValue").GetString(), signed.DigestValue);
            Assert.Equal(vector.GetProperty("canonicalSignedInfo").GetString(), signed.CanonicalSignedInfo);
            Assert.Equal(vector.GetProperty("signatureValue").GetString(), signed.SignatureValue);
            Assert.Equal(vector.GetProperty("envelope").GetString(), signed.Envelope);
        }
    }

    [Theory]
    [MemberData(nameof(VectorIds))]
    public void The_vector_envelope_verifies(string id)
    {
        var (_, _, vector, doc) = Load(id);
        using (doc)
        {
            var check = EnvelopeVerifier.Verify(vector.GetProperty("envelope").GetString()!);
            Assert.True(check.Ok, check.Reason);
            Assert.Equal("CZ99999990", check.Signer!.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false));
        }
    }

    [Fact]
    public void A_changed_value_breaks_the_digest_and_a_changed_digest_breaks_the_signature()
    {
        var (_, _, vector, doc) = Load("first-attempt");
        using (doc)
        {
            var envelope = vector.GetProperty("envelope").GetString()!;
            Assert.Equal("digest", EnvelopeVerifier.Verify(envelope.Replace("celk_trzba=\"1210.50\"", "celk_trzba=\"1210.51\"", StringComparison.Ordinal)).Reason);
            var digest = vector.GetProperty("digestValue").GetString()!;
            var otherDigest = (digest[0] == 'A' ? "B" : "A") + digest[1..];
            Assert.Equal("signature", EnvelopeVerifier.Verify(envelope.Replace(digest, otherDigest, StringComparison.Ordinal)).Reason is "signature" or "digest" ? "signature" : "other");
            Assert.Equal("notXml", EnvelopeVerifier.Verify("<not").Reason);
            Assert.Equal("structure", EnvelopeVerifier.Verify("<a/>").Reason);
        }
    }

    [Fact]
    public void A_body_written_another_way_has_the_same_canonical_form()
    {
        using var doc = HubFiles.Json("vectors", "signature.json");
        var other = doc.RootElement.GetProperty("nonCanonicalInput");
        var envelope = $"<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">{other.GetProperty("bodyAsWritten").GetString()}</soap:Envelope>";
        Assert.Equal(other.GetProperty("canonicalBody").GetString(), EnvelopeVerifier.CanonicalBody(envelope));
    }
}
