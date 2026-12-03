# ANDRIL Backend Completion Work Tracker

Repository: `Thulaanchan/Andril-Backend` | Working branch: `Member-5` | Target: `Develop`

> Status definitions: **Implemented** (code present on branch/PR), **Merged** (integrated to `Develop`), **Verified** (mandatory CI + PostgreSQL/offline QA passed). Never count pending, mocked, or dormant functionality as operational.

---

## Verified Checkpoint

- **`Develop` HEAD (Batch 05 Workstream C Merged):** `f30a243f135e018c99a03e6512cf387e53b0ab43` (PR `#855` merged cleanly; `8/8` mandatory PR checks passed).
- **`Develop` (Batch 05 Workstream A–B Merged):** `5b310cf5dbabe1767b213cff4ad60029dd32a75f` (PR `#850` merged cleanly; `8/8` mandatory PR checks + `5/5` post-merge `Develop` push workflows passed).
- **Remote Branch Cleanup & Codex Candidate Closure:** Discontinued Codex PRs `#851`–`#854` closed without merging; 15 temporary remote branches deleted (`Group A` 11 + `Group B` 4); unique evidence archived outside repository; exactly 8 permanent remote branches remain (`main`, `Develop`, `Member-1`..`Member-6`).
- **Batch 04 Baseline (`Develop`):** `25c302f067a307d9cdafc1839c493789b7754844` (PRs `#844`–`#849` all merged cleanly; `8/8` mandatory PR checks + `5/5` post-merge `Develop` CI workflows passed on every PR).
- **`PR #849` Verification (Workstream F `B04-T26..T30`):** Commit `b0dc14e` -> merged `25c302f067a307d9cdafc1839c493789b7754844`; `8/8` PR checks (`social-questionnaire-postgres` **279/279**, `postgres` **143/143**, `SecurityTests` **2108/2108**, `UnitTests` **7583/7583**, `ArchitectureTests` **43/43**) + `5/5` post-merge `Develop` CI workflows (`46956290873`, `46956290747`, `46956290726`, `46956290651`, `46956290734`).
- **Batch 03 PRs Summary (`#838`–`#843`):** `#838` (`960c9ba`), `#839` (`1bdf6eb`), `#840` (`697cf27`), `#841` (`7f98d0cd`), `#842` (`e6373eed`), `#843` (`87661060`).
- **Batch 02 Historical Baseline (`Develop` `d9353f7b3b731c4d8ee7006c0778d52ee27113f4`):** PRs `#833`–`#837` all passed `8/8` PR checks + `5/5` post-merge `Develop` CI workflows.
- **Preserved External State:** External PR `#827` intentionally remains closed (its unmerged expanded PostgreSQL tests reconciled cleanly via `B04-T01`); `B02-T02` (`Develop` branch protection/ruleset governance) retained; 3 unstaged UTF-8 BOM-only working-tree files (`AdminModulePermissionHandler.cs`, `AdminPermissionHandler.cs`, `ModerationReportSubmissionServiceTests.cs`) excluded from commits.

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
| `B03-T21` | E | Dating eligibility/discovery (`social`, 18+, explicit opt-in) runtime verification | Yes | Yes | Yes | Merged PR `#842` (`e6373ee`); `SocialExplicitEligibilityProjection` + `PostgresSocialMatchingEvidenceReader`/`Provider` |
| `B03-T22` | E | Personality Smart Matching optionality & config/runtime parity | Yes | Yes | Yes | Merged PR `#842` (`e6373ee`); `EnablePersonality` optionality verified; Home stays independent of questionnaire |
| `B03-T23` | E | Likes, matches, unmatch, block & Social abuse reporting runtime | Yes | Yes | Yes | Merged PR `#842` (`e6373ee`); `SocialAbuseReporting`, `PostgresSocialAbuseReportRepository`, `/api/v1/social/safety/reports` |
| `B03-T24` | E | Shared Groups runtime & lifecycle/dormancy completeness | Yes | Yes | Yes | Merged PR `#842` (`e6373ee`); `FixLearningApplicantProfileEvidence` (`FORCE RLS` host review) + deletion hold preserved |
| `B03-T25` | E | Contextual AI consent/revocation readiness (confirming zero AI Document Discovery) | Yes | Yes | Yes | Merged PR `#842` (`e6373ee`); `SocialContextualAiRuntimeExtensions` + `PostgresSocialConsentTransactionAuthority`; fail-closed dispatch |
| `B03-T26` | F | Persistent Chat runtime wiring behind verified opt-in & authorization | Yes | Yes | Yes | Merged PR `#843` (`8766106`); `MessagingStoreDbContext` (`andril_chat`, RLS) + `PostgresMessagingStore` + `CommunicationChatRuntimeExtensions` (`Enabled=false` default) |
| `B03-T27` | F | MoodTone validation & realtime SignalR hub composition | Yes | Yes | Yes | Merged PR `#843` (`8766106`); `ChatMoodTonePolicy` fail-closed + `ck_chat_message_mood_tone_pending` + `VerifiedChatHub` (`/hubs/chat`, `RealtimeEnabled=false` default) |
| `B03-T28` | F | Notifications runtime PostgreSQL repository & fail-closed push dispatch | Yes | Yes | Yes | Merged PR `#843` (`8766106`); `NotificationsDbContext` (`andril_notifications`, `FORCE RLS`) + `PostgresNotificationRecipientAccessReader`; `DenyAll` FCM/APNs preserved |
| `B03-T29` | F | Calling/streaming & safety moderation human-review integration | Yes | Yes | Yes | Merged PR `#843` (`8766106`); `andril_moderation` (`ModerationCaseHumanReviewPersistence`, `PostgresModerationCaseStore`, opt-in reviewer endpoints); zero fake LiveKit/LLM/FCM/APNs |
| `B03-T30` | F | Comprehensive Batch 03 acceptance, metric recalculation & consolidated report | Yes | Yes | Yes | Merged PR `#843` (`8766106`); `SecurityTests 2075/2075`, `ArchitectureTests 43/43`, `UnitTests 7582/7582`, `M2 143/143`, `M5 271/271`, 8/8 + 5/5 CI green |

