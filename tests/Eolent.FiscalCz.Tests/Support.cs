using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Events;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.ModuleTests;

internal sealed class MemoryTaxpayers : ITaxpayerStore
{
    public List<Taxpayer> Rows { get; } = [];

    public Task<IReadOnlyList<Taxpayer>> EnabledAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Taxpayer>>([.. Rows.Where(static t => t.Enabled)]);

    public Task<Taxpayer?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(t => t.Id == id));

    public void Add(Taxpayer taxpayer) => Rows.Add(taxpayer);

    public List<RegistrationUnit> Units { get; } = [];

    public List<PointOfSale> Points { get; } = [];

    public Task<IReadOnlyList<Taxpayer>> ExpiringAsync(DateTimeOffset horizon, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Taxpayer>>([.. Rows.Where(t => t.Enabled && t.CertificateNotAfter <= horizon).OrderBy(static t => t.CertificateNotAfter).Take(limit)]);

    public Task<RegistrationUnit?> FindUnitAsync(Guid taxpayerId, int idJednotky, CancellationToken cancellationToken)
        => Task.FromResult(Units.SingleOrDefault(u => u.TaxpayerId == taxpayerId && u.IdJednotky == idJednotky));

    public Task<RegistrationUnit?> GetUnitAsync(Guid unitId, CancellationToken cancellationToken) => Task.FromResult(Units.SingleOrDefault(u => u.Id == unitId));

    public Task<PointOfSale?> FindPointAsync(Guid unitId, string idPokl, CancellationToken cancellationToken)
        => Task.FromResult(Points.SingleOrDefault(p => p.UnitId == unitId && p.IdPokl == idPokl));

    public Task<IReadOnlyList<Taxpayer>> ListAsync(Guid? sellerId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Taxpayer>>([.. Rows.Where(t => sellerId is null || t.SellerId == sellerId)]);

    public Task<IReadOnlyList<RegistrationUnit>> ListUnitsAsync(Guid? taxpayerId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RegistrationUnit>>([.. Units.Where(u => taxpayerId is null || u.TaxpayerId == taxpayerId)]);

    public Task<IReadOnlyList<PointOfSale>> ListPointsAsync(Guid? unitId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<PointOfSale>>([.. Points.Where(p => unitId is null || p.UnitId == unitId)]);

    public Task<PointOfSale?> GetPointAsync(Guid pointId, CancellationToken cancellationToken) => Task.FromResult(Points.SingleOrDefault(p => p.Id == pointId));

    public void Add(RegistrationUnit unit) => Units.Add(unit);

    public void Add(PointOfSale point) => Points.Add(point);
}

internal sealed class MemorySales : ISaleStore
{
    public List<RegisteredSale> Rows { get; } = [];

    public List<SaleAttempt> Attempts { get; } = [];

    public Task<RegisteredSale?> FindByPaymentAsync(Guid paymentId, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.PaymentId == paymentId));

    public Task<IReadOnlyList<ExistingSale>> ExistingForAsync(Guid? originalPaymentId, Guid? invoiceId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ExistingSale>>([.. Rows
            .Where(s => s.PoradCis is not null && s.PaymentId is not null && ((originalPaymentId is not null && s.PaymentId == originalPaymentId) || (invoiceId is not null && s.InvoiceId == invoiceId)))
            .Select(static s => new ExistingSale(s.PaymentId!.Value, s.InvoiceId))]);

    public Task<IReadOnlyList<Guid>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Guid>>([.. Rows
            .Where(s => s.PoradCis is not null && (((s.State is "pending" or "retryWait") && s.NextAttemptAt <= now) || (s.State == "sending" && s.ClaimExpiresAt <= now)))
            .OrderBy(static s => s.NextAttemptAt).Select(static s => s.Id).Take(limit)]);

    public Task<IReadOnlyList<RegisteredSale>> OverdueCandidatesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RegisteredSale>>([.. Rows
            .Where(s => s.State != "acknowledged" && s.DatTrzby is not null && s.DatTrzby <= now - TimeSpan.FromHours(12) && (s.OverdueHoursPublished is null || !s.OverdueHoursPublished.Contains("40", StringComparison.Ordinal)))
            .Take(limit)]);

    public Task<RegisteredSale?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.Id == id));

    public Task<RegisteredSale?> ReadAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.Id == id));

    public Task<RegisteredSale?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.IdempotencyKey == idempotencyKey));

    public Task<SalePage> ListAsync(int limit, SalePosition? after, bool descending, SaleFilter filter, CancellationToken cancellationToken)
    {
        var items = Rows.Where(s => (filter.TaxpayerId is null || s.TaxpayerId == filter.TaxpayerId) && (filter.State is null || s.State == filter.State)).ToList();
        var ordered = descending ? items.OrderByDescending(static s => s.CreatedAt).ThenByDescending(static s => s.Id) : items.OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id);
        var rows = ordered.Take(limit + 1).ToList();
        return Task.FromResult(new SalePage([.. rows.Take(limit)], rows.Count > limit));
    }

    public Task<int> CountAsync(SaleFilter filter, CancellationToken cancellationToken) => Task.FromResult(Rows.Count(s => (filter.TaxpayerId is null || s.TaxpayerId == filter.TaxpayerId) && (filter.State is null || s.State == filter.State)));

    public Task<IReadOnlyList<SaleAttempt>> AttemptsAsync(Guid saleId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<SaleAttempt>>([.. Attempts.Where(a => a.SaleId == saleId).OrderBy(static a => a.Number)]);

    public void Add(RegisteredSale sale) => Rows.Add(sale);

    public void Add(SaleAttempt attempt) => Attempts.Add(attempt);
}

internal sealed class CountingUnit : IUnitOfWork
{
    public int Commits { get; private set; }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        Commits++;
        return Task.CompletedTask;
    }
}

internal sealed class Ids : IIdGenerator
{
    public Guid NewId() => Guid.CreateVersion7();
}

internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class RecordingOutbox : IOutbox
{
    public List<(string Type, object Data, string? Subject)> Published { get; } = [];

    public IReadOnlyList<EventEnvelope> Pending => [];

    public IReadOnlyList<DeferredEvent> Deferred => [];

    public void Add(EventEnvelope envelope) => throw new NotSupportedException();

    void IOutbox.PublishAfterNumbering<TData>(string type, Func<TData> data, string? subject) => throw new NotSupportedException();

    public void Clear() => Published.Clear();

    // The tests read what was published; they never read the envelope that the real outbox returns.
    EventEnvelope IOutbox.Publish<TData>(string type, TData data, string? subject)
    {
        Published.Add((type, data!, subject));
        return null!;
    }
}
