using System.Security.Claims;
using AbroApi.Common;
using AbroApi.Data;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Driver;

public record StartDriverTripRequest(
    string? From, string? To, int Seats, int FarePerSeat, string? Mode, Guid? VehicleId);

/// Either `status` (pending | paid | unverified) or the older `paid` flag.
/// Cash marks a seat paid; telebirr/bank without a provider receipt marks it
/// unverified.
public record SeatPaymentRequest(bool? Paid, string? Method, string? Status);
public record SeatFareRequest(int Fare, string? Label);
public record AddPassengerRequest(int? Fare, string? Label);
/// `remove`: unpaid seats taken out of the vehicle (and the trip).
/// `add`: numbers for new seats, continuing from the trip's highest number,
/// placed wherever `order` puts them.
public record SeatLayoutRequest(string? Layout, List<int> Order, List<int>? Remove, List<int>? Add);

/// Driver tools: log taxi runs for walk-in passengers, track each seat's
/// payment, vehicles, payments and earnings. Only users with role "driver".
public static partial class DriverEndpoints
{
    public const int MaxSeats = 60;
    public const int MaxFare = 100_000;

    private static readonly HashSet<string> Methods = ["cash", "telebirr", "bank"];

    public static void MapDriver(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/driver").WithTags("Driver").RequireAuthorization()
            .AddEndpointFilter(async (ctx, next) =>
            {
                var http = ctx.HttpContext;
                var db = http.RequestServices.GetRequiredService<AbroDbContext>();
                var role = await db.Users.Where(u => u.Id == UserId(http.User))
                    .Select(u => u.Role).FirstOrDefaultAsync(http.RequestAborted);
                return role == "driver"
                    ? await next(ctx)
                    : ApiError.Result(403, "not_a_driver", "Turn on driver mode in your profile first.");
            });

        MapTrips(g);
        MapSeats(g);
        MapLayout(g);
        MapVehicles(g);
        MapMoney(g);
    }

    private static void MapTrips(RouteGroupBuilder g)
    {
        g.MapGet("/trips", async (
            string? status, int? take, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var q = db.DriverTrips.AsNoTracking().Include(t => t.Seats).Where(t => t.DriverId == me);
            if (status is "active" or "completed") q = q.Where(t => t.Status == status);
            var trips = await q.OrderByDescending(t => t.CreatedAt)
                .Take(Math.Clamp(take ?? 30, 1, 100)).ToListAsync(ct);
            var plates = await Plates(db, trips, ct);
            return Results.Ok(trips.Select(t => Dto(t, plates, withSeats: false)));
        });

        g.MapPost("/trips", async (
            StartDriverTripRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var from = (req.From ?? "").Trim();
            var to = (req.To ?? "").Trim();
            var mode = req.Mode ?? "minibus";
            if (from.Length == 0) return ApiError.Validation("from", "Where does the trip start?");
            if (to.Length == 0) return ApiError.Validation("to", "Where does the trip end?");
            if (from.Length > 80 || to.Length > 80) return ApiError.Validation("to", "Place names are too long.");
            if (mode is not ("minibus" or "individual"))
                return ApiError.Validation("mode", "Mode must be minibus or individual.");
            var seats = mode == "individual" ? 1 : req.Seats;
            if (seats is < 1 or > MaxSeats)
                return ApiError.Validation("seats", $"Seats must be between 1 and {MaxSeats}.");
            if (req.FarePerSeat is < 1 or > MaxFare)
                return ApiError.Validation("farePerSeat",
                    mode == "individual" ? "Enter the trip fare in birr." : "Enter the fare per seat in birr.");
            if (req.VehicleId is { } vid &&
                !await db.Vehicles.AnyAsync(v => v.Id == vid && v.DriverId == me && v.ArchivedAt == null, ct))
                return ApiError.Validation("vehicleId", "Pick one of your vehicles.");

            var trip = new DriverTrip
            {
                DriverId = me, From = from, To = to, Mode = mode, FarePerSeat = req.FarePerSeat,
                VehicleId = req.VehicleId,
            };
            for (var n = 1; n <= seats; n++) trip.Seats.Add(new DriverSeat { Number = n, Fare = req.FarePerSeat });
            db.DriverTrips.Add(trip);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/driver/trips/{trip.Id}",
                Dto(trip, await Plates(db, [trip], ct), withSeats: true));
        });

