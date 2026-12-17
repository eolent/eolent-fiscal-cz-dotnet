using System.Text.RegularExpressions;
using Eolent.FiscalCz.Domain;
using Eolent.FiscalCz.Message;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Identifiers;
using Eolent.Kernel.Persistence;

namespace Eolent.FiscalCz.Application.Settings;

/// <summary>What a settings operation did.</summary>
public enum SettingsStatus
{
    /// <summary>Done.</summary>
    Ok = 0,

    /// <summary>The taxpayer or the unit does not exist for this tenant.</summary>
    NotFound,

    /// <summary>A value is wrong; see the problems.</summary>
    Invalid,

    /// <summary>The same thing exists already, or another taxpayer of the seller is enabled.</summary>
    Conflict,
}

/// <summary>The answer of a settings operation.</summary>
/// <typeparam name="T">What it created or changed.</typeparam>
/// <param name="Status">What happened.</param>
/// <param name="Value">The row, when there is one.</param>
/// <param name="Problems">Stable codes of what is wrong, never a secret.</param>
/// <param name="Warnings">Things worth a person's attention that did not stop the change (C2).</param>
public sealed record SettingsResult<T>(SettingsStatus Status, T? Value, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings)
    where T : class
{
    internal static SettingsResult<T> Ok(T value, params string[] warnings) => new(SettingsStatus.Ok, value, [], warnings);

    internal static SettingsResult<T> NotFound() => new(SettingsStatus.NotFound, null, [], []);

    internal static SettingsResult<T> Invalid(params string[] problems) => new(SettingsStatus.Invalid, null, problems, []);

    internal static SettingsResult<T> Conflict(string problem) => new(SettingsStatus.Conflict, null, [problem], []);
}

/// <summary>What a change of a taxpayer asks for; a value that is not given stays as it is. The <c>Has</c> flags tell a value set to null from a value that is not given.</summary>
public sealed record TaxpayerChanges(bool HasAuthorisingEic = false, string? AuthorisingEic = null, bool? MultiTaxpayer = null, int? ResponseTimeLimitSeconds = null, bool HasDefaultUnit = false, string? DefaultUnit = null, bool HasDefaultPointOfSale = false, string? DefaultPointOfSale = null);

/// <summary>Taxpayers, registration units, points of sale and certificates (PRD C1 to C3). The checks that need the authority (the verification-mode send of C1) are the API's connection test.</summary>
public sealed partial class TaxpayerSettingsService
{
    /// <summary>The warning for a unit number that breaks the authority's soft rule (C2).</summary>
    public const string UnitSoftRuleWarning = "unit.softRule";

    private readonly ITaxpayerStore _taxpayers;
    private readonly TaxpayerCertificates _certificates;
    private readonly IUnitOfWork _unit;
    private readonly IIdGenerator _ids;
    private readonly TimeProvider _time;
    private readonly IConnectionProbe? _probe;

    /// <summary>Creates the service. <paramref name="probe"/> is the verification-mode send that enabling and the connection test use; without one, enabling checks the certificate only.</summary>
    public TaxpayerSettingsService(ITaxpayerStore taxpayers, TaxpayerCertificates certificates, IUnitOfWork unit, IIdGenerator ids, TimeProvider time, IConnectionProbe? probe = null)
    {
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(certificates);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(time);
        _taxpayers = taxpayers;
        _certificates = certificates;
        _unit = unit;
        _ids = ids;
        _time = time;
        _probe = probe;
    }