---

## Batch 04 Execution Register (`B04-T01 .. B04-T30`)

> Operational Note: Each Batch 04 task tracks `Impl`, `Merged`, `Verified`, `Config Ready`, and `Prod Operational` separately. Tasks whose live external providers/credentials remain unprovisioned (live PSP secrets, Supabase Storage bucket keys, approved Social MoodTone vocabulary, FCM/APNs keys, LiveKit credentials, LLM keys, or `B02-T02` branch ruleset) cannot be labeled `Prod Operational = Yes`.

| Batch 04 ID | WS | Scope | Impl | Merged | Verified | Config Ready | Prod Operational | External Dependencies / Evidence |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `B04-T01` | A | Admin foundation reconciliation (`PR #827` tests + `AdminGrantRuntimeAndBootstrap` SQL functions) | Yes | Yes | Yes | Yes | Yes (under config) | Merged PR `#844` (`6e1f940ac`); `8/8` + `5/5` CI (`M5 274/274`, `Security 2095`, `Unit 7582`, `Arch 43`) |
| `B04-T02` | A | Canonical current-session MFA (`SupabaseCurrentMfaEvidenceReader`, `/auth/v1/user` factors, `aal2` + fresh `amr`) | Yes | Yes | Yes | Yes | Yes (requires Supabase MFA config) | Merged PR `#844` (`6e1f940ac`); bound to `session_id`, `exp`, verified factor & session check |
| `B04-T03` | A | Admin grant mutation authority (`PostgresAdminGrantMutationAuthority`, `ApprovedAdminPermissions`, atomic `AdminGrantLifecycle`) | Yes | Yes | Yes | Yes | Yes (under config) | Merged PR `#844` (`6e1f940ac`); restricted-role `SECURITY DEFINER` grant/revoke + self-grant denial |
| `B04-T04` | A | Admin permission runtime (`AdminRuntimeExtensions`: `AddVerifiedAdminRuntime` / `MapVerifiedAdminRuntime`) | Yes | Yes | Yes | Yes | Yes (under `Admin:Runtime:Enabled`) | Merged PR `#844` (`6e1f940ac`); preserves `DenyAll` default |
| `B04-T05` | A | Admin bootstrap & lifecycle (`AdminBootstrapService`, `SuperadminBootstrapTool --apply`, owner suspension) | Yes | Yes | Yes | Yes | Yes (under master secret) | Merged PR `#844` (`6e1f940ac`); idempotent first-operator bootstrap verified on restricted role |
| `B04-T06` | B | Admin API inventory vs `Thulaanchan/Andril-Admin` V4 scaffold + `users/standing` & `system/health` routes | Yes | Yes | Yes | Yes | Yes (under `Admin:Runtime:Enabled`) | Merged PR `#845` (`34b7421`); `admin_read_user_standing` + `/api/v1/admin/system/health` verified |
| `B04-T07` | B | Moderation reviewer security (`ConfirmedIdentityRequired`, optional MFA gate, M2 reviewer grant separation) | Yes | Yes | Yes | Yes | Yes (under `Moderation:Cases:Enabled`) | Merged PR `#845` (`34b7421`); closes missing `ConfirmedIdentityRequired` on `/api/v1/moderation/cases` |
| `B04-T08` | B | Moderation case lifecycle (report->case open, metadata, reviewer assign, evidence inspect, decisions, audit) | Yes | Yes | Yes | Yes | Yes (under `Moderation:Cases:Enabled`) | Merged PR `#845` (`34b7421`); pending enforcement policies stay fail closed |
| `B04-T09` | B | Learning & Hobbies administration (`AdminPermissionBackedLearningCatalogueCurationAuthority`, Map approval->reward) | Yes | Yes | Yes | Yes | Yes (under curation/moderation config) | Merged PR `#845` (`34b7421`); post-await revalidation on Learning catalogue publication + Map moderation |
| `B04-T10` | B | AI safety administration (`PostgresAiSafetyReviewGateway`, `AdminAiSafetyRuntimeExtensions`, M2 human-review gate) | Yes | Yes | Yes | Yes (queue/decisions) | No (classifier unconfigured) | Merged PR `#845` (`34b7421`); `validate_ai_safety_flag` & `decide_ai_safety_flag` verified |
| `B04-T11` | C | Storage transport verification (`SupabasePrivateStorageClient` origin/secret guards & `StorageReadinessInspector`) | Yes | Yes | Yes | Yes | No (needs bucket creds) | Merged PR `#846` (`195ac2a`); enforces `.supabase.co` HTTPS + `sb_secret_` validation |
| `B04-T12` | C | Profile photo & additional photos operational readiness & cleanup (`20261202080000_AdditionalPhotoIntegrityAndCleanup`) | Yes | Yes | Yes | Yes | No (needs SixLabors + creds) | Merged PR `#846` (`195ac2a`); SHA-256 digest & durable orphan queue verified |
| `B04-T13` | C | Gallery media lifecycle, versioning & orphan cleanup readiness | Yes | Yes | Yes | Yes | No (needs bucket creds) | Merged PR `#846` (`195ac2a`); signed download & tombstone reconciliation verified |
| `B04-T14` | C | Map capture-to-publication provenance & reward integration (`Hobbies:Map:EnableOrphanCleanup`) | Yes | Yes | Yes | Yes | No (needs attestation + creds) | Merged PR `#846` (`195ac2a`); `PostgresMapOrphanCleanupBatchReconciler` + 6-migration `HobbiesMapDbContext` invariant |
| `B04-T15` | C | Storage deployment readiness checks & configuration validation (`DeploymentReadinessExtensions`) | Yes | Yes | Yes | Yes | Yes (fail-closed inspection) | Merged PR `#846` (`195ac2a`); `/health/ready` reports `checks.storage` cleanly |
| `B04-T16` | D | Payment provider contract reconciliation (`PaymentProviderReadiness`) | Yes | Yes | Yes | Yes | No (needs PSP secrets) | Merged PR `#847` (`cea4efa`); Stripe `ready_hmac_webhook` when configured; Apple/Google fail closed |
| `B04-T17` | D | Payment verification adapters where contracts exist (`StripeHmacPaymentAdapter`) | Yes | Yes | Yes | Yes | Yes (when Stripe configured) | Merged PR `#847` (`cea4efa`); HMAC-SHA256 + timestamp window verification |
| `B04-T18` | D | Durable webhook processing, signature verification & PostgreSQL replay prevention (`20261202090000_EconomyWebhookReplayLedger`) | Yes | Yes | Yes | Yes | Yes (when Stripe configured) | Merged PR `#847` (`cea4efa`); `PostgresWebhookReplayGuard` + `POST /api/v1/economy/webhooks/stripe` |
| `B04-T19` | D | Premium lifecycle integration (`FulfillAsync` benefit publication & revocation sync) | Yes | Yes | Yes | Yes | No (needs PSP billing creds) | Merged PR `#847` (`cea4efa`); syncs active/revoked `andril_economy.premium_entitlements` alongside `premium_coverages` |
| `B04-T20` | D | Refund & financial acceptance (`GET /api/v1/economy/reconciliation`) | Yes | Yes | Yes | Yes | Yes (under Economy runtime) | Merged PR `#847` (`cea4efa`); zero invented coin clawback preserved; refund revocation & reconciliation verified |
| `B04-T21` | E | Persistent chat security closure (`ConfirmedIdentityRequired` on `/api/v1/communication/chat` & `/hubs/chat`) | Yes | Yes | Yes | Yes | Yes (under Chat flag) | Merged PR `#848` (`d551d6b`); `VerifiedChatHub` caller identity guard + participant isolation |
| `B04-T22` | E | SignalR realtime contracts & MoodTone safety (`LeaveConversation`, `NotifyTyping`, `ChatMoodTonePolicy`) | Yes | Yes | Yes | Yes | No (MoodTone vocab pending) | Merged PR `#848` (`d551d6b`); Social MoodTone vocabulary remains fail closed |
| `B04-T23` | E | Push notifications device-token lifecycle (`20261202100000_NotificationsDeviceTokensPersistence`, `NotificationsRuntimeExtensions`) | Yes | Yes | Yes | Yes | No (needs FCM/APNs keys) | Merged PR `#848` (`d551d6b`); hashed tokens under `FORCE RLS` + `NotificationPushOrchestrationService` |
| `B04-T24` | E | Calling & streaming readiness (`LiveKitReadinessInspector` + `/health/ready` `checks.communication`) | Yes | Yes | Yes | Yes | No (needs LiveKit creds) | Merged PR `#848` (`d551d6b`); fails closed (`fail_closed_disabled`) without credentials |
| `B04-T25` | E | Learning AI (500-char limit) & Social Contextual AI provider readiness (`AiProviderReadinessInspector`, `"OpenAiResponses"`) | Yes | Yes | Yes | Yes | No (needs LLM API keys) | Merged PR `#848` (`d551d6b`); hardened `IHttpClientFactory` gated on valid config; zero AI Doc Discovery |
| `B04-T26` | F | Authoritative full BRD API inventory reconciliation | Yes | Yes | Yes | Yes | Yes (inventory verified) | Merged PR `#849` (`25c302f06`); reconciled 203 verified runtime ops + 35 QA ops + 100 contract ops |
| `B04-T27` | F | OpenAPI & generated contract schema reconciliation (`M2OpenApiServiceCollectionExtensions`, `contracts/openapi/*`) | Yes | Yes | Yes | Yes | Yes (contract parity verified) | Merged PR `#849` (`25c302f06`); dynamic `NotificationsController` OpenAPI description + `WorkstreamFOpenApiAndReadinessTests` |
| `B04-T28` | F | Integrated cross-module security, isolation, revocation & concurrency suite (`WorkstreamFCrossModuleBatch04PostgresTests`) | Yes | Yes | Yes | Yes | Yes (PostgreSQL verified) | Merged PR `#849` (`25c302f06`); 10 DbContexts `HasPendingModelChanges() == false` + 3-module Postgres isolation |
| `B04-T29` | F | Deployment, migration & `B02-T02` repository governance readiness | Yes | Yes | Yes | Yes | No (`B02-T02` admin retained) | Merged PR `#849` (`25c302f06`); `/health/ready` checks 6 subsystems cleanly; `B02-T02` branch ruleset external |
| `B04-T30` | F | Comprehensive Batch 04 acceptance, CI parity & completion scoring | Yes | Yes | Yes | Yes | Yes (Batch 04 closed) | Merged PR `#849` (`25c302f06`); `8/8` PR checks + `5/5` post-merge `Develop` CI green |

