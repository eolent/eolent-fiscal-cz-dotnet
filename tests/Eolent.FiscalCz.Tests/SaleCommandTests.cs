using Eolent.FiscalCz.Application.Sales;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Outbox;
using Eolent.Kernel.Errors;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>Resending a rejected sale and registering one directly (PRD A2, A3), with the stores in memory.</summary>
public sealed class SaleCommandTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Sold = new(2027, 1, 5, 10, 30, 0, TimeSpan.FromHours(1));

    private sealed record Setup(SaleCommandService Service, MemorySales Sales, CountingUnit Unit, Taxpayer Taxpayer);

    private static Setup Create(bool enabled = true)
    {
        var taxpayers = new MemoryTaxpayers();
        var taxpayer = new Taxpayer { Id = Guid.CreateVersion7(), SellerId = Guid.NewGuid(), EicPopl = "CZ99999990", Environment = FiscalEnvironments.Production, Enabled = enabled };
        taxpayers.Rows.Add(taxpayer);
        var sales = new MemorySales();
        var unit = new CountingUnit();
        return new Setup(new SaleCommandService(sales, taxpayers, unit, new Ids(), new Clock(Now)), sales, unit, taxpayer);
    }

    private static RegisterSale Request(Guid taxpayer, string number = "R-1", decimal amount = 121.50m) => new(taxpayer, 211, "K1", number, Sold, amount);

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_direct_registration_stores_a_pending_sale_in_utc_for_the_taxpayers_environment()
    {
        var setup = Create();
        var result = await setup.Service.RegisterAsync("key-1", Request(setup.Taxpayer.Id), CancellationToken.None);

        Assert.False(result.Replayed);
        var sale = Assert.Single(setup.Sales.Rows);
        Assert.Equal(("pending", SaleSources.Api, FiscalEnvironments.Production, "CZ99999990", 211, "K1", "R-1", 121.50m), (sale.State, sale.Source, sale.Environment, sale.EicPopl, sale.IdJednotky, sale.IdPokl, sale.PoradCis, sale.CelkTrzba));
        Assert.Equal(Sold.ToUniversalTime(), sale.DatTrzby);
        Assert.Equal(TimeSpan.Zero, sale.DatTrzby!.Value.Offset);
        Assert.Equal(Now, sale.NextAttemptAt);
        Assert.Equal(1, setup.Unit.Commits);
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task The_same_key_and_body_returns_the_first_sale_and_another_body_is_refused()
    {
        var setup = Create();
        var first = await setup.Service.RegisterAsync("key-1", Request(setup.Taxpayer.Id), CancellationToken.None);
        var again = await setup.Service.RegisterAsync("key-1", Request(setup.Taxpayer.Id), CancellationToken.None);

        Assert.True(again.Replayed);
        Assert.Equal(first.Sale.Id, again.Sale.Id);
        Assert.Single(setup.Sales.Rows);
        Assert.Equal(1, setup.Unit.Commits);
        var other = await Assert.ThrowsAsync<EolentException>(() => setup.Service.RegisterAsync("key-1", Request(setup.Taxpayer.Id, amount: 5m), CancellationToken.None));
        Assert.Equal(422, other.Status);
        Assert.Equal("Eolent.IdempotencyKeyReuse", other.Code);
    }

    [Fact]
    [Trait("requirement", "A3")]
    public async Task A_value_that_fails_a_local_check_a_missing_field_a_missing_key_or_a_disabled_taxpayer_is_refused_and_nothing_is_stored()
    {
        var setup = Create();
        async Task<IReadOnlyList<(string? Code, string? Path)>> Refused(string key, RegisterSale request)
        {
            var e = await Assert.ThrowsAsync<EolentValidationException>(() => setup.Service.RegisterAsync(key, request, CancellationToken.None));
            return [.. e.Items.Select(static i => (i.Code, i.BodyPath))];
        }

        Assert.Equal([(SaleErrors.Invalid, "/celkTrzba")], await Refused("k", Request(setup.Taxpayer.Id, amount: 1.234m)));
        Assert.Equal([(SaleErrors.Invalid, "/poradCis")], await Refused("k", Request(setup.Taxpayer.Id, number: "bad*number")));
        Assert.Equal([("Eolent.Validation.Required", "/taxpayerId")], await Refused("k", Request(setup.Taxpayer.Id) with { TaxpayerId = null }));
        Assert.Equal([("Eolent.Validation.Required", "/Idempotency-Key")], await Refused(" ", Request(setup.Taxpayer.Id)));
        Assert.Equal([(SaleErrors.TaxpayerNotEnabled, "/taxpayerId")], await Refused("k", Request(Guid.NewGuid())));
        Assert.Empty(setup.Sales.Rows);
        Assert.Equal(0, setup.Unit.Commits);

        var disabled = Create(enabled: false);
        var e = await Assert.ThrowsAsync<EolentValidationException>(() => disabled.Service.RegisterAsync("k", Request(disabled.Taxpayer.Id), CancellationToken.None));
        Assert.Equal(SaleErrors.TaxpayerNotEnabled, e.Items.Single().Code);
    }

    private static RegisteredSale Rejected(Setup setup, bool withValues = true) => new()
    {
        Id = Guid.CreateVersion7(),
        TaxpayerId = setup.Taxpayer.Id,
        Environment = FiscalEnvironments.Production,
        State = "rejected",
        EicPopl = withValues ? "CZ99999990" : null,
        IdJednotky = withValues ? 211 : null,
        IdPokl = withValues ? "K1" : null,
        PoradCis = withValues ? "R-1" : null,
        DatTrzby = withValues ? Sold.ToUniversalTime() : null,
        CelkTrzba = withValues ? 10m : null,
        Attempts = 1,
        LastErrorCode = 4,
        NextAttemptAt = Now.AddDays(-1),
    };

    [Fact]
    [Trait("requirement", "A2")]
    public async Task A_rejected_sale_goes_back_to_pending_and_keeps_its_values_and_its_attempt_count()
    {
        var setup = Create();
        var sale = Rejected(setup);
        setup.Sales.Rows.Add(sale);

        var resent = await setup.Service.ResendAsync(sale.Id, CancellationToken.None);

        Assert.Equal(("pending", "R-1", 1, Now), (resent.State, resent.PoradCis, resent.Attempts, resent.NextAttemptAt));
        Assert.Equal(1, setup.Unit.Commits);
        Assert.Equal([sale.Id], await setup.Sales.DueAsync(Now, 10, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "A2")]
    public async Task Only_a_rejected_sale_with_values_can_be_resent()
    {
        var setup = Create();
        var acknowledged = Rejected(setup);
        acknowledged.State = "acknowledged";
        var noValues = Rejected(setup, withValues: false);
        setup.Sales.Rows.AddRange([acknowledged, noValues]);

        var notRejected = await Assert.ThrowsAsync<EolentException>(() => setup.Service.ResendAsync(acknowledged.Id, CancellationToken.None));
        var empty = await Assert.ThrowsAsync<EolentException>(() => setup.Service.ResendAsync(noValues.Id, CancellationToken.None));
        var missing = await Assert.ThrowsAsync<EolentException>(() => setup.Service.ResendAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal((SaleErrors.NotRejected, 409), (notRejected.Code, notRejected.Status));
        Assert.Equal((SaleErrors.NotResendable, 422), (empty.Code, empty.Status));
        Assert.Equal(404, missing.Status);
        Assert.Equal("acknowledged", acknowledged.State);
        Assert.Equal(SaleState.Rejected, SaleStateNames.Parse(noValues.State));
        Assert.Equal(0, setup.Unit.Commits);
    }
}
