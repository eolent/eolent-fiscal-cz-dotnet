using Eolent.Kernel.Jobs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eolent.FiscalCz.Application;

/// <summary>The names of the module's jobs, as the manifest declares them.</summary>
public static class FiscalCzJobs
{
    /// <summary>Sends the sales that are due (PRD T6).</summary>
    public const string SendPendingSales = "FiscalCz.Sales.Send";

    /// <summary>Publishes the overdue alerts (T10).</summary>
    public const string CheckOverdueSales = "FiscalCz.Sales.CheckOverdue";

    /// <summary>Lists the Payments API's records and creates the missing sales (PRD I2).</summary>
    public const string ReconcilePayments = "FiscalCz.Payments.Reconcile";

    /// <summary>Publishes the certificate expiry alerts (C4).</summary>
    public const string CheckCertificates = "FiscalCz.Certificates.CheckExpiry";
}

/// <summary>The configuration of the sender, from the deployment (hub ADR 0030).</summary>
public sealed class SaleSenderOptions
{
    /// <summary>The most sales one run sends. After an outage the backlog is sent at this rate per run, so that it does not look like an attack on the authority (T11); with the sweep every 15 seconds the default is about 80 a minute.</summary>
    public int MaxSalesPerRun { get; set; } = 20;

    /// <summary>How often the sweep looks for sales that wait (T6).</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>The job that sends the sales that are due, in the tenant it runs for. A failure of one sale is logged and does not stop the others; a sale that was not settled is tried again when its claim expires (T7).</summary>
public sealed partial class SendPendingSalesJob : IJob
{
    private readonly SaleSender _sender;
    private readonly IOptions<SaleSenderOptions> _options;
    private readonly ILogger<SendPendingSalesJob> _logger;

    /// <summary>Creates the job; it lives as long as one run.</summary>
    public SendPendingSalesJob(SaleSender sender, IOptions<SaleSenderOptions> options, ILogger<SendPendingSalesJob> logger)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _sender = sender;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        foreach (var id in await _sender.DueAsync(_options.Value.MaxSalesPerRun, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await _sender.SendOneAsync(id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogSendFailed(e, id);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending sale {SaleId} failed; it is tried again when its claim expires.")]
    private partial void LogSendFailed(Exception exception, Guid saleId);
}

/// <summary>The job that publishes <c>fiscal-cz.sale.overdue</c> (T10).</summary>
public sealed class CheckOverdueSalesJob : IJob
{
    private readonly SaleSender _sender;

    /// <summary>Creates the job; it lives as long as one run.</summary>
    public CheckOverdueSalesJob(SaleSender sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        _sender = sender;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
        => await _sender.CheckOverdueAsync(500, cancellationToken).ConfigureAwait(false);
}
