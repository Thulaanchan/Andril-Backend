# M5 runtime API acceptance and Flutter handoff

The configured M5 surface contains 39 operations when Received Likes is explicitly enabled: 15 Shared Groups, 21 Social matching and relationship operations, and three Social questionnaire operations. With Received Likes disabled, the existing 37-operation baseline remains available. Actual ASP.NET Core and PostgreSQL acceptance verified the enabled 39-operation surface; a particular Development deployment must independently satisfy the migration, permission and HTTPS checks below. HTTP acceptance runs against ASP.NET Core and disposable PostgreSQL using isolated bearer confirmation. It verifies the backend contracts for Flutter. A live Flutter build, hosted Supabase login, provider traffic, and production activation require their own environment evidence.

## Prepare a secure development backend

1. Restore and build from the repository root with the .NET SDK in `global.json`. Use a disposable PostgreSQL 17 development database and a separately approved Supabase development project. Use an HTTPS project origin, the project's actual `ES256` or `RS256` signing algorithm, and the `authenticated` audience. Load `SupabaseAuth__ProjectUrl`, `SupabaseAuth__SigningAlgorithm`, `SupabaseIdentity__PublishableKey`, and `ConnectionStrings__AndrilAccounts` through local environment configuration or a secret provider. Configure the approved Terms, Privacy and Community Guidelines versions, languages and HTTPS URLs in `AccountPolicies`.
2. Generate and review the EF SQL for `AccountsDbContext`, `SocialDbContext` and `GroupsDbContext`. The Social and Group design-time factories only generate offline artifacts. The migration operator applies Accounts first, then Social (including the safety and consent migrations), then `scripts/database/install-canonical-entitlements.sql`, then Groups. Keep all four on the same database. Use a dedicated migration owner and an explicit, restricted runtime role for each opt-in surface. Use the same authorized database ownership boundary for the entitlement table and Group entitlement definer. Keep application schemas outside the Supabase client API and apply the existing posture for RLS, function grants and private identity tables.
3. Provision role memberships server-side. Use `SocialQuestionnaire__RuntimeRole`, `SocialMatching__RuntimeRole` and `SharedGroups__RuntimeRole` for the named restricted roles, with the applicable function and column grants. Keep Group principals out of the entitlement transition and journal grants. The Group startup check requires a separately authorized and auditable provisioning service login with explicit function grants. The installed relation supplies verified Free absence. An inaccessible or unsupported relation prevents Shared Groups startup. These boundaries are described in the [entitlement runbook](M5_Group_Entitlement_Authority.md).
4. Use a loopback Development host and enable only the scopes needed. `SocialQuestionnaire__EnablePersistence` enables questionnaire submit and self retrieval. `SocialMatching__EnablePersistence` enables relationship and safety operations. Enable distance discovery with `SocialMatching__EnableDistanceDiscovery` and supply approved `SocialMatching__Location__CellSizeDegrees` and `SocialMatching__Location__MaximumAge`. Enable `SocialMatching__EnableInterestSelections` and `SocialMatching__EnablePersonality` separately. `SharedGroups__EnablePersistence` requires one or more of `SharedGroups__EnableLearning`, `SharedGroups__EnableHobbies` and `SharedGroups__EnableSocial`. Keep location absent until the user consents and provision catalogue entries through the authorized operator.

Generate the offline SQL files with the installed EF Core 10 tool and the checked-in projects. Run these commands in a separate shell with a nonconnecting model-only Accounts setting. The file names below are local build outputs.

```powershell
$env:ConnectionStrings__AndrilAccounts = 'Host=127.0.0.1;Port=1;Database=andril_model_only;Username=unused'
dotnet ef migrations script --context AccountsDbContext --project src/Andril.Persistence --startup-project src/Andril.API --output accounts.sql
dotnet ef migrations script --context SocialDbContext --project src/Andril.Persistence --startup-project src/Andril.API --output social.sql
dotnet ef migrations script --context GroupsDbContext --project src/Andril.Persistence --startup-project src/Andril.API --output groups.sql
```

After configuring the identified development database connection for the migration operator, apply one reviewed baseline on an empty development database.

