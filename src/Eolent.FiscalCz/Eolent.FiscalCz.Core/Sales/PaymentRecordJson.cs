using System.Globalization;
using System.Text.Json;

namespace Eolent.FiscalCz.Sales;

/// <summary>Reads the data of a payment event, or a record of the Payments listing, into a <see cref="PaymentRecord"/>. The fields are those of the hub's event schemas; the reader fails on a missing required one instead of guessing.</summary>
public static class PaymentRecordJson
{
    /// <summary>Reads a record. Returns false, with the reason, when a required field is missing or malformed.</summary>
    public static bool TryRead(JsonElement data, out PaymentRecord? record, out string? problem)
    {
        record = null;
        problem = null;
        if (data.ValueKind != JsonValueKind.Object)
        {
            problem = "The data is not an object.";
            return false;
        }

        try
        {
            record = new PaymentRecord(
                Guid(data, "paymentId"),
                Kind(Text(data, "kind")),
                Guid(data, "sellerId"),
                OptionalGuid(data, "invoiceId"),
                OptionalText(data, "invoiceNumber"),
                Text(data, "method"),
                Text(data, "channel"),
                DateTimeOffset.Parse(Text(data, "paidAt"), CultureInfo.InvariantCulture, DateTimeStyles.None),
                Text(data, "currency"),
                Text(data, "accountingCurrency"),
                data.GetProperty("amount").GetDecimal(),
                data.GetProperty("accountingAmount").GetDecimal(),
                OptionalGuid(data, "originalPaymentId"),
                OptionalText(data, "locationCode"),
                OptionalText(data, "registerCode"),
                OptionalText(data, "receiptNumber"));
            return true;
        }
        catch (Exception e) when (e is KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException)
        {
            problem = e.Message;
            return false;
        }
    }

    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString() ?? throw new FormatException($"{name} is null.");

    private static string? OptionalText(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static Guid Guid(JsonElement e, string name) => System.Guid.Parse(Text(e, name));

    private static Guid? OptionalGuid(JsonElement e, string name) => OptionalText(e, name) is { } t ? System.Guid.Parse(t) : null;

    private static PaymentKind Kind(string kind) => kind switch
    {
        "payment" => PaymentKind.Payment,
        "refund" => PaymentKind.Refund,
        "reversal" => PaymentKind.Reversal,
        _ => throw new FormatException($"Unknown kind {kind}."),
    };
}
