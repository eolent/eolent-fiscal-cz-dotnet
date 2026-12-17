namespace Eolent.FiscalCz.Client;

/// <summary>What the client needs to call the authority. Every value is deployment configuration: an address is never a constant of this code.</summary>
public sealed record EetClientOptions
{
    /// <summary>The shortest response-time limit (PRD T4).</summary>
    public static readonly TimeSpan MinimumResponseTimeLimit = TimeSpan.FromSeconds(2);

    /// <summary>The default response-time limit (PRD T4).</summary>
    public static readonly TimeSpan DefaultResponseTimeLimit = TimeSpan.FromSeconds(5);

    /// <summary>The default life of a pooled connection. A new connection resolves the name again, which a DNS-balanced service needs.</summary>
    public static readonly TimeSpan DefaultConnectionLifetime = TimeSpan.FromMinutes(1);

    /// <summary>The address of the service, from the settings. It must be https; a loopback address may be http, for tests.</summary>
    public required Uri Endpoint { get; init; }

    /// <summary>How long a call may take: the taxpayer's response-time limit, at least 2 seconds.</summary>
    public TimeSpan ResponseTimeLimit { get; init; } = DefaultResponseTimeLimit;

    /// <summary>How long a connection is reused before a new one is made (and the name resolved again).</summary>
    public TimeSpan ConnectionLifetime { get; init; } = DefaultConnectionLifetime;

    /// <summary>Throws when the options cannot be used.</summary>
    public void Validate()
    {
        if (!Endpoint.IsAbsoluteUri || (Endpoint.Scheme != Uri.UriSchemeHttps && !(Endpoint.Scheme == Uri.UriSchemeHttp && Endpoint.IsLoopback)))
        {
            throw new ArgumentException("The endpoint must be an https address (http only for a loopback address).", nameof(Endpoint));
        }

        if (ResponseTimeLimit < MinimumResponseTimeLimit)
        {
            throw new ArgumentException("The response-time limit is at least 2 seconds.", nameof(ResponseTimeLimit));
        }

        if (ConnectionLifetime <= TimeSpan.Zero)
        {
            throw new ArgumentException("The connection lifetime must be positive.", nameof(ConnectionLifetime));
        }
    }
}
