# Received Likes — approved disclosure boundary

Decision: **AND-M5-LEAD-RECEIVED-LIKES-20261129-01**. Authority: M5 and Team Lead, 29 November 2026. This supersedes strict CF-20 unilateral-interest confidentiality only for newly authorized positive Received Likes disclosure. Every unrelated privacy, reciprocal-match and communication rule remains in force.

## Approved behavior

- All eligible Free and Premium Social recipients have equal Received Likes access. Subscription status alone neither grants nor denies this feature.
- Tell senders that their positive likes can be visible to recipients, and require explicit sender acknowledgement before authorizing disclosure. Resolve the sender's owned Social profile through authenticated server authority. Bind acknowledgement to this policy version and server time; infer neither acknowledgement nor an expiry period.
- Bind each disclosure authorization to the exact sender, recipient, genuinely new affirmative interest action, applicable acknowledgement, policy version and authoritative transaction revision. Acknowledgement alone never upgrades an existing confidential like.
- Keep historical confidential likes, unauthorized likes and all negative decisions confidential. Reject fabricated, foreign, stale or invalidated evidence.
- Both participants must have current Social eligibility and active opt-in. Apply canonical bidirectional blocking, moderation and lifecycle restrictions. Exclude profiles previously passed by the recipient and existing active mutual connections. Do not expose exclusion reasons.
- Preserve atomic reciprocal affirmative matching. Receiving a like grants no match, chat or call permission. Never reuse cross-module identity or acknowledgement evidence.

## API and client implementation boundary

Implement `GET /api/v1/social/relationships/received-likes` using the existing owner-resolved relationship architecture, private no-store responses, bounded pagination, deterministic ordering and a minimal approved profile-card projection. Do not expose account IDs, private profile data, questionnaire answers or raw coordinates.

Implement an authenticated explicit acknowledgement operation through the Social relationship contract. Publish its exact request/response and policy-version fields before activation. A subsequently authorized positive-interest request must explicitly carry the applicable acknowledgement evidence; legacy interest requests remain confidential even when the sender has acknowledged the policy. The existing status and reciprocal-interest contracts must not become a unilateral disclosure channel.

Stage schema, contracts, repositories, services, controllers and activation in dependency order. Each intermediate merged state must compile, preserve the existing API and keep incomplete disclosure routes unexposed. Reuse the existing Social interest/match records and canonical M2/Social safety authorities; create no duplicate relationship store. Runtime activation requires actual persistence and mandatory PostgreSQL/HTTP/security acceptance.

Flutter must present the sender notice and explicit acknowledgement control, retain the returned policy/evidence binding, and deliberately associate it with a new positive action. Do not infer acknowledgement from login, opt-in, Premium, old likes or merely opening a screen. Do not show historical/negative interest or infer chat/call permission from this list.

## Historical source and acceptance constraints

The existing interest writer overwrites the current directional decision on a change. Prior overwritten pass history cannot be reconstructed from that row. Inspect available authoritative history; where required prior-pass evidence is unavailable, keep the affected disclosure fail closed instead of inventing past decisions. Additive migrations must not authorize existing positive rows or infer acknowledgement. Preserve known historical passes and all future pass evidence durably.

All 184 existing mandatory M5 PostgreSQL identities remain required. Extend actual acceptance for acknowledgement, newly authorized disclosure, historical/negative confidentiality, prior-pass and mutual exclusion, current eligibility/safety, account/module isolation, concurrent writes/reads, rollback, pagination and restricted permissions. Fixture evidence must be distinguished from hosted authentication and development runtime acceptance.

The offline CI verifier requires every skipped PostgreSQL identity to exist and match the explicit inventory. A new PostgreSQL test file and its offline inventory entry therefore cannot be published individually without an intermediate exact-inventory failure. Report the concrete minimal dependency group before modifying those files; no automatic bulk exception is granted by this decision.

## Reconciliation

The former Received Likes activation restrictions in `M5_Social_Matching_Flutter_Integration.md`, the applicable proposed Social contract and source-contract summaries must be reconciled in their own file-level publication cycles. This decision replaces only the identified Received Likes policy blockers; Group lifecycle, questionnaire retention, contextual AI and Flight Points boundaries are unchanged. The complete approved BRD is not checked in; revise its applicable CF-20/Social clauses without claiming an unavailable BRD edit.
