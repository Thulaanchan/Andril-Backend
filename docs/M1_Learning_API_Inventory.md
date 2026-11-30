# Learning API inventory — B6 P01

P02 baseline: `82df609b92025ea70e861bbdb288f5bfb6ce7b68` (PR #654 merged and synchronized).
P04 final review: PR #673 merged, all three required CI checks successful; synchronized
Member-1/live Develop baseline `325e99d0b9f714b6cbd9e81890d6e7798a3d429d`.
This is the single M1 route inventory. It records implemented runtime composition, not
deployment activation. All Learning runtime switches remain **off by default**.
No hosted migrations, production grants or configuration changes are performed by startup.

**Authentication:** `C` means verified bearer identity, confirmed account middleware,
current server-resolved Learning ownership/eligibility, and repository commit/read-release
authorization. Client document/profile references never confer ownership. Participant
operations additionally require current purpose-specific eligibility/blocking evidence.
`T` means controlled/test-only composition with its supplied authoritative boundary;
it is not a usable production API. Disabled opt-ins have no mapped routes (404).
All private runtime routes enforce no-store, including identity challenges and errors.

**Status:** `R` is implemented opt-in runtime; `N` is added/completed by P01; `H` is held.
Success/error codes are HTTP outcomes, not claims that dependencies are configured.
Authenticated ownership denial is 403 or opaque 404 as shown; failed/unresolved persistence
returns sanitized 503, never an internal exception. No automatic mutation replay.

**Flutter screen column:** see the verified local Flutter source mapping below; screen
destinations alone do not prove deployed client wiring. Dates use `yyyy-MM-dd`; existing enum wire values
are integers. Existing `/api/learning` and `/api/v1/learning` paths are preserved.

## Runtime inventory

| Method | Route | Request → response DTO / content | Authentication | Status / HTTP outcomes | Corresponding Flutter integration screen |
|---|---|---|---|---|---|
| GET | `/api/v1/learning/setup` | none → existing `LearningSetupResponse { revision,teachingSkills,learningSkills,goals:[{goalId,text}] }` | C owner; no catalogue or completion prerequisite | N P02 read only; 200/403/503 | `LearningOnboardingScreen` / `LearningProfileScreen`; matching `LearningRemoteDataSource.getLearningSetup` transport |
| POST | `/api/learning/cvs` | `CreateCvRequest { template }` → `CvCreatedResponse { id }` | C owner | R; 200/400/403/503 | CV list / create |
| GET | `/api/learning/cvs` | none → `CvListResponse { ids }` | C owner | R; 200/403/503 | CV list |
| GET | `/api/learning/cvs/{id}` | path id → `CvEditResponse` | C owner | N; 200/400/403/404/503 | CV editor / reopen |
| PUT | `/api/learning/cvs/{id}/template` | `CreateCvRequest { template }` → empty | C owner | N; 200/400/403/404/409/503 | CV template selection |
| PUT | `/api/learning/cvs/{id}/contact-consent` | `ConsentRequest { includeContactInformation }` → empty | C owner | R; 200/400/403/404/409/503 | CV privacy controls |
| POST | `/api/learning/cvs/{id}/sections/{category}/structured` | `ReviewedCvSectionRequest { entries:[{id,fields}] }` → `ReviewedCvSaveResponse { outcome }` | C owner | R; 200/400/403/404/409/503 | CV seven-section editor |
| GET | `/api/learning/cvs/{id}/preview` | path id → inert escaped HTML | C owner + fresh output consent | R; 200/403/404/503 | Private CV preview |
| GET | `/api/learning/cvs/{id}/pdf` | path id → private `application/pdf` bytes | C owner + fresh output consent | R; 200/403/404/503 | CV PDF export |
| POST | `/api/v1/learning/cv-imports/reviews` | `ProjectImportReviewRequest { portfolioId,cvId,projectIds }` → `ProjectImportReviewResponse { reviewId,portfolioId,cvId,projects }` | C source/destination owner | N runtime; 200/400/403/404/409/503 | Portfolio project selection / CV import review |
| POST | `/api/v1/learning/cv-imports/{reviewId}/confirm` | `ProjectImportConfirmRequest { confirmed }` → empty | C source/destination owner | N runtime; 204/400/403/404/409/503 | CV import confirmation |
| POST | `/api/learning/portfolios` | `TemplateRequest { template }` → `{ id }` | C owner | R; 200/400/403/503 | Portfolio list / create |
| GET | `/api/learning/portfolios` | none → `{ ids }` | C owner | R; 200/403/503 | Portfolio list |
| GET | `/api/learning/portfolios/{id}` | path id → `{ id,template,projects:[{id,title,description,mediaReferences,externalLinks}] }` | C owner | R; 200/403/404/503 | Portfolio editor |
| GET | `/api/learning/portfolios/{id}/preview` | path id → inert escaped HTML | C owner | R; 200/403/404/503 | Private Portfolio preview |
| PUT | `/api/learning/portfolios/{id}/template` | `TemplateRequest` → empty | C owner | R; 200/400/403/404/409/503 | Portfolio templates |
| POST | `/api/learning/portfolios/{id}/projects` | `ProjectRequest { title,description,mediaReferences,externalLinks }` → `{ id }` | C owner | R; 200/400/403/404/409/503 | Portfolio project editor |
| PUT | `/api/learning/portfolios/{id}/projects/{projectId}` | `ProjectRequest` → empty | C owner | R; 200/400/403/404/409/503 | Portfolio project editor |
| PUT | `/api/learning/portfolios/{id}/project-order` | `OrderRequest { order }` → empty | C owner | R; 200/400/403/404/409/503 | Portfolio project ordering |
| DELETE | `/api/learning/portfolios/{id}` | path id → empty | C owner | R; 200/403/404/409/503 | Portfolio management |
| GET | `/api/learning/diary` | query `from,through` → `{dates}` calendar dates | C owner | R; 200/400/403/503 | Diary calendar |
| GET | `/api/learning/diary/{date}` | calendar date → private entry DTO | C owner | R; 200/400/403/404/503 | Diary entry |
| POST | `/api/learning/diary/{date}` | `ContentRequest { reflection:{title,body}?,plans:[{id,title,description}] }` → empty | C owner | R; 200/400/403/404/409/503 | Diary create |
| PUT | `/api/learning/diary/{date}` | `ContentRequest` → empty | C owner | R; 200/400/403/404/409/503 | Diary edit |
| DELETE | `/api/learning/diary/{date}` | calendar date → empty | C owner | R; 200/400/403/404/409/503 | Diary explicit delete |
| POST | `/api/learning/activities/{kind}` | `CreateLearningActivityRequest` → `{outcome,activity,activities}` | C owner / resolved participants | R with kind-specific authority; 200/400/403/404/409/503 | Exchange, Pact, Connections, Growth, Mentorship |
| GET | `/api/learning/activities/{kind}` | query `after?,limit?` → private activity list envelope | C owner / participants | R; 200/400/403/503 | Corresponding activity list |
| GET | `/api/learning/activities/{kind}/{id}` | activity id → private activity envelope | C owner / participants | R; 200/400/403/404/503 | Corresponding activity detail |
| POST | `/api/learning/activities/{kind}/{id}/commands` | `ChangeLearningActivityRequest` (action, expected revision and supported action fields) → private activity envelope | C existing role-specific participant | R; 200/400/403/404/409/503 | Activity accept/decline/cancel/disconnect/detail |
| GET | `/api/learning/disclosure` | none → `{outcome,publication}` | C owner | R; 200/403/503 | People Discovery privacy |
| PUT | `/api/learning/disclosure` | `LearningDisclosureChange { visible,displayNameDisclosure,expected? }` → `{outcome,publication}` | C owner | R; 200/400/403/409/503 | People Discovery privacy |
| GET | `/api/learning/mentorship-offers/{offerId}/publication` | offer id → `{outcome,publication}` | C exact private offer owner | R; 200/400/403/404/503 | Mentorship offer publication |
| PUT | `/api/learning/mentorship-offers/{offerId}/publication` | `LearningOfferPublicationChange { published,expected? }` → `{outcome,publication}` | C exact private offer owner | R; 200/400/403/404/409/503 | Mentorship offer publication |
| GET | `/api/learning/people` | query `query?,limit?` → `{outcome,people}`; disclosed profile ID/display name only | C + current separate discovery disclosure | R; 200/400/403/503 | People Discovery |
| GET | `/api/learning/classrooms` | query `query?,limit?` → `LearningClassroomResult` | C + M5 discovery/lifecycle/block rules | R; 200/400/403/503 | Classroom discovery |
| GET | `/api/learning/xp` | query `after?,limit?` → `{outcome,total,entries,progress}` | C owner | R read only; 200/400/403/503 | Learning XP / progress / history |

All runtime rows may also return 401 (missing/invalid bearer) or 403 (unconfirmed identity).
Route constraints/model binding can produce 400/404 before the repository. Unknown state
or ambiguous commit is 503; clients must not infer success or blindly replay writes.

### DTO/privacy and registration details

- `CvEditResponse`: `id`, `template`, `includeContactInformation`, and seven
  `{id,category,entries:[{id,legacyText,fields}]}` sections. It deliberately omits account,
  owner-profile and other-module identity. This private editable content is **not** preview data.
  Legacy/imported text remains preserved and excluded from preview/PDF until explicitly reviewed.
- Sections remain PersonalInformation, ProfessionalSummary, Education, WorkExperience,
  Skills, Projects, CertificationsAndAchievements. CV templates remain Modern,
  Professional, Creative; Portfolio templates remain Developer, Creative, Professional.
- CV template PUT changes only the template on the current persisted document. Structured
  edits merge reviewed fields; they do not silently replace unrelated/legacy/imported content.
- Private preview/PDF reuse the existing approved field allowlist, contact-consent checks,
  Unicode renderer and fresh owner release authorization. No new public URLs or activation.
- Import uses the delivered IMP-01/02 review/confirmation lifecycle and Title/Description-only
  unclassified append. Durable source identities reject duplicates. Source changes invalidate
  reviews; current M2 serializable authorization coordinates production CV/Portfolio writers.
- Import opt-in: `Learning:ProjectImports:Enabled`, `Learning:ProjectImports:RuntimeRole`,
  plus existing `Learning:PrivateCv:Enabled` and `Learning:PrivatePortfolios:Enabled`.
  The role is provisioned explicitly with `LearningProjectImportRuntimePermissions.GrantSql`;
  it cannot mutate Portfolio, consent, ownership, identity, delete records or bypass RLS.
  All four import/CV/Portfolio tables must retain FORCE RLS and be owned outside runtime role.
- Existing switches: `Learning:PrivateCv`, `PrivatePortfolios`, `PrivateDiary`,
  `OwnerActivities`, `PeerActivities`, `Publications`, `XpRead` (`Enabled`/`RuntimeRole`).
  Classrooms additionally require verified Shared Groups persistence and Learning enabled.
- `kind`: SkillExchange=1, Pact=2, GrowthSelfReport=3, MentorshipOffer=4,
  MentorshipRequest=5, Circle=6, Connection=7. Circle stays unavailable without a verified
  resource binding/capability mapping. Requests cannot select arbitrary owners/modules.

## Controlled or unavailable requirements — not activated by this audit

| Method | Route | DTO | Authentication | Status / exact dependency | Flutter integration screen |
|---|---|---|---|---|---|
| PUT | `/api/v1/learning/setup/selections` | `LearningSelectionUpdateRequest`, `Idempotency-Key` → 204 | T | H: controlled host only | Teaching / learning skill selection |
| POST | `/api/v1/learning/setup/goals` | `LearningGoalUpdateRequest`, `Idempotency-Key` → 204 | T | H: controlled host only | Personal goals |
| PUT | `/api/v1/learning/setup/goals/{goalId}` | `LearningGoalUpdateRequest`, `Idempotency-Key` → 204 | T | H: controlled host only | Goal editor |
| DELETE | `/api/v1/learning/setup/goals/{goalId}` | `LearningRevisionRequest`, `Idempotency-Key` → 204 | T | H: controlled host only | Goal removal |
| GET | `/api/learning/home` | `LearningHomeResult` | T | H: unregistered controlled composition | Learning Home |
| — | No activated AI route | Dormant `[NonController] AiChatController`; no public route/verb contract | denied | H: actual AI policy producer/version and concrete transport revocation guarantee | Learning AI Chat |
| — | No cleanup endpoint/worker activation | Internal authenticated maintenance contracts only | denied | H: M2/M6/Product worker grant + retention/deletion eligibility including external stores | No client screen |
| — | No XP award/configuration route | Server-only trusted earning authority/configuration | denied | H: unapproved events, amounts, caps and thresholds remain unconfigured | XP read screen only |

Setup mutations/Home are not wired to the isolated test repository: it explicitly rejects production
connections, and no production `ILearningSkillCatalogueReader` supplies an approved current
catalogue/revision. A reviewed publisher/data source and M2-backed setup repository composition
(including profile revision initialization, catalogue coordination and operation reconciliation)
are required; M1 owns the adapter work once that authoritative catalogue input is established.
No dummy catalogue, fake setup completion or permissive authority is installed by this audit.
The P02 Setup **read** instead reuses the existing transactional persistence reader under
the real M2 serializable callback. It returns only the current owner's persisted snapshot
and durable revision, without changing stored selections, goals, revision or consent.
Missing/uninitialized/inconsistent revisions return 503, never synthetic empty success.
`Learning:SetupRead:Enabled` + `RuntimeRole` opt in explicitly; the deployment grant helper
`LearningSetupReadRuntimePermissions` grants only SELECT on revisions/selections/goals
and the existing owner lock/scope helpers. All three tables must retain FORCE RLS.
No runtime catalogue, write permission or completion grant is installed.
Other unresolved dependencies are preserved in `decisions/AND-M1-B5-P15-MENTORSHIP-REQUESTS.md`.

## Verified Flutter source mapping (P02)

Read-only source: `C:/Users/UT011663/Desktop/Andril_M1_UI_Preview/preview_app`,
Git HEAD `1b7839cdcfcea12e55d3df2dd701ac4e40683711` at inspection. External evidence
records inspected source hashes; the working files, rather than an assumed clean frontend
checkout, are the mapping evidence. No Flutter files/configuration were edited or released.
Paths below are relative to that checkout's `lib/features/learning/`.

| Backend surface | Actual Flutter screen/widget | Verified client contract / remaining wiring |
|---|---|---|
| Setup read, selection and goal operations | `profile/screens/learning_onboarding_screen.dart` (`LearningOnboardingScreen`), `profile/screens/learning_profile_screen.dart` (`LearningProfileScreen`) | `profile/data/datasources/learning_remote_data_source.dart` uses `LearningEndpoint.setup/setupSelections/setupGoals` and existing versioned routes; `learning_setup_snapshot_dto.dart` parses revision/skill lists/goalId/text; `LearningSetupApiRepository` and `LearningDependencies.setupRepository` provide opt-in session-backed transport. Production mutation/Home authority remains held. Screen existence is not proof that every screen instance injects the remote repository. |
| CV list/editor/template/preview/PDF | `cv_maker/presentation/screens/cv_editor_screen.dart`, `cv_template_selection_preview_screen.dart` | Actual editor still reports locally saved drafts and pending remote persistence; no verified `/api/learning/cvs` transport was found. Flutter owner must connect private edit DTOs and preview/PDF consent handling. |
| Portfolio editor/template | `portfolio_maker/presentation/screens/portfolio_editor_screen.dart`, `portfolio_template_selection_preview_screen.dart` | Backend routes exist; source search found no generic `/api/learning/portfolios` remote transport. Preserve local flow until explicit adapter injection. |
| Portfolio-to-CV import | `portfolio_maker/presentation/widgets/portfolio_cv_import_sheet.dart` (`PortfolioCvImportSheet`) | `data/services/learning_cv_import_api_adapter.dart` (`LearningCvImportRemoteDataSource`) uses exact review/confirm routes and explicit selection. Default `PortfolioCvImportService()` has no remote data source; actual deployment must inject it. No false mobile E2E completion claim. |
| Learning Home / XP | `home/screens/learning_home_screen.dart` (`LearningHomeScreen`), `home/widgets/learning_progress_card.dart` | No verified backend Home/XP transport wiring in the inspected Learning API client allowlist. Home completion depends on authoritative catalogue; XP awards remain unconfigured. |
| Exchanges | `skill_exchange/presentation/screens/skill_exchange_hub_screen.dart` | Backend `activities/SkillExchange`; no verified generic activity transport in current client allowlist. |
| Pacts | `pacts/presentation/screens/learning_pacts_hub_screen.dart`, `learning_pact_progress_screen.dart` | Backend `activities/Pact`; remote integration remains frontend work. |
| Growth / Mentorship | `growth_mentorship/presentation/screens/my_growth_dashboard_screen.dart`, `learning_mentorship_hub_screen.dart`, `request_mentorship_screen.dart`, `mentorship_agreement_screen.dart` | Backend GrowthSelfReport/MentorshipOffer/MentorshipRequest plus exact-offer publication; frontend transport must preserve current authority and expected revisions. |
| Connections | `connections/presentation/screens/learning_connections_screen.dart` | Backend `activities/Connection`; remote wiring not verified. |
| People / Classrooms | `discovery/presentation/screens/learning_partner_explorer_screen.dart`, `classrooms/presentation/screens/learning_classrooms_hub_screen.dart` | Actual screens exist; Classroom `group_contracts/learning_group_contract.dart` is a contract seam, not proof of live Learning discovery transport. |
| Circles | `circles/presentation/screens/learning_circles_hub_screen.dart` | Backend remains unavailable without authoritative M5 binding/capability map; UI cannot infer grants. |

No Diary screen-to-network implementation was verified in the inspected Learning source.
Flutter screen code and backend HTTP tests were inspected/executed separately; no device
or live-provider acceptance is claimed. Endpoint DTO compatibility is verified by real
HTTP JSON acceptance and OpenAPI, while mobile transport injection remains explicit work.

## Production configuration and migration readiness

Offline, non-mutating check: `pwsh -NoProfile -File scripts/ci/test-learning-readiness.ps1 -ConfigurationPath <effective-json>`.
Supply a redacted effective configuration file; it prints no tokens, connection strings or
role names. It verifies explicit role requirements/dependent opt-ins, rejects unsupported
Home/AI/Circle/cleanup/retention/award flags and checks migration source presence. It does
**not** certify a deployed database, connect to production, enable flags or apply migrations.

M2/M6 deployment gates: review generated SQL/backup/rollback first; apply Accounts before
Learning and Diary; apply Learning private activities and publications before Peer V2;
apply all context-specific migration histories, not only `LearningDbContext`; reapply each
feature's narrow grant helper after migration reapplication. Verify role is non-owner,
NOSUPERUSER/NOBYPASSRLS, FORCE RLS on all protected tables, revoked PUBLIC function grants,
exact restricted runtime permissions and required owner helper provenance. The local
disposable PostgreSQL acceptance proves fresh migrations and least privilege, not hosted
readiness. P02 adds a model-neutral migration forcing RLS on the existing preference/revision
tables. Exact DDL-owner policies preserve existing trusted provisioning/revision triggers;
runtime roles remain non-owner and read-only. It creates no new data table or catalogue
source. Live activation stays disabled.

## Swagger and source evidence

Development-only, loopback-protected `/openapi/v1.json` and `/swagger` describe enabled
runtime routes; disabled/held APIs must not appear as production-ready. P01 adds explicit
CV editing/template/structured response and PDF content metadata and reuses the API-owned
OpenAPI registration for acceptance tests. Import retains its versioned DTOs/status mapping.
No duplicate aliases or version migrations are introduced.

Sources: `src/Andril.API/Program.cs`, `Extensions/Learning*RuntimeExtensions.cs`,
`Extensions/ControlledLearningActivitiesEndpointExtensions.cs`,
`Extensions/ControlledStructuredCvEndpoints.cs`, and
`Controllers/Learning/ControlledLearningProjectImportEndpoints.cs`.
Acceptance: `LearningApiAuditTests` and `LearningApiAuditPostgresTests`, alongside the
mandatory Learning/CV/Portfolio/peer regressions and legacy import acceptance.
The architecture contract adds only the exact private-import types and two explicit
CV editor routes authorized by this P01 production-registration request. It continues
to reject default activation, generic Learning persistence registration and anonymous
private endpoints; import enabled/disabled composition is verified separately.

## P04 consolidated completion and dependency register

This section is the current outstanding register. Earlier decision documents preserve
their historical approval/evidence context; their older dependency lists are not a claim
that already delivered publication, peer permissions or persisted Setup reads are missing.
No general implementation approvals are reopened.

### Verified completion / readiness boundary

- PR #673 delivers owner-scoped Setup GET, restricted SELECT-only persistence, FORCE RLS,
  actual PostgreSQL/HTTP acceptance, enabled/disabled registration and Swagger coverage.
- Private CV/Portfolio/Diary, Exchanges/Pacts/Connections, Growth, exact-offer Mentorship,
  explicit People disclosure, Classroom discovery and owner XP reads have reviewed opt-in
  production composition. Their flags remain disabled by default. This is not live activation.
- The inventory contains **36 distinct runtime method/route operations** (35 P01 plus
  the persisted Setup GET). Controlled-only Setup mutations and Home remain separate.
- Read-only Flutter source verification is retained above; transport path/DTO agreement
  does not certify remote service injection, a mobile release or device-to-backend E2E.
- P04 ran `test-learning-readiness.ps1` against both tracked `appsettings.json` and
  `appsettings.Development.json`: `ValidOffline`, zero enabled Learning features,
  migration sources `Present`, database readiness `NotVerified`, activation `NotPerformed`.
  These files are not a claim about environment overrides, secrets or hosted configuration.
- Reused accepted P02/P03 evidence: PostgreSQL/HTTP 294 cases, Unit 7,324 cases,
  Security 1,766, Architecture 35, Release build and fixture cleanup passed. Corrected
  migration-list assertions were verified separately against retained passing cases.
  PR #673 integrated CI covered the reviewed incoming Social changes. P04 changes only
  this completion register, so no build/test rerun is required for unchanged source inputs.

### Exact remaining deliverables and accountable owners

| Dependency | Exact missing contract/data or evidence | Responsible owners / next integration work | Fail-closed state |
|---|---|---|---|
| Authoritative skill catalogue | Identify the real trusted publisher/storage and approved stable skill IDs, approval/lifecycle statuses and complete current revision. Supply an authoritative `ILearningSkillCatalogueReader.ReadCurrentAsync` implementation/source whose completeness/freshness and concurrent revision-change ordering can be verified. Display labels for client catalogue selection also need an approved published schema; opaque IDs must not become guessed names. | Product/M1/M5 establish approved catalogue data and publisher; M2/M6 review authority/revision coordination; M1 implements the source adapter and transport once those inputs exist. No new approval of already accepted selection rules is requested. | No synthetic/config-invented catalogue; selection mutations remain controlled-only. Existing preferences can be read without catalogue approval or completion. |
| Setup mutations / Home | Production composition for the existing `ILearningSetupMutationRepository` must coordinate current M2 authorization, catalogue revision, durable profile revision and operation receipts/ambiguous-commit reconciliation on one serializable boundary. Home needs authoritative current catalogue plus persisted eligible Learning selection and goal evidence; no copied completion flag. The existing isolated repository explicitly rejects production connection scope and must not be relabelled production. | M1 implements production composition under M2 transaction/lifecycle contracts and the above publisher's revision fence; M2/M6 validate coordination. This is remaining implementation conditional on the catalogue source, not a request for another general approval. | PUT selections and POST/PUT/DELETE goals remain unmapped in ordinary startup; Home remains unmapped. Owner Setup GET remains supported. |
| Learning Circle resources | Canonical M5 group resource kind and ID-to-Circle binding, with source-backed per-operation capability codes for goal read/create/edit/progress, lifecycle/block revocation coordination and membership verification. Current Classroom kind/membership or a domain Circle UUID is not that binding. | M5 supplies authoritative resource binding/capability map; M1 connects Circle persistence/API; M2/M6 review purpose and revocation enforcement. | Circle operations return unavailable until verified; no membership-derived write grant. |
| AI processing policy | Actual M2/M6-backed publication producer, approved current policy version/document/provider disclosures and immutable version/revocation ingestion. TC-01–05 and TD-01–07 approvals remain accepted; acknowledgement storage alone does not prove current processing permission. | M2/M6 establish producer/current approved version; M1 wires delivered acknowledgement and policy mechanisms to it. | No live dispatch or fabricated policy evidence. |
| AI concrete transport | Concrete provider transport contract with an enforceable dispatch-versus-revocation ordering point, acceptance/receipt semantics, cancellation and ambiguous-dispatch reconciliation. Specify the real guarantee; no claim that cancellation can retract an already accepted provider request. Integrate the delivered journal/result boundary without DB locks across external calls or automatic replay. | M2/M6 and transport owner establish accepted guarantee/adapter evidence; M1 implements concrete fencing/integrated synthetic-provider acceptance within it. | Unsupported transport stays denied; no live provider activation or private document tool access. |
| Cleanup authorization / retention | Authenticated restricted maintenance-worker identity and exact grant, current policy/hold-based deletion eligibility, scope, audit/idempotency evidence and external-store coverage/receipts. Product-approved retention/deletion rules and the actual worker authority are required; no duration can be inferred from a UI proposal. | M2/M6 establish worker/grant/revocation coordination; Product approves eligibility/retention rules; external-store owners supply cleanup receipts; M1 integrates the delivered mechanisms. | Scheduled retention and unsupported cleanup remain disabled. No elevated client endpoint, arbitrary worker identity or automatic policy. |
| Learning XP earning | Approved versioned event names, exact amounts, trusted completion/verification producers, reversal/correction authority, caps, levels and thresholds. Infrastructure and owner read routes exist; configuration is deliberately empty. | Product/M1/M3/M6 approve the actual reward configuration and trusted producers; M1 wires approved configuration/award processing. | No earning from likes/messages/purchases/connections or synthetic fixtures; no conversion to Flight Points/coins. |
| Flutter remote injection / device E2E | Bind the verified remote repositories/services to actual screen instances and current session, implement absent private CV/Portfolio/activity/discovery adapters against this inventory, and test JSON/error/consent behavior on the intended app build. Current local-save/default-service flows are documented above. | Flutter/M1 frontend owner implements client injection and device acceptance with backend owner support. Frontend files were inspected read-only and not released by P04. | Local/unsupported client flows must not claim remote success. No client-derived ownership or permission. |
| Hosted production release | Reviewed effective deployed configuration, migration SQL/ordered histories, backup/rollback acceptance, applied migration records, exact runtime-role grants and FORCE RLS/provenance probes against the target environment. Offline source readiness and disposable DB success do not establish those facts. | M2/M6/release operator owns deployment verification and activation; M1 supplies scripts/inventory and resolves concrete findings. | No hosted migration, broad data access, role grant or flag activation is performed in this delivery. |

No further independent backend feature is asserted complete solely from this register.
The remaining source adapters can be designed under existing authority, but cannot supply
missing approved catalogue data, policy versions, provider guarantees, resource capabilities
or maintenance eligibility. Delivered mechanisms and all holds remain preserved.

## B6-P06 controlled AI transport contract (not part of the 36 production operations)

Explicit test/review hosts may call `MapControlledLearningAi` and
`UseControlledLearningAiPrivacy`. Production Program does not invoke them.
`AddControlledLearningAiOpenApi` supplies API-owned OpenAPI generation and bearer metadata.
All operations require authentication, server-resolved Learning identity and no-store responses.
No account/profile/module/entitlement fields are accepted. Missing composed authorities return
503; this is not an activation flag or proof of production readiness.

| Method | Route | Request / response | Flutter integration |
|---|---|---|---|
| GET | `/api/v1/ai/learning/acknowledgement` | `{ acknowledgement: null or { policyVersion, acknowledged, revision: { generation, version } } }` | AI notice state; null means no acknowledgement, never permission |
| POST | `/api/v1/ai/learning/acknowledgement` | `{ operationId, reviewedPolicyVersion, expectedRevision? }` → notice envelope | Explicit review of server-published current notice only |
| POST | `/api/v1/ai/learning/acknowledgement/revoke` | `{ operationId, expectedRevision? }` → notice envelope | Revoke notice evidence; processing consent is separate |
| POST | `/api/v1/ai/learning/tools/{tool}` | `{ query }` → existing privacy-filtered tool result | Exactly `search_classrooms` or `discover_learning_partners`; no writes |
| POST | `/api/v1/ai/learning/conversations/{conversationId}/messages` | `{ operationId, text }` → 204 after atomic result persistence, never provider text | Controlled existing-conversation submission; not a start/admission bypass |

HTTP outcomes: 400 malformed/invalid input, 401 unauthenticated, 403 denied,
409 stale/conflicting/unknown commit or reconciliation required, 503 unavailable authority.
Both Free and Premium use the existing 500-Unicode-text-element validation. Clients must not
replay an ambiguous mutation or infer processing permission from notice acknowledgement.
New conversation creation, history publication and live dispatch are not enabled here.
Existing durable repositories, synthetic dispatch tests and authority guards remain unchanged.

Operational request to M2/M6 and the transport owner: supply the actual approved policy
producer/current publication/version and revocation feed; concrete transport claim-to-send
and revocation guarantees with ambiguous-send reconciliation; and approved server admission,
quota/budget configuration and authority. No numeric quotas or Premium entitlements are invented.
Production repository composition must also satisfy existing schema/RLS/cleanup gates.

## B6-P07 private AI history composition

Three additional GET contracts are implemented using the production `andril_ai` mappings
and the real M2 serializable Learning owner callback. They remain default-off under
`Learning:AiHistory:Enabled`; enabling composition requires `RuntimeRole` and an explicitly
supplied current `IAiPrivacyNoticeGate`. Missing policy authority is not replaced by notice
acknowledgement or configuration. The offline readiness checker continues to hold activation
until that policy source is delivered. These are not three newly activated production APIs.

| Method | Route | Response | Flutter screen |
|---|---|---|---|
| GET | `/api/v1/ai/learning/conversations?limit={1..100}` | `AiHistoryPage<AiConversationSummary> { items }` | Private Learning AI conversation list |
| GET | `/api/v1/ai/learning/conversations/{conversationId}` | `AiConversationSummary` | Resume conversation metadata |
| GET | `/api/v1/ai/learning/conversations/{conversationId}/messages?limit={1..100}` | `AiHistoryPage<AiHistoryMessage> { items }`, chronological recent messages | Private conversation history |

Summaries contain only conversationId/createdAtUtc/lastSavedUserMessageAtUtc/expiresAtUtc;
messages contain only messageId/role/text/savedAtUtc. No account, profile, operation, quota or
provider evidence is returned. Bearer authentication and confirmed identity are required.
Invalid limits/empty references are 400; missing/foreign/inactive/deleted/expired scopes deny
without foreign metadata (403); unavailable policy/storage returns sanitized 503.
Current actor and processing/privacy consent are checked before storage and before release.
Reading does not extend expiry or change any data. Errors/challenges are no-store.

The history role has only SELECT on conversations/messages and the existing narrow owner
scope functions. Production composition verifies FORCE RLS on both tables, non-owner/non-bypass
role status and absence of write/column grants. SQL grants are operator-reviewed preparation,
never startup mutations. No isolated repository is relabelled production.

Admission remains an explicit dependency: `IAiOperationRepository.AdmitAsync` requires an atomic
current-policy/eligibility/quota/budget reservation plus user-message insert, stable operation
reconciliation and the approved production configuration. Its existing prototype constants
must not become production quotas or Premium entitlements. M2/M6 must supply the pending
policy producer/publication and admission authority/configuration; the transport owner must
verify live dispatch/revocation guarantees. No new-conversation, provider or quota bypass is
registered in this history delivery. The two controlled tools and 500-character limit remain
unchanged. Live dispatch remains disabled.

## B6-P13 verified AI handover

[PR #694](https://github.com/Thulaanchan/Andril-Backend/pull/694) merged as
`5b2b9f8573becf4ddaca1fad2e537089cff1f598`. Both build-and-test checks and
social-questionnaire-postgres succeeded; gallery-postgres was skipped. This verifies
the scoped history delivery, not live AI activation. The 36-operation Learning inventory
above is unchanged; the five controlled AI operations and three default-off history reads
are additional integration contracts with the activation restrictions below.

| Frontend flow | Verified contract | Integration readiness |
|---|---|---|
| Notice state, explicit acknowledgement and revocation | Three acknowledgement operations in B6-P06 | Client DTO/error handling can be integrated against a controlled host. Production requires the authoritative current policy publication and revocation source; acknowledgement alone is not processing permission. |
| Classroom and Learning partner search | `POST /api/v1/ai/learning/tools/{tool}` | Controlled-host integration only; exactly the two named read-only tools, current authorization and privacy-filtered output. No joining, messaging or private-document access. |
| Submit a message to an existing conversation | `POST /api/v1/ai/learning/conversations/{conversationId}/messages` | Controlled synthetic-provider integration only. Maximum 500 Unicode text elements for Free and Premium. No new-conversation/admission bypass or automatic replay after ambiguous outcomes. |
| Conversation list, metadata and private message history | Three GET operations in B6-P07 | Frontend contracts are ready for controlled integration; production history registration remains default-off and requires verified current privacy authority, restricted runtime role and FORCE RLS. |
| Start a new conversation or dispatch to a live provider | No enabled production contract | Unavailable. Do not invent an endpoint, quota, entitlement or successful local fallback. |

Clients must use the existing authenticated session, accept server-owned identity, handle
400/401/403/409/503 as applicable, and treat unavailable authority as denied functionality.
No frontend/device E2E verification or deployed endpoint availability is claimed here.

Outstanding operational owners remain M2/M6 for the approved processing-policy producer,
current publication/version, revocation and admission/quota/budget authority; the transport
owner with M2/M6 must verify concrete dispatch/revocation and ambiguous-send guarantees.
The release operator must verify production schema, restricted grants, FORCE RLS and effective
configuration before activation. Live AI dispatch remains disabled.

## B6-P14 catalogue, Setup commands and persisted Home

Decision: `DEC-M1-CAT-01` / `AND-M5-M1-CATALOGUE-AUTH-20261129` (user-supplied approval).
The existing 36-operation inventory gains six supported opt-in operations below; none is
activated by default. The earlier held Setup/Home rows describe their previous delivery state
and are superseded by this section. No production skill publication is supplied or inferred.

| Method | Route | Request / response | Authentication / outcomes | Frontend integration |
|---|---|---|---|---|
| GET | `/api/v1/learning/catalogue/skills` | `LearningCatalogueResponse { revision,categories:[{categoryId,name}],skills:[{skillId,categoryId,name}] }` | C Learning owner; 200/401/403/503 | Setup skill selectors; approved active identities only |
| PUT | `/api/v1/learning/setup/selections` | Existing `LearningSelectionUpdateRequest { expectedRevision,teachingSkills,learningSkills }` → 204 | C owner; Idempotency-Key; 204/400/401/403/409/503 | Existing Setup selection transport |
| POST | `/api/v1/learning/setup/goals` | Existing `LearningGoalUpdateRequest { expectedRevision,text }` → 204 | C owner; Idempotency-Key; 204/400/401/403/409/503 | Existing Setup goal transport |
| PUT | `/api/v1/learning/setup/goals/{goalId}` | Existing `LearningGoalUpdateRequest` → 204 | C owner; Idempotency-Key; 204/400/401/403/409/503 | Goal editing |
| DELETE | `/api/v1/learning/setup/goals/{goalId}` | Existing `LearningRevisionRequest { expectedRevision }` → 204 | C owner; Idempotency-Key; 204/400/401/403/409/503 | Explicit goal removal |
| GET | `/api/learning/home` | Existing `LearningHomeResult { state,home:{revision,skills,goals} }` | C owner plus current catalogue-backed completion; 200/401/403/503 | Learning Home private preferences projection |

Registration switches are `Learning:Catalogue`, `Learning:Setup`, `Learning:Home`; each requires
Enabled and a restricted RuntimeRole. Setup additionally requires Catalogue and SetupRead
composition. Reads/commands use current M2 serializable Learning authorization. Home requires
an eligible stored Learning selection and valid goal, not a client completion flag. An unpublished
catalogue is unavailable; retired historical selections are preserved without granting admission.
Skill changes recheck the catalogue revision inside the same transaction as preference revision
advancement and operation receipt insertion. Neither duplicate nor ambiguous mutations replay.
All responses, identity errors and failures are no-store; errors contain no protected diagnostics.

`contracts/openapi/learning-catalogue.v1.json` is the versioned frontend contract for these six
operations. `scripts/generate-learning-catalogue-models.py` deterministically generates
`contracts/flutter/learning_catalogue_v1.g.dart`; `--check` detects drift. These are transport
models, not installed Flutter screen wiring or device E2E verification. Existing screen mappings
above are unchanged; no frontend repository edits are included.

Product must review the unseeded packet `docs/learning/catalogue-product-review.json` and provide
the initial approved skills/categories/stable IDs and publication reference. M6 must bind the
administrator curation capability and current Product publication authority to the backend
`ILearningCatalogueCurationAuthority`, coordinated through commit/revocation. There is no public
curation endpoint or default grant. M2 must review/apply the receipt FORCE RLS migration before
the separate Learning catalogue history, narrow resource fence and runtime grants. No hosted
migrations or activation is performed. Pending AI policy/admission/transport, Circle binding,
cleanup/retention and XP earning authorities remain held as previously recorded.

## B6-P18 controlled catalogue publication readiness

`POST /api/v1/admin/learning/catalogue/publications` implements the versioned
`LearningCataloguePublishRequest` contract: `revision`, nullable `expectedRevision`,
`approvalReference`, categories (`categoryId`, `name`) and skills (`skillId`, `categoryId`,
`name`, `approved`, existing numeric status). `Idempotency-Key` is a required non-empty UUID.
Unknown fields, invalid identity/category references and malformed requests are rejected.
The response is 204 only for a known committed publication; 400 invalid request, 401 anonymous,
403 denied, 409 stale/duplicate/ambiguous operation and 503 unavailable authority/storage.
Never automatically replay 409. No private publication evidence is returned.

This administrative contract is not a new owner-facing Flutter operation. It is **disabled**
by default under `Learning:CatalogueAdministration:Enabled`. Startup requires an explicitly
provided `ILearningCatalogueCurationAuthority`, `ILearningCataloguePublisher` and exact M6
permission binding; configuration does not grant permission. The existing M6 module-scoped
permission handler checks the Learning scope, and the endpoint rechecks confirmed identity
and current permission immediately before delegating. The publisher authority must separately
verify the exact Product-approved complete payload, administrative MFA/session, lifecycle and
revocation coordination through commit. No default authority, database grant or Product
content is installed. The readiness checker holds administrative activation pending these
operational bindings. Versioned `/openapi/v1.json` documents the DTO and intent header when
the endpoint is explicitly composed; default startup maps no administrative route.

Setup/Preferences commands, current-catalogue validation, persisted Home admission and generated
Flutter catalogue/Setup models were delivered by PR #696 and are reused without reimplementation.
They remain default-off, and an unpopulated catalogue returns unavailable rather than fabricated
skills or setup completion. No Circle capability or AI processing permission is inferred from
catalogue publication or Learning eligibility.

Consolidated owner request (existing approvals are accepted):

| Owner | Exact remaining deliverable | Held behavior |
|---|---|---|
| Product and M6 | Approved complete initial catalogue payload/reference; exact Learning curation permission, required MFA/session checks and coordinated revocation source implementing `ILearningCatalogueCurationAuthority`. | Administrator curation and production content remain disabled; no default grants. |
| M5, with M2/M6 authorization review | Verified Circle-to-group resource binding, actual resource kind and goal read/create/edit/progress capability identifiers, lifecycle/blocking and transaction coordination. | Circle access remains unavailable; no inferred domain-ID membership or capability. |
| M2/M6 | Actual AI processing-policy producer, approved current version/publication and revocation ingestion, plus configured atomic admission/quota/budget authority. | Live AI and production admission remain unavailable; no invented quotas or Premium entitlements. |
| Transport owner with M2/M6 | Verified concrete claim-to-send/revocation guarantee and ambiguous-send reconciliation. | No live provider activation or automatic replay. |

The B6-P18 continuation clearance explicitly retains these operational holds while authorizing
independent API/publication implementation. No hosted migration or production activation occurs.

## B6-P19 verified frontend handover

PR #730 is merged as `1089d44fc527c2b4f4dac0aed952ddfce251c807`; both build-and-test checks
and Social PostgreSQL passed. Gallery was skipped. This confirms delivery of the gated
publication API, not administrator activation or production catalogue approval.

| Consumer | Ready contract | Remaining production gate |
|---|---|---|
| Learning Setup / Preferences | Owner Setup GET and the existing revision-aware selection and goal commands; versioned OpenAPI and generated Dart models listed in B6-P14. | Reviewed target configuration/grants and Product-approved current catalogue for skill selection. Missing publication remains 503. |
| Learning Home | Existing `/api/learning/home` private projection; authoritative persisted selection/goal completion and current catalogue fence. | Eligible Learning selection plus valid goal under current authority; no fabricated completion or feed. |
| Private AI history | Three owner-scoped GET contracts in B6-P07; implementation and CI delivery verified. | Explicit current policy/consent authority and restricted-role activation; history availability does not authorize generation. |
| Controlled AI UI integration | Acknowledgement/revocation, exactly two read-only tools and existing-conversation submission contracts in B6-P06. | Synthetic-provider acceptance only until actual policy, admission and transport authority arrive. No enabled new-conversation/live-dispatch contract. |
| Administrator review tooling | Gated publication POST and `/openapi/v1.json` contract in B6-P18. | Exact M6 permission/MFA/revocation and Product-approved complete payload; not an ordinary Flutter owner operation. |

The frontend may integrate these verified transport contracts with the existing authenticated
session and safe unavailable/conflict handling. This handover does not claim screen injection,
device E2E acceptance, deployed availability or permission to activate held endpoints.

The single current owner request is [M1 operational bindings](learning/M1_Operational_Owner_Request.md).
The [Product review packet](learning/catalogue-product-review.json) is finalized for review but
contains no proposed skill/category content; Product must supply or identify the actual proposal.
Earlier dependency rows remain historical context; this request consolidates the outstanding
concrete deliverables without reopening approved implementation decisions.
