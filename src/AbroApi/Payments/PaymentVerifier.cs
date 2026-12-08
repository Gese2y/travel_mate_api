using System.Text.RegularExpressions;
using AbroApi.Data;
using AbroApi.Notifications;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AbroApi.Payments;

public enum VerifyOutcome { Matched, Unmatched, Failed, Duplicate, Rejected, BadSignature }

public record VerifyResult(VerifyOutcome Outcome, Guid? TransactionId, string? Reason);

/// The one place a provider payment can mark a seat paid. Rules:
/// - the callback must be signed, and the provider must confirm the
///   transaction when asked (the callback body alone is not trusted);
/// - a transaction is processed once: (provider, provider ref) is unique;
/// - the recipient must be the driver's own account;
/// - the order reference must name one seat on one of that driver's running
///   trips, and the amount must equal that seat's fare;
/// - the amount alone never matches a payment to a seat.
/// Anything that fails a rule is kept as "unmatched" for the driver or an
/// admin to match by hand. Every step is written to PaymentEvents.
public partial class PaymentVerifier(AbroDbContext db, INotifier notifier, ILogger<PaymentVerifier> log)
{
    [GeneratedRegex(@"^TM-([0-9A-F]{6})-(\d{1,2})$")]
    private static partial Regex OrderRefPattern();

    /// "TM-E7906F-3": the first 6 hex digits of the trip id and the seat.
    public static string OrderRef(Guid tripId, int seat) =>
        $"TM-{tripId.ToString("N")[..6].ToUpperInvariant()}-{seat}";

    public async Task<VerifyResult> HandleCallbackAsync(
        IPaymentProvider provider, string body, IHeaderDictionary headers, CancellationToken ct)
    {
        var claimed = provider.ReadWebhook(body, headers);
        if (claimed is null)
        {
            await LogAsync(new PaymentEvent { Kind = "bad_signature", Detail = $"{provider.Name}: unsigned or wrongly signed callback" }, ct);
            return new(VerifyOutcome.BadSignature, null, "The callback signature is invalid.");
        }

        // Trust the provider's answer, not the callback body.
        var notice = await provider.QueryAsync(claimed.ProviderRef, ct);
        if (notice is null)
        {
            await LogAsync(new PaymentEvent
            {
                Kind = "rejected", Detail = $"{provider.Name} {claimed.ProviderRef}: provider doesn't confirm it",
            }, ct);
            return new(VerifyOutcome.Rejected, null, "The provider doesn't confirm this transaction.");
        }
        return await RecordAsync(provider, notice, ct);
    }

    /// A hosted checkout reported a transaction (by its reference, unsigned).
    /// Ask the provider; record it only if the provider confirms it.
    public async Task<VerifyResult> ConfirmAsync(IPaymentProvider provider, string providerRef, CancellationToken ct)
    {
        var notice = await provider.QueryAsync(providerRef, ct);
        if (notice is null) return new(VerifyOutcome.Rejected, null, "The provider doesn't confirm this transaction yet.");
        return await RecordAsync(provider, notice, ct);
    }

