using System.Globalization;
using Eolent.FiscalCz.Message;

namespace Eolent.FiscalCz.Sales;

/// <summary>From a payment record to the sale it creates, or to none, or to a rejection (PRD F1 to F7). It is a pure function of the record and what the module already holds.</summary>
public static class SaleDerivation
{
    private const string InPerson = "inPerson";
    private const string Offset = "offset";
    private const string Czk = "CZK";
    private static readonly Lazy<TimeZoneInfo> Prague = new(() => TimeZoneInfo.FindSystemTimeZoneById("Europe/Prague"));

    /// <summary>Applies F1 to F7 to a record.</summary>
    public static Derivation Derive(PaymentRecord record, IReadOnlyList<TaxpayerRef> taxpayers, IReadOnlyList<ExistingSale> existingSales)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(taxpayers);
        ArgumentNullException.ThrowIfNull(existingSales);

        var taxpayer = taxpayers.FirstOrDefault(t => t.SellerId == record.SellerId && t.Enabled);
        if (taxpayer is null)
        {
            return Derivation.None("noEnabledTaxpayer");
        }

        // F1: the channel decides, never the method; a set-off is not a payment of money.
        if (record.Channel != InPerson)
        {
            return Derivation.None("channel");
        }

        if (record.Kind == PaymentKind.Payment && record.Method == Offset)
        {
            return Derivation.None("offset");
        }

        // F3: a refund or a reversal is a sale only when the sale of the record it points at exists here.
        if (record.Kind != PaymentKind.Payment && !existingSales.Any(s => s.PaymentId == record.OriginalPaymentId))
        {
            return Derivation.None("originalNotRegistered");
        }

        // F5: CZK, or the accounting amount when the accounting currency is CZK.
        var amount = record.Amount;
        if (record.Currency != Czk)
        {
            if (record.AccountingCurrency != Czk)
            {
                return Derivation.Rejected("foreignCurrencyWithoutCzkAccounting");
            }

            amount = record.AccountingAmount;
        }

        var celkTrzba = Money(amount);
        if (celkTrzba is null)
        {
            return Derivation.Rejected("amountTooBig");
        }

        // F6: the number of the sale.
        string? number;
        int? counter = null;
        if (!string.IsNullOrEmpty(record.InvoiceNumber))
        {
            var n = existingSales.Count(s => s.InvoiceId == record.InvoiceId) + 1;
            if (n > PoradCis.MaxCounter)
            {
                return Derivation.Rejected("counterOverflow");
            }

            counter = n;
            number = string.Create(CultureInfo.InvariantCulture, $"{record.InvoiceNumber}/{n}");
        }
        else
        {
            number = record.ReceiptNumber;
        }

        if (string.IsNullOrEmpty(number) || number.Length > PoradCis.MaxLength || !LocalChecks.NumberMask().IsMatch(number))
        {
            return Derivation.Rejected("number");
        }

        // F7: the unit and the point of sale of the payment, otherwise the taxpayer's defaults.
        if (!int.TryParse(record.LocationCode ?? taxpayer.DefaultUnit, NumberStyles.None, CultureInfo.InvariantCulture, out var unit))
        {
            return Derivation.Rejected("unit");
        }

        var sale = new SaleValues(taxpayer.Eic, unit, record.RegisterCode ?? taxpayer.DefaultPointOfSale, number, SoldAt(record.PaidAt), celkTrzba.Value);
        return new Derivation(DerivationAction.Sale, null, sale, counter);
    }

    /// <summary>F4: the time of the sale in the taxpayer's local time (Europe/Prague) with its offset, cut to the whole second.</summary>
    public static DateTimeOffset SoldAt(DateTimeOffset paidAt)
    {
        var utc = new DateTimeOffset(paidAt.UtcTicks - (paidAt.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        return TimeZoneInfo.ConvertTime(utc, Prague.Value);
    }

    // F5: two decimals, half away from zero, below 100 000 000 in absolute value, and never -0.00.
    private static decimal? Money(decimal amount)
    {
        var rounded = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (Math.Abs(rounded) >= LocalChecks.AmountLimit)
        {
            return null;
        }

        return rounded == 0 ? 0.00m : rounded;
    }
}
