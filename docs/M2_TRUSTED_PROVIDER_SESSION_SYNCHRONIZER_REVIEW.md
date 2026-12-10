# Trusted provider session synchronizer — M2 owner review candidate

## Finding

The original `aec8505` / PR #746 added the live provider projection reader, audited session writer, and controlled test fixtures which register sessions. No production registration caller was recovered. `e04f035` added the owned revision lookup but only revocation invokes the writer in production. The current inspected deployment has the writer routine and privileges, no auth.sessions registration trigger, and no other matching deployed registration wrapper. An external service cannot be excluded, but no approved executable or deployment artifact is available. Issuer account/me is 200; owned-session revision is 503.

## Candidate implementation

- `Authentication/VerifiedAuthenticationSessionSource.cs`: uses the canonical authenticated principal, confirmed identity feature, single subject/session/issuer/finite signed exp, configured Supabase issuer, private account lookup, Active owner state and fresh owner-authoritative provider projection. It does not create accounts or trust client account/session fields. Expiry is the minimum of signed provider JWT expiry and provider policy horizon; no local TTL is invented.
- `Authentication/TrustedProviderSessionSynchronizer.cs`: chooses register/renew from a scoped local observation, derives idempotency intent server-side, refuses tombstones, bounds expiry to current source evidence, rechecks complete source identity/standing before commit and rereads current authority after commit. Historic replay never establishes current standing by itself. No automatic CAS/unknown-commit retry.
- `Authentication/PostgresTrustedProviderSessionStore.cs`: separate VerifyFull reader and writer connections, live role/ownership/privilege checks, RLS-scoped reads, canonical `PostgresAuthorityRegistry.ApplySessionAsync` only. Canonical SQL owns revision CAS, owner binding, replay and atomic audit. Any failed source recheck/cancellation rolls back before commit. No direct session-table DML or grants.
- `Extensions/TrustedProviderSessionSynchronizationExtensions.cs`: opt-in composition and a proposed authenticated own-session establishment command, `POST /api/v1/account/sessions/synchronize`. It accepts no body or query fields. All authority derives from verified server sources. Unauthenticated callers are rejected. Program deliberately does not call the composition/mapping methods, and no runtime setting enables them.

## Targeted owner decision required before hosted activation

The historical design has no HTTP granting endpoint. The proposed command is a new **explicit session-establishment ingress** for the trusted synchronizer, with no client-supplied granting decision. It requires M2's explicit review as session-authority owner; it must not be silently installed in GET/current, wallet reads, JWT validation or a replacement local script.

Review/approve this ingress and source/transaction boundary, or specify the approved server authentication-lifecycle host which must call the candidate instead. Until then the candidate remains unregistered and cannot write hosted authority. This is the source implementation requested by M2, not a retry of the rejected local mutation script.

## Proposed composition after owner acceptance

1. Add `AddTrustedProviderSessionSynchronization(builder.Configuration)` after canonical Accounts/auth/provider/session services in Program. Add `MapTrustedProviderSessionSynchronization()` alongside the existing session endpoints. Add the approved operation to the inventory and its security/inventory tests.
2. Explicitly enable `AccountSessions:TrustedRegistration:Enabled` through reviewed runtime configuration; retain existing restricted reader/writer credentials. No User Secrets, roles or migrations need modification.
3. Rebuild and rebind the reviewed secure runtime. Use a canonical normal sign-in, invoke the approved no-body establishment command, and verify GET current returns the same owned session with a positive active revision. Test cross-account denial and targeted revocation with dedicated test sessions. Never revoke the final acceptance session during preparation.
4. Only after this succeeds, use the already authorized one-day offline issuer bootstrap. Obtain fresh issuer aal2 interactively, establish/verify its owned session, and submit exactly the two audited Admin read grants. Verify the complete target grant set plus unrelated permission denial.
5. Retire the temporary issuer by its canonical one-day expiry unless a separately authorized revoker already exists; do not add a revoke grant for cleanup.

## Verification

- New security suite: 53/53 PASS (coordinator, authentication evidence rejection, TLS/capability configuration, isolated command transport, downward expiry precision). Provider observations in these tests are controlled; they are not hosted Supabase evidence.
- Dedicated local PostgreSQL 17 adapter regression: 1/1 PASS. Assertions verify register/renew revisions, idempotent replay, changed-intent conflict, rollback of session plus audit, revocation non-resurrection, cross-account RLS isolation and reader-capability rejection. Existing migrations and random fixture roles existed only in a disposable loopback Docker container; it was removed. No hosted migration/role change.
- Database testing exposed and fixed two candidate defects: privilege checks now use table OIDs without requiring writer USAGE on identity schema; source expiry rounds downward to PostgreSQL microseconds for exact persisted/replay comparisons.
- Hosted registration, current-session 200, bootstrap, Admin grants and final E2E: PENDING. No hosted writes performed by the candidate.
- Existing source corrections preserved. No commits/pushes, credential-store changes, hosted roles or migrations.
