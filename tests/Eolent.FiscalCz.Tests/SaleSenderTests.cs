using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Client;
using Eolent.FiscalCz.Contracts;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>The sender (PRD T1 to T3, T6, T7, T9 to T11, O4) with the stores in memory and a transport that answers as scripted: the persistence of what the Core's outbox rules decide.</summary>
public sealed class SaleSenderTests
{
    private static readonly DateTimeOffset Sold = new(2027, 1, 5, 9, 30, 12, TimeSpan.Zero);

    private sealed class ScriptedTransport(params AnswerOutcome[] answers) : ISaleTransport
    {
        private readonly Queue<AnswerOutcome> _answers = new(answers);

        public List<AttemptPlan> Plans { get; } = [];

        public Task<AttemptResult> SendAsync(RegisteredSale sale, Taxpayer taxpayer, AttemptPlan plan, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Plans.Add(plan);
            var outcome = _answers.Dequeue();
            var request = new SignedRequest($"<envelope attempt=\"{plan.UuidZpravy}\"/>", string.Empty, string.Empty, string.Empty, string.Empty);
            return Task.FromResult(new AttemptResult(outcome, request, new CallResult(CallStatus.Answered, 200, "<answer/>", "tx-1"), outcome.LocalCheck ? [new LocalCheckProblem("mask", "bad value")] : []));
        }
    }

    private sealed class FaultyTransport : ISaleTransport
    {
        public Task<AttemptResult> SendAsync(RegisteredSale sale, Taxpayer taxpayer, AttemptPlan plan, DateTimeOffset now, CancellationToken cancellationToken) => throw new InvalidOperationException("secret details");
    }

    private static AnswerOutcome Ack(bool playground = false) => new(AnswerOutcomeKind.Acknowledged, playground ? "1-ff" : "ABC-123", playground, false, null, [2]);

    private static AnswerOutcome Transient() => new(AnswerOutcomeKind.Transient, null, false, false, -1, []);

    private static AnswerOutcome Final(int code = 4, bool local = false) => new(AnswerOutcomeKind.Rejected, null, false, false, code, [], local);

    private sealed record Fixture(SaleSender Sender, MemorySales Sales, MemoryTaxpayers Taxpayers, RecordingOutbox Outbox, CountingUnit Unit, Clock Clock, RegisteredSale Sale);

    private static Fixture Create(ISaleTransport transport, DateTimeOffset? now = null)
    {
        var taxpayers = new MemoryTaxpayers();
        var taxpayer = new Taxpayer { Id = Guid.CreateVersion7(), SellerId = Guid.NewGuid(), EicPopl = "CZ99999990", Enabled = true };
        taxpayers.Rows.Add(taxpayer);
        var sales = new MemorySales();
        var clock = new Clock(now ?? Sold.AddSeconds(5));
        var sale = new RegisteredSale
        {
            Id = Guid.CreateVersion7(),
            TaxpayerId = taxpayer.Id,
            Environment = FiscalEnvironments.Playground,
            PaymentId = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            InvoiceCounter = 1,
            EicPopl = "CZ99999990",
            IdJednotky = 211,
            IdPokl = "K1",
            PoradCis = "2027-000123/1",
            DatTrzby = Sold,
            CelkTrzba = 100m,
            State = "pending",
            CreatedAt = Sold,
            UpdatedAt = Sold,
            NextAttemptAt = Sold,
        };
        sales.Rows.Add(sale);
        var outbox = new RecordingOutbox();
        var unit = new CountingUnit();
        return new Fixture(new SaleSender(sales, taxpayers, transport, unit, outbox, new Ids(), clock, static () => 1.0), sales, taxpayers, outbox, unit, clock, sale);
    }

    [Fact]
    [Trait("requirement", "T6")]
    public async Task A_due_sale_is_sent_and_an_acknowledgement_is_stored_with_its_event()
    {
        var transport = new ScriptedTransport(Ack());
        var f = Create(transport);

        Assert.Equal([f.Sale.Id], await f.Sender.DueAsync(10, CancellationToken.None));
        Assert.Equal(SendResult.Attempted, await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None));

