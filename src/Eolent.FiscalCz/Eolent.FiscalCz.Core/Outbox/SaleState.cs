namespace Eolent.FiscalCz.Outbox;

/// <summary>The states of a registered sale (PRD section 5). A sale never leaves <see cref="Acknowledged"/>.</summary>
public enum SaleState
{
    /// <summary>Stored, or resent by a person, and waiting for its attempt.</summary>
    Pending = 0,

    /// <summary>Claimed by one sender (T7).</summary>
    Sending,

    /// <summary>A transient failure: tried again when <see cref="SaleRecord.NextAttemptAt"/> is due (T2).</summary>
    RetryWait,

    /// <summary>The authority accepted the sale.</summary>
    Acknowledged,

    /// <summary>A final error or a wrong address: never retried by itself (T3).</summary>
    Rejected,
}

/// <summary>An event the outbox rules ask to publish.</summary>
/// <param name="Type">The event type, for example <c>fiscal-cz.sale.overdue</c>.</param>
/// <param name="SaleId">The sale.</param>
/// <param name="Late">For an acknowledgement: it came more than 48 hours after the sale.</param>
/// <param name="ErrorCode">For a rejection: the authority's error code.</param>
/// <param name="WrongAddress">For a rejection: the answer belonged to the other environment.</param>
/// <param name="OverdueHours">For an overdue alert: 12 or 40.</param>
/// <param name="LocalCheck">For a rejection: a local check rejected it and the authority was never asked.</param>
public sealed record SaleEvent(string Type, string SaleId, bool? Late = null, int? ErrorCode = null, bool WrongAddress = false, int? OverdueHours = null, bool LocalCheck = false)
{
    /// <summary>The event of an acknowledged sale.</summary>
    public const string Acknowledged = "fiscal-cz.sale.acknowledged";

    /// <summary>The event of a rejected sale.</summary>
    public const string Rejected = "fiscal-cz.sale.rejected";

    /// <summary>The event of a sale that is not acknowledged 12 or 40 hours after its time.</summary>
    public const string Overdue = "fiscal-cz.sale.overdue";
}

/// <summary>What the sender needs for one attempt (T1).</summary>
/// <param name="UuidZpravy">A new uuid_zpravy for this attempt.</param>
/// <param name="PrvniZaslani">True only on the first attempt of the sale.</param>
public sealed record AttemptPlan(string UuidZpravy, bool PrvniZaslani);

/// <summary>A registered sale as the outbox rules see it. The six values that identify it to the authority live beside it and never change.</summary>
/// <param name="Id">The sale's id.</param>
/// <param name="State">Where it is.</param>
/// <param name="SoldAt">The time of the sale (dat_trzby).</param>
/// <param name="Attempts">How many attempts were started.</param>
/// <param name="Failures">How many transient failures it had: it picks the next wait.</param>
/// <param name="NextAttemptAt">When it is due, in <see cref="SaleState.Pending"/> and <see cref="SaleState.RetryWait"/>.</param>
/// <param name="ClaimExpiresAt">When the claim of a sender ends, in <see cref="SaleState.Sending"/> (T7).</param>
/// <param name="OverdueHoursPublished">The overdue alerts already published (12, 40), so each is published once.</param>
/// <param name="Pok">The acknowledgement code.</param>
/// <param name="Late">Acknowledged more than 48 hours after the sale.</param>
/// <param name="Playground">Acknowledged by the playground: never a valid code.</param>
/// <param name="Warnings">The warning codes that came with the acknowledgement.</param>
public sealed record SaleRecord(
    string Id,
    SaleState State,
    DateTimeOffset SoldAt,
    int Attempts,
    int Failures,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? ClaimExpiresAt = null,
    IReadOnlyList<int>? OverdueHoursPublished = null,
    string? Pok = null,
    bool Late = false,
    bool Playground = false,
    IReadOnlyList<int>? Warnings = null)
{
    /// <summary>A sale that has just been stored and is due now.</summary>
    public static SaleRecord Stored(string id, DateTimeOffset soldAt, DateTimeOffset storedAt) => new(id, SaleState.Pending, soldAt, 0, 0, storedAt);
}
