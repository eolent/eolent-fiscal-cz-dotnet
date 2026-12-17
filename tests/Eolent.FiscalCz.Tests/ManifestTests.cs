using System.Reflection;
using System.Text.Json;
using Eolent.FiscalCz.Api;
using Eolent.FiscalCz.Contracts;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>The manifest the module ships (<c>module.json</c>, an embedded resource) agrees with the code.</summary>
public sealed class ManifestTests
{
    private static JsonDocument Manifest()
    {
        var assembly = typeof(FiscalCzModule).Assembly;
        var name = assembly.GetManifestResourceNames().Single(static n => n.EndsWith("module.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonDocument.Parse(stream);
    }

    [Fact]
    public void The_name_is_the_one_the_operations_use()
    {
        using var manifest = Manifest();
        Assert.Equal(FiscalCzEndpoints.Module, manifest.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void Every_event_of_the_contracts_is_declared_as_published()
    {
        using var manifest = Manifest();
        var declared = manifest.RootElement.GetProperty("events").EnumerateArray().Where(static e => e.GetProperty("direction").GetString() == "publishes").Select(static e => e.GetProperty("name").GetString()!).Order().ToList();
        var constants = typeof(FiscalCzEvents).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static f => (string)f.GetRawConstantValue()!).Order().ToList();
        Assert.Equal(constants, declared);
    }

    [Fact]
    public void The_permissions_are_those_of_the_prd()
    {
        using var manifest = Manifest();
        var names = manifest.RootElement.GetProperty("permissions").EnumerateArray().Select(static p => p.GetProperty("name").GetString()).ToHashSet();
        Assert.Superset(new HashSet<string?> { "FiscalCz.Sales.Read", "FiscalCz.Sales.Register", "FiscalCz.Sales.Resend", "FiscalCz.Settings.Manage" }, names);
    }

    [Fact]
    public void Every_job_of_the_module_is_declared_for_each_tenant()
    {
        using var manifest = Manifest();
        var jobs = manifest.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        var constants = typeof(Eolent.FiscalCz.Application.FiscalCzJobs).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static f => (string)f.GetRawConstantValue()!).Order().ToList();
        Assert.Equal(constants, jobs.Select(static j => j.GetProperty("name").GetString()!).Order().ToList());
        Assert.All(jobs, static j => Assert.Equal("perTenant", j.GetProperty("tenancy").GetString()));
    }
}
