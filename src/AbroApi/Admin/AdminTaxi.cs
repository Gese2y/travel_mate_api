using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Payments;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Admin;

public record AdminAssignRequest(Guid TripId, int Seat);

/// Taxi payments on the admin site: drivers, their vehicles and takings,
/// every provider payment, and the queue of payments to match by hand.
public static partial class AdminEndpoints
{
    private static void MapTaxi(RouteGroupBuilder g)
    {
        g.MapGet("/taxi/stats", async (AbroDbContext db, CancellationToken ct) =>
        {
            var today = DateTime.UtcNow.Add(Addis).Date.Add(-Addis);
            var seats = await db.DriverSeats.Where(s => s.PaidAt >= today &&
                    (s.Status == SeatStatus.Paid || s.Status == SeatStatus.Unverified))
                .Select(s => new { s.Fare, s.Method, Verified = s.PaymentId != null, s.Status }).ToListAsync(ct);
            return Results.Ok(new
            {
                Drivers = await db.Users.CountAsync(u => u.Role == "driver", ct),
                ActiveTrips = await db.DriverTrips.CountAsync(t => t.Status == "active", ct),
                TripsToday = await db.DriverTrips.CountAsync(t => t.CreatedAt >= today, ct),
                CollectedToday = seats.Sum(s => s.Fare),
                CashToday = seats.Where(s => s.Method == "cash").Sum(s => s.Fare),
                DigitalToday = seats.Where(s => s.Verified).Sum(s => s.Fare),
                UnverifiedToday = seats.Where(s => s.Status == SeatStatus.Unverified).Sum(s => s.Fare),
                Unmatched = await db.PaymentTransactions.CountAsync(x => x.Status == PaymentStatus.Unmatched, ct),
            });
        });

        g.MapGet("/taxi/drivers", async (string? q, AbroDbContext db, CancellationToken ct) =>
        {
            var since = DateTime.UtcNow.AddDays(-30);
            var drivers = db.Users.AsNoTracking().Where(u => u.Role == "driver");
            var text = (q ?? "").Trim().Replace("%", "").Replace("_", "");
            if (text.Length > 0)
                drivers = drivers.Where(u => EF.Functions.ILike(u.FirstName + " " + u.LastName, $"%{text}%") ||
                                             u.Phone.Contains(text));
            var rows = await drivers.OrderByDescending(u => u.CreatedAt).Take(200)
                .Select(u => new
                {
                    u.Id, Name = (u.FirstName + " " + u.LastName).Trim(), u.Phone, u.IdStatus, u.SuspendedAt,
                    u.PayTelebirr, u.PayBankName, u.CreatedAt,
                    Vehicles = db.Vehicles.Where(v => v.DriverId == u.Id && v.ArchivedAt == null)
                        .Select(v => v.Plate).ToList(),
                    Trips30d = db.DriverTrips.Count(t => t.DriverId == u.Id && t.CreatedAt >= since),
                    ActiveTrips = db.DriverTrips.Count(t => t.DriverId == u.Id && t.Status == "active"),
                    Collected30d = db.DriverTrips.Where(t => t.DriverId == u.Id && t.CreatedAt >= since)
                        .SelectMany(t => t.Seats)
                        .Where(s => s.Status == SeatStatus.Paid || s.Status == SeatStatus.Unverified)
                        .Sum(s => (int?)s.Fare) ?? 0,
                    Digital30d = db.DriverTrips.Where(t => t.DriverId == u.Id && t.CreatedAt >= since)
                        .SelectMany(t => t.Seats).Where(s => s.PaymentId != null).Sum(s => (int?)s.Fare) ?? 0,
                    Unmatched = db.PaymentTransactions.Count(x => x.DriverId == u.Id && x.Status == PaymentStatus.Unmatched),
                })
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        g.MapGet("/taxi/payments", async (
            string? status, int? page, int? pageSize, AbroDbContext db, CancellationToken ct) =>
        {
            var size = Math.Clamp(pageSize ?? 25, 5, 100);
            var p = Math.Max(page ?? 1, 1);
            var q = db.PaymentTransactions.AsNoTracking();
            if (status is { Length: > 0 }) q = q.Where(x => x.Status == status);
            var total = await q.CountAsync(ct);
            var items = await q.OrderByDescending(x => x.ReceivedAt).Skip((p - 1) * size).Take(size)
                .Select(x => new
                {
                    x.Id, x.Provider, x.ProviderRef, x.OrderRef, x.Amount, x.Recipient, x.Payer, x.Status,
                    x.Reason, x.PaidAt, x.ReceivedAt, x.MatchedAt, x.MatchedBy, x.DriverId, x.TripId, x.SeatNumber,
                    Driver = db.Users.Where(u => u.Id == x.DriverId)
                        .Select(u => (u.FirstName + " " + u.LastName).Trim()).FirstOrDefault(),
                })
                .ToListAsync(ct);
            return Results.Ok(new { total, page = p, pageSize = size, items });
        });

        // The audit trail for one payment.
        g.MapGet("/taxi/payments/{id:guid}/events", async (Guid id, AbroDbContext db, CancellationToken ct) =>
            Results.Ok(await db.PaymentEvents.AsNoTracking().Where(e => e.TransactionId == id)
                .OrderBy(e => e.Id).Select(e => new { e.Kind, e.Actor, e.Detail, e.At, e.SeatNumber })
                .ToListAsync(ct)));

        // The driver's running and recent trips, to pick a seat when matching.
        g.MapGet("/taxi/drivers/{id:guid}/trips", async (Guid id, AbroDbContext db, CancellationToken ct) =>
            Results.Ok(await db.DriverTrips.AsNoTracking().Where(t => t.DriverId == id)
                .OrderByDescending(t => t.CreatedAt).Take(20)
                .Select(t => new
                {
                    t.Id, t.From, t.To, t.Status, t.CreatedAt,
                    Seats = t.Seats.OrderBy(s => s.Number).Select(s => new { s.Number, s.Fare, s.Status }).ToList(),
                })
                .ToListAsync(ct)));

        g.MapPost("/taxi/payments/{id:guid}/assign", async (
            Guid id, AdminAssignRequest req, AbroDbContext db, PaymentVerifier verifier, CancellationToken ct) =>
        {
            var driver = await db.PaymentTransactions.Where(x => x.Id == id).Select(x => x.DriverId).FirstOrDefaultAsync(ct);
            if (driver is null)
                return ApiError.Result(409, "cannot_assign",
                    "This payment didn't go to a driver's account, so it can't be matched to a seat.");
            var problem = await verifier.AssignAsync(id, req.TripId, req.Seat, driver.Value, "admin", ct);
            return problem is null ? Results.NoContent() : ApiError.Result(409, "cannot_assign", problem);
        });
    }
}
