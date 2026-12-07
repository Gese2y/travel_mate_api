using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Notifications;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Admin;

public record SuspendRequest(string? Reason);
public record CancelRequest(string? Reason);
public record MessageRequest(string Title, string Body, string? Audience);
public record AdminLogin(string? Email, string? Password);
public record PasswordChange(string? CurrentPassword, string? NewPassword);

/// Everything the admin site (travel_mate_admin) needs beyond ID review:
/// dashboard stats, user management, ride/trip moderation, broadcasts and
/// runtime system settings. Every route needs the X-Admin-Key header.
public static partial class AdminEndpoints
{
    // Addis Ababa is UTC+3 all year.
    private static readonly TimeSpan Addis = TimeSpan.FromHours(3);
    private static readonly DateTime StartedAt = DateTime.UtcNow;

    public static bool IsAdmin(HttpContext http, IConfiguration cfg)
    {
        var key = cfg["Admin:Key"];
        if (string.IsNullOrWhiteSpace(key)) return false;
        var sent = http.Request.Headers["X-Admin-Key"].ToString();
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(sent)),
            SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static string Clean(string? s, int max)
    {
        var t = (s ?? "").Trim();
        return t.Length > max ? t[..max] : t;
    }

    private static void Log(AbroDbContext db, string action, string type, Guid? id, string summary) =>
        db.AdminActions.Add(new AdminAction { Action = action, TargetType = type, TargetId = id, Summary = summary });

    private static object AdminView(AdminUser a) => new
    {
        a.Id, a.Email, a.Name, a.Role, a.SessionEpoch, a.PasswordUpdatedAt, a.LastLoginAt,
        Disabled = a.DisabledAt is not null,
    };

    private static string NameOf(User u) =>
        $"{u.FirstName} {u.LastName}".Trim() is { Length: > 0 } n ? n : u.Phone;

    public static void MapAdmin(this IEndpointRouteBuilder app)
    {
        // Public: what the app needs from the admin settings. Stays reachable in
        // maintenance mode so the app can show the message and support contact.
        app.MapGet("/api/v1/app/config", async (SystemSettings settings, CancellationToken ct) =>
        {
            var s = await settings.GetAsync(ct);
            return Results.Ok(new
            {
                s.MaintenanceMode,
                MaintenanceMessage = s.MaintenanceMode ? s.MaintenanceMessage : null,
                s.SignupsOpen, s.RequireIdVerification, s.MaxSeatsPerRide, s.MaxTripCapacity,
                Support = new { Phone = s.SupportPhone, Email = s.SupportEmail },
            });
        }).WithTags("App").AllowAnonymous();

        var g = app.MapGroup("/admin/api").AllowAnonymous().ExcludeFromDescription()
            .AddEndpointFilter(async (ctx, next) =>
                IsAdmin(ctx.HttpContext, ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>())
                    ? await next(ctx)
                    : Results.Unauthorized());

        MapStats(g);
        MapUsers(g);
        MapRides(g);
        MapTrips(g);
        MapSystem(g);
        MapTaxi(g);
    }

    // ---- dashboard ----------------------------------------------------------

