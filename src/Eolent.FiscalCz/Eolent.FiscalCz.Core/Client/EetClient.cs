using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using Eolent.FiscalCz.Message;

namespace Eolent.FiscalCz.Client;

/// <summary>How a call ended.</summary>
public enum CallStatus
{
    /// <summary>An HTTP 200 with a body.</summary>
    Answered = 0,

    /// <summary>Another status: 5xx, or anything that is not an answer. A transient failure (PRD T2).</summary>
    HttpError,

    /// <summary>The response-time limit passed.</summary>
    Timeout,

    /// <summary>The connection failed or was closed with no answer, including DNS and TLS errors.</summary>
    NoAnswer,
}

/// <summary>The result of one call.</summary>
/// <param name="Status">How the call ended.</param>
/// <param name="HttpStatus">The HTTP status, when there was one.</param>
/// <param name="Body">The answer's body, when there was one.</param>
/// <param name="GlobalTransactionId">The authority's X-Global-Transaction-Id of the answer, kept for support.</param>
public sealed record CallResult(CallStatus Status, int? HttpStatus, string? Body, string? GlobalTransactionId);

/// <summary>Posts a signed request to the authority: SOAP 1.1 over HTTPS (TLS 1.2 or later), no client TLS certificate, one attempt per call and a response-time limit. It never retries: the outbox decides that. The connection lifetime is limited so that a new connection resolves the name again.</summary>
public sealed class EetClient : IDisposable
{
    private readonly EetClientOptions _options;
    private readonly HttpClient _http;

    /// <summary>Makes a client from options that come from the settings.</summary>
    public EetClient(EetClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = options.ConnectionLifetime,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            SslOptions = { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestVersion = HttpVersion.Version11, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
    }

    /// <summary>Sends one attempt.</summary>
    public async Task<CallResult> SendAsync(string envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_options.ResponseTimeLimit);
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
        {
            Content = new StringContent(envelope, new UTF8Encoding(false), new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" }),
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", "\"" + EetNames.SoapAction + "\"");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
            var transaction = response.Headers.TryGetValues("X-Global-Transaction-Id", out var values) ? values.FirstOrDefault() : null;
            return response.StatusCode == HttpStatusCode.OK
                ? new CallResult(CallStatus.Answered, 200, body, transaction)
                : new CallResult(CallStatus.HttpError, (int)response.StatusCode, body, transaction);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CallResult(CallStatus.Timeout, null, null, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or AuthenticationException)
        {
            return new CallResult(CallStatus.NoAnswer, null, null, null);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();
}
