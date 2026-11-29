# M4 Step 41: Notification dispatch freshness (D15-A06)

Date: 29 November 2026. Branch: Member-4. Backend-only security correction.

## Baseline and duplication check

Started with a clean working tree at
`8ce3305e441c7203f857a649213eb243e890d949`. Fetched origin without merging,
rebasing, resetting or changing branches. At inspection, Develop was
`7acf83120a1b2bfcfc2f0e7e786c0680f6584d35`; neither the affected service nor
the four requested test files contained a newer correction there.
Before publication, a second fetch found Develop at
`5e31cdfc3642d0b92a00f0cbe86c91e72d7a373f`; its affected service still matched
the original baseline, and remote Member-4 had not advanced.

## Root cause and correction

`NotificationPushOrchestrationService.TrySendAsync` read recipient authority
and preferences before awaiting device authorization. Revocation or disabling
push during that await left the earlier evidence usable for a provider send.

After device authorization, the service now rereads recipient access using the
same trusted account and module. The returned scope must equal the original
module AND private profile, including when another profile replaces it in the
same module. It then rereads push preferences for that exact scope using the
existing preference policy. Missing, mismatched or disabled evidence returns
NotSent without invoking the sender.

Exceptions and independently canceled tasks from these new final reads also
return NotSent without exposing dependency diagnostics. Caller cancellation
propagates with the caller token; cancellation is checked after each final
read and directly before send, including when a reader ignores cancellation.
The original initial-check and provider exception/result behavior is retained.
No additional provider attempts, automatic retries, authority contracts,
storage writes, or idempotency mechanisms were introduced.

## Verification

All executions used Release and the existing restored dependencies.

| Check | Result |
| --- | --- |
| Before correction: Notification unit suite with two converted denial regressions | 295 passed, 2 failed, 0 skipped |
| Focused red reproduction against unchanged service | Both tests failed: expected 0 sender calls, actual 1 each |
| After correction: Notification unit suite | 348 passed, 0 failed/skipped |
| Full unit suite, final standalone run | 7,217 passed, 0 failed/skipped |
| Security suite | 1,696 passed, 0 failed/skipped |
| Architecture suite | 13 passed, 0 failed/skipped |
| Integration filter: Communication, excluding LiveKitSandboxTests | 872 passed, 0 failed, 1 skipped |
| Release solution build | Passed, 0 errors, 3 pre-existing warnings |
| Structure and git diff checks | Passed |

The 51 new cases exercise all three modules: changed/null scopes, replaced
profiles, wrong-module/profile preferences, disabled/missing preferences,
synchronous/asynchronous reader failures, dependency cancellation, caller
cancellation, and awaited final reads before one successful provider attempt.
The converted revocation and disabled-push regressions both require ZERO
sender calls. Existing payload, authorization propagation, provider outcomes,
and repeated-request characterization remain covered.

An initial full unit run concurrent with other suites had one unrelated
Learning StructuredCv regex timeout (7,216 passed, 1 failed). That exact test
passed in isolation; the subsequent full standalone run passed all 7,217.
No Learning code or test was changed. This remains a timing-sensitivity note,
not evidence of a Notification defect or a fix to Learning.

The broad integration name filter also matched the Learning database test
`RecipientDeclineAndSenderCancelAreDurableAndDoNotImplyCommunicationRights`.
That single test was skipped by its existing PostgreSQL opt-in gate. The real
LiveKit sandbox test was excluded. No real database/provider/media acceptance
is claimed. Local TRX evidence is retained in ignored `TestResults/Step41/`.

## Remaining boundaries

These are sequential reads, not a lock or lease shared with owner revocation
writers and the external provider. Authority can change during the preference
read or between the final check and send; in-flight provider work cannot be
retracted by these checks. Device authorization is not atomically coupled to
dispatch. Existing device-invalidation and repeated-send KnownGap tests remain
limitations; a new check is not durable deduplication or exactly-once delivery.
Future coordination needs the separately reviewed owner/device revocation and
durable dispatch contracts. ProviderAccepted still does not prove delivery.

Production Notification deny-all registrations, Chat Deny-All, calling-disabled
boundaries, module isolation and Social/Dating eligibility rules are unchanged.
No M2/M5 implementation, public API, migration or standalone demo was changed.
Member-4 publication is for M5 review; it does not authorize a Develop merge
or production activation.