```powershell
psql -X -v ON_ERROR_STOP=1 -f accounts.sql
psql -X -v ON_ERROR_STOP=1 -f social.sql
psql -X -v ON_ERROR_STOP=1 -f scripts/database/install-canonical-entitlements.sql
psql -X -v ON_ERROR_STOP=1 -f groups.sql
```

Run `dotnet run --project src/Andril.API --no-launch-profile` with `ASPNETCORE_ENVIRONMENT=Development` and `ASPNETCORE_URLS=https://localhost:5081` in the development shell. Configure the local trusted HTTPS certificate used by ASP.NET Core. Development OpenAPI is available at `/openapi/v1.json` on the loopback host. Flutter sends `Authorization: Bearer <signed-in-user-access-token>` on protected requests. Keep credentials out of commands, request logs and committed settings.

For the relational acceptance gate, load `ANDRIL_M2_TEST_POSTGRES` securely with the disposable loopback maintenance connection, database `postgres`, and fixture creation privileges. Then run the same commands used for backend verification.

```powershell
pwsh -NoProfile -File scripts/ci/run-member-05-social-db.ps1
dotnet test tests/Andril.UnitTests -c Release
dotnet test tests/Andril.SecurityTests -c Release
dotnet test tests/Andril.ArchitectureTests -c Release
dotnet build Andril.slnx -c Release
```

## Optional Received Likes runtime

Decision [AND-M5-LEAD-RECEIVED-LIKES-20261129-01](M5_Received_Likes_Disclosure_Decision.md) permits genuinely new, explicitly authorized positive disclosure to eligible Free and Premium Social recipients equally. Follow the [Flutter acknowledgement contract](M5_Social_Matching_Flutter_Integration.md). Existing historical positives and negative decisions remain private. Receiving a like grants no matching, chat, call or cross-module authority.

Apply `20261129040000_ReceivedLikesDisclosure` through the migration owner on the same Accounts/Social database. It records current acknowledgement and exact positive-decision evidence, preserves prior-pass history and fails closed for ambiguous legacy pairs. The migration grants no runtime function permissions automatically. Keep the four new evidence tables inaccessible to the application role, including column grants, and retain forced RLS and immutable evidence protections.

Through the separately authorized database operator, grant the restricted Social matching role EXECUTE only on:

- `andril_social.acknowledge_received_like_disclosure(uuid,text,boolean)`
- `andril_social.authorize_received_like(uuid,uuid,uuid,text)`
- `andril_social.read_received_likes(uuid,timestamptz,uuid,integer)`

Keep existing role and function grants unchanged. Set `SocialMatching__EnableReceivedLikes=true` only with `SocialMatching__EnablePersistence=true` and current accepted database migrations. Startup fails closed for missing functions, missing function grants, owner/bypass privileges, missing forced RLS or direct evidence-table access. Default-off deployment discovers neither new route. No Supabase client schema or public table grant is required.

The versioned extension is `contracts/openapi/social-received-likes.v1.yaml`; the existing `social-matching.v1.yaml` records the two optional evidence fields on positive writes. Compare `/openapi/v1.json` against all four M5 contracts when enabled, using the project-trusted HTTPS chain and normal certificate validation. Expect 39 unique M5 operations and no chat, call or contextual AI route. The new operations are `POST /api/v1/social/relationships/disclosure-acknowledgements` and `GET /api/v1/social/relationships/received-likes`.

Run the full exact PostgreSQL manifest gate and focused Received Likes acceptance before activation. Preserve every existing mandatory identity and append the new cases to the actual inventory. Verify confirmed owned Social scope, current Free/Premium parity, consent, historical privacy, prior passes, reciprocal-only matching, safety/lifecycle invalidation, deterministic pagination, transaction rollback, concurrency and restricted function access. Hosted authenticated acceptance requires genuine confirmed Supabase accounts and credentials; fixture bearer authentication is not hosted acceptance.
## Requirement-to-endpoint acceptance matrix

