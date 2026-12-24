using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eolent.Architecture;
using Eolent.FiscalCz.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>
/// The OpenAPI description of the module, kept as the golden file <c>openapi/fiscal-cz.v1.json</c>: a change of the HTTP contract shows in the diff, and eolent-fiscal-cz-react generates its types from the
/// file of the matching release. It is the kernel's description of a host with this module, cut to the operations of this module and the schemas they use; the webhook route is not part of the user API
/// and is not in it. Run the tests with <c>EOLENT_UPDATE_OPENAPI=1</c> to rewrite the file; such a run fails on purpose.
/// </summary>
public sealed class OpenApiTests
{
    private static readonly string Golden = Path.Combine(ProjectGraph.FindRoot("Eolent.FiscalCz.sln"), "openapi", "fiscal-cz.v1.json");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models) : EolentDbContext(options, tenant, catalog, models);

    private sealed class Tenants : ITenantDirectory
    {
        private static readonly TenantInfo[] All = [new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active)];

        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Id == id));

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken cancellationToken) => Task.FromResult(All.FirstOrDefault(t => t.Slug == slug));
    }

    private sealed class NoStarter : IJobStarter
    {
        public Task<Guid> StartAsync(string job, CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
    }

    [Fact]
    public async Task The_description_equals_the_golden_file()
    {
        var admin = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Eolent:DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "fiscal-cz-openapi-keys-" + Guid.NewGuid());
        builder.Services.AddEolent(m => m.AddModule(new FiscalCzModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization(o => o.HostPrincipalsMayHoldTenantPermissions = true);
        var grants = new InMemoryGrantStore();
        grants.Set(admin, ConformanceFixture.TenantA, true);
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        var database = Guid.NewGuid().ToString();
        builder.Services.AddEolentData<Context>((_, o) => o.UseInMemoryDatabase(database));
        builder.Services.AddEolentOutbox();
        builder.Services.AddEolentDataProtection(builder.Configuration);
        builder.Services.AddSingleton<IJobStarter, NoStarter>();
        using var issuer = new TestTokenIssuer();
        builder.Services.AddEolentTestAuthentication(issuer);
        await using var app = builder.Build();
        app.UseEolentProblemDetails();
        app.UseRouting();
        app.UseAuthentication();
        app.UseEolentAuthenticationCheck();
        app.UseEolentTenancy();
        app.UseEolentAuthorization();
        app.MapEolentFiscalCz();
        app.MapEolentOpenApi(options => options.Title = "Eolent Fiscal registration, Czech Republic");
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(new TestPrincipal("test", admin, ConformanceFixture.TenantA)));
        var response = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var current = Cut(JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject()).ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Golden)!);
            await File.WriteAllTextAsync(Golden, current);
            Assert.Fail($"{Golden} was rewritten; run the tests again without EOLENT_UPDATE_OPENAPI to check it, and commit the file.");
        }

        Assert.True(File.Exists(Golden), $"{Golden} is missing; run the tests with EOLENT_UPDATE_OPENAPI=1 to write it.");
        var golden = (await File.ReadAllTextAsync(Golden)).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(golden == current, "The OpenAPI description of the module differs from openapi/fiscal-cz.v1.json. Run the tests with EOLENT_UPDATE_OPENAPI=1, check the diff, and commit the file.");
    }

    [Fact]
    public async Task The_golden_file_names_no_secret_property_outside_the_certificate_request()
    {
        // C3: the certificate and its password are accepted, never returned. Only the request body that sets them may name them; the schemas are inline, so the whole document is walked.
        var golden = JsonNode.Parse(await File.ReadAllTextAsync(Golden))!.AsObject();
        var certificate = golden["paths"]!["/api/v1/fiscal-cz/taxpayers/{taxpayerId}/certificate"]!["put"]!["requestBody"]!;
        var names = new List<string>();
        var queue = new Queue<JsonNode>([golden]);
        while (queue.TryDequeue(out var node))
        {
            if (ReferenceEquals(node, certificate))
            {
                continue;
            }

            switch (node)
            {
                case JsonObject map:
                    if (map["properties"] is JsonObject properties)
                    {
                        names.AddRange(properties.Select(static p => p.Key));
                    }

                    foreach (var child in map.Select(static p => p.Value).OfType<JsonNode>())
                    {
                        queue.Enqueue(child);
                    }

                    break;
                case JsonArray array:
                    foreach (var child in array.OfType<JsonNode>())
                    {
                        queue.Enqueue(child);
                    }

                    break;
            }
        }

        Assert.Contains("certificateIsSet", names);
        Assert.DoesNotContain(names, static n => n.Contains("password", StringComparison.OrdinalIgnoreCase) || n.Contains("protected", StringComparison.OrdinalIgnoreCase) || n.Equals("certificate", StringComparison.OrdinalIgnoreCase));
    }

    private static JsonObject Cut(JsonObject document)
    {
        var paths = document["paths"]!.AsObject();
        foreach (var path in paths.Select(static p => p.Key).Where(static p => !p.Contains("fiscal-cz", StringComparison.Ordinal)).ToList())
        {
            paths.Remove(path);
        }

        // Keep the components the remaining paths reach, directly or through another component.
        var components = document["components"]!.AsObject();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<JsonNode>([paths]);
        while (queue.TryDequeue(out var node))
        {
            if (node is JsonObject map)
            {
                if (map["$ref"] is JsonValue reference && used.Add(reference.GetValue<string>()) && reference.GetValue<string>().Split('/') is ["#", "components", var kind, var name])
                {
                    queue.Enqueue(components[kind]![name]!);
                }

                foreach (var child in map.Select(static p => p.Value).OfType<JsonNode>())
                {
                    queue.Enqueue(child);
                }
            }
            else if (node is JsonArray array)
            {
                foreach (var child in array.OfType<JsonNode>())
                {
                    queue.Enqueue(child);
                }
            }
        }

        foreach (var (kind, values) in components.Where(static c => c.Key != "securitySchemes").ToList())
        {
            foreach (var name in values!.AsObject().Select(static v => v.Key).Where(n => !used.Contains($"#/components/{kind}/{n}")).ToList())
            {
                values.AsObject().Remove(name);
            }
        }

        document.Remove("tags");
        return document;
    }
}