---

## Batch 05 Execution Register (`B05-T01 .. B05-T30` — Final Backend Functional Completion)

| Batch 05 ID | WS | Scope | Impl | Merged | Verified | Config Ready | Prod Operational | Gap Disposition / Evidence |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `B05-T01` | A | Authoritative M1–M6 requirement inventory (`prompts/*`, `docs/*`, codebase) | Yes | Yes (`#850`) | Yes (audit) | N/A | N/A | Reconciled Approved, Pending (`PEND-*`), Removed (Events, AI Doc Discovery), and Superseded scope |
| `B05-T02` | A | Genuine functional gap identification across M1–M6 & Shared Core | Yes | Yes (`#850`) | Yes (audit) | N/A | N/A | Identified concrete code gaps separated from missing external keys/approvals |
| `B05-T03` | A | Runtime (203), QA (35), FeatureProvider MVC (38), and dormant (31) route reconciliation | Yes | Yes (`#850`) | Yes (audit) | N/A | N/A | Reconciled `[NonController]` comma-attribute controllers vs permanently dormant actions |
| `B05-T04` | A | Read-only `Andril-Frontend` (`5e44a995`) & `Andril-Admin` (`c30b762d`) contract reconciliation | Yes | Yes (`#850`) | Yes (audit) | N/A | N/A | Both frontend repos are clean starter scaffolds (0 service/DTO HTTP calls) |
| `B05-T05` | A | Final Batch 05 functional gap register assigned across Workstreams B–F | Yes | Yes (`#850`) | Yes (audit) | N/A | N/A | Actionable code gaps mapped cleanly to `B05-T06 .. B05-T29` |
| `B05-T06` | B | Complete 20-track PostgreSQL deployment composition (`DatabaseDeploymentPlan`, `Deploy-AndrilDatabase.ps1`) | Yes | Yes (`#850`) | Yes (CI) | Yes | Yes (under migrator conn) | Executes all 20 EF migration histories + `install-canonical-entitlements.sql` |
| `B05-T07` | B | Storage functional closure (`GalleryOrphanQueueAndCleanup`, Gallery `/replace`, Map draft photo read/delete) | Yes | Yes (`#850`) | Yes (CI) | Yes | No (needs bucket creds) | Durable `gallery_orphan_queue` (`FORCE RLS`) + `IMapOwnerMediaManagement` |
| `B05-T08` | B | Licensed photo-processing disposition & `/health/ready` `profilePhotoProcessor` check | Yes | Yes (`#850`) | Yes (CI) | Yes | No (needs SixLabors license) | Fails closed cleanly without retrieving/exposing leaked license keys |
| `B05-T09` | B | Payment provider closure (native Stripe Event JSON mapping, single replay reserve, `StripeCheckoutSessionBoundary`) | Yes | Yes (`#850`) | Yes (CI) | Yes | No (needs Stripe/Apple/Google creds) | Apple StoreKit 2 & Google Play await store credentials (`PEND-PAY-01`) |
| `B05-T10` | B | Wallet, subscriptions & entitlements closure (opt-in upgrade/renewal contracts, `SubscriptionExpiryHostedService`, `/gifts/catalog`) | Yes | Yes (`#850`) | Yes (CI) | Yes | No (needs billing secrets) | Coin-clawback policy stays pending (`PEND-FIN-01`) |
| `B05-T11` | C | Persistent chat, group chat sync, receipts, pagination, peer binding & canonical idempotency | Yes | Yes (`#855`) | Yes (CI) | Yes | Yes (under Chat flag) | `20261203020000_MessagingGroupChatAndReceipts` + `PostgresMessagingStore` + `CommunicationChatRuntimeExtensions` |
| `B05-T12` | C | MoodTone fail-closed, SignalR typing/presence/reconnect/receipts & immediate session/relationship revocation | Yes | Yes (`#855`) | Yes (CI) | Yes | No (MoodTone vocab pending) | `VerifiedChatHub` session validation, group eviction on revocation, `StopTyping`, `UpdatePresence`, `SyncConversation` |
| `B05-T13` | C | Persistent notification preferences, event producer (`INotificationEventPublisher`), device tokens & FCM/APNs senders | Yes | Yes (`#855`) | Yes (CI) | Yes | No (needs FCM/APNs keys) | `20261203020100_NotificationsChannelPreferences`, `PostgresNotificationChannelPreferenceStore`, `PushProviderSenders` |
| `B05-T14` | C | LiveKit calling HTTP/Twirp, participant token issuance, room authority, revocation & signed webhook replay | Yes | Yes (`#855`) | Yes (CI) | Yes | No (needs LiveKit creds) | `LiveKitCallingClient`, `andril_chat.call_sessions` + `/api/v1/communication/calls/*` (`Communication:Calling:Enabled`) |
| `B05-T15` | C | Learning AI & Social Contextual AI `OpenAiResponses` adapters + 500-grapheme cap (Free & Premium) | Yes | Yes (`#855`) | Yes (CI) | Yes | No (needs LLM API keys) | `OpenAiResponsesRuntimeAdapter` wired behind `Ai:Provider:Enabled`; fails closed without keys |
| `B05-T16` | D | Learning module closure: Home, catalogue, discovery, classrooms, mentorship, Circles, Pacts, CV, Portfolio, Diary, AI & XP reads | Yes | Pending PR | Pending CI | Yes | Yes (under flags; XP earning `PEND-XP-01`) | All approved Learning runtime endpoints verified; XP earning policy stays `PEND-XP-01` |
| `B05-T17` | D | Hobbies module closure: preferences, discovery, connections, Clubs (0 Events), Gallery, Mapbox-verified Map & Flight Points | Yes | Yes (`#856`) | Yes (CI) | Yes | No (needs mobile Mapbox token/render & storage creds) | Verified attraction `Latitude`/`Longitude`, markers, discovery, visibility, location evidence & contribution APIs; mobile Mapbox rendering/token/permission acceptance tracked separately |
| `B05-T18` | D | Dating (Social) closure: 18+, explicit opt-in, profile setup, discovery, personality matching, likes, mutual matches, block & report | Yes | Yes (`#856`) | Yes (CI) | Yes | Yes (under Social flags) | Verified across `SocialMatchingRuntimeExtensions` & `SocialAbuseReportingRuntimeExtensions` |
| `B05-T19` | D | Shared Groups, membership, capacity, moderation, `GroupDormancyWorker` authorities & relationship invalidation | Yes | Yes (`#856`) | Yes (CI) | Yes | Yes (under Groups flag; deletion hold retained) | `PostgresGroupMessageActivityAuthority` (`andril_chat`) + `PostgresGroupLifecycleTransactionAuthority` wired in `SharedGroupsRuntimeExtensions` |
| `B05-T20` | D | Flight Points atomic grant deduplication, First Explorer concurrency & Learning XP read isolation | Yes | Yes (`#856`) | Yes (CI) | Yes | Yes (under Map/FlightPoints flag) | `20261203030000_FlightPointsGrantUniqueness` (7th Map migration) + atomic `FlightPointsRewardProducerService` + `FlightPointsGrantAtomicityPostgresTests` |
| `B05-T21..T25` | E | Admin management routes, mandatory MFA fail-closed enforcement, AI safety pending queue/review, rate limits/RLS/governance | Yes | Yes (`#857`) | Yes (CI) | Yes | Yes (under Admin/AI-Safety/Moderation flags) | Fail-closed MFA across `SupabaseCurrentMfaEvidenceReader`, `AdminAiSafetyRuntimeExtensions`, `ModerationCaseRuntimeExtensions`, `AdminPermissionBackedLearningCatalogueCurationAuthority`; added `GET /api/v1/admin/ai-safety/flags` |
| `B05-T26..T30` | F | Complete OpenAPI parity, machine-readable API inventory, frontend reconciliation, final regression & handover | Yes | Yes (`#858`) | Yes (CI) | Yes | Yes (non-prod ready) | `211` unique runtime HTTP ops + `/hubs/chat` SignalR hub; `167` ops in `andril-api.v1.yaml` (`212` across 6 contracts); verified by `WorkstreamFRuntimeContractParityTests` |