    private static void MapStats(RouteGroupBuilder g)
    {
        g.MapGet("/stats", async (AbroDbContext db, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            // 30 days of daily counts (the dashboard charts the last 14 and the growth curve all 30).
            var since = now.AddDays(-29).Add(Addis).Date.Add(-Addis);

            var users = await db.Users.CountAsync(ct);
            var newUsers7d = await db.Users.CountAsync(u => u.CreatedAt >= now.AddDays(-7), ct);
            var verified = await db.Users.CountAsync(u => u.IdStatus == "approved", ct);
            var suspended = await db.Users.CountAsync(u => u.SuspendedAt != null, ct);
            var pendingIds = await db.IdVerifications.CountAsync(v => v.Status == "pending", ct);
            var upcomingRides = await db.Rides.CountAsync(r => r.Status == "active" && r.DepartureAt > now, ct);
            var rides = await db.Rides.CountAsync(ct);
            var upcomingTrips = await db.Trips.CountAsync(t => t.Status == "active" && t.LeavesAt > now, ct);
            var trips = await db.Trips.CountAsync(ct);
            var seatsBooked = await db.SeatRequests
                .Where(q => q.Status == RequestStatus.Accepted).SumAsync(q => (int?)q.Seats, ct) ?? 0;
            var tripJoins = await db.TripRequests.CountAsync(q => q.Status == RequestStatus.Accepted, ct);
            var pendingRequests =
                await db.SeatRequests.CountAsync(q => q.Status == RequestStatus.Pending, ct) +
                await db.TripRequests.CountAsync(q => q.Status == RequestStatus.Pending, ct);

            var signups = await db.Users.Where(u => u.CreatedAt >= since).Select(u => u.CreatedAt).ToListAsync(ct);
            var rideDates = await db.Rides.Where(r => r.CreatedAt >= since).Select(r => r.CreatedAt).ToListAsync(ct);
            var tripDates = await db.Trips.Where(t => t.CreatedAt >= since).Select(t => t.CreatedAt).ToListAsync(ct);
            string Day(DateTime utc) => utc.Add(Addis).ToString("yyyy-MM-dd");
            var days = Enumerable.Range(0, 30).Select(i =>
            {
                var key = Day(since.AddDays(i));
                return new
                {
                    Date = key,
                    Signups = signups.Count(d => Day(d) == key),
                    Rides = rideDates.Count(d => Day(d) == key),
                    Trips = tripDates.Count(d => Day(d) == key),
                };
            });

            var destinations = await db.Trips.Where(t => t.Status == "active")
                .GroupBy(t => t.Destination)
                .Select(x => new { Destination = x.Key, Count = x.Count() })
                .OrderByDescending(x => x.Count).Take(6).ToListAsync(ct);

            var idStatus = await db.Users.GroupBy(u => u.IdStatus)
                .Select(x => new { Status = x.Key, Count = x.Count() }).ToListAsync(ct);

            // How full upcoming rides and trips are.
            var upcomingRideRows = await db.Rides
                .Where(r => r.Status == "active" && r.DepartureAt > now)
                .Select(r => new
                {
                    r.SeatsTotal,
                    Taken = r.Requests.Where(q => q.Status == RequestStatus.Accepted).Sum(q => q.Seats),
                }).ToListAsync(ct);
            var upcomingTripRows = await db.Trips
                .Where(t => t.Status == "active" && t.LeavesAt > now)
                .Select(t => new
                {
                    t.Capacity,
                    Going = 1 + t.Requests.Count(q => q.Status == RequestStatus.Accepted),
                }).ToListAsync(ct);

            // Which weekdays people travel on (Addis time), all active rides and trips.
            var rideDays = await db.Rides.Where(r => r.Status == "active").Select(r => r.DepartureAt).ToListAsync(ct);
            var tripDays = await db.Trips.Where(t => t.Status == "active").Select(t => t.LeavesAt).ToListAsync(ct);
            var weekdays = Enumerable.Range(0, 7).Select(d => new
            {
                Day = ((DayOfWeek)((d + 1) % 7)).ToString()[..3], // Mon..Sun
                Rides = rideDays.Count(x => (int)x.Add(Addis).DayOfWeek == (d + 1) % 7),
                Trips = tripDays.Count(x => (int)x.Add(Addis).DayOfWeek == (d + 1) % 7),
            });

            var recentUsers = await db.Users.AsNoTracking().OrderByDescending(u => u.CreatedAt).Take(6)
                .Select(u => new
                {
                    u.Id, Name = (u.FirstName + " " + u.LastName).Trim(), u.Phone, u.IdStatus, u.CreatedAt,
                }).ToListAsync(ct);

            return Results.Ok(new
            {
                Users = users, NewUsers7d = newUsers7d, Verified = verified, Suspended = suspended,
                PendingVerifications = pendingIds, UpcomingRides = upcomingRides, Rides = rides,
                UpcomingTrips = upcomingTrips, Trips = trips, SeatsBooked = seatsBooked,
                TripJoins = tripJoins, PendingRequests = pendingRequests,
                Days = days, Destinations = destinations, RecentUsers = recentUsers,
                IdStatus = idStatus, Weekdays = weekdays,
                Capacity = new
                {
                    SeatsOffered = upcomingRideRows.Sum(r => r.SeatsTotal),
                    SeatsTaken = upcomingRideRows.Sum(r => r.Taken),
                    TripSpots = upcomingTripRows.Sum(t => t.Capacity),
                    TripGoing = upcomingTripRows.Sum(t => t.Going),
                },
            });
        });

        g.MapGet("/activity", async (int? take, AbroDbContext db, CancellationToken ct) =>
            Results.Ok(await db.AdminActions.AsNoTracking().OrderByDescending(a => a.At)
                .Take(Math.Clamp(take ?? 50, 1, 200)).ToListAsync(ct)));
    }

