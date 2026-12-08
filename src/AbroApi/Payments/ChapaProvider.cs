using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AbroApi.Payments;

/// Chapa (https://developer.chapa.co): the passenger pays on Chapa's hosted
/// checkout page with telebirr, CBE Birr, M-Pesa or a card. The money goes
/// to TravelMate's Chapa account, not the driver's, so the verifier finds
/// the driver from the seat reference instead of the receiving account.
///
/// Config: Payments:Chapa:SecretKey (CHASECK_TEST-… or CHASECK-…),
/// Payments:Chapa:WebhookSecret (the "secret hash" set with the webhook URL
/// in the Chapa dashboard), Payments:PublicUrl (this API's public address;
/// Render's RENDER_EXTERNAL_URL is used when it isn't set).
public partial class ChapaProvider(HttpClient http, IConfiguration config, ILogger<ChapaProvider> log)
    : IPaymentProvider
{
    public const string ProviderName = "chapa";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Name => ProviderName;
    public string Method => "telebirr";
    public bool PaysDriverDirectly => false;

    public static bool Configured(IConfiguration config) =>
        config["Payments:Chapa:SecretKey"] is { Length: > 0 };

    public static void Configure(HttpClient http, IConfiguration config)
    {
        http.BaseAddress = new Uri(config["Payments:Chapa:BaseUrl"] is { Length: > 0 } u ? u : "https://api.chapa.co/");
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", config["Payments:Chapa:SecretKey"]?.Trim());
        http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<ChargeRequest> CreateChargeAsync(ChargeSpec spec, CancellationToken ct)
    {
        // Chapa wants a new tx_ref for every attempt; the seat reference
        // stays in front so the verifier can read it back.
        var txRef = $"{spec.OrderRef}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
        var api = PublicUrl();
        var request = new Dictionary<string, object?>
        {
            ["amount"] = spec.Amount.ToString(CultureInfo.InvariantCulture),
            ["currency"] = "ETB",
            ["tx_ref"] = txRef,
            // Chapa requires an email; passengers sign in by phone, so
            // receipts go to TravelMate's own address.
            ["email"] = config["Payments:Chapa:Email"] is { Length: > 0 } email ? email : null,
            ["first_name"] = spec.PayerName is { Length: > 0 } n ? Plain(n) : "TravelMate",
            ["last_name"] = "Passenger",
            ["phone_number"] = LocalPhone(spec.PayerPhone),
            ["callback_url"] = api is null ? null : $"{api}/api/v1/payments/return/{Name}",
            ["return_url"] = api is null ? null : $"{api}/api/v1/payments/done",
            ["customization"] = new Dictionary<string, string>
            {
                // Chapa: title at most 16 characters; description only
                // letters, numbers, spaces, hyphens, underscores and dots.
                ["title"] = "TravelMate",
                ["description"] = Plain(spec.Title),
            },
        };
        foreach (var k in request.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) request.Remove(k);
        HttpResponseMessage res;
        string body;
        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json");
            res = await http.PostAsync("v1/transaction/initialize", content, ct);
            body = await res.Content.ReadAsStringAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning(e, "Chapa initialize unreachable");
            throw new PaymentProviderException("Couldn't reach Chapa. Try again.");
        }
        var url = Read<InitResponse>(body)?.Data?.CheckoutUrl;
        if (!res.IsSuccessStatusCode || string.IsNullOrEmpty(url))
        {
            log.LogWarning("Chapa initialize failed {Status}: {Body}", (int)res.StatusCode, Trim(body));
            throw new PaymentProviderException(ReasonOf(body) is { } why
                ? $"Chapa couldn't start the payment: {why}"
                : "Chapa couldn't start the payment. Try again.");
        }
        return new ChargeRequest(Name, spec.OrderRef, spec.Amount, url, url);
    }

    /// Chapa signs the body with the secret hash (x-chapa-signature), and
    /// the secret hash with itself (chapa-signature). Either is accepted;
    /// the verifier asks Chapa about the transaction before trusting it.
    public PaymentNotice? ReadWebhook(string body, IHeaderDictionary headers)
    {
        if (config["Payments:Chapa:WebhookSecret"] is not { Length: > 0 } secret) return null;
        var key = Encoding.UTF8.GetBytes(secret);
        var signed =
            Matches(headers["x-chapa-signature"].ToString(), HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body))) ||
            Matches(headers["chapa-signature"].ToString(), HMACSHA256.HashData(key, key));
        if (!signed) return null;
        var hook = Read<Transaction>(body);
        return hook?.TxRef is { Length: > 0 } ? ToNotice(hook, body) : null;
    }

    public async Task<PaymentNotice?> QueryAsync(string providerRef, CancellationToken ct)
    {
        if (!TxRefPattern().IsMatch(providerRef)) return null;
        var res = await http.GetAsync($"v1/transaction/verify/{Uri.EscapeDataString(providerRef)}", ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return null;
        var data = Read<VerifyResponse>(body)?.Data;
        // Only a finished payment in birr counts; a pending one is asked about again later.
        if (data?.TxRef != providerRef || data.Currency != "ETB") return null;
        return data.Status is "success" or "failed" ? ToNotice(data, body) : null;
    }

    private PaymentNotice ToNotice(Transaction t, string raw)
    {
        var amount = decimal.TryParse(t.Amount?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var a)
            ? (int)Math.Round(a) : 0;
        var payer = string.Join(' ', new[] { t.FirstName, t.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new PaymentNotice(
            t.TxRef!, OrderRefOf(t.TxRef!), amount, Recipient: "chapa",
            Payer: payer.Length > 0 ? payer : null, Succeeded: t.Status == "success",
            PaidAt: (t.UpdatedAt ?? t.CreatedAt)?.ToUniversalTime() ?? DateTime.UtcNow, Raw: raw);
    }

    /// "TM-E7906F-3-1A2B3C4D" → "TM-E7906F-3".
    private static string? OrderRefOf(string txRef) =>
        TxRefPattern().Match(txRef) is { Success: true } m ? m.Groups[1].Value : null;

    /// Chapa wants "09xxxxxxxx" or "07xxxxxxxx".
    private static string? LocalPhone(string? phone)
    {
        var d = PaymentAccounts.Normalise(phone);
        return d.Length == 12 && d.StartsWith("251") ? "0" + d[3..] : null;
    }

    private string? PublicUrl() =>
        (config["Payments:PublicUrl"] is { Length: > 0 } u ? u : config["RENDER_EXTERNAL_URL"])?.TrimEnd('/');

    private static bool Matches(string given, byte[] expected) =>
        given.Length > 0 && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(given.ToLowerInvariant()),
            Encoding.ASCII.GetBytes(Convert.ToHexString(expected).ToLowerInvariant()));

    private static string Plain(string s) => NotPlain().Replace(s.Replace("→", "to"), "").Trim();

    /// Chapa's own words for a refusal: "message" is a sentence, or an
    /// object of field → errors, e.g. {"email":["validation.email"]}.
    private static string? ReasonOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("message", out var m)) return null;
            var text = m.ValueKind switch
            {
                JsonValueKind.String => m.GetString(),
                JsonValueKind.Object => string.Join("; ", m.EnumerateObject().Select(p =>
                    $"{p.Name}: {(p.Value.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", p.Value.EnumerateArray().Select(v => v.ToString()))
                        : p.Value.ToString())}")),
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? null : Trim(text.Trim());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;

    private static T? Read<T>(string body)
    {
        try { return JsonSerializer.Deserialize<T>(body, Json); }
        catch (JsonException) { return default; }
    }

    [GeneratedRegex(@"^(TM-[0-9A-F]{6}-\d{1,3})-[0-9A-F]{8}$")]
    private static partial Regex TxRefPattern();

    [GeneratedRegex(@"[^A-Za-z0-9 ._-]")]
    private static partial Regex NotPlain();

    private record InitResponse(string? Status, InitData? Data);

    private record InitData([property: System.Text.Json.Serialization.JsonPropertyName("checkout_url")] string? CheckoutUrl);

    private record VerifyResponse(string? Status, Transaction? Data);

    private record Transaction(
        [property: System.Text.Json.Serialization.JsonPropertyName("tx_ref")] string? TxRef,
        string? Status,
        JsonElement? Amount,
        string? Currency,
        [property: System.Text.Json.Serialization.JsonPropertyName("first_name")] string? FirstName,
        [property: System.Text.Json.Serialization.JsonPropertyName("last_name")] string? LastName,
        [property: System.Text.Json.Serialization.JsonPropertyName("created_at")] DateTime? CreatedAt,
        [property: System.Text.Json.Serialization.JsonPropertyName("updated_at")] DateTime? UpdatedAt);
}

/// A provider refused or failed to start a payment; the message is for the user.
public class PaymentProviderException(string message) : Exception(message);
