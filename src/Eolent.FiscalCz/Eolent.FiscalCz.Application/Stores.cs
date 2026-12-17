using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Sales;

namespace Eolent.FiscalCz.Application;

/// <summary>The taxpayers of the current tenant.</summary>
public interface ITaxpayerStore
{
    /// <summary>The enabled taxpayers: the sale rules read them (F1).</summary>
    Task<IReadOnlyList<Taxpayer>> EnabledAsync(CancellationToken cancellationToken);

    /// <summary>One taxpayer.</summary>
    Task<Taxpayer?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Adds a taxpayer.</summary>
    void Add(Taxpayer taxpayer);
}

/// <summary>The sales of the current tenant.</summary>
public interface ISaleStore
{
    /// <summary>The sale made from a payment record, if there is one (O2).</summary>
    Task<RegisteredSale?> FindByPaymentAsync(Guid paymentId, CancellationToken cancellationToken);

    /// <summary>The sales that decide F3 and F6 for a record: the sale of its original and the sales of its invoice. Only sales that have their six values count.</summary>
    Task<IReadOnlyList<ExistingSale>> ExistingForAsync(Guid? originalPaymentId, Guid? invoiceId, CancellationToken cancellationToken);

    /// <summary>One sale.</summary>
    Task<RegisteredSale?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Adds a sale.</summary>
    void Add(RegisteredSale sale);

    /// <summary>Adds an attempt.</summary>
    void Add(SaleAttempt attempt);
}
