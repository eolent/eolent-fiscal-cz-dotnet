using Eolent.FiscalCz.Application;
using Eolent.Kernel.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eolent.FiscalCz.Api;

/// <summary>Starts the reconciliation job once after the sidecar starts (PRD I2), so a sidecar that was down longer than the webhook's retries catches up at once instead of at the next hour. A failure to start is logged; the hourly schedule still runs.</summary>
public sealed partial class ReconcileOnStartService : BackgroundService
{
    private readonly IJobStarter _starter;
    private readonly ILogger<ReconcileOnStartService> _logger;

    /// <summary>Creates the service.</summary>
    public ReconcileOnStartService(IJobStarter starter, ILogger<ReconcileOnStartService> logger)
    {
        ArgumentNullException.ThrowIfNull(starter);
        ArgumentNullException.ThrowIfNull(logger);
        _starter = starter;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _starter.StartAsync(FiscalCzJobs.ReconcilePayments, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogStartFailed(e);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The reconciliation could not be started after start-up; the hourly schedule runs it.")]
    private partial void LogStartFailed(Exception exception);
}
