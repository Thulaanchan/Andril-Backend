# M4 communication wire contracts — v1.0

Date: 29 November 2026. Task: M4-A02. Evidence baseline: Member-4
`1627738af0d96750a7697ea9180e856ab9702129`.

This document inventories existing contracts. **Only the three Notification HTTP
operations are mapped by the default application.** Chat REST is test-only;
SignalR/calling are development candidates; LiveKit requests are server-to-provider
operations. No route, authentication provider, DTO, enum, authority or production
configuration is introduced here. Document v1.0 does not publish the candidates
as an approved production API. Existing SignalR event protocol version is 1.

The audit's M4-A02 is the scope. The supplied decision
AND-M5-M4-RTC-AUTH-20261129 / DEC-M4-RTC-01, governed by
AND-M5-MASTER-DECISIONS-20261129-01, selects LiveKit Cloud and permits controlled
implementation. It does not authorize production calling, spending, recording,
group capacity, streaming limits or additional entitlements. Older D11 statements
that provider selection is pending are superseded on that point only.

## 1. Availability and identity boundaries

| Surface | Default Program | Where it actually runs | Required authority |
| --- | --- | --- | --- |
| Notification list/get/read | Mapped; data access remains fail-closed | NotificationsController | Verified signed subject, matching server confirmed-identity feature, internal account, exact current private module/profile |
| Synthetic Chat REST | Not mapped | ChatPrototypeTestHost only | Fixture identity and synthetic operation evidence, never an app credential |
| Chat/call SignalR | Not mapped | Explicit loopback integration host at `/__development/chat` | Verified subject and finite authentication expiry plus independent current operation/subscription/call grants |
| Participant credential issuance | No HTTP route | D11 `GetCallCredential` in the isolated hub | Current exact participant, call in Connecting/Active, finite application authority and provider association |
| LiveKit webhook ingress | No HTTP route | Verifier/service invoked directly by tests | Raw-body-bound signed provider event plus exact call association; never a substitute for application authority |
| Notification push/device registration/preferences | No HTTP routes or live provider | Backend interfaces and dormant orchestration | Trusted owner/module/profile, device, preferences and applicable safety authority |

Source: [Program](../src/Andril.API/Program.cs),
[Notification DI](../src/Andril.API/Extensions/NotificationServiceCollectionExtensions.cs),
[development hub](../src/Andril.API/Development/Chat/DevelopmentChatHub.cs),
[D11 hub methods](../src/Andril.API/Development/Chat/DevelopmentChatHub.Calls.cs).

Exactly three business modules exist: Learning, Hobbies, Dating. Existing contracts
use **Social** for Dating. ChatModule and NotificationModule encode Learning=1,
Hobbies=2, Social=3. Notification/prototype HTTP selectors use
`learning`, `hobbies`, `social`; `dating` is not an existing alias. Do not add a
fourth module, rename wire/storage values, or infer cross-module identity.

Targets (module, conversation/call/message/notification IDs) select a resource;
they are not grants. Account, private profile, ownership, adult eligibility,
opt-in, match, block/unmatch and session standing must be resolved by trusted
server authority. A valid bearer, shared UUID, match or group membership alone
does not grant Chat, subscription, calling or Notification access.

The default host has no registered positive Chat/call authority or development
transport. `DenyAllChatAccessAuthorizer` is an explicit library fallback; it is
not currently registered as `IChatAccessAuthorizer` in Program. Default Notification
DI registers scoped DenyAllNotificationRecipientAccessReader,
DenyAllNotificationRepository and NotificationApplicationService. Push orchestration,
sender, preference reader and device lifecycle are not activated by that method.

Default identity middleware does not establish the confirmed-identity feature for
Notification paths. A valid bearer without that feature receives 403 before
account lookup. This is an intentional integration boundary, not working live
Notification delivery. See [identity predicate](../src/Andril.API/Authentication/OnboardingIdentity.cs)
and [controller checks](../src/Andril.API/Controllers/Common/NotificationsController.cs).

