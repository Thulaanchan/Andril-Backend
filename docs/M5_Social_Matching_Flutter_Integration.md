# Social matching and relationships for Flutter

Use a confirmed Supabase bearer identity for every request. The server resolves the private Social profile from the authenticated account. Send the target's **Social profile ID** from an Explore card. Requests and responses are private and use `Cache-Control: no-store`.

## Explore and distance

`PUT /api/v1/social/matching/preferences` records an explicit discoverability choice and the approved filters. A profile begins with no matching preferences. Set `discoverable` to `false` to suppress the profile from new discovery. The age range is 18 through 99 and the distance range is 0 through 999 km, with each minimum at or below its maximum.

```json
{
  "discoverable": true,
  "showMe": "All",
  "minAge": 18,
  "maxAge": 55,
  "minDistanceKm": 0,
  "maxDistanceKm": 100,
  "languages": ["Tamil"],
  "connectionGoals": ["Friendship"]
}
```

The acknowledged update returns `204`. The `showMe` values are `All`, `Men`, and `Women`. Send the approved language and connection-goal labels from the Social selectors. `PUT /api/v1/social/location` accepts a foreground, consented device reading and returns `204`.

```json
{"latitude": 6.912345, "longitude": 79.911111, "consent": true}
```

These coordinates are synthetic test input. The server stores a coarse cell and the time of receipt. `DELETE /api/v1/social/location` clears the stored location evidence and returns `204`. Avoid background submissions. Withheld or withdrawn location leaves relationship operations available.

`GET /api/v1/social/explore?limit=20&rotationOffset=0` returns `200` and an array. `limit` defaults to 20 and caps at 100. `rotationOffset` is a non-negative integer that rotates the bounded ranked batch. A profile needs current authorized evidence for both participants, with distance within both ranges. Missing, expired, or withdrawn evidence excludes the candidate. Render `[]` as an empty feed.

```json
[
  {
    "candidateProfileId": "10000000-0000-0000-0000-000000000002",
    "displayName": "Sample profile",
    "age": 28,
    "approximateDistanceKm": 11,
    "sharedLanguages": ["Tamil"],
    "sharedConnectionGoals": ["Friendship"]
  }
]
```

The six fields in the example are the complete card. A skipped questionnaire leaves the personality factor unavailable, so the existing engine evaluates the available factors.

## Interest, relationship status and safety

Send `POST /api/v1/social/relationships/interest` with an explicit choice.

```json
{"targetProfileId":"10000000-0000-0000-0000-000000000002","isPositive":true}
```

A successful unilateral action returns `200` with the caller's own outcome.

```json
{"success":true,"matchCreated":false,"matchId":null,"visibleState":"PendingUnilateral"}
```

An accepted negative decision uses `Passed`. Two affirmative decisions can yield `Matched` and an authorized `matchId`. When an affirmative request repeats an active match, `matchCreated` is `false` and the match ID is stable. Handle `success:false` as a failed operation even when HTTP returns `200`.

`GET /api/v1/social/relationships/{targetProfileId}/status` returns `hasActiveMatch`, `matchId` and `matchedAtUtc`. Render an inactive result without a match card.

```json
{"hasActiveMatch":false,"matchId":null,"matchedAtUtc":null}
```

`POST /api/v1/social/relationships/{targetProfileId}/revoke` and `DELETE /api/v1/social/relationships/{targetProfileId}` return `200` with `success` and `matchRevoked`. A repeat can return `{"success":true,"matchRevoked":false}`. Communication and AI require separate authorization.

`PUT /api/v1/social/safety/blocks/{targetProfileId}` blocks a target and revokes any active match. `DELETE` on the same path removes only the caller's own block. Both return `204`. Unblocking leaves previously revoked matches revoked. Present generic unavailable or denied states without indicating whether the caller or target blocked the pair.

The moderator surface uses `PUT /api/v1/social/safety/restrictions/{targetProfileId}` with `{"restricted":true}` or `{"restricted":false}`. It requires a confirmed operator with an explicit Social moderation grant and returns `204` on committed decisions.

## Errors and environment

Handle `400` for invalid fields or malformed JSON, `401` for missing or invalid bearer identity, `403` for unconfirmed identity or denied access, `415` for a non-JSON request body on JSON operations, and `503` for unavailable identity verification or storage. Display generic retry or unavailable states for `503`. With feature activation off, the affected routes are absent and return `404`.

