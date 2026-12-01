# ANDRIL Backend Completion Work Tracker

Repository: `Thulaanchan/Andril-Backend` | Working branch: `Member-5` | Target: `Develop`

> Status definitions: **Implemented** (code present on branch/PR), **Merged** (integrated to `Develop`), **Verified** (mandatory CI + PostgreSQL/offline QA passed). Never count pending, mocked, or dormant functionality as operational.

---

## Verified Checkpoint

- **`Develop` HEAD:** `048fb8f9f09f1ac16793b53704b0528520dd807b` (PR `#833` merged cleanly)
- **PR `#833` Verification:** Candidate `a59ce09` -> 8/8 hosted PR checks passed (`M2 Postgres 143/143`, `M5 Social Postgres 250/250`, `Gallery`, `Map`, `Offline 1245 pass / 995 skip`, `Secrets`, `Build`); 5/5 post-merge `Develop` CI workflows passed (`46750020606`, `46750020665`, `46750020788`, `46750021038`, `46750020635`).
- **Preserved External State:** External PR `#827` untouched; `B02-T02` (`Develop` branch protection/ruleset governance) retained; 3 unstaged UTF-8 BOM-only working-tree files (`AdminModulePermissionHandler.cs`, `AdminPermissionHandler.cs`, `ModerationReportSubmissionServiceTests.cs`) excluded from commits.

---

## Batch 02 Legacy Ledger (`B02-T01 .. B02-T20`)

| Batch 02 ID | Scope | Implemented | Merged | Verified | PR / SHA / QA Evidence |
| --- | --- | --- | --- | --- | --- |
| `B02-T01..T09` | Encoding fix, audit recovery, `Workstream A` (`TrustedProfileExecutionContracts`, `PostgresTrustedProfileTransactionExecutor`, `HobbiesC04`, `CurrentLearningOwnerBoundary`) (`B02-T02` retained governance blocker) | Yes (`T02` Blocked) | Yes (`T02` No) | Yes (`T02` No) | PR `#830`–`#832` (`f15ae674135ed610055be9ea8b67ca4eab7697f3`), 8/8 + 5/5 post-merge CI |
| `B02-T10..T15` | DB privilege revocations, RLS hardening & restricted-role PG tests (`Gallery`, `Map`/`FlightPoints`, `Accounts`, `Economy`/Entitlements) + manifests | Yes | Yes | Yes | PR `#833` (`a59ce09` -> `048fb8f9f09f1ac16793b53704b0528520dd807b`), 8/8 + 5/5 post-merge CI (`M2 143/143`, `M5 250/250`) |
| `B02-T16..T20` | Mapped to Next-30 Workstream B (`T11`–`T15`) | Pending | No | No | Queued immediately after Workstream A (`T01`–`T10`) |

---

## Next 30 Tasks Register (`T01 .. T30`)

### Workstream A — P0 Three-Module Home Admission (`T01 .. T10`)

| Task | Scope | Dependencies | Impl | Merged | Verified | Evidence / Notes |
| --- | --- | --- | --- | --- | --- | --- |
| `T01` | Authoritative admission baseline audit | `048fb8f` | Yes | Pending | Pending | Mapped holds in `OnboardingContracts.cs`, `OnboardingStatusService.cs`, `ProfileContracts.cs`, `andril-api.v1.yaml` |
| `T02` | Canonical three-module admission orchestration (`ModuleHomeAdmissionService`, `IModuleHomeStandingAndLifecycleReader`) | `T01`, PR `#831`/`#832` | Yes | Pending | Pending | `src/Andril.Common/Accounts/Onboarding/ModuleHomeAdmissionContracts.cs` |
| `T03` | Learning Home admission (`Learning Setup` skill + goal + catalogue + canonical profile + active standing/lifecycle) | `T02` | Yes | Pending | Pending | `PostgresLearningSetupCompletionReader` (`andril_learning` + `LearningCataloguePersistence.ReadForTransaction`) |
| `T04` | Hobbies Home admission (`Hobbies C04` profile + active standing/lifecycle; no Gallery/Map/Club/FlightPoints gate) | `T02` | Yes | Pending | Pending | `HobbiesC04ProfileCompletionAuthority.EvaluateC04Profile` |
| `T05` | Social Home admission (18+ adult eligibility, opt-in, policies, active standing/lifecycle, optional questionnaire excluded) | `T02` | Yes | Pending | Pending | `PrivateProfileCompletionReader` + `ModuleHomeAdmissionService` |
| `T06` | Lifecycle & onboarding integration (`OnboardingContracts`, `OnboardingStatusService`, `PostgresModuleHomeStandingAndLifecycleReader`) | `T02..T05` | Yes | Pending | Pending | Supports all 3 modules uniformly + post-await revalidation |
| `T07` | Admission security & revocation (unauthenticated, unconfirmed, suspended, inactive lifecycle, underage, missing opt-in, missing Learning setup, cross-module) | `T02..T06` | Yes | Pending | Pending | `OnboardingEndpointTests` + `ThreeModuleHomeAdmissionPostgresTests` |
| `T08` | Admission API & OpenAPI (`GET /api/v1/onboarding/status`, `GET /api/v1/onboarding/modules/{module}/admission`, `andril-api.v1.yaml`) | `T06` | Yes | Pending | Pending | `enum: [false]` hold removed cleanly; `M2ApiInventoryAcceptanceTests` & `OnboardingEndpointTests` verified |
| `T09` | Integrated admission acceptance (`UnitTests` `7580/7580`, `SecurityTests` `2042/2042`, `M2` PG manifest `146`) | `T01..T08` | Yes | Pending | Pending (CI queued) | Hosted M2/M5 PostgreSQL verification next |
| `T10` | Workstream A PR publication, merge, post-merge CI & M2 handover | `T09` | In Progress | No | No | Publication queued |

