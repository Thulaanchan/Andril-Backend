# CF-07 unified Group limits

Team Lead decision AND-M5-LEAD-CF07-LIMITS-20261128-01 applies to Learning Classrooms, Hobbies Clubs and Social Zones. It supersedes the Hobbies-only commercial limits described in BRD v2.4-R1 §07.1 and the previous Group integration proposals.

> **Received Likes status, 29 November 2026:** The pending Received Likes disclosure reference below records the original decision state and is superseded by [AND-M5-LEAD-RECEIVED-LIKES-20261129-01](M5_Received_Likes_Disclosure_Decision.md). Eligible Free and Premium Social users now share the approved explicit-acknowledgement, new-positive-only disclosure policy. Historical likes and negatives remain private. CF-07 commercial limits, Group lifecycle, questionnaire retention and contextual AI parameters remain unchanged.

| Creator's current entitlement | Active Groups created in the same module | Total active members per Group |
| --- | --- | --- |
| Free | 5 | 50 |
| Premium | Unlimited | 100 |
| Expired or revoked Premium | 5 for new creation | 50 for new admissions |

Each module counts only the creator's own active Groups in that module. Every active membership role counts toward capacity, including the owner. Expiry and revocation retain existing Groups and memberships. At or above the applicable limit, the database denies additional creation or admission. Renewal restores the applicable Premium limits when the canonical M2 authority verifies it.

Current entitlement, ownership and limits must be validated in the transaction that commits the Group write. Unavailable or indeterminate subscription evidence denies authority. Classroom educator eligibility, Social adult eligibility and opt-in, module-specific blocks and existing host capabilities continue to govern Group operations.

Decision AND-M5-LEAD-PRODUCT-CLOSURE-20261128-01-R02 partially resolves P-07: fewer than 10 qualifying messages in the previous rolling 30 days triggers recoverable archival; exactly 10 satisfies the threshold. Recovery lasts 30 days. Authorized restoration is available during recovery, and unrestored Groups become eligible for permanent deletion afterward subject to accepted retention/security holds and cleanup authority. This supersedes indefinite archival proposals. The commercial limits above remain unchanged. See [the governing lifecycle decision and pending parameters](M5_Group_Lifecycle_Product_Decision.md).

## Source integration and activation status — 29 November 2026

`PostgresGroupLifecycleRepository` reuses the existing Group identity/revision for atomic archival, restoration, read-only expiry assessment and verified-receipt terminal metadata. It holds shared Group/activity/authority fences, uses database time, records immutable scoped receipts and revalidates before commit. SQL-only migration `20261128193706_GroupLifecycleCapacityFacts` exposes owner/module-scoped canonical capacity facts, counts all retained memberships despite caller RLS and revokes PUBLIC execution. The additive `20261128181837_GroupArchivalLifecycle` migration retains existing Groups and memberships without automatic archival.

Restoration reads canonical ownership, current eligibility, entitlement, educator and capacity facts. Free restoration cannot exceed five active created Groups in that module. Existing memberships count toward the 50/100 limits; over-capacity restoration after downgrade stays unavailable pending accepted policy, and no member is silently removed. The recovery clock is checked after dependency locks and immediately before commit. These checks do not settle authorized-restorer, activity reset/resume or exact-boundary policy.

All lifecycle entry points remain dormant: no scheduler, production authority registration, runtime grants or HTTP operations were added. Concrete M4 message rules/writer fences, M1/M3 module applicability, archived discovery/access/admission/transport policy and operation-specific M2/M6 authority still require acceptance. Existing runtime Group reads, configuration and admission deny inactive Groups; this does not approve ongoing chat/call revocation semantics.

Expiry assessment does not mutate Group state. Terminal metadata additionally requires an accepted M2/M4/M6 retention/cleanup verifier, cleared holds and a verified immutable cleanup receipt under the transaction's revocation fences. No production verifier or physical erasure executor is registered. Group, membership, communication and media deletion remain unauthorized until their owners accept cleanup, audit retention and transaction contracts. A synthetic fixture receipt is never production cleanup evidence.

The mandatory M5 PostgreSQL gate retains 184 exact cases, including two expanded lifecycle cases with 27 independent scenario helpers. Synthetic activity, hold and cleanup fixtures prove transaction/security behavior; they do not prove live cross-owner integration or physical deletion. All original case identities and assertions remain required.

The published M5 API inventory remains 37 operations: 19 Social matching/relationship, three questionnaire and 15 Group operations. OpenAPI and Flutter receive no new lifecycle contract from these internal prerequisites. Flutter must not expose archival, restore, deletion or lifecycle timestamp controls from internal persistence metadata, infer permission from retained membership, or call proposed routes.

Received Likes for eligible Free/Premium users, current questionnaire response only and private stored contextual AI recommendations retain the pending disclosure, replacement/physical retention and AI retention/provider/quota/budget decisions in the governing register. Existing accepted prerequisites are reused; those directions do not activate routes or destructive cleanup. The source and GitHub issue/PR recheck did not locate the exact M3-05B-R04 handoff for FP-B03/FP-B04; trusted fraud/reviewer evidence and immutable cutoff authority must not be fabricated.

Revise BRD Hobbies inactivity/P-07 text to include the confirmed threshold, recovery period and hold-conditioned expiry, preserving all unresolved owner/policy parameters. Deployed API acceptance remains documented separately; merging these dormant prerequisites does not deploy or activate them.
