namespace AbroApi.Data;

/// A payment a provider (telebirr, a gateway, the dev mock) told us about.
/// One row per provider transaction: (Provider, ProviderRef) is unique, so
/// the same transaction can never be counted twice.
public class PaymentTransaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Provider { get; set; } = "";

    /// The provider's own transaction id.
    public string ProviderRef { get; set; } = "";

    /// Our reference for the seat, e.g. "TM-E7906F-3" (null if the payer
    /// didn't send one).
    public string? OrderRef { get; set; }

    /// The driver whose account received it (null if no driver matches).
    public Guid? DriverId { get; set; }
    public Guid? TripId { get; set; }
    public int? SeatNumber { get; set; }

    /// Whole birr.
    public int Amount { get; set; }
    public string Recipient { get; set; } = "";
    public string? Payer { get; set; }

    /// matched | unmatched | failed | rejected
    public string Status { get; set; } = PaymentStatus.Unmatched;

    /// Why it wasn't matched, in plain words for the driver.
    public string? Reason { get; set; }
    public DateTime PaidAt { get; set; }
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
    public DateTime? MatchedAt { get; set; }

    /// auto | driver | admin
    public string? MatchedBy { get; set; }

    /// What the provider sent, for audits.
    public string Raw { get; set; } = "";
}

public static class PaymentStatus
{
    public const string Matched = "matched";
    public const string Unmatched = "unmatched";
    public const string Failed = "failed";
    public const string Rejected = "rejected";
}

/// Append-only audit trail for payments and seat changes.
public class PaymentEvent
{
    public long Id { get; set; }
    public Guid? TransactionId { get; set; }
    public Guid? DriverId { get; set; }
    public Guid? TripId { get; set; }
    public int? SeatNumber { get; set; }

    /// e.g. received, matched, unmatched, duplicate, rejected, assigned,
    /// seat_paid, seat_unverified, seat_cleared, seat_removed, seat_added
    public string Kind { get; set; } = "";

    /// system | driver:{id} | admin:{id}
    public string Actor { get; set; } = "system";
    public string Detail { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;
}
