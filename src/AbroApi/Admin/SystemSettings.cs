using System.Globalization;
using AbroApi.Data;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Admin;

/// Everything the admin site can change at runtime. Values not yet saved fall
/// back to configuration or the defaults below.
public record SystemSettingsValues(
    // System switches
    bool RequireIdVerification,
    bool SignupsOpen,
    bool MaintenanceMode,
    string MaintenanceMessage,
    // App rules
    double NearbyRideRadiusKm,
    int MaxSeatsPerRide,
    int MaxTripCapacity,
    string SupportPhone,
    string SupportEmail,
    // Automatic notifications (cancellations are always sent: safety first)
    bool NotifyNearbyRides,
    bool NotifySeatRequests,
    bool NotifyTripRequests,
    bool NotifyRequestDecisions,
    int DailyBroadcastLimit);

/// Partial update: null means "leave as is".
public record SettingsPatch(
    bool? RequireIdVerification, bool? SignupsOpen, bool? MaintenanceMode, string? MaintenanceMessage,
    double? NearbyRideRadiusKm, int? MaxSeatsPerRide, int? MaxTripCapacity,
    string? SupportPhone, string? SupportEmail,
    bool? NotifyNearbyRides, bool? NotifySeatRequests, bool? NotifyTripRequests,
    bool? NotifyRequestDecisions, int? DailyBroadcastLimit);

