using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Eolent.Kernel.Testing.Data.SqlServer;
using Microsoft.EntityFrameworkCore;

namespace Eolent.FiscalCz.ModuleTests;

// The data contract of the module on each tier 1 database, through the kernel's test packages: one server in Docker per run, a database per test whose schema is built from the module's model.
// Every class carries the trait Category=Database, so the build job leaves them out, and Database=<name>, which the data jobs select by.

/// <summary>The context that builds the schema of a test database from the module's model. The application owns the migrations; the tests build the schema from the model.</summary>
public sealed class SchemaContext(DbContextOptions<SchemaContext> options, IEnumerable<IModuleModel> models)
    : EolentDbContext(options, new AmbientTenantContext(), null, models);

/// <summary>One PostgreSQL server for all tests of the collection.</summary>
public sealed class PostgreSqlFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly PostgreSqlTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentPostgreSql(connectionString);
        using var context = new SchemaContext(builder.Options, [new FiscalCzModel()]);
        context.Database.EnsureCreated();
    });
}

/// <summary>One SQL Server for all tests of the collection (the Developer edition of the Microsoft image with <c>ACCEPT_EULA=Y</c>: running these tests accepts Microsoft's licence terms for that image).</summary>
public sealed class SqlServerFixture : IAsyncLifetime, IAsyncDisposable
{
    private readonly SqlServerTestServer _server = new();

    public Task InitializeAsync() => _server.StartAsync();

    public async Task DisposeAsync() => await _server.DisposeAsync();

    ValueTask IAsyncDisposable.DisposeAsync() => _server.DisposeAsync();

    public string ConnectionString(string name) => _server.Database(name, static connectionString =>
    {
        var builder = new DbContextOptionsBuilder<SchemaContext>();
        builder.UseEolentSqlServer(connectionString);
        using var context = new SchemaContext(builder.Options, [new FiscalCzModel()]);
        context.Database.EnsureCreated();
    });
}

[CollectionDefinition("postgresql")]
public sealed class PostgreSqlTestGroup : ICollectionFixture<PostgreSqlFixture>
{
}

[CollectionDefinition("sqlserver")]
public sealed class SqlServerTestGroup : ICollectionFixture<SqlServerFixture>
{
}

