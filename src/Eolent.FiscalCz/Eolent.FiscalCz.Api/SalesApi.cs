using System.Globalization;
using System.Text.Json.Serialization;
using Eolent.FiscalCz.Application;
using Eolent.FiscalCz.Application.Sales;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Outbox;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Manifests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Eolent.FiscalCz.Api;

/// <summary>A sale as the API shows it (PRD A1): the state, the acknowledgement code, the errors, the late and overdue marks. Times are UTC. The six values are null for a sale that was rejected before it had them.</summary>
public record SaleResponse(
    Guid Id,
    Guid TaxpayerId,
    string Environment,
    string Source,
    Guid? PaymentId,
    Guid? InvoiceId,
    string? EicPopl,
    int? IdJednotky,
    string? IdPokl,
    string? PoradCis,
    DateTimeOffset? DatTrzby,
    decimal? CelkTrzba,
    string State,
    string? RejectionReason,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? Pok,
    bool Late,
    bool Overdue,
    bool Playground,
    IReadOnlyList<int> Warnings,
    int? LastErrorCode,
    string? LastErrorText,
    string? LastTransactionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Version);

/// <summary>One attempt of a sale (PRD O4): its own number and message uuid, what the authority answered, and the signed request and the answer as they were. Neither holds a secret.</summary>
public sealed record SaleAttemptResponse(
    int Number,
    string UuidZpravy,
    bool PrvniZaslani,
    DateTimeOffset StartedAt,
    string? Outcome,
    int? ErrorCode,
    string? TransactionId,
    string? SignedRequest,
    string? Answer);

/// <summary>A sale with its attempts. The record's own fields are repeated in the constructor so the description of the response lists them as required.</summary>
public sealed record SaleDetailResponse(
    Guid Id,
    Guid TaxpayerId,
    string Environment,
    string Source,
    Guid? PaymentId,
    Guid? InvoiceId,
    string? EicPopl,
    int? IdJednotky,
    string? IdPokl,
    string? PoradCis,
    DateTimeOffset? DatTrzby,
    decimal? CelkTrzba,
    string State,
    string? RejectionReason,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? Pok,
    bool Late,
    bool Overdue,
    bool Playground,
    IReadOnlyList<int> Warnings,
    int? LastErrorCode,
    string? LastErrorText,
    string? LastTransactionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Version,
    IReadOnlyList<SaleAttemptResponse> AttemptList)
    : SaleResponse(Id, TaxpayerId, Environment, Source, PaymentId, InvoiceId, EicPopl, IdJednotky, IdPokl, PoradCis, DatTrzby, CelkTrzba, State, RejectionReason, Attempts, NextAttemptAt, Pok, Late, Overdue, Playground, Warnings, LastErrorCode, LastErrorText, LastTransactionId, CreatedAt, UpdatedAt, Version);

/// <summary>The envelope of a list of sales (spec/api-conventions.md section 5).</summary>
public sealed record SaleListResponse(IReadOnlyList<SaleResponse> Items, string? NextCursor, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null);

/// <summary>The answer to a direct registration (A3): the sale's id and where it is. <c>pok</c> is set when the authority acknowledged it within the <c>wait</c> the caller asked for.</summary>
public sealed record RegisteredSaleResponse(Guid Id, string State, string? Pok, bool Late, bool Playground);

/// <summary>The sales operations (PRD A1 to A3): list and read, resend, register directly. The call to the authority is made by the send job, never in these handlers (ADR 0030).</summary>
public static class SalesApi
{
    private const string CursorPurpose = "fiscal-cz-sales";

    /// <summary>The longest a caller may ask the registration to wait for the acknowledgement.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private static readonly ListQuerySpec Spec = new()
    {
        Filterable =
        [
            new ListFilterSpec("taxpayerId", ListFilterType.Uuid),
            new ListFilterSpec("state"),
            new ListFilterSpec("createdAt", ListFilterType.Timestamp, Range: true),
        ],
        Sortable = ["createdAt"],
        DefaultSort = new ListSort("createdAt", Descending: true),
    };

