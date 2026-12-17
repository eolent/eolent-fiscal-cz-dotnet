using Eolent.FiscalCz.Contracts;
using Eolent.Kernel.Jobs;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.Application.Settings;

/// <summary>Publishes <c>fiscal-cz.certificate.expiring</c> 30 and 7 days before an enabled taxpayer's certificate expires, once each (PRD C4). It reads only the public expiry date, never the certificate.</summary>
public sealed class CertificateExpiryService
{
    /// <summary>The thresholds, in days, largest first.</summary>
    public static readonly int[] Thresholds = [30, 7];

    private readonly ITaxpayerStore _taxpayers;
    private readonly IUnitOfWork _unit;
    private readonly IOutbox _outbox;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public CertificateExpiryService(ITaxpayerStore taxpayers, IUnitOfWork unit, IOutbox outbox, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(time);
        _taxpayers = taxpayers;
        _unit = unit;
        _outbox = outbox;
        _time = time;
    }

    /// <summary>Publishes the alerts that are due and returns how many. A certificate that has expired already is not announced: the sales it would sign are rejected by a local check that says so.</summary>
    public async Task<int> CheckAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var published = 0;
        foreach (var taxpayer in await _taxpayers.ExpiringAsync(now.AddDays(Thresholds[0]), 500, cancellationToken).ConfigureAwait(false))
        {
            var expires = taxpayer.CertificateNotAfter!.Value;
            if (expires <= now)
            {
                continue;
            }

            var threshold = expires - now <= TimeSpan.FromDays(Thresholds[1]) ? Thresholds[1] : Thresholds[0];
            if (taxpayer.ExpiryAlertDays is { } done && done <= threshold)
            {
                continue;
            }

            taxpayer.ExpiryAlertDays = threshold;
            taxpayer.UpdatedAt = now;
            _outbox.Publish(FiscalCzEvents.CertificateExpiring, new CertificateExpiringEventData(taxpayer.Id, taxpayer.Environment, expires, threshold), taxpayer.Id.ToString());
            published++;
        }

        if (published > 0)
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return published;
    }
}

/// <summary>The daily job that runs <see cref="CertificateExpiryService"/> in the tenant it runs for.</summary>
public sealed class CheckCertificatesJob : IJob
{
    private readonly CertificateExpiryService _service;

    /// <summary>Creates the job; it lives as long as one run.</summary>
    public CheckCertificatesJob(CertificateExpiryService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <inheritdoc />
    public async Task RunAsync(JobContext context, CancellationToken cancellationToken)
        => await _service.CheckAsync(cancellationToken).ConfigureAwait(false);
}