    // ---- users --------------------------------------------------------------

    private static void MapUsers(RouteGroupBuilder g)
    {
        g.MapGet("/users", async (
            string? q, string? filter, int? page, int? pageSize, AbroDbContext db, CancellationToken ct) =>
        {
            var size = Math.Clamp(pageSize ?? 20, 5, 100);
            var p = Math.Max(page ?? 1, 1);
            var users = db.Users.AsNoTracking();

            var text = (q ?? "").Trim().Replace("%", "").Replace("_", "");
            if (text.Length > 0)
                users = users.Where(u =>
                    EF.Functions.ILike(u.FirstName + " " + u.LastName, $"%{text}%") ||
                    u.Phone.Contains(text) || EF.Functions.ILike(u.Area, $"%{text}%"));

            users = filter switch
            {
                "verified" => users.Where(u => u.IdStatus == "approved"),
                "pending" => users.Where(u => u.IdStatus == "pending"),
                "unverified" => users.Where(u => u.IdStatus == "none" || u.IdStatus == "rejected"),
                "suspended" => users.Where(u => u.SuspendedAt != null),
                "incomplete" => users.Where(u => u.FirstName == ""),
                _ => users,
            };

            var total = await users.CountAsync(ct);
            var items = await users.OrderByDescending(u => u.CreatedAt)
                .Skip((p - 1) * size).Take(size)
                .Select(u => new
                {
                    u.Id, Name = (u.FirstName + " " + u.LastName).Trim(), u.Phone, u.Area,
                    u.IdStatus, u.Rating, u.CreatedAt, u.SuspendedAt,
                    HasPhoto = db.UserImages.Any(i => i.UserId == u.Id),
                    RidesOffered = db.Rides.Count(r => r.DriverId == u.Id),
                    TripsOrganised = db.Trips.Count(t => t.OrganiserId == u.Id),
                }).ToListAsync(ct);
            return Results.Ok(new { Items = items, Total = total, Page = p, PageSize = size });
        });

        g.MapGet("/users/{id:guid}", async (Guid id, AbroDbContext db, CancellationToken ct) =>
        {
            var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (u is null) return ApiError.Result(404, "not_found", "User not found.");

            var rides = await db.Rides.AsNoTracking().Where(r => r.DriverId == id)
                .OrderByDescending(r => r.DepartureAt).Take(10)
                .Select(r => new
                {
                    r.Id, r.Car, r.DepartureAt, r.Status, r.SeatsTotal,
                    From = r.Stops.OrderBy(s => s.Order).Select(s => s.Name).FirstOrDefault(),
                    To = r.Stops.OrderByDescending(s => s.Order).Select(s => s.Name).FirstOrDefault(),
                }).ToListAsync(ct);
            var trips = await db.Trips.AsNoTracking().Where(t => t.OrganiserId == id)
                .OrderByDescending(t => t.LeavesAt).Take(10)
                .Select(t => new { t.Id, t.Title, t.Destination, t.LeavesAt, t.Status }).ToListAsync(ct);
            var verifications = await db.IdVerifications.AsNoTracking().Where(v => v.UserId == id)
                .OrderByDescending(v => v.SubmittedAt)
                .Select(v => new { v.Id, v.DocType, v.Status, v.Reason, v.SubmittedAt, v.ReviewedAt })
                .ToListAsync(ct);

            return Results.Ok(new
            {
                u.Id, Name = $"{u.FirstName} {u.LastName}".Trim(), u.FirstName, u.LastName, u.Phone,
                u.Area, u.Interests, u.Rating, u.IdStatus, u.CreatedAt, u.SuspendedAt, u.SuspendedReason,
                u.LocationUpdatedAt,
                HasPhoto = await db.UserImages.AnyAsync(i => i.UserId == id, ct),
                Devices = await db.Devices.CountAsync(d => d.UserId == id, ct),
                SeatRequests = await db.SeatRequests.CountAsync(q => q.UserId == id, ct),
                TripRequests = await db.TripRequests.CountAsync(q => q.UserId == id, ct),
                Rides = rides, Trips = trips, Verifications = verifications,
            });
        });

        g.MapGet("/users/{id:guid}/photo", async (Guid id, HttpContext http, AbroDbContext db, CancellationToken ct) =>
        {
            var img = await db.UserImages.AsNoTracking().FirstOrDefaultAsync(i => i.UserId == id, ct);
            if (img is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=300";
            return Results.Bytes(img.Data, img.ContentType);
        });

        g.MapPost("/users/{id:guid}/suspend", async (
            Guid id, SuspendRequest body, AbroDbContext db, CancellationToken ct) =>
        {
            var u = await db.Users.FindAsync([id], ct);
            if (u is null) return ApiError.Result(404, "not_found", "User not found.");
            var reason = Clean(body.Reason, 300);
            if (reason.Length == 0) return ApiError.Validation("reason", "Say why the account is suspended.");

            u.SuspendedAt = DateTime.UtcNow;
            u.SuspendedReason = reason;
            // Sign them out everywhere: refresh fails, and access tokens are
            // rejected by the suspension check in Program.cs.
            await db.RefreshTokens.Where(t => t.UserId == id && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTime.UtcNow), ct);
            Log(db, "user_suspended", "user", id, $"Suspended {NameOf(u)}: {reason}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { u.Id, u.SuspendedAt });
        });

        g.MapPost("/users/{id:guid}/restore", async (Guid id, AbroDbContext db, CancellationToken ct) =>
        {
            var u = await db.Users.FindAsync([id], ct);
            if (u is null) return ApiError.Result(404, "not_found", "User not found.");
            u.SuspendedAt = null;
            u.SuspendedReason = null;
            Log(db, "user_restored", "user", id, $"Restored {NameOf(u)}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { u.Id });
        });

        g.MapPost("/users/{id:guid}/reset-verification", async (
            Guid id, AbroDbContext db, INotifier notifier, CancellationToken ct) =>
        {
            var u = await db.Users.FindAsync([id], ct);
            if (u is null) return ApiError.Result(404, "not_found", "User not found.");
            if (u.IdStatus == "none") return ApiError.Result(409, "conflict", "This user has no verification to reset.");
            // Close any open submission so the queue does not show a stale entry.
            await db.IdVerifications.Where(v => v.UserId == id && v.Status == "pending")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(v => v.Status, "rejected")
                    .SetProperty(v => v.Reason, "Reset by an admin.")
                    .SetProperty(v => v.ReviewedAt, DateTime.UtcNow), ct);
            u.IdStatus = "none";
            Log(db, "id_reset", "user", id, $"Reset ID verification for {NameOf(u)}");
            await db.SaveChangesAsync(ct);
            await notifier.SendAsync(id, "id_reset", "Please verify your ID again",
                "Your ID verification was reset. Submit your documents again to offer rides and organise trips.",
                "/onboarding/verify", ct);
            return Results.Ok(new { u.Id, u.IdStatus });
        });

        g.MapPost("/users/{id:guid}/message", async (
            Guid id, MessageRequest body, AbroDbContext db, INotifier notifier, CancellationToken ct) =>
        {
            var u = await db.Users.FindAsync([id], ct);
            if (u is null) return ApiError.Result(404, "not_found", "User not found.");
            var title = Clean(body.Title, 80);
            var text = Clean(body.Body, 500);
            if (title.Length == 0 || text.Length == 0) return ApiError.Validation("body", "Add a title and a message.");
            Log(db, "user_messaged", "user", id, $"Messaged {NameOf(u)}: {title}");
            await db.SaveChangesAsync(ct);
            await notifier.SendAsync(id, "admin_message", title, text, "/notifications", ct);
            return Results.Ok(new { Sent = 1 });
        });
    }

    // ---- rides & trips ------------------------------------------------------

    private static void MapRides(RouteGroupBuilder g)
    {
        g.MapGet("/rides", async (
            string? status, string? q, int? page, int? pageSize, AbroDbContext db, CancellationToken ct) =>
        {
            var size = Math.Clamp(pageSize ?? 20, 5, 100);
            var p = Math.Max(page ?? 1, 1);
            var now = DateTime.UtcNow;
            var rides = db.Rides.AsNoTracking();
            rides = status switch
            {
                "upcoming" => rides.Where(r => r.Status == "active" && r.DepartureAt > now),
                "past" => rides.Where(r => r.Status == "active" && r.DepartureAt <= now),
                "cancelled" => rides.Where(r => r.Status == "cancelled"),
                _ => rides,
            };
            var text = (q ?? "").Trim().Replace("%", "").Replace("_", "");
            if (text.Length > 0)
                rides = rides.Where(r =>
                    EF.Functions.ILike(r.Driver.FirstName + " " + r.Driver.LastName, $"%{text}%") ||
                    EF.Functions.ILike(r.Car, $"%{text}%") ||
                    r.Stops.Any(s => EF.Functions.ILike(s.Name, $"%{text}%")));

            var total = await rides.CountAsync(ct);
            var items = await (status == "upcoming"
                    ? rides.OrderBy(r => r.DepartureAt)
                    : rides.OrderByDescending(r => r.DepartureAt))
                .Skip((p - 1) * size).Take(size)
                .Select(r => new
                {
                    r.Id, r.Car, r.DepartureAt, r.Status, r.SeatsTotal, r.CreatedAt,
                    Driver = new { r.Driver.Id, Name = (r.Driver.FirstName + " " + r.Driver.LastName).Trim(), r.Driver.Phone },
                    From = r.Stops.OrderBy(s => s.Order).Select(s => s.Name).FirstOrDefault(),
                    To = r.Stops.OrderByDescending(s => s.Order).Select(s => s.Name).FirstOrDefault(),
                    Stops = r.Stops.Count,
                    TotalCost = r.CostItems.Sum(c => c.Amount),
                    SeatsTaken = r.Requests.Where(x => x.Status == RequestStatus.Accepted).Sum(x => x.Seats),
                    PendingRequests = r.Requests.Count(x => x.Status == RequestStatus.Pending),
                }).ToListAsync(ct);
            return Results.Ok(new { Items = items, Total = total, Page = p, PageSize = size });
        });

        g.MapPost("/rides/{id:guid}/cancel", async (
            Guid id, CancelRequest body, AbroDbContext db, INotifier notifier, CancellationToken ct) =>
        {
            var ride = await db.Rides.Include(r => r.Driver).Include(r => r.Stops).Include(r => r.Requests)
                .AsSplitQuery().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (ride is null) return ApiError.Result(404, "not_found", "Ride not found.");
            if (ride.Status == "cancelled") return ApiError.Result(409, "conflict", "Already cancelled.");
            var reason = Clean(body.Reason, 300);
            if (reason.Length == 0) return ApiError.Validation("reason", "Say why the ride is cancelled.");

            ride.Status = "cancelled";
            var drop = ride.Stops.OrderBy(s => s.Order).LastOrDefault()?.Name ?? "the destination";
            Log(db, "ride_cancelled", "ride", id, $"Cancelled {NameOf(ride.Driver)}'s ride to {drop}: {reason}");
            await db.SaveChangesAsync(ct);

            var riders = ride.Requests
                .Where(r => r.Status is RequestStatus.Pending or RequestStatus.Accepted)
                .Select(r => r.UserId).Distinct().ToList();
            await notifier.SendManyAsync(riders, "ride_cancelled", "Ride cancelled",
                $"The ride to {drop} was cancelled by TravelMate. {reason}", "/my-trips", ct);
            await notifier.SendAsync(ride.DriverId, "ride_cancelled", "Your ride was cancelled",
                $"TravelMate cancelled your ride to {drop}. {reason}", "/my-trips", ct);
            return Results.Ok(new { ride.Id, Notified = riders.Count + 1 });
        });
    }

    private static void MapTrips(RouteGroupBuilder g)
    {
        g.MapGet("/trips", async (
            string? status, string? q, int? page, int? pageSize, AbroDbContext db, CancellationToken ct) =>
        {
            var size = Math.Clamp(pageSize ?? 20, 5, 100);
            var p = Math.Max(page ?? 1, 1);
            var now = DateTime.UtcNow;
            var trips = db.Trips.AsNoTracking();
            trips = status switch
            {
                "upcoming" => trips.Where(t => t.Status == "active" && t.LeavesAt > now),
                "past" => trips.Where(t => t.Status == "active" && t.LeavesAt <= now),
                "cancelled" => trips.Where(t => t.Status == "cancelled"),
                _ => trips,
            };
            var text = (q ?? "").Trim().Replace("%", "").Replace("_", "");
            if (text.Length > 0)
                trips = trips.Where(t =>
                    EF.Functions.ILike(t.Title, $"%{text}%") || EF.Functions.ILike(t.Destination, $"%{text}%") ||
                    EF.Functions.ILike(t.Organiser.FirstName + " " + t.Organiser.LastName, $"%{text}%"));

            var total = await trips.CountAsync(ct);
            var items = await (status == "upcoming"
                    ? trips.OrderBy(t => t.LeavesAt)
                    : trips.OrderByDescending(t => t.LeavesAt))
                .Skip((p - 1) * size).Take(size)
                .Select(t => new
                {
                    t.Id, t.Title, t.Kind, t.Destination, t.MeetingPoint, t.LeavesAt, t.BackAt,
                    t.PricePerPerson, t.Capacity, t.Status, t.JoinPolicy, t.CreatedAt,
                    Organiser = new { t.Organiser.Id, Name = (t.Organiser.FirstName + " " + t.Organiser.LastName).Trim(), t.Organiser.Phone },
                    Going = 1 + t.Requests.Count(x => x.Status == RequestStatus.Accepted),
                    PendingRequests = t.Requests.Count(x => x.Status == RequestStatus.Pending),
                }).ToListAsync(ct);
            return Results.Ok(new { Items = items, Total = total, Page = p, PageSize = size });
        });

        g.MapPost("/trips/{id:guid}/cancel", async (
            Guid id, CancelRequest body, AbroDbContext db, INotifier notifier, CancellationToken ct) =>
        {
            var t = await db.Trips.Include(x => x.Organiser).Include(x => x.Requests)
                .FirstOrDefaultAsync(x => x.Id == id, ct);
            if (t is null) return ApiError.Result(404, "not_found", "Trip not found.");
            if (t.Status == "cancelled") return ApiError.Result(409, "conflict", "Already cancelled.");
            var reason = Clean(body.Reason, 300);
            if (reason.Length == 0) return ApiError.Validation("reason", "Say why the trip is cancelled.");

            t.Status = "cancelled";
            Log(db, "trip_cancelled", "trip", id, $"Cancelled “{t.Title}” by {NameOf(t.Organiser)}: {reason}");
            await db.SaveChangesAsync(ct);

            var people = t.Requests
                .Where(r => r.Status is RequestStatus.Pending or RequestStatus.Accepted)
                .Select(r => r.UserId).Distinct().ToList();
            await notifier.SendManyAsync(people, "trip_cancelled", "Trip cancelled",
                $"“{t.Title}” was cancelled by TravelMate. {reason}", "/explore", ct);
            await notifier.SendAsync(t.OrganiserId, "trip_cancelled", "Your trip was cancelled",
                $"TravelMate cancelled “{t.Title}”. {reason}", "/my-trips", ct);
            return Results.Ok(new { t.Id, Notified = people.Count + 1 });
        });
    }

    // ---- system -------------------------------------------------------------

    private static List<string> Describe(SystemSettingsValues a, SystemSettingsValues b)
    {
        var c = new List<string>();
        void Flag(bool x, bool y, string on, string off) { if (x != y) c.Add(y ? on : off); }
        void Value<T>(T x, T y, string label) { if (!Equals(x, y)) c.Add($"{label} {x} to {y}"); }
        Flag(a.MaintenanceMode, b.MaintenanceMode, "maintenance mode on", "maintenance mode off");
        Flag(a.SignupsOpen, b.SignupsOpen, "signups opened", "signups closed");
        Flag(a.RequireIdVerification, b.RequireIdVerification, "ID verification required", "ID verification optional");
        if (a.MaintenanceMessage != b.MaintenanceMessage) c.Add("maintenance message updated");
        Value(a.NearbyRideRadiusKm, b.NearbyRideRadiusKm, "nearby radius (km)");
        Value(a.MaxSeatsPerRide, b.MaxSeatsPerRide, "max seats per ride");
        Value(a.MaxTripCapacity, b.MaxTripCapacity, "max trip size");
        if (a.SupportPhone != b.SupportPhone || a.SupportEmail != b.SupportEmail) c.Add("support contact updated");
        Flag(a.NotifyNearbyRides, b.NotifyNearbyRides, "nearby-ride alerts on", "nearby-ride alerts off");
        Flag(a.NotifySeatRequests, b.NotifySeatRequests, "seat request alerts on", "seat request alerts off");
        Flag(a.NotifyTripRequests, b.NotifyTripRequests, "trip request alerts on", "trip request alerts off");
        Flag(a.NotifyRequestDecisions, b.NotifyRequestDecisions, "request decision alerts on", "request decision alerts off");
        Value(a.DailyBroadcastLimit, b.DailyBroadcastLimit, "daily broadcast limit");
        return c;
    }

    private static void MapSystem(RouteGroupBuilder g)
    {
        g.MapGet("/system", async (
            AbroDbContext db, SystemSettings settings, PushSender push,
            IWebHostEnvironment env, CancellationToken ct) =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var dbOk = await db.Database.CanConnectAsync(ct);
            var latency = sw.ElapsedMilliseconds;
            var migrations = dbOk ? (await db.Database.GetAppliedMigrationsAsync(ct)).ToList() : [];
            var pending = dbOk ? (await db.Database.GetPendingMigrationsAsync(ct)).ToList() : [];

            return Results.Ok(new
            {
                Settings = await settings.GetAsync(ct),
                Health = new
                {
                    Database = dbOk, DatabaseLatencyMs = latency, PushEnabled = push.Enabled,
                    Environment = env.EnvironmentName, StartedAt,
                    Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0",
                    Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                    LastMigration = migrations.LastOrDefault(), PendingMigrations = pending.Count,
                },
                Counts = new
                {
                    Users = await db.Users.CountAsync(ct),
                    Devices = await db.Devices.CountAsync(ct),
                    Notifications = await db.Notifications.CountAsync(ct),
                    ActiveSessions = await db.RefreshTokens.CountAsync(
                        t => t.RevokedAt == null && t.ExpiresAt > DateTime.UtcNow, ct),
                },
            });
        });

        g.MapGet("/settings", async (SystemSettings settings, CancellationToken ct) =>
            Results.Ok(await settings.GetAsync(ct)));

        // Partial update: send only the fields that change.
        g.MapPut("/system/settings", async (
            SettingsPatch body, SystemSettings settings, AbroDbContext db, CancellationToken ct) =>
        {
            var before = await settings.GetAsync(ct);
            var (next, error) = await settings.SaveAsync(body, ct);
            if (next is null) return ApiError.Validation("settings", error!);

            var changes = Describe(before, next);
            if (changes.Count > 0)
            {
                Log(db, "settings_changed", "system", null, string.Join(", ", changes));
                await db.SaveChangesAsync(ct);
            }
            return Results.Ok(next);
        });

        // ---- admin site sign-in (the site passes the admin id from its signed cookie) ----
        g.MapPost("/auth/login", async (AdminLogin body, AbroDbContext db, CancellationToken ct) =>
        {
            var email = AdminAccounts.NormaliseEmail(body.Email);
            var admin = await db.AdminUsers.FirstOrDefaultAsync(a => a.Email == email, ct);
            if (!AdminAccounts.Verify(body.Password ?? "", admin?.PasswordHash) || admin is null)
                return ApiError.Result(400, "invalid_credentials", "Wrong email or password.");
            if (admin.DisabledAt is not null)
                return ApiError.Result(403, "admin_disabled", "This admin account is disabled.");

            admin.LastLoginAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(AdminView(admin));
        });

        g.MapGet("/admins/{id:guid}", async (Guid id, AbroDbContext db, CancellationToken ct) =>
            await db.AdminUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) is { } admin
                ? Results.Ok(AdminView(admin))
                : ApiError.Result(404, "not_found", "Admin not found."));