---

## Angular Admin (`Thulaanchan/Andril-Admin`) API Inventory Reconciliation (`B04-T06`)

> Inspected read-only from `Thulaanchan/Andril-Admin` (`V4 folder-only scaffold`; no TypeScript HTTP DTOs/services generated yet in frontend repo). Maps all 13 Admin scaffold areas to verified backend contracts and routes:

| `Andril-Admin` Area | Mapped Backend Routes & Contracts | Permission / Authority | Operational Status |
| --- | --- | --- | --- |
| `access-control` & `audit-logs` | `/api/v1/admin/access-control/{grants,revocations,me/permissions,audit}` (`AdminRuntimeExtensions`) | `admin.grant.issue`/`revoke`, `admin.audit.read` + current MFA | Config-gated (`Admin:Runtime:Enabled`), `DenyAll` default |
| `users` | `/api/v1/admin/users/{accountId}/standing` (`admin_read_user_standing`) | `users.standing.read` + MFA (no private diary/profile leaks) | Config-gated (`Admin:Runtime:Enabled`) |
| `monitoring` & `dashboard` | `GET /health/ready` + `/api/v1/admin/system/health` | `AllowAnonymous` readiness / `system.health.read` + MFA | Default (`/health/ready`) + Config-gated (`/api/v1/admin/system/health`) |
| `safety` (`reports`, `cases`) | `/api/v1/moderation/cases` (`POST`, `GET /{id}`, `/{id}/assign`, `/{id}/evidence`, `/{id}/decisions`) | M2 human reviewer grant (`andril_moderation.authorize_reviewer`) + `ConfirmedIdentityRequired` + MFA | Config-gated (`Moderation:Cases:Enabled`), separated from admin grants |
| `ai-safety` | `/api/v1/admin/ai-safety/flags/{flagId}/decisions` (`AdminAiSafetyRuntimeExtensions`) | `safety.ai.review` + M2 human reviewer decision gate + MFA | Config-gated (`AiSafety:AdminReview:Enabled`), classifier fail closed |
| `map-contributions` | `/api/v1/hobbies/map/moderation/attractions/{attractionId}/contributions/{contributionId}/{pending,decide}` & `/lifecycle` | `hobbies.map.moderation` (`AdminModuleScope.Hobbies`) | Config-gated (`Hobbies:Map:Moderation:Enabled`) |
| `learning` curation (extension) | `/api/v1/admin/learning/catalogue/publications` + `AdminPermissionBackedLearningCatalogueCurationAuthority` | `learning.catalogue.publish` (`AdminModuleScope.Learning`) + Product ApprovalRef | Config-gated (`Learning:CatalogueAdministration:*`) |
| `finance` & `flight-points` | `/api/v1/economy/*`, `/api/v1/hobbies/flight-points/*` (ledger audit/reconciliation) | `Phase04FinancialApi` / `finance.reconciliation.*` | Config-gated; external PSP secrets & coin-clawback policy pending |
| `groups`, `live-streams`, `qa`, `security` | `GroupManagementController` (`/api/v1/groups/*`), `LiveKit` calling (fail-closed) | M5 group host/moderation + M2 reviewer | `LiveKit`/production calling & live streams unapproved / fail closed |

