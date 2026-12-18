using System.Globalization;
using Eolent.FiscalCz.Client;
using Eolent.FiscalCz.Contracts;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.Application;

/// <summary>Sends one attempt of a sale: builds the message from the stored values, signs it with the taxpayer's certificate, calls the authority and classifies the answer. It never decides what the answer means for the sale: the outbox rules do.</summary>
public interface ISaleTransport
{
    /// <summary>Sends the attempt. A local check that fails makes no call (T5), and no call that fails throws: a failure is an outcome.</summary>
    Task<AttemptResult> SendAsync(RegisteredSale sale, Taxpayer taxpayer, AttemptPlan plan, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>What <see cref="SaleSender.SendOneAsync"/> did.</summary>
public enum SendResult
{
    /// <summary>The sale is not due, or another sender has it: nothing was done.</summary>
    NotDue = 0,

    /// <summary>An attempt was made and its result stored.</summary>
    Attempted,
}

/// <summary>Sends the sales that are due and tells when they are overdue (PRD T1 to T11, O1, O4). The calls to the authority are made from here, from a job, from a stored sale, never in an HTTP handler (ADR 0030); the sale is claimed and saved before the call and settled after it, so the call is in no transaction.</summary>
public sealed class SaleSender
{
    /// <summary>How long a sender holds a claim; a sender that crashed is replaced when it expires (T7). It is longer than any response-time limit.</summary>
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(2);

    private readonly ISaleStore _sales;
    private readonly ITaxpayerStore _taxpayers;
    private readonly ISaleTransport _transport;
    private readonly IUnitOfWork _unit;
    private readonly IOutbox _outbox;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly Func<double> _jitter;

    /// <summary>Creates the sender. <paramref name="jitter"/> gives the factor that spreads a retry (0.8 to 1.2 by default, T2).</summary>
    public SaleSender(ISaleStore sales, ITaxpayerStore taxpayers, ISaleTransport transport, IUnitOfWork unit, IOutbox outbox, IIdGenerator ids, TimeProvider time, Func<double>? jitter = null)
    {
        ArgumentNullException.ThrowIfNull(sales);
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _sales = sales;
        _taxpayers = taxpayers;
        _transport = transport;
        _unit = unit;
        _outbox = outbox;
        _ids = ids;
        _time = time;
        _jitter = jitter ?? (static () => 1.0 + ((Random.Shared.NextDouble() * 2 - 1) * SaleOutbox.JitterBand));
    }

    /// <summary>The ids of the sales that can be sent now (T6).</summary>
    public Task<IReadOnlyList<Guid>> DueAsync(int limit, CancellationToken cancellationToken) => _sales.DueAsync(_time.GetUtcNow(), limit, cancellationToken);

    /// <summary>Sends one due sale: claims it, calls the authority, settles the sale. When two senders race, the one whose save of the claim fails does nothing (T7).</summary>
    public async Task<SendResult> SendOneAsync(Guid saleId, CancellationToken cancellationToken)
    {
        var sale = await _sales.GetAsync(saleId, cancellationToken).ConfigureAwait(false);
        if (sale?.DatTrzby is null)
        {
            return SendResult.NotDue;
        }

        var now = _time.GetUtcNow();
        var record = SaleOutbox.ExpireClaim(ToRecord(sale), now);
        if (!SaleOutbox.IsDue(record, now))
        {
            return SendResult.NotDue;
        }

        var taxpayer = await _taxpayers.GetAsync(sale.TaxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SendResult.NotDue;
        }

        var (claimed, plan) = SaleOutbox.Claim(record, now, ClaimTtl, Guid.NewGuid().ToString()); // a version 4 uuid: the authority's schema rejects the version 7 of the id generator (answer code 3)
        Apply(sale, claimed);
        var attempt = new SaleAttempt { Id = _ids.NewId(), SaleId = sale.Id, Number = claimed.Attempts, UuidZpravy = plan.UuidZpravy, PrvniZaslani = plan.PrvniZaslani, StartedAt = now };
        _sales.Add(attempt);
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ConcurrencyConflictException or UniqueViolationException)
        {
            // Another sender claimed it first.
            return SendResult.NotDue;
        }

        AttemptResult result;
        try
        {
            result = await _transport.SendAsync(sale, taxpayer, plan, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A fault of the transport is no answer: a transient failure, so the sale is tried again (T2). The text names the kind of fault, never its details.
            result = new AttemptResult(new AnswerOutcome(AnswerOutcomeKind.Transient, null, false, false, null, []), null, null, [new LocalCheckProblem("transport", e.GetType().Name)]);
        }

        var settledAt = _time.GetUtcNow();
        var (settled, events) = SaleOutbox.Complete(claimed, result.Outcome, settledAt, _jitter());
        Apply(sale, settled);
        Record(sale, attempt, result);
        foreach (var e in events)
        {
            Publish(sale, e, result);
        }

        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return SendResult.Attempted;
    }

    /// <summary>Publishes <c>fiscal-cz.sale.overdue</c> for the sales that are 12 and 40 hours old without an acknowledgement, once each (T10).</summary>
    public async Task<int> CheckOverdueAsync(int limit, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var published = 0;
        foreach (var sale in await _sales.OverdueCandidatesAsync(now, limit, cancellationToken).ConfigureAwait(false))
        {
            var (updated, events) = SaleOutbox.CheckOverdue(ToRecord(sale), now);
            if (events.Count == 0)
            {
                continue;
            }

            Apply(sale, updated);
            foreach (var e in events)
            {
                _outbox.Publish(FiscalCzEvents.SaleOverdue, new SaleOverdueEventData(sale.Id, sale.TaxpayerId, sale.DatTrzby!.Value, e.OverdueHours!.Value), sale.Id.ToString());
                published++;
            }
        }

        if (published > 0)
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return published;
    }

    /// <summary>A sale as the Core's outbox rules see it.</summary>
    public static SaleRecord ToRecord(RegisteredSale sale)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return new SaleRecord(
            sale.Id.ToString(),
            SaleStateNames.Parse(sale.State),
            sale.DatTrzby ?? sale.CreatedAt,
            sale.Attempts,
            sale.Failures,
            sale.NextAttemptAt,
            sale.ClaimExpiresAt,
            Numbers(sale.OverdueHoursPublished),
            sale.Pok,
            sale.Late,
            sale.Playground,
            Numbers(sale.Warnings));
    }

    /// <summary>Writes what the rules decided back to the row.</summary>
    public static void Apply(RegisteredSale sale, SaleRecord record)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(record);
        sale.State = SaleStateNames.Of(record.State);
        sale.Attempts = record.Attempts;
        sale.Failures = record.Failures;
        sale.NextAttemptAt = record.NextAttemptAt;
        sale.ClaimExpiresAt = record.ClaimExpiresAt;
        sale.OverdueHoursPublished = Text(record.OverdueHoursPublished);
        sale.Pok = record.Pok;
        sale.Late = record.Late;
        sale.Playground = record.Playground;
        sale.Warnings = Text(record.Warnings);
    }

