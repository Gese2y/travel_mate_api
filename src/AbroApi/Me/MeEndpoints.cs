using System.Security.Claims;
using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Trips;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Me;

public record LocationRequest(double Lat, double Lng);

public record UpdateProfileRequest(
    string FirstName, string LastName, string? Area, List<string>? Interests, string? Role);

public record RoleRequest(string Role);

public record DriverDetailsRequest(
    string? PayTelebirr, string? PayBankName, string? PayBankAccount, string? PayAccountName,
    string? VehiclePlate);

public static class MeEndpoints
{
    private const int MaxPhotoBytes = 5 * 1024 * 1024;

    public static void MapMe(this IEndpointRouteBuilder app)
    {
        // Profile photos load through Image.network (no auth header) and carry
        // nothing sensitive: ids are unguessable GUIDs.
        app.MapGet("/api/v1/users/{id:guid}/photo", async (
            Guid id, HttpContext http, AbroDbContext db, CancellationToken ct) =>
        {
            var img = await db.UserImages.AsNoTracking().FirstOrDefaultAsync(i => i.UserId == id, ct);
            if (img is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.Bytes(img.Data, img.ContentType);
        }).WithTags("Me").AllowAnonymous();

        var g = app.MapGroup("/api/v1/me").WithTags("Me").RequireAuthorization();

        g.MapGet("/", async (ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var user = await db.Users.FindAsync([UserId(p)], ct);
            return user is null ? ApiError.Result(404, "not_found", "User not found.") : Results.Ok(Dto(user));
        });

        // The app shares where the user is so we can tell them about new rides
        // nearby. Rounded to 3 decimals (~100 m); only the latest is kept.
        g.MapPut("/location", async (
            LocationRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            if (req.Lat is < -90 or > 90 || req.Lng is < -180 or > 180)
                return ApiError.Validation("lat", "Invalid coordinates.");
            var user = await db.Users.FindAsync([UserId(p)], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");
            user.LastLocation = AbroApi.Rides.RideMapper.Pt(
                Math.Round(req.Lat, 3), Math.Round(req.Lng, 3));
            user.LocationUpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // Upload or replace the profile photo (multipart, field "file").
        g.MapPut("/photo", async (
            IFormFile? file, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var user = await db.Users.FindAsync([me], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");
            if (file is null || file.Length == 0) return ApiError.Validation("file", "Choose a photo.");
            if (file.Length > MaxPhotoBytes) return ApiError.Validation("file", "Photo must be 5 MB or smaller.");

            await using var ms = new MemoryStream((int)file.Length);
            await file.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            var type = TripEndpoints.SniffImageType(bytes);
            if (type is null) return ApiError.Validation("file", "Use a JPEG, PNG or WebP photo.");

            var img = await db.UserImages.FirstOrDefaultAsync(i => i.UserId == me, ct);
            if (img is null) db.UserImages.Add(img = new UserImage { UserId = me });
            img.Data = bytes;
            img.ContentType = type;
            var now = DateTime.UtcNow;
            img.UpdatedAt = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
            user.PhotoUrl = $"/api/v1/users/{me}/photo?v={img.UpdatedAt.Ticks}";
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { user.PhotoUrl });
        }).DisableAntiforgery();

        g.MapDelete("/photo", async (ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var me = UserId(p);
            var user = await db.Users.FindAsync([me], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");
            var img = await db.UserImages.FirstOrDefaultAsync(i => i.UserId == me, ct);
            if (img is not null) db.UserImages.Remove(img);
            user.PhotoUrl = null;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        g.MapPut("/", async (
            UpdateProfileRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FirstName))
                return ApiError.Validation("firstName", "First name is required.");
            if (string.IsNullOrWhiteSpace(req.LastName))
                return ApiError.Validation("lastName", "Last name is required.");

            var user = await db.Users.FindAsync([UserId(p)], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");

            user.FirstName = req.FirstName.Trim();
            user.LastName = req.LastName.Trim();
            user.Area = req.Area?.Trim() ?? "";
            user.Interests = req.Interests ?? [];
            if (req.Role is not null)
            {
                if (!Roles.Contains(req.Role)) return ApiError.Validation("role", "Role must be passenger or driver.");
                user.Role = req.Role;
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(user));
        });

        // Switch between passenger and driver. Drivers keep every passenger feature.
        g.MapPut("/role", async (
            RoleRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            if (!Roles.Contains(req.Role)) return ApiError.Validation("role", "Role must be passenger or driver.");
            var user = await db.Users.FindAsync([UserId(p)], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");
            user.Role = req.Role;
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(user));
        });

        // Where passengers pay the driver; shown in each seat's QR code.
        g.MapPut("/driver", async (
            DriverDetailsRequest req, ClaimsPrincipal p, AbroDbContext db, CancellationToken ct) =>
        {
            var user = await db.Users.FindAsync([UserId(p)], ct);
            if (user is null) return ApiError.Result(404, "not_found", "User not found.");

            static string? Clean(string? s, int max) =>
                (s ?? "").Trim() is { Length: > 0 } t ? t[..Math.Min(t.Length, max)] : null;
            var telebirr = Clean(req.PayTelebirr, 20)?.Replace(" ", "");
            if (telebirr is not null && !System.Text.RegularExpressions.Regex.IsMatch(telebirr, @"^(\+251|0)?[79]\d{8}$"))
                return ApiError.Validation("payTelebirr", "Enter a valid Ethiopian mobile number.");
            var bank = Clean(req.PayBankName, 60);
            var account = Clean(req.PayBankAccount, 40)?.Replace(" ", "");
            if ((bank is null) != (account is null))
                return ApiError.Validation("payBankAccount", "Add both the bank name and the account number.");
            if (account is not null && !account.All(char.IsDigit))
                return ApiError.Validation("payBankAccount", "Account numbers have digits only.");
            if (telebirr is null && account is null)
                return ApiError.Validation("payTelebirr", "Add a telebirr number or a bank account.");

            user.PayTelebirr = telebirr;
            user.PayBankName = bank;
            user.PayBankAccount = account;
            user.PayAccountName = Clean(req.PayAccountName, 80);
            user.VehiclePlate = Clean(req.VehiclePlate, 20)?.ToUpperInvariant();
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(user));
        });
    }

    private static readonly HashSet<string> Roles = ["passenger", "driver"];

    private static Guid UserId(ClaimsPrincipal p) =>
        Guid.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier) ?? p.FindFirstValue("sub")!);

    private static object Dto(User u) => new
    {
        u.Id, u.FirstName, u.LastName, u.Phone, u.PhotoUrl, u.Area, u.Interests,
        PhoneVerified = true,
        u.IdStatus,
        u.Role,
        Driver = new
        {
            u.PayTelebirr, u.PayBankName, u.PayBankAccount, u.PayAccountName, u.VehiclePlate,
        },
        Stats = new { Trips = 0, Rating = 0.0, Reviews = 0 }, // TODO: real stats
        JoinedAt = u.CreatedAt,
    };
}
