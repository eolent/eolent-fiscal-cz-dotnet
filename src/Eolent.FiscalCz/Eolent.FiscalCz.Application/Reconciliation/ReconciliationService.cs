using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eolent.FiscalCz.Application.Reconciliation;

/// <summary>The records of the Payments add-on, read through its API (hub ADR 0030). The implementation lives in the infrastructure layer; nothing here references a Payments type.</summary>
public interface IPaymentsSource
{
    /// <summary>All records (payments, refunds and reversals) of a seller since a time, in the current tenant.</summary>
    Task<IReadOnlyList<PaymentRecord>> ListAsync(Guid sellerId, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>One record by id, for an original that is before the window; null when there is none.</summary>
    Task<PaymentRecord?> GetAsync(Guid paymentId, CancellationToken cancellationToken);
}

/// <summary>The configuration of the reconciliation, bound to <c>FiscalCz:Reconciliation</c>.</summary>
public sealed class ReconciliationOptions
{
    /// <summary>How far back the job lists (PRD I2). The webhook delivery is retried for 24 hours, so 72 is a wide margin.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromHours(72);
}

/// <summary>What one reconciliation did.</summary>
/// <param name="Listed">The records the Payments API listed.</param>
/// <param name="Created">The sales that were missing and are now stored.</param>
/// <param name="Conflicts">The records another writer stored first; they are fine and need nothing.</param>
/// <param name="FailedSellers">The sellers whose records could not be listed.</param>
public sealed record ReconciliationResult(int Listed, int Created, int Conflicts, int FailedSellers);

/// <summary>Reconciliation (PRD I2): lists the last 72 hours of every enabled taxpayer's seller from the Payments API, applies the sale rules to each record as to an event, and creates the sales that are missing. An original is handled before the refunds and reversals that point at it, also one before the window. A record that has a sale creates nothing (O2), so it is safe beside the webhook and when run again. It never calls the authority.</summary>
public sealed partial class ReconciliationService
{
    private const int MaxOriginalDepth = 5;

    private readonly ITaxpayerStore _taxpayers;
    private readonly ISaleStore _sales;
    private readonly IPaymentsSource _source;
    private readonly SaleIntakeService _intake;
    private readonly IOptions<ReconciliationOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ReconciliationService> _logger;

    /// <summary>Creates the service.</summary>
    public ReconciliationService(ITaxpayerStore taxpayers, ISaleStore sales, IPaymentsSource source, SaleIntakeService intake, IOptions<ReconciliationOptions> options, TimeProvider time, ILogger<ReconciliationService> logger)
    {
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(sales);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(intake);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _taxpayers = taxpayers;
        _sales = sales;
        _source = source;
        _intake = intake;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <summary>Runs one reconciliation for the current tenant.</summary>
    public async Task<ReconciliationResult> RunAsync(CancellationToken cancellationToken)
    {
        var since = _time.GetUtcNow() - _options.Value.Window;
        var listed = new Dictionary<Guid, PaymentRecord>();
        var failedSellers = 0;
        foreach (var seller in (await _taxpayers.EnabledAsync(cancellationToken).ConfigureAwait(false)).Select(static t => t.SellerId).Distinct())
        {
            try
            {
                foreach (var record in await _source.ListAsync(seller, since, cancellationToken).ConfigureAwait(false))
                {
                    listed[record.PaymentId] = record;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failedSellers++;
                LogListFailed(e, seller);
            }
        }

        var handled = new HashSet<Guid>();
        var created = 0;
        var conflicts = 0;
        foreach (var record in listed.Values.OrderBy(static r => r.PaidAt).ThenBy(static r => r.PaymentId))
        {
            var (c, k) = await HandleAsync(record, listed, handled, 0, cancellationToken).ConfigureAwait(false);
            created += c;
            conflicts += k;
        }

        LogDone(listed.Count, created, conflicts, failedSellers);
        return new ReconciliationResult(listed.Count, created, conflicts, failedSellers);
    }

    private async Task<(int Created, int Conflicts)> HandleAsync(PaymentRecord record, Dictionary<Guid, PaymentRecord> listed, HashSet<Guid> handled, int depth, CancellationToken cancellationToken)
    {
        if (!handled.Add(record.PaymentId))
        {
            return (0, 0);
        }

        var created = 0;
        var conflicts = 0;
        if (record.OriginalPaymentId is { } originalId && depth < MaxOriginalDepth && await _sales.FindByPaymentAsync(originalId, cancellationToken).ConfigureAwait(false) is null)
        {
            var original = listed.GetValueOrDefault(originalId) ?? await _source.GetAsync(originalId, cancellationToken).ConfigureAwait(false);
            if (original is not null)
            {
                (created, conflicts) = await HandleAsync(original, listed, handled, depth + 1, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            var result = await _intake.HandleAsync(record, cancellationToken).ConfigureAwait(false);
            created += result.Outcome == IntakeOutcome.Created ? 1 : 0;
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            // The webhook, or another run, stored it first: that is the outcome reconciliation wants.
            conflicts++;
        }

        return (created, conflicts);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The records of seller {SellerId} could not be listed from the Payments API; the run goes on with the others and the job is tried again.")]
    private partial void LogListFailed(Exception exception, Guid sellerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reconciliation listed {Listed} records, created {Created} sales, {Conflicts} were stored by another writer first, {FailedSellers} sellers could not be listed.")]
    private partial void LogDone(int listed, int created, int conflicts, int failedSellers);
}

/// <summary>The job that runs <see cref="ReconciliationService"/> in the tenant it runs for. A seller that could not be listed makes the run fail after the others were handled, so the jobs module tries it again.</summary>
public sealed class ReconcilePaymentsJob : IJob
{
    private readonly ReconciliationService _service;

    /// <summary>Creates the job; it lives as long as one run.</summary>
    public ReconcilePaymentsJob(ReconciliationService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var result = await _service.RunAsync(cancellationToken).ConfigureAwait(false);
        if (result.FailedSellers > 0)
        {
            throw new InvalidOperationException("The Payments API could not be read for every seller.");
        }
    }
}
