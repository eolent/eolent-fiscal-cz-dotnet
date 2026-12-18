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

/// <summary>What a connection test found (PRD A4).</summary>
/// <param name="Result"><c>works</c> (the authority answered the verification as a pass), <c>reportsError</c> (it answered with an error code), <c>noAnswer</c> (no usable answer), or <c>notReady</c> (a local check or a missing setting stopped the call).</param>
/// <param name="ErrorCode">The authority's error code for <c>reportsError</c>.</param>
/// <param name="Warnings">The warning codes that came with the answer.</param>
/// <param name="Problems">The codes of what stopped the call, for <c>notReady</c>; never a value of a secret.</param>
public sealed record ConnectionTestOutcome(string Result, int? ErrorCode, IReadOnlyList<int> Warnings, IReadOnlyList<string> Problems)
{
    /// <summary>The result of a passed test.</summary>
    public const string Works = "works";

    /// <summary>Whether the authority answered the verification as a pass.</summary>
    public bool Passed => Result == Works;
}

/// <summary>Sends a verification-mode message for a taxpayer (PRD C1, A4). It registers nothing and stores nothing.</summary>
public interface IConnectionProbe
{
    /// <summary>Tests the taxpayer's certificate and environment against the authority.</summary>
    Task<ConnectionTestOutcome> TestAsync(Taxpayer taxpayer, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The real probe, over the same client pool and certificates as the sender. The test value is fixed and obviously a test: the taxpayer's unit and point of sale (or 11 and TEST), the number <c>TEST/1</c>, and an amount of zero.</summary>
public sealed class EetConnectionProbe : IConnectionProbe
{
    private readonly EetClientPool _pool;
    private readonly TaxpayerCertificates _certificates;

    /// <summary>Creates the probe.</summary>
    public EetConnectionProbe(EetClientPool pool, TaxpayerCertificates certificates)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(certificates);
        _pool = pool;
        _certificates = certificates;
    }

    /// <inheritdoc />
    public async Task<ConnectionTestOutcome> TestAsync(Taxpayer taxpayer, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taxpayer);
        if (_pool.Get(taxpayer.Environment, taxpayer.ResponseTimeLimitSeconds) is not { } connection)
        {
            return NotReady("environment");
        }

        using var certificate = _certificates.Load(taxpayer);
        if (certificate is null)
        {
            return NotReady("certificate");
        }

        var unit = int.TryParse(taxpayer.DefaultUnit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 11;
        var values = new SaleValues(taxpayer.EicPopl, unit, taxpayer.DefaultPointOfSale ?? "TEST", "TEST/1", SaleDerivation.SoldAt(now), 0m);
        var environment = taxpayer.Environment == FiscalEnvironments.Production ? EetEnvironment.Production : EetEnvironment.Playground;
        var result = await new AttemptSender(connection.Client, connection.Trust, environment).VerifyAsync(values, Guid.NewGuid().ToString(), certificate, now, cancellationToken).ConfigureAwait(false);
        return result.Outcome.Kind switch
        {
            AnswerOutcomeKind.ConnectionWorks => new ConnectionTestOutcome(ConnectionTestOutcome.Works, null, result.Outcome.Warnings, []),
            AnswerOutcomeKind.ReportsError => new ConnectionTestOutcome("reportsError", result.Outcome.ErrorCode, result.Outcome.Warnings, []),
            _ when result.LocalProblems.Count > 0 => new ConnectionTestOutcome("notReady", null, [], [.. result.LocalProblems.Select(static p => p.Code)]),
            _ => new ConnectionTestOutcome("noAnswer", null, [], []),
        };
    }

    private static ConnectionTestOutcome NotReady(string code) => new("notReady", null, [], [code]);
}
