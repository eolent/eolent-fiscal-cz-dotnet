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

    /// <summary>The taxpayers whose certificate stops being valid at or before <paramref name="horizon"/> (the expiry job, C4), soonest first.</summary>
    Task<IReadOnlyList<Taxpayer>> ExpiringAsync(DateTimeOffset horizon, int limit, CancellationToken cancellationToken);

    /// <summary>The registration unit of a taxpayer with this number, if there is one.</summary>
    Task<RegistrationUnit?> FindUnitAsync(Guid taxpayerId, int idJednotky, CancellationToken cancellationToken);

    /// <summary>One registration unit.</summary>
    Task<RegistrationUnit?> GetUnitAsync(Guid unitId, CancellationToken cancellationToken);

    /// <summary>The point of sale of a unit with this code, if there is one.</summary>
    Task<PointOfSale?> FindPointAsync(Guid unitId, string idPokl, CancellationToken cancellationToken);

    /// <summary>Adds a registration unit.</summary>
    void Add(RegistrationUnit unit);

    /// <summary>Adds a point of sale.</summary>
    void Add(PointOfSale point);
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

    /// <summary>The ids of the sales that can be sent now: due, or sent by a sender whose claim has expired (T7). Oldest first.</summary>
    Task<IReadOnlyList<Guid>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>The sales that are not acknowledged and whose time is at least 12 hours ago, and that have not had their 40-hour alert yet (T10).</summary>
    Task<IReadOnlyList<RegisteredSale>> OverdueCandidatesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);

    /// <summary>Adds a sale.</summary>
    void Add(RegisteredSale sale);

    /// <summary>Adds an attempt.</summary>
    void Add(SaleAttempt attempt);
}