/// <summary>What the database enforces for the sale outbox (PRD O2, O3, F1, F6, T1) and for the tenant boundary, run on each real provider.</summary>
public abstract class FiscalCzDataContract
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid Seller = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e02");
    private static readonly DateTimeOffset At = new(2027, 1, 5, 9, 30, 12, TimeSpan.Zero);

    /// <summary>Configures the provider for the database called <paramref name="database"/>.</summary>
    protected abstract void UseProvider(DbContextOptionsBuilder builder, string database);

    private sealed class Context(DbContextOptions<Context> options) : EolentDbContext(options, new AmbientTenantContext(), null, [new FiscalCzModel()]);

    private Context Open(string database)
    {
        var builder = new DbContextOptionsBuilder<Context>();
        UseProvider(builder, database);
        return new Context(builder.Options);
    }

    private static Taxpayer NewTaxpayer(string environment = FiscalEnvironments.Playground, bool enabled = true) => new()
    {
        Id = Guid.CreateVersion7(),
        SellerId = Seller,
        EicPopl = "CZ99999990",
        Environment = environment,
        Enabled = enabled,
        EnabledMarker = enabled ? true : null,
        CreatedAt = At,
        UpdatedAt = At,
    };

    private static RegisteredSale NewSale(Guid taxpayer, Guid? payment = null, string number = "2027-000123/1", Guid? invoice = null, int? counter = 1, decimal amount = 100m, string environment = FiscalEnvironments.Playground) => new()
    {
        Id = Guid.CreateVersion7(),
        TaxpayerId = taxpayer,
        Environment = environment,
        PaymentId = payment ?? Guid.NewGuid(),
        InvoiceId = invoice,
        InvoiceCounter = counter,
        EicPopl = "CZ99999990",
        IdJednotky = 211,
        IdPokl = "K1",
        PoradCis = number,
        DatTrzby = At,
        CelkTrzba = amount,
        State = "pending",
        CreatedAt = At,
        UpdatedAt = At,
        NextAttemptAt = At,
    };

    private static async Task<Guid> SaveTaxpayerAsync(Context context)
    {
        var taxpayer = NewTaxpayer();
        context.Add(taxpayer);
        await context.SaveChangesAsync();
        return taxpayer.Id;
    }

    [Fact]
    [Trait("requirement", "O3")]
    public async Task A_sale_is_stored_and_read_back_with_two_decimals_and_its_instant()
    {
        var database = Guid.NewGuid().ToString();
        using var tenant = AmbientTenantContext.Use(TenantA);
        Guid id;
        await using (var context = Open(database))
        {
            var taxpayer = await SaveTaxpayerAsync(context);
            var sale = NewSale(taxpayer, amount: 1210.5m);
            context.Add(sale);
            await context.SaveChangesAsync();
            id = sale.Id;
        }

        await using var read = Open(database);
        var stored = await read.Set<RegisteredSale>().AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal((1210.50m, "2027-000123/1", 211, "K1"), (stored.CelkTrzba, stored.PoradCis, stored.IdJednotky, stored.IdPokl));
        Assert.Equal(At.UtcDateTime, stored.DatTrzby!.Value.UtcDateTime);
    }

    [Fact]
    [Trait("requirement", "O2")]
    public async Task A_payment_id_creates_at_most_one_sale_per_tenant()
    {
        var database = Guid.NewGuid().ToString();
        var payment = Guid.NewGuid();
        await using var context = Open(database);
        using (AmbientTenantContext.Use(TenantA))
        {
            var taxpayer = await SaveTaxpayerAsync(context);
            context.Add(NewSale(taxpayer, payment, "A/1", counter: null));
            await context.SaveChangesAsync();
            context.Add(NewSale(taxpayer, payment, "A/2", counter: null));
            await Rejects.SaveAsync(() => context.SaveChangesAsync());
        }

        // The same payment id in another tenant is another sale.
        await using var other = Open(database);
        using (AmbientTenantContext.Use(TenantB))
        {
            var taxpayer = await SaveTaxpayerAsync(other);
            other.Add(NewSale(taxpayer, payment, "A/1", counter: null));
            await other.SaveChangesAsync();
        }
    }

    [Fact]
    [Trait("requirement", "O3")]
    public async Task The_six_values_are_unique_per_tenant_and_environment_and_only_an_exact_match_is_a_duplicate()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        context.Add(NewSale(taxpayer, number: "B/1", counter: null));
        await context.SaveChangesAsync();

        // Another amount, or another environment, is another sale.
        context.Add(NewSale(taxpayer, number: "B/1", counter: null, amount: 100.01m));
        context.Add(NewSale(taxpayer, number: "B/1", counter: null, environment: FiscalEnvironments.Production));
        await context.SaveChangesAsync();

        context.Add(NewSale(taxpayer, number: "B/1", counter: null));
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    [Fact]
    [Trait("requirement", "F6")]
    public async Task Two_sales_of_an_invoice_cannot_take_the_same_counter()
    {
        var database = Guid.NewGuid().ToString();
        var invoice = Guid.NewGuid();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        context.Add(NewSale(taxpayer, number: "C/1", invoice: invoice, counter: 1));
        await context.SaveChangesAsync();

        context.Add(NewSale(taxpayer, number: "C/1", invoice: invoice, counter: 1, amount: 5m));
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    [Fact]
    [Trait("requirement", "F1")]
    public async Task A_seller_has_at_most_one_enabled_taxpayer()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        context.Add(NewTaxpayer(FiscalEnvironments.Playground, enabled: true));
        context.Add(NewTaxpayer(FiscalEnvironments.Production, enabled: false));
        await context.SaveChangesAsync();

        context.Add(NewTaxpayer(FiscalEnvironments.Production, enabled: true));
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_unit_number_is_unique_per_taxpayer_and_a_point_of_sale_code_per_unit()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        var unit = new RegistrationUnit { Id = Guid.CreateVersion7(), TaxpayerId = taxpayer, IdJednotky = 211, Name = "Shop", CreatedAt = At, UpdatedAt = At };
        context.Add(unit);
        context.Add(new PointOfSale { Id = Guid.CreateVersion7(), UnitId = unit.Id, IdPokl = "K1", CreatedAt = At, UpdatedAt = At });
        await context.SaveChangesAsync();

        context.Add(new RegistrationUnit { Id = Guid.CreateVersion7(), TaxpayerId = taxpayer, IdJednotky = 211, Name = "Again", CreatedAt = At, UpdatedAt = At });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        context.Add(new PointOfSale { Id = Guid.CreateVersion7(), UnitId = unit.Id, IdPokl = "K1", CreatedAt = At, UpdatedAt = At });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();

        context.Add(new RegistrationUnit { Id = Guid.CreateVersion7(), TaxpayerId = taxpayer, IdJednotky = 0, Name = "Zero", CreatedAt = At, UpdatedAt = At });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task The_protected_certificate_is_stored_whole_and_the_expiry_query_finds_enabled_taxpayers_only()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var soon = NewTaxpayer();
        soon.CertificateProtected = new string('x', 6000);
        soon.CertificatePasswordProtected = "protected-password";
        soon.CertificateNotAfter = At.AddDays(10);
        var later = NewTaxpayer(FiscalEnvironments.Production, enabled: false);
        later.CertificateNotAfter = At.AddDays(5);
        context.Add(soon);
        context.Add(later);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var found = await new EfTaxpayerStore(context).ExpiringAsync(At.AddDays(30), 10, CancellationToken.None);

        var one = Assert.Single(found);
        Assert.Equal(soon.Id, one.Id);
        Assert.Equal(6000, one.CertificateProtected!.Length);
        Assert.Empty(await new EfTaxpayerStore(context).ExpiringAsync(At.AddDays(5), 10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "A1")]
    public async Task The_list_pages_by_time_and_id_filters_by_taxpayer_and_state_and_the_key_finds_a_direct_sale()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        var sales = Enumerable.Range(0, 5).Select(i =>
        {
            var sale = NewSale(taxpayer, number: "L/" + i, counter: null);
            sale.CreatedAt = At.AddMinutes(i);
            sale.State = i == 3 ? "rejected" : "pending";
            sale.IdempotencyKey = i == 2 ? "direct-key" : null;
            return sale;
        }).ToList();
        context.AddRange(sales);
        await context.SaveChangesAsync();
        var store = new EfSaleStore(context);

        var first = await store.ListAsync(2, null, true, new SaleFilter(), CancellationToken.None);
        var second = await store.ListAsync(2, new SalePosition(first.Items[^1].CreatedAt, first.Items[^1].Id), true, new SaleFilter(), CancellationToken.None);
        var last = await store.ListAsync(2, new SalePosition(second.Items[^1].CreatedAt, second.Items[^1].Id), true, new SaleFilter(), CancellationToken.None);

        Assert.Equal(["L/4", "L/3"], first.Items.Select(static s => s.PoradCis));
        Assert.True(first.HasMore);
        Assert.Equal(["L/2", "L/1"], second.Items.Select(static s => s.PoradCis));
        Assert.Equal(["L/0"], last.Items.Select(static s => s.PoradCis));
        Assert.False(last.HasMore);
        Assert.Equal(["L/3"], (await store.ListAsync(10, null, true, new SaleFilter(taxpayer, "rejected"), CancellationToken.None)).Items.Select(static s => s.PoradCis));
        Assert.Equal(2, await store.CountAsync(new SaleFilter(CreatedGte: At.AddMinutes(3)), CancellationToken.None));
        Assert.Equal(1, await store.CountAsync(new SaleFilter(CreatedGt: At.AddMinutes(3), CreatedLt: At.AddMinutes(10)), CancellationToken.None));
        Assert.Equal("L/2", (await store.FindByKeyAsync("direct-key", CancellationToken.None))!.PoradCis);
        Assert.Null(await store.FindByKeyAsync("other", CancellationToken.None));
        Assert.Equal("L/0", (await store.ReadAsync(sales[0].Id, CancellationToken.None))!.PoradCis);
        Assert.Empty(await store.AttemptsAsync(sales[0].Id, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "T1")]
    public async Task An_attempt_has_its_own_number_and_its_own_uuid()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        var sale = NewSale(taxpayer, counter: null);
        context.Add(sale);
        context.Add(new SaleAttempt { Id = Guid.CreateVersion7(), SaleId = sale.Id, Number = 1, UuidZpravy = "11111111-1111-4111-8111-111111111111", PrvniZaslani = true, StartedAt = At });
        await context.SaveChangesAsync();

        context.Add(new SaleAttempt { Id = Guid.CreateVersion7(), SaleId = sale.Id, Number = 1, UuidZpravy = "22222222-2222-4222-8222-222222222222", StartedAt = At });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
        context.ChangeTracker.Clear();
        context.Add(new SaleAttempt { Id = Guid.CreateVersion7(), SaleId = sale.Id, Number = 2, UuidZpravy = "11111111-1111-4111-8111-111111111111", StartedAt = At });
        await Rejects.SaveAsync(() => context.SaveChangesAsync());
    }

    private static List<Guid> Sorted(params Guid[] ids) => [.. ids.Order()];

    [Fact]
    [Trait("requirement", "T6")]
    public async Task The_queries_of_the_sender_translate_and_find_what_is_due_and_what_is_overdue()
    {
        var database = Guid.NewGuid().ToString();
        await using var context = Open(database);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var taxpayer = await SaveTaxpayerAsync(context);
        var due = NewSale(taxpayer, number: "D/1", counter: null);
        var later = NewSale(taxpayer, number: "D/2", counter: null);
        later.NextAttemptAt = At.AddHours(1);
        var crashed = NewSale(taxpayer, number: "D/3", counter: null);
        crashed.State = "sending";
        crashed.ClaimExpiresAt = At.AddMinutes(2);
        var done = NewSale(taxpayer, number: "D/4", counter: null);
        done.State = "acknowledged";
        var alerted = NewSale(taxpayer, number: "D/5", counter: null);
        alerted.OverdueHoursPublished = "12,40";
        context.AddRange(due, later, crashed, done, alerted);
        await context.SaveChangesAsync();

        var store = new EfSaleStore(context);
        var now = At.AddMinutes(10);
        Assert.Equal(Sorted(due.Id, alerted.Id, crashed.Id), [.. (await store.DueAsync(now, 10, CancellationToken.None)).Order()]);
        Assert.DoesNotContain(crashed.Id, await store.DueAsync(At.AddMinutes(1), 10, CancellationToken.None));
        Assert.DoesNotContain(later.Id, await store.DueAsync(now, 10, CancellationToken.None));
        Assert.Empty((await store.OverdueCandidatesAsync(At.AddHours(11), 10, CancellationToken.None)));
        var overdue = await store.OverdueCandidatesAsync(At.AddHours(13), 10, CancellationToken.None);
        Assert.Equal(Sorted(due.Id, later.Id, crashed.Id), [.. overdue.Select(static s => s.Id).Order()]);
    }

    [Fact]
    public async Task A_tenant_sees_only_its_own_sales_and_a_sale_cannot_point_at_another_tenants_taxpayer()
    {
        var database = Guid.NewGuid().ToString();
        Guid taxpayerA;
        await using (var context = Open(database))
        {
            using var tenant = AmbientTenantContext.Use(TenantA);
            taxpayerA = await SaveTaxpayerAsync(context);
            context.Add(NewSale(taxpayerA, counter: null));
            await context.SaveChangesAsync();
        }

        await using var other = Open(database);
        using var asB = AmbientTenantContext.Use(TenantB);
        Assert.Empty(await other.Set<RegisteredSale>().ToListAsync());
        other.Add(NewSale(taxpayerA, counter: null));
        await Rejects.SaveAsync(() => other.SaveChangesAsync());
    }
}

/// <summary>A save that the database refuses: a check or a key violation is a <see cref="DbUpdateException"/>, a unique index is the typed <see cref="UniqueViolationException"/>.</summary>
public static class Rejects
{
    public static async Task<Exception> SaveAsync(Func<Task> save)
    {
        ArgumentNullException.ThrowIfNull(save);
        var error = await Assert.ThrowsAnyAsync<Exception>(save);
        Assert.True(error is DbUpdateException or UniqueViolationException, $"expected a refused save, got {error.GetType().Name}: {error.Message}");
        return error;
    }
}

/// <summary>The data contract on a real PostgreSQL.</summary>
[Collection("postgresql")]
[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
public sealed class PostgreSqlFiscalCzTests(PostgreSqlFixture fixture) : FiscalCzDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentPostgreSql(fixture.ConnectionString(database));
}

/// <summary>The data contract on a real SQL Server.</summary>
[Collection("sqlserver")]
[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
public sealed class SqlServerFiscalCzTests(SqlServerFixture fixture) : FiscalCzDataContract
{
    protected override void UseProvider(DbContextOptionsBuilder builder, string database) => builder.UseEolentSqlServer(fixture.ConnectionString(database));
}
