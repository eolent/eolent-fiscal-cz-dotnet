using Eolent.FiscalCz.Application;
using Eolent.Kernel.Jobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eolent.FiscalCz.Api;

/// <summary>The sweep of PRD T6: every interval (15 seconds) it starts the send job, so a sale that waits, a retry that is due and a sale of a sender that crashed are all picked up. The jobs contract has no sub-minute schedule, so the schedule is this loop and the work is the job; the jobs module runs one run of a job per tenant at a time.</summary>
public sealed partial class SaleSweepService : BackgroundService
{
    private readonly IJobStarter _starter;
    private readonly IOptions<SaleSenderOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SaleSweepService> _logger;

    /// <summary>Creates the service.</summary>
    public SaleSweepService(IJobStarter starter, IOptions<SaleSenderOptions> options, TimeProvider time, ILogger<SaleSweepService> logger)
    {
        ArgumentNullException.ThrowIfNull(starter);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _starter = starter;
        _options = options;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.Value.SweepInterval, _time);
        do
        {
            try
            {
                await _starter.StartAsync(FiscalCzJobs.SendPendingSales, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogSweepFailed(e);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sweep could not start the send job; it tries again at the next tick.")]
    private partial void LogSweepFailed(Exception exception);
}