## 2. Notification HTTP v1 — existing mapped surface

Normative existing HTTP schema:
[andril-api.v1.yaml](../contracts/openapi/andril-api.v1.yaml), operations
`listNotifications`, `getNotification`, `markNotificationRead`.

| Method/path | Input | Conditional success | Denial/validation behavior |
| --- | --- | --- | --- |
| GET `/api/v1/notifications/{module}` | module; query maxItems default20, integer1..100 | 200 NotificationListItemDto[] | 400 invalid bound/binding; 401 unauthenticated; 403 missing confirmed feature; 404 unsupported module/missing account; denied/unavailable scope returns empty list only after trusted context/account checks |
| GET `/api/v1/notifications/{module}/{notificationId:guid}` | module, notificationId | 200 NotificationListItemDto | 401/403 identity gates; 404 missing/unavailable/foreign item or unsupported selector |
| PATCH `/api/v1/notifications/{module}/{notificationId:guid}/read` | path only; no request body or client read timestamp | 204; server UTC timestamp | Same identity and scope gates; 404 if unavailable/foreign; repository preserves first successful read time |

Unsupported module parsing accepts neither numeric selectors nor a Dating alias.
Malformed UUIDs do not match the constrained routes. Missing account/foreign
resource outcomes intentionally avoid existence disclosure. Error bodies and
uniform cache headers on every middleware/model-binding path are not promised
beyond the existing OpenAPI. The controller declares no-store responses.

NotificationListItemDto JSON fields:

| Field | Type | Meaning |
| --- | --- | --- |
| id | UUID | Notification identifier |
| type | string | Existing type; no approved closed event vocabulary is invented |
| title | string | Authorized private notification title |
| preview | string or null | Authorized private preview; not an unrestricted push payload |
| createdAtUtc | DateTimeOffset JSON string | Server creation time |
| readAtUtc | DateTimeOffset JSON string or null | First read time |
| isRead | boolean | Derived from readAtUtc |

No account/profile IDs, provider destination or credentials are projected.
The list is bounded latest-items retrieval, not cursor pagination: no total,
page envelope or continuation token. Ordering/mark-read scope comes from the
[repository](../src/Andril.Persistence/Repositories/Communication/PostgresNotificationRepository.cs).
Its presence is not a deployed schema or production registration.

Backend-only push request: NotificationPushRequest(notificationId,
recipientScope(module,recipientModuleProfileId),deviceRegistrationId). No private
name, preview or provider token is carried in that request. Result outcomes are
NotSent=0, ProviderAccepted=1, TemporaryFailure=2, PermanentFailure=3.
Classification adds Unknown for unrecognized numeric outcomes; WasAccepted is
true only for ProviderAccepted and never proves device receipt. No public push
endpoint, retry policy or durable exactly-once guarantee is specified.

The D15-A06 correction at1627738 rechecks the original exact module/profile and
current push preferences after device authorization, immediately before send.
Revoked/changed scope, disabled/missing/mismatched preferences or failed final
reads cause zero sender calls; caller cancellation stops dispatch. Initial/provider
exception handling is unchanged. Sequential reads do not atomically coordinate
provider dispatch with revocation. Existing repeated-send/device-invalidation
limitations remain. Source:
[orchestrator](../src/Andril.Communication/Services/NotificationPushOrchestrationService.cs),
[freshness regressions](../tests/Andril.UnitTests/Communication/notification/NotificationDispatchFreshnessTests.cs).

## 3. Chat REST — isolated test contract, not an application API

The integration assembly alone maps these four operations under
`/__test/chat/v1/{module}/conversations`:

| Method/suffix | Request | Test response |
| --- | --- | --- |
| GET root | Module, fixture-owned scope, pageSize/cursor query | ChatPrototypePage<ChatPrototypeConversationDto> |
| GET `/{conversationId}` | Target selector | ChatPrototypeConversationDto |
| GET `/{conversationId}/messages` | Existing pageSize/cursor query | ChatPrototypePage<ChatPrototypeMessageDto> |
| POST `/{conversationId}/messages` | ChatPrototypeSubmitDto(text,moodTone=null) | 201 ChatPrototypeMessageDto |

Conversation DTO fields: conversationId,module. Message DTO fields:
messageId,conversationId,module,text,createdAtUtc,isOwnMessage (not moodTone).
The optional moodTone field belongs to the submit DTO; the older prototype's
message projection differs from the D10 history projection. Page fields:
items,nextCursor. Error fields: code,title,status. These are internal test DTOs,
not approved production OpenAPI; their fixture authentication must not be moved
into Program. Source:
[prototype application](../tests/Andril.IntegrationTests/Communication/Chat/Prototype/ChatPrototypeApplicationService.cs),
[DTOs](../tests/Andril.IntegrationTests/Communication/Chat/Prototype/ChatPrototypeContracts.cs),
[test host](../tests/Andril.IntegrationTests/Communication/Chat/Prototype/ChatPrototypeTestHost.cs).

Both prototype list/history queries require exactly one positive pageSize within
the existing fixture safeguard. An optional cursor must be a single nonempty
token bound to the same fixture/module/conversation. The fixture safeguard is
not an approved product capacity or entitlement.

D8/D9 backend management is separate from these older fixture DTOs. Current
ChatConversationResult<T> has status,value; ChatConversationStatus values:
Unavailable=0, Success=1, Denied=2, InvalidRequest=3, Conflict=4. Scope creation,
list items, details, history and submission require independent current
permissions. Content requires nonblank text and preserves Unicode; no approved
text limit is invented. MoodTone is nullable: every non-null value in Learning
or Hobbies is invalid. Social values require an exact match in the explicitly
configured `Communication:Chat:SocialMoodTones` vocabulary and an enabled row
in `andril_chat.social_mood_tone_vocabulary`; both sources default empty and no
value is seeded. No mood is inferred from text.

Scoped request replay and committed sequence order exist in the development
repositories. Request IDs and cursors are not authentication. Cursor ownership,
module/conversation/page size and first-page ceiling are bound server-side;
state is in memory, not durable across restart. Source:
[conversation contracts](../src/Andril.Communication/Chat/Development/ChatConversationManagementContracts.cs),
[message repository](../src/Andril.Communication/Chat/Development/DevelopmentChatMessageRepository.cs).

## 4. SignalR Chat candidate protocol v1

Only the loopback test host adds SignalR and maps `/__development/chat` with
CloseOnAuthenticationExpiration=true. The internal [Authorize] hub requires
ChatRealtimeDevelopment; changing an environment name or setting alone does not
map the hub in Program. Negotiation and WebSocket upgrade use Authorization
headers in the test client; no query-token support is introduced by A02.

| Hub method | Ordered arguments | Result |
| --- | --- | --- |
| SubscribeConversation | module, conversationId | ChatConversationResult<ChatRealtimeCheckpoint> |
| UnsubscribeConversation | module, conversationId | ChatConversationStatus |
| ReadHistory | module, conversationId, pageSize, cursor/null | ChatConversationResult<ChatRealtimeHistoryPage> |
| Acknowledge | module, conversationId, messageId | ChatConversationResult<ChatRealtimeCheckpoint> |
| RefreshSubscriptions | none | Task; no payload |

Events and JSON fields:

| Event | Fields | Privacy / reconciliation |
| --- | --- | --- |
| ConversationMessageCreated | version=1,eventId,module,conversationId,messageId,createdAtUtc | Metadata only; eventId is the canonical message UUID; fetch authorized history for content |
| ConversationAccessRevoked | version=1,module,conversationId | No private reason/actor/profile; remove protected local state |

