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
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:FinancialSessionAuthorityWriter" "Host=localhost;Port=5432;Database=andril_dev;Username=<APPROVED_SESSION_WRITER_ROLE>;Password=<LOCAL_PASSWORD>"
dotnet user-secrets --project src/Andril.API set "ConnectionStrings:FinancialSessionRevisionReader" "Host=localhost;Port=5432;Database=andril_dev;Username=<APPROVED_READ_ROLE>;Password=<LOCAL_PASSWORD>"

# Non-production Supabase Auth project
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:ProjectUrl" "https://<YOUR_DEV_PROJECT>.supabase.co"
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:SigningAlgorithm" "<APPROVED_ES256_OR_RS256>"
dotnet user-secrets --project src/Andril.API set "SupabaseAuth:Audience" "authenticated"
dotnet user-secrets --project src/Andril.API set "SupabaseIdentity:PublishableKey" "<YOUR_DEV_PUBLISHABLE_KEY>"
```

`AccountSessions:Enabled` also requires an authorized provider-current-session
projection for `GET /api/v1/account/sessions/current`. Provision the approved
`FinancialAuthority:ProviderSessionProjection` (`schema.function`) and set
`FinancialAuthority:ProviderIssuer` to the exact derived issuer
(`https://<YOUR_DEV_PROJECT>.supabase.co/auth/v1`).
The projection must report current provider session standing; a JWT or a local
session row is not a substitute. Without it, session standing fails closed.
`GET /api/v1/account/sessions/current` also reads the local authority revision
through `ConnectionStrings:FinancialSessionRevisionReader`. The approved
revision-reader role needs `USAGE` on `andril_identity` and
`andril_security_authority`, and `SELECT` on `andril_identity.accounts` and
`andril_security_authority.sessions`. It must have no table DML, authority
writer execution, superuser/BYPASSRLS/CREATEDB/CREATEROLE flags, or ownership
of protected tables. The additive `SessionRevisionAccountReadPolicy` migration
allows subject-scoped account resolution only while the reader transaction
sets `andril.authority_read=session`. Provision the role and grants through the authorized
database bootstrap identity after migrations; use a separate credential from
the session writer. Non-loopback database connections require `SSL Mode=VerifyFull`.
The protected current-session response returns the stored `revision` only when
provider standing and the owned local session are both valid. Flutter uses
that revision for its compare-and-swap revocation request.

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

Visual Studio users can instead select the **TeamIntegration** launch profile after configuring the approved local secrets. The equivalent CLI is:

```powershell
dotnet run --project src/Andril.API --launch-profile TeamIntegration
```

The ordinary http/https profiles intentionally retain minimal runtime registration; they do not silently activate database or provider features. Their Swagger contract reference still shows all checked-in contracts.

Options:
- `-DryRun` — verifies `appsettings.TeamIntegration.json` and prints ports/URLs without starting Kestrel.
- `-BindLan` — binds Kestrel to `0.0.0.0:5080` and `0.0.0.0:7080` for physical mobile device testing.

### Standard Local Endpoints

| Surface | URL | Notes |
| --- | --- | --- |
| HTTP API | `http://localhost:5080` | Standard local HTTP port |
| HTTPS API | `https://localhost:7080` | Standard local HTTPS port |
| Swagger contract reference | `https://localhost:7080/swagger` | All six versioned definitions; read-only, loopback only |
| Runtime Swagger (Try it out) | `https://localhost:7080/swagger/runtime` | Registered operations only; loopback only |
| Canonical inventory | `https://localhost:7080/openapi/contracts/api-inventory.v1.json` | Intended runtime and policy-blocked operations; documentation only |
| OpenAPI JSON | `https://localhost:7080/openapi/v1.json` | Loopback (`localhost`) only; reflects active runtime config |
| Health | `https://localhost:7080/health` | Liveness check |
| Readiness | `https://localhost:7080/health/ready` | Subsystem readiness (no secrets exposed) |

After startup, verify the trusted HTTPS connection and readiness without
disabling certificate checks:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Test-AndrilBackendConnection.ps1
```

To verify all 15 mandatory runtime keys (without displaying secret values) or run the automated startup + OpenAPI + readiness acceptance sequence in one command:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Test-AndrilRuntimeConfig.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Invoke-AndrilPostConfigAcceptance.ps1
```

For a shared hosted endpoint, pass its approved HTTPS origin with `-BaseUrl`.
Swagger verification runs only for the local `localhost` origin. The verifier compares each expected method/path with generated runtime OpenAPI, reports the exact missing operations, and fails if any are absent. It then verifies readiness. A default minimal clone may show every contract in the reference while failing the full-runtime check; select TeamIntegration and provision required configuration. Learning AI policy-blocked operations are not required or activated.

---

## 5. Frontend Integration Configuration

### Flutter (Android Emulator)
`AppConfig` and `AndrilApiClient` require an HTTPS API origin. Use a non-production
backend endpoint with a certificate chain trusted by the Flutter client and a
certificate name matching the configured host. For the loopback backend, forward
the HTTPS port:

