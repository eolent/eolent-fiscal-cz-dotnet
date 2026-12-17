using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.FiscalCz.Domain;

/// <summary>Where a sale came from.</summary>
public static class SaleSources
{
    /// <summary>A payment record of the Payments add-on (an event, or the reconciliation).</summary>
    public const string Payment = "payment";

    /// <summary>A direct call of a cash register (A3).</summary>
    public const string Api = "api";
}

/// <summary>The states of a sale in its text form (<c>pending</c>, <c>sending</c>, <c>retryWait</c>, <c>acknowledged</c>, <c>rejected</c>), as the Core's <c>SaleState</c> names them.</summary>
public static class SaleStateNames
{
    /// <summary>The text of a state.</summary>
    public static string Of(Eolent.FiscalCz.Outbox.SaleState state) => state switch
    {
        Eolent.FiscalCz.Outbox.SaleState.Pending => "pending",
        Eolent.FiscalCz.Outbox.SaleState.Sending => "sending",
        Eolent.FiscalCz.Outbox.SaleState.RetryWait => "retryWait",
        Eolent.FiscalCz.Outbox.SaleState.Acknowledged => "acknowledged",
        Eolent.FiscalCz.Outbox.SaleState.Rejected => "rejected",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>The state of a text.</summary>
    public static Eolent.FiscalCz.Outbox.SaleState Parse(string text) => text switch
    {
        "pending" => Eolent.FiscalCz.Outbox.SaleState.Pending,
        "sending" => Eolent.FiscalCz.Outbox.SaleState.Sending,
        "retryWait" => Eolent.FiscalCz.Outbox.SaleState.RetryWait,
        "acknowledged" => Eolent.FiscalCz.Outbox.SaleState.Acknowledged,
        "rejected" => Eolent.FiscalCz.Outbox.SaleState.Rejected,
        _ => throw new ArgumentOutOfRangeException(nameof(text)),
    };
}

/// <summary>One entry of the sale outbox (PRD O1 to O4): a payment, a refund or a reversal that is reported, with the six values that identify it to the authority and its state. One row per sale on the authority's side.</summary>
public sealed class RegisteredSale : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The taxpayer the sale is registered for.</summary>
    public Guid TaxpayerId { get; set; }

    /// <summary>The environment, copied from the taxpayer when the sale is stored: the six values are unique per tenant and environment (O3).</summary>
    public string Environment { get; set; } = FiscalEnvironments.Playground;

    /// <summary><see cref="SaleSources.Payment"/> or <see cref="SaleSources.Api"/>.</summary>
    public string Source { get; set; } = SaleSources.Payment;

    /// <summary>The payment record the sale comes from: unique per tenant (O2).</summary>
    public Guid? PaymentId { get; set; }

    /// <summary>The <c>Idempotency-Key</c> of a direct call (A3); unique per tenant.</summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>A hash of the body of the direct call, to tell a repeat from another body.</summary>
    public string? RequestHash { get; set; }

    /// <summary>The invoice of the payment, when it has one.</summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>The <c>n</c> of F6: the place of the sale among those of its invoice, unique per invoice.</summary>
    public int? InvoiceCounter { get; set; }

    /// <summary><c>eic_popl</c>; null for a record rejected before its six values were known.</summary>
    public string? EicPopl { get; set; }

    /// <summary><c>id_jednotky</c>.</summary>
    public int? IdJednotky { get; set; }

    /// <summary><c>id_pokl</c>.</summary>
    public string? IdPokl { get; set; }

    /// <summary><c>porad_cis</c>.</summary>
    public string? PoradCis { get; set; }

    /// <summary><c>dat_trzby</c> as a UTC instant (the databases keep no offset); the message writes it in Europe/Prague with its offset (F4), which <c>SaleDerivation.SoldAt</c> recomputes.</summary>
    public DateTimeOffset? DatTrzby { get; set; }

    /// <summary><c>celk_trzba</c>, two decimals.</summary>
    public decimal? CelkTrzba { get; set; }

    /// <summary>The state, in the text of <see cref="SaleStateNames"/>.</summary>
    public string State { get; set; } = "pending";

    /// <summary>Why the rules of F1 to F7 rejected the record (no six values), when they did.</summary>
    public string? RejectionReason { get; set; }

    /// <summary>The attempts started, and so the number of the next one is this plus one.</summary>
    public int Attempts { get; set; }

    /// <summary>The failures in a row, which set the wait before the next attempt (T2).</summary>
    public int Failures { get; set; }

    /// <summary>When the sale is due.</summary>
    public DateTimeOffset NextAttemptAt { get; set; }

    /// <summary>Until when a sender holds the claim (T7).</summary>
    public DateTimeOffset? ClaimExpiresAt { get; set; }

    /// <summary>The hours of the overdue events already published, comma separated (T10).</summary>
    public string? OverdueHoursPublished { get; set; }

    /// <summary>The POK of an acknowledgement.</summary>
    public string? Pok { get; set; }

    /// <summary>Acknowledged later than 48 hours after the time of the sale (T10).</summary>
    public bool Late { get; set; }

    /// <summary>The acknowledgement came from the authority's playground and is never a valid code (T9).</summary>
    public bool Playground { get; set; }

    /// <summary>The warning codes 1 to 7 of the answer, comma separated.</summary>
    public string? Warnings { get; set; }

    /// <summary>The last error code of the authority, or null.</summary>
    public int? LastErrorCode { get; set; }

    /// <summary>The last error text, or the local check or transport problem.</summary>
    public string? LastErrorText { get; set; }

    /// <summary>The <c>X-Global-Transaction-Id</c> of the last call, which the authority's support asks for.</summary>
    public string? LastTransactionId { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token the data layer sets.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping kept out of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One attempt of a sale (O4): what was sent, signed, and what came back. Never changed after it is written, except that the answer is added.</summary>
public sealed class SaleAttempt : ITenantScoped
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The sale.</summary>
    public Guid SaleId { get; set; }

    /// <summary>1 for the first attempt.</summary>
    public int Number { get; set; }

    /// <summary>The <c>uuid_zpravy</c> of the attempt: a new one every time (T1).</summary>
    public string UuidZpravy { get; set; } = string.Empty;

    /// <summary>Whether the attempt carried <c>prvni_zaslani</c> true (the first one only).</summary>
    public bool PrvniZaslani { get; set; }

    /// <summary>When the attempt started.</summary>
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>The signed request, as sent. Holds no secret: the signature is public, the key never leaves the signer.</summary>
    public string? SignedRequest { get; set; }

    /// <summary>The answer as received, when there was one.</summary>
    public string? Answer { get; set; }

    /// <summary>The outcome kind of the classifier, or <c>localCheck</c> or <c>noAnswer</c>.</summary>
    public string? Outcome { get; set; }

    /// <summary>The authority's error code, when it answered with one.</summary>
    public int? ErrorCode { get; set; }

    /// <summary>The <c>X-Global-Transaction-Id</c> of the call.</summary>
    public string? TransactionId { get; set; }
}
