using Microsoft.AspNetCore.Routing;

namespace Eolent.FiscalCz.Api;

/// <summary>The operations of the module. Each group is declared once with <c>EolentOperation</c> in its own file; the manifest's <c>operations</c> are generated from them (run the tests with <c>EOLENT_UPDATE_MANIFESTS=1</c>).</summary>
public static class FiscalCzEndpoints
{
    /// <summary>The module's manifest name.</summary>
    public const string Module = "fiscal-cz";

    /// <summary>Maps the operations of the module. The API slices (sales, settings) add their groups here.</summary>
    public static IEndpointRouteBuilder MapEolentFiscalCz(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapSales().MapSettings().MapPaymentsWebhook();
    }
}
