namespace Eolent.FiscalCz.Outbox;

/// <summary>The rules of the sale outbox (PRD T1 to T3, T7, T10), as functions of a record and the time. They keep no clock and no state: the caller stores the returned record in the same transaction as the attempt it records.</summary>
public static class SaleOutbox
{
    /// <summary>The waits after the first, second, third and later transient failures (T2). The last one repeats, without a fixed end.</summary>
    public static readonly IReadOnlyList<TimeSpan> Backoff = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    /// <summary>How far a wait may be off its nominal length, either way: the jitter band of the vectors.</summary>
    public const double JitterBand = 0.2;

    /// <summary>The overdue alerts, in hours after the time of the sale (T10).</summary>
    public static readonly IReadOnlyList<int> OverdueHours = [12, 40];

    /// <summary>An acknowledgement later than this after the time of the sale is marked late (T10).</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromHours(48);

    /// <summary>Whether a sender may claim the sale now.</summary>
    public static bool IsDue(SaleRecord sale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return sale.State is SaleState.Pending or SaleState.RetryWait && sale.NextAttemptAt <= now;
    }

    /// <summary>Claims a due sale for one attempt: a new uuid_zpravy, prvni_zaslani true only on the first attempt (T1).</summary>
    public static (SaleRecord Sale, AttemptPlan Plan) Claim(SaleRecord sale, DateTimeOffset now, TimeSpan claimTtl, string newUuid)
    {
        ArgumentNullException.ThrowIfNull(sale);
        if (!IsDue(sale, now))
        {
            throw new InvalidOperationException($"Sale {sale.Id} is not due.");
        }

        var plan = new AttemptPlan(newUuid, sale.Attempts == 0);
        return (sale with { State = SaleState.Sending, Attempts = sale.Attempts + 1, ClaimExpiresAt = now + claimTtl }, plan);
    }

    /// <summary>Records the answer of an attempt that ended at <paramref name="now"/>. <paramref name="jitter"/> is a factor in [1 - JitterBand, 1 + JitterBand] for the next wait.</summary>
    public static (SaleRecord Sale, IReadOnlyList<SaleEvent> Events) Complete(SaleRecord sale, AnswerOutcome outcome, DateTimeOffset now, double jitter = 1.0)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(outcome);
        if (sale.State != SaleState.Sending)
        {
            throw new InvalidOperationException($"Sale {sale.Id} is not being sent.");
        }

        var settled = sale with { ClaimExpiresAt = null };
        switch (outcome.Kind)
        {
            case AnswerOutcomeKind.Acknowledged:
                var late = now - sale.SoldAt > LateAfter;
                return (settled with { State = SaleState.Acknowledged, Pok = outcome.Pok, Late = late, Playground = outcome.Playground, Warnings = outcome.Warnings },
                    [new SaleEvent(SaleEvent.Acknowledged, sale.Id, Late: late)]);
            case AnswerOutcomeKind.Rejected:
                return (settled with { State = SaleState.Rejected },
                    [new SaleEvent(SaleEvent.Rejected, sale.Id, ErrorCode: outcome.ErrorCode, WrongAddress: outcome.WrongAddress, LocalCheck: outcome.LocalCheck)]);
            default:
                // Transient, and the verification outcomes, which are no answer to a sale.
                var nominal = Backoff[Math.Min(sale.Failures, Backoff.Count - 1)];
                var wait = TimeSpan.FromSeconds(Math.Round(nominal.TotalSeconds * jitter, MidpointRounding.AwayFromZero));
                return (settled with { State = SaleState.RetryWait, Failures = sale.Failures + 1, NextAttemptAt = now + wait }, []);
        }
    }

    /// <summary>A claim that ended without an answer (a sender that crashed): the sale is claimable again at once (T7).</summary>
    public static SaleRecord ExpireClaim(SaleRecord sale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return sale.State == SaleState.Sending && sale.ClaimExpiresAt <= now
            ? sale with { State = SaleState.RetryWait, NextAttemptAt = now, ClaimExpiresAt = null }
            : sale;
    }

    /// <summary>A person resends a rejected sale after a fix (A2): it keeps its six values and its attempts, so its next attempt is a repeat (T3).</summary>
    public static SaleRecord Resend(SaleRecord sale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sale);
        return sale.State == SaleState.Rejected ? sale with { State = SaleState.Pending, NextAttemptAt = now } : sale;
    }

    /// <summary>The overdue alerts that are due and not yet published, for a sale that is not acknowledged (T10): each is published once, also for a rejected sale.</summary>
    public static (SaleRecord Sale, IReadOnlyList<SaleEvent> Events) CheckOverdue(SaleRecord sale, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sale);
        if (sale.State == SaleState.Acknowledged)
        {
            return (sale, []);
        }

        var published = sale.OverdueHoursPublished ?? [];
        var due = OverdueHours.Where(h => !published.Contains(h) && now - sale.SoldAt >= TimeSpan.FromHours(h)).ToList();
        return due.Count == 0
            ? (sale, [])
            : (sale with { OverdueHoursPublished = [.. published, .. due] }, [.. due.Select(h => new SaleEvent(SaleEvent.Overdue, sale.Id, OverdueHours: h))]);
    }
}
