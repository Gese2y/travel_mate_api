namespace AbroApi.Data;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Phone { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string Area { get; set; } = "";
    public List<string> Interests { get; set; } = [];
    public string? PhotoUrl { get; set; }
    public double Rating { get; set; }

    /// none | pending | approved | rejected
    public string IdStatus { get; set; } = "none";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// Set by an admin. A suspended user cannot sign in or use the API.
    public DateTime? SuspendedAt { get; set; }
    public string? SuspendedReason { get; set; }

    /// Last known position, shared by the app so we can tell people about new
    /// rides nearby. Rounded to ~100 m before it is stored.
    public NetTopologySuite.Geometries.Point? LastLocation { get; set; }
    public DateTime? LocationUpdatedAt { get; set; }

    /// passenger | driver. Drivers also get every passenger feature.
    public string Role { get; set; } = "passenger";

    /// Where passengers pay a driver (shown in each seat's QR code).
    public string? PayTelebirr { get; set; }
    public string? PayBankName { get; set; }
    public string? PayBankAccount { get; set; }
    public string? PayAccountName { get; set; }
    public string? VehiclePlate { get; set; }
}

/// The profile photo, kept apart from [User] so loading a user never pulls
/// image bytes. Same idea (and same TODO to move to object storage) as
/// [TripImage].
public class UserImage
{
    public Guid UserId { get; set; }
    public string ContentType { get; set; } = "image/jpeg";
    public byte[] Data { get; set; } = [];
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class OtpCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Phone { get; set; } = "";
    public string CodeHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }
    public DateTime? ConsumedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class RefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
