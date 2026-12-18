using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Eolent.FiscalCz.Api;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace Eolent.FiscalCz.ModuleTests;

// The whole module against the authority's playground: a real pipeline (tenancy, authentication, permissions), PostgreSQL in Docker, the real transport and the sending sweep, every call over HTTP.
// The playground's values are deployment configuration and stay out of this repository (docs/playground-run.md), so the test runs only when the environment names them, and is skipped otherwise:
//   EET_PLAYGROUND_ENDPOINT          the playground's service address
//   EET_PLAYGROUND_ROOT              path of the PEM or DER file of the root certificate that signs the authority's answers
//   EET_PLAYGROUND_INTERMEDIATE      path of the issuing certificate's file
//   EET_PLAYGROUND_SIGNER            the common name of the certificate that signs the answers
//   EET_PLAYGROUND_P12               path of a test taxpayer's PKCS#12 file
//   EET_PLAYGROUND_P12_PASSWORD_FILE path of a file holding its password
//   EET_PLAYGROUND_EIC               the EIC that is the certificate's common name
[Trait("Category", "Playground")]
public sealed class PlaygroundEndToEndTests(ITestOutputHelper output)
{
    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models) : EolentDbContext(options, tenant, catalog, models);

    // Stands in for the Jobs module: runs the job at once, for the tenant of the test, in a scope of its own.
    private sealed class NoStarter(IServiceProvider services) : Eolent.Kernel.Jobs.IJobStarter
    {
        public async Task<Guid> StartAsync(string job, CancellationToken cancellationToken)
        {
            var run = Guid.NewGuid();
            if (job != Eolent.FiscalCz.Application.FiscalCzJobs.SendPendingSales)
            {
                return run;
            }

            using var tenant = AmbientTenantContext.Use(ConformanceFixture.TenantA);
            await using var scope = services.CreateAsyncScope();
            var j = ActivatorUtilities.CreateInstance<Eolent.FiscalCz.Application.SendPendingSalesJob>(scope.ServiceProvider);
            await j.RunAsync(new Eolent.Kernel.Jobs.JobContext(job, run, ConformanceFixture.TenantA, DateTimeOffset.UtcNow, Eolent.Kernel.Jobs.JobTrigger.Manual, 1, 1), cancellationToken);
            return run;
        }
    }

    private sealed class Tenants : ITenantDirectory
    {
        public Task<TenantInfo?> FindByIdAsync(Guid id, CancellationToken ct) => Task.FromResult<TenantInfo?>(id == ConformanceFixture.TenantA ? new(id, "alpha", TenantStatus.Active) : null);

        public Task<TenantInfo?> FindBySlugAsync(string slug, CancellationToken ct) => Task.FromResult<TenantInfo?>(slug == "alpha" ? new(ConformanceFixture.TenantA, "alpha", TenantStatus.Active) : null);
    }

    private sealed class Sink(ITestOutputHelper o) : ILoggerProvider
    {
        public ILogger CreateLogger(string c) => new L(o, c);

        public void Dispose()
        {
        }

        private sealed class L(ITestOutputHelper o, string c) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel l) => l >= LogLevel.Warning && c.StartsWith("Eolent", StringComparison.Ordinal);

            public void Log<TState>(LogLevel l, EventId e, TState s, Exception? x, Func<TState, Exception?, string> f)
            {
                try
                {
                    o.WriteLine($"[{l}] {c}: {f(s, x)} {x}");
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private static string? E(string n) => Environment.GetEnvironmentVariable(n);

    /// <summary>A fact that is skipped unless the playground's values are in the environment.</summary>
    private sealed class PlaygroundFactAttribute : FactAttribute
    {
        public PlaygroundFactAttribute()
        {
            if (new[] { "ENDPOINT", "ROOT", "INTERMEDIATE", "SIGNER", "P12", "P12_PASSWORD_FILE", "EIC" }.Any(n => E("EET_PLAYGROUND_" + n) is null))
            {
                Skip = "The playground's values are not in the environment (EET_PLAYGROUND_*, see this file).";
            }
        }
    }

    [PlaygroundFact]
    public async Task The_module_registers_a_sale_through_the_api_and_the_playground_acknowledges_it()
    {
        await using var server = new PostgreSqlTestServer();
        await server.StartAsync();
        var cs = server.Database("e6", static c =>
        {
            var b = new DbContextOptionsBuilder<SchemaContext>();
            b.UseEolentPostgreSql(c);
            using var ctx = new SchemaContext(b.Options, [new Eolent.FiscalCz.Infrastructure.FiscalCzModel()]);
            ctx.Database.EnsureCreated();
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new Sink(output));
        builder.Configuration["FiscalCz:Authority:Playground:Endpoint"] = E("EET_PLAYGROUND_ENDPOINT");
        builder.Configuration["FiscalCz:Authority:Playground:Roots:0"] = E("EET_PLAYGROUND_ROOT");
        builder.Configuration["FiscalCz:Authority:Playground:Intermediates:0"] = E("EET_PLAYGROUND_INTERMEDIATE");
        builder.Configuration["FiscalCz:Authority:Playground:SignerCommonName"] = E("EET_PLAYGROUND_SIGNER");
        builder.Configuration["Eolent:DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "e6-keys-" + Guid.NewGuid());
        builder.Services.AddEolent(m => m.AddModule(new FiscalCzModule()));
        builder.Services.AddEolentTenancy();
        builder.Services.AddSingleton<ITenantDirectory>(new Tenants());
        builder.Services.AddEolentAuthorization(o => o.HostPrincipalsMayHoldTenantPermissions = true);
        var admin = Guid.Parse("a0000000-0000-4000-8000-0000000000aa");
        var grants = new InMemoryGrantStore();
        grants.Set(admin, ConformanceFixture.TenantA, true);
        builder.Services.AddSingleton<IGrantStore>(grants);
        builder.Services.AddSingleton<IFeatureOverrideStore, InMemoryFeatureOverrideStore>();
        builder.Services.AddSingleton<ISettingStore, InMemorySettingStore>();
        builder.Services.AddEolentSettings();
        builder.Services.AddEolentListQueries();
        builder.Services.AddEolentData<Context>((_, o) => o.UseEolentPostgreSql(cs));
        builder.Services.AddEolentOutbox();
        builder.Services.AddEolentDataProtection(builder.Configuration);
        builder.Services.AddSingleton<Eolent.Kernel.Jobs.IJobStarter>(sp => new NoStarter(sp));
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
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(new TestPrincipal("test", admin, ConformanceFixture.TenantA)));
        var responses = new List<string>();
        async Task<(int Status, JsonElement Body)> Call(HttpMethod method, string url, object? body = null, string? key = null)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            if (key is not null)
            {
                request.Headers.Add("Idempotency-Key", key);
            }

            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            responses.Add(text);
            output.WriteLine($"{method} {url} -> {(int)response.StatusCode}");
            return ((int)response.StatusCode, text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default);
        }

        var p12 = Convert.ToBase64String(File.ReadAllBytes(E("EET_PLAYGROUND_P12")!));
        var password = File.ReadAllText(E("EET_PLAYGROUND_P12_PASSWORD_FILE")!).Trim();
        var eic = E("EET_PLAYGROUND_EIC")!;
        var created = await Call(HttpMethod.Post, "/api/v1/fiscal-cz/taxpayers", new { sellerId = Guid.NewGuid(), eicPopl = eic, environment = "playground", responseTimeLimitSeconds = 10 });
        Assert.Equal(201, created.Status);
        var id = created.Body.GetProperty("id").GetString();
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/api/v1/fiscal-cz/taxpayers/{id}/certificate", new { certificate = p12, password })).Status);
        var tested = await Call(HttpMethod.Post, $"/api/v1/fiscal-cz/taxpayers/{id}/test");
        Assert.Equal("works", tested.Body.GetProperty("result").GetString());
        var enabled = await Call(HttpMethod.Patch, $"/api/v1/fiscal-cz/taxpayers/{id}", new { enabled = true });
        Assert.True(enabled.Body.GetProperty("enabled").GetBoolean());
        var unit = await Call(HttpMethod.Post, "/api/v1/fiscal-cz/units", new { taxpayerId = id, idJednotky = 11, name = "E6 shop" });
        Assert.Equal(201, unit.Status);
        var number = "E2E/" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var soldAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        object Body(decimal amount) => new { taxpayerId = id, idJednotky = 11, idPokl = "K1", poradCis = number, datTrzby = soldAt, celkTrzba = amount };
        var key = "pg-" + number;
        var sale = await Call(HttpMethod.Post, "/api/v1/fiscal-cz/sales?wait=10", Body(99.90m), key);
        Assert.Equal(202, sale.Status);
        var saleId = sale.Body.GetProperty("id").GetString();
        var state = sale.Body.GetProperty("state").GetString();
        for (var i = 0; i < 30 && (state is "pending" or "sending"); i++)
        {
            await Task.Delay(2000);
            state = (await Call(HttpMethod.Get, $"/api/v1/fiscal-cz/sales/{saleId}")).Body.GetProperty("state").GetString();
        }

        Assert.Equal("acknowledged", state);
        var detail = await Call(HttpMethod.Get, $"/api/v1/fiscal-cz/sales/{saleId}");
        Assert.NotNull(detail.Body.GetProperty("pok").GetString());
        Assert.True(detail.Body.GetProperty("playground").GetBoolean());
        var attempt = Assert.Single(detail.Body.GetProperty("attemptList").EnumerateArray());
        Assert.Equal("Acknowledged", attempt.GetProperty("outcome").GetString());
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", attempt.GetProperty("uuidZpravy").GetString()!);

        // The same key and body returns the same sale and sends nothing; the same key with another body is refused.
        var replay = await Call(HttpMethod.Post, "/api/v1/fiscal-cz/sales", Body(99.90m), key);
        Assert.Equal((202, saleId), (replay.Status, replay.Body.GetProperty("id").GetString()));
        Assert.Equal(422, (await Call(HttpMethod.Post, "/api/v1/fiscal-cz/sales", Body(5m), key)).Status);

        // Nothing the API answered held the certificate's password or the protected values.
        Assert.DoesNotContain(responses, r => r.Contains(password, StringComparison.Ordinal) || r.Contains("certificateProtected", StringComparison.OrdinalIgnoreCase) || r.Contains(p12[..64], StringComparison.Ordinal));
    }
}
