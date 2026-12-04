namespace AbroApi.Data;

/// A runtime switch the admin site can flip without a redeploy
/// (see [Admin.SystemSettings]). Stored as text; parsed by the service.
public class AppSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// One thing an admin did (suspend, cancel, broadcast, …), shown on the
/// admin site's activity log.
public class AdminAction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime At { get; set; } = DateTime.UtcNow;

    /// user_suspended | user_restored | id_reset | ride_cancelled | …
    public string Action { get; set; } = "";

    /// user | ride | trip | system
    public string TargetType { get; set; } = "";
    public Guid? TargetId { get; set; }
    public string Summary { get; set; } = "";
}

/// Someone who signs in to the admin site with email and password. The first
/// one (role super_admin) is created at startup from SuperAdmin__Email and
/// SuperAdmin__Password (see [Admin.AdminAccounts]).
public class AdminUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = ""; // stored lower-case
    public string Name { get; set; } = "";

    /// super_admin | admin
    public string Role { get; set; } = "admin";

    /// pbkdf2$iterations$salt$hash
    public string PasswordHash { get; set; } = "";
    public DateTime PasswordUpdatedAt { get; set; } = DateTime.UtcNow;

    /// Sessions issued under an older epoch are rejected by the admin site.
    public int SessionEpoch { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
    public DateTime? DisabledAt { get; set; }
}
