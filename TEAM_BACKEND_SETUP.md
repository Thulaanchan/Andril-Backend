# ANDRIL Team Backend Setup Guide

Standardized local setup so all six team members can clone `Develop`, provision local secrets and PostgreSQL schemas, start the backend with one command, and integrate Flutter and Angular Admin against consistent APIs.

---

## 1. Prerequisites

- **.NET 10 SDK** (`10.0.x`)
- **PostgreSQL 17** (local instance or Docker)
- **EF Core CLI** (for 20-track migrations):
  ```powershell
  dotnet tool install --global dotnet-ef
  ```

---

## 2. Clone `Develop` & Provision Local Secrets

```powershell
git clone https://github.com/Thulaanchan/Andril-Backend.git
cd Andril-Backend
git checkout Develop
```

`src/Andril.API/Andril.API.csproj` defines `<UserSecretsId>andril-backend-api-dev</UserSecretsId>`. Never commit real database passwords, Supabase keys, or provider credentials to any `appsettings*.json` file.

Set your local secrets with `.NET User Secrets`:

```powershell
# Local PostgreSQL connection strings
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:AndrilAccounts" "Host=localhost;Port=5432;Database=andril_dev;Username=andril_app;Password=<LOCAL_PASSWORD>"
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=andril_dev;Username=andril_app;Password=<LOCAL_PASSWORD>"
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:AndrilEconomy" "Host=localhost;Port=5432;Database=andril_dev;Username=andril_app;Password=<LOCAL_PASSWORD>"
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:FinancialSessionAuthorityWriter" "Host=localhost;Port=5432;Database=andril_dev;Username=andril_app;Password=<LOCAL_PASSWORD>"

# Non-production Supabase Auth project
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:Url" "https://<YOUR_DEV_PROJECT>.supabase.co"
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:Issuer" "https://<YOUR_DEV_PROJECT>.supabase.co/auth/v1"
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:Audience" "authenticated"
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:PublishableKey" "<YOUR_DEV_PUBLISHABLE_KEY>"
```

Optional external provider secrets (only needed if testing those integrations locally; otherwise they remain fail-closed):
- `LiveKit:*` (audio/video calls & streaming)
- `Fcm:*` (push notifications)
- `OpenAi:*` (AI providers)
- `Stripe:*` (payments/webhooks)
- `SixLabors:*` (image processing)

---

## 3. Deploy the 20-Track Database Schema

Preview the 20 EF Core migration tracks without opening a DB connection:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\database\Deploy-AndrilDatabase.ps1 -DryRun
```

Apply all 20 migration tracks and `install-canonical-entitlements.sql` to your local PostgreSQL instance:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\database\Deploy-AndrilDatabase.ps1 -ConnectionString "Host=localhost;Port=5432;Database=andril_dev;Username=postgres;Password=<LOCAL_ADMIN_PASSWORD>"
```

---

## 4. Start the Backend (One Command)

Run from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Start-AndrilTeamBackend.ps1
```

Options:
- `-DryRun` — verifies `appsettings.TeamIntegration.json` and prints ports/URLs without starting Kestrel.
- `-BindLan` — binds Kestrel to `0.0.0.0:5080` and `0.0.0.0:7080` for physical mobile device testing.

### Standard Local Endpoints

| Surface | URL | Notes |
| --- | --- | --- |
| HTTP API | `http://localhost:5080` | Standard local HTTP port |
| HTTPS API | `https://localhost:7080` | Standard local HTTPS port |
| Swagger UI | `https://localhost:7080/swagger` | Loopback (`localhost`) only |
| OpenAPI JSON | `https://localhost:7080/openapi/v1.json` | Loopback (`localhost`) only; reflects active runtime config |
| Health | `http://localhost:5080/health` | Liveness check |
| Readiness | `http://localhost:5080/health/ready` | Subsystem readiness (no secrets exposed) |

---

## 5. Frontend Integration Configuration

### Flutter (Android Emulator)
- Use `http://10.0.2.2:5080` as the API base URL, **or** forward loopback via ADB:
  ```powershell
  adb reverse tcp:5080 tcp:5080
  ```
  and use `http://localhost:5080`.

### Flutter (Physical Mobile Device on LAN)
1. Start the backend with LAN binding:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Start-AndrilTeamBackend.ps1 -BindLan
   ```
2. Allow inbound TCP `5080` / `7080` **only for your private local subnet** in Windows Defender Firewall (never expose to public networks).
3. Point the Flutter app to `http://<YOUR_PC_LAN_IP>:5080`.
4. Note: `/swagger` and `/openapi/*` remain restricted to loopback `localhost` even with `-BindLan`.

### Angular Admin (`localhost:4200`)
- `src/Andril.API/appsettings.TeamIntegration.json` enables `Cors:AllowedOrigins` for:
  - `http://localhost:4200`
  - `https://localhost:4200`
- CORS (`AndrilTeamCors`) is active **only in `Development`** when `Cors:AllowedOrigins` is non-empty, with `AllowCredentials()` enabled for SignalR/authenticated calls.

---

## 6. Security & Policy Boundaries

- Authentication, module isolation, PostgreSQL RLS, Admin MFA, privacy gates, and fail-closed external providers remain **fully enforced**.
- `Learning:AiHistory:Enabled` and `Learning:AiRuntime:Enabled` remain `false` (preserving the 8 policy-blocked `/api/v1/ai/learning/*` operations until `AI-PRIV-02` / `TD-03` is approved and implemented).