| Requirement | Verified method and path | Acceptance evidence |
| --- | --- | --- |
| Active definition and private questionnaire | `GET /api/v1/social/questionnaires/active`, `POST /api/v1/social/questionnaires/responses`, `GET /api/v1/social/questionnaires/responses/me` | Authenticated definition, complete/skip, owner readback, duplicate prevention, outage and module isolation |
| Discovery preferences, consented location and reciprocal filters | `PUT /api/v1/social/matching/preferences`, `PUT, DELETE /api/v1/social/location`, `GET /api/v1/social/explore` | Current evidence on both profiles, withdrawal, approximate distance only, no raw location in cards |
| Private interest selections | `GET /api/v1/social/matching/interests/catalogue`, `GET, PUT /api/v1/social/matching/interests/me` | Approved catalogue, owner-only storage, retirement and ranked discovery |
| Questionnaire-bound archetype | `GET /api/v1/social/matching/personality/me`, `PUT /api/v1/social/matching/personality/preferences`, `PUT /api/v1/social/matching/personality/confirmation` | Current completed response, explicit owner choices and privacy-safe ranking |
| Social relationship lists | `GET /api/v1/social/relationships/sent-likes`, `GET /api/v1/social/relationships/mutual-connections` | Bounded authenticated pages, outgoing positives, active mutual matches and current safety authority |
| Newly authorized Received Likes | `POST /api/v1/social/relationships/disclosure-acknowledgements`, `GET /api/v1/social/relationships/received-likes` | Explicit current-policy sender evidence, exact new positive, safe owned page, current eligibility, prior-pass and safety exclusion, zero implicit communication grants |
| Mutual relationship and revocation | `POST /api/v1/social/relationships/interest`, `GET /api/v1/social/relationships/{targetProfileId}/status`, `POST /api/v1/social/relationships/{targetProfileId}/revoke`, `DELETE /api/v1/social/relationships/{targetProfileId}` | Private unilateral intent, one committed reciprocal match under concurrent requests, independent revocation |
| Social safety | `PUT, DELETE /api/v1/social/safety/blocks/{targetProfileId}`, `PUT /api/v1/social/safety/restrictions/{targetProfileId}` | Verified actor, no disclosure of blocker, restricted human authority, match and Zone discovery suppressed |
| Classroom, Club and Zone creation and settings | `POST /api/v1/groups`, `GET /api/v1/groups/{groupId}`, `PUT /api/v1/groups/{groupId}/configuration`, `GET /api/v1/groups/discover` | Canonical Free/Premium transitions, capacities and downgrade, atomic creation, scope and host rights |
| Participation and admission | `GET /api/v1/groups/{groupId}/participation/me`, `POST, DELETE /api/v1/groups/{groupId}/join-requests`, `POST /api/v1/groups/{groupId}/join-requests/cancel`, `GET, POST /api/v1/groups/{groupId}/admissions`, `POST /api/v1/groups/{groupId}/leave`, `DELETE /api/v1/groups/{groupId}/members/me` | Scoped private participation, duplicate requests, host handling, final-slot races and departure |
| Group safety and educator provisioning | `PUT /api/v1/groups/safety/{module}/blocks/{profileId}`, `PUT /api/v1/groups/safety/{module}/restrictions/{profileId}`, `PUT /api/v1/groups/learning/educators/{profileId}` | Module isolation, authorized grants, visibility and admission safety |
| Session revocation and module switching | Existing account starter selection only. No published M5 session or switch operations. | The controlled M2 lifecycle writer rotates epochs and revokes consent in local PostgreSQL. Production switching still needs durable authentication lifecycle and deployed M2 writers. |
| Contextual AI offer, decision, status, withdrawal and dispatch | Dormant | PostgreSQL consent and audit tests use explicit fixture authorities. A deployed session boundary, approved private conversation and interaction evidence, quota, budget, cancellation and late-result delivery remain pending. |
| Chat and calls | Dormant for M5 | A committed match or Group membership confers no transport permission. M4 still needs production conversation ownership, durable transport enforcement and revocation. |

## Flutter calls

Use the current definition's question and option identifiers. To explicitly skip, send `POST /api/v1/social/questionnaires/responses` with `{"version":"v1","skip":true,"answers":[]}`. Read the current response from `/api/v1/social/questionnaires/responses/me`. A skipped response cannot supply an archetype confirmation. A complete submission must contain the current definition's full set of choices. Save `PUT /api/v1/social/matching/preferences` before sending partner personality preferences.

