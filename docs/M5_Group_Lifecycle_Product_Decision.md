# Group inactivity, recovery and product closure

Decision: **AND-M5-LEAD-PRODUCT-CLOSURE-20261128-01-R02**. Authority: M5 and Team Lead, 28 November 2026. This records the explicit task handoff; it does not substitute for M1/M3 module reconciliation, M4 message authority or M2/M6 deletion acceptance.

> **Received Likes status, 29 November 2026:** The Received Likes pending entries below record the original 28 November decision state. They are superseded only for newly authorized positive disclosure by [AND-M5-LEAD-RECEIVED-LIKES-20261129-01](M5_Received_Likes_Disclosure_Decision.md): explicit sender acknowledgement, historical confidentiality and previously passed-profile exclusion are now approved for eligible Free and Premium Social users. Group lifecycle, message authority, deletion, questionnaire retention and contextual AI boundaries below remain unchanged.

## Confirmed policy

- Automatic inactivity archival uses fewer than 10 messages in the previous rolling 30 days. Exactly 10 messages satisfies the activity threshold.
- Inactive Groups enter recoverable archival for 30 days. Authorized restoration is available during recovery. An unrestored Group is eligible for permanent deletion after that period, subject to mandatory retention/security holds and accepted cleanup authority.
- This supersedes indefinite archival proposals and partially resolves P-07. It does not approve automatic execution for every module.
- AND-M5-LEAD-CF07-LIMITS-20261128-01 remains in force: Free creators have at most 5 active created Groups per module and 50 active members per Group; Premium has unlimited active created Groups and 100 active members. Downgrade preserves existing Groups/memberships. Restoration cannot bypass canonical entitlement, capacity, ownership, educator eligibility, Social adult opt-in or moderation.
- Selected product directions are Received Likes for eligible Free and Premium Social users, current questionnaire response only, and private stored contextual AI recommendations. These directions alone do not authorize disclosure, destructive replacement or AI/provider activation.

## Pending parameters and authority

| Boundary | Required delivery | Owner |
| --- | --- | --- |
| Module applicability | Reconcile the cited BRD v2.4-R1 Hobbies inactivity rule and specify applicability to Clubs, Classrooms and Zones. The complete approved BRD is not checked in. | M1/M3/Team Lead |
| Message activity | Exact Group/conversation correlation; qualifying message types; deleted-message and spam treatment; window endpoint semantics; initial evaluation eligibility; commit/revocation fence shared by message writers and archival. | M4/Product |
| Archived access | Discovery, detail/read, admission, pending requests, member departure, host configuration, messaging/calling and existing session treatment. No permission is inferred from archived membership. | Product/M4/M5/M6 |
| Restoration | Authorized restorer; current ownership/account/module/moderation and entitlement evidence; quota/capacity on restoration following downgrade; activity-window reset/resume behavior; exact recovery-boundary semantics. | Product/M2/M5/M6 |
| Permanent deletion | Accepted retention/security/moderation hold readers and revocation fence; shared communication/media cleanup ownership; immutable cleanup receipt, replay and unknown-commit reconciliation; audit retention and physical record treatment. No production deletion is authorized. | M2/M4/M6/Product |
| Received Likes | Sender acknowledgement, historical unilateral-interest disclosure and previously passed profile behavior. | Product/Team Lead/M6 |
| Questionnaire | Replacement and physical retention, without losing private version integrity. | Product/M2/M6 |
| Private AI results | Completed-result retention, consent withdrawal effects, provider, quota/budget and private delivery/dispatch authority. | Product/M1/M2/M4/M6 |

## Implementation/dependency matrix

| Task | Independently implementable scope | Activation dependency |
| --- | --- | --- |
| 365 | This decision and the dependency register. | None for documentation. |
| 366 | Scoped lifecycle value/state policy and authorization-denying transition decisions, reusing Group identity. | No live authority granted by domain data. |
| 367 | Additive state metadata and minimal immutable lifecycle receipts, preserving Groups/memberships. | Restricted operator grants and approved lifecycle authority; no archival at migration time. |
| 368 | Transaction-scoped message evidence contract with explicit Unavailable. | Concrete M4 Group conversation/message source and accepted semantics. |
| 369 | Deterministic 30-day/10-message threshold evaluation, with unknown evidence kept distinct from zero. | Approved evaluation eligibility and message rules. |
| 370 | Atomic, revision-checked archival under shared activity/authorization fences. | Module approval and archived access/transport policy; no worker activation. |
| 371 | Authorized restoration transition under the same Group fence. | Accepted owner/eligibility/entitlement/capacity and recovery-window rules. |
| 372 | Retention-aware expiry/deletion eligibility and cleanup boundary; terminal handling only after verified cleanup. | Accepted M2/M4/M6 cleanup and holds; irreversible deletion remains disabled. |
| 373 | Unit/security/actual PostgreSQL tests using explicitly synthetic external authorities where necessary. | Fixtures prove transaction behavior, not real M4/M2/M6 integration. |
| 374 | Compose only accepted integrations and publish truthful client activation status. | Unresolved directions and Flight Points handoffs remain blocked. |

## Existing authority and required BRD revisions

Canonical Group state currently uses `andril_groups.groups.is_active` and `revision`; memberships, join requests and capability grants are separate retained rows. Reuse that Group identity and revision. Existing Group operations deny inactive resources, but this does not by itself settle archived-state product behavior or ongoing transport revocation.

M4's checked-in production chat repository is a contract/candidate and development chat/call hosts do not establish a shared Group message authority. M2's `PostgresAccountOwnerLifecycleStore` requires an explicit live authority factory and consumer fences; `docs/M2_PHASE03A_ACCOUNT_OWNER_LIFECYCLE.md` does not approve global deletion cleanup. Existing M6 moderation references are not a Group retention-hold grant.

Revise the BRD Hobbies inactivity section and P-07 to record the 10-message/rolling-30-day threshold, 30-day recoverability and hold-conditioned expiry. Preserve the pending table above rather than invent supporting rules. Update the current Group limits reference without restoring superseded Hobbies-only limits. Received Likes eligibility direction, current-response-only direction and private-AI-storage direction also require their unresolved disclosure/retention details before activation.