### Workstream B — Remaining Batch 02 (`T11 .. T15`)

| Task | Legacy ID | Scope | Impl | Merged | Verified | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| `T11` | `B02-T16` | Gallery runtime composition (`AddVerifiedHobbiesGallery` / `MapVerifiedHobbiesGallery`) | Pending | No | No | Reuses `AccountBackedGalleryActorResolver` |
| `T12` | `B02-T17` | Map runtime composition (`AddVerifiedHobbiesMap` / `MapVerifiedHobbiesMap`), remove header/sub/accuracy shortcuts | Pending | No | No | Reuses `AccountBackedMapCaptureSessionAccessReader` |
| `T13` | `B02-T18` | Licensed `ProfilePhotoProcessor` integration (`SixLaborsLicenseFile` / `SixLaborsLicenseKey` gated) | Pending | No | No | Fail-closed `UnavailableProfilePhotos` preserved when unlicensed |
| `T14` | `B02-T19` | Secure API registrations & OpenAPI contract parity | Pending | No | No | Next after Workstream A merge |
| `T15` | `B02-T20` | Integrated Batch 02 acceptance & completion reconciliation | Pending | No | No | Next after `T11..T14` |

### Workstream C — Shared Core Auth & Account Lifecycle (`T16 .. T22`) & Workstream D — Wallet, Payments & Premium (`T23 .. T30`)

- `T16..T22`: Queued after Workstream B (`T15`). Key audited items: Supabase session sync/revocation, account owner standing initialization/restoration, module lifecycle runtime endpoints, profile privacy/location enforcement, restriction & deletion cascade.
- `T23..T30`: Queued after Workstream C (`T22`). Key audited items: `Phase04FinancialStore` reconciliation, wallet balance/ledger, server payment event idempotency/reconciliation, `premium_coverages` / `premium_entitlements` parity, subscription lifecycle & gifting/transfers (preserving genuine unresolved commercial/PSP credential boundaries).

---

## Predicted Failure Risks, Automatically Resolved Failures & Prevention Log

- **Workstream A (`T02..T09`) Resolved Failure (`SecurityTests` 17 `503` failures):**
  - *Root cause:* Injecting `IHobbiesC04ProfileCompletionAuthority` into `ModuleHomeAdmissionService` pulled `ITrustedProfileTransactionExecutor` -> eager `AccountsDbContext` into `OnboardingController` during mocked `AuthenticationFactory` HTTP tests lacking `ConnectionStrings:AndrilAccounts`.
  - *Correction:* Extracted shared static `HobbiesC04ProfileCompletionAuthority.EvaluateC04Profile(...)` and resolved `AccountsDbContext` lazily inside `PostgresModuleHomeStandingAndLifecycleReader` / `PostgresLearningSetupCompletionReader` only during real DB execution.
  - *Verification:* `Andril.SecurityTests` `2042/2042` passed (`0` failed), `Andril.UnitTests` `7580/7580` passed (`0` failed).
- **OpenAPI / M2 Inventory Prevention:** Adding `[HttpGet("modules/{module}/admission")]` on `OnboardingController` kept exact 1:1 parity with `M2ApiInventoryAcceptanceTests.DefaultM2RuntimeAndOpenApiMatchAndDraftOperationsRemainAbsent`.

---

## M2 Admission Handover (`Draft — pending PR #834 merge & CI SHAs`)

- **Approved Routes:**
  - `GET /api/v1/onboarding/status` -> `OnboardingStatus` (`nextStep`, `progress.*`, `selectedModule`, `blockingDependency`, `onboardingComplete`, `moduleHomeAuthorized`)
  - `GET /api/v1/onboarding/modules/{module}/admission` (`module` in `learning|hobbies|social`) -> `ModuleHomeAdmissionResponse` (`module`, `admitted`, `onboardingComplete`, `moduleHomeAuthorized`, `nextStep`, `blockingDependency`)
- **Authorization Rules:** All responses `Cache-Control: no-store`, JWT + confirmed email + active `account_owner_states` + active `account_module_lifecycles` + module prerequisites + canonical profile + module evidence (`Learning`: persisted skill+goal against active published catalogue; `Hobbies`: C04 profile without requiring Gallery/Map/Club/FlightPoints; `Social`: 18+ opt-in without requiring questionnaire). No internal `accountId`/`profileId` exposed in response payloads.
- **Required Frontend Notes (documented without modifying frontend source):** Remove client-side hardcoding expecting `moduleHomeAuthorized === false`; handle `nextStep` values `activate_module`, `reactivate_module`, `create_private_profile`, `complete_module_setup`, `onboarding_complete`, `account_restricted`; read `/api/v1/onboarding/modules/{module}/admission` for per-module entry verification rather than caching local flags.