To create an explicitly private Zone, send `POST /api/v1/groups` with `{"module":"social","groupKind":3,"name":"Study Zone","isDiscoverable":false}`. Use the resulting `Location` and scope to refresh the Group. For an authorized visible Group, use the same module and kind in the request body and the `requestId` returned to the host for admission. Keep account IDs, coordinates, questionnaire choices and pending request handles out of screen analytics and persistent logs. Clear local scoped data on logout, switch, or authorization loss.

## Deferred requirements

The task handoffs and checked-in readiness history identify Tasks 237–244 as a batch. They do not provide an authoritative requirement for each number. Subsequent verified work now covers questionnaire persistence and owner HTTP, Social discovery, matching, location and safety, and scoped Group creation, discovery, admission and limits. Exact numeric task closure remains unverified. The open requirements include production session and switch revocation, M4 chat/call authority, Contextual AI consent HTTP and generation, Group inactivity/archive/restoration policy, and any questionnaire history retention, provider pricing or completed AI content retention decision that still lacks approval.

The detailed contracts and client behaviors are in the [Social questionnaire OpenAPI](../contracts/openapi/social-questionnaire.v1.yaml), [Social matching Flutter guide](M5_Social_Matching_Flutter_Integration.md) and [Shared Groups Flutter guide](M5_Shared_Groups_Flutter_Integration.md).

## M5 Development Quick Start and Swagger Enablement Guide

### 1. Root Cause of Missing Endpoints in Default Swagger

When cloning `Andril-Backend` on a fresh development machine and launching `Andril.API` out of the box, Swagger UI displays only **23 operations** (22 common/account/notification operations, plus exactly one public M5 questionnaire endpoint: `GET /api/v1/social/questionnaires/active`).

The remaining 38 M5 endpoints (covering Social Questionnaire submissions/responses, Social Matching, Interests, Personality, Distance Discovery, Received Likes, and Shared Groups) are not registered by default due to deliberate security gating:
1. **`[NonController]` Attribute Isolation:** All M5 controller classes (except `SocialQuestionnaireDefinitionsController`) are marked with `[NonController]` to maintain a fail-closed perimeter.
2. **Dynamic Feature Providers:** In `Program.cs`, custom MVC application feature providers (`AddControlledSocialQuestionnaireResponses`, `AddControlledSocialMatching`, and `AddControlledSharedGroups`) only dynamically discover and add these controllers when specific configuration flags (`SocialQuestionnaire:EnablePersistence`, `SocialMatching:EnablePersistence`, `SharedGroups:EnablePersistence`) evaluate to `true`.
3. **Default-Off Settings:** A fresh repository clone does not define M5 persistence keys in `appsettings.json` or `appsettings.Development.json`, so all gating booleans default to `false`.
4. **Fail-Closed Startup Checks:** If these persistence flags are enabled without an accessible PostgreSQL database configured with the required schema migrations and restricted runtime roles (`andril_social_runtime`, `andril_groups_runtime`), hosted startup checks (`SocialPersistenceStartupCheck`, `MatchingStartupCheck`, `GroupsStartupCheck`) immediately abort application startup to prevent exposing broken or unauthorized endpoints.
5. **Dormant Boundaries Preserved:** Social Contextual AI (`POST /api/v1/social/ai/recommendations`) is strictly dormant (`[NonController]`, `[NonAction]`), and `GroupDormancyWorker` remains unregistered as a background service in `Program.cs`. Permanent group deletion remains disabled.

### 2. Step-by-Step Local Development Setup

To safely discover and test all 39 M5 endpoints in Swagger UI and OpenAPI v1:

#### A. Prerequisites
- **.NET SDK:** .NET 10 SDK (`10.0.400+` per `global.json`).
- **PostgreSQL:** PostgreSQL 17 running locally on loopback port `5432` with access to a maintenance user (e.g. `postgres`).

#### B. Database Preparation (`andril_dev`)
1. Create a dedicated development database:
   ```sql
   CREATE DATABASE andril_dev;
   ```
