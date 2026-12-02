# ANDRIL Backend Completion Work Tracker

Repository: `Thulaanchan/Andril-Backend` | Working branch: `Member-5` | Target: `Develop`

> Status definitions: **Implemented** (code present on branch/PR), **Merged** (integrated to `Develop`), **Verified** (mandatory CI + PostgreSQL/offline QA passed). Never count pending, mocked, or dormant functionality as operational.

---

## Verified Checkpoint

- **`Develop` HEAD (Batch 02 Closure / Batch 03 Baseline):** `d9353f7b3b731c4d8ee7006c0778d52ee27113f4` (PR `#837` merged cleanly)
- **PR `#833` Verification:** Candidate `a59ce09` -> 8/8 hosted PR checks passed (`M2 Postgres 143/143`, `M5 Social Postgres 250/250`, `Gallery`, `Map`, `Offline 1245 pass / 995 skip`, `Secrets`, `Build`); 5/5 post-merge `Develop` CI workflows passed (`46750020606`, `46750020665`, `46750020788`, `46750021038`, `46750020635`).
- **PR `#834` Verification (Workstream A `T01..T10`):** Final recovery commit `863ada2` -> 8/8 hosted PR checks passed (`report`, `offline`, `gallery-postgres`, `map-postgres`, `social-questionnaire-postgres 253/253`, `build-and-test`, `postgres 143/143`, `secrets`); 5/5 post-merge `Develop` CI workflows passed (`46759435777`, `46759435764`, `46759435778`, `46759435663`, `46759435730`).
- **PR `#835` Verification (Workstream B `T11..T15` / `B02-T16..T20`):** Final recovery commit `e96170a` -> 8/8 hosted PR checks passed (`report`, `offline`, `gallery-postgres`, `map-postgres`, `social-questionnaire-postgres 255/255`, `build-and-test`, `postgres 143/143`, `secrets`); 5/5 post-merge `Develop` CI workflows passed (`46765712421`, `46765712352`, `46765712376`, `46765712238`, `46765712253`).
- **PR `#836` Verification (Workstream C `T16..T22`):** Final recovery commit `bca542a` -> 8/8 hosted PR checks passed (`report`, `offline`, `gallery-postgres`, `map-postgres`, `social-questionnaire-postgres 257/257`, `build-and-test`, `postgres 143/143`, `secrets`); 5/5 post-merge `Develop` CI workflows passed (`46769729276`, `46769729152`, `46769728852`, `46769729017`, `46769729102`).
- **PR `#837` Verification (Workstream D `T23..T30`):** Commit `f47bf60` -> 8/8 hosted PR checks passed (`M2 143/143`, `M5 259/259`, `Security 2053`, `Architecture 43`); 5/5 post-merge `Develop` CI workflows passed (`46772853956`, `46772854578`, `46772854252`, `46772854615`, `46772853893`).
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
| `T16` | Auth/session bugfix (`SupabaseIdentityServiceCollectionExtensions` `isDevelopment` fix) | Yes | Yes | Yes | PR `#836` (`86cd415`); fixes `AllowLoopbackQaIssuer` propagation |
| `T17` | Session verification & self-revocation (`AccountSessionRuntimeExtensions`: `/api/v1/account/sessions/current`, `/revoke`) | Yes | Yes | Yes | PR `#836` (`86cd415`); uses `IProviderCurrentSessionReader` + `PostgresAuthorityRegistry.ApplySessionAsync` |
| `T18` | Account owner lifecycle opt-in wiring (`AccountLifecycleRuntimeExtensions`: `/api/v1/account/lifecycle`) | Yes | Yes | Yes | PR `#836` (`86cd415`); reuses `LiveAccountOwnerLifecycleAuthority` + `ActiveAccountOwnerFilter` |
| `T19` | Real-DB module lifecycle runtime (`PostgresModuleLifecycleRuntimeStore` + `/api/v1/account/modules/*`) | Yes | Yes | Yes | PR `#836` (`86cd415`); `IOfflineModuleDeactivationStore` + receipts/audit + owner standing check |
| `T20` | Profile privacy runtime (`AccountPrivacyAndLocationRuntimeExtensions` + `UserPrivacySettingsRepository` outer-tx reuse) | Yes | Yes | Yes | PR `#836` (`86cd415`); active standing + `andril.subject`/`andril.account` RLS |
| `T21` | Profile location runtime & additional photos safety boundary | Yes | Yes | Yes | PR `#836` (`86cd415`); `ITrustedProfileTransactionExecutor` + RLS; additional photos fail-closed `503` without approved storage |
| `T22` | Workstream C integrated acceptance (`SecurityTests`, `ArchitectureTests`, `WorkstreamCLifecycleAndPrivacyPostgresTests`) | Yes | Yes | Yes | PR `#836` (`bca542a` -> `86cd415`), 8/8 PR checks (`M2 143/143`, `M5 257/257`) + 5/5 post-merge CI green |

