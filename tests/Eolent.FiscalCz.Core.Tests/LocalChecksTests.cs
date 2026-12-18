using Eolent.FiscalCz.Message;
using Xunit;

namespace Eolent.FiscalCz.Tests;

public class LocalChecksTests
{
    private static readonly SaleValues Good = new("CZ99999990", 211, "K1", "2027-000123/1", new DateTimeOffset(2027, 1, 5, 10, 30, 12, TimeSpan.FromHours(1)), 1210.50m);

    [Fact]
    public void A_good_sale_has_no_problem() => Assert.Empty(LocalChecks.Sale(Good));

    [Theory]
    [InlineData("e23e5a5a-08d7-4a08-844d-2b6c6b60621d", true)]
    [InlineData("123E4567-E89B-12D3-A456-426614174000", true)]
    [InlineData("01a28778-0b6a-787a-a701-c752c30043c9", false)]
    [InlineData("e23e5a5a-08d7-4a08-044d-2b6c6b60621d", false)]
    [InlineData("e23e5a5a08d74a08844d2b6c6b60621d", false)]
    [InlineData("", false)]
    public void The_message_uuid_is_a_version_one_to_five_uuid_of_the_rfc_variant(string uuid, bool good) => Assert.Equal(good, LocalChecks.Uuid(uuid).Count == 0);

    [Fact]
    public async Task A_message_with_a_version_seven_uuid_is_refused_locally_without_a_call()
    {
        using var client = new Eolent.FiscalCz.Client.EetClient(new Eolent.FiscalCz.Client.EetClientOptions { Endpoint = new Uri("http://127.0.0.1:9/"), ResponseTimeLimit = TimeSpan.FromSeconds(2) });
        using var taxpayer = HubFiles.CertWithKey("taxpayer");
        var sender = new Eolent.FiscalCz.Client.AttemptSender(client, AnswerFixtures.Trust(), Eolent.FiscalCz.Outbox.EetEnvironment.Production);

        var result = await sender.SendAsync(Good, new Eolent.FiscalCz.Outbox.AttemptPlan(Guid.CreateVersion7().ToString(), true), taxpayer, AnswerFixtures.Now);

        Assert.Null(result.Call);
        Assert.Contains(result.LocalProblems, static p => p.Code == "uuid_zpravy");
    }

    [Theory]
    [InlineData("eic_popl", "CZ1234567")]
    [InlineData("eic_popl", "SK99999990")]
    [InlineData("eic_popl", "CZ99999990\n")]
    public void The_eic_is_checked_by_its_mask(string code, string eic) => Assert.Contains(LocalChecks.Sale(Good with { EicPopl = eic }), p => p.Code == code);

    [Theory]
    [InlineData(0)]
    [InlineData(1_000_000_000)]
    public void The_unit_is_checked_by_its_range(int unit) => Assert.Contains(LocalChecks.Sale(Good with { IdJednotky = unit }), p => p.Code == "id_jednotky");

    [Theory]
    [InlineData("")]
    [InlineData("123456789012345678901")]
    [InlineData("Kasa č. 1")]
    [InlineData("K1\n")]
    public void The_point_of_sale_is_checked_by_its_mask(string pokl) => Assert.Contains(LocalChecks.Sale(Good with { IdPokl = pokl }), p => p.Code == "id_pokl");

    [Fact]
    public void The_edges_of_the_masks_are_accepted()
    {
        Assert.Empty(LocalChecks.Sale(Good with { IdPokl = "Pokl.1,a:b;c/d#e-f_g", IdJednotky = 999_999_999, PoradCis = new string('a', 25) }));
        Assert.Empty(LocalChecks.Sale(Good with { IdPokl = new string('9', 20), IdJednotky = 1, EicPopl = "CZ1234567890" }));
    }

    [Theory]
    [InlineData("-0.00")]
    [InlineData("100000000.00")]
    [InlineData("-100000000.00")]
    [InlineData("1.005")]
    public void The_amount_is_checked(string amount) => Assert.Contains(LocalChecks.Sale(Good with { CelkTrzba = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) }), p => p.Code == "celk_trzba");

    [Theory]
    [InlineData("99999999.99")]
    [InlineData("-99999999.99")]
    [InlineData("0.00")]
    [InlineData("-0.01")]
    public void The_amounts_that_fit_are_accepted(string amount) => Assert.Empty(LocalChecks.Sale(Good with { CelkTrzba = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) }));

    [Fact]
    public void The_size_and_the_characters_of_the_message_are_checked()
    {
        Assert.Empty(LocalChecks.Envelope("<a>text\r\n\t</a>"));
        Assert.Contains(LocalChecks.Envelope(new string('a', LocalChecks.MaxMessageBytes + 1)), p => p.Code == "size");
        Assert.Contains(LocalChecks.Envelope("<a>č</a>"), p => p.Code == "characters");
        Assert.Contains(LocalChecks.Envelope("<a>\u0001</a>"), p => p.Code == "characters");
        Assert.Empty(LocalChecks.Envelope(new string('a', LocalChecks.MaxMessageBytes)));
    }

    [Fact]
    public void The_number_of_an_invoiced_sale_follows_F6()
    {
        Assert.Equal(("2027-000123/1", null), PoradCis.Compose("2027-000123", 1));
        Assert.Equal(("2027-0000000000000123/999", null), PoradCis.Compose("2027-0000000000000123", 999)); // 21 + 4 = 25
        Assert.Equal((null, "length"), PoradCis.Compose("2027-00000000000001234", 999)); // 22 + 4 = 26
        Assert.Equal((null, "counter"), PoradCis.Compose("2027-000123", 1000));
        Assert.Equal((null, "counter"), PoradCis.Compose("2027-000123", 0));
        Assert.Equal((null, "characters"), PoradCis.Compose("2027-Č23", 1));
        Assert.True(PoradCis.InvoiceNumberFits("2027-0000000000000123"));
        Assert.False(PoradCis.InvoiceNumberFits("2027-00000000000001234"));
        Assert.False(PoradCis.InvoiceNumberFits(string.Empty));
    }

    [Fact]
    public void A_signed_vector_passes_the_message_checks()
    {
        using var doc = HubFiles.Json("vectors", "signature.json");
        foreach (var v in doc.RootElement.GetProperty("vectors").EnumerateArray())
        {
            Assert.Empty(LocalChecks.Envelope(v.GetProperty("envelope").GetString()!));
        }
    }
}