/// Runtime settings stored in the AppSettings table, cached for a few seconds
/// so per-request checks (maintenance, notifications) do not hit the database.
public class SystemSettings(IServiceScopeFactory scopes, IConfiguration cfg)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);
    public const string DefaultMaintenanceMessage =
        "TravelMate is down for maintenance. Please try again in a little while.";

    private Dictionary<string, string>? _rows;
    private DateTime _loadedAt;

    private async Task<Dictionary<string, string>> RowsAsync(CancellationToken ct)
    {
        if (_rows is not null && DateTime.UtcNow - _loadedAt < Ttl) return _rows;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AbroDbContext>();
        _rows = await db.AppSettings.AsNoTracking().ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        _loadedAt = DateTime.UtcNow;
        return _rows;
    }

    private async Task WriteAsync(Dictionary<string, string> values, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AbroDbContext>();
        var existing = await db.AppSettings.Where(s => values.Keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
        foreach (var (key, value) in values)
        {
            if (existing.TryGetValue(key, out var row))
            {
                row.Value = value;
                row.UpdatedAt = DateTime.UtcNow;
            }
            else db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        }
        await db.SaveChangesAsync(ct);
        _rows = null;
    }

    public async Task<SystemSettingsValues> GetAsync(CancellationToken ct = default)
    {
        var rows = await RowsAsync(ct);
        bool Flag(string key, bool fallback) =>
            rows.TryGetValue(key, out var v) && bool.TryParse(v, out var b) ? b : fallback;
        int Int(string key, int fallback) =>
            rows.TryGetValue(key, out var v) && int.TryParse(v, CultureInfo.InvariantCulture, out var n) ? n : fallback;
        double Num(string key, double fallback) =>
            rows.TryGetValue(key, out var v) && double.TryParse(v, CultureInfo.InvariantCulture, out var n) ? n : fallback;
        string Text(string key, string fallback) =>
            rows.GetValueOrDefault(key) is { Length: > 0 } t ? t : fallback;

        return new SystemSettingsValues(
            Flag("requireIdVerification", cfg.GetValue("Rules:RequireIdVerification", true)),
            Flag("signupsOpen", true),
            Flag("maintenanceMode", false),
            Text("maintenanceMessage", DefaultMaintenanceMessage),
            Num("nearbyRideRadiusKm", cfg.GetValue("Notifications:NearbyRideRadiusKm", 30.0)),
            Int("maxSeatsPerRide", 4),
            Int("maxTripCapacity", 50),
            Text("supportPhone", ""),
            Text("supportEmail", ""),
            Flag("notifyNearbyRides", true),
            Flag("notifySeatRequests", true),
            Flag("notifyTripRequests", true),
            Flag("notifyRequestDecisions", true),
            Int("dailyBroadcastLimit", 3));
    }

    /// Applies the patch and returns the saved values, or an error message.
    public async Task<(SystemSettingsValues? Saved, string? Error)> SaveAsync(
        SettingsPatch p, CancellationToken ct = default)
    {
        var c = await GetAsync(ct);
        var n = new SystemSettingsValues(
            p.RequireIdVerification ?? c.RequireIdVerification,
            p.SignupsOpen ?? c.SignupsOpen,
            p.MaintenanceMode ?? c.MaintenanceMode,
            p.MaintenanceMessage is null ? c.MaintenanceMessage
                : p.MaintenanceMessage.Trim() is { Length: > 0 } m ? m[..Math.Min(m.Length, 300)] : DefaultMaintenanceMessage,
            p.NearbyRideRadiusKm ?? c.NearbyRideRadiusKm,
            p.MaxSeatsPerRide ?? c.MaxSeatsPerRide,
            p.MaxTripCapacity ?? c.MaxTripCapacity,
            (p.SupportPhone ?? c.SupportPhone).Trim(),
            (p.SupportEmail ?? c.SupportEmail).Trim(),
            p.NotifyNearbyRides ?? c.NotifyNearbyRides,
            p.NotifySeatRequests ?? c.NotifySeatRequests,
            p.NotifyTripRequests ?? c.NotifyTripRequests,
            p.NotifyRequestDecisions ?? c.NotifyRequestDecisions,
            p.DailyBroadcastLimit ?? c.DailyBroadcastLimit);

        if (n.NearbyRideRadiusKm is < 1 or > 200) return (null, "Nearby radius must be between 1 and 200 km.");
        if (n.MaxSeatsPerRide is < 1 or > 8) return (null, "Seats per ride must be between 1 and 8.");
        if (n.MaxTripCapacity is < 2 or > 200) return (null, "Trip size must be between 2 and 200 people.");
        if (n.DailyBroadcastLimit is < 0 or > 50) return (null, "Daily broadcasts must be between 0 (no limit) and 50.");
        if (n.SupportPhone.Length > 20) return (null, "Support phone is too long.");
        if (n.SupportEmail.Length > 0 && (n.SupportEmail.Length > 120 || !n.SupportEmail.Contains('@')))
            return (null, "Enter a valid support email.");

        await WriteAsync(new()
        {
            ["requireIdVerification"] = n.RequireIdVerification.ToString(),
            ["signupsOpen"] = n.SignupsOpen.ToString(),
            ["maintenanceMode"] = n.MaintenanceMode.ToString(),
            ["maintenanceMessage"] = n.MaintenanceMessage,
            ["nearbyRideRadiusKm"] = n.NearbyRideRadiusKm.ToString(CultureInfo.InvariantCulture),
            ["maxSeatsPerRide"] = n.MaxSeatsPerRide.ToString(CultureInfo.InvariantCulture),
            ["maxTripCapacity"] = n.MaxTripCapacity.ToString(CultureInfo.InvariantCulture),
            ["supportPhone"] = n.SupportPhone,
            ["supportEmail"] = n.SupportEmail,
            ["notifyNearbyRides"] = n.NotifyNearbyRides.ToString(),
            ["notifySeatRequests"] = n.NotifySeatRequests.ToString(),
            ["notifyTripRequests"] = n.NotifyTripRequests.ToString(),
            ["notifyRequestDecisions"] = n.NotifyRequestDecisions.ToString(),
            ["dailyBroadcastLimit"] = n.DailyBroadcastLimit.ToString(CultureInfo.InvariantCulture),
        }, ct);
        return (n, null);
    }

    /// Whether an automatic notification of this kind is switched on.
    public async Task<bool> AllowsAsync(string kind, CancellationToken ct = default)
    {
        var s = await GetAsync(ct);
        return kind switch
        {
            "ride_nearby" => s.NotifyNearbyRides,
            "seat_request" => s.NotifySeatRequests,
            "trip_request" => s.NotifyTripRequests,
            "seat_accepted" or "seat_declined" or "trip_accepted" or "trip_declined" => s.NotifyRequestDecisions,
            _ => true,
        };
    }
}