2. Apply schema migrations in exact dependency order:
   - **Accounts Schema:** Run migrations for `AccountsDbContext` (migration history table: `andril_identity."__EFMigrationsHistory"`).
   - **Social Schema:** Run migrations for `SocialDbContext` (migration history table: `andril_social."__EFMigrationsHistory_Social"`).
   - **Canonical Entitlements:** Execute `scripts/database/install-canonical-entitlements.sql` against `andril_dev`.
   - **Shared Groups Schema:** Run migrations for `GroupsDbContext` (migration history table: `andril_groups."__EFMigrationsHistory_Groups"`).

3. Provision required server-side roles and permissions:
   Separate maintenance accounts (`postgres`), migration owners, the dedicated application service login (`andril_app_service`), runtime execution roles (`andril_social_runtime`, `andril_groups_runtime`), and the auditable entitlement provisioning service (`andril_entitlement_provisioner`). Operators must supply secure, randomly generated passwords (`<PROVISIONER_PASSWORD>`, `<APP_SERVICE_PASSWORD>`) rather than static or committed credentials:
   ```sql
   -- Dedicated restricted application service login role
   DO $$ BEGIN
       IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'andril_app_service') THEN
           CREATE ROLE andril_app_service LOGIN PASSWORD '<APP_SERVICE_PASSWORD>' NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
       END IF;
   END $$;
   GRANT CONNECT ON DATABASE andril_dev TO andril_app_service;

   -- Entitlement provisioner role for Groups startup verification
   DO $$ BEGIN
       IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'andril_entitlement_provisioner') THEN
           CREATE ROLE andril_entitlement_provisioner LOGIN PASSWORD '<PROVISIONER_PASSWORD>' NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
       END IF;
   END $$;
   GRANT USAGE ON SCHEMA andril_economy TO andril_entitlement_provisioner;
   GRANT EXECUTE ON FUNCTION andril_economy.apply_subscription_transition(uuid,uuid,timestamptz,integer,timestamptz,text,text) TO andril_entitlement_provisioner;
   GRANT EXECUTE ON FUNCTION andril_economy.subscription_transition_revision(uuid) TO andril_entitlement_provisioner;
   REVOKE ALL ON ALL TABLES IN SCHEMA andril_economy FROM andril_entitlement_provisioner;

   -- Restricted Social runtime role
   DO $$ BEGIN
       IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'andril_social_runtime') THEN
           CREATE ROLE andril_social_runtime NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
       END IF;
   END $$;
   GRANT andril_social_runtime TO andril_app_service;
   GRANT USAGE ON SCHEMA andril_social TO andril_social_runtime;
   REVOKE CREATE ON SCHEMA andril_social FROM andril_social_runtime;

   GRANT EXECUTE ON FUNCTION andril_social.questionnaire_owner_visible(uuid) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.social_reciprocal_interest(uuid,uuid) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.try_form_social_match(uuid,uuid,uuid,timestamp with time zone) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.social_safety_lock() TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.social_safety_decision(uuid,uuid) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.set_social_block(uuid,boolean) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.set_social_restriction(uuid,boolean) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_social_matching_evidence(uuid,uuid,integer) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_social_interest_catalogue(uuid) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_own_social_interests(uuid) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.replace_own_social_interests(uuid,uuid[]) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_social_matching_interests(uuid,uuid,integer) TO andril_social_runtime;
   REVOKE EXECUTE ON FUNCTION andril_social.provision_social_interest(uuid,text,boolean) FROM andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_social_matching_personality(uuid,uuid,integer) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.set_social_archetype_confirmation(uuid,uuid,integer,integer,integer) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.set_social_personality_preferences(uuid,text,text,text) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.acknowledge_received_like_disclosure(uuid,text,boolean) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.authorize_received_like(uuid,uuid,uuid,text) TO andril_social_runtime;
   GRANT EXECUTE ON FUNCTION andril_social.read_received_likes(uuid,timestamptz,uuid,integer) TO andril_social_runtime;

   GRANT SELECT, INSERT ON andril_social.social_questionnaire_responses TO andril_social_runtime;
   GRANT SELECT, INSERT ON andril_social.social_questionnaire_answers TO andril_social_runtime;
   GRANT SELECT, INSERT ON andril_social.social_questionnaire_current_responses TO andril_social_runtime;
   GRANT SELECT, INSERT ON andril_social.social_directional_interests TO andril_social_runtime;
   GRANT UPDATE (is_positive, recorded_at_utc) ON andril_social.social_directional_interests TO andril_social_runtime;
   GRANT SELECT ON andril_social.social_matches TO andril_social_runtime;
   GRANT UPDATE (state, revoked_at_utc) ON andril_social.social_matches TO andril_social_runtime;
   GRANT SELECT, INSERT ON andril_social.social_matching_preferences TO andril_social_runtime;
   GRANT UPDATE (discoverable, show_me, min_age, max_age, min_distance_km, max_distance_km, languages, connection_goals, partner_social, partner_communication, partner_planning, revision) ON andril_social.social_matching_preferences TO andril_social_runtime;
   GRANT SELECT, INSERT ON andril_social.social_location_evidence TO andril_social_runtime;
   GRANT UPDATE (revision, latitude_cell, longitude_cell, observed_at_utc) ON andril_social.social_location_evidence TO andril_social_runtime;

   REVOKE ALL ON andril_social.social_profile_blocks FROM andril_social_runtime;
   REVOKE ALL ON andril_social.social_profile_restrictions FROM andril_social_runtime;
   REVOKE ALL ON andril_social.social_safety_audit FROM andril_social_runtime;
   REVOKE ALL ON andril_social.social_moderation_grants FROM andril_social_runtime;
   REVOKE ALL ON andril_identity.private_module_profiles FROM andril_social_runtime;
   REVOKE ALL ON andril_identity.account_demographics FROM andril_social_runtime;

   -- Restricted Shared Groups runtime role
   DO $$ BEGIN
       IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'andril_groups_runtime') THEN
           CREATE ROLE andril_groups_runtime NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
       END IF;
   END $$;
   GRANT andril_groups_runtime TO andril_app_service;
   GRANT USAGE ON SCHEMA andril_groups TO andril_groups_runtime;
   REVOKE CREATE ON SCHEMA andril_groups FROM andril_groups_runtime;

   GRANT EXECUTE ON FUNCTION andril_groups.owns_current_profile(uuid,text) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_group_details(uuid,text,uuid) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.create_group(uuid,text,integer,uuid,text,text,text,boolean) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.update_group(uuid,text,uuid,text,text,text,boolean,bigint) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.mutate_membership(uuid,text,uuid,uuid,text,bigint) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.write_authority(text,uuid,text,boolean) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_profile_evidence(uuid,text,uuid) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_participation_evidence(uuid,text,uuid) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_group_capacity(uuid,uuid) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_discovery(uuid,text,integer,text,integer) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_own_participation(uuid,text,uuid) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.read_host_requests(uuid,text,uuid,uuid,integer) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.creator_entitlement(uuid,text) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.pair_is_blocked(uuid,uuid,text) TO andril_groups_runtime;
   GRANT EXECUTE ON FUNCTION andril_groups.profile_is_restricted(uuid,text) TO andril_groups_runtime;

   REVOKE ALL ON ALL TABLES IN SCHEMA andril_groups FROM andril_groups_runtime;
   REVOKE ALL ON ALL TABLES IN SCHEMA andril_economy FROM andril_groups_runtime;
   REVOKE ALL ON ALL TABLES IN SCHEMA andril_identity FROM andril_groups_runtime;

   -- Application service schema usage and identity persistence
   GRANT USAGE ON SCHEMA andril_identity, andril_social, andril_groups, andril_economy TO andril_app_service;
   GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA andril_identity TO andril_app_service;
   GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA andril_identity TO andril_app_service;
   GRANT SELECT ON andril_social."__EFMigrationsHistory_Social" TO andril_app_service;
   GRANT SELECT ON andril_groups."__EFMigrationsHistory_Groups" TO andril_app_service;
   ```

