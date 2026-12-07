using System.Security.Claims;
using AbroApi.Common;
using AbroApi.Data;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Payments;

public record SimulatePaymentRequest(
    Guid TripId, int Seat, int? Amount, string? Recipient, string? OrderRef, string? ProviderRef, bool? Fail);

public static class PaymentEndpoints
{
    public static void AddPayments(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        services.AddScoped<PaymentVerifier>();
        services.AddSingleton<PaymentProviders>();
        // The mock is for development only. A real provider (telebirr's
        // merchant gateway, Chapa…) is registered here once its credentials
        // are configured.
        if (env.IsDevelopment() || config.GetValue("Payments:Mock:Enabled", false))
        {
            services.AddSingleton<MockTelebirrProvider>();
            services.AddSingleton<IPaymentProvider>(sp => sp.GetRequiredService<MockTelebirrProvider>());
        }
    }

    /// Whether the mock telebirr is registered (see [AddPayments]).
    public static bool MockEnabled(IEndpointRouteBuilder app) =>
        app.ServiceProvider.GetService<MockTelebirrProvider>() is not null;

    public static void MapPayments(this IEndpointRouteBuilder app, IHostEnvironment env)
    {
        // Providers call this; there is no user. The provider's signature and
        // a direct query to the provider decide what is real.
        app.MapPost("/api/v1/payments/webhooks/{provider}", async (
            string provider, HttpRequest req, PaymentProviders providers, PaymentVerifier verifier,
            CancellationToken ct) =>
        {
            var p = providers.Get(provider);
            if (p is null) return Results.NotFound();
            using var reader = new StreamReader(req.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (body.Length > 64_000) return Results.StatusCode(413);
            var result = await verifier.HandleCallbackAsync(p, body, req.Headers, ct);
            // Providers retry on non-2xx; only a bad signature is refused.
            return result.Outcome == VerifyOutcome.BadSignature
                ? Results.Unauthorized()
                : Results.Ok(new { outcome = result.Outcome.ToString().ToLowerInvariant() });
        }).AllowAnonymous().WithTags("Payments");

        // Only where the mock telebirr runs: Development, or a test deployment
        // that turned on Payments:Mock:Enabled. Never with real payments only.
        if (!MockEnabled(app)) return;

        // Act as a passenger paying a seat through the mock
        // telebirr. Goes through the same signed callback and verifier as a
        // real payment. Amount, recipient and reference can be overridden to
        // try the failure cases.
        app.MapPost("/api/v1/dev/payments/simulate", async (
            SimulatePaymentRequest req, ClaimsPrincipal user, AbroDbContext db, MockTelebirrProvider mock,
            PaymentVerifier verifier, CancellationToken ct) =>
        {
            var me = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
            var trip = await db.DriverTrips.AsNoTracking().Include(t => t.Seats)
                .FirstOrDefaultAsync(t => t.Id == req.TripId && t.DriverId == me, ct);
            var seat = trip?.Seats.FirstOrDefault(s => s.Number == req.Seat);
            if (seat is null) return ApiError.Result(404, "not_found", "Seat not found.");
            var account = await db.Users.Where(u => u.Id == me).Select(u => u.PayTelebirr).FirstAsync(ct);

            var (body, signature) = mock.Simulate(
                req.OrderRef ?? PaymentVerifier.OrderRef(trip!.Id, seat.Number),
                req.Amount ?? seat.Fare,
                req.Recipient ?? account ?? "",
                "2519••••1234",
                req.ProviderRef,
                succeeded: req.Fail != true);
            var headers = new HeaderDictionary { ["X-Mock-Signature"] = signature };
            var result = await verifier.HandleCallbackAsync(mock, body, headers, ct);
            return Results.Ok(new
            {
                Outcome = result.Outcome.ToString().ToLowerInvariant(), result.TransactionId, result.Reason,
            });
        }).RequireAuthorization().WithTags("Dev");
    }
}
