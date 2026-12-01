# ANDRIL Backend Completion Work Tracker

Repository: `Thulaanchan/Andril-Backend` | Working branch: `Member-5` | Target: `Develop`

> Status definitions: **Implemented** (code present on branch/PR), **Merged** (integrated to `Develop`), **Verified** (mandatory CI + PostgreSQL/offline QA passed). Never count pending, mocked, or dormant functionality as operational.

---

## Verified Checkpoint

- **`Develop` HEAD:** `4243897fde3243cdeb9a426027a8c44521b50d3e` (PR `#835` merged cleanly)
- **PR `#833` Verification:** Candidate `a59ce09` -> 8/8 hosted PR checks passed (`M2 Postgres 143/143`, `M5 Social Postgres 250/250`, `Gallery`, `Map`, `Offline 1245 pass / 995 skip`, `Secrets`, `Build`); 5/5 post-merge `Develop` CI workflows passed (`46750020606`, `46750020665`, `46750020788`, `46750021038`, `46750020635`).
- **PR `#834` Verification (Workstream A `T01..T10`):** Final recovery commit `863ada2` -> 8/8 hosted PR checks passed (`report`, `offline`, `gallery-postgres`, `map-postgres`, `social-questionnaire-postgres 253/253`, `build-and-test`, `postgres 143/143`, `secrets`); 5/5 post-merge `Develop` CI workflows passed (`46759435777`, `46759435764`, `46759435778`, `46759435663`, `46759435730`).
- **PR `#835` Verification (Workstream B `T11..T15` / `B02-T16..T20`):** Final recovery commit `e96170a` -> 8/8 hosted PR checks passed (`report`, `offline`, `gallery-postgres`, `map-postgres`, `social-questionnaire-postgres 255/255`, `build-and-test`, `postgres 143/143`, `secrets`); 5/5 post-merge `Develop` CI workflows passed (`46765712421`, `46765712352`, `46765712376`, `46765712238`, `46765712253`).
- **Preserved External State:** External PR `#827` untouched; `B02-T02` (`Develop` branch protection/ruleset governance) retained; 3 unstaged UTF-8 BOM-only working-tree files (`AdminModulePermissionHandler.cs`, `AdminPermissionHandler.cs`, `ModerationReportSubmissionServiceTests.cs`) excluded from commits.

---

## Batch 02 Legacy Ledger (`B02-T01 .. B02-T20`)

| Batch 02 ID | Scope | Implemented | Merged | Verified | PR / SHA / QA Evidence |
| --- | --- | --- | --- | --- | --- |
| `B02-T01..T09` | Encoding fix, audit recovery, `Workstream A` (`TrustedProfileExecutionContracts`, `PostgresTrustedProfileTransactionExecutor`, `HobbiesC04`, `CurrentLearningOwnerBoundary`) (`B02-T02` retained governance blocker) | Yes (`T02` Blocked) | Yes (`T02` No) | Yes (`T02` No) | PR `#830`–`#832` (`f15ae674135ed610055be9ea8b67ca4eab7697f3`), 8/8 + 5/5 post-merge CI |
| `B02-T10..T15` | DB privilege revocations, RLS hardening & restricted-role PG tests (`Gallery`, `Map`/`FlightPoints`, `Accounts`, `Economy`/Entitlements) + manifests | Yes | Yes | Yes | PR `#833` (`a59ce09` -> `048fb8f9f09f1ac16793b53704b0528520dd807b`), 8/8 + 5/5 post-merge CI (`M2 143/143`, `M5 250/250`) |
| `B02-T16..T20` | Mapped to Next-30 Workstream B (`T11`–`T15`) | Yes | Yes | Yes | PR `#835` (`e96170a` -> `4243897fde3243cdeb9a426027a8c44521b50d3e`), 8/8 + 5/5 post-merge CI (`M2 143/143`, `M5 255/255`) |

---

## Next 30 Tasks Register (`T01 .. T30`)

### Workstream A — P0 Three-Module Home Admission (`T01 .. T10`)