```powershell
adb reverse tcp:7080 tcp:7080
```

Set `ANDRIL_API_BASE_URL=https://localhost:7080` with `--dart-define` or a local
`--dart-define-from-file`. The backend's default .NET development certificate is
trusted on the Windows host only after `dotnet dev-certs https --trust`; this does
**not** establish trust on an Android emulator. Provision a local development CA
and a `localhost` server certificate, then configure Kestrel to use its private-key
PFX through local secrets/environment configuration. Supply the **public PEM CA
certificate** to Flutter as base64 in `ANDRIL_LOCAL_BACKEND_CA_PEM_B64` through
local Dart defines. The native Dio transport adds that CA to its trusted roots
only for a debug development build using the configured HTTPS origin; certificate chain
and hostname validation remain active. Android's user certificate store and
network security configuration alone do not reliably configure Dart's
`HttpClient`. Keep the CA private key, PFX and password outside Git. Do not use
a certificate-error callback or cleartext exception.
Trust the public CA in the host operating system's development trust store as
well, so the connection verifier and Admin browser can validate the same chain.
Generate separate server certificates with DNS or IP subject alternative names
that match each device-facing URL. Never distribute the CA private key.

Set Kestrel's `Kestrel:Certificates:Default:Path` and
`Kestrel:Certificates:Default:Password` in local user secrets or environment
configuration before running the standard startup script. The public CA define
can be generated from the PEM file with PowerShell:

```powershell
[Convert]::ToBase64String([IO.File]::ReadAllBytes('<absolute-public-CA-PEM-path>'))
```

An approved non-production HTTPS deployment with a publicly trusted certificate
is also suitable; configure its exact HTTPS origin in `ANDRIL_API_BASE_URL`.

### Flutter (Physical Mobile Device on LAN)
1. Start the backend with LAN binding:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Start-AndrilTeamBackend.ps1 -BindLan
   ```
2. Allow inbound TCP `7080` **only for your private local subnet** in Windows Defender Firewall (never expose to public networks).
3. Use a certificate whose subject alternative name matches the device-facing DNS name and point the Flutter app to `https://<YOUR_PC_LAN_DNS_NAME>:7080`. An IP URL requires that exact IP in the certificate's IP subject alternative names. For debug development, supply the issuing public CA through `ANDRIL_LOCAL_BACKEND_CA_PEM_B64`; shared hosted environments should use a publicly trusted certificate.
4. Note: `/swagger` and `/openapi/*` remain restricted to loopback `localhost` even with `-BindLan`.

### Angular Admin (`localhost:4200`)
- `src/Andril.API/appsettings.TeamIntegration.json` enables `Cors:AllowedOrigins` for:
  - `http://localhost:4200`
  - `https://localhost:4200`
- CORS (`AndrilTeamCors`) is active only when `Cors:AllowedOrigins` contains
  explicit origins. Development additionally permits `http://localhost:4200`;
  hosted environments require HTTPS origins. Configure the exact authorized
  Angular origin in the deployment environment; wildcard, path-bearing and
  credential-bearing values are rejected. `AllowCredentials()` remains scoped
  to that exact list for SignalR and authenticated calls.

---

## 6. Security & Policy Boundaries

- Authentication, module isolation, PostgreSQL RLS, Admin MFA, privacy gates, and fail-closed external providers remain **fully enforced**.
- `Learning:AiHistory:Enabled` and `Learning:AiRuntime:Enabled` remain `false` (preserving the 8 policy-blocked `/api/v1/ai/learning/*` operations until `AI-PRIV-02` / `TD-03` is approved and implemented).

## 7. Runtime acceptance (not just contract visibility)

The canonical target is **212 unique registered HTTP method/path pairs**. The
eight policy-blocked Learning AI operations remain excluded. The combined photo
contract uses `photoId` for POST and GET; runtime uses `requestId` (POST) and
`uploadId` (GET). The verifier reconciles only those two exact aliases. The full economy
runtime owns the wallet route; the standalone Development wallet registration
must not duplicate it.

Run the exact inventory regression in CI (synthetic local configuration; test
host suppresses application hosted services only to inspect route composition).
This test does not connect to a real database or establish provider readiness:

```powershell
dotnet test .\tests\Andril.SecurityTests\Andril.SecurityTests.csproj --filter FullyQualifiedName~TeamRuntimeInventoryTests
```

For a configured non-production host with applied migrations and restricted
roles, run the normal startup script (all startup checks remain enabled), then:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\development\Test-AndrilBackendConnection.ps1
```

A complete runtime route inventory and core readiness are necessary but not
sufficient for operational acceptance. Record separate authenticated positive
and negative end-to-end evidence per operation using owned synthetic profiles,
provider sandbox evidence where required, and approved test ledgers. Do not
blindly replay mutation routes or use real payment, private user, or production
data. Record unavailable providers and migration/role failures as blockers.
