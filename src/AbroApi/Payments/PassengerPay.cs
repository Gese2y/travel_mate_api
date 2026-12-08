using System.Security.Claims;
using System.Text.RegularExpressions;
using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Driver;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Payments;

/// Passengers paying a taxi seat: they scan the seat's QR code (or type its
/// reference, e.g. "TM-E7906F-3"), see who they're paying and how much, and
/// pay through the payment provider. The money is only counted once the
/// provider's callback passes the verifier, exactly as for a QR the driver
/// shows; nothing here marks a seat paid.
public static partial class PassengerPay
{
    public static void MapPassengerPay(this IEndpointRouteBuilder app, IHostEnvironment env)
    {
        var g = app.MapGroup("/api/v1/pay").WithTags("Pay").RequireAuthorization();
        var test = PaymentEndpoints.MockEnabled(app);

        g.MapGet("/{reference}", async (
            string reference, AbroDbContext db, PaymentProviders providers, CancellationToken ct) =>
        {
            var (seat, error) = await FindAsync(db, reference, ct);
            // A gateway that collects for TravelMate (Chapa) needs nothing from the driver.
            var anyDriver = test || providers.Default is { PaysDriverDirectly: false };
            return error ?? Results.Ok(await DtoAsync(db, seat!, anyDriver, providers.Default?.Name, ct));
        });

        g.MapPost("/{reference}", async (
            string reference, ClaimsPrincipal user, AbroDbContext db, PaymentProviders providers,
            CancellationToken ct) =>
        {
            var (seat, error) = await FindAsync(db, reference, ct);
            if (error is not null) return error;
            if (SeatStatus.Settled(seat!.Seat.Status))
                return ApiError.Result(409, "seat_paid", "This seat is already paid.");
            var provider = providers.Default;
            if (provider is null)
                return ApiError.Result(503, "payments_unavailable", "Digital payments aren't set up yet.");
            var account = provider.PaysDriverDirectly
                ? await PayeeAsync(db, seat.Trip.DriverId, provider is MockTelebirrProvider, ct)
                : "";
            if (provider.PaysDriverDirectly && string.IsNullOrWhiteSpace(account))
                return ApiError.Result(409, "no_account", "This driver can't take telebirr payments yet.");
            try
            {
                var me = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
                var payer = await db.Users.Where(u => u.Id == me)
                    .Select(u => new { u.FirstName, u.Phone }).FirstOrDefaultAsync(ct);
                return Results.Ok(await provider.CreateChargeAsync(new ChargeSpec(
                    seat.Reference, seat.Seat.Fare, PaymentAccounts.Normalise(account),
                    $"{seat.Trip.From} → {seat.Trip.To}, seat {seat.Seat.Number}",
                    payer?.FirstName, payer?.Phone), ct));
            }
            catch (PaymentProviderException e)
            {
                return ApiError.Result(502, "provider_error", e.Message);
            }
        });

        if (!PaymentEndpoints.MockEnabled(app)) return;

        // Where the mock telebirr runs (Development, or a test deployment with
        // Payments:Mock:Enabled): pay as this passenger. The payment goes
        // through the same signed callback and verifier as a real one.
        app.MapPost("/api/v1/dev/pay/{reference}", async (
            string reference, ClaimsPrincipal user, AbroDbContext db, MockTelebirrProvider mock,
            PaymentVerifier verifier, CancellationToken ct) =>
        {
            var (seat, error) = await FindAsync(db, reference, ct);
            if (error is not null) return error;
            var me = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
            var phone = await db.Users.Where(u => u.Id == me).Select(u => u.Phone).FirstOrDefaultAsync(ct);
            var account = await PayeeAsync(db, seat!.Trip.DriverId, test: true, ct);
            var (body, signature) = mock.Simulate(
                seat!.Reference, seat.Seat.Fare, account ?? "", Mask(phone), null, succeeded: true);
            var headers = new HeaderDictionary { ["X-Mock-Signature"] = signature };
            var result = await verifier.HandleCallbackAsync(mock, body, headers, ct);
            return Results.Ok(new { Outcome = result.Outcome.ToString().ToLowerInvariant(), result.Reason });
        }).RequireAuthorization().WithTags("Dev");
    }