| Task | Scope | Dependencies | Impl | Merged | Verified | Evidence / Notes |
| --- | --- | --- | --- | --- | --- | --- |
| `T01` | Authoritative admission baseline audit | `048fb8f` | Yes | Yes | Yes | Mapped holds in `OnboardingContracts.cs`, `OnboardingStatusService.cs`, `ProfileContracts.cs`, `andril-api.v1.yaml` |
| `T02` | Canonical three-module admission orchestration (`ModuleHomeAdmissionService`, `IModuleHomeStandingAndLifecycleReader`) | `T01`, PR `#831`/`#832` | Yes | Yes | Yes | `src/Andril.Common/Accounts/Onboarding/ModuleHomeAdmissionContracts.cs` |
| `T03` | Learning Home admission (`Learning Setup` skill + goal + catalogue + canonical profile + active standing/lifecycle) | `T02` | Yes | Yes | Yes | `PostgresLearningSetupCompletionReader` (`andril_learning` + `LearningCataloguePersistence.ReadForTransaction`) |
| `T04` | Hobbies Home admission (`Hobbies C04` profile + active standing/lifecycle; no Gallery/Map/Club/FlightPoints gate) | `T02` | Yes | Yes | Yes | `HobbiesC04ProfileCompletionAuthority.EvaluateC04Profile` |
| `T05` | Social Home admission (18+ adult eligibility, opt-in, policies, active standing/lifecycle, optional questionnaire excluded) | `T02` | Yes | Yes | Yes | `PrivateProfileCompletionReader` + `ModuleHomeAdmissionService` |
| `T06` | Lifecycle & onboarding integration (`OnboardingContracts`, `OnboardingStatusService`, `PostgresModuleHomeStandingAndLifecycleReader`) | `T02..T05` | Yes | Yes | Yes | Supports all 3 modules uniformly + post-await revalidation |
| `T07` | Admission security & revocation (unauthenticated, unconfirmed, suspended, inactive lifecycle, underage, missing opt-in, missing Learning setup, cross-module) | `T02..T06` | Yes | Yes | Yes | `OnboardingEndpointTests` + `ThreeModuleHomeAdmissionPostgresTests` |
| `T08` | Admission API & OpenAPI (`GET /api/v1/onboarding/status`, `GET /api/v1/onboarding/modules/{module}/admission`, `andril-api.v1.yaml`) | `T06` | Yes | Yes | Yes | `enum: [false]` hold removed cleanly; `M2ApiInventoryAcceptanceTests` & `OnboardingEndpointTests` verified |
| `T09` | Integrated admission acceptance (`UnitTests`, `SecurityTests`, `M2 143/143`, `M5 253/253`) | `T01..T08` | Yes | Yes | Yes | Hosted 8/8 checks passed on PR `#834` (`863ada2`) |
| `T10` | Workstream A PR publication, merge, post-merge CI & M2 handover | `T09` | Yes | Yes | Yes | Merged PR `#834` -> `5f9a34363b0b8693534b4752f57c498c773c0f18`; 5/5 post-merge CI green |

### Workstream B — Remaining Batch 02 (`T11 .. T15`)

| Task | Legacy ID | Scope | Impl | Merged | Verified | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| `T11` | `B02-T16` | Gallery runtime composition (`AddVerifiedHobbiesGallery` / `MapVerifiedHobbiesGallery` + `HobbiesRlsTransactionInterceptor`) | Yes | Yes | Yes | PR `#835` (`4243897`); opt-in via `Hobbies:Gallery:Enabled` + `RuntimeRole`; reuses `AccountBackedGalleryActorResolver` |
| `T12` | `B02-T17` | Map runtime composition (`AddVerifiedHobbiesMap` / `MapVerifiedHobbiesMap` + `PostgresMapAttractionAccessReader`), no header/`sub`/precision shortcuts | Yes | Yes | Yes | PR `#835` (`4243897`); `DenyAll` media/visibility defaults preserved |
| `T13` | `B02-T18` | Licensed `ProfilePhotoProcessor` integration (`SixLaborsLicenseFile` / `SixLaborsLicenseKey` + `ProfilePhotos:Enabled` + `ProfilePhotos:ProcessorApproved`) | Yes | Yes | Yes | Conditional project ref + `ANDRIL_PROFILE_PHOTO_PROCESSOR`; `UnavailableProfilePhotos` fail-closed default preserved |
| `T14` | `B02-T19` | Secure API registrations & OpenAPI contract parity (`Program.cs`, `M2OpenApiServiceCollectionExtensions`, `andril-api.v1.yaml`) | Yes | Yes | Yes | Default unconfigured startup operation counts unchanged; Hobbies runtime endpoints documented in `andril-api.v1.yaml` |
| `T15` | `B02-T20` | Integrated Batch 02 acceptance & completion reconciliation | Yes | Yes | Yes | PR `#835` (`e96170a` -> `4243897`), 8/8 PR checks (`M2 143/143`, `M5 255/255`) + 5/5 post-merge CI green |

### Workstream C — Shared Core Auth & Account Lifecycle (`T16 .. T22`)

| Task | Scope | Impl | Merged | Verified | Notes |
| --- | --- | --- | --- | --- | --- |
| `T16` | Auth/session bugfix (`SupabaseIdentityServiceCollectionExtensions` `isDevelopment` fix) | Yes | PR Queued | Local QA Passed | Fixes `AllowLoopbackQaIssuer` propagation as `isDevelopment`; passes host env explicitly |
| `T17` | Session verification & self-revocation (`AccountSessionRuntimeExtensions`: `/api/v1/account/sessions/current`, `/revoke`) | Yes | PR Queued | Local QA Passed | Uses `IProviderCurrentSessionReader` + `PostgresAuthorityRegistry.ApplySessionAsync` |
| `T18` | Account owner lifecycle opt-in wiring (`AccountLifecycleRuntimeExtensions`: `/api/v1/account/lifecycle`) | Yes | PR Queued | Local QA Passed | Reuses `LiveAccountOwnerLifecycleAuthority` + `ActiveAccountOwnerFilter` |
| `T19` | Real-DB module lifecycle runtime (`PostgresModuleLifecycleRuntimeStore` + `/api/v1/account/modules/*`) | Yes | PR Queued | Pending CI PG | Enforces active owner standing, `Idempotency-Key`, `account_module_lifecycle_receipts` & `audit` |
| `T20` | Profile privacy runtime (`AccountPrivacyAndLocationRuntimeExtensions` + `UserPrivacySettingsRepository` outer-tx reuse) | Yes | PR Queued | Pending CI PG | Enforces active standing + `andril.subject`/`andril.account` RLS |
| `T21` | Profile location runtime & additional photos safety boundary | Yes | PR Queued | Pending CI PG | Runs inside `ITrustedProfileTransactionExecutor` + RLS; additional photos fail-closed `503` without approved storage |
| `T22` | Workstream C integrated acceptance (`SecurityTests`, `ArchitectureTests`, `WorkstreamCLifecycleAndPrivacyPostgresTests`) | Yes | PR Queued | Local QA Passed | `SecurityTests` `2049/2049`, `ArchitectureTests` `43/43`, `M5` PG `66` queued in CI |

