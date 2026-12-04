using System.Security.Cryptography;
using AbroApi.Data;
using Microsoft.EntityFrameworkCore;

namespace AbroApi.Admin;

/// Admin site sign-in: password hashing, rules and the super admin seed.
public static class AdminAccounts
{
    private const int Iterations = 210_000;

    // Compared against when the email is unknown, so a wrong email takes as
    // long as a wrong password.
    private static readonly string DummyHash = Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));

    public static string NormaliseEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string? stored)
    {
        var parts = (stored ?? DummyHash).Split('$');
        if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations)) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected) && stored is not null;
    }

    /// Null when the password is acceptable, otherwise why not.
    public static string? PasswordProblem(string password) =>
        password.Length < 10 ? "Use at least 10 characters."
        : password.Length > 128 ? "Use at most 128 characters."
        : !password.Any(char.IsLetter) || !password.Any(char.IsDigit) ? "Mix letters and numbers."
        : null;

    /// Creates the super admin from SuperAdmin__Email / SuperAdmin__Password
    /// when no admin with that email exists. An existing account is left alone,
    /// so a password changed on the admin site survives restarts.
    public static async Task SeedSuperAdminAsync(AbroDbContext db, IConfiguration cfg, ILogger log)
    {
        var email = NormaliseEmail(cfg["SuperAdmin:Email"]);
        var password = cfg["SuperAdmin:Password"] ?? "";
        if (email.Length == 0 || password.Length == 0) return;

        if (!email.Contains('@'))
        {
            log.LogWarning("SuperAdmin:Email is not an email address; no super admin created.");
            return;
        }
        if (PasswordProblem(password) is { } problem)
        {
            log.LogWarning("SuperAdmin:Password is too weak ({Problem}); no super admin created.", problem);
            return;
        }
        if (await db.AdminUsers.AnyAsync(a => a.Email == email)) return;

        db.AdminUsers.Add(new AdminUser
        {
            Email = email,
            Name = cfg["SuperAdmin:Name"] is { Length: > 0 } n ? n.Trim() : "Super admin",
            Role = "super_admin",
            PasswordHash = Hash(password),
        });
        await db.SaveChangesAsync();
        log.LogInformation("Created super admin {Email}.", email);
    }
}