    private async Task<VerifyResult> RecordAsync(IPaymentProvider provider, PaymentNotice n, CancellationToken ct)
    {
        if (await db.PaymentTransactions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Provider == provider.Name && x.ProviderRef == n.ProviderRef, ct)
            is { } seen)
        {
            await LogAsync(new PaymentEvent { TransactionId = seen.Id, DriverId = seen.DriverId, Kind = "duplicate", Detail = n.ProviderRef }, ct);
            return new(VerifyOutcome.Duplicate, seen.Id, "Already processed.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var driver = provider.PaysDriverDirectly
            ? await FindDriverAsync(n.Recipient, ct)
            : await DriverOfOrderAsync(n.OrderRef, ct);
        var row = new PaymentTransaction
        {
            Provider = provider.Name, ProviderRef = n.ProviderRef, OrderRef = n.OrderRef?.Trim().ToUpperInvariant(),
            DriverId = driver, Amount = n.Amount, Recipient = PaymentAccounts.Normalise(n.Recipient),
            Payer = n.Payer, PaidAt = n.PaidAt, Raw = n.Raw.Length > 4000 ? n.Raw[..4000] : n.Raw,
        };
        db.PaymentTransactions.Add(row);
        Log(row, "received", $"{provider.Name} ETB {n.Amount} to {row.Recipient} ref {row.OrderRef ?? "none"}");

        var (seat, trip, problem) = await ResolveSeatAsync(row, ct);
        if (seat is not null)
        {
            row.TripId = trip!.Id;
            row.SeatNumber = seat.Number;
        }

        if (!n.Succeeded)
        {
            row.Status = PaymentStatus.Failed;
            row.Reason = "The payment failed at the provider.";
            if (seat is { Status: SeatStatus.Pending }) seat.Status = SeatStatus.Failed;
            Log(row, "failed", row.Reason);
        }
        else if (problem is not null)
        {
            row.Status = PaymentStatus.Unmatched;
            row.Reason = problem;
            Log(row, "unmatched", problem);
        }
        else
        {
            seat!.Status = SeatStatus.Paid;
            seat.Method = provider.Method;
            seat.PaidAt = n.PaidAt;
            seat.PaymentId = row.Id;
            row.Status = PaymentStatus.Matched;
            row.MatchedAt = DateTime.UtcNow;
            row.MatchedBy = "auto";
            Log(row, "matched", $"seat {seat.Number}");
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The same transaction arrived twice at once; the other one won.
            db.ChangeTracker.Clear();
            return new(VerifyOutcome.Duplicate, null, "Already processed.");
        }

        await NotifyAsync(row, trip, ct);
        return row.Status switch
        {
            PaymentStatus.Matched => new(VerifyOutcome.Matched, row.Id, null),
            PaymentStatus.Failed => new(VerifyOutcome.Failed, row.Id, row.Reason),
            _ => new(VerifyOutcome.Unmatched, row.Id, row.Reason),
        };
    }

    /// The seat the order reference names, locked for this transaction, or
    /// why the payment can't be matched automatically.
    private async Task<(DriverSeat?, DriverTrip?, string?)> ResolveSeatAsync(PaymentTransaction row, CancellationToken ct)
    {
        if (row.DriverId is not { } driver)
            return (null, null, "The receiving account isn't a TravelMate driver's account.");
        var m = OrderRefPattern().Match(row.OrderRef ?? "");
        if (!m.Success) return (null, null, "The payment has no seat reference.");

        var prefix = m.Groups[1].Value.ToLowerInvariant();
        var number = int.Parse(m.Groups[2].Value);
        var since = DateTime.UtcNow.AddDays(-30);
        var ids = (await db.DriverTrips.Where(t => t.DriverId == driver && t.CreatedAt >= since)
                .Select(t => t.Id).ToListAsync(ct))
            .Where(id => id.ToString("N").StartsWith(prefix)).ToList();
        if (ids.Count != 1)
            return (null, null, ids.Count == 0 ? "No trip matches the seat reference." : "The seat reference matches more than one trip.");

        // Lock the seat so two payments for it can't both win.
        var seat = (await db.DriverSeats
            .FromSql($"""SELECT * FROM "DriverSeats" WHERE "TripId" = {ids[0]} AND "Number" = {number} FOR UPDATE""")
            .ToListAsync(ct)).FirstOrDefault();
        var trip = await db.DriverTrips.FirstAsync(t => t.Id == ids[0], ct);
        if (seat is null) return (null, trip, $"Seat {number} isn't on that trip.");
        if (trip.Status != "active") return (seat, trip, "That trip is already finished.");
        if (seat.Status == SeatStatus.Paid) return (seat, trip, $"Seat {number} is already paid.");
        if (row.Amount != seat.Fare)
            return (seat, trip, $"Paid ETB {row.Amount} but seat {number}'s fare is ETB {seat.Fare}.");
        return (seat, trip, null);
    }

    /// Matches an unmatched payment to a seat by hand (driver or admin).
    public async Task<string?> AssignAsync(Guid paymentId, Guid tripId, int number, Guid driverId, string actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = (await db.PaymentTransactions
            .FromSql($"""SELECT * FROM "PaymentTransactions" WHERE "Id" = {paymentId} FOR UPDATE""")
            .ToListAsync(ct)).FirstOrDefault();
        if (row is null || row.DriverId != driverId) return "Payment not found.";
        if (row.Status != PaymentStatus.Unmatched) return "Only unmatched payments can be matched by hand.";
        var trip = await db.DriverTrips.FirstOrDefaultAsync(t => t.Id == tripId && t.DriverId == driverId, ct);
        if (trip is null) return "Trip not found.";
        var seat = (await db.DriverSeats
            .FromSql($"""SELECT * FROM "DriverSeats" WHERE "TripId" = {tripId} AND "Number" = {number} FOR UPDATE""")
            .ToListAsync(ct)).FirstOrDefault();
        if (seat is null) return "Seat not found.";
        if (seat.Status == SeatStatus.Paid) return $"Seat {number} is already paid.";

        seat.Status = SeatStatus.Paid;
        seat.Method = "telebirr";
        seat.PaidAt = row.PaidAt;
        seat.PaymentId = row.Id;
        row.Status = PaymentStatus.Matched;
        row.TripId = tripId;
        row.SeatNumber = number;
        row.MatchedAt = DateTime.UtcNow;
        row.MatchedBy = actor.Split(':')[0];
        Log(row, "assigned", $"seat {number} by {actor}; paid ETB {row.Amount}, fare ETB {seat.Fare}", actor);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }

    /// For a gateway collecting into TravelMate's account: the driver of the
    /// one running trip the seat reference names.
    private async Task<Guid?> DriverOfOrderAsync(string? orderRef, CancellationToken ct)
    {
        var m = OrderRefPattern().Match(orderRef?.Trim().ToUpperInvariant() ?? "");
        if (!m.Success) return null;
        var prefix = m.Groups[1].Value.ToLowerInvariant();
        var drivers = await db.DriverTrips
            .Where(t => t.Status == "active" && t.Id.ToString().StartsWith(prefix))
            .Select(t => t.DriverId).Distinct().Take(2).ToListAsync(ct);
        return drivers.Count == 1 ? drivers[0] : null;
    }

    private async Task<Guid?> FindDriverAsync(string recipient, CancellationToken ct)
    {
        var account = PaymentAccounts.Normalise(recipient);
        if (account.Length < 9) return null;
        var tail = account[^9..];
        var candidates = await db.Users
            .Where(u => u.Role == "driver" && u.PayTelebirr != null && u.PayTelebirr.EndsWith(tail))
            .Select(u => new { u.Id, u.PayTelebirr }).ToListAsync(ct);
        var hits = candidates.Where(c => PaymentAccounts.Normalise(c.PayTelebirr) == account).ToList();
        return hits.Count == 1 ? hits[0].Id : null;
    }

    private async Task NotifyAsync(PaymentTransaction row, DriverTrip? trip, CancellationToken ct)
    {
        if (row.DriverId is not { } driver) return;
        try
        {
            if (row.Status == PaymentStatus.Matched && trip is not null)
                await notifier.SendAsync(driver, "payment_received", $"Seat {row.SeatNumber} paid",
                    $"ETB {row.Amount} by telebirr · {trip.From} → {trip.To}", $"/driver/trips/{trip.Id}", ct);
            else if (row.Status == PaymentStatus.Unmatched)
                await notifier.SendAsync(driver, "payment_unmatched", $"ETB {row.Amount} needs checking",
                    row.Reason ?? "Match it to a seat.", "/driver/payments", ct);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Payment notification failed.");
        }
    }

    private void Log(PaymentTransaction row, string kind, string detail, string actor = "system") =>
        db.PaymentEvents.Add(new PaymentEvent
        {
            TransactionId = row.Id, DriverId = row.DriverId, TripId = row.TripId, SeatNumber = row.SeatNumber,
            Kind = kind, Actor = actor, Detail = detail.Length > 500 ? detail[..500] : detail,
        });

    private async Task LogAsync(PaymentEvent e, CancellationToken ct)
    {
        db.PaymentEvents.Add(e);
        await db.SaveChangesAsync(ct);
    }
}