#### C. Local Configuration (User Environment)
Configure local environment variables using the dedicated application service login without committing secrets:
```powershell
$env:ConnectionStrings__AndrilAccounts = "Host=127.0.0.1;Port=5432;Database=andril_dev;Username=andril_app_service;Password=<APP_SERVICE_PASSWORD>;Pooling=true"
$env:SocialQuestionnaire__EnablePersistence = "true"
$env:SocialQuestionnaire__RuntimeRole = "andril_social_runtime"
$env:SocialMatching__EnablePersistence = "true"
$env:SocialMatching__RuntimeRole = "andril_social_runtime"
$env:SocialMatching__EnableDistanceDiscovery = "true"
$env:SocialMatching__Location__CellSizeDegrees = "0.05"
$env:SocialMatching__Location__MaximumAge = "01:00:00"
$env:SocialMatching__EnableInterestSelections = "true"
$env:SocialMatching__EnablePersonality = "true"
$env:SocialMatching__EnableReceivedLikes = "true"
$env:SharedGroups__EnablePersistence = "true"
$env:SharedGroups__RuntimeRole = "andril_groups_runtime"
$env:SharedGroups__EnableSocial = "true"
$env:SharedGroups__EnableLearning = "false"
$env:SharedGroups__EnableHobbies = "false"
```

