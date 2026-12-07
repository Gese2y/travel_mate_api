using System.Security.Claims;
using System.Text;
using AbroApi.Admin;
using AbroApi.Auth;
using AbroApi.Common;
using AbroApi.Data;
using AbroApi.Dev;
using AbroApi.Driver;
using AbroApi.Me;
using AbroApi.Notifications;
using AbroApi.Payments;
using AbroApi.Rides;
using AbroApi.Trips;
using AbroApi.Verification;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddDbContext<AbroDbContext>(o =>
    o.UseNpgsql(ConnectionString.Resolve(config), npgsql => npgsql.UseNetTopologySuite()));

builder.Services.Configure<JwtOptions>(config.GetSection("Jwt"));
builder.Services.Configure<OtpOptions>(config.GetSection("Otp"));
builder.Services.AddScoped<TokenService>();
builder.Services.AddSingleton<PushSender>();
builder.Services.AddScoped<INotifier, Notifier>();
builder.Services.AddSingleton<ISmsSender, ConsoleSmsSender>();
builder.Services.AddSingleton<SystemSettings>();
builder.Services.AddPayments(config, builder.Environment);

var jwt = config.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
if (jwt.Key.Length < 32)
    throw new InvalidOperationException("Jwt:Key must be at least 32 characters.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
            ClockSkew = TimeSpan.FromSeconds(30),
        };
        // A suspended user's access token stops working straight away, not
        // only when it expires.
        o.Events = new JwtBearerEvents
        {
            OnTokenValidated = async ctx =>
            {
                var sub = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)
                          ?? ctx.Principal?.FindFirstValue("sub");
                if (!Guid.TryParse(sub, out var id)) return;
                var db = ctx.HttpContext.RequestServices.GetRequiredService<AbroDbContext>();
                if (await db.Users.AnyAsync(u => u.Id == id && u.SuspendedAt != null))
                    ctx.Fail("Account suspended.");
            },
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(o =>
{
    o.SwaggerDoc("v1", new() { Title = "Abro API", Version = "v1" });
    o.AddSecurityDefinition("Bearer", new()
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Paste the accessToken from /auth/otp/verify.",
    });
    o.AddSecurityRequirement(new()
    {
        {
            new() { Reference = new() { Type = ReferenceType.SecurityScheme, Id = "Bearer" } },
            Array.Empty<string>()
        },
    });
});

var app = builder.Build();

if (config.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<AbroDbContext>().Database.Migrate();
}

{
    using var scope = app.Services.CreateScope();
    await AdminAccounts.SeedSuperAdminAsync(
        scope.ServiceProvider.GetRequiredService<AbroDbContext>(), config, app.Logger);
}

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    await DevSeed.RunAsync(scope.ServiceProvider.GetRequiredService<AbroDbContext>());
}

// Maintenance mode (set from the admin site) closes the app API but leaves
// health, Swagger and the admin endpoints working.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api/v1") &&
        !ctx.Request.Path.StartsWithSegments("/api/v1/app/config"))
    {
        var s = await ctx.RequestServices.GetRequiredService<SystemSettings>().GetAsync(ctx.RequestAborted);
        if (s.MaintenanceMode)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ctx.Response.WriteAsJsonAsync(new ApiError("maintenance", s.MaintenanceMessage));
            return;
        }
    }
    await next();
});

app.UseSwagger();
app.UseSwaggerUI();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapAuth();
app.MapMe();
app.MapMyTrips();
app.MapRides();
app.MapNotifications();
app.MapTrips();
app.MapVerification();
app.MapAdmin();
app.MapDriver();
app.MapPayments(app.Environment);
app.MapPassengerPay(app.Environment);

app.Run();

public partial class Program;