        g.MapGet("/trips/{id:guid}", async (Guid id, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
            await Find(db, id, UserId(p), ct) is { } trip
                ? Results.Ok(Dto(trip, await Plates(db, [trip], ct), withSeats: true))
                : ApiError.Result(404, "not_found", "Trip not found."));

        g.MapPost("/trips/{id:guid}/complete", async (
            Guid id, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var trip = await Find(db, id, UserId(p), ct);
            if (trip is null) return ApiError.Result(404, "not_found", "Trip not found.");
            if (trip.Status == "active")
            {
                trip.Status = "completed";
                trip.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(Dto(trip, await Plates(db, [trip], ct), withSeats: true));
        });

        g.MapDelete("/trips/{id:guid}", async (Guid id, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var trip = await Find(db, id, UserId(p), ct);
            if (trip is null) return ApiError.Result(404, "not_found", "Trip not found.");
            // Verified payments are money on record; keep the trip.
            if (trip.Seats.Any(s => s.PaymentId != null))
                return ApiError.Result(409, "has_payments", "This trip has verified payments, so it can't be deleted.");
            db.DriverTrips.Remove(trip);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static void MapSeats(RouteGroupBuilder g)
    {
        g.MapPut("/trips/{id:guid}/seats/{number:int}", async (
            Guid id, int number, SeatPaymentRequest req, ClaimsPrincipal p, AbroDbContext db,
            CancellationToken ct) =>
        {
            var me = UserId(p);
            var (trip, seat, error) = await ActiveSeat(db, id, number, me, ct);
            if (error is not null) return error;
            var method = req.Method ?? "cash";
            if (!Methods.Contains(method))
                return ApiError.Validation("method", "Method must be cash, telebirr or bank.");
            var wanted = req.Status ?? (req.Paid == true
                ? method == "cash" ? SeatStatus.Paid : SeatStatus.Unverified
                : SeatStatus.Pending);
            if (wanted is not (SeatStatus.Pending or SeatStatus.Paid or SeatStatus.Unverified))
                return ApiError.Validation("status", "Status must be pending, paid or unverified.");
            // Only cash can be marked paid by hand; digital needs the provider.
            if (wanted == SeatStatus.Paid && method != "cash") wanted = SeatStatus.Unverified;
            if (seat!.PaymentId is not null)
                return ApiError.Result(409, "verified_payment",
                    "This seat was paid through telebirr and verified, so it can't be changed.");

            var before = seat.Status;
            seat.Status = wanted;
            seat.PaidAt = wanted == SeatStatus.Pending ? null : seat.PaidAt ?? DateTime.UtcNow;
            seat.Method = wanted == SeatStatus.Pending ? null : method;
            db.PaymentEvents.Add(new PaymentEvent
            {
                DriverId = me, TripId = id, SeatNumber = number, Actor = $"driver:{me}",
                Kind = wanted switch
                {
                    SeatStatus.Paid => "seat_paid",
                    SeatStatus.Unverified => "seat_unverified",
                    _ => "seat_cleared",
                },
                Detail = $"{before} → {wanted} ({seat.Method ?? "none"})",
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(trip!, await Plates(db, [trip!], ct), withSeats: true));
        });

        g.MapPut("/trips/{id:guid}/seats/{number:int}/fare", async (
            Guid id, int number, SeatFareRequest req, ClaimsPrincipal p, AbroDbContext db,
            CancellationToken ct) =>
        {
            var (trip, seat, error) = await ActiveSeat(db, id, number, UserId(p), ct);
            if (error is not null) return error;
            if (req.Fare is < 1 or > MaxFare) return ApiError.Validation("fare", "Enter the fare in birr.");
            if (SeatStatus.Settled(seat!.Status))
                return ApiError.Result(409, "seat_paid", "This seat is already paid.");
            var label = req.Label?.Trim();
            if (label?.Length > 60) return ApiError.Validation("label", "Keep the note under 60 characters.");
            seat.Fare = req.Fare;
            seat.Label = string.IsNullOrEmpty(label) ? null : label;
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(trip!, await Plates(db, [trip!], ct), withSeats: true));
        });

        g.MapPost("/trips/{id:guid}/passengers", async (
            Guid id, AddPassengerRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var trip = await Find(db, id, UserId(p), ct);
            if (trip is null) return ApiError.Result(404, "not_found", "Trip not found.");
            if (trip.Status != "active") return ApiError.Result(409, "trip_completed", "This trip is finished.");
            if (trip.Mode == "individual")
                return ApiError.Result(409, "individual_trip", "An individual trip has one fare for the whole group.");
            if (trip.Seats.Count >= MaxSeats)
                return ApiError.Result(409, "trip_full", $"A trip can have up to {MaxSeats} passengers.");
            var fare = req.Fare ?? trip.FarePerSeat;
            if (fare is < 1 or > MaxFare) return ApiError.Validation("fare", "Enter the fare in birr.");
            var label = req.Label?.Trim();
            var number = trip.Seats.Max(s => s.Number) + 1;
            trip.Seats.Add(new DriverSeat
            {
                TripId = trip.Id, Number = number, Fare = fare,
                Label = string.IsNullOrEmpty(label) ? null : label[..Math.Min(label.Length, 60)],
            });
            // A new passenger takes the next spot at the back.
            if (trip.SeatOrder is not null) trip.SeatOrder = [.. trip.SeatOrder, number];
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(trip, await Plates(db, [trip], ct), withSeats: true));
        });
    }

    /// The seat map's shape and where each seat sits in it, as the driver
    /// arranged them: the seat number in each spot (0 for an empty spot).
    /// Seats keep their numbers, fares and payments. Seats in `remove` are
    /// taken out of the trip, only while nobody has paid for them; seats in
    /// `add` join it at the trip's fare.
    private static void MapLayout(RouteGroupBuilder g)
    {
        g.MapPut("/trips/{id:guid}/layout", async (
            Guid id, SeatLayoutRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var trip = await Find(db, id, me, ct);
            if (trip is null) return ApiError.Result(404, "not_found", "Trip not found.");
            if (trip.Status != "active") return ApiError.Result(409, "trip_completed", "This trip is finished.");
            if (trip.Mode == "individual")
                return ApiError.Result(409, "individual_trip", "An individual trip has one fare for the whole group.");
            if (req.Layout is not null && !LayoutCode().IsMatch(req.Layout))
                return ApiError.Validation("layout", "Pick 0 to 5 seats beside the driver and rows of 1 to 6 seats.");
            var remove = (req.Remove ?? []).Distinct().ToList();
            var gone = trip.Seats.Where(s => remove.Contains(s.Number)).ToList();
            if (gone.Count != remove.Count) return ApiError.Result(404, "not_found", "Seat not found.");
            if (gone.FirstOrDefault(s => s.Status != SeatStatus.Pending || s.PaymentId != null) is { } paid)
                return ApiError.Result(409, "seat_paid", $"Seat {paid.Number} is paid, so it can't be taken out.");
            // New numbers continue from the highest seat number, counted before
            // this request's removals, so a seat taken out now isn't reused.
            var add = req.Add ?? [];
            var top = trip.Seats.Max(s => s.Number);
            if (!add.SequenceEqual(Enumerable.Range(top + 1, add.Count)))
                return ApiError.Result(409, "seats_changed", "The trip's seats changed. Open it again and retry.");
            if (gone.Count >= trip.Seats.Count + add.Count)
                return ApiError.Result(409, "last_seat", "A trip needs at least one seat.");
            if (trip.Seats.Count - gone.Count + add.Count > MaxSeats)
                return ApiError.Result(409, "trip_full", $"A trip can have up to {MaxSeats} passengers.");
            var numbers = trip.Seats.Except(gone).Select(s => s.Number).Concat(add).Order().ToList();
            var placed = req.Order?.Where(n => n != 0).Order().ToList();
            if (placed is null || req.Order!.Count > 4 * MaxSeats || !placed.SequenceEqual(numbers))
                return ApiError.Validation("order", "Place every seat on the trip once.");
            foreach (var s in gone)
            {
                trip.Seats.Remove(s);
                db.PaymentEvents.Add(new PaymentEvent
                {
                    DriverId = me, TripId = id, SeatNumber = s.Number, Actor = $"driver:{me}",
                    Kind = "seat_removed", Detail = $"ETB {s.Fare} seat taken out",
                });
            }
            foreach (var n in add)
            {
                trip.Seats.Add(new DriverSeat { TripId = trip.Id, Number = n, Fare = trip.FarePerSeat });
                db.PaymentEvents.Add(new PaymentEvent
                {
                    DriverId = me, TripId = id, SeatNumber = n, Actor = $"driver:{me}",
                    Kind = "seat_added", Detail = $"ETB {trip.FarePerSeat} seat added",
                });
            }
            trip.SeatLayout = req.Layout;
            trip.SeatOrder = req.Layout is null && req.Order.SequenceEqual(numbers) ? null : [.. req.Order];
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(trip, await Plates(db, [trip], ct), withSeats: true));
        });
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[0-5]x?\|[1-6](,[1-6]){0,19}$")]
    private static partial System.Text.RegularExpressions.Regex LayoutCode();

    private static async Task<(DriverTrip?, DriverSeat?, IResult?)> ActiveSeat(
        AbroDbContext db, Guid id, int number, Guid me, CancellationToken ct)
    {
        var trip = await Find(db, id, me, ct);
        var seat = trip?.Seats.FirstOrDefault(s => s.Number == number);
        if (trip is null || seat is null) return (null, null, ApiError.Result(404, "not_found", "Seat not found."));
        if (trip.Status != "active")
            return (trip, seat, ApiError.Result(409, "trip_completed", "This trip is finished."));
        return (trip, seat, null);
    }

    private static Task<DriverTrip?> Find(AbroDbContext db, Guid id, Guid driver, CancellationToken ct) =>
        db.DriverTrips.Include(t => t.Seats).FirstOrDefaultAsync(t => t.Id == id && t.DriverId == driver, ct);

    private static async Task<Dictionary<Guid, string>> Plates(
        AbroDbContext db, IEnumerable<DriverTrip> trips, CancellationToken ct)
    {
        var ids = trips.Where(t => t.VehicleId != null).Select(t => t.VehicleId!.Value).Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.Vehicles.Where(v => ids.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Plate, ct);
    }

    private static object Dto(DriverTrip t, Dictionary<Guid, string> plates, bool withSeats)
    {
        var settled = t.Seats.Where(s => SeatStatus.Settled(s.Status)).ToList();
        return new
        {
            t.Id, t.From, t.To, t.Mode, t.FarePerSeat, t.Status, t.CreatedAt, t.CompletedAt, t.VehicleId,
            t.SeatLayout, t.SeatOrder,
            VehiclePlate = t.VehicleId is { } v ? plates.GetValueOrDefault(v) : null,
            SeatCount = t.Seats.Count,
            PaidCount = settled.Count,
            UnverifiedCount = settled.Count(s => s.Status == SeatStatus.Unverified),
            Total = t.Seats.Sum(s => s.Fare),
            Collected = settled.Sum(s => s.Fare),
            Verified = t.Seats.Where(s => s.PaymentId != null).Sum(s => s.Fare),
            Owed = t.Seats.Where(s => !SeatStatus.Settled(s.Status)).Sum(s => s.Fare),
            Seats = withSeats
                ? t.Seats.OrderBy(s => s.Number).Select(s => new
                {
                    s.Number, s.Fare, s.Label, s.Status, Paid = SeatStatus.Settled(s.Status), s.PaidAt, s.Method,
                    s.PaymentId, Verified = s.PaymentId != null,
                })
                : null,
        };
    }

    private static Guid UserId(ClaimsPrincipal p) =>
        Guid.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub")!);
}
