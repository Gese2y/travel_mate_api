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
        // Real providers first: with no Payments:Default, the first one
        // registered takes new charges.
        if (ChapaProvider.Configured(config))
        {
            services.AddHttpClient<ChapaProvider>(http => ChapaProvider.Configure(http, config));
            services.AddTransient<IPaymentProvider>(sp => sp.GetRequiredService<ChapaProvider>());
        }
        // The mock is for development and test deployments only.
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

        // Where a hosted checkout (Chapa) reports back once the passenger
        // has paid. Nothing in the request is trusted: the verifier asks the
        // provider about the transaction.
        app.MapMethods("/api/v1/payments/return/{provider}", ["GET", "POST"], async (
            string provider, HttpRequest req, PaymentProviders providers, PaymentVerifier verifier,
            CancellationToken ct) =>
        {
            var p = providers.Get(provider);
            if (p is null || p.PaysDriverDirectly) return Results.NotFound();
            var txRef = req.Query["trx_ref"].FirstOrDefault() ?? req.Query["tx_ref"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(txRef)) return Results.BadRequest();
            var result = await verifier.ConfirmAsync(p, txRef, ct);
            return Results.Ok(new { outcome = result.Outcome.ToString().ToLowerInvariant() });
        }).AllowAnonymous().WithTags("Payments");

        // The page the checkout sends the passenger's browser to afterwards.
        app.MapGet("/api/v1/payments/done", () => Results.Content("""
            <!doctype html><html><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>TravelMate</title></head>
            <body style="margin:0;font-family:system-ui,sans-serif;background:#080D1C;color:#F1F5F9;
              display:flex;min-height:100vh;align-items:center;justify-content:center;text-align:center">
            <div style="padding:24px"><h1 style="font-size:24px">Payment sent</h1>
            <p style="color:#9AA7C0">Go back to TravelMate. Your seat shows paid in a few seconds.</p></div>
            </body></html>
            """, "text/html")).AllowAnonymous().ExcludeFromDescription();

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
            var account = await PassengerPay.PayeeAsync(db, me, test: true, ct);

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
