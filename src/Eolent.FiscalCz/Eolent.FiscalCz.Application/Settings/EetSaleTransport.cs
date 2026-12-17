using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Eolent.FiscalCz.Client;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;
using Eolent.FiscalCz.Sales;
using Microsoft.Extensions.Options;

namespace Eolent.FiscalCz.Application.Settings;

/// <summary>The configuration of one authority environment, from the deployment. Nothing of it is a constant of this code (hub ADR 0030): the address, the trust and the subject of the answer's signer all come from the operator.</summary>
public sealed class AuthorityEnvironmentOptions
{
    /// <summary>The service address. It must be https.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>Paths of PEM files with the roots the answers' signer must chain to.</summary>
    public List<string> Roots { get; set; } = [];

    /// <summary>Paths of PEM files with intermediate certificates the chain may use.</summary>
    public List<string> Intermediates { get; set; } = [];

    /// <summary>The common name the answers' signer must have (T8).</summary>
    public string? SignerCommonName { get; set; }
}

/// <summary>The authority's environments, bound to <c>FiscalCz:Authority</c>.</summary>
public sealed class AuthorityOptions
{
    /// <summary>The test system.</summary>
    public AuthorityEnvironmentOptions Playground { get; set; } = new();

    /// <summary>The live system.</summary>
    public AuthorityEnvironmentOptions Production { get; set; } = new();

    /// <summary>The options of a named environment, or null for a name that is not one.</summary>
    public AuthorityEnvironmentOptions? Of(string environment) => environment switch
    {
        FiscalEnvironments.Playground => Playground,
        FiscalEnvironments.Production => Production,
        _ => null,
    };
}

/// <summary>Keeps one HTTP client per environment and response-time limit, and the trust of each environment, for the life of the process, so connections are reused and a new one resolves the name again (T4).</summary>
public sealed class EetClientPool : IDisposable
{
    private readonly IOptionsMonitor<AuthorityOptions> _options;
    private readonly ConcurrentDictionary<(string Environment, int LimitSeconds), EetClient> _clients = new();
    private readonly ConcurrentDictionary<string, AuthorityTrust> _trust = new();

    /// <summary>Creates the pool.</summary>
    public EetClientPool(IOptionsMonitor<AuthorityOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>The client and trust for an environment, or null when the deployment has not configured it.</summary>
    public (EetClient Client, AuthorityTrust Trust)? Get(string environment, int limitSeconds)
    {
        if (_options.CurrentValue.Of(environment) is not { Endpoint: { } endpoint, SignerCommonName: { Length: > 0 } signer } configured || configured.Roots.Count == 0)
        {
            return null;
        }

        var client = _clients.GetOrAdd((environment, limitSeconds), _ =>
        {
            var options = new EetClientOptions { Endpoint = endpoint, ResponseTimeLimit = TimeSpan.FromSeconds(limitSeconds) };
            options.Validate();
            return new EetClient(options);
        });
        var trust = _trust.GetOrAdd(environment, _ => new AuthorityTrust(Load(configured.Roots), Load(configured.Intermediates), signer));
        return (client, trust);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }
    }

    private static List<X509Certificate2> Load(IEnumerable<string> paths) => [.. paths.Select(static path => X509Certificate2.CreateFromPem(File.ReadAllText(path)))];
}

/// <summary>The real <see cref="ISaleTransport"/>: opens the taxpayer's certificate, and sends through the client of the taxpayer's environment. A certificate that cannot be opened, or an environment that is not configured, is a transient failure with a problem code: the sale waits and the operator fixes the setting (T3).</summary>
public sealed class EetSaleTransport : ISaleTransport
{
    private readonly EetClientPool _pool;
    private readonly TaxpayerCertificates _certificates;

    /// <summary>Creates the transport.</summary>
    public EetSaleTransport(EetClientPool pool, TaxpayerCertificates certificates)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(certificates);
        _pool = pool;
        _certificates = certificates;
    }

    /// <inheritdoc />
    public async Task<AttemptResult> SendAsync(RegisteredSale sale, Taxpayer taxpayer, AttemptPlan plan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(taxpayer);
        ArgumentNullException.ThrowIfNull(plan);
        if (_pool.Get(taxpayer.Environment, taxpayer.ResponseTimeLimitSeconds) is not { } connection)
        {
            return Waiting("environment");
        }

        using var certificate = _certificates.Load(taxpayer);
        if (certificate is null)
        {
            return Waiting("certificate");
        }

        var values = new SaleValues(sale.EicPopl!, sale.IdJednotky!.Value, sale.IdPokl!, sale.PoradCis!, SaleDerivation.SoldAt(sale.DatTrzby!.Value), sale.CelkTrzba!.Value);
        var environment = taxpayer.Environment == FiscalEnvironments.Production ? EetEnvironment.Production : EetEnvironment.Playground;
        return await new AttemptSender(connection.Client, connection.Trust, environment).SendAsync(values, plan, certificate, now, cancellationToken).ConfigureAwait(false);
    }

    private static AttemptResult Waiting(string code)
        => new(new AnswerOutcome(AnswerOutcomeKind.Transient, null, false, false, null, []), null, null, [new LocalCheckProblem(code, "The sale waits: " + code + " is not set up.")]);
}
