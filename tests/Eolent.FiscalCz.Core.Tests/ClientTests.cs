using Eolent.FiscalCz.Client;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;
using Xunit;

namespace Eolent.FiscalCz.Tests;

public class ClientTests
{
    private static readonly DateTimeOffset Now = AnswerFixtures.Now;
    private static readonly SaleValues Sale = new("CZ99999990", 211, "K1", "2027-000123/1", new DateTimeOffset(2027, 1, 5, 10, 30, 12, TimeSpan.FromHours(1)), 1210.50m);

    private static EetClientOptions Options(Uri endpoint, double seconds = 2) => new() { Endpoint = endpoint, ResponseTimeLimit = TimeSpan.FromSeconds(seconds) };

    private static async Task<(AttemptResult Result, HubFakeAuthority Authority)> OneAttempt(string answer, double limit = 2, int delayMs = 6000, int attemptNumber = 1)
    {
        var authority = await HubFakeAuthority.StartAsync(delayMs);
        await authority.ScriptAsync(answer);
        using var client = new EetClient(Options(authority.Endpoint, limit));
        using var taxpayer = HubFiles.CertWithKey("taxpayer");
        var sender = new AttemptSender(client, AnswerFixtures.Trust(), EetEnvironment.Production);
        var plan = new AttemptPlan(Guid.NewGuid().ToString(), attemptNumber == 1);
        return (await sender.SendAsync(Sale, plan, taxpayer, Now), authority);
    }

    [Theory]
    [InlineData("err0", AnswerOutcomeKind.ConnectionWorks)]
    [InlineData("err4", AnswerOutcomeKind.ReportsError)]
    [InlineData("http503", AnswerOutcomeKind.Transient)]
    public async Task A_verification_send_is_marked_overeni_and_its_answer_is_read_as_a_connection_test(string answer, AnswerOutcomeKind expected)
    {
        using var authority = await HubFakeAuthority.StartAsync(0);
        await authority.ScriptAsync(answer);
        using var client = new EetClient(Options(authority.Endpoint));
        using var taxpayer = HubFiles.CertWithKey("taxpayer");

        var result = await new AttemptSender(client, AnswerFixtures.Trust(), EetEnvironment.Production).VerifyAsync(Sale, Guid.NewGuid().ToString(), taxpayer, Now);

        Assert.Equal(expected, result.Outcome.Kind);
        var recorded = (await authority.RequestsAsync()).EnumerateArray().Single();
        Assert.Equal("true", recorded.GetProperty("header").GetProperty("overeni").GetString());
        Assert.True(recorded.GetProperty("signatureValid").GetBoolean());
    }

    [Fact]
    public async Task A_sale_is_acknowledged_by_the_hub_fake_authority()
    {
        var (result, authority) = await OneAttempt("pok");
        using (authority)
        {
            Assert.Equal(AnswerOutcomeKind.Acknowledged, result.Outcome.Kind);
            Assert.Equal("7d3c9b2e-4a15-4f6b-8e07-c1d2a3b4e5f6-3a", result.Outcome.Pok);
            var recorded = (await authority.RequestsAsync()).EnumerateArray().Single();
            Assert.True(recorded.GetProperty("signatureValid").GetBoolean(), "the authority verified our signature");
            Assert.Equal("true", recorded.GetProperty("header").GetProperty("prvni_zaslani").GetString());
            Assert.Equal("1210.50", recorded.GetProperty("data").GetProperty("celk_trzba").GetString());
            Assert.Equal(EetNames.SoapAction, recorded.GetProperty("soapAction").GetString()!.Trim('"'));
        }
    }

    [Theory]
    [InlineData("err-1", AnswerOutcomeKind.Transient)]
    [InlineData("err0", AnswerOutcomeKind.Transient)]
    [InlineData("err2", AnswerOutcomeKind.Rejected)]
    [InlineData("err3", AnswerOutcomeKind.Rejected)]
    [InlineData("err4", AnswerOutcomeKind.Rejected)]
    [InlineData("err6", AnswerOutcomeKind.Rejected)]
    [InlineData("err7", AnswerOutcomeKind.Rejected)]
    [InlineData("err8", AnswerOutcomeKind.Rejected)]
    [InlineData("http503", AnswerOutcomeKind.Transient)]
    [InlineData("http500", AnswerOutcomeKind.Transient)]
    [InlineData("no-answer", AnswerOutcomeKind.Transient)]
    [InlineData("wrong-uuid", AnswerOutcomeKind.Transient)]
    [InlineData("pok-rogue-signer", AnswerOutcomeKind.Transient)]
    [InlineData("pok-wrong-subject", AnswerOutcomeKind.Transient)]
    [InlineData("pok-ff", AnswerOutcomeKind.Rejected)]
    public async Task Each_answer_of_the_vectors_is_decided_through_the_client(string answer, AnswerOutcomeKind expected)
    {
        var (result, authority) = await OneAttempt(answer);
        using (authority)
        {
            Assert.Equal(expected, result.Outcome.Kind);
            Assert.False(result.Outcome.LocalCheck);
        }
    }