### Workstream D — Wallet, Payments & Premium (`T23 .. T30`)

| Task | Scope | Impl | Merged | Verified | Notes |
| --- | --- | --- | --- | --- | --- |
| `T23` | Wallet, ledger & canonical entitlement account resolution (`EntitlementService` + `IWalletAccountResolver`) | Yes | Yes | Yes | PR `#837` (`d9353f7`); fixes `EntitlementService.GetMyEntitlementAsync` (`sub` vs `accountId` mismatch) |
| `T24` | Economy runtime composition (`EconomyRuntimeExtensions`: `AddVerifiedEconomyRuntime` / `MapVerifiedEconomyRuntime`) | Yes | Yes | Yes | Opt-in via `Economy:Runtime:Enabled`; reuses `LiveFinancialAuthority`, `ApprovedFinancialCatalogue`, `Phase04FinancialStore` |
| `T25` | Payment adapter fail-closed safety (`FailClosedPhase04PaymentAdapter` + `Phase04Purchases`) | Yes | Yes | Yes | Rejects synthetic tokens (`psp_provider_contract` -> `503`) unless real external PSP adapter provided |
| `T26` | Premium entitlement & active coverage alignment (`PostgresEntitlementRepository` outer-tx reuse + `/api/v1/economy/entitlements/me`) | Yes | Yes | Yes | Reconciles `premium_coverages` + `premium_entitlements` without exposing internal `AccountId` |
| `T27` | Module gifting & transfer ledger integrity (`Phase04FinancialStore.SettleAsync`) | Yes | Yes | Yes | Gifts debit sender without crediting spendable recipient coins; lock-ordered transfers prevent deadlocks |
| `T28` | OpenAPI contract parity (`contracts/openapi/andril-api.v1.yaml` + `Program.cs`) | Yes | Yes | Yes | Documents `/api/v1/economy/entitlements/me` & Phase04 routes; unconfigured startup unchanged |
| `T29` | Workstream D security & PostgreSQL concurrency/refund reconciliation tests (`EconomyRuntimeCompositionTests`, `WorkstreamDEconomyRuntimePostgresTests`) | Yes | Yes | Yes | `SecurityTests 2053/2053`, `ArchitectureTests 43/43`, `M2 143/143`, `M5 259/259` |
| `T30` | Workstream D PR publication, merge, post-merge CI & consolidated 30-task completion report | Yes | Yes | Yes | Merged PR `#837` -> `d9353f7b3b731c4d8ee7006c0778d52ee27113f4`; 5/5 post-merge CI green |

---

## Batch 03 Execution Register (`B03-T01 .. B03-T30`)

