using System.Security.Claims;
using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Payments;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Driver;

public record AssignPaymentRequest(Guid TripId, int Seat);

/// Earnings, reports, payment requests and the driver's payment history.
public static partial class DriverEndpoints
{
    // Addis Ababa is UTC+3 all year.
    private static readonly TimeSpan Addis = TimeSpan.FromHours(3);

    private record SettledSeat(int Fare, string Status, string? Method, bool Verified, DateTime PaidAt, Guid TripId);

    private static IQueryable<SettledSeat> Settled(AbroDbContext db, Guid me, DateTime since) =>
        db.DriverSeats
            .Join(db.DriverTrips, s => s.TripId, t => t.Id, (s, t) => new { s, t.DriverId })
            .Where(x => x.DriverId == me && x.s.PaidAt >= since &&
                        (x.s.Status == SeatStatus.Paid || x.s.Status == SeatStatus.Unverified))
            .Select(x => new SettledSeat(x.s.Fare, x.s.Status, x.s.Method, x.s.PaymentId != null, x.s.PaidAt!.Value, x.s.TripId));

    private static void MapMoney(RouteGroupBuilder g)
    {
        g.MapGet("/summary", async (ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var now = DateTime.UtcNow.Add(Addis);
            var today = now.Date.Add(-Addis);
            var week = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7)).Add(-Addis); // Monday
            var seats = await Settled(db, me, week < today ? week : today).ToListAsync(ct);
            var todays = seats.Where(s => s.PaidAt >= today).ToList();
            var active = db.DriverTrips.Where(t => t.DriverId == me && t.Status == "active");
            var unpaid = await active.SelectMany(t => t.Seats)
                .Where(s => s.Status == SeatStatus.Pending || s.Status == SeatStatus.Failed)
                .Select(s => s.Fare).ToListAsync(ct);

            return Results.Ok(new
            {
                CollectedToday = todays.Sum(s => s.Fare),
                CollectedThisWeek = seats.Sum(s => s.Fare),
                CashToday = todays.Where(s => s.Method == "cash").Sum(s => s.Fare),
                DigitalToday = todays.Where(s => s.Verified).Sum(s => s.Fare),
                UnverifiedToday = todays.Where(s => s.Status == SeatStatus.Unverified).Sum(s => s.Fare),
                PassengersToday = todays.Count,
                TripsToday = await db.DriverTrips.CountAsync(t => t.DriverId == me && t.CreatedAt >= today, ct),
                CompletedToday = await db.DriverTrips.CountAsync(
                    t => t.DriverId == me && t.Status == "completed" && t.CompletedAt >= today, ct),
                UnpaidSeats = unpaid.Count,
                Owed = unpaid.Sum(),
                UnmatchedPayments = await db.PaymentTransactions.CountAsync(
                    x => x.DriverId == me && x.Status == PaymentStatus.Unmatched, ct),
            });
        });

        // Daily (last `count` days) or monthly (last `count` months) totals,
        // newest first, in Addis time.
        g.MapGet("/reports", async (string? period, int? count, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var monthly = period == "month";
            var n = Math.Clamp(count ?? (monthly ? 6 : 14), 1, monthly ? 24 : 90);
            var local = DateTime.UtcNow.Add(Addis).Date;
            var firstLocal = monthly ? new DateTime(local.Year, local.Month, 1).AddMonths(-(n - 1)) : local.AddDays(-(n - 1));
            var since = DateTime.SpecifyKind(firstLocal.Add(-Addis), DateTimeKind.Utc);

            var seats = await Settled(db, me, since).ToListAsync(ct);
            var trips = await db.DriverTrips.Where(t => t.DriverId == me && t.CreatedAt >= since)
                .Select(t => t.CreatedAt).ToListAsync(ct);
            DateTime Bucket(DateTime utc)
            {
                var d = utc.Add(Addis).Date;
                return monthly ? new DateTime(d.Year, d.Month, 1) : d;
            }

            var rows = Enumerable.Range(0, n)
                .Select(i => monthly ? firstLocal.AddMonths(i) : firstLocal.AddDays(i))
                .Reverse()
                .Select(start =>
                {
                    var s = seats.Where(x => Bucket(x.PaidAt) == start).ToList();
                    return new
                    {
                        Start = start.ToString("yyyy-MM-dd"),
                        Total = s.Sum(x => x.Fare),
                        Cash = s.Where(x => x.Method == "cash").Sum(x => x.Fare),
                        Digital = s.Where(x => x.Verified).Sum(x => x.Fare),
                        Unverified = s.Where(x => x.Status == SeatStatus.Unverified).Sum(x => x.Fare),
                        Passengers = s.Count,
                        Trips = trips.Count(t => Bucket(t) == start),
                    };
                });
            return Results.Ok(new { Period = monthly ? "month" : "day", Rows = rows });
        });

        g.MapGet("/payments", async (string? status, int? take, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var q = db.PaymentTransactions.AsNoTracking().Where(x => x.DriverId == me);
            if (status is PaymentStatus.Matched or PaymentStatus.Unmatched or PaymentStatus.Failed)
                q = q.Where(x => x.Status == status);
            var rows = await q.OrderByDescending(x => x.ReceivedAt).Take(Math.Clamp(take ?? 50, 1, 200))
                .Select(x => new
                {
                    x.Id, x.Provider, x.ProviderRef, x.OrderRef, x.Amount, x.Payer, x.Status, x.Reason,
                    x.PaidAt, x.ReceivedAt, x.MatchedAt, x.MatchedBy, x.TripId, x.SeatNumber,
                    Route = db.DriverTrips.Where(t => t.Id == x.TripId).Select(t => t.From + " → " + t.To).FirstOrDefault(),
                })
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        g.MapPost("/payments/{id:guid}/assign", async (
            Guid id, AssignPaymentRequest req, ClaimsPrincipal p, PaymentVerifier verifier, CancellationToken ct) =>
        {
            var me = UserId(p);
            var problem = await verifier.AssignAsync(id, req.TripId, req.Seat, me, $"driver:{me}", ct);
            return problem is null ? Results.NoContent() : ApiError.Result(409, "cannot_assign", problem);
        });

        // A payment request for one seat from the configured provider. The
        // order reference in it is how the provider's callback names the seat.
        g.MapPost("/trips/{id:guid}/seats/{number:int}/charge", async (
            Guid id, int number, ClaimsPrincipal p, AbroDbContext db, PaymentProviders providers,
            CancellationToken ct) =>
        {
            var me = UserId(p);
            var (trip, seat, error) = await ActiveSeat(db, id, number, me, ct);
            if (error is not null) return error;
            if (seat!.Status == SeatStatus.Paid) return ApiError.Result(409, "seat_paid", "This seat is already paid.");
            var provider = providers.Default;
            if (provider is null)
                return ApiError.Result(503, "payments_unavailable", "Digital payments aren't set up yet.");
            var account = provider.PaysDriverDirectly
                ? await PassengerPay.PayeeAsync(db, me, provider is MockTelebirrProvider, ct)
                : "";
            if (provider.PaysDriverDirectly && string.IsNullOrWhiteSpace(account))
                return ApiError.Result(409, "no_account", "Add your telebirr number in Payment details first.");
            try
            {
                return Results.Ok(await provider.CreateChargeAsync(new ChargeSpec(
                    PaymentVerifier.OrderRef(trip!.Id, number), seat.Fare, PaymentAccounts.Normalise(account),
                    $"{trip.From} → {trip.To}, seat {number}"), ct));
            }
            catch (PaymentProviderException e)
            {
                return ApiError.Result(502, "provider_error", e.Message);
            }
        });
    }
}
