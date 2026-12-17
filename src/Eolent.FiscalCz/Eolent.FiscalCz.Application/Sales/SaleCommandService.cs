using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Outbox;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.Application.Sales;

/// <summary>The error codes of the sale operations; each has a message in <c>i18n/en.json</c> and <c>i18n/cs.json</c>.</summary>
public static class SaleErrors
{
    /// <summary>A value of a directly registered sale fails a local check (A3, T5).</summary>
    public const string Invalid = "FiscalCz.Sale.Invalid";

    /// <summary>The taxpayer is not enabled, or is not this tenant's (A3).</summary>
    public const string TaxpayerNotEnabled = "FiscalCz.Sale.TaxpayerNotEnabled";

    /// <summary>The six values were registered already, with another key (O3).</summary>
    public const string Duplicate = "FiscalCz.Sale.Duplicate";

    /// <summary>Only a rejected sale can be resent (A2).</summary>
    public const string NotRejected = "FiscalCz.Sale.NotRejected";

    /// <summary>A sale rejected before it had its six values cannot be resent: it has nothing to send (A2).</summary>
    public const string NotResendable = "FiscalCz.Sale.NotResendable";
}

/// <summary>What a direct registration asks for (A3). A value that is missing is a validation error.</summary>
/// <param name="TaxpayerId">The taxpayer that registers the sale.</param>
/// <param name="IdJednotky">The registration unit.</param>
/// <param name="IdPokl">The point of sale.</param>
/// <param name="PoradCis">The number of the sale.</param>
/// <param name="DatTrzby">The time of the sale, with its offset.</param>
/// <param name="CelkTrzba">The amount, at most two decimals.</param>
public sealed record RegisterSale(Guid? TaxpayerId, int? IdJednotky, string? IdPokl, string? PoradCis, DateTimeOffset? DatTrzby, decimal? CelkTrzba);

/// <summary>The result of a direct registration.</summary>
/// <param name="Sale">The sale.</param>
/// <param name="Replayed">True when the same key and body were registered before and this is the first answer again.</param>
public sealed record RegisterResult(RegisteredSale Sale, bool Replayed);

/// <summary>The commands on sales that people and cash registers give (PRD A2, A3). The call to the authority is never made here: the sale is stored and the sender sends it.</summary>
public sealed class SaleCommandService
{
    private readonly ISaleStore _sales;
    private readonly ITaxpayerStore _taxpayers;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public SaleCommandService(ISaleStore sales, ITaxpayerStore taxpayers, IUnitOfWork unit, IIdGenerator ids, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(sales);
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _sales = sales;
        _taxpayers = taxpayers;
        _unit = unit;
        _ids = ids;
        _time = time;
    }

    private static EolentException Error(string code, int status) => new(code, status);

    private static EolentValidationException Refuse(string code, string field) => new([new ValidationItem(code, "/" + field)]);

    /// <summary>Puts a rejected sale back to <c>pending</c> with its six values (A2, T3): the next attempt is a repeat like any later one.</summary>
    public async Task<RegisteredSale> ResendAsync(Guid id, CancellationToken cancellationToken)
    {
        var sale = await _sales.GetAsync(id, cancellationToken).ConfigureAwait(false) ?? throw EolentException.NotFound();
        if (SaleStateNames.Parse(sale.State) != SaleState.Rejected)
        {
            throw Error(SaleErrors.NotRejected, 409);
        }

        if (sale.PoradCis is null)
        {
            throw Error(SaleErrors.NotResendable, 422);
        }

        SaleSender.Apply(sale, SaleOutbox.Resend(SaleSender.ToRecord(sale), _time.GetUtcNow()));
        sale.UpdatedAt = _time.GetUtcNow();
        await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        return sale;
    }

    /// <summary>Registers a sale directly (A3). The same key with the same body returns the first sale; the same key with another body is <c>422</c>. The six values are checked by the local checks of T5, and the sale is stored <c>pending</c> in one commit.</summary>
    public async Task<RegisterResult> RegisterAsync(string idempotencyKey, RegisterSale request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 255)
        {
            throw Refuse("Eolent.Validation.Required", "Idempotency-Key");
        }

        var hash = Hash(request);
        if (await _sales.FindByKeyAsync(idempotencyKey, cancellationToken).ConfigureAwait(false) is { } known)
        {
            return known.RequestHash == hash ? new RegisterResult(known, true) : throw EolentException.IdempotencyKeyReuse();
        }

        var taxpayerId = request.TaxpayerId ?? throw Refuse("Eolent.Validation.Required", "taxpayerId");
        var unitNumber = request.IdJednotky ?? throw Refuse("Eolent.Validation.Required", "idJednotky");
        var point = request.IdPokl ?? throw Refuse("Eolent.Validation.Required", "idPokl");
        var number = request.PoradCis ?? throw Refuse("Eolent.Validation.Required", "poradCis");
        var soldAt = request.DatTrzby ?? throw Refuse("Eolent.Validation.Required", "datTrzby");
        var amount = request.CelkTrzba ?? throw Refuse("Eolent.Validation.Required", "celkTrzba");
        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is not { Enabled: true })
        {
            throw Refuse(SaleErrors.TaxpayerNotEnabled, "taxpayerId");
        }

        var problems = LocalChecks.Sale(new SaleValues(taxpayer.EicPopl, unitNumber, point, number, soldAt, amount));
        if (problems.Count > 0)
        {
            throw new EolentValidationException([.. problems.Select(static p => new ValidationItem(SaleErrors.Invalid, "/" + Field(p.Code)))]);
        }

        var now = _time.GetUtcNow();
        var sale = new RegisteredSale
        {
            Id = _ids.NewId(),
            TaxpayerId = taxpayer.Id,
            Environment = taxpayer.Environment,
            Source = SaleSources.Api,
            IdempotencyKey = idempotencyKey,
            RequestHash = hash,
            EicPopl = taxpayer.EicPopl,
            IdJednotky = unitNumber,
            IdPokl = point,
            PoradCis = number,
            DatTrzby = soldAt.ToUniversalTime(),
            CelkTrzba = amount,
            CreatedAt = now,
            UpdatedAt = now,
            NextAttemptAt = now,
        };
        _sales.Add(sale);
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            // Another call with this key committed between our read and our save, or the six values exist under another key (O3).
            throw Error(SaleErrors.Duplicate, 409);
        }

        return new RegisterResult(sale, false);
    }

    private static string Field(string code) => code switch
    {
        "id_jednotky" => "idJednotky",
        "id_pokl" => "idPokl",
        "porad_cis" => "poradCis",
        "dat_trzby" => "datTrzby",
        "celk_trzba" => "celkTrzba",
        _ => code,
    };

    private static string Hash(RegisterSale request)
    {
        var text = string.Join('|',
            request.TaxpayerId?.ToString("D") ?? string.Empty,
            request.IdJednotky?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            request.IdPokl ?? string.Empty,
            request.PoradCis ?? string.Empty,
            request.DatTrzby?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
            request.CelkTrzba?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
