using System.Text;
using System.Text.Json;
using Eolent.FiscalCz.Api;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Domain;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Jobs;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>What the module does with a verified notification of the Payments add-on (PRD I1). The signature, the size limit, the tenant and the event id are the kernel helper's, tested there.</summary>
public sealed class PaymentsWebhookTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid Seller = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e02");

    private sealed class RecordingStarter : IJobStarter
    {
        public List<string> Started { get; } = [];

        public Task<Guid> StartAsync(string job, CancellationToken cancellationToken)
        {
            Started.Add(job);
            return Task.FromResult(Guid.NewGuid());
        }
    }

    private sealed class FailingStarter : IJobStarter
    {
        public Task<Guid> StartAsync(string job, CancellationToken cancellationToken) => throw new InvalidOperationException("scheduler down");
    }

    private sealed record Setup(ServiceProvider Services, MemorySales Sales, RecordingStarter Starter);

    private static Setup Create(IJobStarter? starter = null)
    {
        var taxpayers = new MemoryTaxpayers();
        taxpayers.Rows.Add(new Taxpayer { Id = Guid.CreateVersion7(), SellerId = Seller, EicPopl = "CZ99999990", Enabled = true, DefaultUnit = "211", DefaultPointOfSale = "K1" });
        var sales = new MemorySales();
        var recording = new RecordingStarter();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ITaxpayerStore>(taxpayers)
            .AddSingleton<ISaleStore>(sales)
            .AddSingleton<Eolent.Kernel.Persistence.IUnitOfWork>(new CountingUnit())
            .AddSingleton<Eolent.Kernel.Identifiers.IIdGenerator>(new Ids())
            .AddSingleton(TimeProvider.System)
            .AddSingleton<SaleIntakeService>()
            .AddSingleton<IJobStarter>(starter ?? recording)
            .BuildServiceProvider();
        return new Setup(services, sales, recording);
    }

    private static string Event(string type = "payments.payment.received", string channel = "inPerson", Guid? paymentId = null) => JsonSerializer.Serialize(new
    {
        specversion = "1.0",
        id = Guid.NewGuid(),
        type,
        data = new
        {
            paymentId = paymentId ?? Guid.NewGuid(),
            sellerId = Seller,
            invoiceId = Guid.Parse("6b1f0f7e-3b0e-4b8c-8f6f-1a2d6f7c9e01"),
            invoiceNumber = "2027-000123",
            kind = "payment",
            method = "cash",
            channel,
            paidAt = "2027-01-05T09:30:12Z",
            amount = 100m,
            currency = "CZK",
            accountingAmount = 100m,
            accountingCurrency = "CZK",
        },
    });

    private static async Task<(int Status, string Body)> Run(Setup setup, string body)
    {
        var hook = new IncomingWebhook(PaymentsWebhook.Name, Tenant, Guid.NewGuid().ToString(), Encoding.UTF8.GetBytes(body), new HeaderDictionary());
        var result = await PaymentsWebhook.HandleAsync(hook, setup.Services, CancellationToken.None);
        var context = new DefaultHttpContext { RequestServices = setup.Services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_payment_event_is_stored_as_a_sale_and_the_send_job_is_started()
    {
        var setup = Create();
        var (status, body) = await Run(setup, Event());

        Assert.Equal(200, status);
        Assert.Contains("\"outcome\":\"created\"", body, StringComparison.Ordinal);
        Assert.Single(setup.Sales.Rows);
        Assert.Equal([FiscalCzJobs.SendPendingSales], setup.Starter.Started);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task The_same_payment_delivered_again_creates_no_second_sale_and_starts_nothing()
    {
        var setup = Create();
        var id = Guid.NewGuid();
        await Run(setup, Event(paymentId: id));
        var (_, body) = await Run(setup, Event(paymentId: id));

        Assert.Contains("alreadyhandled", body, StringComparison.Ordinal);
        Assert.Single(setup.Sales.Rows);
        Assert.Single(setup.Starter.Started);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_refund_and_a_reversal_type_are_handled_and_another_type_is_ignored()
    {
        var setup = Create();
        var (status, body) = await Run(setup, Event("invoicing.invoice.issued"));

        Assert.Equal(200, status);
        Assert.Contains("ignored", body, StringComparison.Ordinal);
        Assert.Empty(setup.Sales.Rows);
        Assert.Equal(["payments.payment.received", "payments.payment.refunded", "payments.payment.reversed"], PaymentsWebhook.EventTypes);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task A_body_that_is_not_json_or_not_a_payment_record_is_refused_and_stores_nothing()
    {
        var setup = Create();

        Assert.Equal(400, (await Run(setup, "not json")).Status);
        Assert.Equal(422, (await Run(setup, "{\"type\":\"payments.payment.received\",\"data\":{\"paymentId\":\"x\"}}")).Status);
        Assert.Equal(422, (await Run(setup, "{\"type\":\"payments.payment.received\"}")).Status);
        Assert.Empty(setup.Sales.Rows);
    }

    [Fact]
    [Trait("requirement", "T6")]
    public async Task A_job_that_cannot_be_started_does_not_fail_the_delivery_because_the_sweep_sends_the_sale()
    {
        var setup = Create(new FailingStarter());
        var (status, _) = await Run(setup, Event());

        Assert.Equal(200, status);
        Assert.Single(setup.Sales.Rows);
    }

    [Fact]
    [Trait("requirement", "I1")]
    public async Task The_tenant_is_the_segment_of_the_address_for_this_endpoint_only()
    {
        var registrations = new PaymentsWebhookRegistrations();

        Assert.Equal(Tenant, await registrations.FindTenantAsync(PaymentsWebhook.Name, Tenant.ToString(), CancellationToken.None));
        Assert.Null(await registrations.FindTenantAsync(PaymentsWebhook.Name, "acme", CancellationToken.None));
        Assert.Null(await registrations.FindTenantAsync(PaymentsWebhook.Name, Guid.Empty.ToString(), CancellationToken.None));
        Assert.Null(await registrations.FindTenantAsync("other", Tenant.ToString(), CancellationToken.None));
    }
}