    /// <summary>Adds a taxpayer, disabled. It is enabled by <see cref="EnableAsync"/> once its certificate is set.</summary>
    public async Task<SettingsResult<Taxpayer>> CreateAsync(Guid sellerId, string eicPopl, string environment, string? authorisingEic, bool multiTaxpayer, int responseTimeLimitSeconds, string? defaultUnit, string? defaultPointOfSale, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (sellerId == Guid.Empty)
        {
            problems.Add("sellerId");
        }

        if (!EicMask().IsMatch(eicPopl ?? string.Empty))
        {
            problems.Add("eic_popl");
        }

        if (authorisingEic is not null && !EicMask().IsMatch(authorisingEic))
        {
            problems.Add("eic_poverujiciho");
        }

        if (!FiscalEnvironments.IsKnown(environment))
        {
            problems.Add("environment");
        }

        if (responseTimeLimitSeconds < 2)
        {
            problems.Add("responseTimeLimitSeconds");
        }

        if (defaultUnit is not null && !(int.TryParse(defaultUnit, out var unitNumber) && unitNumber is >= 1 and <= 999_999_999))
        {
            problems.Add("defaultUnit");
        }

        if (defaultPointOfSale is not null && !PointMask().IsMatch(defaultPointOfSale))
        {
            problems.Add("defaultPointOfSale");
        }

        if (problems.Count > 0)
        {
            return SettingsResult<Taxpayer>.Invalid([.. problems]);
        }

        var now = _time.GetUtcNow();
        var taxpayer = new Taxpayer
        {
            Id = _ids.NewId(),
            SellerId = sellerId,
            EicPopl = eicPopl!,
            Environment = environment,
            AuthorisingEic = authorisingEic,
            MultiTaxpayer = multiTaxpayer,
            ResponseTimeLimitSeconds = responseTimeLimitSeconds,
            DefaultUnit = defaultUnit,
            DefaultPointOfSale = defaultPointOfSale,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _taxpayers.Add(taxpayer);
        return await CommitAsync(taxpayer, [], "taxpayer.exists", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets the certificate and its password (C3). A file that cannot be read, or that holds no private key, is <see cref="SettingsStatus.Invalid"/>; an empty password is too (ADR 0020).</summary>
    public async Task<SettingsResult<Taxpayer>> SetCertificateAsync(Guid taxpayerId, byte[] pkcs12, string password, CancellationToken cancellationToken)
    {
        if (pkcs12 is null || pkcs12.Length == 0)
        {
            return SettingsResult<Taxpayer>.Invalid("certificate");
        }

        if (string.IsNullOrEmpty(password))
        {
            return SettingsResult<Taxpayer>.Invalid("certificatePassword");
        }

        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<Taxpayer>.NotFound();
        }

        if (_certificates.Set(taxpayer, pkcs12, password) is { } problem)
        {
            return SettingsResult<Taxpayer>.Invalid(problem == CertificateProblem.NoPrivateKey ? "certificate.noPrivateKey" : "certificate");
        }

        // A taxpayer whose certificate changed is checked again before it sends: it is switched off until enabled again.
        Disable(taxpayer);
        taxpayer.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(taxpayer, [], "taxpayer.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the certificate and its password; the taxpayer stops sending.</summary>
    public async Task<SettingsResult<Taxpayer>> ClearCertificateAsync(Guid taxpayerId, CancellationToken cancellationToken)
    {
        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<Taxpayer>.NotFound();
        }

        TaxpayerCertificates.Clear(taxpayer);
        Disable(taxpayer);
        taxpayer.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(taxpayer, [], "taxpayer.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enables the taxpayer (C1): its certificate must be set, valid now, and have the taxpayer's EIC as its common name. Another enabled taxpayer of the seller is a conflict (F1).</summary>
    public async Task<SettingsResult<Taxpayer>> EnableAsync(Guid taxpayerId, CancellationToken cancellationToken)
    {
        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<Taxpayer>.NotFound();
        }

        using var certificate = _certificates.Load(taxpayer);
        if (certificate is null)
        {
            return SettingsResult<Taxpayer>.Invalid("certificate.missing");
        }

        if (TaxpayerCertificateCheck.Check(certificate, taxpayer.EicPopl, _time.GetUtcNow()) is { } failure)
        {
            return SettingsResult<Taxpayer>.Invalid(failure == "expired" ? "certificate.expired" : "certificate.commonName");
        }

        if (_probe is not null)
        {
            var test = await _probe.TestAsync(taxpayer, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (!test.Passed)
            {
                return SettingsResult<Taxpayer>.Invalid("connection." + test.Result);
            }
        }

        taxpayer.Enabled = true;
        taxpayer.EnabledMarker = true;
        taxpayer.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(taxpayer, [], "taxpayer.enabledExists", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Changes the values of a taxpayer that may change after it is created: not the seller, the EIC and the environment, which its certificate and its sales are tied to. A value that is not given is left as it is.</summary>
    public async Task<SettingsResult<Taxpayer>> UpdateAsync(Guid taxpayerId, TaxpayerChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var problems = new List<string>();
        if (changes.HasAuthorisingEic && changes.AuthorisingEic is not null && !EicMask().IsMatch(changes.AuthorisingEic))
        {
            problems.Add("eic_poverujiciho");
        }

        if (changes.ResponseTimeLimitSeconds is < 2)
        {
            problems.Add("responseTimeLimitSeconds");
        }

        if (changes.HasDefaultUnit && changes.DefaultUnit is not null && !(int.TryParse(changes.DefaultUnit, out var unitNumber) && unitNumber is >= 1 and <= 999_999_999))
        {
            problems.Add("defaultUnit");
        }

        if (changes.HasDefaultPointOfSale && changes.DefaultPointOfSale is not null && !PointMask().IsMatch(changes.DefaultPointOfSale))
        {
            problems.Add("defaultPointOfSale");
        }

        if (problems.Count > 0)
        {
            return SettingsResult<Taxpayer>.Invalid([.. problems]);
        }

        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<Taxpayer>.NotFound();
        }

        if (changes.HasAuthorisingEic)
        {
            taxpayer.AuthorisingEic = changes.AuthorisingEic;
        }

        taxpayer.MultiTaxpayer = changes.MultiTaxpayer ?? taxpayer.MultiTaxpayer;
        taxpayer.ResponseTimeLimitSeconds = changes.ResponseTimeLimitSeconds ?? taxpayer.ResponseTimeLimitSeconds;
        if (changes.HasDefaultUnit)
        {
            taxpayer.DefaultUnit = changes.DefaultUnit;
        }

        if (changes.HasDefaultPointOfSale)
        {
            taxpayer.DefaultPointOfSale = changes.DefaultPointOfSale;
        }

        taxpayer.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(taxpayer, [], "taxpayer.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the verification-mode send (A4): the authority checks the certificate and the message and registers nothing. The taxpayer is unchanged.</summary>
    public async Task<SettingsResult<ConnectionTestOutcome>> TestConnectionAsync(Guid taxpayerId, CancellationToken cancellationToken)
    {
        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<ConnectionTestOutcome>.NotFound();
        }

        var outcome = _probe is null
            ? new ConnectionTestOutcome("notReady", null, [], ["probe"])
            : await _probe.TestAsync(taxpayer, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return SettingsResult<ConnectionTestOutcome>.Ok(outcome);
    }

    /// <summary>Renames a registration unit. The number never changes: sales carry it.</summary>
    public async Task<SettingsResult<RegistrationUnit>> RenameUnitAsync(Guid unitId, string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
        {
            return SettingsResult<RegistrationUnit>.Invalid("name");
        }

        var unit = await _taxpayers.GetUnitAsync(unitId, cancellationToken).ConfigureAwait(false);
        if (unit is null)
        {
            return SettingsResult<RegistrationUnit>.NotFound();
        }

        unit.Name = name.Trim();
        unit.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(unit, [], "unit.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renames a point of sale. Its code never changes: sales carry it.</summary>
    public async Task<SettingsResult<PointOfSale>> RenamePointOfSaleAsync(Guid pointId, string? name, CancellationToken cancellationToken)
    {
        if (name is { Length: > 200 })
        {
            return SettingsResult<PointOfSale>.Invalid("name");
        }

        var point = await _taxpayers.GetPointAsync(pointId, cancellationToken).ConfigureAwait(false);
        if (point is null)
        {
            return SettingsResult<PointOfSale>.NotFound();
        }

        point.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        point.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(point, [], "pointOfSale.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Disables the taxpayer: no sale is made for it, and what waits is not sent (F1).</summary>
    public async Task<SettingsResult<Taxpayer>> DisableAsync(Guid taxpayerId, CancellationToken cancellationToken)
    {
        var taxpayer = await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false);
        if (taxpayer is null)
        {
            return SettingsResult<Taxpayer>.NotFound();
        }

        Disable(taxpayer);
        taxpayer.UpdatedAt = _time.GetUtcNow();
        return await CommitAsync(taxpayer, [], "taxpayer.conflict", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a registration unit (C2). A number that breaks the soft rule is saved with a warning.</summary>
    public async Task<SettingsResult<RegistrationUnit>> AddUnitAsync(Guid taxpayerId, int idJednotky, string name, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (idJednotky is < 1 or > 999_999_999)
        {
            problems.Add("id_jednotky");
        }

        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
        {
            problems.Add("name");
        }

        if (problems.Count > 0)
        {
            return SettingsResult<RegistrationUnit>.Invalid([.. problems]);
        }

        if (await _taxpayers.GetAsync(taxpayerId, cancellationToken).ConfigureAwait(false) is null)
        {
            return SettingsResult<RegistrationUnit>.NotFound();
        }

        var now = _time.GetUtcNow();
        var unit = new RegistrationUnit { Id = _ids.NewId(), TaxpayerId = taxpayerId, IdJednotky = idJednotky, Name = name.Trim(), CreatedAt = now, UpdatedAt = now };
        _taxpayers.Add(unit);
        return await CommitAsync(unit, RegistrationUnit.BreaksSoftRule(idJednotky) ? [UnitSoftRuleWarning] : [], "unit.exists", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a point of sale to a unit (C2).</summary>
    public async Task<SettingsResult<PointOfSale>> AddPointOfSaleAsync(Guid unitId, string idPokl, string? name, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (!PointMask().IsMatch(idPokl ?? string.Empty))
        {
            problems.Add("id_pokl");
        }

        if (name is { Length: > 200 })
        {
            problems.Add("name");
        }

        if (problems.Count > 0)
        {
            return SettingsResult<PointOfSale>.Invalid([.. problems]);
        }

        if (await _taxpayers.GetUnitAsync(unitId, cancellationToken).ConfigureAwait(false) is null)
        {
            return SettingsResult<PointOfSale>.NotFound();
        }

        var now = _time.GetUtcNow();
        var point = new PointOfSale { Id = _ids.NewId(), UnitId = unitId, IdPokl = idPokl!, Name = name, CreatedAt = now, UpdatedAt = now };
        _taxpayers.Add(point);
        return await CommitAsync(point, [], "pointOfSale.exists", cancellationToken).ConfigureAwait(false);
    }

    private static void Disable(Taxpayer taxpayer)
    {
        taxpayer.Enabled = false;
        taxpayer.EnabledMarker = null;
    }

    private async Task<SettingsResult<T>> CommitAsync<T>(T value, string[] warnings, string conflict, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            await _unit.CommitAsync(cancellationToken).ConfigureAwait(false);
            return SettingsResult<T>.Ok(value, warnings);
        }
        catch (Exception e) when (e is UniqueViolationException or ConcurrencyConflictException)
        {
            return SettingsResult<T>.Conflict(conflict);
        }
    }

    [GeneratedRegex("^CZ[0-9]{8,10}$")]
    private static partial Regex EicMask();

    [GeneratedRegex("^[0-9a-zA-Z.,:;/#\\-_ ]{1,20}$")]
    private static partial Regex PointMask();
}
