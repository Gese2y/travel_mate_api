namespace AbroApi.Payments;

/// What a provider says about one transaction. Amounts are whole birr.
public record PaymentNotice(
    string ProviderRef,
    string? OrderRef,
    int Amount,
    string Recipient,
    string? Payer,
    bool Succeeded,
    DateTime PaidAt,
    string Raw);

/// What to collect for one seat.
/// What to collect for one seat. The payer is known when the passenger pays
/// from the app; not when the driver shows a QR code.
public record ChargeSpec(
    string OrderRef, int Amount, string Recipient, string Title,
    string? PayerName = null, string? PayerPhone = null);

/// What the passenger scans or opens to pay one seat.
public record ChargeRequest(string Provider, string OrderRef, int Amount, string QrContent, string? CheckoutUrl);

/// One payment provider (telebirr's merchant gateway, a gateway such as
/// Chapa, or the development mock). Adding a provider means adding one of
/// these and registering it; the verifier and the trip code don't change.
public interface IPaymentProvider
{
    /// Short id stored on transactions and used in the webhook URL,
    /// e.g. "mock_telebirr".
    string Name { get; }

    /// The payment method the seat shows once paid: telebirr | bank.
    string Method { get; }

    /// True when the payment lands in the driver's own account (telebirr
    /// merchant QR), so the receiving account names the driver. False for a
    /// gateway that collects into TravelMate's account (Chapa); then the
    /// seat reference names the driver.
    bool PaysDriverDirectly => true;

    /// Starts a payment for one seat. The order reference must travel with
    /// the payment so the callback can name the seat.
    Task<ChargeRequest> CreateChargeAsync(ChargeSpec spec, CancellationToken ct);

    /// Reads a callback. Returns null when the signature is missing or wrong;
    /// such a request is ignored.
    PaymentNotice? ReadWebhook(string body, IHeaderDictionary headers);

    /// Asks the provider directly about a transaction. The verifier trusts
    /// this answer, not the callback body. Null if the provider doesn't know it.
    Task<PaymentNotice?> QueryAsync(string providerRef, CancellationToken ct);
}

/// The registered providers, by name.
public class PaymentProviders(IEnumerable<IPaymentProvider> providers, IConfiguration config)
{
    private readonly Dictionary<string, IPaymentProvider> _byName =
        providers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    public IPaymentProvider? Get(string name) => _byName.GetValueOrDefault(name);

    /// The provider used for new seat charges (Payments:Default), if any.
    public IPaymentProvider? Default =>
        config["Payments:Default"] is { Length: > 0 } name ? Get(name) : _byName.Values.FirstOrDefault();
}

public static class PaymentAccounts
{
    /// Ethiopian mobile numbers in one form, "2519XXXXXXXX", so "0912…",
    /// "+251912…" and "251912…" compare equal. Other input is returned as
    /// bare digits.
    public static string Normalise(string? phone)
    {
        var d = new string((phone ?? "").Where(char.IsDigit).ToArray());
        if (d.Length == 10 && d[0] == '0') return "251" + d[1..];
        if (d.Length == 9 && d[0] is '9' or '7') return "251" + d;
        return d;
    }
}
