using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Eolent.FiscalCz.Infrastructure;

/// <summary>The tables of the module (hub ERD of fiscal-cz). The application's migrations create them from the combined model (modules ship no migrations).</summary>
public sealed class FiscalCzModel : IModuleModel
{
    /// <inheritdoc />
    public void Configure(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<Taxpayer>(taxpayer =>
        {
            taxpayer.ToTable("fiscalcz_taxpayer");
            taxpayer.HasKey(static t => t.Id);
            taxpayer.Property(static t => t.Id).ValueGeneratedNever();
            taxpayer.Property(static t => t.EicPopl).HasMaxLength(20).IsRequired();
            taxpayer.Property(static t => t.Environment).HasMaxLength(20).IsRequired();
            taxpayer.Property(static t => t.AuthorisingEic).HasMaxLength(20);
            taxpayer.Property(static t => t.DefaultUnit).HasMaxLength(9);
            taxpayer.Property(static t => t.DefaultPointOfSale).HasMaxLength(20);

            // C3: the protected text of a PKCS#12 file is longer than a text column of the usual size.
            taxpayer.Property(static t => t.CertificateProtected);
            taxpayer.Property(static t => t.CertificatePasswordProtected).HasMaxLength(2000);
            taxpayer.HasIndex(static t => new { t.TenantId, t.CertificateNotAfter });
            taxpayer.HasAlternateKey(static t => new { t.TenantId, t.Id });
            taxpayer.HasIndex(static t => new { t.TenantId, t.SellerId, t.Environment }).IsUnique().HasDatabaseName("ux_fiscalcz_taxpayer_seller_environment");

            // F1: at most one enabled taxpayer per seller, so a payment never has two to choose from.
            taxpayer.HasIndex(static t => new { t.TenantId, t.SellerId, t.EnabledMarker }).IsUnique().HasDatabaseName("ux_fiscalcz_taxpayer_enabled");
            taxpayer.ToTable(static table => table.HasCheckConstraint("ck_fiscalcz_taxpayer_environment", "\"Environment\" IN ('playground', 'production')"));
        });

        modelBuilder.Entity<RegistrationUnit>(unit =>
        {
            unit.ToTable("fiscalcz_unit");
            unit.HasKey(static u => u.Id);
            unit.Property(static u => u.Id).ValueGeneratedNever();
            unit.Property(static u => u.Name).HasMaxLength(200).IsRequired();
            unit.HasAlternateKey(static u => new { u.TenantId, u.Id });
            unit.HasOne<Taxpayer>().WithMany().HasForeignKey(static u => new { u.TenantId, u.TaxpayerId }).HasPrincipalKey(static t => new { t.TenantId, t.Id }).OnDelete(DeleteBehavior.NoAction);
            unit.HasIndex(static u => new { u.TenantId, u.TaxpayerId, u.IdJednotky }).IsUnique().HasDatabaseName("ux_fiscalcz_unit_number");
            unit.ToTable(static table => table.HasCheckConstraint("ck_fiscalcz_unit_number", "\"IdJednotky\" BETWEEN 1 AND 999999999"));
        });

        modelBuilder.Entity<PointOfSale>(point =>
        {
            point.ToTable("fiscalcz_point_of_sale");
            point.HasKey(static p => p.Id);
            point.Property(static p => p.Id).ValueGeneratedNever();
            point.Property(static p => p.IdPokl).HasMaxLength(20).IsRequired();
            point.Property(static p => p.Name).HasMaxLength(200);
            point.HasOne<RegistrationUnit>().WithMany().HasForeignKey(static p => new { p.TenantId, p.UnitId }).HasPrincipalKey(static u => new { u.TenantId, u.Id }).OnDelete(DeleteBehavior.NoAction);
            point.HasIndex(static p => new { p.TenantId, p.UnitId, p.IdPokl }).IsUnique().HasDatabaseName("ux_fiscalcz_point_of_sale_code");
        });

        modelBuilder.Entity<RegisteredSale>(sale =>
        {
            sale.ToTable("fiscalcz_sale");
            sale.HasKey(static s => s.Id);
            sale.Property(static s => s.Id).ValueGeneratedNever();
            sale.Property(static s => s.Environment).HasMaxLength(20).IsRequired();
            sale.Property(static s => s.Source).HasMaxLength(20).IsRequired();
            sale.Property(static s => s.IdempotencyKey).HasMaxLength(255);
            sale.Property(static s => s.RequestHash).HasMaxLength(64);
            sale.Property(static s => s.EicPopl).HasMaxLength(20);
            sale.Property(static s => s.IdPokl).HasMaxLength(PoradCis.MaxLength);
            sale.Property(static s => s.PoradCis).HasMaxLength(PoradCis.MaxLength);
            sale.Property(static s => s.CelkTrzba).HasPrecision(11, 2);
            sale.Property(static s => s.State).HasMaxLength(20).IsRequired();
            sale.Property(static s => s.RejectionReason).HasMaxLength(100);
            sale.Property(static s => s.OverdueHoursPublished).HasMaxLength(20);
            sale.Property(static s => s.Pok).HasMaxLength(100);
            sale.Property(static s => s.Warnings).HasMaxLength(50);
            sale.Property(static s => s.LastErrorText).HasMaxLength(2000);
            sale.Property(static s => s.LastTransactionId).HasMaxLength(255);
            sale.HasAlternateKey(static s => new { s.TenantId, s.Id });
            sale.HasOne<Taxpayer>().WithMany().HasForeignKey(static s => new { s.TenantId, s.TaxpayerId }).HasPrincipalKey(static t => new { t.TenantId, t.Id }).OnDelete(DeleteBehavior.NoAction);

            // O2: a payment record creates at most one sale; a direct call is idempotent by its key (A3).
            sale.HasIndex(static s => new { s.TenantId, s.PaymentId }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_payment");
            sale.HasIndex(static s => new { s.TenantId, s.IdempotencyKey }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_idempotency");

            // O3: the six values that identify a sale to the authority are unique per tenant and environment. A row rejected before it had them holds nulls and is outside the rule.
            sale.HasIndex(static s => new { s.TenantId, s.Environment, s.EicPopl, s.IdJednotky, s.IdPokl, s.PoradCis, s.DatTrzby, s.CelkTrzba }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_six_values");

            // F6: the counter of an invoice is unique, so two events of one invoice that read the same count cannot both be saved.
            sale.HasIndex(static s => new { s.TenantId, s.InvoiceId, s.InvoiceCounter }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_invoice_counter");

            // The sender looks for what is due; the list shows the newest first.
            sale.HasIndex(static s => new { s.TenantId, s.State, s.NextAttemptAt });
            sale.HasIndex(static s => new { s.TenantId, s.CreatedAt, s.Id });
            sale.ToTable(static table => table.HasCheckConstraint("ck_fiscalcz_sale_state", "\"State\" IN ('pending', 'sending', 'retryWait', 'acknowledged', 'rejected')"));
        });

        modelBuilder.Entity<SaleAttempt>(attempt =>
        {
            attempt.ToTable("fiscalcz_sale_attempt");
            attempt.HasKey(static a => a.Id);
            attempt.Property(static a => a.Id).ValueGeneratedNever();
            attempt.Property(static a => a.UuidZpravy).HasMaxLength(36).IsRequired();
            attempt.Property(static a => a.Outcome).HasMaxLength(30);
            attempt.Property(static a => a.TransactionId).HasMaxLength(255);
            attempt.HasOne<RegisteredSale>().WithMany().HasForeignKey(static a => new { a.TenantId, a.SaleId }).HasPrincipalKey(static s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.NoAction);

            // T1: every attempt has its own number and its own uuid.
            attempt.HasIndex(static a => new { a.TenantId, a.SaleId, a.Number }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_attempt_number");
            attempt.HasIndex(static a => new { a.TenantId, a.UuidZpravy }).IsUnique().HasDatabaseName("ux_fiscalcz_sale_attempt_uuid");
        });
    }
}

/// <summary>The taxpayers of the current tenant, read through the application's context: the tenant filter of the data layer decides what exists.</summary>
public sealed class EfTaxpayerStore : ITaxpayerStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfTaxpayerStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Taxpayer>> EnabledAsync(CancellationToken cancellationToken)
        => await _context.Set<Taxpayer>().AsNoTracking().Where(static t => t.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<Taxpayer?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<Taxpayer>().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    /// <inheritdoc />
    public void Add(Taxpayer taxpayer)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        _context.Set<Taxpayer>().Add(taxpayer);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Taxpayer>> ExpiringAsync(DateTimeOffset horizon, int limit, CancellationToken cancellationToken)
        => await _context.Set<Taxpayer>().Where(t => t.Enabled && t.CertificateNotAfter != null && t.CertificateNotAfter <= horizon)
            .OrderBy(static t => t.CertificateNotAfter).ThenBy(static t => t.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Taxpayer>> ListAsync(Guid? sellerId, CancellationToken cancellationToken)
        => await _context.Set<Taxpayer>().AsNoTracking().Where(t => sellerId == null || t.SellerId == sellerId).OrderBy(static t => t.CreatedAt).ThenBy(static t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistrationUnit>> ListUnitsAsync(Guid? taxpayerId, CancellationToken cancellationToken)
        => await _context.Set<RegistrationUnit>().AsNoTracking().Where(u => taxpayerId == null || u.TaxpayerId == taxpayerId).OrderBy(static u => u.CreatedAt).ThenBy(static u => u.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PointOfSale>> ListPointsAsync(Guid? unitId, CancellationToken cancellationToken)
        => await _context.Set<PointOfSale>().AsNoTracking().Where(p => unitId == null || p.UnitId == unitId).OrderBy(static p => p.CreatedAt).ThenBy(static p => p.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<PointOfSale?> GetPointAsync(Guid pointId, CancellationToken cancellationToken) => _context.Set<PointOfSale>().SingleOrDefaultAsync(p => p.Id == pointId, cancellationToken);

    /// <inheritdoc />
    public Task<RegistrationUnit?> FindUnitAsync(Guid taxpayerId, int idJednotky, CancellationToken cancellationToken)
        => _context.Set<RegistrationUnit>().SingleOrDefaultAsync(u => u.TaxpayerId == taxpayerId && u.IdJednotky == idJednotky, cancellationToken);

    /// <inheritdoc />
    public Task<RegistrationUnit?> GetUnitAsync(Guid unitId, CancellationToken cancellationToken)
        => _context.Set<RegistrationUnit>().SingleOrDefaultAsync(u => u.Id == unitId, cancellationToken);

    /// <inheritdoc />
    public Task<PointOfSale?> FindPointAsync(Guid unitId, string idPokl, CancellationToken cancellationToken)
        => _context.Set<PointOfSale>().SingleOrDefaultAsync(p => p.UnitId == unitId && p.IdPokl == idPokl, cancellationToken);

    /// <inheritdoc />
    public void Add(RegistrationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        _context.Set<RegistrationUnit>().Add(unit);
    }

    /// <inheritdoc />
    public void Add(PointOfSale point)
    {
        ArgumentNullException.ThrowIfNull(point);
        _context.Set<PointOfSale>().Add(point);
    }
}

/// <summary>The sales of the current tenant.</summary>
public sealed class EfSaleStore : ISaleStore
{
    private readonly EolentDbContext _context;

    /// <summary>Creates the store; it lives as long as the request.</summary>
    public EfSaleStore(EolentDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public Task<RegisteredSale?> FindByPaymentAsync(Guid paymentId, CancellationToken cancellationToken)
        => _context.Set<RegisteredSale>().AsNoTracking().SingleOrDefaultAsync(s => s.PaymentId == paymentId, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ExistingSale>> ExistingForAsync(Guid? originalPaymentId, Guid? invoiceId, CancellationToken cancellationToken)
    {
        var sales = _context.Set<RegisteredSale>().AsNoTracking().Where(static s => s.PoradCis != null && s.PaymentId != null);
        var found = await sales
            .Where(s => (originalPaymentId != null && s.PaymentId == originalPaymentId) || (invoiceId != null && s.InvoiceId == invoiceId))
            .Select(static s => new { s.PaymentId, s.InvoiceId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. found.Select(static s => new ExistingSale(s.PaymentId!.Value, s.InvoiceId))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> DueAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
        => await _context.Set<RegisteredSale>().AsNoTracking()
            .Where(s => s.PoradCis != null
                && (((s.State == "pending" || s.State == "retryWait") && s.NextAttemptAt <= now) || (s.State == "sending" && s.ClaimExpiresAt <= now)))
            .OrderBy(static s => s.NextAttemptAt).ThenBy(static s => s.Id)
            .Select(static s => s.Id).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegisteredSale>> OverdueCandidatesAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        var cutoff = now - TimeSpan.FromHours(12);
        return await _context.Set<RegisteredSale>()
            .Where(s => s.State != "acknowledged" && s.DatTrzby != null && s.DatTrzby <= cutoff && (s.OverdueHoursPublished == null || !s.OverdueHoursPublished.Contains("40")))
            .OrderBy(static s => s.DatTrzby).Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<RegisteredSale?> GetAsync(Guid id, CancellationToken cancellationToken) => _context.Set<RegisteredSale>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<RegisteredSale?> ReadAsync(Guid id, CancellationToken cancellationToken) => _context.Set<RegisteredSale>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<RegisteredSale?> FindByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
        => _context.Set<RegisteredSale>().SingleOrDefaultAsync(s => s.IdempotencyKey == idempotencyKey, cancellationToken);

    private IQueryable<RegisteredSale> Filtered(SaleFilter filter)
    {
        var query = _context.Set<RegisteredSale>().AsNoTracking();
        if (filter.TaxpayerId is { } taxpayer)
        {
            query = query.Where(s => s.TaxpayerId == taxpayer);
        }

        if (filter.State is { } state)
        {
            query = query.Where(s => s.State == state);
        }

        if (filter.CreatedGte is { } gte)
        {
            query = query.Where(s => s.CreatedAt >= gte);
        }

        if (filter.CreatedGt is { } gt)
        {
            query = query.Where(s => s.CreatedAt > gt);
        }

        if (filter.CreatedLte is { } lte)
        {
            query = query.Where(s => s.CreatedAt <= lte);
        }

        if (filter.CreatedLt is { } lt)
        {
            query = query.Where(s => s.CreatedAt < lt);
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<SalePage> ListAsync(int limit, SalePosition? after, bool descending, SaleFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var items = Filtered(filter);
        if (after is not null)
        {
            var (at, id) = (after.CreatedAt, after.Id);
            items = descending
                ? items.Where(s => s.CreatedAt < at || (s.CreatedAt == at && s.Id.CompareTo(id) < 0))
                : items.Where(s => s.CreatedAt > at || (s.CreatedAt == at && s.Id.CompareTo(id) > 0));
        }

        var ordered = descending ? items.OrderByDescending(static s => s.CreatedAt).ThenByDescending(static s => s.Id) : items.OrderBy(static s => s.CreatedAt).ThenBy(static s => s.Id);
        var rows = await ordered.Take(limit + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new SalePage(rows.Take(limit).ToList(), rows.Count > limit);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(SaleFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Filtered(filter).CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SaleAttempt>> AttemptsAsync(Guid saleId, CancellationToken cancellationToken)
        => await _context.Set<SaleAttempt>().AsNoTracking().Where(a => a.SaleId == saleId).OrderBy(static a => a.Number).ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(RegisteredSale sale)
    {
        ArgumentNullException.ThrowIfNull(sale);
        _context.Set<RegisteredSale>().Add(sale);
    }

    /// <inheritdoc />
    public void Add(SaleAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        _context.Set<SaleAttempt>().Add(attempt);
    }
}
