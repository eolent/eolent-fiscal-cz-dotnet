using System.Globalization;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Outbox;
using Eolent.FiscalCz.Sales;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.Application;

/// <summary>What happened to a record handed to <see cref="SaleIntakeService"/>.</summary>
public enum IntakeOutcome
{
    /// <summary>A sale was stored and waits to be sent (O1).</summary>
    Created = 0,

    /// <summary>The record already had a sale: nothing was changed (O2).</summary>
    AlreadyHandled,

    /// <summary>The record creates no sale, and that is not an error (F1, F3).</summary>
    Skipped,

    /// <summary>The rules rejected the record: it is kept, in the state <c>rejected</c>, with the reason (F5, F6).</summary>
    Rejected,
}

/// <summary>The result of <see cref="SaleIntakeService.HandleAsync"/>.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="SaleId">The sale, when there is one.</param>
/// <param name="Reason">Why the record was skipped or rejected.</param>
public sealed record IntakeResult(IntakeOutcome Outcome, Guid? SaleId, string? Reason);

/// <summary>Turns a payment record into a stored sale (PRD F1 to F7, O1 to O3). It is the one place both the webhook and the reconciliation job use, so they decide the same. The sale is stored in the same transaction as whatever called it; nothing here calls the authority.</summary>
public sealed class SaleIntakeService
{
    private readonly ITaxpayerStore _taxpayers;
    private readonly ISaleStore _sales;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public SaleIntakeService(ITaxpayerStore taxpayers, ISaleStore sales, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(sales);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _taxpayers = taxpayers;
        _sales = sales;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    /// <summary>Handles one record. A record that already has a sale changes nothing, so an event that arrives twice, or a reconciliation beside a webhook, is harmless.</summary>
    public async Task<IntakeResult> HandleAsync(PaymentRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var known = await _sales.FindByPaymentAsync(record.PaymentId, cancellationToken).ConfigureAwait(false);
        if (known is not null)
        {
            return new IntakeResult(IntakeOutcome.AlreadyHandled, known.Id, null);
        }

        var enabled = await _taxpayers.EnabledAsync(cancellationToken).ConfigureAwait(false);
        var refs = enabled.Select(t => new TaxpayerRef(t.SellerId, t.EicPopl, t.Enabled, t.DefaultUnit ?? string.Empty, t.DefaultPointOfSale ?? string.Empty)).ToList();
        var existing = await _sales.ExistingForAsync(record.OriginalPaymentId, record.InvoiceId, cancellationToken).ConfigureAwait(false);
        var derivation = SaleDerivation.Derive(record, refs, existing);
        if (derivation.Action == DerivationAction.None)
        {
            return new IntakeResult(IntakeOutcome.Skipped, null, derivation.Reason);
        }

        var taxpayer = enabled.First(t => t.SellerId == record.SellerId);
        var now = _time.GetUtcNow();
        var sale = new RegisteredSale
        {
            Id = _ids.NewId(),
            TaxpayerId = taxpayer.Id,
            Environment = taxpayer.Environment,
            Source = SaleSources.Payment,
            PaymentId = record.PaymentId,
            InvoiceId = record.InvoiceId,
            CreatedAt = now,
            UpdatedAt = now,
            NextAttemptAt = now,
        };

        if (derivation.Action == DerivationAction.Rejected)
        {
            sale.State = SaleStateNames.Of(SaleState.Rejected);
            sale.RejectionReason = derivation.Reason;
            _sales.Add(sale);
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new IntakeResult(IntakeOutcome.Rejected, sale.Id, derivation.Reason);
        }

        var six = derivation.Sale!;
        sale.EicPopl = six.EicPopl;
        sale.IdJednotky = six.IdJednotky;
        sale.IdPokl = six.IdPokl;
        sale.PoradCis = six.PoradCis;
        sale.DatTrzby = six.DatTrzby.ToUniversalTime();
        sale.CelkTrzba = six.CelkTrzba;
        sale.InvoiceCounter = derivation.Counter;
        _sales.Add(sale);
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new IntakeResult(IntakeOutcome.Created, sale.Id, null);
    }

    /// <summary>The text of a record's reason for a message: the codes of <see cref="IntakeResult.Reason"/> are the keys of the module's messages.</summary>
    public static string Describe(IntakeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return string.Create(CultureInfo.InvariantCulture, $"{result.Outcome}: {result.Reason}");
    }
}