Checkpoint fields: lastReconciledMessageId (nullable UUID). History page fields:
items,nextCursor. Each item contains messageId,module,conversationId,text,
createdAtUtc,moodTone. Enums serialize numerically with the existing SignalR JSON
defaults; dates are DateTimeOffset strings; record JSON property names are camelCase.

Subscriptions need explicit realtime authority in addition to readable history
and exact membership. Individual connection routing is not an authorization
grant. Acknowledge is local reconciliation, not durable receipt of all earlier
messages. Publication states NotAttempted=0, Attempted=1, Uncertain=2 describe
the backend sender result, not a separate client hub method or device delivery.
There is no SendMessage hub method: ChatRealtimeMessageSender reuses D9 mutation
and then publishes the canonical event. Failed publication does not roll back
stored content. Source:
[hub](../src/Andril.API/Development/Chat/DevelopmentChatHub.cs),
[record types](../src/Andril.Communication/Chat/Development/Realtime/ChatRealtimeContracts.cs),
[sender](../src/Andril.Communication/Chat/Development/Realtime/ChatRealtimeMessageSender.cs).

On reconnect: reauthenticate, reauthorize/resubscribe, obtain a fresh history
snapshot, follow its cursors in committed sequence order, deduplicate canonical
IDs and acknowledge after reconciliation. Never sort concurrent messages solely
by time/UUID or assume checkpoints/subscriptions survive reconnect/restart.
Missing/expired/revoked authority clears protected state. No typing/presence
event, distributed backplane, durable outbox or exactly-once delivery is claimed.

## 5. Calling on the same candidate hub

| Hub method | Ordered arguments | Result |
| --- | --- | --- |
| SubscribeCalls / UnsubscribeCalls | module, conversationId | CallOutcome |
| InitiateCall | module, conversationId, requestId, type | CallResult<CallView> |
| AcceptCall / RejectCall / CancelCall / EndCall / GetCall | module, callId | CallResult<CallView> |
| DisconnectCall / ReconnectCall | module, callId | CallResult<CallView> |
| GetCallCredential | module, callId | CallResult<CallCredential> |

CallOutcome: Unavailable=0, Success=1, InvalidRequest=2, Conflict=3,
ProviderUnavailable=4. CallType: Audio=1, Video=2. CallStatus:
Initiated=0, Ringing=1, Accepted=2, Connecting=3, Active=4, Ended=5,
Rejected=6, Cancelled=7, Missed=8, Failed=9, Disconnected=10.
CallResult<T> fields are outcome,value. A provider failure can include an
authorized Failed view, never private provider diagnostics.

CallView fields: callId,module,conversationId,type,status,version,createdAtUtc,
updatedAtUtc,cleanupPending,signalingPending. No participant account/profile,
provider room or credential is broadcast in this view.

Events, matching CallSignalKind numeric order0..10:
IncomingCall, CallRinging, CallAccepted, CallConnecting, CallActive,
CallRejected, CallCancelled, CallEnded, CallFailed, CallDisconnected, CallMissed.
Every CallSignal has version=1,eventId,callId,module,conversationId,status,
stateVersion,kind,createdAtUtc. Logical event identity is call/state-version/kind;
clients deduplicate by eventId and reject older stateVersion. IncomingCall is
callee-only; other state events are routed only to current authorized subscribers.
Delivery/retry is not durable; GetCall is authoritative after signaling reconnect.

Accept/reject are callee operations, cancellation belongs to the caller, and
read/end/reconnect/credential operations need an exact current participant and
independent call permission. Terminal states cannot reopen. Active requires
verified provider media observations plus current application authority, not
an arbitrary client command or webhook-only grant. Ring timeout has no approved
default; call/token options must be supplied explicitly.