---

## Batch 04 Verified Metrics Reconciliation (`M1..M6` & Endpoint Inventory)

### Measured Endpoint Inventory (`src/Andril.API`, Post-Batch 04)
- **Active MVC Controller Operations (`[Http*]` excluding `[NonController]`):** `48` across 16 active controllers (`Accounts=21`, `Social=15`, `Groups=9`, `Communication/Notifications=3`).
- **Root + Runtime-Wired Minimal API & SignalR Hub Operations (excluding `Controlled*` QA):** `115` (`Program.cs /health=1` + `114` `.Map*`/`.MapHub` calls across `Andril.API/Extensions`: `Accounts=17`, `Admin=7`, `Communication=3`, `Economy=17`, `Moderation=5`, `Notifications=2`, `Health/Readiness=1`, `Hobbies=26`, `Learning=32`, `Social=5`) — total **163** production / configuration-gated HTTP & SignalR operations (expanding from `149` post-Batch 03 with Batch 04 Admin, Moderation, Economy webhook/reconciliation, and Notification push-device runtime surfaces).
- **Controlled QA / Sandbox Endpoints (`ControlledQaCombinedHostExtensions` + `ControlledLearning*`):** `35` (`19` combined host + `16` Learning controlled endpoints).
- **Dormant Legacy Controller Actions (`[NonController]`):** `42` (preserved as `[NonController]`, excluded from runtime exposure).
- **OpenAPI Contracts (`contracts/openapi/*`):** `100` operations across 6 contract specs (`andril-api.v1.yaml=55`, `social-matching.v1.yaml=19`, `shared-groups.v1.yaml=15`, `social-questionnaire.v1.yaml=3`, `social-received-likes.v1.yaml=2`, `learning-catalogue.v1.json=6`), with `M2OpenApiServiceCollectionExtensions` dynamically reflecting fail-closed vs active PostgreSQL `NotificationsController` registration.