The local and CI acceptance runs use a disposable PostgreSQL instance and isolated bearer confirmation. Apply the Accounts and Social migrations on an identified environment before enabling the matching runtime. Provide the existing `ConnectionStrings:AndrilAccounts` configuration without committing credentials. Set `SocialMatching:EnablePersistence` and provide a restricted `SocialMatching:RuntimeRole`. Keep `SocialQuestionnaire:EnablePersistence` and its role independent. To enable location and Explore, explicitly set `SocialMatching:EnableDistanceDiscovery`, `SocialMatching:Location:CellSizeDegrees`, and `SocialMatching:Location:MaximumAge`. The cell size accepts values from `0.01` to `90` degrees with at most two fractional digits. The freshness limit is a positive `TimeSpan`. Choose approved values as part of environment configuration.

The role needs Social schema usage, the scoped safety and matching function grants, and the table and column privileges validated at startup. Keep account demographics, private profiles, block rows, safety audit and moderation grants under their authority owner. M6 provisions the trusted operator rows. Production deployment requires its own identity-provider verification and role provisioning.

Run `pwsh -NoProfile -File scripts/ci/run-member-05-social-db.ps1` with `ANDRIL_M2_TEST_POSTGRES` scoped to the disposable loopback maintenance connection. The script requires every manifest case to execute and pass. [Versioned Social matching OpenAPI](../contracts/openapi/social-matching.v1.yaml)

## Catalogue interests and personality

These operations require `SocialMatching__EnablePersistence=true` and their own flags. Enable `SocialMatching__EnableInterestSelections` for interests and `SocialMatching__EnablePersonality` for personality. Use confirmed identity and the active opted-in adult Social profile. All responses use `Cache-Control: no-store`.

| Method and route | Body and verified result |
| --- | --- |
| `GET /api/v1/social/matching/interests/catalogue` | `200` with active `id` and `displayName` pairs. An empty array is a valid unconfigured catalogue. |
| `GET /api/v1/social/matching/interests/me` | `200` with own `interestIds` and `revision`. Null means no committed selection. |
| `PUT /api/v1/social/matching/interests/me` | Send `{ "interestIds": [] }` to clear or supply distinct active catalogue UUIDs. Returns `204` or `400` for an invalid selection. |
| `GET /api/v1/social/matching/personality/me` | `200` with own current `questionnaireResponseId`, `questionnaireVersion`, `unresolvedAxes`, `hasConfirmation` and optional `partnerPreferences`. |
| `PUT /api/v1/social/matching/personality/preferences` | Send Social, communication and planning preference values together. All null clears them. Returns `204`, or `409` when initial matching preferences are missing. |
| `PUT /api/v1/social/matching/personality/confirmation` | Send `questionnaireResponseId` from the current owner view and explicit choices for one or more unresolved axes. Returns `204`, `409` for stale or unavailable questionnaires, or `400` for invalid choices. |

Partner preferences use `0` for Either, `1` for Reserved, LessExpressive or Spontaneous, and `2` for Outgoing, Expressive or Structured on the corresponding axis. Confirmation uses `0` for the first tendency and `1` for the second. A completed questionnaire with unresolved axes may be confirmed explicitly. A skipped questionnaire has no confirmation reference. Reload the private view after `409`, withdrawal or failed authorization. Treat `401` as a sign-in state, `403` as a denied state, and `503` as a retryable authority outage. Clear locally held data on sign-out or module change.

The operator provisioning function belongs to a separately authorized database role. Populate the catalogue only from the approved Social source. No production entries are bundled. Other profiles' private selections, confirmation choices and questionnaire answers remain absent from Explore cards.

## Contextual AI consent availability

There are no active Social contextual AI consent or generation HTTP operations. Internal PostgreSQL verification covers scoped consent and module-epoch revocation. Flutter should leave contextual AI controls unavailable until authoritative login/logout and conversation evidence, explicit interaction evidence, privacy, quota, budget and late-reply enforcement are integrated. [Runtime dependencies](M5_Social_Contextual_AI_Runtime_Readiness.md)

The [runtime integration matrix](M5_Runtime_API_Acceptance.md) records the supported Social and Group operations verified together. Flutter should leave Contextual AI consent, generation, chat and call actions unavailable for this API surface. The existing starter selection endpoint has no module-switch or durable session-revocation contract.

## Likes and Connections

All three list routes require the caller’s confirmed bearer identity and current adult, active, opted-in Social profile. Use the same Authorization header as Explore. The server resolves the caller's profile from identity.

