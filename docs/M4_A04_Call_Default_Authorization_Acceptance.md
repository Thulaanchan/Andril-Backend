# M4 A04 call default authorization acceptance

Date: 29 November 2026 (Asia/Colombo). Baseline: Member-4
`c32ba43be05d027eb01c6af9fe943dc4ef0448eb`. Scope: tests and evidence only,
following A03 AUTH-12 and DEC-M4-RTC-01. No production authority, routes,
feature gates or provider configuration changed.

## Acceptance implemented

`DefaultCallPermissionIsNonGrantingEvenWithResolvedActorAndPeer` runs six cases:
Audio and Video for Learning, Hobbies and Social. The test-only resolver forwards
the existing fixture's actor and peer resolution but deliberately omits
`ICallDevelopmentAuthority.AuthorizeAsync`, retaining its default false result.
It first proves exact caller/peer scope, distinct verified subjects, finite
current expiry and readable fixture conversation. The service then returns
Unavailable without a value, call, request, transition, recipient event, room
or provider invocation. The service correctly stops at the first operation
denial; preflight peer resolution proves available identity, not that the denied
service proceeds to resolve a peer.

`DefaultCallPermissionDeniesCredentialsAndAcceptanceForAnExistingConnectingCall`
runs three cases, one per module. Existing explicit fixture permission creates
a Connecting call as setup. A service using resolver-only authority denies
credentials to both participants, acceptance and reconnect. No credentials are
issued, no additional provider operation occurs, and the original Connecting
state/version remains unchanged. The setup room creation is counted separately;
the denied operations have zero provider calls and do not admit an Active call.

The existing `D8AndD10PositiveAccessDoesNotSupplyCallAuthority` now also asserts
zero provider invocations and credentials for missing authority and explicit
Receive denial. Existing `ExactParticipantAndOperationBindingsAreRequired`
cross-module/participant cases and provider adapter tests remain unchanged and
pass within the M4 integration suite.

`CallDevelopmentFixture.FakeProvider.Invocations` counts entry into every
ICallMediaProvider method, including failed/cancelled attempts, inspections and
cleanup. This complements the existing room/credential counters; it prevents
an unsuccessful provider attempt from being mistaken for zero provider calls.

## Verification

| Check | Result |
|---|---|
| New default-permission acceptance | 9 passed, 0 failed/skipped |
| Calling and adapter cases within M4 integration | 80 passed; 1 existing LiveKit opt-in case skipped |
| Full security | 1,716 passed, 0 failed/skipped |
| Architecture | 13 passed, 0 failed/skipped |
| M4 unit regression, including Notification D15-A06 | 1,148 passed, 0 failed/skipped |
| M4 integration | 881 passed, 0 failed; 1 existing LiveKit opt-in case skipped |
| Full solution, matching CI test scope | 10,061 passed, 0 failed; 771 existing opt-in integration cases skipped |
| Release solution build | Passed, 0 errors; 2 existing xUnit2031 warnings in MapContributionCaptureSessionPersistenceTests.cs |
| git diff --check | Passed |

Full solution breakdown: Unit 7,217; Security 1,716; Integration 1,115 passed
and 771 skipped; Architecture 13. Existing skips require separately configured
relational/provider prerequisites; no test was disabled or changed to skip.

Commands executed from repository root:

```powershell
dotnet build Andril.slnx -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -v minimal
dotnet test tests/Andril.IntegrationTests/Andril.IntegrationTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~DefaultCallPermission
dotnet test tests/Andril.SecurityTests/Andril.SecurityTests.csproj -c Release --no-build --no-restore
dotnet test tests/Andril.ArchitectureTests/Andril.ArchitectureTests.csproj -c Release --no-build --no-restore
dotnet test tests/Andril.UnitTests/Andril.UnitTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~Andril.UnitTests.Communication
dotnet test tests/Andril.IntegrationTests/Andril.IntegrationTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~Andril.IntegrationTests.Communication
dotnet test Andril.slnx -c Release --no-build --no-restore -m:1
```

TRX results and command logs are retained locally in ignored `TestResults/A04/`.
Initial build attempts encountered compiler-server pipe access failures; the
final build uses one node and disables compiler sharing. An intermediate test
compilation exposed a missing namespace import, corrected before all successful
checks above. No real LiveKit call, token, webhook, device or media acceptance
is claimed. Counts refer to deterministic test-provider operations.

## Remaining authority dependencies and next task

A03 remains authoritative: live M2 session/device binding and invalidation;
M5 operation-specific permissions, both-party eligibility and supported Social
verifier transaction composition; M6 current communication standing and reliable
revocation/human-review handoff; durable call/replay/cleanup and Notification
dispatch protocols. None is supplied by this test-only change.

The next bounded negative acceptance task is the call signal subscription
boundary: connect a valid fixture identity to a router backed by resolver-only
call authority, prove default Signal permission denies subscription and private
event delivery, and retain zero provider calls. Reuse the A04 resolver and
existing router/recording sink; do not add a positive adapter. Real owner
integration remains blocked pending the exact A03 handoffs.

Publication is limited to Member-4 for M5 review. Existing A02 and D15-A06 work
is preserved; M5 retains Develop merge authority. Production Chat Deny-All,
calling-disabled and Notification security defaults remain unchanged.
