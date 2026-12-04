# M2 financial authority: controlled wallet reads

FA01–FA07 and the M5/M6 FA-DEP-01–04 scoped decisions dated 29 November 2026 authorize implementation and isolated QA. General activation still requires final independent implementation acceptance. The default configuration enables no new endpoint. This candidate uses the existing Andril.API host and HTTPS profile only.

## Runtime composition

`FinancialAuthority:ControlledQaWalletRead=true` is a Development-only attempt to compose the existing `GET /api/v1/economy/wallet`. It requires the existing matching loopback Accounts/Economy database configuration and an explicitly configured current-session source. Missing source configuration leaves the route unmapped. A missing, denied, malformed or unavailable source during a request returns a safe denial/error, never an authorized fabricated balance.

The registered adapter is `LiveWalletReadAuthority`; account resolution uses the canonical private account under a transaction-local, verified-subject read scope. Both initial and final checks require confirmed identity, the exact signed session identifier, current local session/lifecycle/eligibility, and a fresh provider query. No module, Premium or age condition is introduced. The adapter rejects purchases, settlements and non-wallet paths. No other finance/lifecycle/media group is activated.

The application read role must be separate from migration/bootstrap and writer roles. Each read rejects runtime superuser, BYPASSRLS, CREATEDB/CREATEROLE, ownership/membership of the protected table owner, effective authority-writer EXECUTE privileges and direct protected-state/wallet DML. Scoped RLS and server-only SQL parameters supply additional account isolation; session variables alone are not authentication. Clients must never receive database credentials.

## Provider source: required external integration

Configuration references (no values belong in tracked files):

- `ConnectionStrings:FinancialSessionAuthority` — a separate, least-privilege current-provider reader connection. Non-loopback connections require `SSL Mode=VerifyFull`.
- `FinancialAuthority:ProviderSessionProjection` — an approved `schema.function`, lower-case PostgreSQL identifiers, at most 63 characters per identifier.
- `FinancialAuthority:ProviderIssuer` — exactly the issuer pinned by `SupabaseAuth`.

The reader invokes the explicitly provisioned projection with two UUID parameters, verified subject and session. It requires exactly one row with these named columns:

| Column | Type | Contract |
| --- | --- | --- |
| subject_id | uuid | Requested verified subject |
| session_id | uuid | Requested verified provider session |
| issuer | text | Exact pinned project issuer |
| valid | boolean | Current owner-authoritative validity, including revocation, invalidation and all configured provider session policies |
| valid_until | nullable timestamptz | Actual additional policy expiry; NULL only means positively verified absence of an additional finite policy limit |
| checkpoint | text | Nonblank, nonsecret authority decision/checkpoint reference, at most 160 characters |

This is an application integration contract, **not a claim that Supabase ships this function or an introspection endpoint**. The provider/auth source owner must provision and verify the actual projection or broker against the real isolated project's current authority and policy. No hosted function, role, schema or provider configuration is created by this code. A copied local record, event timestamp, arbitrary `valid=true` routine or JWT-only implementation does not meet the contract. If current policy cannot be established, return a denial or fail the query. No configured lifetime, refresh limit, cache TTL or propagation window is invented. The request's actual JWT expiry and local registry horizon remain mandatory even when the provider has no additional finite expiry.

Supabase documents session identifiers and warns that row existence does not establish every session-policy condition. Its current upstream user endpoint also loads the session for session-bearing tokens; that behavior does not replace project-specific policy/source verification. References: [sessions](https://supabase.com/docs/guides/auth/sessions), [upstream authentication](https://github.com/supabase/auth/blob/master/internal/api/auth.go).

## Database and authorized writers

Apply existing Accounts, existing Economy, then `FinancialAuthorityDbContext` through the authorized migration identity, with history `andril_security_authority.__EFMigrationsHistory_Authority`. Never migrate automatically at application startup or edit a published migration. The new chain owns sessions, explicit wallet-read eligibility and an audit journal, plus the narrowly scoped canonical-account/wallet SELECT policies needed by a non-owner reader. It grants no runtime privileges and creates no deployment roles.

The deployment/bootstrap owner must separately assign only these capabilities to approved principals:

- Read role: schema USAGE; SELECT on canonical accounts, owner state, authority sessions/eligibility and wallet. No audit access, table DML or writer routine execution.
- Session revision reader: separate `ConnectionStrings:FinancialSessionRevisionReader` credential with schema USAGE on `andril_identity` and `andril_security_authority`, and SELECT only on canonical accounts and authority sessions. The protected current-session API checks its privileges and reads the owned local revision under RLS after positive provider standing; it never infers the revision from a JWT or cache. Non-loopback connections require `SSL Mode=VerifyFull`.
- Trusted provider synchronizer: schema USAGE and EXECUTE on `apply_session_event(uuid,uuid,uuid,uuid,text,bigint,timestamptz,text,text,text)` only.
- Accepted M6/backend eligibility writer: schema USAGE and EXECUTE on `apply_eligibility_event(uuid,uuid,uuid,boolean,bigint,text,text)` only.
- Current-provider reader: only its accepted read projection; no administrative or financial write capabilities.

Writer EXECUTE privilege authenticates the initiating service capability. No HTTP writer endpoint is introduced, no client can supply a granting decision, and writer credentials are not registered in the wallet read host. The trusted provider synchronizer must verify source events before calling the routine. Session registration/renewal accepts source-derived expiry, not a locally invented duration. Missing legacy sessions/eligibility are never initialized by reads. Revocation/invalidation tombstones prevent delayed registration or renewal from resurrecting access. Event replay checks complete intent; revision CAS rejects stale writes. Eligibility initialization/release requires an explicit authorized decision and Active account; denial may be recorded without creating an allow state. Every successful change and audit entry commits atomically. No writer changes purchased coins or ledgers.

## Consistency boundary

Readers take the shared subject transaction fence used by the existing lifecycle store's exclusive writer fence. New session/eligibility routines take that same fence exclusively; all relevant external administrative lifecycle drivers must do so as well. Local changes cannot commit through an in-flight read's fence. The existing wallet advisory lock follows the subject fence. After awaited work, the adapter rereads local authority, rechecks identity/token expiry and performs another current-provider query before the store commits and selects a response.

The authorization boundary is that final authoritative provider observation with unchanged locked local evidence, before completion of the read transaction. A local writer waiting behind the read commits afterward and denies the next request. An external change visible before the final source query must deny the current request. A change after the boundary cannot recall an in-flight response; there is no distributed atomicity claim. Missing visibility guarantees keep the affected real-provider activation gate closed.

## Verification attribution

`FinancialAuthorityPostgresTests` exercises real migrations, dedicated restricted PostgreSQL roles, actual registry/writer routines, the actual main Program/adapter/resolver and persisted two-account balances. Provider HTTP/JWKS and the provider projection are controlled test dependencies. These tests are not genuine Supabase QA synchronization, operator Swagger interaction or final M6 acceptance. An isolated project, two real confirmed dummy identities and a verified current-session projection are still required before that result can be claimed.

Keep the existing 131 mandatory PostgreSQL identities; new authority cases extend that inventory without removing any baseline methods. Failed and corrected runs are preserved outside Git. General activation, hosted migrations, payment fulfillment, transfers, gifts, refunds, unrelated lifecycle/media and production deployment remain outside this release gate.
