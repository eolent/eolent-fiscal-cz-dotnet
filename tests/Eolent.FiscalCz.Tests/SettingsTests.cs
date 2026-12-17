using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Eolent.FiscalCz.Application.Settings;
using Eolent.FiscalCz.Contracts;
using Eolent.FiscalCz.Domain;
using Eolent.Kernel.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eolent.FiscalCz.ModuleTests;

/// <summary>Taxpayers, units, points of sale, the certificate as a secret of the record (PRD C1 to C4), with the stores in memory.</summary>
public sealed class SettingsTests
{
    private const string Eic = "CZ99999990";
    private const string Password = "test-only-Password-1";
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Reversible and bound to its purpose, so a value copied to another row fails: the property the real protector has.</summary>
    private sealed class PurposeBoundProtector : ISecretProtector
    {
        public string Protect(string purpose, string value) => purpose + "|" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string([.. value.Reverse()])));

        public bool TryUnprotect(string purpose, string protectedValue, out string value, out bool needsReencryption)
        {
            needsReencryption = false;
            value = string.Empty;
            if (!protectedValue.StartsWith(purpose + "|", StringComparison.Ordinal))
            {
                return false;
            }

            value = new string([.. Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[(purpose.Length + 1)..])).Reverse()]);
            return true;
        }
    }

    private static byte[] Certificate(string commonName, DateTimeOffset notBefore, DateTimeOffset notAfter, string password = Password)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + commonName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(notBefore, notAfter);
        return certificate.Export(X509ContentType.Pfx, password);
    }

    private static byte[] CertificateWithoutKey()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=" + Eic, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(Now.AddDays(-1), Now.AddDays(300));
        var contents = new Pkcs12SafeContents();
        contents.AddCertificate(certificate);
        var builder = new Pkcs12Builder();
        builder.AddSafeContentsUnencrypted(contents);
        builder.SealWithMac(Password, HashAlgorithmName.SHA256, 2048);
        return builder.Encode();
    }

    private static byte[] ValidCertificate(string commonName = Eic) => Certificate(commonName, Now.AddDays(-10), Now.AddDays(356));

    private sealed record Fixture(TaxpayerSettingsService Service, TaxpayerCertificates Certificates, MemoryTaxpayers Store, CountingUnit Unit, Clock Clock);

    private static Fixture Create(DateTimeOffset? now = null)
    {
        var clock = new Clock(now ?? Now);
        var store = new MemoryTaxpayers();
        var unit = new CountingUnit();
        var certificates = new TaxpayerCertificates(new RecordSecret(new PurposeBoundProtector(), NullLogger<RecordSecret>.Instance), clock);
        return new Fixture(new TaxpayerSettingsService(store, certificates, unit, new Ids(), clock), certificates, store, unit, clock);
    }

    private static async Task<Taxpayer> CreateTaxpayer(Fixture f, string eic = Eic)
    {
        var created = await f.Service.CreateAsync(Guid.NewGuid(), eic, FiscalEnvironments.Playground, null, false, 5, null, null, CancellationToken.None);
        Assert.Equal(SettingsStatus.Ok, created.Status);
        return created.Value!;
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_taxpayer_is_created_disabled_and_its_values_are_checked()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        Assert.False(taxpayer.Enabled);
        Assert.Null(taxpayer.EnabledMarker);

        var bad = await f.Service.CreateAsync(Guid.Empty, "CZ1", "mars", "x", false, 1, "0", "!", CancellationToken.None);
        Assert.Equal(SettingsStatus.Invalid, bad.Status);
        Assert.Equal(["sellerId", "eic_popl", "eic_poverujiciho", "environment", "responseTimeLimitSeconds", "defaultUnit", "defaultPointOfSale"], bad.Problems);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task The_certificate_and_its_password_are_stored_protected_and_open_again_for_signing()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        var file = ValidCertificate();

        var set = await f.Service.SetCertificateAsync(taxpayer.Id, file, Password, CancellationToken.None);

        Assert.Equal(SettingsStatus.Ok, set.Status);
        Assert.DoesNotContain(Password, taxpayer.CertificatePasswordProtected, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(file)[..40], taxpayer.CertificateProtected, StringComparison.Ordinal);
        Assert.Equal(Now.AddDays(356).ToUnixTimeSeconds(), taxpayer.CertificateNotAfter!.Value.ToUnixTimeSeconds());
        using var opened = f.Certificates.Load(taxpayer);
        Assert.NotNull(opened);
        Assert.True(opened.HasPrivateKey);
        Assert.Equal(Eic, opened.GetNameInfo(X509NameType.SimpleName, false));
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_value_copied_to_another_taxpayer_cannot_be_opened_there()
    {
        var f = Create();
        var one = await CreateTaxpayer(f);
        var other = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(one.Id, ValidCertificate(), Password, CancellationToken.None);
        other.CertificateProtected = one.CertificateProtected;
        other.CertificatePasswordProtected = one.CertificatePasswordProtected;

        Assert.Null(f.Certificates.Load(other));
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task A_certificate_that_cannot_be_read_or_has_no_key_or_has_an_empty_password_is_refused_and_nothing_is_stored()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);

        Assert.Equal(["certificate"], (await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), "wrong", CancellationToken.None)).Problems);
        Assert.Equal(["certificate"], (await f.Service.SetCertificateAsync(taxpayer.Id, [1, 2, 3], Password, CancellationToken.None)).Problems);
        Assert.Equal(["certificatePassword"], (await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), string.Empty, CancellationToken.None)).Problems);
        Assert.Equal(["certificate"], (await f.Service.SetCertificateAsync(taxpayer.Id, [], Password, CancellationToken.None)).Problems);

        Assert.Equal(["certificate.noPrivateKey"], (await f.Service.SetCertificateAsync(taxpayer.Id, CertificateWithoutKey(), Password, CancellationToken.None)).Problems);
        Assert.Null(taxpayer.CertificateProtected);
        Assert.False(TaxpayerCertificates.IsSet(taxpayer));
    }

    [Fact]
    [Trait("requirement", "C1")]
    public async Task Enabling_checks_that_the_certificate_is_set_valid_and_has_the_eic_as_its_name()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        Assert.Equal(["certificate.missing"], (await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None)).Problems);

        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate("CZ12345678"), Password, CancellationToken.None);
        Assert.Equal(["certificate.commonName"], (await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None)).Problems);

        await f.Service.SetCertificateAsync(taxpayer.Id, Certificate(Eic, Now.AddDays(-400), Now.AddDays(-35)), Password, CancellationToken.None);
        Assert.Equal(["certificate.expired"], (await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None)).Problems);

        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);
        var enabled = await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);
        Assert.Equal(SettingsStatus.Ok, enabled.Status);
        Assert.True(taxpayer.Enabled);
        Assert.True(taxpayer.EnabledMarker);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task Replacing_or_clearing_the_certificate_switches_the_taxpayer_off()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);
        await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);

        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);
        Assert.False(taxpayer.Enabled);
        Assert.Null(taxpayer.EnabledMarker);

        await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);
        await f.Service.ClearCertificateAsync(taxpayer.Id, CancellationToken.None);
        Assert.False(taxpayer.Enabled);
        Assert.False(TaxpayerCertificates.IsSet(taxpayer));
        Assert.Null(taxpayer.CertificateNotAfter);
    }

    [Fact]
    [Trait("requirement", "C2")]
    public async Task A_unit_that_breaks_the_soft_rule_is_saved_with_a_warning_and_a_point_of_sale_is_checked()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);

        var fine = await f.Service.AddUnitAsync(taxpayer.Id, 211, "Shop", CancellationToken.None);
        var soft = await f.Service.AddUnitAsync(taxpayer.Id, 5, "Stall", CancellationToken.None);
        var last = await f.Service.AddUnitAsync(taxpayer.Id, 219, "Van", CancellationToken.None);
        Assert.Empty(fine.Warnings);
        Assert.Equal([TaxpayerSettingsService.UnitSoftRuleWarning], soft.Warnings);
        Assert.Equal([TaxpayerSettingsService.UnitSoftRuleWarning], last.Warnings);
        Assert.Equal(SettingsStatus.Ok, soft.Status);
        Assert.Equal(["id_jednotky"], (await f.Service.AddUnitAsync(taxpayer.Id, 0, "x", CancellationToken.None)).Problems);
        Assert.Equal(["id_jednotky"], (await f.Service.AddUnitAsync(taxpayer.Id, 1_000_000_000, "x", CancellationToken.None)).Problems);
        Assert.Equal(SettingsStatus.NotFound, (await f.Service.AddUnitAsync(Guid.NewGuid(), 211, "x", CancellationToken.None)).Status);

        Assert.Equal(SettingsStatus.Ok, (await f.Service.AddPointOfSaleAsync(fine.Value!.Id, "K 1", null, CancellationToken.None)).Status);
        Assert.Equal(["id_pokl"], (await f.Service.AddPointOfSaleAsync(fine.Value!.Id, "K*1", null, CancellationToken.None)).Problems);
        Assert.Equal(["id_pokl"], (await f.Service.AddPointOfSaleAsync(fine.Value!.Id, new string('K', 21), null, CancellationToken.None)).Problems);
        Assert.Equal(SettingsStatus.NotFound, (await f.Service.AddPointOfSaleAsync(Guid.NewGuid(), "K1", null, CancellationToken.None)).Status);
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task The_expiry_alert_is_published_once_at_30_days_and_once_at_7_and_never_after_expiry()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);
        await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);
        var outbox = new RecordingOutbox();
        var service = new CertificateExpiryService(f.Store, f.Unit, outbox, f.Clock);

        Assert.Equal(0, await service.CheckAsync(CancellationToken.None));

        f.Clock.Now = taxpayer.CertificateNotAfter!.Value.AddDays(-29);
        Assert.Equal(1, await service.CheckAsync(CancellationToken.None));
        Assert.Equal(0, await service.CheckAsync(CancellationToken.None));

        f.Clock.Now = taxpayer.CertificateNotAfter!.Value.AddDays(-6);
        Assert.Equal(1, await service.CheckAsync(CancellationToken.None));
        Assert.Equal(0, await service.CheckAsync(CancellationToken.None));

        f.Clock.Now = taxpayer.CertificateNotAfter!.Value.AddHours(1);
        Assert.Equal(0, await service.CheckAsync(CancellationToken.None));

        Assert.Equal([30, 7], outbox.Published.Select(static p => ((CertificateExpiringEventData)p.Data).Days));
        Assert.All(outbox.Published, p => Assert.Equal(FiscalCzEvents.CertificateExpiring, p.Type));
    }

    [Fact]
    [Trait("requirement", "C4")]
    public async Task A_disabled_taxpayer_is_not_announced_and_a_new_certificate_is_warned_about_afresh()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, Certificate(Eic, Now.AddDays(-300), Now.AddDays(20)), Password, CancellationToken.None);
        var outbox = new RecordingOutbox();
        var service = new CertificateExpiryService(f.Store, f.Unit, outbox, f.Clock);
        Assert.Equal(0, await service.CheckAsync(CancellationToken.None));

        await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);
        Assert.Equal(1, await service.CheckAsync(CancellationToken.None));
        Assert.Equal(30, taxpayer.ExpiryAlertDays);

        await f.Service.SetCertificateAsync(taxpayer.Id, Certificate(Eic, Now.AddDays(-300), Now.AddDays(25)), Password, CancellationToken.None);
        Assert.Null(taxpayer.ExpiryAlertDays);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task The_event_holds_no_secret()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, Certificate(Eic, Now.AddDays(-300), Now.AddDays(20)), Password, CancellationToken.None);
        await f.Service.EnableAsync(taxpayer.Id, CancellationToken.None);
        var outbox = new RecordingOutbox();
        await new CertificateExpiryService(f.Store, f.Unit, outbox, f.Clock).CheckAsync(CancellationToken.None);

        var json = JsonSerializer.Serialize(outbox.Published.Single().Data);
        Assert.DoesNotContain(Password, json, StringComparison.Ordinal);
        Assert.DoesNotContain(taxpayer.CertificateProtected!, json, StringComparison.Ordinal);
        Assert.DoesNotContain(taxpayer.CertificatePasswordProtected!, json, StringComparison.Ordinal);
    }

    private sealed class FixedOptions(AuthorityOptions value) : Microsoft.Extensions.Options.IOptionsMonitor<AuthorityOptions>
    {
        public AuthorityOptions CurrentValue => value;

        public AuthorityOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AuthorityOptions, string?> listener) => null;
    }

    [Fact]
    [Trait("requirement", "T3")]
    public async Task The_transport_waits_instead_of_rejecting_when_the_environment_or_the_certificate_is_not_set_up()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        var sale = new RegisteredSale { EicPopl = Eic, IdJednotky = 211, IdPokl = "K1", PoradCis = "1/1", DatTrzby = Now, CelkTrzba = 10m };
        var plan = new Eolent.FiscalCz.Outbox.AttemptPlan(Guid.NewGuid().ToString(), true);

        var unconfigured = new EetSaleTransport(new EetClientPool(new FixedOptions(new AuthorityOptions())), f.Certificates);
        var first = await unconfigured.SendAsync(sale, taxpayer, plan, Now, CancellationToken.None);
        Assert.Equal(Eolent.FiscalCz.Outbox.AnswerOutcomeKind.Transient, first.Outcome.Kind);
        Assert.Equal("environment", first.LocalProblems.Single().Code);

        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pem");
        using var rootKey = RSA.Create(2048);
        using var rootCertificate = new CertificateRequest("CN=Test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(Now.AddDays(-1), Now.AddDays(30));
        await File.WriteAllTextAsync(root, rootCertificate.ExportCertificatePem());
        var options = new AuthorityOptions { Playground = new AuthorityEnvironmentOptions { Endpoint = new Uri("https://authority.example.invalid/"), Roots = [root], SignerCommonName = "Signer" } };
        using var pool = new EetClientPool(new FixedOptions(options));
        var second = await new EetSaleTransport(pool, f.Certificates).SendAsync(sale, taxpayer, plan, Now, CancellationToken.None);
        Assert.Equal(Eolent.FiscalCz.Outbox.AnswerOutcomeKind.Transient, second.Outcome.Kind);
        Assert.Equal("certificate", second.LocalProblems.Single().Code);
        File.Delete(root);
    }

    private sealed class FakeProbe(ConnectionTestOutcome outcome) : IConnectionProbe
    {
        public int Calls { get; private set; }

        public Task<ConnectionTestOutcome> TestAsync(Taxpayer taxpayer, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(outcome);
        }
    }

    private static TaxpayerSettingsService WithProbe(Fixture f, FakeProbe probe) => new(f.Store, f.Certificates, f.Unit, new Ids(), f.Clock, probe);

    [Fact]
    [Trait("requirement", "C1")]
    public async Task A_taxpayer_is_enabled_only_when_the_verification_send_passes()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);

        var failing = new FakeProbe(new ConnectionTestOutcome("reportsError", 5, [], []));
        var refused = await WithProbe(f, failing).EnableAsync(taxpayer.Id, CancellationToken.None);
        Assert.Equal((SettingsStatus.Invalid, 1), (refused.Status, failing.Calls));
        Assert.Equal(["connection.reportsError"], refused.Problems);
        Assert.False(taxpayer.Enabled);

        var passing = new FakeProbe(new ConnectionTestOutcome(ConnectionTestOutcome.Works, null, [], []));
        var enabled = await WithProbe(f, passing).EnableAsync(taxpayer.Id, CancellationToken.None);
        Assert.Equal((SettingsStatus.Ok, 1), (enabled.Status, passing.Calls));
        Assert.True(taxpayer.Enabled);
    }

    [Fact]
    [Trait("requirement", "A4")]
    public async Task The_connection_test_changes_nothing_and_says_what_the_authority_answered()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        var probe = new FakeProbe(new ConnectionTestOutcome("reportsError", 3, [1], []));

        var result = await WithProbe(f, probe).TestConnectionAsync(taxpayer.Id, CancellationToken.None);

        Assert.Equal(SettingsStatus.Ok, result.Status);
        Assert.Equal(("reportsError", 3), (result.Value!.Result, result.Value.ErrorCode));
        Assert.Equal(0, f.Unit.Commits - 1);
        Assert.False(taxpayer.Enabled);
        Assert.Equal(SettingsStatus.NotFound, (await WithProbe(f, probe).TestConnectionAsync(Guid.NewGuid(), CancellationToken.None)).Status);
        Assert.Equal("notReady", (await f.Service.TestConnectionAsync(taxpayer.Id, CancellationToken.None)).Value!.Result);
    }

    [Fact]
    [Trait("requirement", "A4")]
    public async Task A_change_touches_only_the_values_it_names_and_checks_them()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        taxpayer.DefaultUnit = "11";

        var changed = await f.Service.UpdateAsync(taxpayer.Id, new TaxpayerChanges(MultiTaxpayer: true, ResponseTimeLimitSeconds: 8, HasDefaultPointOfSale: true, DefaultPointOfSale: "K1"), CancellationToken.None);

        Assert.Equal(SettingsStatus.Ok, changed.Status);
        Assert.Equal((true, 8, "11", "K1", Eic, FiscalEnvironments.Playground), (taxpayer.MultiTaxpayer, taxpayer.ResponseTimeLimitSeconds, taxpayer.DefaultUnit, taxpayer.DefaultPointOfSale, taxpayer.EicPopl, taxpayer.Environment));
        var cleared = await f.Service.UpdateAsync(taxpayer.Id, new TaxpayerChanges(HasDefaultUnit: true, DefaultUnit: null), CancellationToken.None);
        Assert.Equal((SettingsStatus.Ok, null), (cleared.Status, taxpayer.DefaultUnit));
        var bad = await f.Service.UpdateAsync(taxpayer.Id, new TaxpayerChanges(HasAuthorisingEic: true, AuthorisingEic: "x", ResponseTimeLimitSeconds: 1, HasDefaultUnit: true, DefaultUnit: "0", HasDefaultPointOfSale: true, DefaultPointOfSale: "!"), CancellationToken.None);
        Assert.Equal(SettingsStatus.Invalid, bad.Status);
        Assert.Equal(["eic_poverujiciho", "responseTimeLimitSeconds", "defaultUnit", "defaultPointOfSale"], bad.Problems);
        Assert.Equal(SettingsStatus.NotFound, (await f.Service.UpdateAsync(Guid.NewGuid(), new TaxpayerChanges(), CancellationToken.None)).Status);
    }

    [Fact]
    [Trait("requirement", "A4")]
    public async Task A_unit_and_a_point_of_sale_can_be_renamed_but_never_renumbered()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        var unit = (await f.Service.AddUnitAsync(taxpayer.Id, 11, "Shop", CancellationToken.None)).Value!;
        var point = (await f.Service.AddPointOfSaleAsync(unit.Id, "K1", null, CancellationToken.None)).Value!;

        var renamed = await f.Service.RenameUnitAsync(unit.Id, " Main shop ", CancellationToken.None);
        var named = await f.Service.RenamePointOfSaleAsync(point.Id, "Till 1", CancellationToken.None);
        Assert.Equal(("Till 1", "K1"), (named.Value!.Name, named.Value.IdPokl));
        var unnamed = await f.Service.RenamePointOfSaleAsync(point.Id, " ", CancellationToken.None);

        Assert.Equal(("Main shop", 11), (renamed.Value!.Name, renamed.Value.IdJednotky));
        Assert.Null(unnamed.Value!.Name);
        Assert.Equal(SettingsStatus.Invalid, (await f.Service.RenameUnitAsync(unit.Id, " ", CancellationToken.None)).Status);
        Assert.Equal(SettingsStatus.NotFound, (await f.Service.RenameUnitAsync(Guid.NewGuid(), "x", CancellationToken.None)).Status);
        Assert.Equal(SettingsStatus.NotFound, (await f.Service.RenamePointOfSaleAsync(Guid.NewGuid(), "x", CancellationToken.None)).Status);
    }

    [Fact]
    [Trait("requirement", "C3")]
    public async Task The_taxpayer_response_shows_whether_a_certificate_is_set_and_never_the_certificate_or_its_password()
    {
        var f = Create();
        var taxpayer = await CreateTaxpayer(f);
        await f.Service.SetCertificateAsync(taxpayer.Id, ValidCertificate(), Password, CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(Eolent.FiscalCz.Api.SettingsApi.Show(taxpayer), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        Assert.Contains("\"certificateIsSet\":true", json, StringComparison.Ordinal);
        Assert.DoesNotContain(taxpayer.CertificateProtected!, json, StringComparison.Ordinal);
        Assert.DoesNotContain(taxpayer.CertificatePasswordProtected!, json, StringComparison.Ordinal);
        Assert.DoesNotContain("rotected", json, StringComparison.Ordinal);
    }
}
