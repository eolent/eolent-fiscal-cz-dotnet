using System.Net;
using System.Text;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Application.Reconciliation;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Infrastructure;
using Eolent.FiscalCz.Sales;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>The reconciliation (PRD I2) with the Payments API scripted, and the client that reads it.</summary>
public sealed class ReconciliationTests
{
    private static readonly Guid SellerA = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e02");
    private static readonly Guid SellerB = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e03");
    private static readonly Guid Invoice = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e01");
    private static readonly DateTimeOffset Now = new(2027, 2, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class ScriptedSource : IPaymentsSource
    {
        public Dictionary<Guid, List<PaymentRecord>> Listing { get; } = [];

        public Dictionary<Guid, PaymentRecord> ById { get; } = [];

        public HashSet<Guid> FailingSellers { get; } = [];

        public List<Guid> Fetched { get; } = [];

        public Task<IReadOnlyList<PaymentRecord>> ListAsync(Guid sellerId, DateTimeOffset since, CancellationToken cancellationToken)
        {
            if (FailingSellers.Contains(sellerId))
            {
                throw new HttpRequestException("down");
            }

            return Task.FromResult<IReadOnlyList<PaymentRecord>>([.. Listing.GetValueOrDefault(sellerId) ?? []]);
        }

        public Task<PaymentRecord?> GetAsync(Guid paymentId, CancellationToken cancellationToken)
        {
            Fetched.Add(paymentId);
            return Task.FromResult(ById.GetValueOrDefault(paymentId));
        }
    }

    private sealed record Setup(ReconciliationService Service, ScriptedSource Source, MemorySales Sales);

    private static Setup Create(params Guid[] sellers)
    {
        var taxpayers = new MemoryTaxpayers();
        foreach (var seller in sellers)
        {
            taxpayers.Rows.Add(new Taxpayer { Id = Guid.CreateVersion7(), SellerId = seller, EicPopl = "CZ99999990", Environment = seller == SellerA ? FiscalEnvironments.Playground : FiscalEnvironments.Production, Enabled = true, DefaultUnit = "211", DefaultPointOfSale = "K1" });
        }

        var sales = new MemorySales();
        var clock = new Clock(Now);
        var intake = new SaleIntakeService(taxpayers, sales, new CountingUnit(), new Ids(), clock);
        var source = new ScriptedSource();
        return new Setup(new ReconciliationService(taxpayers, sales, source, intake, Options.Create(new ReconciliationOptions()), clock, NullLogger<ReconciliationService>.Instance), source, sales);
    }

    private static PaymentRecord Payment(Guid id, Guid seller, DateTimeOffset paidAt, string number = "2027-000201", string channel = "inPerson")
        => new(id, PaymentKind.Payment, seller, Invoice, number, "cash", channel, paidAt, "CZK", "CZK", 100m, 100m);

    private static PaymentRecord Refund(Guid id, Guid original, DateTimeOffset paidAt, string number = "2027-000201")
        => new(id, PaymentKind.Refund, SellerA, Invoice, number, "cash", "inPerson", paidAt, "CZK", "CZK", -10m, -10m, original);

    [Fact]
    [Trait("requirement", "I2")]
    public async Task The_missing_sales_are_created_and_a_second_run_creates_none()
    {
        var setup = Create(SellerA);
        setup.Source.Listing[SellerA] = [Payment(Guid.NewGuid(), SellerA, Now.AddHours(-5)), Payment(Guid.NewGuid(), SellerA, Now.AddHours(-3), channel: "remote")];

        var first = await setup.Service.RunAsync(CancellationToken.None);
        var second = await setup.Service.RunAsync(CancellationToken.None);

        Assert.Equal(new ReconciliationResult(2, 1, 0, 0), first);
        Assert.Equal(new ReconciliationResult(2, 0, 0, 0), second);
        Assert.Single(setup.Sales.Rows);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_record_the_webhook_stored_first_creates_nothing()
    {
        var setup = Create(SellerA);
        var record = Payment(Guid.NewGuid(), SellerA, Now.AddHours(-5));
        setup.Source.Listing[SellerA] = [record];
        await setup.Service.RunAsync(CancellationToken.None);
        var count = setup.Sales.Rows.Count;

        var again = await setup.Service.RunAsync(CancellationToken.None);

        Assert.Equal(0, again.Created);
        Assert.Equal(count, setup.Sales.Rows.Count);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_refund_listed_before_its_original_is_created_after_it_and_an_original_before_the_window_is_fetched()
    {
        var setup = Create(SellerA);
        var original = Guid.NewGuid();
        var beforeWindow = Guid.NewGuid();
        setup.Source.Listing[SellerA] = [Refund(Guid.NewGuid(), original, Now.AddHours(-1)), Payment(original, SellerA, Now.AddHours(-2)), Refund(Guid.NewGuid(), beforeWindow, Now.AddHours(-1), "2027-000300")];
        setup.Source.ById[beforeWindow] = Payment(beforeWindow, SellerA, Now.AddHours(-100), "2027-000300");

        var result = await setup.Service.RunAsync(CancellationToken.None);

        Assert.Equal(4, result.Created);
        Assert.Equal([beforeWindow], setup.Source.Fetched);
        Assert.Equal(original, setup.Sales.Rows[0].PaymentId);
        Assert.True(setup.Sales.Rows.All(static s => s.State == "pending"));
        Assert.Equal(-10m, setup.Sales.Rows.Single(s => s.CelkTrzba < 0 && s.PoradCis!.StartsWith("2027-000201", StringComparison.Ordinal)).CelkTrzba);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_seller_that_cannot_be_listed_does_not_stop_the_others_and_makes_the_job_fail_afterwards()
    {
        var setup = Create(SellerA, SellerB);
        setup.Source.FailingSellers.Add(SellerA);
        setup.Source.Listing[SellerB] = [Payment(Guid.NewGuid(), SellerB, Now.AddHours(-5))];

        var result = await setup.Service.RunAsync(CancellationToken.None);

        Assert.Equal(new ReconciliationResult(1, 1, 0, 1), result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ReconcilePaymentsJob(setup.Service).RunAsync(null!, CancellationToken.None));
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task A_disabled_taxpayers_seller_is_not_listed()
    {
        var setup = Create();
        setup.Source.Listing[SellerA] = [Payment(Guid.NewGuid(), SellerA, Now.AddHours(-5))];

        Assert.Equal(new ReconciliationResult(0, 0, 0, 0), await setup.Service.RunAsync(CancellationToken.None));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Item(Guid id, string kind = "payment", string? original = null) => $$"""
        {"id":"{{id}}","sellerId":"{{SellerA}}","invoiceId":"{{Invoice}}","invoiceNumber":"2027-000201","kind":"{{kind}}","originalPaymentId":{{(original is null ? "null" : "\"" + original + "\"")}},"method":"cash","channel":"inPerson","paidAt":"2027-02-10T08:00:00Z","amount":100,"currency":"CZK","accountingAmount":100,"accountingCurrency":"CZK","locationCode":null,"registerCode":null,"receiptNumber":null,"note":null}
        """;

    [Fact]
    [Trait("requirement", "I2")]
    public async Task The_client_reads_every_page_filters_by_seller_and_time_and_maps_the_id()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var handler = new Handler(request => request.RequestUri!.Query.Contains("cursor=abc", StringComparison.Ordinal)
            ? Json($$"""{"items":[{{Item(second)}}],"nextCursor":null,"totalCount":null}""")
            : Json($$"""{"items":[{{Item(first)}}],"nextCursor":"abc","totalCount":null}"""));
        var client = new PaymentsApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://payments.example.invalid/") });

        var records = await client.ListAsync(SellerA, Now.AddHours(-72), CancellationToken.None);

        Assert.Equal([first, second], records.Select(static r => r.PaymentId));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("filter%5BsellerId%5D=" + SellerA.ToString("D"), handler.Requests[0], StringComparison.Ordinal);
        Assert.Contains("filter%5BpaidAt%5D%5Bgte%5D=2027-02-07T12%3A00%3A00Z", handler.Requests[0], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "I2")]
    public async Task The_client_gets_one_record_and_answers_null_for_a_missing_one()
    {
        var id = Guid.NewGuid();
        var client = new PaymentsApiClient(new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath.EndsWith(id.ToString("D"), StringComparison.Ordinal) ? Json(Item(id)) : Json("{}", HttpStatusCode.NotFound))) { BaseAddress = new Uri("https://payments.example.invalid/") });

        Assert.Equal(id, (await client.GetAsync(id, CancellationToken.None))!.PaymentId);
        Assert.Null(await client.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }
}