CallCredential fields: endpoint,room,identity,token,expiresAtUtc. It is returned
only to the exact authorized participant in Connecting/Active, never in event
payloads, ordinary logs or diagnostics. Its ToString is just CallCredential.
The finite credential lifetime is bounded by current authority. Ending/removing
a participant and token expiry are different mechanisms; old-token rejoin and
provider cleanup need actual Cloud acceptance. Source:
[call records](../src/Andril.Communication/Calls/Development/CallContracts.cs),
[service](../src/Andril.Communication/Calls/Development/DevelopmentCallManagementService.cs),
[hub methods](../src/Andril.API/Development/Chat/DevelopmentChatHub.Calls.cs).

Mic mute, camera enable/switch, permission refusal, audio routing and device
resource release belong to the Flutter/RTC SDK UX. No server mute/camera HTTP
operation is specified here. No silent Video-to-Audio downgrade, recording,
offline incoming-call push or missed-call listing is implied.

## 6. LiveKit provider boundary — not app HTTP endpoints

The C# candidate implements ICallMediaProvider and ICallWebhookVerifier using
LiveKit Twirp RoomService and existing Microsoft JWT dependencies. It is not an
installed official .NET server SDK. Provider requests are POST to:

| Provider path suffix | Role |
| --- | --- |
| `/twirp/livekit.RoomService/CreateRoom` | Server-selected opaque two-participant association |
| `/twirp/livekit.RoomService/ListRooms` | Verify exact room existence |
| `/twirp/livekit.RoomService/ListParticipants` | Inspect exact associated ACTIVE participants |
| `/twirp/livekit.RoomService/RemoveParticipant` | Remove a bound participant during cleanup |
| `/twirp/livekit.RoomService/DeleteRoom` | Close only the associated room |

Server management JWTs remain server-only. Participant JWTs bind one opaque room
and exact opaque identity, finite expiry, publish/subscribe, no data publish or
room-admin permission, and microphone-only sources for Audio or microphone/camera
for Video. The app never receives the signing secret.

Configuration key names (never values): LiveKitSandbox:Enabled, ApiEndpoint,
RtcEndpoint, ApiKey, ApiSecret. The loader requires explicit Enabled=true and
ChatRealtimeDevelopment. HTTPS/WSS is required except explicitly allowed loopback
development HTTP/WS; credentials/paths/query/fragment in endpoints are rejected.
Its server-management lifetime is one minute; that is not an approved universal
participant-token lifetime. The isolated HTTP client disables redirects/cookies
and bounds connect/request deadlines including response-body consumption.

Webhook input to VerifyAsync is **unaltered raw bytes** plus Authorization text
(the candidate accepts a JWT with or without Bearer prefix). It validates HS256
signature, configured issuer, finite lifetime and signed base64 SHA-256 body hash.
Only then does it decode id,event,createdAt (integer or numeric string),
room.name and optional participant.identity. Supported event strings:
room_started, participant_joined, participant_left, room_finished.

The call service separately checks known room/participants, event ID/body
fingerprint conflicts, per-participant time watermarks, terminal state and current
application authority. Replay records/provider associations are process-local.
There is **no mapped webhook URL**, production ingress configuration, durable
webhook inbox or activation bypass. Source:
[adapter](../src/Andril.API/Development/Calls/LiveKitDevelopmentAdapter.cs),
[sandbox configuration](../src/Andril.API/Development/Calls/LiveKitSandboxConfiguration.cs).

## 7. A02 automated acceptance and remaining handoffs

[ChatCallingHostBoundaryTests](../tests/Andril.SecurityTests/Communication/Chat/ChatCallingHostBoundaryTests.cs)
checks the real Program EndpointDataSource, handler/hub/type metadata, actual
DI descriptors/effective services and API Explorer input to OpenAPI. Production,
Development and ChatRealtimeDevelopment remain closed even with the sandbox flag
set. Notification operations remain exactly the three authenticated descriptions.
The tests do not require a private module's endpoints to be otherwise unchanged.

