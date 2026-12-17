using System.Globalization;
using System.Text.Json;
using Eolent.FiscalCz.Message;
using Eolent.FiscalCz.Sales;
using Xunit;

namespace Eolent.FiscalCz.Tests;

/// <summary>PRD F1 to F7 and I2 against the hub's sample events and the scripted Payments listing.</summary>
public class SaleDerivationTests
{
    public static TheoryData<string> CaseIds()
    {
        using var doc = HubFiles.Json("fixtures", "sale-derivation.json");
        var data = new TheoryData<string>();
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            data.Add(c.GetProperty("id").GetString()!);
        }

        return data;
    }

    private static List<TaxpayerRef> Taxpayers(JsonElement list) => [.. list.EnumerateArray().Select(t => new TaxpayerRef(
        System.Guid.Parse(t.GetProperty("sellerId").GetString()!),
        t.GetProperty("eic").GetString()!,
        t.GetProperty("enabled").GetBoolean(),
        t.GetProperty("defaultUnit").GetString()!,
        t.GetProperty("defaultPointOfSale").GetString()!))];

    private static ExistingSale Existing(JsonElement s) => new(
        System.Guid.Parse(s.GetProperty("paymentId").GetString()!),
        s.TryGetProperty("invoiceId", out var i) ? System.Guid.Parse(i.GetString()!) : null);

    private static PaymentRecord Record(JsonElement data)
    {
        Assert.True(PaymentRecordJson.TryRead(data, out var record, out var problem), problem);
        return record!;
    }

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void The_case_creates_what_the_vectors_say(string id)
    {
        using var doc = HubFiles.Json("fixtures", "sale-derivation.json");
        var root = doc.RootElement;
        var c = root.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
        var taxpayers = Taxpayers(c.TryGetProperty("taxpayers", out var t) ? t : root.GetProperty("defaultTaxpayers"));
        var existing = new List<ExistingSale>();
        if (c.TryGetProperty("existingSales", out var list))
        {
            existing.AddRange(list.EnumerateArray().Select(Existing));
        }

        if (c.TryGetProperty("existingSalesRepeat", out var repeat))
        {
            var one = Existing(repeat.GetProperty("sale"));
            existing.AddRange(Enumerable.Range(0, repeat.GetProperty("count").GetInt32()).Select(i => one with { PaymentId = System.Guid.NewGuid() }));
        }

        var result = SaleDerivation.Derive(Record(c.GetProperty("data")), taxpayers, existing);
        var expect = c.GetProperty("expect");
        var action = expect.GetProperty("action").GetString();
        Assert.Equal(action, char.ToLowerInvariant(result.Action.ToString()[0]) + result.Action.ToString()[1..]);
        if (action == "sale")
        {
            var six = expect.GetProperty("six");
            var sale = result.Sale!;
            Assert.Equal(six.GetProperty("eic_popl").GetString(), sale.EicPopl);
            Assert.Equal(six.GetProperty("id_jednotky").GetString(), sale.IdJednotky.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(six.GetProperty("id_pokl").GetString(), sale.IdPokl);
            Assert.Equal(six.GetProperty("porad_cis").GetString(), sale.PoradCis);
            Assert.Equal(six.GetProperty("celk_trzba").GetString(), sale.CelkTrzba.ToString("0.00", CultureInfo.InvariantCulture));
            Assert.Equal(six.GetProperty("dat_trzby").GetString(), sale.DatTrzby.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture));
            Assert.Empty(LocalChecks.Sale(sale));
        }
        else
        {
            Assert.Equal(expect.GetProperty("reason").GetString(), result.Reason);
            Assert.Null(result.Sale);
        }
    }

    [Fact]
    public void Reconciliation_creates_the_missing_sales_in_the_order_of_the_vectors_and_is_idempotent()
    {
        using var doc = HubFiles.Json("fixtures", "payments-listing.json");
        var l = doc.RootElement;
        var taxpayers = Taxpayers(l.GetProperty("taxpayers"));
        var items = l.GetProperty("pages").EnumerateArray().SelectMany(p => p.GetProperty("items").EnumerateArray()).Select(Record).ToList();
        var byId = l.GetProperty("byId").EnumerateObject().ToDictionary(p => System.Guid.Parse(p.Name), p => Record(p.Value));
        var existing = l.GetProperty("existingSales").EnumerateArray().Select(Existing).ToList();

        var created = Reconciliation.Reconcile(items, taxpayers, existing, id => byId.GetValueOrDefault(id));
        var expected = l.GetProperty("expectCreatedInOrder").EnumerateArray().ToList();
        Assert.Equal(expected.Count, created.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].GetProperty("paymentId").GetString(), created[i].Record.PaymentId.ToString());
            Assert.Equal(expected[i].GetProperty("porad_cis").GetString(), created[i].Sale.PoradCis);
            Assert.Equal(expected[i].GetProperty("celk_trzba").GetString(), created[i].Sale.CelkTrzba.ToString("0.00", CultureInfo.InvariantCulture));
        }

        foreach (var none in l.GetProperty("expectNoSaleFor").EnumerateArray())
        {
            Assert.DoesNotContain(created, c => c.Record.PaymentId.ToString() == none.GetString());
        }

        // Running it again with what it created creates nothing (O2).
        var all = existing.Concat(created.Select(c => new ExistingSale(c.Record.PaymentId, c.Record.InvoiceId))).ToList();
        Assert.Empty(Reconciliation.Reconcile(items, taxpayers, all, id => byId.GetValueOrDefault(id)));
    }

    [Fact]
    public void A_record_that_cannot_be_read_says_why()
    {
        Assert.False(PaymentRecordJson.TryRead(JsonDocument.Parse("{\"paymentId\":\"x\"}").RootElement, out var record, out var problem));
        Assert.Null(record);
        Assert.NotNull(problem);
        Assert.False(PaymentRecordJson.TryRead(JsonDocument.Parse("[]").RootElement, out _, out _));
    }
}