        g.MapPut("/admins/{id:guid}/password", async (
            Guid id, PasswordChange body, AbroDbContext db, CancellationToken ct) =>
        {
            var admin = await db.AdminUsers.FindAsync([id], ct);
            if (admin is null) return ApiError.Result(404, "not_found", "Admin not found.");
            if (!AdminAccounts.Verify(body.CurrentPassword ?? "", admin.PasswordHash))
                return ApiError.Validation("currentPassword", "Your current password is wrong.");
            var pw = body.NewPassword ?? "";
            if (AdminAccounts.PasswordProblem(pw) is { } problem) return ApiError.Validation("newPassword", problem);

            admin.PasswordHash = AdminAccounts.Hash(pw);
            admin.PasswordUpdatedAt = DateTime.UtcNow;
            admin.SessionEpoch++;
            Log(db, "password_changed", "system", null, $"{admin.Email} changed their password; other sessions signed out");
            await db.SaveChangesAsync(ct);
            return Results.Ok(AdminView(admin));
        });

        g.MapPost("/admins/{id:guid}/sign-out-all", async (Guid id, AbroDbContext db, CancellationToken ct) =>
        {
            var admin = await db.AdminUsers.FindAsync([id], ct);
            if (admin is null) return ApiError.Result(404, "not_found", "Admin not found.");
            admin.SessionEpoch++;
            Log(db, "sessions_revoked", "system", null, $"Signed out every session of {admin.Email}");
            await db.SaveChangesAsync(ct);
            return Results.Ok(AdminView(admin));
        });

