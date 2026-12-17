using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Infrastructure;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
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
        services.TryAddScoped<SaleSender>();
        services.AddOptions<SaleSenderOptions>().BindConfiguration("FiscalCz:Sender");
        services.AddEolentJob<SendPendingSalesJob>(FiscalCzJobs.SendPendingSales);
        services.AddEolentJob<CheckOverdueSalesJob>(FiscalCzJobs.CheckOverdueSales);
        services.AddHostedService<SaleSweepService>();
    }
}
