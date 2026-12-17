namespace Eolent.FiscalCz.Sales;

/// <summary>A sale that reconciliation creates.</summary>
/// <param name="Record">The payment record it comes from.</param>
/// <param name="Sale">The sale's six values.</param>
public sealed record CreatedSale(PaymentRecord Record, Message.SaleValues Sale);

/// <summary>Reconciliation (PRD I2): the records the Payments API lists for a window are applied as if they were events, and the sales that are missing are created. An original is handled before the refunds and reversals that point at it, also when it is before the window. A record that already has a sale creates nothing (O2), so it is safe beside the webhooks and when run again.</summary>
public static class Reconciliation
{
    /// <summary>Applies the listed records, oldest first. <paramref name="findOriginal"/> reads a record by id for an original that is not in the list.</summary>
    public static IReadOnlyList<CreatedSale> Reconcile(IReadOnlyList<PaymentRecord> records, IReadOnlyList<TaxpayerRef> taxpayers, IReadOnlyList<ExistingSale> existingSales, Func<Guid, PaymentRecord?> findOriginal)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(existingSales);
        ArgumentNullException.ThrowIfNull(findOriginal);
        var listed = records.ToDictionary(r => r.PaymentId);
        var sales = existingSales.ToList();
        var created = new List<CreatedSale>();
        var handled = new HashSet<Guid>();

        void Handle(PaymentRecord record)
        {
            if (!handled.Add(record.PaymentId) || sales.Any(s => s.PaymentId == record.PaymentId))
            {
                return;
            }

            if (record.OriginalPaymentId is { } originalId)
            {
                var original = listed.GetValueOrDefault(originalId) ?? findOriginal(originalId);
                if (original is not null)
                {
                    Handle(original);
                }
            }

            var derivation = SaleDerivation.Derive(record, taxpayers, sales);
            if (derivation is { Action: DerivationAction.Sale, Sale: { } sale })
            {
                sales.Add(new ExistingSale(record.PaymentId, record.InvoiceId));
                created.Add(new CreatedSale(record, sale));
            }
        }

        foreach (var record in records.OrderBy(r => r.PaidAt))
        {
            Handle(record);
        }

        return created;
    }
}