HTTP checks reuse the existing asymmetric signed-JWT fixture (same production
bearer validator, synthetic public keys/identity HTTP, fixture-only auth-test
control). Missing/invalid/expired/non-user identities remain unauthorized.
For signed HTTP cases, a fail-only account-repository tripwire permits the real
AccountService/controller to be constructed without database configuration and
asserts zero account persistence calls. It supplies no account or M4 grant. The
separate default-host registration tests replace no application dependencies.
Valid subjects, another valid subject and spoofed profile/module/match claims
cannot expose development routes or bypass Notification's missing confirmed gate.
The existing fallback policy challenges even unknown URLs: 401 alone does not
prove absence. Tests also prove no mapped endpoint and 404 for valid identities.
Illustrative call/credential/webhook/demo URL probes are absence checks, not newly
approved paths. No new authentication scheme or positive M4 authority is supplied.

Standalone DenyAll fallback and the host's actual recipient/service remain
non-granting when the same resource UUID is reused across all three modules and
Chat operations. Serialization regressions pin the metadata-only event/view and
Notification DTO keys; a future private actor or credential field requires
explicit review. Credential diagnostics remain redacted. No deployed Flutter,
provider, database, multi-node or atomic-revocation acceptance is claimed.

Next is M4-A03: M2 trusted account/profile/session/device/standing authority;
M5 operation-specific communication and current Dating adult/opt-in/match/block/
unmatch evidence; M6 current restrictions/release and auditable revocation.
Agree freshness/revision/epoch and read-release/write-commit coordination before
implementing positive adapters. Profile access, account Active, group membership
and the approved LiveKit provider selection cannot substitute for these grants.

A breaking field/enum/error/authorization/availability change requires a reviewed
contract revision and updated acceptance evidence; this document alone grants no
production compatibility promise. Existing D7–D13 and MoodTone module/vocabulary restrictions,
Notification D15-A06 and default production gates remain unchanged.

## 8. A02 verification record

All checks ran on the existing Member-4 baseline plus only this document and the
new host-boundary test file, using .NET10.0.400 / Release. Application source,
OpenAPI YAML, dependencies, workflows and existing test implementations were
unchanged. The D15-A06 service Git blob remains
fe1adbfe6df04677c31ee77f9fa146f426f69177, identical to1627738.

| Check | Result |
| --- | --- |
| New A02 targeted security acceptance | 20 passed, 0 failed/skipped |
| Full security suite | 1,716 passed, 0 failed/skipped |
| Architecture | 13 passed, 0 failed/skipped |
| M4 unit regressions, including Notification freshness | 1,148 passed, 0 failed/skipped |
| M4 integration, excluding credentialed LiveKitSandboxTests | 872 passed, 0 failed/skipped among selected tests |
| Release solution build, existing restored dependencies | Passed; 0 errors/warnings in this incremental build |
| Relative documentation links and git diff checks | Passed |

Commands from repository root:

```powershell
dotnet build Andril.slnx -c Release --no-restore
dotnet test tests/Andril.SecurityTests/Andril.SecurityTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~ChatCallingHostBoundaryTests
dotnet test tests/Andril.SecurityTests/Andril.SecurityTests.csproj -c Release --no-build --no-restore
dotnet test tests/Andril.ArchitectureTests/Andril.ArchitectureTests.csproj -c Release --no-build --no-restore
dotnet test tests/Andril.UnitTests/Andril.UnitTests.csproj -c Release --no-build --no-restore --filter FullyQualifiedName~Andril.UnitTests.Communication
dotnet test tests/Andril.IntegrationTests/Andril.IntegrationTests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~Andril.IntegrationTests.Communication&FullyQualifiedName!~LiveKitSandboxTests'
```

TRX and command logs are retained locally under ignored TestResults/A02. No real
provider/media or live PostgreSQL test was run. This does not claim a fresh
dependency advisory scan or resolution of the separately investigated M1 CV
timing-sensitive push-CI issue. Subsequent CI must be assessed at its actual
checkout SHA; a PR merge check may contain newer Develop fixes.