    [Fact]
    public async Task An_answer_after_the_response_time_limit_is_a_timeout_and_a_transient_failure()
    {
        var (result, authority) = await OneAttempt("timeout", limit: 2, delayMs: 4000);
        using (authority)
        {
            Assert.Equal(CallStatus.Timeout, result.Call!.Status);
            Assert.Equal(AnswerOutcomeKind.Transient, result.Outcome.Kind);
        }
    }

    [Fact]
    public async Task A_connection_that_cannot_be_made_is_a_transient_failure()
    {
        using var client = new EetClient(Options(new Uri("http://127.0.0.1:1/eet/v4")));
        using var taxpayer = HubFiles.CertWithKey("taxpayer");
        var result = await new AttemptSender(client, AnswerFixtures.Trust(), EetEnvironment.Production).SendAsync(Sale, new AttemptPlan(Guid.NewGuid().ToString(), true), taxpayer, Now);
        Assert.Equal(CallStatus.NoAnswer, result.Call!.Status);
        Assert.Equal(AnswerOutcomeKind.Transient, result.Outcome.Kind);
    }

    [Fact]
    public async Task A_repeat_has_a_new_uuid_prvni_zaslani_false_and_the_same_six_values()
    {
        using var authority = await HubFakeAuthority.StartAsync();
        await authority.ScriptAsync("err-1", "pok");
        using var client = new EetClient(Options(authority.Endpoint));
        using var taxpayer = HubFiles.CertWithKey("taxpayer");
        var sender = new AttemptSender(client, AnswerFixtures.Trust(), EetEnvironment.Production);
        var sale = SaleRecord.Stored("s1", Sale.DatTrzby, Now);
        var outcomes = new List<AnswerOutcomeKind>();
        for (var i = 0; i < 2; i++)
        {
            var (claimed, plan) = SaleOutbox.Claim(sale, Now.AddMinutes(i), TimeSpan.FromMinutes(5), Guid.NewGuid().ToString());
            var result = await sender.SendAsync(Sale, plan, taxpayer, Now.AddMinutes(i));
            outcomes.Add(result.Outcome.Kind);
            (sale, _) = SaleOutbox.Complete(claimed, result.Outcome, Now.AddMinutes(i), 0);
            sale = sale with { NextAttemptAt = Now.AddMinutes(i + 1) };
        }

        Assert.Equal([AnswerOutcomeKind.Transient, AnswerOutcomeKind.Acknowledged], outcomes);
        var requests = (await authority.RequestsAsync()).EnumerateArray().ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal("true", requests[0].GetProperty("header").GetProperty("prvni_zaslani").GetString());
        Assert.Equal("false", requests[1].GetProperty("header").GetProperty("prvni_zaslani").GetString());
        Assert.NotEqual(requests[0].GetProperty("header").GetProperty("uuid_zpravy").GetString(), requests[1].GetProperty("header").GetProperty("uuid_zpravy").GetString());
        Assert.Equal(requests[0].GetProperty("data").GetRawText(), requests[1].GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task A_sale_that_fails_a_local_check_is_rejected_without_a_call()
    {
        using var authority = await HubFakeAuthority.StartAsync();
        await authority.ScriptAsync("pok");
        using var client = new EetClient(Options(authority.Endpoint));
        using var taxpayer = HubFiles.CertWithKey("taxpayer");
        var sender = new AttemptSender(client, AnswerFixtures.Trust(), EetEnvironment.Production);
        var plan = new AttemptPlan(Guid.NewGuid().ToString(), true);
        var bad = await sender.SendAsync(Sale with { IdPokl = "Kasa č. 1" }, plan, taxpayer, Now);
        Assert.Equal(AnswerOutcomeKind.Rejected, bad.Outcome.Kind);
        Assert.True(bad.Outcome.LocalCheck);
        Assert.Null(bad.Call);
        Assert.Contains(bad.LocalProblems, p => p.Code == "id_pokl");
        using var wrongCertificate = HubFiles.CertWithKey("taxpayer-wrong-cn");
        var wrongCn = await sender.SendAsync(Sale, plan, wrongCertificate, Now);
        Assert.Contains(wrongCn.LocalProblems, p => p.Code == "certificate");
        using var expired = HubFiles.CertWithKey("taxpayer-expired");
        Assert.Contains((await sender.SendAsync(Sale, plan, expired, Now)).LocalProblems, p => p.Code == "certificate");
        Assert.Empty((await authority.RequestsAsync()).EnumerateArray());
    }

    [Fact]
    public void The_options_refuse_what_cannot_be_used()
    {
        Assert.Throws<ArgumentException>(() => new EetClient(Options(new Uri("http://example.test/eet"))));
        Assert.Throws<ArgumentException>(() => new EetClient(Options(new Uri("https://example.test/eet"), seconds: 1)));
        Assert.Throws<ArgumentException>(() => new EetClient(new EetClientOptions { Endpoint = new Uri("https://example.test/eet"), ConnectionLifetime = TimeSpan.Zero }));
        new EetClient(Options(new Uri("https://example.test/eet"))).Dispose();
    }
}