        g.MapPost("/broadcast", async (
            MessageRequest body, AbroDbContext db, INotifier notifier, SystemSettings settings,
            CancellationToken ct) =>
        {
            var title = Clean(body.Title, 80);
            var text = Clean(body.Body, 500);
            if (title.Length == 0 || text.Length == 0) return ApiError.Validation("body", "Add a title and a message.");

            var limit = (await settings.GetAsync(ct)).DailyBroadcastLimit;
            if (limit > 0)
            {
                var today = DateTime.UtcNow.Add(Addis).Date.Add(-Addis);
                var sentToday = await db.AdminActions.CountAsync(a => a.Action == "broadcast" && a.At >= today, ct);
                if (sentToday >= limit)
                    return ApiError.Result(429, "broadcast_limit",
                        $"The daily limit of {limit} broadcasts is reached. Change it in Settings if needed.");
            }

            var users = db.Users.Where(u => u.SuspendedAt == null);
            users = body.Audience switch
            {
                "verified" => users.Where(u => u.IdStatus == "approved"),
                "unverified" => users.Where(u => u.IdStatus != "approved"),
                "drivers" => users.Where(u => db.Rides.Any(r => r.DriverId == u.Id)),
                _ => users,
            };
            var ids = await users.Select(u => u.Id).ToListAsync(ct);
            Log(db, "broadcast", "system", null, $"Broadcast to {ids.Count} ({body.Audience ?? "all"}): {title}");
            await db.SaveChangesAsync(ct);
            await notifier.SendManyAsync(ids, "admin_broadcast", title, text, "/notifications", ct);
            return Results.Ok(new { Sent = ids.Count });
        });
    }
}
