using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Eolent.FiscalCz.Message;

/// <summary>A reason a local check rejected a sale before any call (PRD T5).</summary>
/// <param name="Code">A stable code: <c>eic_popl</c>, <c>id_jednotky</c>, <c>id_pokl</c>, <c>porad_cis</c>, <c>dat_trzby</c>, <c>celk_trzba</c>, <c>size</c> or <c>characters</c>.</param>
/// <param name="Message">What is wrong, for a person.</param>
public sealed record LocalCheckProblem(string Code, string Message);

/// <summary>The local checks that reject what the authority would reject, before a call (PRD T5): the masks and characters of the values, the format of the amount and of the time, and the size of the message. The certificate is checked by <see cref="TaxpayerCertificateCheck"/>.</summary>
public static partial class LocalChecks
{
    /// <summary>The most a message may be, with its envelope. The interface description says 12 kB; whether that is 12000 or 12288 bytes is to verify in the playground run, and the larger value never rejects a message the authority would take.</summary>
    public const int MaxMessageBytes = 12 * 1024;

    /// <summary>The largest absolute amount is below this.</summary>
    public const decimal AmountLimit = 100_000_000m;

    /// <summary>Checks the six values of a sale.</summary>
    public static IReadOnlyList<LocalCheckProblem> Sale(SaleValues sale)
    {
        ArgumentNullException.ThrowIfNull(sale);
        var problems = new List<LocalCheckProblem>();
        if (!EicMask().IsMatch(sale.EicPopl))
        {
            problems.Add(new("eic_popl", "The taxpayer's EIC must be CZ followed by 8 to 10 digits."));
        }

        if (sale.IdJednotky is < 1 or > 999_999_999)
        {
            problems.Add(new("id_jednotky", "The registration unit must be from 1 to 999999999."));
        }

        if (!PoklMask().IsMatch(sale.IdPokl))
        {
            problems.Add(new("id_pokl", "The point of sale must be 1 to 20 characters of 0-9 a-z A-Z . , : ; / # - _ and space."));
        }

        if (!NumberMask().IsMatch(sale.PoradCis))
        {
            problems.Add(new("porad_cis", "The number of the sale must be 1 to 25 characters of 0-9 a-z A-Z . , : ; / # - _ and space."));
        }

        if (sale.DatTrzby.Offset.Ticks % TimeSpan.TicksPerMinute != 0 || sale.DatTrzby.Offset > TimeSpan.FromHours(14) || sale.DatTrzby.Offset < TimeSpan.FromHours(-14))
        {
            problems.Add(new("dat_trzby", "The time of the sale needs a whole-minute offset within 14 hours."));
        }

        if (sale.CelkTrzba == 0 && decimal.IsNegative(sale.CelkTrzba))
        {
            problems.Add(new("celk_trzba", "The amount is never written as -0.00."));
        }
        else if (Math.Abs(sale.CelkTrzba) >= AmountLimit || decimal.Round(sale.CelkTrzba, 2) != sale.CelkTrzba)
        {
            problems.Add(new("celk_trzba", "The amount must have at most two decimals and be below 100 000 000 in absolute value."));
        }

        return problems;
    }

    /// <summary>Checks the message uuid (uuid_zpravy): the interface description allows the versions 1 to 5 and the RFC variant, and recommends version 4. A version 7 uuid, which the platform's id generator makes, is a schema error (answer code 3).</summary>
    public static IReadOnlyList<LocalCheckProblem> Uuid(string uuidZpravy)
    {
        ArgumentNullException.ThrowIfNull(uuidZpravy);
        return UuidMask().IsMatch(uuidZpravy) ? [] : [new("uuid_zpravy", "The message uuid must be a version 1 to 5 uuid of the RFC variant (version 4 is recommended).")];
    }

    /// <summary>Checks the serialized envelope: at most <see cref="MaxMessageBytes"/> and only the characters the interface allows (tab, line feed, carriage return and 32 to 126).</summary>
    public static IReadOnlyList<LocalCheckProblem> Envelope(string envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var problems = new List<LocalCheckProblem>();
        if (Encoding.UTF8.GetByteCount(envelope) > MaxMessageBytes)
        {
            problems.Add(new("size", "The message is larger than 12 kB."));
        }

        if (envelope.Any(c => c is not ('\t' or '\n' or '\r') && (c < 32 || c > 126)))
        {
            problems.Add(new("characters", "The message has a character outside the ones the interface allows."));
        }

        return problems;
    }

    [GeneratedRegex(@"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[1-5][0-9a-fA-F]{3}-[89abAB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UuidMask();

    [GeneratedRegex(@"\ACZ[0-9]{8,10}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EicMask();

    [GeneratedRegex(@"\A[0-9a-zA-Z.,:;/#\-_ ]{1,20}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PoklMask();

    [GeneratedRegex(@"\A[0-9a-zA-Z.,:;/#\-_ ]{1,25}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex NumberMask();
}

/// <summary>The number of a sale of an invoice: <c>&lt;invoice number&gt;/&lt;n&gt;</c> (PRD F6).</summary>
public static class PoradCis
{
    /// <summary>The most characters of a number.</summary>
    public const int MaxLength = 25;

    /// <summary>The largest <c>n</c>: with <c>/999</c> an invoice number has at most 21 characters.</summary>
    public const int MaxCounter = 999;

    /// <summary>The longest invoice number that always fits.</summary>
    public const int MaxInvoiceNumberLength = MaxLength - 4;

    /// <summary>Whether an invoice number is within the mask and short enough for every <c>n</c>. A taxpayer is enabled only when its numbers fit.</summary>
    public static bool InvoiceNumberFits(string invoiceNumber)
    {
        ArgumentNullException.ThrowIfNull(invoiceNumber);
        return invoiceNumber.Length is >= 1 and <= MaxInvoiceNumberLength && LocalChecks.NumberMask().IsMatch(invoiceNumber);
    }

    /// <summary>Composes the number of the n-th registered payment, refund or reversal of an invoice, or says why it cannot be: <c>counter</c> (n above 999), <c>characters</c> or <c>length</c>.</summary>
    public static (string? Number, string? Problem) Compose(string invoiceNumber, int n)
    {
        ArgumentNullException.ThrowIfNull(invoiceNumber);
        if (n is < 1 or > MaxCounter)
        {
            return (null, "counter");
        }

        var number = string.Create(CultureInfo.InvariantCulture, $"{invoiceNumber}/{n}");
        if (!LocalChecks.NumberMask().IsMatch(number))
        {
            return (null, number.Length > MaxLength ? "length" : "characters");
        }

        return (number, null);
    }
}
