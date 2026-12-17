using System.Text.Json;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Jobs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.FiscalCz.Api;

/// <summary>The endpoint that receives the events of the Payments add-on (PRD I1, hub spec/events.md sections 9 and 10): <c>POST /webhooks/fiscal-cz/{tenant}/payments</c>, outside the user API's authentication. The helper of the kernel limits the body, sets the tenant from the address, verifies the Standard Webhooks signature with the tenant's secret setting and handles each event id once; this class only turns a verified event into a stored sale.</summary>
public static class PaymentsWebhook
{
    /// <summary>The endpoint's name, used in the audit actor's component and in the idempotency key.</summary>
    public const string Name = "fiscal-cz-payments";

    /// <summary>The route.</summary>
    public const string Pattern = "/webhooks/fiscal-cz/{tenant}/payments";

    /// <summary>The tenant's secret setting that holds the signing secret of the Payments add-on's webhook subscription.</summary>
    public const string SecretSetting = "FiscalCz.Payments.WebhookSecret";

    /// <summary>The error code of the <c>409</c> the helper answers while the first request with the same event id still runs.</summary>
    public const string ProcessingErrorCode = "FiscalCz.Webhook.Processing";

    /// <summary>The event types of the Payments add-on that make sales (hub ADR 0030).</summary>
    public static readonly string[] EventTypes = ["payments.payment.received", "payments.payment.refunded", "payments.payment.reversed"];

    /// <summary>Maps the endpoint.</summary>
    public static IEndpointRouteBuilder MapPaymentsWebhook(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapEolentIncomingWebhook(
            Name,
            Pattern,
            options =>
            {
                options.TenantRouteParameter = "tenant";
                options.SecretSetting = SecretSetting;
                options.ProcessingErrorCode = ProcessingErrorCode;
            },
            HandleAsync);
        return endpoints;
    }

    /// <summary>Handles one verified notification: a payment event becomes a stored sale (and the send job is started), another type is ignored, a body that is not a payment record is a <c>422</c>.</summary>
    public static async Task<IResult> HandleAsync(IncomingWebhook hook, IServiceProvider services, CancellationToken cancellationToken)
    {
        JsonElement root;
        try
        {
            root = hook.ReadJson().RootElement;
        }
        catch (JsonException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The body is not JSON.");
        }

        var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (type is null || !EventTypes.Contains(type, StringComparer.Ordinal))
        {
            // Another type is not an error: the subscription may carry more than the sale rules need.
            return Results.Ok(new { outcome = "ignored" });
        }

        if (!root.TryGetProperty("data", out var data) || !PaymentRecordJson.TryRead(data, out var record, out _))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "The event's data is not a payment record.");
        }

        var result = await services.GetRequiredService<SaleIntakeService>().HandleAsync(record!, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == IntakeOutcome.Created)
        {
            await StartSendingAsync(services, cancellationToken).ConfigureAwait(false);
        }

        return Results.Ok(new { outcome = result.Outcome.ToString().ToLowerInvariant(), saleId = result.SaleId });
    }

    /// <summary>Starts the send job so the sale does not wait for the next sweep. It is best effort: the sweep picks the sale up anyway (T6), and the call to the authority is made by the job, never here.</summary>
    private static async Task StartSendingAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<IJobStarter>().StartAsync(FiscalCzJobs.SendPendingSales, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(Name).LogWarning(e, "The send job could not be started after a sale was stored; the sweep sends it.");
        }
    }
}

/// <summary>Finds the tenant of the endpoint from the address. The segment is the tenant's id; whether the tenant is registered is decided by the signature, which is checked with the secret setting of that tenant: a tenant that never set the secret cannot be verified, and the helper answers it like any failed verification.</summary>
public sealed class PaymentsWebhookRegistrations : IIncomingWebhookRegistrations
{
    /// <inheritdoc />
    public Task<Guid?> FindTenantAsync(string endpoint, string segment, CancellationToken cancellationToken)
        => Task.FromResult<Guid?>(endpoint == PaymentsWebhook.Name && Guid.TryParse(segment, out var tenant) && tenant != Guid.Empty ? tenant : null);
}
