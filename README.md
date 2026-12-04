# Abro API

ASP.NET Core 8 + PostgreSQL/PostGIS. Contract: `../travel_mate/docs/api-contract.md`.

## Run locally

```bash
docker compose up -d                       # Postgres + PostGIS on :5432
export DOTNET_ROOT=/snap/dotnet-sdk/256    # only if dotnet was installed via snap
cd src/AbroApi
ASPNETCORE_ENVIRONMENT=Development dotnet run --no-launch-profile --urls http://0.0.0.0:5080
```

Development uses OTP code `123456` and applies migrations on startup. Swagger: `/swagger`.
Flutter emulator: `--dart-define=API_BASE_URL=http://10.0.2.2:5080`.

## Admin endpoints

`/admin/api/*` serves the admin site (`../travel_mate_admin`). Every call needs
`X-Admin-Key` equal to `Admin__Key`; without that setting all admin routes return 401.
Stats, users (suspend/restore, reset ID, message), rides/trips (cancel), broadcast,
system health and runtime settings live in `Admin/AdminEndpoints.cs`.

Admins sign in to the site with email and password (`AdminUsers` table,
PBKDF2 hashes). On startup the API creates a super admin from
`SuperAdmin__Email`, `SuperAdmin__Password` (10+ characters, letters and
numbers) and optional `SuperAdmin__Name`, unless that email already exists.

Runtime settings (`AppSettings` table, cached 10 s) override config:
maintenance mode (every `/api/v1` call returns 503 `maintenance`), signups open
(new numbers get 403 `signups_closed`) and the ID rule (falls back to
`Rules:RequireIdVerification` until first saved). Suspended users get 403
`account_suspended` on sign-in/refresh and 401 on any request with an old token.

## Migrations

```bash
cd src/AbroApi && dotnet ef migrations add <Name>
```

## Deploy to Render

1. Create a Render **PostgreSQL** in the same region; enable PostGIS (`CREATE EXTENSION postgis;`).
2. Create a **Web Service** from this repo (Docker, root `Dockerfile`).
3. Environment variables:
   - `DATABASE_URL` = the database's **Internal Database URL**
   - `Jwt__Key` = a random secret, at least 32 characters
   - `Database__MigrateOnStartup` = `true`
   - `Admin__Key` = a random secret; the admin site's `ADMIN_KEY` must match
   - `SuperAdmin__Email`, `SuperAdmin__Password` (and optional `SuperAdmin__Name`) = the first admin login
   - Do **not** set `Otp__FixedCode` (that is dev-only). Plug in a real SMS sender first.
4. Health check path: `/health`.

## Push notifications (Firebase Cloud Messaging)

Notifications are always saved to the user's inbox (`GET /api/v1/notifications`).
To also push them to phones, set the Firebase service account key as an env var:

```
Firebase__ServiceAccountJson = <the whole contents of the downloaded JSON key>
```

Firebase console → Project settings → Service accounts → Generate new private key.
Never commit that file. Without the variable, push is disabled and the API logs
`Push disabled: Firebase:ServiceAccountJson is not set.`

Triggers today: seat requested (→ driver), seat accepted / declined (→ rider),
ride cancelled (→ riders with a request).