| Batch 03 ID | Workstream | Scope | Impl | Merged | Verified | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| `B03-T01` | A | Authoritative admission closure (`T23..T30` tracker closure & `B03` registration) | Yes | Yes | Yes | Merged PR `#838` (`960c9ba`) |
| `B03-T02` | A | Three-module lifecycle integration (non-Social starter Social opt-in, cross-module profiles & concurrent revocation) | Yes | Yes | Yes | Merged PR `#838` (`960c9ba`) |
| `B03-T03` | A | Payment provider verification readiness (HMAC-SHA256 replay/skew checks, fail-closed PSP readiness) | Yes | Yes | Yes | Merged PR `#838` (`960c9ba`); external PSP secrets absent |
| `B03-T04` | A | Subscription & refund reconciliation (premium coverage revocation & audit query without inventing clawbacks) | Yes | Yes | Yes | Merged PR `#838` (`960c9ba`) |
| `B03-T05` | A | Deployment & governance readiness (`/health/ready` DB/auth probe + `B02-T02` ruleset package) | Yes | Yes | Yes | Merged PR `#838` (`960c9ba`); external admin preserved |
| `B03-T06` | B | Canonical private storage HTTP/signer/cleanup infrastructure | Yes | Yes | Yes | Merged PR `#839` (`1bdf6eb`) |
| `B03-T07` | B | Private profile-photo runtime hardening & abandoned-photo cleanup reconciliation | Yes | Yes | Yes | Merged PR `#839` (`1bdf6eb`) |
| `B03-T08` | B | Additional profile photos (slots 1..3) least-privilege runtime wiring | Yes | Yes | Yes | Merged PR `#839` (`1bdf6eb`) |
| `B03-T09` | B | Hobbies Gallery private media signed delivery, upload & orphan cleanup | Yes | Yes | Yes | Merged PR `#839` (`1bdf6eb`) |
| `B03-T10` | B | Map contribution private media upload, capture provenance & orphan cleanup | Yes | Yes | Yes | Merged PR `#839` (`1bdf6eb`) |
| `B03-T11` | C | Learning catalogue & setup runtime completeness | Yes | Yes | Yes | Merged PR `#840` (`697cf27`); catalogue, setup, home & curated publication verified |
| `B03-T12` | C | Learning classrooms & people/offer discovery runtime completeness | Yes | Yes | Yes | Merged PR `#840` (`697cf27`); `Classroom` discovery & publication parity verified |
| `B03-T13` | C | Mentorship, Circles & Pacts via Shared Groups integration (`GroupKind.Circle` / bindings) | Yes | Yes | Yes | Merged PR `#840` (`697cf27`); `LearningCircleActivityPersistence` + RLS Shared Group bridge |
| `B03-T14` | C | Learning development tools (CV, Portfolio, Diary, Imports) parity | Yes | Yes | Yes | Merged PR `#840` (`697cf27`); CV, structured sections, PDF, Portfolio, Diary & Imports verified |
| `B03-T15` | C | Learning AI (500-char limit for Free & Premium) & XP read/award boundary | Yes | Yes | Yes | Merged PR `#840` (`697cf27`); `LearningAiRuntimeExtensions` + 500-char cap + fail-closed LLM |
| `B03-T16` | D | Hobbies preferences domain, persistence, RLS & API | Yes | Yes | Yes | Merged PR `#841` (`7f98d0c`); `HobbiesPreferences`, `HobbiesCommunityDbContext`, FORCE RLS & `/api/v1/hobbies/preferences` |
| `B03-T17` | D | Hobbies people discovery & connections (excluding Events) | Yes | Yes | Yes | Merged PR `#841` (`7f98d0c`); `discover_hobby_people`, `hobby_connections` & `/api/v1/hobbies/people` + `/connections` |
| `B03-T18` | D | Hobbies Clubs runtime enforcing C04 completion & zero Event features | Yes | Yes | Yes | Merged PR `#841` (`7f98d0c`); `AddVerifiedHobbiesClubs`, `HobbiesClubC04Options` in `GroupActorContext`/`GroupsPostgresScope` |
| `B03-T19` | D | Map discovery visibility & contribution moderation lifecycle wiring | Yes | Yes | Yes | Merged PR `#841` (`7f98d0c`); `PostgresMapAttractionDiscoveryVisibilityReader` & M6-backed Map moderation/lifecycle runtime |
| `B03-T20` | D | Flight Points producer & ledger endpoints strictly separate from XP & Coins | Yes | Yes | Yes | Merged PR `#841` (`7f98d0c`); `FlightPointsRewardProducerService` (+5/+10) & `/api/v1/hobbies/flight-points/*` |
| `B03-T21` | E | Dating eligibility/discovery (`social`, 18+, explicit opt-in) runtime verification | Yes | In Progress | Pending CI | `SocialExplicitEligibilityProjection` + `PostgresSocialMatchingEvidenceReader`/`Provider` |
| `B03-T22` | E | Personality Smart Matching optionality & config/runtime parity | Yes | In Progress | Pending CI | `EnablePersonality` optionality verified; Home stays independent of questionnaire |
| `B03-T23` | E | Likes, matches, unmatch, block & Social abuse reporting runtime | Yes | In Progress | Pending CI | `SocialAbuseReporting`, `PostgresSocialAbuseReportRepository`, `/api/v1/social/safety/reports` |
| `B03-T24` | E | Shared Groups runtime & lifecycle/dormancy completeness | Yes | In Progress | Pending CI | `FixLearningApplicantProfileEvidence` (`FORCE RLS` host review) + deletion hold preserved |
| `B03-T25` | E | Contextual AI consent/revocation readiness (confirming zero AI Document Discovery) | Yes | In Progress | Pending CI | `SocialContextualAiRuntimeExtensions` + `PostgresSocialConsentTransactionAuthority`; fail-closed dispatch |
| `B03-T26` | F | Persistent Chat runtime wiring behind verified opt-in & authorization | Pending | No | No | Preserves RLS & participant bounds |
| `B03-T27` | F | MoodTone validation & realtime SignalR hub composition | Pending | No | No | Unapproved Social MoodTone remains fail-closed |
| `B03-T28` | F | Notifications runtime PostgreSQL repository & fail-closed push dispatch | Pending | No | No | Keeps FCM/APNs fail-closed when unconfigured |
| `B03-T29` | F | Calling/streaming & safety moderation human-review integration | Pending | No | No | Zero fake LiveKit/LLM/FCM/APNs connectivity |
| `B03-T30` | F | Comprehensive Batch 03 acceptance, metric recalculation & consolidated report | Pending | No | No | Final CI + `M1..M6` reconciliation |