### Workstream D — Wallet, Payments & Premium (`T23 .. T30`)

- `T23..T30`: Queued immediately after Workstream C merge. Key audited items: `Phase04FinancialStore` reconciliation, wallet balance/ledger, server payment event idempotency/reconciliation, `premium_coverages` / `premium_entitlements` parity, subscription lifecycle & gifting/transfers (preserving genuine unresolved commercial/PSP credential boundaries).

---

## Predicted Failure Risks, Automatically Resolved Failures & Prevention Log

- **Workstream A (`T02..T09`) Resolved Failure (`SecurityTests` 17 `503` failures):**
  - *Root cause:* Injecting `IHobbiesC04ProfileCompletionAuthority` into `ModuleHomeAdmissionService` pulled `ITrustedProfileTransactionExecutor` -> eager `AccountsDbContext` into `OnboardingController` during mocked `AuthenticationFactory` HTTP tests lacking `ConnectionStrings:AndrilAccounts`.
  - *Correction:* Extracted shared static `HobbiesC04ProfileCompletionAuthority.EvaluateC04Profile(...)` and resolved `AccountsDbContext` lazily inside `PostgresModuleHomeStandingAndLifecycleReader` / `PostgresLearningSetupCompletionReader` only during real DB execution.
  - *Verification:* `Andril.SecurityTests` `2042/2042` passed (`0` failed), `Andril.UnitTests` `7580/7580` passed (`0` failed).
- **PR `#834` Hosted CI Recovery (`8dcd0c2` -> `90c8cfc` -> `863ada2`):**
  - *Root causes:* (1) `member-03-map-qa.ps1` requires `requiredM2.Count == 143` (moved 3 new `ThreeModuleHomeAdmissionPostgresTests` FQDNs into `member-05-runtime-required-db-tests.txt` + `offlineOnlySkips`); (2) `MainApplicationWalletRuntimeTests` & `FinancialAuthorityHttpPostgresTests` hardcoded `24 : 23` operations before `/api/v1/onboarding/modules/{module}/admission` (`25 : 24`); (3) `PostgresLearningSetupCompletionReader` queried `LearningCataloguePersistence.ReadForTransaction` before checking empty `Selections`/`Goals`, and `ThreeModuleHomeAdmissionPostgresTests:94` unwrapped `ActionResult<ModuleHomeAdmissionResponse>.Result`.
  - *Verification:* All 8/8 hosted checks + 5/5 post-merge `Develop` CI runs passed at `5f9a34363b0b8693534b4752f57c498c773c0f18`.

---

## M2 Admission Handover (`Finalized — PR #834 Merged at 5f9a34363b0b8693534b4752f57c498c773c0f18`)

- **Approved Routes:**
  - `GET /api/v1/onboarding/status` -> `OnboardingStatus` (`nextStep`, `progress.*`, `selectedModule`, `blockingDependency`, `onboardingComplete`, `moduleHomeAuthorized`)
  - `GET /api/v1/onboarding/modules/{module}/admission` (`module` in `learning|hobbies|social`) -> `ModuleHomeAdmissionResponse` (`module`, `admitted`, `onboardingComplete`, `moduleHomeAuthorized`, `nextStep`, `blockingDependency`)
- **Authorization Rules:** All responses `Cache-Control: no-store`, JWT + confirmed email + active `account_owner_states` + active `account_module_lifecycles` + module prerequisites + canonical profile + module evidence (`Learning`: persisted skill+goal against active published catalogue; `Hobbies`: C04 profile without requiring Gallery/Map/Club/FlightPoints; `Social`: 18+ opt-in without requiring questionnaire). No internal `accountId`/`profileId` exposed in response payloads.
- **Required Frontend Notes (documented without modifying frontend source):** Remove client-side hardcoding expecting `moduleHomeAuthorized === false`; handle `nextStep` values `activate_module`, `reactivate_module`, `create_private_profile`, `complete_module_setup`, `onboarding_complete`, `account_restricted`; read `/api/v1/onboarding/modules/{module}/admission` for per-module entry verification rather than caching local flags.