    /// <summary>Maps the operations.</summary>
    public static IEndpointRouteBuilder MapSales(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet("/api/v1/fiscal-cz/sales", (Func<HttpContext, ISaleStore, TimeProvider, ListCursorCodec, Task<IResult>>)ListAsync)
            .RequirePermission("FiscalCz.Sales.Read")
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzSalesList", Tenancy.TenantScoped, "RegisteredSale", "The sales of the current tenant, newest first, with the state, the acknowledgement code, the errors and the late and overdue marks; filter[taxpayerId], filter[state] and a range of filter[createdAt] ([gte], [gt], [lte], [lt]).")
            .EolentList(Spec)
            .Produces<SaleListResponse>(StatusCodes.Status200OK);
        endpoints.MapGet("/api/v1/fiscal-cz/sales/{saleId}", (Func<string, HttpContext, ISaleStore, TimeProvider, Task<IResult>>)GetAsync)
            .RequirePermission("FiscalCz.Sales.Read")
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzSalesGet", Tenancy.TenantScoped, "RegisteredSale", "One sale with its attempts: the signed request and the answer of each.")
            .Produces<SaleDetailResponse>(StatusCodes.Status200OK);
        endpoints.MapPost("/api/v1/fiscal-cz/sales/{saleId}/resend", (Func<string, HttpContext, SaleCommandService, ISaleStore, TimeProvider, Task<IResult>>)ResendAsync)
            .RequirePermission("FiscalCz.Sales.Resend")
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzSalesResend", Tenancy.TenantScoped, "RegisteredSale", "Put a rejected sale back to pending after a fix. It keeps its six values; its next attempt is a repeat (prvni_zaslani false, a new uuid_zpravy). 409 for a sale that is not rejected, 422 for one that was rejected before it had its values.")
            .Produces<SaleResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        endpoints.MapPost("/api/v1/fiscal-cz/sales", (Func<HttpContext, SaleCommandService, ISaleStore, IServiceProvider, Task<IResult>>)RegisterAsync)
            .RequirePermission("FiscalCz.Sales.Register")
            .EolentOperation(FiscalCzEndpoints.Module, "fiscalCzSalesRegister", Tenancy.TenantScoped, "RegisteredSale", "Register a sale directly, for a cash register that does not use Payments: the taxpayer, the unit, the point of sale, the number, the time and the amount. Needs an Idempotency-Key; the same key and body returns the first answer, the same key and another body is 422. Answers 202 with the sale's id; the query wait (seconds, at most 10) holds the answer until the acknowledgement arrives.")
            .Accepts<RegisterSale>("application/json")
            // The key is checked by this module (A3 requires it and keeps it unique per tenant), so the operation is not made idempotent by the platform; it only declares the header and the wait, so that a typed client can send them.
            .WithMetadata(new EolentIdempotentAttribute())
            .WithQueryParameter("wait", "integer", "Seconds (0 to 10) to hold the answer until the acknowledgement arrives; without it the answer is immediate.")
            .Produces<RegisteredSaleResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        return endpoints;
    }

    private static SaleResponse Show(RegisteredSale s, DateTimeOffset now) => new(
        s.Id, s.TaxpayerId, s.Environment, s.Source, s.PaymentId, s.InvoiceId, s.EicPopl, s.IdJednotky, s.IdPokl, s.PoradCis, s.DatTrzby, s.CelkTrzba, s.State, s.RejectionReason, s.Attempts, s.NextAttemptAt, s.Pok, s.Late,
        IsOverdue(s, now), s.Playground, Warnings(s.Warnings), s.LastErrorCode, s.LastErrorText, s.LastTransactionId, s.CreatedAt, s.UpdatedAt, s.Version);

    private static bool IsOverdue(RegisteredSale s, DateTimeOffset now) => s.State != "acknowledged" && s.DatTrzby is { } at && now - at >= TimeSpan.FromHours(SaleOutbox.OverdueHours[0]);

    private static List<int> Warnings(string? text) => string.IsNullOrEmpty(text) ? [] : [.. text.Split(',').Select(static n => int.Parse(n, CultureInfo.InvariantCulture))];

    private static Guid ParseId(string text) => Guid.TryParse(text, out var id) ? id : throw EolentException.NotFound();

