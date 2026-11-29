# STEP 98 · General Moderation human review

**Proposed for owner review · non-production · 30 November 2026 · M6 Lucina.** Source baseline `99df7dccc3c3506eb88c28cdfedde638ca4551cf`. This specification grants no permission, sets no sanction or appeal policy, and defines no public route. Production continues to resolve the Deny-All verifier.

## Authority and existing behavior

| Status | Evidence and consequence |
|---|---|
| Confirmed | [Report](../../src/Andril.Common/Moderation/ModerationReport.cs) binds the reporter's module profile to a resource ID, type and module. [Case](../../src/Andril.Common/Moderation/ModerationCase.cs) records a case ID, source report, module and opening time. It defines no assignee, decision or appeal state. Learning, Hobbies and Social remain independent. Use their canonical scope values `learning`, `hobbies`, `social`. |
| Confirmed | [Submission](../../src/Andril.Common/Moderation/ModerationReportSubmissionService.cs) checks permission before each write. [Reporter checks](../../src/Andril.Common/Moderation/TrustedModerationReporterProfileAccessReader.cs) revalidate identity after awaited reads. [Admin handlers](../../src/Andril.API/Authorization/Admin) distinguish account-wide and module-scoped grants. None supplies a general case-specific grant or atomic write-time revocation guarantee. |
| Confirmed | The [AI gateway contract](../../src/Andril.AI/Interfaces/IAiSafetyReviewGateway.cs) limits routing to authorized reports or validated flags. A receipt acknowledges routing. Major sanctions require human oversight. The [Map repository](../../src/Andril.Persistence/Repositories/Hobbies/MapModerationRepository.cs) has its own decision, receipt and audit boundary. Its authority applies to Hobbies Map only. |
| Confirmed | [Production registration](../../src/Andril.API/Extensions/ModerationReportAuthorizationServiceCollectionExtensions.cs) and the [actual-host test](../../tests/Andril.SecurityTests/Moderation/ModerationHostDependencyInjectionTests.cs) establish Deny-All. No general Admin case, appeal or suspension controller was found. |
| Proposed | The operation and transition matrices below are design and test inputs. Their labels are descriptive. They introduce no application role, permission constant, database enum or approved transition. |
| Pending | The [STEP 83 owner decisions and gaps](MOD_STEP83_P2_INTEGRATION_GAP_REPORT.md) govern account standing, target authority, trusted grants, outcome mapping and freshness. No authoritative general appeal window, sanction duration, retention schedule or complete lifecycle BRD was identified in the inspected repository. Owners must reconcile the proposal with the controlling business text before implementation. |

## Permission matrix

Every row requires a currently authenticated, confirmed server subject. Re-resolve the account, module, case relationship and operation-specific authority server-side on every request, including retries. A case identifier, a client-supplied subject, an Admin label, a prior receipt, or access to another module supplies no grant. Owner restrictions and blocked relationships apply wherever required by the relevant authority. Unknown, stale or unavailable evidence withholds access.

| Operation | Proposed actor and permission scope | Required relationship or evidence | Decision still needed |
|---|---|---|---|
| Intake | Reporter permitted to report this target in this module; validated AI routing may submit only its bound request | Current reporter profile and independently reportable resource in the same module; deduplicate the source event | Eligible resources and deduplication key |
| Triage | Human permitted to triage this module's queue | Case belongs to queue; list projection contains only authorized triage fields | Queue eligibility, ordering and disclosure |
| Assign or reassign | Human permitted to assign this case | Validate current and proposed assignments, assignee eligibility and current module grant; reassignment revokes prior access | Who assigns, self-assignment and conflicts of interest |
| Inspect evidence | Assigned human permitted to review the specific case and evidence purpose | Owner authorizes the precise object and minimized projection at disclosure time; identity links remain private | Evidence fields, access logging and withdrawal protocol |
| Decide | Authorized human with current case assignment and decision permission | Decision concerns the same evidence version and module; record rationale category | Decision types, proof standard and separation of duties |
| Recommend suspension | Authorized human with recommendation permission for this case | Bind recommendation to reviewed decision, target, scope and version | Eligible grounds, target and permissible scope |
| Execute suspension | Specifically authorized executor acting on a valid human decision | Enforcing owner rechecks target, active authority and recommendation before the effect | Executor identity, duration, lifting and atomic effect receipt |
| Submit appeal | Authenticated person eligible to contest this decision | Server verifies standing against the decision and returns only the appellant-safe projection | Who can appeal, timing and repeat submissions |
| Review appeal | Human authorized for this appeal in its module | Explicit appeal assignment; recheck evidence access independently | Independence from original reviewer and remedy authority |
| Resolve and close | Human permitted to resolve or close this case | Verify disposition, effect receipts and pending appeals | Closure criteria, reopening, notifications and retention |

## Transition and audit matrix

These are candidate transitions for review. Each row permits only its listed starting condition; unlisted or contradictory transitions are denied by default. Keep case disposition, suspension effect and appeal status separately attributable. A suspension recommendation alone has no effect on an account.

