using System.Text.Json;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>The intake of a payment record (PRD F1 to F7, O1 to O3) with the stores replaced by lists in memory: the rules without a database.</summary>
public sealed class SaleIntakeServiceTests
{
    private static readonly Guid Seller = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e02");
    private static readonly Guid Invoice = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e01");

    private sealed class MemoryTaxpayers : ITaxpayerStore
    {
        public List<Taxpayer> Rows { get; } = [];

        public Task<IReadOnlyList<Taxpayer>> EnabledAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<Taxpayer>>([.. Rows.Where(static t => t.Enabled)]);

        public Task<Taxpayer?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(t => t.Id == id));

        public void Add(Taxpayer taxpayer) => Rows.Add(taxpayer);
    }

    private sealed class MemorySales : ISaleStore
    {
        public List<RegisteredSale> Rows { get; } = [];

        public List<SaleAttempt> Attempts { get; } = [];

        public Task<RegisteredSale?> FindByPaymentAsync(Guid paymentId, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.PaymentId == paymentId));

        public Task<IReadOnlyList<ExistingSale>> ExistingForAsync(Guid? originalPaymentId, Guid? invoiceId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ExistingSale>>([.. Rows
                .Where(s => s.PoradCis is not null && s.PaymentId is not null && ((originalPaymentId is not null && s.PaymentId == originalPaymentId) || (invoiceId is not null && s.InvoiceId == invoiceId)))
                .Select(static s => new ExistingSale(s.PaymentId!.Value, s.InvoiceId))]);

        public Task<RegisteredSale?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(s => s.Id == id));

        public void Add(RegisteredSale sale) => Rows.Add(sale);

        public void Add(SaleAttempt attempt) => Attempts.Add(attempt);
    }

    private sealed class CountingUnit : IUnitOfWork
    {
        public int Commits { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken)
        {
            Commits++;
            return Task.CompletedTask;
        }
    }

    private sealed class Ids : IIdGenerator
    {
        public Guid NewId() => Guid.CreateVersion7();
    }

    private static (SaleIntakeService Service, MemorySales Sales, CountingUnit Unit) Create(bool enabled = true)
    {
        var taxpayers = new MemoryTaxpayers();
        taxpayers.Rows.Add(new Taxpayer { Id = Guid.CreateVersion7(), SellerId = Seller, EicPopl = "CZ99999990", Environment = FiscalEnvironments.Playground, Enabled = enabled, DefaultUnit = "211", DefaultPointOfSale = "K1" });
        var sales = new MemorySales();
        var unit = new CountingUnit();
        return (new SaleIntakeService(taxpayers, sales, unit, new Ids(), TimeProvider.System), sales, unit);
    }

    private static PaymentRecord Cash(Guid id, string channel = "inPerson", decimal amount = 100m, string? invoiceNumber = "2027-000123", string? receipt = null, string currency = "CZK")
        => new(id, PaymentKind.Payment, Seller, invoiceNumber is null ? null : Invoice, invoiceNumber, "cash", channel, DateTimeOffset.Parse("2027-01-05T09:30:12Z", System.Globalization.CultureInfo.InvariantCulture), currency, "CZK", amount, amount, ReceiptNumber: receipt);

    [Fact]
    [Trait("requirement", "O1")]
    public async Task A_payment_in_person_is_stored_as_a_pending_sale_with_its_six_values_in_one_commit()
    {
        var (service, sales, unit) = Create();
        var result = await service.HandleAsync(Cash(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(IntakeOutcome.Created, result.Outcome);
        Assert.Equal(1, unit.Commits);
        var sale = Assert.Single(sales.Rows);
        Assert.Equal(("pending", "CZ99999990", 211, "K1", "2027-000123/1", 100m, 1), (sale.State, sale.EicPopl, sale.IdJednotky, sale.IdPokl, sale.PoradCis, sale.CelkTrzba, sale.InvoiceCounter));
        Assert.Equal(FiscalEnvironments.Playground, sale.Environment);
        Assert.Equal(TimeSpan.Zero, sale.DatTrzby!.Value.Offset);
        Assert.Equal(SaleSources.Payment, sale.Source);
    }

    [Fact]
    [Trait("requirement", "O2")]
    public async Task A_record_that_arrives_twice_creates_one_sale()
    {
        var (service, sales, unit) = Create();
        var record = Cash(Guid.NewGuid());
        await service.HandleAsync(record, CancellationToken.None);
        var again = await service.HandleAsync(record, CancellationToken.None);

        Assert.Equal(IntakeOutcome.AlreadyHandled, again.Outcome);
        Assert.Single(sales.Rows);
        Assert.Equal(1, unit.Commits);
        Assert.Equal(sales.Rows[0].Id, again.SaleId);
    }

    [Theory]
    [InlineData("remote", true)]
    [InlineData("postalCollection", true)]
    [InlineData("inPerson", false)]
    [Trait("requirement", "F1")]
    public async Task The_channel_decides(string channel, bool skipped)
    {
        var (service, sales, _) = Create();
        var result = await service.HandleAsync(Cash(Guid.NewGuid(), channel), CancellationToken.None);

        Assert.Equal(skipped ? IntakeOutcome.Skipped : IntakeOutcome.Created, result.Outcome);
        Assert.Equal(skipped ? 0 : 1, sales.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "F1")]
    public async Task A_seller_without_an_enabled_taxpayer_creates_nothing_and_commits_nothing()
    {
        var (service, sales, unit) = Create(enabled: false);
        var result = await service.HandleAsync(Cash(Guid.NewGuid()), CancellationToken.None);

        Assert.Equal((IntakeOutcome.Skipped, "noEnabledTaxpayer"), (result.Outcome, result.Reason));
        Assert.Empty(sales.Rows);
        Assert.Equal(0, unit.Commits);
    }

    [Fact]
    [Trait("requirement", "F6")]
    public async Task The_counter_of_an_invoice_grows_with_each_sale_and_a_refund_needs_its_original()
    {
        var (service, sales, _) = Create();
        var first = Guid.NewGuid();
        await service.HandleAsync(Cash(first), CancellationToken.None);
        await service.HandleAsync(Cash(Guid.NewGuid()), CancellationToken.None);
        var refund = Cash(Guid.NewGuid(), amount: -30m) with { Kind = PaymentKind.Refund, OriginalPaymentId = first };
        var orphan = Cash(Guid.NewGuid(), amount: -30m) with { Kind = PaymentKind.Refund, OriginalPaymentId = Guid.NewGuid() };

        Assert.Equal(IntakeOutcome.Created, (await service.HandleAsync(refund, CancellationToken.None)).Outcome);
        Assert.Equal((IntakeOutcome.Skipped, "originalNotRegistered"), ((await service.HandleAsync(orphan, CancellationToken.None)) is var o ? (o.Outcome, o.Reason) : default));
        Assert.Equal(["2027-000123/1", "2027-000123/2", "2027-000123/3"], sales.Rows.Select(static s => s.PoradCis));
        Assert.Equal(-30m, sales.Rows[2].CelkTrzba);
    }

    [Fact]
    [Trait("requirement", "F5")]
    public async Task A_record_the_rules_reject_is_kept_as_a_rejected_sale_with_its_reason_and_no_six_values()
    {
        var (service, sales, _) = Create();
        var foreign = Cash(Guid.NewGuid(), currency: "EUR") with { AccountingCurrency = "EUR" };
        var result = await service.HandleAsync(foreign, CancellationToken.None);

        Assert.Equal((IntakeOutcome.Rejected, "foreignCurrencyWithoutCzkAccounting"), (result.Outcome, result.Reason));
        var sale = Assert.Single(sales.Rows);
        Assert.Equal(("rejected", "foreignCurrencyWithoutCzkAccounting"), (sale.State, sale.RejectionReason));
        Assert.Null(sale.PoradCis);
        Assert.Null(sale.EicPopl);

        // A rejected row has no number, so it does not count for the next sale of the invoice (F6) and the record is not handled again (O2).
        Assert.Equal(IntakeOutcome.AlreadyHandled, (await service.HandleAsync(foreign, CancellationToken.None)).Outcome);
        await service.HandleAsync(Cash(Guid.NewGuid()), CancellationToken.None);
        Assert.Equal("2027-000123/1", sales.Rows[1].PoradCis);
    }

    [Fact]
    [Trait("requirement", "F6")]
    public async Task A_payment_without_an_invoice_uses_the_receipt_number()
    {
        var (service, sales, _) = Create();
        await service.HandleAsync(Cash(Guid.NewGuid(), invoiceNumber: null, receipt: "R-17"), CancellationToken.None);

        Assert.Equal(("R-17", null), (sales.Rows[0].PoradCis, sales.Rows[0].InvoiceCounter));
    }

    [Fact]
    public void The_event_data_the_intake_reads_is_the_data_of_the_hubs_event_schema()
    {
        using var doc = JsonDocument.Parse("""{"paymentId":"6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e10","kind":"payment","sellerId":"6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e02","method":"cash","channel":"inPerson","paidAt":"2027-01-05T09:30:12Z","currency":"CZK","accountingCurrency":"CZK","amount":1.5,"accountingAmount":1.5}""");
        Assert.True(PaymentRecordJson.TryRead(doc.RootElement, out var record, out _));
        Assert.Null(record!.InvoiceId);
    }
}