---

## Retained External & Business Blockers (Not Fabricated)

1. **`B02-T02` (Governance Blocker):** `Develop` branch protection/ruleset configuration remains external repository administration outside authorized automated code changes.
2. **External PSP Webhook Secrets / Store Billing Credentials:** No production Stripe, Apple App Store, or Google Play webhook secret/signing key is configured in repo; `FailClosedPhase04PaymentAdapter`, `IApprovedUpgradeBilling`, and `IApprovedRenewalEvidence` fail closed (`503`) outside Development/QA fixtures.
3. **Unresolved Commercial Refund & Media Storage Contracts:** No invented coin-clawback or recipient-recovery policy for refunded/chargeback gift purchases (`ReconciliationRequired` routes safely to review), and `AdditionalProfilePhotos` / Gallery private object storage remain fail-closed (`503` / `DenyAll`) without approved Supabase bucket configuration.

---

## Proposed Next 30 Tasks (Batch 03 Planning — Not Started)

1. Production PSP webhook verification & idempotency adapters (Stripe / Apple StoreKit 2 / Google Play Billing) + commercial refund-clawback policy finalization.
2. Approved Supabase Storage object adapters for `ProfilePhotos`, `AdditionalProfilePhotos`, `GalleryPrivateObjects`, and `MapPrivateMedia`.
3. `B02-T02` repository branch protection/ruleset rollout + post-merge workflow automation checks.
4. Learning classroom/assignment/mentorship runtime hardening, Social matching/discovery real-DB runtime composition, and Groups/Chat SignalR production persistence wiring.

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