    private static async Task<IResult> ListAsync(HttpContext context, ISaleStore store, TimeProvider time, ListCursorCodec codec)
    {
        var request = ListQueryParser.Parse(context.Request, Spec);
        var sort = request.Sort[0];
        if (request.Sort.Count > 1 || sort.Property != "createdAt")
        {
            throw new EolentValidationException([ValidationItem.InvalidParameter("sort")]);
        }

        Guid? taxpayer = request.Equal.TryGetValue("taxpayerId", out var ids) && ids.Count == 1 && ids[0] is Guid one ? one : null;
        string? state = request.Equal.TryGetValue("state", out var states) && states.Count == 1 ? Convert.ToString(states[0], CultureInfo.InvariantCulture) : null;
        DateTimeOffset? Bound(string op) => request.Ranges.FirstOrDefault(r => r.Property == "createdAt" && r.Operator == op)?.Value is DateTimeOffset at ? at : null;
        var filter = new SaleFilter(taxpayer, state, Bound("gte"), Bound("gt"), Bound("lte"), Bound("lt"));

        SalePosition? after = null;
        if (request.Cursor is not null)
        {
            var position = codec.Decode(CursorPurpose, request, request.Cursor);
            if (position is null || position.Count != 2 || !Guid.TryParse(position[1], out var id)
                || !DateTimeOffset.TryParse(position[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            {
                throw new EolentValidationException([ValidationItem.InvalidParameter("cursor")]);
            }

            after = new SalePosition(created, id);
        }

        int? total = request.IncludeTotal ? await store.CountAsync(filter, context.RequestAborted).ConfigureAwait(false) : null;
        var page = await store.ListAsync(request.Limit, after, sort.Descending, filter, context.RequestAborted).ConfigureAwait(false);
        string? next = null;
        if (page.HasMore)
        {
            var last = page.Items[^1];
            next = codec.Encode(CursorPurpose, request, [last.CreatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), last.Id.ToString()]);
        }

        var now = time.GetUtcNow();
        return Results.Json(new SaleListResponse([.. page.Items.Select(s => Show(s, now))], next, total));
    }

    private static async Task<IResult> GetAsync(string saleId, HttpContext context, ISaleStore store, TimeProvider time)
    {
        var id = ParseId(saleId);
        var sale = await store.ReadAsync(id, context.RequestAborted).ConfigureAwait(false) ?? throw EolentException.NotFound();
        var attempts = await store.AttemptsAsync(id, context.RequestAborted).ConfigureAwait(false);
        var shown = Show(sale, time.GetUtcNow());
        return Results.Ok(new SaleDetailResponse(
            shown.Id, shown.TaxpayerId, shown.Environment, shown.Source, shown.PaymentId, shown.InvoiceId, shown.EicPopl, shown.IdJednotky, shown.IdPokl, shown.PoradCis, shown.DatTrzby, shown.CelkTrzba, shown.State, shown.RejectionReason,
            shown.Attempts, shown.NextAttemptAt, shown.Pok, shown.Late, shown.Overdue, shown.Playground, shown.Warnings, shown.LastErrorCode, shown.LastErrorText, shown.LastTransactionId, shown.CreatedAt, shown.UpdatedAt, shown.Version,
            [.. attempts.Select(static a => new SaleAttemptResponse(a.Number, a.UuidZpravy, a.PrvniZaslani, a.StartedAt, a.Outcome, a.ErrorCode, a.TransactionId, a.SignedRequest, a.Answer))]));
    }

    private static async Task<IResult> ResendAsync(string saleId, HttpContext context, SaleCommandService service, ISaleStore store, TimeProvider time)
    {
        var sale = await service.ResendAsync(ParseId(saleId), context.RequestAborted).ConfigureAwait(false);
        await StartSendingAsync(context.RequestServices, context.RequestAborted).ConfigureAwait(false);
        return Results.Ok(Show(sale, time.GetUtcNow()));
    }

    private static async Task<IResult> RegisterAsync(HttpContext context, SaleCommandService service, ISaleStore store, IServiceProvider services)
    {
        // The platform accepts the key and does not require one; registering does (A3), and the check comes before the body is looked at.
        if (string.IsNullOrWhiteSpace(context.Request.Headers["Idempotency-Key"]))
        {
            throw new EolentValidationException([new ValidationItem("Eolent.Validation.Required", null, "Idempotency-Key")]);
        }

        var wait = ParseWait(context.Request.Query["wait"]);
        var request = await context.Request.ReadFromJsonAsync<RegisterSale>(context.RequestAborted).ConfigureAwait(false) ?? throw new EolentValidationException([new ValidationItem("Eolent.Validation.Malformed")]);
        var result = await service.RegisterAsync(context.Request.Headers["Idempotency-Key"].ToString(), request, context.RequestAborted).ConfigureAwait(false);
        var sale = result.Sale;
        if (!result.Replayed)
        {
            await StartSendingAsync(services, context.RequestAborted).ConfigureAwait(false);
        }

        if (wait > TimeSpan.Zero)
        {
            sale = await WaitAsync(store, sale, wait, services.GetRequiredService<TimeProvider>(), context.RequestAborted).ConfigureAwait(false);
        }

        return Results.Json(new RegisteredSaleResponse(sale.Id, sale.State, sale.Pok, sale.Late, sale.Playground), statusCode: StatusCodes.Status202Accepted);
    }

    private static TimeSpan ParseWait(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return TimeSpan.Zero;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && TimeSpan.FromSeconds(seconds) <= MaxWait
            ? TimeSpan.FromSeconds(seconds)
            : throw new EolentValidationException([ValidationItem.InvalidParameter("wait")]);
    }

    /// <summary>Waits for the sender to settle the sale, reading it afresh every quarter of a second, for at most <paramref name="wait"/>. The caller's answer is the sale as it is then: still <c>pending</c> or <c>retryWait</c> when the acknowledgement did not arrive in time.</summary>
    private static async Task<RegisteredSale> WaitAsync(ISaleStore store, RegisteredSale sale, TimeSpan wait, TimeProvider time, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + wait;
        while (sale.State is not ("acknowledged" or "rejected") && time.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, time, cancellationToken).ConfigureAwait(false);
            sale = await store.ReadAsync(sale.Id, cancellationToken).ConfigureAwait(false) ?? sale;
        }

        return sale;
    }

    /// <summary>Starts the send job so the sale does not wait for the next sweep. Best effort: the sweep sends it anyway (T6), and the call to the authority is made by the job, never here.</summary>
    private static async Task StartSendingAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        try
        {
            await services.GetRequiredService<IJobStarter>().StartAsync(FiscalCzJobs.SendPendingSales, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger("FiscalCz.Sales").LogWarning(e, "The send job could not be started; the sweep sends the sale.");
        }
    }
}
