using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Application.Reconciliation;
using Eolent.FiscalCz.Application.Sales;
using Eolent.FiscalCz.Application.Settings;
using Eolent.FiscalCz.Infrastructure;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Http;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eolent.FiscalCz.Api;

/// <summary>
/// The FiscalCz module (EET 2.0). It runs as a sidecar with a database of its own, beside the application that publishes the payment events (PRD section 2, hub ADR 0030).
/// Add it with <c>builder.AddModule(new FiscalCzModule())</c>; the application's context must be given the module's model (<c>IModuleModel</c>), which this registers.
/// </summary>
public sealed class FiscalCzModule : EolentModule
{
    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IModuleModel, FiscalCzModel>());
        services.TryAddScoped<ITaxpayerStore, EfTaxpayerStore>();
        services.TryAddScoped<ISaleStore, EfSaleStore>();
        services.TryAddScoped<SaleIntakeService>();
        services.TryAddSingleton<IIncomingWebhookRegistrations, PaymentsWebhookRegistrations>();
        services.AddEolentSecretColumn(FiscalCzSecretColumns.Certificate);
        services.AddEolentSecretColumn(FiscalCzSecretColumns.CertificatePassword);
        services.AddOptions<AuthorityOptions>().BindConfiguration("FiscalCz:Authority");
        services.TryAddSingleton<EetClientPool>();
        services.TryAddScoped<ISaleTransport, EetSaleTransport>();
        services.TryAddScoped<IConnectionProbe, EetConnectionProbe>();
        services.TryAddScoped<TaxpayerCertificates>();
        services.TryAddScoped<TaxpayerSettingsService>();
        services.TryAddScoped<CertificateExpiryService>();
        services.AddEolentJob<CheckCertificatesJob>(FiscalCzJobs.CheckCertificates);
        services.AddOptions<ReconciliationOptions>().BindConfiguration("FiscalCz:Reconciliation");
        services.AddEolentHttpClient<IPaymentsSource, PaymentsApiClient>(PaymentsApiClient.Settings.ClientName, options =>
        {
            options.BaseAddressSetting = PaymentsApiClient.Settings.BaseAddress;
            options.Authentication = OutgoingAuthentication.Bearer(PaymentsApiClient.Settings.ApiToken);
        });
        services.TryAddScoped<ReconciliationService>();
        services.AddEolentJob<ReconcilePaymentsJob>(FiscalCzJobs.ReconcilePayments);
        services.AddHostedService<ReconcileOnStartService>();
        services.TryAddScoped<SaleSender>();
        services.TryAddScoped<SaleCommandService>();
        services.AddOptions<SaleSenderOptions>().BindConfiguration("FiscalCz:Sender");
        services.AddEolentJob<SendPendingSalesJob>(FiscalCzJobs.SendPendingSales);
        services.AddEolentJob<CheckOverdueSalesJob>(FiscalCzJobs.CheckOverdueSales);
        services.AddHostedService<SaleSweepService>();
    }
}
