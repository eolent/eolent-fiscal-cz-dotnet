using Eolent.Kernel.Audit;
using Eolent.Kernel.Domain;
using Eolent.Kernel.Tenants;

namespace Eolent.FiscalCz.Domain;

/// <summary>The environments of the authority (PRD section 3): its test system and its production system. The address of each is deployment configuration.</summary>
public static class FiscalEnvironments
{
    /// <summary>The authority's test system.</summary>
    public const string Playground = "playground";

    /// <summary>The authority's production system.</summary>
    public const string Production = "production";

    /// <summary>Whether the text names an environment.</summary>
    public static bool IsKnown(string? value) => value is Playground or Production;
}

/// <summary>A taxpayer of the EET (PRD C1): the seller of the application that registers sales, in one environment. Its certificate and password are secret settings (C3), never columns of this table.</summary>
public sealed class Taxpayer : ITenantScoped, IVersioned
{
    /// <summary>The identifier, a UUIDv7.</summary>
    public Guid Id { get; set; }

    /// <summary>The tenant.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The seller (of the application's Invoicing and Payments) this taxpayer covers.</summary>
    public Guid SellerId { get; set; }

    /// <summary>The taxpayer's EIC (<c>eic_popl</c>).</summary>
    public string EicPopl { get; set; } = string.Empty;

    /// <summary><see cref="FiscalEnvironments.Playground"/> or <see cref="FiscalEnvironments.Production"/>.</summary>
    public string Environment { get; set; } = FiscalEnvironments.Playground;

    /// <summary>Only an enabled taxpayer registers sales (F1).</summary>
    public bool Enabled { get; set; }

    /// <summary>The database holds that at most one taxpayer of a seller is enabled: this is true for the enabled one and null for the rest, and a unique index over it does the rule.</summary>
    public bool? EnabledMarker { get; set; }

    /// <summary>The EIC of the authorising taxpayer (<c>eic_poverujiciho</c>), when the taxpayer registers for another.</summary>
    public string? AuthorisingEic { get; set; }

    /// <summary>Whether the taxpayer reports for several taxpayers.</summary>
    public bool MultiTaxpayer { get; set; }

    /// <summary>The response-time limit in seconds, at least 2 (T4).</summary>
    public int ResponseTimeLimitSeconds { get; set; } = 5;

    /// <summary>The unit a sale uses when its payment names none (F7).</summary>
    public string? DefaultUnit { get; set; }

    /// <summary>The point of sale a sale uses when its payment names none (F7).</summary>
    public string? DefaultPointOfSale { get; set; }

    /// <summary>The certificate (a PKCS#12 file), protected as a secret of this record (C3, ADR 0026). Never returned, never recorded; null until one is set.</summary>
    public string? CertificateProtected { get; set; }

    /// <summary>The certificate's password, protected as a secret of this record (C3). Never returned, never recorded.</summary>
    public string? CertificatePasswordProtected { get; set; }

    /// <summary>When the certificate was set.</summary>
    public DateTimeOffset? CertificateSetAt { get; set; }

    /// <summary>When the certificate stops being valid (UTC). It is public data of the certificate, kept so that the expiry job needs no secret.</summary>
    public DateTimeOffset? CertificateNotAfter { get; set; }

    /// <summary>The smallest threshold (30 or 7 days) an expiry alert was already published for, so each is published once per certificate (C4). Cleared when the certificate is replaced.</summary>
    [AuditIgnore]
    public int? ExpiryAlertDays { get; set; }

    /// <summary>When the row was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The concurrency token the data layer sets.</summary>
    [AuditIgnore]
    public string Version { get; set; } = string.Empty;

    /// <summary>Bookkeeping kept out of the audit entries.</summary>
    [AuditIgnore]
    public DateTimeOffset UpdatedAt { get; set; }
}