    private static List<int> Numbers(string? text) => string.IsNullOrEmpty(text) ? [] : [.. text.Split(',').Select(static n => int.Parse(n, CultureInfo.InvariantCulture))];

    private static string? Text(IReadOnlyList<int>? numbers) => numbers is null or { Count: 0 } ? null : string.Join(',', numbers.Select(static n => n.ToString(CultureInfo.InvariantCulture)));

    // O4: the signed request and the answer of the attempt, and the codes the person looks for.
    private static void Record(RegisteredSale sale, SaleAttempt attempt, AttemptResult result)
    {
        attempt.SignedRequest = result.Request?.Envelope;
        attempt.Answer = result.Call?.Body;
        attempt.Outcome = result.Outcome.LocalCheck ? "localCheck" : result.Outcome.Kind.ToString();
        attempt.ErrorCode = result.Outcome.ErrorCode;
        attempt.TransactionId = result.Call?.GlobalTransactionId;
        sale.LastErrorCode = result.Outcome.Kind == AnswerOutcomeKind.Acknowledged ? null : result.Outcome.ErrorCode;
        sale.LastErrorText = result.Outcome.Kind == AnswerOutcomeKind.Acknowledged ? null : Truncate(string.Join("; ", result.LocalProblems.Select(static p => $"{p.Code}: {p.Message}")));
        sale.LastTransactionId = result.Call?.GlobalTransactionId ?? sale.LastTransactionId;
    }

    private static string? Truncate(string text) => text.Length == 0 ? null : text.Length <= 2000 ? text : text[..2000];

    private void Publish(RegisteredSale sale, SaleEvent saleEvent, AttemptResult result)
    {
        var subject = sale.Id.ToString();
        switch (saleEvent.Type)
        {
            case SaleEvent.Acknowledged:
                _outbox.Publish(
                    FiscalCzEvents.SaleAcknowledged,
                    new SaleAcknowledgedEventData(sale.Id, sale.TaxpayerId, sale.Environment, Identity(sale), sale.PaymentId, sale.InvoiceId, sale.Pok, sale.Late, sale.Playground),
                    subject);
                break;
            case SaleEvent.Rejected:
                _outbox.Publish(
                    FiscalCzEvents.SaleRejected,
                    new SaleRejectedEventData(sale.Id, sale.TaxpayerId, sale.Environment, sale.PaymentId, sale.InvoiceId, saleEvent.ErrorCode, sale.LastErrorText, saleEvent.LocalCheck, saleEvent.WrongAddress),
                    subject);
                break;
            default:
                throw new InvalidOperationException($"The sender does not publish {saleEvent.Type}.");
        }
    }

    private static SaleIdentity Identity(RegisteredSale sale) => new(sale.EicPopl!, sale.IdJednotky!.Value, sale.IdPokl!, sale.PoradCis!, sale.DatTrzby!.Value, sale.CelkTrzba!.Value);
}