| Flutter screen | Route | Item fields |
| --- | --- | --- |
| Sent Likes | `GET /api/v1/social/relationships/sent-likes` | `profileId`, `displayName`, `likedAtUtc` |
| Received Likes | `GET /api/v1/social/relationships/received-likes` | `profileId`, `displayName`, `likedAtUtc` |
| Mutual Connections | `GET /api/v1/social/relationships/mutual-connections` | `profileId`, `displayName`, `matchId`, `matchedAtUtc` |

A successful page is `{"items":[],"nextCursor":null}` when empty. Omit the cursor for the first page. Send `limit` from 1 to 50, or omit it for 20. The server orders by recorded time descending and uses the peer profile ID as a stable tie-breaker. When `nextCursor` is a string, pass it unchanged as `cursor` on the same route. Stop when it is null. Pages reflect current authority at the time of each read. Refresh from the first page after a relationship action or a change to the signed-in profile.

| HTTP status | Flutter behavior |
| --- | --- |
| 200 | Render the current page or empty state |
| 400 | Reset malformed pagination and request the first page |
| 401 | Refresh authentication or return to sign-in |
| 403 | Treat Social profile access as unavailable |
| 503 | Show a retryable service-unavailable state |

Responses use `Cache-Control: no-store`. Sent Likes shows the caller’s own positive decisions and conveys no peer response. Blocked, restricted or otherwise ineligible peers are omitted without a reason. Mutual Connections returns active committed matches only and carries no permission for chat, calls or AI. List responses contain no questionnaire answers, location evidence or Accounts identifiers.

## Received Likes and explicit sender acknowledgement

Decision [AND-M5-LEAD-RECEIVED-LIKES-20261129-01](M5_Received_Likes_Disclosure_Decision.md) authorizes eligible Free and Premium recipients equally. The two new operations require `SocialMatching:EnableReceivedLikes=true` together with verified Social persistence and restricted database privileges. Deployments that have not enabled and accepted this configuration must keep the screen unavailable. The configured M5 surface adds two operations to the existing 37; development deployment acceptance is recorded separately.

Before offering a disclosable positive like, show this notice and require an explicit affirmative action:

> Your new positive likes can be visible to their recipients when you explicitly authorize disclosure.

Send `POST /api/v1/social/relationships/disclosure-acknowledgements` with:

```json
{"policyVersion":"AND-M5-LEAD-RECEIVED-LIKES-20261129-01","acknowledged":true}
```

The `200` response contains `acknowledgementId`, `policyVersion`, server-controlled UTC `acknowledgedAtUtc` and `notice`. Bind locally held evidence to the signed-in Social profile and current policy. Clear it on sign-out or module change. Never infer acknowledgement from a subscription, an existing like, a page visit or previous terms acceptance.

For a genuinely new positive decision, send the existing `POST /api/v1/social/relationships/interest` fields `targetProfileId` and `isPositive:true` together with `disclosureAcknowledgementId` from that response and `disclosurePolicyVersion` equal to the current policy. Both disclosure fields are required together and cannot accompany a negative decision. Legacy requests without these fields retain their existing confidential behavior, even when the sender previously acknowledged. The write response still describes only the caller's own outcome; a unilateral like grants no match, chat or call authority.

Acknowledgement alone never unlocks historical likes. An already positive confidential decision cannot be upgraded by resubmitting it with acknowledgement evidence. Do not automatically replay historical or failed writes to populate the recipient screen. Reject obsolete, missing or foreign evidence; obtain fresh acknowledgement after an eligibility epoch changes rather than reusing an invalidated receipt.

`GET /api/v1/social/relationships/received-likes` uses the pagination and status handling above and returns `items` with only `profileId`, `displayName` and `likedAtUtc`, plus `nextCursor`. Received Likes cursors belong to this route and cannot be reused on Sent Likes or Mutual Connections. The recipient scope is resolved server-side; the client supplies no owner identity. Responses use `Cache-Control: private, no-store`.

Only current, explicitly authorized positives appear. Historical confidential likes, negatives, profiles previously passed by the recipient, active mutual connections and blocked, restricted, inactive or otherwise ineligible participants are excluded without a reason. Unknown overwritten historical pass evidence fails closed. Blocking/unblocking, restriction removal or module reactivation cannot resurrect stale disclosure authority. Refresh on safety or lifecycle changes and clear cached cards when access is denied. Received Likes never authorizes another module, AI, chat or calls.