### Module-by-Module Progression (`M1..M6` Post-Batch 04)
*(Production Operational = Yes only where external provider keys, legal/product approvals, and live infrastructure contracts are present; unconfigured subsystems strictly fail closed.)*

| Module | Batch 04 Delivered Capability & Hardening | Remaining External / Production Blockers |
| --- | --- | --- |
| **`M1` (Learning)** | `AdminPermissionBackedLearningCatalogueCurationAuthority`, Learning AI `500`-grapheme cap verified, zero AI Document Discovery, `AiProviderReadinessInspector` + hardened `"OpenAiResponses"` `HttpClient` pipeline (`Learning:AiRuntime`) | Live external LLM API keys & catalogue content seeding |
| **`M2` (Accounts / Economy)** | `StripeHmacPaymentAdapter`, `20261202090000_EconomyWebhookReplayLedger` + `PostgresWebhookReplayGuard`, `POST /api/v1/economy/webhooks/stripe`, `GET /api/v1/economy/reconciliation`, `FulfillAsync` & revocation sync on `premium_entitlements`, dynamic `NotificationsController` OpenAPI | Live Stripe webhook secret (`Stripe:WebhookSecret`), Apple StoreKit 2 & Google Play billing keys, commercial coin-clawback policy, SixLabors license & Supabase Storage creds |
| **`M3` (Hobbies)** | `StorageReadinessInspector` (`checks.storage`), `SupabasePrivateStorageClient` `.supabase.co`/`sb_secret_` hardening, `20261202080000_AdditionalPhotoIntegrityAndCleanup` SHA-256 digest & orphan queue, `PostgresMapOrphanCleanupBatchReconciler` (`Hobbies:Map:EnableOrphanCleanup`) preserving 6-migration `HobbiesMapDbContext` invariant | Live Supabase private Storage bucket credentials & hardware map capture attestation service |
| **`M4` (Communication)** | `ConfirmedIdentityRequired` on `/api/v1/communication/chat` & `/hubs/chat`, `VerifiedChatHub` caller validation + `LeaveConversation`/`NotifyTyping`, `20261202100000_NotificationsDeviceTokensPersistence` hashed device-token store (`FORCE RLS` + `SECURITY DEFINER`), `NotificationPushOrchestrationService` (`DenyAll` push sender), `LiveKitReadinessInspector` (`checks.communication`) | Live `LiveKit` calling credentials, `FCM`/`APNs` push provider keys, approved Social `MoodTone` vocabulary |
| **`M5` (Social / Groups)** | 3-module `Learning`/`Hobbies`/`Social` cross-module isolation, `SocialContextualAi` hardened `"OpenAiResponses"` client wiring (dispatch stays fail closed without grant), adult-only matching & abuse/group isolation verified on PostgreSQL | Live external LLM API keys & private media bucket credentials |
| **`M6` (Admin / Moderation)** | `20261202070100_AdminUserStandingReadFunction` (`/users/{accountId}/standing`), `/system/health`, `20261202070000_AiSafetyReviewQueuePersistence` + `/api/v1/admin/ai-safety/*`, `ModerationCaseRuntimeExtensions` (`ConfirmedIdentityRequired` + optional MFA + `GET`/case assignment), `AdminPermissionBackedLearningCatalogueCurationAuthority` | Automated AI safety classifier model/provider & `B02-T02` repository branch protection ruleset |