| Operation | Proposed start → result | Denied example | Audit event and replay/concurrency rule |
|---|---|---|---|
| Intake | Eligible report → received case | Foreign or withdrawn resource | Intake receipt keyed to authorized source; concurrent duplicate maps to one case |
| Triage | Received → triaged | Closed case in active queue | Record triage reason and expected case revision |
| Assign | Triaged → assigned; authorized reassignment changes assignment revision | Assigning across modules | Record assignment change; a stale assignee cannot act on the old revision |
| Inspect | Assigned → under review; further reads leave disposition unchanged | Ex-assignee requesting evidence by ID | Record purpose and permitted evidence reference for each disclosure; retry requires fresh authority |
| Decide | Under review → decision recorded | AI flag or stale evidence presented as a human decision | Record human actor, outcome and case/evidence revisions; conflicting decisions cannot both commit |
| Recommend | Recorded decision → linked recommendation pending | Direct recommendation from intake | Record target scope and controlled grounds; one receipt per authorized request |
| Execute | Pending recommendation → linked effect confirmed by enforcing owner | Missing human approval or ambiguous previous effect | Record enforcing owner's opaque receipt; reconcile unknown outcome before retry |
| Submit appeal | Eligible decision → appeal received; preserve original decision | Appealing another person's case by guessing an ID | Record appeal receipt; identical authorized replay cannot open a second appeal |
| Review appeal | Received appeal → reviewed appeal outcome | Reviewer without current appeal authority | Append outcome referring to original decision; any remedy uses its own authorized effect |
| Resolve / close | Recorded disposition → resolved → closed when approved prerequisites hold | Closure with unresolved required effect or appeal | Separate resolution and closure events; stale version or conflicting retry cannot overwrite history |

### Rules shared by every operation

- **Client errors.** Use the existing outcome vocabulary: unauthenticated, denied, unavailable, invalid and conflict. Use the same external response for missing and inaccessible protected objects. Return conflict or specific validation detail only after verifying entitlement to that information. Do not return another module's IDs, evidence, role names or exception text. HTTP mappings and pagination contracts remain pending. For any future list endpoint, authorize before counting or paging and bind cursors to the authorized query and module.
- **Audit.** Proposed minimum: server-derived actor reference, operation, module, opaque case reference, UTC timestamp, controlled reason/outcome, correlation key and applicable revisions. Record assignment, decision, appeal or effect references only as needed. Keep access-denial diagnostics separate from case history. Never copy report narratives, chat, wallet data, private profiles, tokens or raw evidence into ordinary logs. Access to audit history itself requires case-specific authorization. Retention, access roles and reason vocabularies await owner approval.
- **Write boundary.** Require a conditional write or owner-backed transaction that verifies current authority, assignment, target binding and revision before state, receipt and audit commit together. A check before an awaited write leaves a revocation interval. If no approved protocol can establish freshness, withhold the write. For effects across owners, agree on durable idempotency, reconciliation and audit delivery before enabling execution.
- **Retry boundary.** Bind a request key to actor, operation, module, case, payload and expected revision. Reauthorize before disclosing any receipt. An identical authorized retry returns the existing result; a changed payload conflicts, and withdrawn access denies. Two opposing operations against one revision may produce at most one committed effect. Never blindly replay an uncertain sanction.

## Negative security acceptance matrix

“Existing” identifies a narrower regression available today. “Required” is an acceptance criterion for a future general case implementation.

| Scenario | Required observation | Evidence today / remaining test |
|---|---|---|
| Unauthenticated or expired subject | Deny before case lookup; disclose no existence | Existing Admin handler and reporter denial tests; required expired-session case endpoint test |
| Authenticated Admin without operation or assignment | No evidence, mutation or privileged receipt | Existing missing-grant handler tests; required case-assignment test |
| Valid grant in a different module | Deny every case read/write and list count, including same-looking resource IDs | Existing wrong-module handler and reporter checks; required three-module case matrix |
| Hidden identity or private evidence | Authorized projection omits unrelated profile links, conversations and finance data | Required response, pagination and log-canary tests |
| Revoked reviewer | Former assignee cannot read evidence or replay a prior decision receipt | Existing successive-denial submission regression; required reviewer reassignment/revocation test |
| Revocation while write is suspended | If revocation wins the fence, zero decision, effect, receipt or success audit commits | Required two-transaction provider test; write-time atomicity unresolved |
| Replayed decision | One state change, effect and success audit; changed payload conflicts | Existing Map prototype only; required general case receipt test |
| Contradictory concurrent decisions | At most one commits at the expected revision; loser cannot overwrite audit | Required deterministic independent-writer test against approved disposable store |
| AI flag presented as sanction authority | Routing can produce a receipt only; no sanction, human decision or execution event | Existing AI routing unit coverage; required general decision boundary test |
| Secrets in input or exception | Sanitized audit and errors contain no private marker or raw payload | Existing AI diagnostic coverage; required inspection of general case audit sink |
| Foreign appeal or substituted decision ID | Safe denial for submit, list, detail and review; no foreign decision/evidence disclosed | Required appellant, reviewer and cross-module substitution tests |
| Production host activation | Actual API host resolves Deny-All; no general case or sanction access enabled | Existing actual-host security test; retain at every integration SHA |

## Owner handoffs and STEP 99

M2 supplies subject, account standing, session and grant revocation semantics, including authority versions at commit. M3 supplies Map/resource ownership, evidence withdrawal and permitted projections without exposing rewards data. M4 defines the scoped communication evidence projection and withdrawal rules; report submission grants no chat-history access. M5 confirms matching/group target authority and coordinates approval of reviewer assignment, human sanction authority and appeal/closure policy. M6 owns the general case contract, safe responses, audit design and acceptance evidence; FIX03 implementation remains with M2.

**STEP 99 proposal:** obtain owner decisions for one end-to-end operation, starting with assigned-reviewer evidence access. Specify the authoritative grant and resource responses, minimized projection, revocation point and safe error mapping. Use these decisions to build deterministic denial fixtures before considering runtime registration. Keep enforcement, schema rollout and PostgreSQL acceptance behind their separate gates.
