using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;
using Xunit;

namespace Eolent.FiscalCz.Tests;

public class AnswerTests
{
    public static TheoryData<string> AnswerIds()
    {
        using var doc = AnswerFixtures.Answers();
        var data = new TheoryData<string>();
        foreach (var a in doc.RootElement.GetProperty("answers").EnumerateArray().Where(a => a.TryGetProperty("answer", out _)))
        {
            data.Add(a.GetProperty("id").GetString()!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AnswerIds))]
    public void An_answer_is_read_as_scripted(string id)
    {
        using var doc = AnswerFixtures.Answers();
        var entry = AnswerFixtures.Answer(doc, id);
        var expected = entry.GetProperty("answer");
        var read = AuthorityAnswer.Read(AnswerFixtures.Envelope(entry));
        var isAck = expected.GetProperty("kind").GetString() == "ack";
        Assert.Equal(isAck ? AnswerKind.Acknowledgement : AnswerKind.Error, read.Kind);
        Assert.Equal(expected.GetProperty("warnings").EnumerateArray().Select(w => w.GetInt32()), read.Warnings);
        if (isAck)
        {
            Assert.Equal(expected.GetProperty("pok").GetString(), read.Pok);
        }
        else
        {
            Assert.Equal(expected.GetProperty("code").GetInt32(), read.ErrorCode);
        }
    }

    [Fact]
    public void Something_that_is_not_an_answer_is_invalid()
    {
        Assert.Equal(AnswerKind.Invalid, AuthorityAnswer.Read("<not").Kind);
        Assert.Equal(AnswerKind.Invalid, AuthorityAnswer.Read("<a/>").Kind);
        Assert.Equal(AnswerKind.Invalid, AuthorityAnswer.Read("plain text from a 503").Kind);
    }