    private record Found(DriverTrip Trip, DriverSeat Seat, string Reference);

    /// The running trip and seat a reference names. The reference carries
    /// the first six hex digits of the trip id, so two running trips could
    /// share it; that is refused rather than guessed.
    private static async Task<(Found?, IResult?)> FindAsync(AbroDbContext db, string reference, CancellationToken ct)
    {
        var m = Reference().Match(reference.Trim().ToUpperInvariant());
        if (!m.Success)
            return (null, ApiError.Validation("reference", "That isn't a TravelMate seat code."));
        var prefix = m.Groups[1].Value.ToLowerInvariant();
        var number = int.Parse(m.Groups[2].Value);
        var trips = await db.DriverTrips.Include(t => t.Seats)
            .Where(t => t.Status == "active" && t.Mode != "individual" && t.Id.ToString().StartsWith(prefix))
            .Take(2).ToListAsync(ct);
        if (trips.Count > 1)
            return (null, ApiError.Result(409, "ambiguous", "Ask the driver to show the seat's own QR code."));
        var trip = trips.FirstOrDefault();
        var seat = trip?.Seats.FirstOrDefault(s => s.Number == number);
        if (trip is null || seat is null)
            return (null, ApiError.Result(404, "not_found", "No running trip has that seat."));
        return (new Found(trip, seat, PaymentVerifier.OrderRef(trip.Id, number)), null);
    }

    /// The driver's telebirr account. With test payments on (the mock
    /// telebirr), a driver who hasn't set one yet gets their sign-in phone,
    /// so seats can be paid before Pay details are filled in.
    internal static async Task<string?> PayeeAsync(AbroDbContext db, Guid driverId, bool test, CancellationToken ct)
    {
        var driver = await db.Users.FirstAsync(u => u.Id == driverId, ct);
        if (test && string.IsNullOrWhiteSpace(driver.PayTelebirr) && !string.IsNullOrWhiteSpace(driver.Phone))
        {
            driver.PayTelebirr = PaymentAccounts.Normalise(driver.Phone);
            await db.SaveChangesAsync(ct);
        }
        return driver.PayTelebirr;
    }

    private static async Task<object> DtoAsync(
        AbroDbContext db, Found f, bool anyDriver, string? provider, CancellationToken ct)
    {
        var driver = await db.Users.Where(u => u.Id == f.Trip.DriverId)
            .Select(u => new { u.FirstName, u.PayTelebirr }).FirstAsync(ct);
        var plate = f.Trip.VehicleId is { } v
            ? await db.Vehicles.Where(x => x.Id == v).Select(x => x.Plate).FirstOrDefaultAsync(ct)
            : null;
        return new
        {
            f.Reference, f.Trip.From, f.Trip.To, Seat = f.Seat.Number, f.Seat.Fare, f.Seat.Status,
            Paid = SeatStatus.Settled(f.Seat.Status),
            // No name yet (profile unfinished): the app says "Your driver".
            DriverName = driver.FirstName is { Length: > 0 } n ? n : null, Plate = plate,
            CanPay = provider is not null && (anyDriver || !string.IsNullOrWhiteSpace(driver.PayTelebirr)),
            // How the passenger pays: "chapa" (hosted checkout) or "mock_telebirr".
            Provider = provider,
        };
    }

    /// "2519••••1234": enough to recognise, not enough to call.
    private static string Mask(string? phone)
    {
        var d = PaymentAccounts.Normalise(phone);
        return d.Length >= 8 ? $"{d[..4]}••••{d[^4..]}" : "passenger";
    }

    [GeneratedRegex(@"(?:^|[^A-Z0-9])TM-([0-9A-F]{6})-(\d{1,3})$")]
    private static partial Regex Reference();
}
