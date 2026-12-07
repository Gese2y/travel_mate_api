using Microsoft.EntityFrameworkCore;

namespace AbroApi.Data;

public class AbroDbContext(DbContextOptions<AbroDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Ride> Rides => Set<Ride>();
    public DbSet<RideStop> RideStops => Set<RideStop>();
    public DbSet<RideCostItem> RideCostItems => Set<RideCostItem>();
    public DbSet<SeatRequest> SeatRequests => Set<SeatRequest>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Trip> Trips => Set<Trip>();
    public DbSet<TripRequest> TripRequests => Set<TripRequest>();
    public DbSet<TripImage> TripImages => Set<TripImage>();
    public DbSet<UserImage> UserImages => Set<UserImage>();
    public DbSet<IdVerification> IdVerifications => Set<IdVerification>();
    public DbSet<UserNotification> Notifications => Set<UserNotification>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<AdminAction> AdminActions => Set<AdminAction>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<DriverTrip> DriverTrips => Set<DriverTrip>();
    public DbSet<DriverSeat> DriverSeats => Set<DriverSeat>();
    public DbSet<Vehicle> Vehicles => Set<Vehicle>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<PaymentEvent> PaymentEvents => Set<PaymentEvent>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("postgis");

        b.Entity<UserImage>(e =>
        {
            e.HasKey(i => i.UserId);
            e.HasOne<User>().WithOne().HasForeignKey<UserImage>(i => i.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<User>(e =>
        {
            e.HasIndex(u => u.Phone).IsUnique();
            e.Property(u => u.Phone).HasMaxLength(20);
        });
        b.Entity<OtpCode>(e => e.HasIndex(o => new { o.Phone, o.CreatedAt }));
        b.Entity<RefreshToken>(e => e.HasIndex(t => t.TokenHash).IsUnique());

        b.Entity<Ride>(e =>
        {
            e.HasIndex(r => r.DepartureAt);
            e.HasOne(r => r.Driver).WithMany().HasForeignKey(r => r.DriverId);
            e.HasMany(r => r.Stops).WithOne().HasForeignKey(s => s.RideId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.CostItems).WithOne().HasForeignKey(c => c.RideId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(r => r.Requests).WithOne(q => q.Ride).HasForeignKey(q => q.RideId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(r => r.TotalCost).Ignore(r => r.PricePerSeat)
             .Ignore(r => r.SeatsTaken).Ignore(r => r.SeatsFree);
        });
        b.Entity<RideStop>(e =>
        {
            e.Property(s => s.Location).HasColumnType("geography (point)");
            e.HasIndex(s => s.Location).HasMethod("gist");
        });
        b.Entity<SeatRequest>(e => e.HasIndex(q => new { q.RideId, q.UserId }));

        b.Entity<Device>(e =>
        {
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.UserId);
        });
        b.Entity<UserNotification>(e => e.HasIndex(x => new { x.UserId, x.CreatedAt }));

        b.Entity<Trip>(e =>
        {
            e.HasIndex(t => t.LeavesAt);
            e.HasOne(t => t.Organiser).WithMany().HasForeignKey(t => t.OrganiserId);
            e.HasMany(t => t.CostItems).WithOne().HasForeignKey(c => c.TripId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(t => t.Requests).WithOne(r => r.Trip).HasForeignKey(r => r.TripId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(t => t.GoingCount).Ignore(t => t.SpotsLeft);
        });
        b.Entity<TripRequest>(e => e.HasIndex(r => new { r.TripId, r.UserId }));
        b.Entity<TripImage>(e =>
        {
            e.HasKey(i => i.TripId);
            e.HasOne<Trip>().WithOne().HasForeignKey<TripImage>(i => i.TripId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<User>(e =>
        {
            e.Property(u => u.LastLocation).HasColumnType("geography (point)");
            e.HasIndex(u => u.LastLocation).HasMethod("gist");
        });

        b.Entity<IdVerification>(e =>
        {
            e.HasOne(v => v.User).WithMany().HasForeignKey(v => v.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(v => new { v.Status, v.SubmittedAt });
            e.Property(v => v.DocType).HasMaxLength(20);
            e.Property(v => v.Status).HasMaxLength(10);
            e.Property(v => v.Reason).HasMaxLength(300);
        });

        b.Entity<User>(e => e.Property(u => u.SuspendedReason).HasMaxLength(300));
        b.Entity<AppSetting>(e =>
        {
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(64);
        });
        b.Entity<AdminAction>(e =>
        {
            e.HasIndex(a => a.At);
            e.Property(a => a.Action).HasMaxLength(40);
            e.Property(a => a.TargetType).HasMaxLength(20);
            e.Property(a => a.Summary).HasMaxLength(500);
        });
        b.Entity<User>(e =>
        {
            e.Property(u => u.Role).HasMaxLength(20).HasDefaultValue("passenger");
            e.Property(u => u.PayTelebirr).HasMaxLength(20);
            e.Property(u => u.PayBankName).HasMaxLength(60);
            e.Property(u => u.PayBankAccount).HasMaxLength(40);
            e.Property(u => u.PayAccountName).HasMaxLength(80);
            e.Property(u => u.VehiclePlate).HasMaxLength(20);
        });
        b.Entity<DriverTrip>(e =>
        {
            e.HasOne<User>().WithMany().HasForeignKey(t => t.DriverId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(t => new { t.DriverId, t.CreatedAt });
            e.Property(t => t.From).HasMaxLength(80);
            e.Property(t => t.To).HasMaxLength(80);
            e.Property(t => t.Status).HasMaxLength(20);
            e.Property(t => t.Mode).HasMaxLength(20).HasDefaultValue("minibus");
            e.HasOne<Vehicle>().WithMany().HasForeignKey(t => t.VehicleId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(t => t.Seats).WithOne().HasForeignKey(s => s.TripId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DriverSeat>(e =>
        {
            e.HasKey(s => new { s.TripId, s.Number });
            e.Property(s => s.Method).HasMaxLength(20);
            e.Property(s => s.Label).HasMaxLength(60);
            e.Property(s => s.Status).HasMaxLength(20).HasDefaultValue(SeatStatus.Pending);
            e.HasOne<PaymentTransaction>().WithMany().HasForeignKey(s => s.PaymentId)
                .OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<Vehicle>(e =>
        {
            e.HasOne<User>().WithMany().HasForeignKey(v => v.DriverId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(v => v.DriverId);
            e.Property(v => v.Plate).HasMaxLength(20);
            e.Property(v => v.Kind).HasMaxLength(20);
        });
        b.Entity<PaymentTransaction>(e =>
        {
            // The same provider transaction is processed once, ever.
            e.HasIndex(x => new { x.Provider, x.ProviderRef }).IsUnique();
            e.HasIndex(x => new { x.DriverId, x.ReceivedAt });
            e.HasIndex(x => new { x.Status, x.ReceivedAt });
            e.HasIndex(x => new { x.TripId, x.SeatNumber });
            e.HasOne<User>().WithMany().HasForeignKey(x => x.DriverId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Provider).HasMaxLength(30);
            e.Property(x => x.ProviderRef).HasMaxLength(100);
            e.Property(x => x.OrderRef).HasMaxLength(40);
            e.Property(x => x.Recipient).HasMaxLength(40);
            e.Property(x => x.Payer).HasMaxLength(40);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.Reason).HasMaxLength(200);
            e.Property(x => x.MatchedBy).HasMaxLength(20);
        });
        b.Entity<PaymentEvent>(e =>
        {
            e.HasIndex(x => x.TransactionId);
            e.HasIndex(x => new { x.DriverId, x.At });
            e.Property(x => x.Kind).HasMaxLength(30);
            e.Property(x => x.Actor).HasMaxLength(60);
            e.Property(x => x.Detail).HasMaxLength(500);
        });
        b.Entity<AdminUser>(e =>
        {
            e.HasIndex(a => a.Email).IsUnique();
            e.Property(a => a.Email).HasMaxLength(120);
            e.Property(a => a.Name).HasMaxLength(80);
            e.Property(a => a.Role).HasMaxLength(20);
            e.Property(a => a.PasswordHash).HasMaxLength(200);
        });
    }
}