    [Fact]
    public void The_acknowledgement_is_accepted_only_from_the_trusted_chain_and_subject()
    {
        using var doc = AnswerFixtures.Answers();
        var now = AnswerFixtures.Now;
        var trust = AnswerFixtures.Trust();
        var good = AnswerFixtures.Envelope(AnswerFixtures.Answer(doc, "pok"));
        Assert.Equal(AuthoritySignatureFailure.None, AuthoritySignatureCheck.Check(good, trust, now));
        Assert.Equal(AuthoritySignatureFailure.Signature, AuthoritySignatureCheck.Check(good.Replace("-3a\"", "-3b\"", StringComparison.Ordinal), trust, now));
        Assert.Equal(AuthoritySignatureFailure.Subject, AuthoritySignatureCheck.Check(good, trust with { SubjectCommonName = "Another Name" }, now));
        Assert.Equal(AuthoritySignatureFailure.SignerExpired, AuthoritySignatureCheck.Check(good, trust, new DateTimeOffset(2037, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(AuthoritySignatureFailure.Chain, AuthoritySignatureCheck.Check(good, trust with { Roots = [HubFiles.Cert("test-rogue-root")] }, now));
        Assert.Equal(AuthoritySignatureFailure.Chain, AuthoritySignatureCheck.Check(good, trust with { Intermediates = [] }, now));
        Assert.Equal(AuthoritySignatureFailure.Chain, AuthoritySignatureCheck.Check(AnswerFixtures.Envelope(AnswerFixtures.Answer(doc, "pok-rogue-signer")), trust, now));
        Assert.Equal(AuthoritySignatureFailure.Subject, AuthoritySignatureCheck.Check(AnswerFixtures.Envelope(AnswerFixtures.Answer(doc, "pok-wrong-subject")), trust, now));
    }

    [Fact]
    public void The_taxpayer_certificate_is_checked_for_expiry_and_common_name()
    {
        var taxpayer = HubFiles.Cert("taxpayer");
        Assert.Null(TaxpayerCertificateCheck.Check(taxpayer, "CZ99999990", AnswerFixtures.Now));
        Assert.Equal("commonName", TaxpayerCertificateCheck.Check(HubFiles.Cert("taxpayer-wrong-cn"), "CZ99999990", AnswerFixtures.Now));
        Assert.Equal("expired", TaxpayerCertificateCheck.Check(HubFiles.Cert("taxpayer-expired"), "CZ99999990", AnswerFixtures.Now));
        Assert.Equal("expired", TaxpayerCertificateCheck.Check(taxpayer, "CZ99999990", new DateTimeOffset(2028, 6, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Each_rule_of_T9_decides_the_answer_as_the_vectors_say()
    {
        using var rules = HubFiles.Json("vectors", "answer-rules.json");
        using var answers = AnswerFixtures.Answers();
        foreach (var rule in rules.RootElement.GetProperty("rules").EnumerateArray())
        {
            var id = rule.GetProperty("answer").GetString()!;
            var envelope = AnswerFixtures.Envelope(AnswerFixtures.Answer(answers, id));
            var environment = rule.GetProperty("environment").GetString() == "production" ? EetEnvironment.Production : EetEnvironment.Playground;
            var becomes = rule.GetProperty("becomes").GetString();
            var label = $"{rule.GetProperty("environment").GetString()} {rule.GetProperty("mode").GetString()} {id}";
            if (rule.GetProperty("mode").GetString() == "operational")
            {
                var outcome = AnswerClassifier.Operational(envelope, AnswerFixtures.RequestUuid, environment, AnswerFixtures.Trust(), AnswerFixtures.Now);
                Assert.True(becomes == "acknowledged" ? outcome.Kind == AnswerOutcomeKind.Acknowledged : outcome is { Kind: AnswerOutcomeKind.Rejected, WrongAddress: true }, label);
                if (becomes == "acknowledged")
                {
                    Assert.Equal(rule.GetProperty("playground").GetBoolean(), outcome.Playground);
                }

                if (rule.TryGetProperty("warnings", out var w))
                {
                    Assert.Equal(w.EnumerateArray().Select(x => x.GetInt32()), outcome.Warnings);
                }
            }
            else
            {
                var outcome = AnswerClassifier.Verification(envelope, AnswerFixtures.RequestUuid);
                if (becomes == "connectionWorks")
                {
                    Assert.Equal(AnswerOutcomeKind.ConnectionWorks, outcome.Kind);
                    if (rule.TryGetProperty("warnings", out var w))
                    {
                        Assert.Equal(w.EnumerateArray().Select(x => x.GetInt32()), outcome.Warnings);
                    }
                }
                else
                {
                    Assert.Equal(AnswerOutcomeKind.ReportsError, outcome.Kind);
                    Assert.Equal(rule.GetProperty("code").GetInt32(), outcome.ErrorCode);
                }
            }
        }
    }

    [Fact]
    public void Every_scripted_answer_of_a_class_other_than_ack_is_decided_by_its_class()
    {
        using var answers = AnswerFixtures.Answers();
        foreach (var entry in answers.RootElement.GetProperty("answers").EnumerateArray().Where(e => e.TryGetProperty("answer", out _)))
        {
            var id = entry.GetProperty("id").GetString()!;
            var cls = entry.GetProperty("class").GetString();
            if (cls == "ack")
            {
                continue;
            }

            var outcome = AnswerClassifier.Operational(AnswerFixtures.Envelope(entry), AnswerFixtures.RequestUuid, EetEnvironment.Production, AnswerFixtures.Trust(), AnswerFixtures.Now);
            var expected = cls == "final" ? AnswerOutcomeKind.Rejected : AnswerOutcomeKind.Transient; // transient, and verified (error 0) sent to a sale
            Assert.True(expected == outcome.Kind, $"{id}: {cls} gave {outcome.Kind}");
            if (cls == "final")
            {
                Assert.False(outcome.WrongAddress, id);
            }
        }
    }

    [Fact]
    public void Text_that_is_no_answer_is_a_transient_failure()
    {
        var trust = AnswerFixtures.Trust();
        foreach (var junk in new[] { "<not", "Service Unavailable", "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><soap:Fault/></soap:Body></soap:Envelope>" })
        {
            Assert.Equal(AnswerOutcomeKind.Transient, AnswerClassifier.Operational(junk, AnswerFixtures.RequestUuid, EetEnvironment.Production, trust, AnswerFixtures.Now).Kind);
        }
    }
}
