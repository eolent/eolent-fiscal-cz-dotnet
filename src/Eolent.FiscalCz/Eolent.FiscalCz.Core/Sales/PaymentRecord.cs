namespace Eolent.FiscalCz.Sales;

/// <summary>What a payment record is: the three event types of the Payments add-on.</summary>
public enum PaymentKind
{
    /// <summary>Money received (<c>payments.payment.received</c>).</summary>
    Payment = 0,

    /// <summary>Money given back (<c>payments.payment.refunded</c>): a negative amount.</summary>
    Refund,

    /// <summary>A mistaken payment cancelled (<c>payments.payment.reversed</c>): a negative amount.</summary>
    Reversal,
}

/// <summary>The data of a payment event (or of a record of the Payments listing) that the sale rules read. It is the module's own reading of the published event schemas; it references no Payments type (hub ADR 0009, ADR 0030).</summary>
/// <param name="PaymentId">The record's id: one sale at most per id (O2).</param>
/// <param name="Kind">Payment, refund or reversal.</param>
/// <param name="SellerId">The seller, which an enabled taxpayer covers.</param>
/// <param name="InvoiceId">The invoice, when there is one.</param>
/// <param name="InvoiceNumber">The invoice's document number, when there is one.</param>
/// <param name="Method">The method (recorded, never decides: the channel does).</param>
/// <param name="Channel"><c>inPerson</c>, <c>remote</c> or <c>postalCollection</c>.</param>
/// <param name="PaidAt">When the money was received, with its offset.</param>
/// <param name="Currency">The currency of the amount.</param>
/// <param name="AccountingCurrency">The seller's accounting currency.</param>
/// <param name="Amount">The amount in <paramref name="Currency"/>.</param>
/// <param name="AccountingAmount">The amount in the accounting currency.</param>
/// <param name="OriginalPaymentId">For a refund or a reversal: the record it points at.</param>
/// <param name="LocationCode">The registration unit the payment carries (F7).</param>
/// <param name="RegisterCode">The point of sale the payment carries (F7).</param>
/// <param name="ReceiptNumber">The external receipt number of a payment without an invoice (F6).</param>
public sealed record PaymentRecord(
    Guid PaymentId,
    PaymentKind Kind,
    Guid SellerId,
    Guid? InvoiceId,
    string? InvoiceNumber,
    string Method,
    string Channel,
    DateTimeOffset PaidAt,
    string Currency,
    string AccountingCurrency,
    decimal Amount,
    decimal AccountingAmount,
    Guid? OriginalPaymentId = null,
    string? LocationCode = null,
    string? RegisterCode = null,
    string? ReceiptNumber = null);

/// <summary>A taxpayer as the sale rules see it.</summary>
/// <param name="SellerId">The seller this taxpayer covers.</param>
/// <param name="Eic">The taxpayer's EIC (<c>eic_popl</c>).</param>
/// <param name="Enabled">Only an enabled taxpayer registers sales.</param>
/// <param name="DefaultUnit">The unit used when a payment carries none.</param>
/// <param name="DefaultPointOfSale">The point of sale used when a payment carries none.</param>
public sealed record TaxpayerRef(Guid SellerId, string Eic, bool Enabled, string DefaultUnit, string DefaultPointOfSale);

/// <summary>A sale the module already holds: it decides the <c>n</c> of F6 and the originals of F3.</summary>
/// <param name="PaymentId">The payment record the sale was made from.</param>
/// <param name="InvoiceId">The invoice of that record, when it had one.</param>
public sealed record ExistingSale(Guid PaymentId, Guid? InvoiceId);

/// <summary>What the rules decided for a record.</summary>
public enum DerivationAction
{
    /// <summary>A registered sale.</summary>
    Sale = 0,

    /// <summary>No sale, and not an error.</summary>
    None,

    /// <summary>Rejected, with a reason a person can act on.</summary>
    Rejected,
}

/// <summary>The decision on one record.</summary>
/// <param name="Action">Sale, none or rejected.</param>
/// <param name="Reason">Why there is none or why it is rejected: <c>noEnabledTaxpayer</c>, <c>channel</c>, <c>offset</c>, <c>originalNotRegistered</c>, <c>foreignCurrencyWithoutCzkAccounting</c>, <c>amountTooBig</c>, <c>counterOverflow</c>, <c>number</c> or <c>unit</c>.</param>
/// <param name="Sale">The six values of the sale, for a sale.</param>
/// <param name="Counter">The <c>n</c> of F6 (the place among the sales of the invoice), for a sale of an invoice.</param>
public sealed record Derivation(DerivationAction Action, string? Reason, Message.SaleValues? Sale, int? Counter = null)
{
    internal static Derivation None(string reason) => new(DerivationAction.None, reason, null);

    internal static Derivation Rejected(string reason) => new(DerivationAction.Rejected, reason, null);
}