#### D. Launch and Verify

##### Option 1: HTTP Loopback Profile (Development Discovery)
Launch `Andril.API` using the HTTP development profile:
```powershell
dotnet run --project src/Andril.API --launch-profile http
```
- Open Swagger UI in your browser: `http://localhost:5080/swagger/index.html`
- Retrieve OpenAPI v1 JSON: `http://localhost:5080/openapi/v1.json`

> [!NOTE]
> HTTP on `localhost:5080` operates over loopback transport. Modern web browsers treat `http://localhost` as a Secure Context for client-side Web APIs, but loopback HTTP does not provide cryptographic TLS encryption.

##### Option 2: Trusted HTTPS Profile
To use HTTPS on `https://localhost:7080`, verify that the local ASP.NET Core developer certificate exists in `Cert:\CurrentUser\My`. Trusting the certificate into `CurrentUser\Root` requires running the trust command:
```powershell
dotnet dev-certs https --trust
dotnet run --project src/Andril.API --launch-profile https
```
> [!IMPORTANT]
> Running `dotnet dev-certs https --trust` triggers an interactive operating system security dialog requiring explicit workstation-owner approval. If running in an automated or non-interactive context, do not execute `--trust` without explicit operator consent. When launched over HTTPS without trusting the root, browsers will display a standard local certificate warning (`NET::ERR_CERT_AUTHORITY_INVALID`) while Kestrel binds and serves `https://localhost:7080`.

- Open Swagger UI in your browser: `https://localhost:7080/swagger/index.html`
- Retrieve OpenAPI v1 JSON: `https://localhost:7080/openapi/v1.json`

##### Verification Checklist
- Total host operations: Exactly **61 operations** (22 Core Identity/Account + 39 M5 Social & Groups operations).
- M5 operation distribution:
  - **Questionnaire:** 3 operations (`GET active`, `POST responses`, `GET responses/me`).
  - **Social Matching & Relationships:** 19 operations (Discovery preferences, locations, interests, personality, matches, explore, safety blocks/restrictions).
  - **Received Likes:** 2 operations (`GET received-likes`, `POST disclosure-acknowledgements`).
  - **Shared Groups:** 15 operations (Creation, details, configuration, discover, leave, own status, join-requests, admissions, safety blocks/restrictions, educator provisioning).
- Dormant endpoints: `POST /api/v1/social/ai/recommendations` MUST NOT appear in OpenAPI or Swagger.

#### E. Feature Configuration Provenance and Module Scopes

1. **Development Fixture Values vs. Production Policy:**
   - `SocialMatching__Location__CellSizeDegrees = "0.05"` (~5.5 km) and `SocialMatching__Location__MaximumAge = "01:00:00"` (1 hour) are verified development fixture values used for integration test validation. They must not be treated as approved production policies. Finalized production cell sizing and freshness thresholds remain governed by master decision record `AND-M5-MASTER-DECISIONS-20261129-01`.
2. **Route Discovery vs. Functional Module Activation:**
   - Shared Groups route discovery is enabled by `SharedGroups__EnablePersistence = "true"`.
   - In this development configuration, `SharedGroups__EnableLearning = "false"` and `SharedGroups__EnableHobbies = "false"`, while `SharedGroups__EnableSocial = "true"`.
   - Consequently, Classroom and Club group kinds are gated off at the business logic layer; only Social Zones (`groupKind: 3`) have active functional acceptance under this profile. Do not claim Classroom or Club functional acceptance without activating their respective module flags and authority prerequisites.

