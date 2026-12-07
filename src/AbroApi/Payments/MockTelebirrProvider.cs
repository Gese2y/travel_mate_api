using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbroApi.Payments;

/// DEVELOPMENT ONLY. Pretends to be telebirr so the whole payment flow can
/// be tried without merchant credentials. Registered only in Development
/// (or with Payments:Mock:Enabled=true); production uses a real provider.
///
/// It keeps its own ledger of "transactions" in memory. Callbacks are signed
/// with HMAC-SHA256 (Payments:Mock:Secret) in the X-Mock-Signature header,
/// the way real gateways sign theirs, and QueryAsync answers from the ledger.
public class MockTelebirrProvider(IConfiguration config) : IPaymentProvider
{
    public const string ProviderName = "mock_telebirr";

    private readonly ConcurrentDictionary<string, PaymentNotice> _ledger = new();
    private readonly byte[] _secret = Encoding.UTF8.GetBytes(
        config["Payments:Mock:Secret"] is { Length: > 0 } s ? s : "dev-mock-telebirr-secret");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Name => ProviderName;
    public string Method => "telebirr";

    public Task<ChargeRequest> CreateChargeAsync(ChargeSpec spec, CancellationToken ct) =>
        Task.FromResult(new ChargeRequest(
            Name, spec.OrderRef, spec.Amount,
            // A real provider returns its own QR payload or checkout link.
            $"mock-telebirr://pay?to={spec.Recipient}&amount={spec.Amount}&ref={spec.OrderRef}",
            null));

    /// Records a passenger's payment in the mock ledger and returns the signed
    /// callback telebirr would send. Used by the dev simulate endpoint.
    public (string Body, string Signature) Simulate(
        string orderRef, int amount, string recipient, string? payer, string? providerRef, bool succeeded)
    {
        var id = providerRef is { Length: > 0 } r ? r : "MOCK" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
        var body = JsonSerializer.Serialize(new MockCallback(id, orderRef, amount, recipient, payer,
            succeeded ? "SUCCESS" : "FAILED", DateTime.UtcNow), Json);
        _ledger.TryAdd(id, Parse(body)!);
        return (body, Sign(body));
    }

    public PaymentNotice? ReadWebhook(string body, IHeaderDictionary headers)
    {
        var given = headers["X-Mock-Signature"].ToString();
        if (given.Length == 0) return null;
        var expected = Encoding.ASCII.GetBytes(Sign(body));
        var actual = Encoding.ASCII.GetBytes(given);
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? Parse(body) : null;
    }

    public Task<PaymentNotice?> QueryAsync(string providerRef, CancellationToken ct) =>
        Task.FromResult(_ledger.GetValueOrDefault(providerRef));

    private string Sign(string body) =>
        Convert.ToHexString(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private static PaymentNotice? Parse(string body)
    {
        try
        {
            var c = JsonSerializer.Deserialize<MockCallback>(body, Json);
            if (c is null || string.IsNullOrWhiteSpace(c.TransactionId)) return null;
            return new PaymentNotice(c.TransactionId, c.OrderRef, c.Amount, c.Recipient ?? "", c.Payer,
                c.Status == "SUCCESS", c.PaidAt, body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private record MockCallback(
        string TransactionId, string? OrderRef, int Amount, string? Recipient, string? Payer,
        string Status, DateTime PaidAt);
}
