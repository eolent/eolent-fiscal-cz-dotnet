namespace Eolent.FiscalCz.Contracts;

/// <summary>The events the module publishes (PRD section 7). They carry ids and codes, never a certificate, a password, a name or a signature.</summary>
public static class FiscalCzEvents
{
    /// <summary>A sale was acknowledged by the authority.</summary>
    public const string SaleAcknowledged = "fiscal-cz.sale.acknowledged";

    /// <summary>A sale was rejected, by a local check or by the authority.</summary>
    public const string SaleRejected = "fiscal-cz.sale.rejected";

    /// <summary>A sale is not acknowledged 12 or 40 hours after its time.</summary>
    public const string SaleOverdue = "fiscal-cz.sale.overdue";

    /// <summary>A taxpayer's certificate expires in 30 or 7 days.</summary>
    public const string CertificateExpiring = "fiscal-cz.certificate.expiring";
}

/// <summary>The data of <c>fiscal-cz.sale.acknowledged</c>.</summary>
/// <param name="SaleId">The sale.</param>
/// <param name="PaymentId">The payment record it came from, when it did.</param>
/// <param name="InvoiceId">The invoice, when there is one.</param>
/// <param name="Pok">The acknowledgement code.</param>
/// <param name="Late">Acknowledged more than 48 hours after the time of the sale.</param>
/// <param name="Playground">Acknowledged by the playground: not a valid code.</param>
public sealed record SaleAcknowledgedEventData(Guid SaleId, Guid? PaymentId, Guid? InvoiceId, string Pok, bool Late, bool Playground);

/// <summary>The data of <c>fiscal-cz.sale.rejected</c>.</summary>
/// <param name="SaleId">The sale.</param>
/// <param name="PaymentId">The payment record it came from, when it did.</param>
/// <param name="InvoiceId">The invoice, when there is one.</param>
/// <param name="ErrorCode">The authority's error code, when it gave one.</param>
/// <param name="Reason">The reason in a word: <c>authority</c>, <c>localCheck</c>, <c>wrongAddress</c> or the reason of the rules.</param>
public sealed record SaleRejectedEventData(Guid SaleId, Guid? PaymentId, Guid? InvoiceId, int? ErrorCode, string Reason);

/// <summary>The data of <c>fiscal-cz.sale.overdue</c>.</summary>
/// <param name="SaleId">The sale.</param>
/// <param name="Hours">12 or 40.</param>
public sealed record SaleOverdueEventData(Guid SaleId, int Hours);

/// <summary>The data of <c>fiscal-cz.certificate.expiring</c>.</summary>
/// <param name="TaxpayerId">The taxpayer.</param>
/// <param name="Environment">The environment of the certificate.</param>
/// <param name="ExpiresAt">When it expires.</param>
/// <param name="Days">30 or 7.</param>
public sealed record CertificateExpiringEventData(Guid TaxpayerId, string Environment, DateTimeOffset ExpiresAt, int Days);
