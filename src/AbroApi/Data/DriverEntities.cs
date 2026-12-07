namespace AbroApi.Data;

/// A vehicle a driver works with. Trips can name one so its plate and size
/// show on the trip.
public class Vehicle
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DriverId { get; set; }

    /// Upper case, e.g. "AA 3-12345".
    public string Plate { get; set; } = "";

    /// minibus | taxi
    public string Kind { get; set; } = "minibus";

    /// Passenger seats (not counting the driver).
    public int Seats { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// Removed vehicles stay for old trips.
    public DateTime? ArchivedAt { get; set; }
}

/// A taxi run a driver logs for walk-in passengers.
/// - minibus: one seat per passenger, each with its own fare
/// - individual: one "seat" for the passenger or group, with the total fare
public class DriverTrip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DriverId { get; set; }
    public string From { get; set; } = "";
    public string To { get; set; } = "";

    /// minibus | individual
    public string Mode { get; set; } = "minibus";

    /// The default fare for new seats (the total fare for individual trips).
    public int FarePerSeat { get; set; }
    public Guid? VehicleId { get; set; }

    /// The seat map's shape: passengers beside the driver, then the seats in
    /// each row behind, e.g. "2|3,3,4". Null uses a shape that fits the seats.
    public string? SeatLayout { get; set; }

    /// The seat number in each spot of the layout, first spot first, 0 for
    /// an empty spot. Null keeps the numbers in order. Display only:
    /// payments still name seats by number.
    public List<int>? SeatOrder { get; set; }

    /// active | completed
    public string Status { get; set; } = "active";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    public List<DriverSeat> Seats { get; set; } = [];
}

/// One passenger (or group) on a trip and their payment.
public class DriverSeat
{
    public Guid TripId { get; set; }
    public int Number { get; set; }

    /// What this passenger owes, in birr.
    public int Fare { get; set; }

    /// Optional note to tell passengers apart, e.g. "Front, red jacket".
    public string? Label { get; set; }

    /// pending: nothing yet
    /// paid: cash the driver took, or a payment the provider confirmed
    /// unverified: the driver says it was paid digitally; no provider proof
    /// failed: the provider reported a failed payment for this seat
    public string Status { get; set; } = SeatStatus.Pending;
    public DateTime? PaidAt { get; set; }

    /// cash | telebirr | bank (null while pending)
    public string? Method { get; set; }

    /// The verified transaction that paid this seat.
    public Guid? PaymentId { get; set; }
}

public static class SeatStatus
{
    public const string Pending = "pending";
    public const string Paid = "paid";
    public const string Unverified = "unverified";
    public const string Failed = "failed";

    /// Money the driver has (or says they have) for this seat.
    public static bool Settled(string s) => s is Paid or Unverified;
}