        Assert.Equal(("acknowledged", "ABC-123", 1, false, "2"), (f.Sale.State, f.Sale.Pok, f.Sale.Attempts, f.Sale.Late, f.Sale.Warnings));
        Assert.Null(f.Sale.ClaimExpiresAt);
        var published = Assert.Single(f.Outbox.Published);
        Assert.Equal(FiscalCzEvents.SaleAcknowledged, published.Type);
        var data = Assert.IsType<SaleAcknowledgedEventData>(published.Data);
        Assert.Equal(("2027-000123/1", "ABC-123", FiscalEnvironments.Playground), (data.Sale.PoradCis, data.Pok, data.Environment));
        Assert.Empty(await f.Sender.DueAsync(10, CancellationToken.None));
        Assert.Equal(2, f.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "O4")]
    public async Task Every_attempt_stores_what_was_sent_and_what_came_back()
    {
        var f = Create(new ScriptedTransport(Transient(), Ack()));
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);
        f.Clock.Now = f.Sale.NextAttemptAt;
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);

        Assert.Equal([1, 2], f.Sales.Attempts.Select(static a => a.Number));
        Assert.All(f.Sales.Attempts, static a => Assert.Equal(("<answer/>", "tx-1"), (a.Answer, a.TransactionId)));
        Assert.All(f.Sales.Attempts, static a => Assert.Contains(a.UuidZpravy, a.SignedRequest, StringComparison.Ordinal));
        Assert.Equal(["Transient", "Acknowledged"], f.Sales.Attempts.Select(static a => a.Outcome));
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task The_first_attempt_is_marked_and_every_later_one_has_a_new_uuid()
    {
        var transport = new ScriptedTransport(Transient(), Transient(), Ack());
        var f = Create(transport);
        for (var i = 0; i < 3; i++)
        {
            await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);
            f.Clock.Now = f.Sale.NextAttemptAt;
        }

        Assert.Equal([true, false, false], transport.Plans.Select(static p => p.PrvniZaslani));
        Assert.Equal(3, transport.Plans.Select(static p => p.UuidZpravy).Distinct().Count());
        Assert.All(transport.Plans, static p => Assert.Empty(Eolent.FiscalCz.Message.LocalChecks.Uuid(p.UuidZpravy)));
    }

    [Fact]
    [Trait("requirement", "T2")]
    public async Task A_transient_failure_waits_30_seconds_then_2_minutes_and_publishes_nothing()
    {
        var f = Create(new ScriptedTransport(Transient(), Transient()));
        var start = f.Clock.Now;
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);
        Assert.Equal(("retryWait", start.AddSeconds(30)), (f.Sale.State, f.Sale.NextAttemptAt));
        Assert.Equal(SendResult.NotDue, await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None));

        f.Clock.Now = f.Sale.NextAttemptAt;
        var again = f.Clock.Now;
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);
        Assert.Equal(again.AddMinutes(2), f.Sale.NextAttemptAt);
        Assert.Empty(f.Outbox.Published);
    }

    [Fact]
    [Trait("requirement", "T3")]
    public async Task A_final_error_rejects_the_sale_for_good_and_a_local_rejection_says_so()
    {
        var f = Create(new ScriptedTransport(Final(4)));
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);

        Assert.Equal(("rejected", 4), (f.Sale.State, f.Sale.LastErrorCode));
        var data = Assert.IsType<SaleRejectedEventData>(Assert.Single(f.Outbox.Published).Data);
        Assert.Equal((4, false), (data.ErrorCode, data.LocalCheck));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        Assert.Empty(await f.Sender.DueAsync(10, CancellationToken.None));

        var local = Create(new ScriptedTransport(Final(code: 0, local: true)));
        await local.Sender.SendOneAsync(local.Sale.Id, CancellationToken.None);
        Assert.True(Assert.IsType<SaleRejectedEventData>(Assert.Single(local.Outbox.Published).Data).LocalCheck);
        Assert.Equal("mask: bad value", local.Sale.LastErrorText);
        Assert.Equal("localCheck", local.Sales.Attempts[0].Outcome);
    }

    [Fact]
    [Trait("requirement", "T9")]
    public async Task A_playground_acknowledgement_is_marked_as_playground()
    {
        var f = Create(new ScriptedTransport(Ack(playground: true)));
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);

        Assert.True(f.Sale.Playground);
        Assert.True(Assert.IsType<SaleAcknowledgedEventData>(Assert.Single(f.Outbox.Published).Data).Playground);
    }

    [Fact]
    [Trait("requirement", "T10")]
    public async Task An_acknowledgement_after_48_hours_is_late()
    {
        var f = Create(new ScriptedTransport(Ack()), now: Sold.AddHours(49));
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);

        Assert.True(f.Sale.Late);
    }

    [Fact]
    [Trait("requirement", "T7")]
    public async Task A_sale_claimed_by_a_sender_that_crashed_is_sent_again_when_the_claim_expires()
    {
        var transport = new ScriptedTransport(Ack());
        var f = Create(transport);
        f.Sale.State = "sending";
        f.Sale.Attempts = 1;
        f.Sale.ClaimExpiresAt = f.Clock.Now.AddMinutes(2);

        Assert.Empty(await f.Sender.DueAsync(10, CancellationToken.None));
        Assert.Equal(SendResult.NotDue, await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None));

        f.Clock.Now = f.Clock.Now.AddMinutes(3);
        Assert.Equal([f.Sale.Id], await f.Sender.DueAsync(10, CancellationToken.None));
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);
        Assert.Equal(("acknowledged", 2, false), (f.Sale.State, f.Sale.Attempts, transport.Plans[0].PrvniZaslani));
    }

    [Fact]
    [Trait("requirement", "T2")]
    public async Task A_fault_of_the_transport_is_a_transient_failure_that_does_not_leak_its_details()
    {
        var f = Create(new FaultyTransport());
        await f.Sender.SendOneAsync(f.Sale.Id, CancellationToken.None);

        Assert.Equal("retryWait", f.Sale.State);
        Assert.DoesNotContain("secret", f.Sale.LastErrorText, StringComparison.Ordinal);
        Assert.Equal("InvalidOperationException", f.Sale.LastErrorText!.Split(": ")[1]);
    }

    [Fact]
    [Trait("requirement", "T10")]
    public async Task The_overdue_alert_is_published_once_at_12_hours_and_once_at_40()
    {
        var f = Create(new ScriptedTransport(), now: Sold.AddHours(11));
        Assert.Equal(0, await f.Sender.CheckOverdueAsync(10, CancellationToken.None));

        f.Clock.Now = Sold.AddHours(13);
        Assert.Equal(1, await f.Sender.CheckOverdueAsync(10, CancellationToken.None));
        Assert.Equal(0, await f.Sender.CheckOverdueAsync(10, CancellationToken.None));

        f.Clock.Now = Sold.AddHours(41);
        Assert.Equal(1, await f.Sender.CheckOverdueAsync(10, CancellationToken.None));
        Assert.Equal([12, 40], f.Outbox.Published.Select(static p => ((SaleOverdueEventData)p.Data).Hours));
        f.Clock.Now = Sold.AddHours(60);
        Assert.Equal(0, await f.Sender.CheckOverdueAsync(10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "T11")]
    public async Task A_backlog_is_sent_at_most_the_limit_per_run()
    {
        var f = Create(new ScriptedTransport());
        for (var i = 0; i < 5; i++)
        {
            f.Sales.Rows.Add(new RegisteredSale { Id = Guid.CreateVersion7(), PoradCis = $"X/{i}", DatTrzby = Sold, State = "pending", NextAttemptAt = Sold.AddSeconds(i) });
        }

        Assert.Equal(3, (await f.Sender.DueAsync(3, CancellationToken.None)).Count);
    }
}
