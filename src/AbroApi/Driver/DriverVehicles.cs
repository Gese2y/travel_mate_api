using System.Security.Claims;
using AbroApi.Common;
using AbroApi.Data;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Driver;

public record VehicleRequest(string? Plate, string? Kind, int Seats);

public static partial class DriverEndpoints
{
    private static void MapVehicles(RouteGroupBuilder g)
    {
        g.MapGet("/vehicles", async (ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            return Results.Ok(await db.Vehicles.AsNoTracking()
                .Where(v => v.DriverId == me && v.ArchivedAt == null)
                .OrderBy(v => v.CreatedAt).Select(v => new { v.Id, v.Plate, v.Kind, v.Seats })
                .ToListAsync(ct));
        });

        g.MapPost("/vehicles", async (VehicleRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            if (Validate(req) is { } error) return error;
            if (await db.Vehicles.CountAsync(v => v.DriverId == me && v.ArchivedAt == null, ct) >= 10)
                return ApiError.Result(409, "too_many", "You can keep up to 10 vehicles.");
            var plate = Plate(req.Plate);
            if (await db.Vehicles.AnyAsync(v => v.DriverId == me && v.ArchivedAt == null && v.Plate == plate, ct))
                return ApiError.Validation("plate", "You already added this plate.");
            var v = new Vehicle { DriverId = me, Plate = plate, Kind = req.Kind!, Seats = req.Seats };
            db.Vehicles.Add(v);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { v.Id, v.Plate, v.Kind, v.Seats });
        });

        g.MapPut("/vehicles/{id:guid}", async (
            Guid id, VehicleRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var v = await db.Vehicles.FirstOrDefaultAsync(x => x.Id == id && x.DriverId == UserId(p) && x.ArchivedAt == null, ct);
            if (v is null) return ApiError.Result(404, "not_found", "Vehicle not found.");
            if (Validate(req) is { } error) return error;
            v.Plate = Plate(req.Plate);
            v.Kind = req.Kind!;
            v.Seats = req.Seats;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { v.Id, v.Plate, v.Kind, v.Seats });
        });

        g.MapDelete("/vehicles/{id:guid}", async (Guid id, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var v = await db.Vehicles.FirstOrDefaultAsync(x => x.Id == id && x.DriverId == UserId(p), ct);
            if (v is null) return ApiError.Result(404, "not_found", "Vehicle not found.");
            // Old trips still show its plate.
            v.ArchivedAt ??= DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    private static string Plate(string? plate) =>
        string.Join(' ', (plate ?? "").Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static IResult? Validate(VehicleRequest req)
    {
        var plate = Plate(req.Plate);
        if (plate.Length is < 3 or > 20) return ApiError.Validation("plate", "Enter the plate number, e.g. AA 3-12345.");
        if (req.Kind is not ("minibus" or "taxi")) return ApiError.Validation("kind", "Kind must be minibus or taxi.");
        if (req.Seats is < 1 or > MaxSeats)
            return ApiError.Validation("seats", $"Passenger seats must be between 1 and {MaxSeats}.");
        return null;
    }
}
