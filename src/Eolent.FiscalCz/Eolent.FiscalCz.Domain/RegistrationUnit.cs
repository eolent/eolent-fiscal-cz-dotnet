using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.FiscalCz.Domain;

/// <summary>A registration unit of a taxpayer (PRD C2): the <c>id_jednotky</c> a sale reports under, with a name.</summary>
public sealed class RegistrationUnit : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The taxpayer the unit belongs to.</summary>
    public Guid TaxpayerId { get; set; }

    /// <summary>The unit's number, 1 to 999 999 999 (<c>id_jednotky</c>).</summary>
    public int IdJednotky { get; set; }

    /// <summary>The unit's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token the data layer sets.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping kept out of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The authority's soft rule for a unit number: at least two digits and the last one from 1 to 4. A number that breaks it is saved with this warning, never refused (C2).</summary>
    public static bool BreaksSoftRule(int idJednotky)
    {
        var last = idJednotky % 10;
        return idJednotky < 10 || last is < 1 or > 4;
    }
}

/// <summary>A point of sale within a registration unit (PRD C2): the <c>id_pokl</c> a sale reports under.</summary>
public sealed class PointOfSale : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The unit it belongs to.</summary>
    public Guid UnitId { get; set; }

    /// <summary>The point of sale's code, 1 to 20 characters of the mask in F6 (<c>id_pokl</c>).</summary>
    public string IdPokl { get; set; } = string.Empty;

    /// <summary>A name for people, optional.</summary>
    public string? Name { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token the data layer sets.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping kept out of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