---

## Retained External & Business Blockers (Not Fabricated)

1. **`B02-T02` (Governance Blocker):** `Develop` branch protection/ruleset configuration remains external repository administration outside authorized automated code changes.
2. **External PSP Webhook Secrets, Store Billing Credentials & Refund Policy:** Apple App StoreKit 2, Google Play Billing, and live Stripe `whsec_*` signing secrets remain absent from source/CI; commercial coin-clawback rules for gift chargebacks remain unapproved (`ReconciliationRequired`).
3. **Private Storage, Media License, Comms & LLM Credentials:** Supabase `sb_secret_*` storage keys, commercial `SixLabors` license key, `LiveKit` production calling keys, `FCM`/`APNs` push keys, approved Social `MoodTone` vocabulary, and external OpenAI/LLM API keys remain absent and strictly fail closed.

---

## Proposed Next 30 Tasks (Batch 05 Candidates — Proposed, Not Started)

1. Provision and wire live secrets/adapters for Stripe/StoreKit/Google Play webhooks, Supabase Storage buckets, `SixLabors` photo normalizer license, `LiveKit` calling rooms, `FCM`/`APNs` push transport, and approved Social `MoodTone` vocabulary.
2. Activate production external LLM provider dispatch gates (Learning AI & Social Contextual AI) and AI safety classifier ingestion backed by durable token budgets.
3. Expand `M6` Admin management workflows (`Andril-Admin` operator UI reconciliation, full dispute/refund resolution actions) and close `B02-T02` external branch protection ruleset.
4. Execute pre-production load, failover, observability, and secret-rotation drills across the full PostgreSQL & readiness stack.

---

## Predicted Failure Risks, Automatically Resolved Failures & Prevention Log

- **Workstreams A–F Prevention Rules Enforced:**
  - Kept `HobbiesMapDbContext` (6 migrations), `EconomyDbContext` (3 migrations), `Phase04FinancialApi` (18 ops), `AddNotifications()` (3 scoped defaults), `NotificationsDbContext` entity model (single entity), `SocialDbContext` (11 migrations), and `requiredM2 == 143` strictly intact while extending `Notifications` with unmanaged SQL table + `SECURITY DEFINER` RPCs (`20261202100000_NotificationsDeviceTokensPersistence`).
  - Fixed live DI resolution gap where `PostgresNotificationRepository` (`DbContext`) failed inside `AddVerifiedNotificationsRuntime` by binding it explicitly to `NotificationsDbContext` and registering `HttpCurrentUser`/`OnboardingIdentity` via `TryAddScoped`.
  - Maintained dual-manifest parity across `scripts/ci/member-05-runtime-required-db-tests.txt` and `offlineOnlySkips` in `scripts/ci/member-02-required-db-tests.json` with zero duplicate entries.

---

## M2 Admission Handover (`Finalized — PR #834 Merged at 5f9a34363b0b8693534b4752f57c498c773c0f18`)

- **Approved Routes:**
  - `GET /api/v1/onboarding/status` -> `OnboardingStatus` (`nextStep`, `progress.*`, `selectedModule`, `blockingDependency`, `onboardingComplete`, `moduleHomeAuthorized`)
  - `GET /api/v1/onboarding/modules/{module}/admission` (`module` in `learning|hobbies|social`) -> `ModuleHomeAdmissionResponse` (`module`, `admitted`, `onboardingComplete`, `moduleHomeAuthorized`, `nextStep`, `blockingDependency`)
