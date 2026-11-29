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
