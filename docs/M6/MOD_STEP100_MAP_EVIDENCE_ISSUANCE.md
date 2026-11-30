# STEP 100 · One Hobbies Map evidence read

**Non-production acceptance example, 30 November 2026.** M6 baseline `32d8e91e766ed06305d4cc053ac8597a822d8b57`. [STEP 98](MOD_STEP98_HUMAN_REVIEW_CONTRACT.md) proposes the lifecycle and [STEP 99](MOD_STEP99_ASSIGNED_REVIEWER_EVIDENCE.md) records owner dependencies. Neither authorizes disclosure. Production Moderation remains Deny-All.

## Example and projection

Suppose reviewer R requests one item in Hobbies case C. The server would resolve C's original report to contribution K at attraction A, then ask M3 for a projection of that exact item. The current Map service takes (A, K); it has no case or assignment parameter. The following distinguishes available internal checks from the proposed release contract.

| Field or decision | Authority and status | Proposed treatment at disclosure |
|---|---|---|
| Original reviewer subject, active session, Hobbies operation and grant version | **CONFIRMED** Map checks authenticated subject and scoped permission before and after awaited operations. **PENDING M2** active-session, revocation and grant-version authority for issuance. | Server-only. Fail closed on changed subject, absent grant, wrong module or unavailable authority. |
| Case C, source report, assignment to R and assignment revision | **CONFIRMED** common case carries case/report IDs and module. **PENDING M5/M6** authoritative assignment, target binding, reassignment and revision semantics. | Bind a single case and purpose; never infer assignment from a Map grant. No cross-case or cross-module lookup. |
| Attraction A, contribution K, owner Hobbies profile, capture session and contribution revision | **CONFIRMED M3** the pending item is checked for exact requested scope, nonempty owner and capture IDs and nonnegative revision. | Internal join keys. Do not disclose owner identity, session or link to another module. A contribution revision is not an assignment or grant version. |
| Media ID, private storage reference, immutable object version and digest | **CONFIRMED M3** the reader joins the exact owner and session, requires finalized media without a cleanup claim, and compares the independently inspected binding. **PENDING M3** authoritative withdrawal and evidence-version check at release. | Inspection inputs only. Omit private key, digest, media bytes, coordinates beyond the approved purpose, reusable URLs, chat, rewards and unrelated profile data. |
| Reviewer-visible item | **PROPOSED, PENDING M3/M5/M6** one case-local opaque item reference and owner-approved evidence kind. Any additional redacted fact requires a field-level decision. | Until the projection and its issuance boundary are approved, the general case surface returns no evidence. The prototype's internal media descriptor is never a proposed DTO. |

Source anchors: [Map read and reauthorization](../../src/Andril.Hobbies/Map/Contributions/MapContributionModerationService.cs), [storage binding and cleanup checks](../../src/Andril.Persistence/Repositories/Hobbies/MapModerationEvidenceReader.cs), [common case](../../src/Andril.Common/Moderation/ModerationCase.cs), [M2 scoped lifecycle evidence](../../src/Andril.Common/Accounts/Profiles/LifecycleProfileAuthorization.cs). The M5 Group lifecycle decision covers group archival and recovery; it supplies no general case assignment contract. [M5 decision](../M5_Group_Lifecycle_Product_Decision.md)

## Ordering at the release boundary

**Confirmed prototype boundary:** the service checks the reviewer, reads the pending scoped item, rechecks the reviewer, inspects evidence, then rechecks the reviewer before returning a descriptor. The test observes the method result. There is no HTTP issuance step, raw image delivery, decision write or reward operation on this path.

**Proposed issuance boundary:** before the first protected output becomes observable, the owners must agree how current reviewer, assignment, case binding and unwithdrawn evidence are ordered against revocation. A final asynchronous check leaves an interval before disclosure. If an owner cannot establish the ordering, withhold output. A case reference, prior successful read, cached descriptor or signed URL cannot serve as continuing authority.

| Ordering | Controlled test schedule | Acceptance and limit |
|---|---|---|
| A · revoke first | Suspend the first inspection on an incomplete task. Revoke the synthetic grant before releasing the valid inspection result. | That call returns null. A retry is denied before another repository or storage read. No decision request is recorded. This exercises after-read revalidation. |
| B · return first | While the first inspection is suspended, complete an independently authorized read of the same item. Then revoke and resume the first call. | The completed call returned the expected synthetic descriptor. The in-flight call and the subsequent retry return null. Returning data cannot be undone by later revocation. No private bytes are transmitted in the test. |

Both orderings run in one [deterministic unit test](../../tests/Andril.UnitTests/Hobbies/MapContributionModerationServiceTests.cs), using explicit task completion without sleeps. These observations establish neither session-wide revocation nor atomic cross-service issuance.

## Remaining acceptance cases

| Scenario | Test or owner-gated acceptance criterion |
|---|---|
| Foreign resource or missing evidence | New test: a foreign returned attraction stops before storage inspection; a valid pending item with unavailable media yields the same null result and no decision. General HTTP status, headers and existence privacy still require a real approved surface. |
| Case substitution, reassignment or changed original subject | **PENDING M5/M2.** Pause after case resolution, change one binding or revision, then resume. Require no protected output, decision or reward mutation. Repeat with a valid grant for a different case. |
| Cross-module substitution | Existing Admin module tests deny wrong-module grants. The actual Map read is Hobbies-only; there is no general module selector here. Once a case adapter exists, substitute Learning and Social case scopes with the same identifiers and require denial before inspection. |
| Withdrawal or media version change during inspection | M3's existing reader rejects a missing binding, cleanup claim or storage-version mismatch it observes. **PENDING M3.** Hold the release point, advance the owner revision or commit withdrawal, then resume with the older descriptor. Require no output. Test both orderings with the real agreed owner fence. |
| Duplicate/concurrent reads and denied writes | The two overlapping reads use independent authorization; only the completed authorized read succeeds. The retry performs no extra inspection and the fake receives no decision. Reward mutation is outside the read service's dependencies. Provider-level zero-side-effect verification remains pending. |
| Errors and audit privacy | **PROPOSED, PENDING M6/owners.** Deny foreign, absent and withdrawn items without exposing existence or provider detail. Audit controlled outcome, purpose, time, correlation, server actor and permitted opaque scope/revisions. Distinguish denied attempt from issuance. Inject a synthetic secret and private media marker; require absence from errors, audit and ordinary logs. If mandatory success audit cannot be recorded at issuance, withhold output. Existing Map decision receipts do not implement an access audit. |

**STEP 101:** obtain a joint field-and-ordering decision for this single item. M2 specifies current reviewer authority, M5 specifies assignment and case binding, and M3 specifies the safe projection and withdrawal boundary. M6 can then test revocation immediately before actual issuance, reauthorization on the next read, and sanitized audit failure behavior. No grant version, assignment counter, token lifetime, audit retention or production rollout is approved by this example.