- **Authorization Rules:** All responses `Cache-Control: no-store`, JWT + confirmed email + active `account_owner_states` + active `account_module_lifecycles` + module prerequisites + canonical profile + module evidence (`Learning`: persisted skill+goal against active published catalogue; `Hobbies`: C04 profile without requiring Gallery/Map/Club/FlightPoints; `Social`: 18+ opt-in without requiring questionnaire). No internal `accountId`/`profileId` exposed in response payloads.
- **Required Frontend Notes (documented without modifying frontend source):** Remove client-side hardcoding expecting `moduleHomeAuthorized === false`; handle `nextStep` values `activate_module`, `reactivate_module`, `create_private_profile`, `complete_module_setup`, `onboarding_complete`, `account_restricted`; read `/api/v1/onboarding/modules/{module}/admission` for per-module entry verification rather than caching local flags.

---

## Batch 05 Workstreams C–F Completion & Handover (`B05-T11..T30`)

- **Branch Cleanup (Verified):** Closed discontinued Codex PRs `#851`–`#854` unmerged after preserving unique evidence outside the repository; deleted all 15 temporary remote branches so only the 8 permanent branches remain (`main`, `Develop`, `Member-1`..`Member-6`).
- **Workstream C (`B05-T11..T15` — PR `#855` merged at `f30a243f135e018c99a03e6512cf387e53b0ab43`):**
  - Persistent private/group chat, receipts, MoodTone/SignalR/presence, notification preferences & FCM/APNs fail-closed transport, LiveKit calling token issuance & revocation, and Learning/Social contextual AI (`500`-char limit enforced).
- **Workstream D (`B05-T16..T20` — PR `#856` merged at `b644a1c`):**
  - Atomic single-transaction Flight Points rewards & First Explorer election (`20261203030000_FlightPointsGrantUniqueness`, `HobbiesMapDbContext` 7 migrations), `PostgresGroupMessageActivityAuthority` (`IGroupMessageActivityAuthority` + `IGroupArchivalActivityFence`) over `andril_chat`, and `PostgresGroupLifecycleTransactionAuthority` preserving permanent deletion holds.
- **Workstream E (`B05-T21..T25` — PR `#857` merged at `d93cf03`):**
  - Fail-closed mandatory current-session MFA across `BridgeAdminProviderSessionValidator`, `SupabaseCurrentMfaEvidenceReader` (including post-upstream session revalidation), `AdminPermissionBackedLearningCatalogueCurationAuthority`, `AdminAiSafetyRuntimeExtensions`, and `ModerationCaseRuntimeExtensions`.
  - Added minimized AI safety pending queue endpoint `GET /api/v1/admin/ai-safety/flags` backed by `PostgresAiSafetyReviewGateway.ListPendingFlagsAsync` with `authorize_reviewer` and MFA enforcement.
- **Workstream F (`B05-T26..T30` — PR `#858` merged at `46debe4`, PR `#859` merged at `210e699` + Final API Exception Closure):**
  - Reconciled all 6 OpenAPI contracts (`175` operations in `contracts/openapi/andril-api.v1.yaml`, `220` total across 6 contracts): `211` unique active runtime HTTP operations + `8` policy-blocked Learning AI runtime/history operations (`/api/v1/ai/learning/*`) + `/hubs/chat` SignalR hub, verified configuration-aware by `WorkstreamFRuntimeContractParityTests` and exported in `contracts/openapi/api-inventory.v1.json`.
  - **Learning AI Privacy Gate Exception (`AI-PRIV-02` / `TD-03`):** Verified no canonical approved Learning `IAiPrivacyNoticeGate` processing/consent authority exists (`SocialContextualAiPrivacyNoticeGate` rejects `AiModule.Learning`, and `IAiPrivacyAcknowledgementRepository` explicitly prohibits treating notice acknowledgement alone as `IAiPrivacyNoticeGate.Satisfied`). `Learning:AiHistory:Enabled` and `Learning:AiRuntime:Enabled` therefore remain fail-closed by default until an authoritative Learning `IAiPrivacyNoticeGate` policy is approved and registered.
  - Read-only Frontend Reconciliation:
    - `Thulaanchan/Andril-Frontend` (`Develop`): `AndrilApiClient` (`AccountEndpoint` 15, `SocialEndpoint` 5, `LearningEndpoint` 8), `NotificationsHttpRepository`, `HobbiesGalleryRepositoryImpl`, and `HobbiesMapboxConfig` (`MAPBOX_ACCESS_TOKEN=pk.*`) map cleanly to registered backend endpoints; `DevelopmentContractChatRepository` / `PreviewChatRepository` await live SignalR/HTTP chat wiring.
    - `Thulaanchan/Andril-Admin` (`Admin`): `AdminReviewBoundary` defaults to `UnavailableAdminReviewProvider`; backend Admin & Moderation APIs (`/api/v1/admin/access-control/*`, `/api/v1/admin/users/{accountId}/standing`, `/api/v1/admin/system/health`, `/api/v1/admin/ai-safety/*`, `/api/v1/admin/learning/catalogue/publications`, `/api/v1/moderation/cases/*`) are registered, MFA-enforced, and documented in `andril-api.v1.yaml`.
  - Operational & External Integrations Register: Supabase Auth/Storage, PostgreSQL 17.12, LiveKit RTC, FCM/APNs Push, OpenAI Responses, and Mapbox (Flutter client-side rendering/tokens; server stores/validates attraction coordinates & evidence) all remain strictly fail-closed when credentials are absent in non-production.
  - External Governance/Infra Pending Outside Code: `B02-T02` GitHub branch protection ruleset on `Develop`/`main` and production provider credentials/secrets provisioning.
