using Eolent.FiscalCz.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>The manifest <c>operations</c> of the module are generated from its endpoints, never hand-written (decision MF1).</summary>
public sealed class ManifestOperationsTests
{
    private static readonly string[] Expected = [
        "fiscalCzSalesGet", "fiscalCzSalesList", "fiscalCzSalesRegister", "fiscalCzSalesResend",
        "fiscalCzTaxpayersClearCertificate", "fiscalCzTaxpayersCreate", "fiscalCzTaxpayersGet", "fiscalCzTaxpayersList", "fiscalCzTaxpayersSetCertificate", "fiscalCzTaxpayersTest", "fiscalCzTaxpayersUpdate",
        "fiscalCzUnitsCreate", "fiscalCzUnitsGet", "fiscalCzUnitsList", "fiscalCzUnitsUpdate",
        "fiscalCzPointsOfSaleCreate", "fiscalCzPointsOfSaleGet", "fiscalCzPointsOfSaleList", "fiscalCzPointsOfSaleUpdate",
    ];

    private static string ManifestPath()
    {
        var relative = Path.Combine("src", "Eolent.FiscalCz", "Eolent.FiscalCz.Api", "module.json");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
        {
            directory = directory.Parent;
        }

        return directory is null ? throw new InvalidOperationException(relative + " was not found above the test output.") : Path.Combine(directory.FullName, relative);
    }

    [Fact]
    public void The_manifest_lists_exactly_the_operations_the_endpoints_declare()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEolent(b => b.AddModule(new FiscalCzModule()));
        builder.Services.AddEolentListQueries();
        using var app = builder.Build();
        app.MapEolentFiscalCz();
        var operations = OpenApiDocument.Operations(((IEndpointRouteBuilder)app).DataSources);

        // Run once with EOLENT_UPDATE_MANIFESTS=1 to rewrite module.json from the code.
        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_MANIFESTS") == "1" && ManifestOperations.Update(ManifestPath(), operations, FiscalCzEndpoints.Module))
        {
            // The module under test was loaded from the embedded copy, which only a build refreshes: build and run again to check.
            Assert.Fail("module.json was rewritten from the code. Build and run the tests again to check it.");
        }

        var problems = ManifestOperations.Check(operations, app.Services.GetRequiredService<IModuleCatalog>());
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.Equal(Expected.Order(StringComparer.Ordinal), operations.Select(static o => o.OperationId).Where(static id => id.StartsWith("fiscalCz", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }
}