#### F. Authentication Acceptance Levels

To prevent ambiguity, API verification distinguishes three distinct tiers of authentication acceptance:
1. **Fixture-Authenticated HTTP Acceptance:** Tests executing against controller actions using synthetic bearer tokens via `TestAuthHandler` (such as integration test fixtures).
2. **Local PostgreSQL Persistence Acceptance:** Verified EF Core and direct Npgsql interactions against `andril_dev` confirming schema constraints, row-level security policies, role-switching (`SET ROLE`), and transactional consistency (e.g. the 125/125 passing M5 database manifest tests).
3. **Genuine Hosted Supabase Authentication:** Production-ready authentication against a live Supabase project issuing genuine ES256/RS256 JWTs to confirmed user accounts. Fixture authentication does not constitute hosted authentication acceptance.

#### G. Safe Service Shutdown and Restart

1. **Graceful API Shutdown:**
   Press `Ctrl+C` in the terminal hosting `Andril.API`. The application triggers `IHostApplicationLifetime.StopApplication()`, flushes logs, closes open database connection pools, and unbinds port `5080` (or `7080`).

2. **Clean API Restart:**
   Because all migrations and roles were committed durably to the PostgreSQL `andril_dev` database, restarting `Andril.API` does **not** require re-running database migrations or role setup scripts. Simply ensure the environment variables are active in the shell session and re-run:
   ```powershell
   dotnet run --project src/Andril.API --launch-profile http
   ```
   All 39 M5 endpoints will immediately be discovered and functional upon startup.

3. **Database Maintenance / Restart:**
   If the PostgreSQL daemon is restarted, ensure it is listening on loopback port `5432` before launching `Andril.API`. The API's hosted startup checks verify connection availability and role permissions on startup.

### 3. Troubleshooting Matrix

| Symptom / Error | Root Cause | Verified Resolution |
| --- | --- | --- |
| `ERR_CONNECTION_REFUSED` in browser when accessing `http://localhost:5080/swagger/index.html` | The `Andril.API` process is not actively running, was terminated, or was launched inside a sandboxed container without host network binding. | Ensure `Andril.API` is running directly in the host shell or with host network bypass enabled (`BypassSandbox: true`). |
| Swagger UI loads but displays only 23 operations (38 M5 endpoints missing) | M5 persistence environment variables (`SocialQuestionnaire__EnablePersistence`, `SocialMatching__EnablePersistence`, `SharedGroups__EnablePersistence`) are unset or `false`. | Export the required environment variables (`$env:SocialQuestionnaire__EnablePersistence = "true"`, etc.) before launching `Andril.API`. |
| HTTP 404 Not Found on `/swagger` or `/openapi/v1.json` | Accessing via `127.0.0.1:5080` or an external IP. `Program.cs` explicitly requires `Host: localhost` and loopback client/server addresses for OpenAPI and Swagger. | Access the endpoints using `localhost` explicitly in the URL: `http://localhost:5080/swagger/index.html`. |
| `InvalidOperationException: Shared Groups database privileges are invalid` or `Social persistence startup check failed` | The database roles (`andril_app_service`, `andril_social_runtime`, `andril_groups_runtime`, `andril_entitlement_provisioner`) or schema migrations are missing in `andril_dev`. | Run the database preparation scripts in Section 2B to provision all required schemas, tables, and role grants. |
| Browser displays SSL / Untrusted Certificate Warning on `https://localhost:7080` | ASP.NET Core HTTPS development certificate exists in `CurrentUser\My` but has not been added to the trusted root store. | Run `dotnet dev-certs https --trust` in an interactive workstation prompt (requires OS confirmation approval), or use `--launch-profile http` for local development. |
| MSB3026 / File lock error during `dotnet test`: *The process cannot access the file ... because it is being used by another process: "Andril.API"* | Running `dotnet test` attempts to build the solution and overwrite DLLs currently locked by the running `Andril.API` executable. | Pass `--no-build` to test commands when the API daemon is running: `dotnet test tests/Andril.IntegrationTests -c Release --no-build ...`. |


