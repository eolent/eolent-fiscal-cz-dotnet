using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eolent.FiscalCz.Application.Reconciliation;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Http;

namespace Eolent.FiscalCz.Infrastructure;

/// <summary>The Payments add-on's API as the sidecar reads it (hub ADR 0030): <c>GET /api/v1/payments</c> filtered by seller and paid time, in cursor pages, and <c>GET /api/v1/payments/{id}</c>. The base address and the bearer token are settings of the tenant (<see cref="Settings"/>), read for every call by the kernel's outgoing client; the token is a secret setting and is never logged.</summary>
public sealed class PaymentsApiClient : IPaymentsSource
{
    /// <summary>The names of the settings, and of the client in logs and metrics.</summary>
    public static class Settings
    {
        /// <summary>The client's name.</summary>
        public const string ClientName = "FiscalCz.Payments";

        /// <summary>The base address of the Payments API.</summary>
        public const string BaseAddress = "FiscalCz.Payments.BaseAddress";

        /// <summary>The bearer token that may read payments (a secret setting).</summary>
        public const string ApiToken = "FiscalCz.Payments.ApiToken";
    }

    private const int PageSize = 200;
    private const int MaxPages = 200;

    private readonly HttpClient _http;

    /// <summary>Creates the client over the kernel's outgoing client.</summary>
    public PaymentsApiClient(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PaymentRecord>> ListAsync(Guid sellerId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var records = new List<PaymentRecord>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = "api/v1/payments?limit=" + PageSize.ToString(CultureInfo.InvariantCulture)
                + "&sort=-paidAt&filter%5BsellerId%5D=" + sellerId.ToString("D")
                + "&filter%5BpaidAt%5D%5Bgte%5D=" + Uri.EscapeDataString(since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
                + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor));
            using var response = await _http.GetAsync(new Uri(url, UriKind.Relative), cancellationToken).ConfigureAwait(false);
            await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var item in body.RootElement.GetProperty("items").EnumerateArray())
            {
                if (Read(item) is { } record)
                {
                    records.Add(record);
                }
            }

            cursor = body.RootElement.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (cursor is null)
            {
                return records;
            }
        }

        throw new InvalidOperationException("The Payments listing has more pages than the reconciliation reads.");
    }

    /// <inheritdoc />
    public async Task<PaymentRecord?> GetAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(new Uri("api/v1/payments/" + paymentId.ToString("D"), UriKind.Relative), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await response.EnsureSuccessOrThrowAsync(cancellationToken).ConfigureAwait(false);
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        return Read(body.RootElement);
    }

    /// <summary>Reads a record of the listing. The API names the id <c>id</c>; the event data names it <c>paymentId</c>, which the Core's reader expects. A record that cannot be read is left out, and the others still count.</summary>
    internal static PaymentRecord? Read(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || JsonNode.Parse(item.GetRawText()) is not JsonObject node)
        {
            return null;
        }

        if (!node.ContainsKey("paymentId") && node["id"] is { } id)
        {
            node["paymentId"] = id.DeepClone();
        }

        using var document = JsonDocument.Parse(node.ToJsonString());
        return PaymentRecordJson.TryRead(document.RootElement, out var record, out _) ? record : null;
    }
}
