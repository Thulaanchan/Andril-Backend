# M3 to M5 Backend reconciliation

Baseline `6c6d8782354ecead47c4cc323cfa99a815c0006e` was verified against remote Develop. Candidate branch `codex/m3-flight-points-reconciliation` was created in a separate worktree. The original Member-3 checkout at `229fd2ddbcc4e8bf514f0d1e5810b7b13b7d864f` retained all 21 original file hashes. Backup `m3-member3-local-changes-229fd2d.zip` has SHA-256 `C371311701A85A669E975162328462267BF7079769EDEB72FACBFA534276B8A2`. The previous reconciliation report uses the same row numbers. None of the 21 paths changed between `c300613` and the refreshed baseline.

## File dispositions

| # | Original file | Disposition and action |
| --- | --- | --- |
| 1 | HobbiesMapDbContext.cs | HOLD. Add mappings with the accepted successor schema. |
| 2 | HobbiesMapDbContextModelSnapshot.cs | SUPERSEDED. Regenerate from the accepted chain when the successor is approved. |
| 3 | FlightPointsLedgerRepository.cs | CONTRACT BLOCKED. Confirm how the producer stages writes in one transaction. |
| 4 | MapAttractionLifecycleWriter.cs | CONTRACT BLOCKED. Review lock order with lifecycle row locks. |
| 5 | MapContributionSubmissionWriter.cs | CONTRACT BLOCKED. Owner-visible timestamps cannot establish global submission order. |
| 6 | MapModerationRepository.cs | CONTRACT BLOCKED. Keep accepted moderation, revision and replay authority while deciding where Explorer allocation occurs. |
| 7 | MapPrivateMediaStore.cs | CONTRACT BLOCKED. Review coordination with accepted finalization, deletion and cleanup. |
| 8 | HobbiesMapMigrationTests.cs | SUPERSEDED. Keep assertions for both accepted migrations. Extend with an approved successor. |
| 9 | MapAttractionLifecycleMigrationAcceptanceTests.cs | SUPERSEDED. Retain current migration, lifecycle and Gallery isolation cases. |
| 10 | MapAttractionLifecyclePersistenceTests.cs | SUPERSEDED. Preserve the accepted migration order and offline model checks. |
| 11 | MapContributionRewardEligibilityReaderTests.cs | ADAPT. Add the identity cases alongside the accepted evidence assertions. |
| 12 | M3_FP02_Reward_Event_Identity_and_Coordination_PROPOSED.md | ADAPT. The refreshed decisions and evidence are recorded here. Retain the original in the backup. |
| 13 | MapFlightPointCoordinationConfiguration.cs | CONTRACT BLOCKED. Settle entitlement mapping and keep reversal policy separately gated. |
| 14 | 20261128093000_AddMapFlightPointsCoordination.Designer.cs | SUPERSEDED. A successor needs a new position and model snapshot. |
| 15 | 20261128093000_AddMapFlightPointsCoordination.cs | HOLD. The draft rejects all populated ledgers and predates two accepted migrations. |
| 16 | FlightPointsLedgerTransactionParticipant.cs | CONTRACT BLOCKED. Confirm transaction, cancellation and rollback ownership. |
| 17 | MapFlightPointsCompletedRewardReader.cs | ADAPT after acceptance. Preserve the useful event/outcome matching for unknown-commit replay. Develop already prevents repeat credit for the same contribution. |
| 18 | MapFlightPointsRewardIdentity.cs | CARRY FORWARD. Pure projection with no runtime registration while the identity contract is reviewed. |
| 19 | MapFlightPointsEntitlementWriter.cs | CONTRACT BLOCKED. Keep one server-side writer and adopt keys only after acceptance. |
| 20 | MapRewardAttractionLock.cs | HOLD. Review against unique-index serialization and the lock order of all participating paths. |
| 21 | MapAttractionLifecycleMigrationAcceptanceTests.FlightPointsCoordination.cs | ADAPT after acceptance. Retain direct fixture evidence and exercise the selected design through the real claim path with runtime roles. |

## Reward identity

M5 confirmed +5 once for the first eligible Admin-approved contribution per user and place, plus +10 once for the first eligible Explorer contribution per place. Rewards are server-authorized, isolated from XP and purchased coins, and preserve historical ledger entries.

The [eligibility reader](../src/Andril.Persistence/Repositories/Hobbies/MapContributionRewardEligibilityReader.cs) joins the scoped contribution with its approval receipt, audit and finalized private media. It verifies Hobbies owner, contribution, attraction, capture session, receipt revision and evidence before returning the contribution, owner profile, attraction and accepted decision identifiers. The [claim producer](../src/Andril.Persistence/Repositories/Hobbies/FlightPointsRewardProducerService.cs) resolves the active Hobbies owner within its own transaction and rechecks authority before commit.

| Scope | Deployed contract | Candidate for acceptance |
| --- | --- | --- |
| Event replay | `contrib:{contributionId:N}:first` and `attraction:{attractionId:N}:first-explorer` | Verified contribution ID, accepted decision ID and reward type. Confirm stability across approval replay and any future moderation revisions. |
| Base entitlement | Unique base grant per contribution. Distinct approved contributions by the same profile at one attraction can each receive +5. | Unique base entitlement by Hobbies profile, attraction and reward type. Confirm profile and attraction map to the intended durable user and place. Distinct events can target the same entitlement. |
| Explorer entitlement | Unique bonus grant per attraction. The winning owner is recorded on the ledger row. | Unique Explorer entitlement by attraction and reward type, with a separate recipient. A shared key identifies the award slot. Ordering selects the winner. |

Once accepted, enforce the entitlement scopes in the database and insert the entitlement and grant in the same transaction. A competing insert must observe the same entitlement constraint, and failed settlement must release the entitlement. For an exact replay after a lost response, reconstruct the committed owner-visible outcome without another credit. Confirm whether API replay must return the original payload or retain the existing already-granted response with the current balance.

## Explorer ordering specification for acceptance

| Case | Current behavior | Decision or required assertion |
| --- | --- | --- |
| Eligible | Active owner and verified approval, audit and private media evidence. | Preserve the evidence gate. Agree whether eligibility is fixed at approval or re-evaluated at award. |
| Submission order | Persisted submission timestamp exists. Claim does not rank by it. | M5 must select the governing event. With submission order, define how long to wait for earlier submissions still in review. |
| Approval order | Durable approval receipt and decision time exist. Claim does not rank by them. | If selected, define whether the winning event is decision recording or committed approval, and where it is serialized across owners. |
| Claim order | The first successful eligible claim to insert and commit the attraction-wide bonus wins. | This implements one Explorer bonus per place. It establishes the first eligible contribution only if M5 explicitly chooses claim settlement as the ordering event. |
| Concurrent approvals or claims | The unique Explorer index prevents a second bonus. Relative approval order does not constrain claim order. | Assert one bonus and the approved winner with reversed claim order, overlapping approvals and claims, and rollback of a contender. |
| Ties | No explicit contribution ranking or tie-break. | Specify a trusted deterministic secondary order for equal timestamps or an authoritative serialized sequence. A GUID alone cannot prove event order. |
| Rejected or invalid | Missing or inconsistent approval evidence and invalid media fail eligibility. | Assert that these candidates never reserve either reward. Decide how a later invalidation of a previously eligible candidate affects future allocation. Preserve already posted ledger history. |
| Replay | Repeated contribution claim encounters the existing base grant. | Verify stable entitlement and no second ledger entry after a committed response is lost. |

## Transaction and forward migration proposal

Retain the accepted claim producer as the single writer. It uses Read Committed, owner-scoped RLS, conflict-safe inserts and a pre-commit authorization check. A successor should resolve the owner, validate evidence, acquire any approved coordination lock before touching later-ranked rows, reserve the selected entitlements, stage matching credits and commit together. Use the database uniqueness constraint as the final fence. An attraction-row or transaction advisory lock is a candidate only if the selected ordering needs shared serialization and M2/M6 confirm a consistent order across submission, moderation, media cleanup, lifecycle and claim. Cross-owner winner selection needs a narrowly scoped, approved server authority. Owner sessions must not gain foreign ledger reads or direct unrestricted writes.

Start after `20261202010100_HardenHobbiesMapAndFlightPointsSecurity` and `20261203030000_FlightPointsGrantUniqueness`. Preflight on a disposable populated copy using the migration role. Group base grants by owner profile and attraction, Explorer grants by attraction, and verify the durable source linkage for each proposed event. Report conflicts and ambiguous mappings and stop before cutover. Preserve grants, reversals, original keys, balances and timestamps. If the profile/place identity and historic conflict handling are accepted, add an entitlement table with a unique scope, seed all unambiguous occupied entitlements from historical grants and verify row-level ledger digests and owner totals before switching the writer. If multiple historical rows map to one entitlement, require an approved mapping or explicit conflict treatment before release. Do not recompute, reverse or delete those rows. Install the additive schema before enabling the writer, fence mixed-version claims during cutover, and reconcile interrupted requests against the committed entitlement and ledger before retrying. For rollback, first fence claims and disable the new writer. Retain all ledger entries and the occupied entitlements until M2/M6 confirm a compatible recovery path. Reverting to an older writer alone could reopen the same-owner/place gap.

### Disposable PostgreSQL acceptance cases

| Fixture and action | Required evidence |
| --- | --- |
| Apply accepted chain, seed grants and reversals, record ledger digests and balances, apply successor | All original rows, balances and owner visibility match. The seeded entitlement prevents another credit for a historical award. |
| Seed distinct historical contribution grants for one owner/place, then attempt successor | Preflight reports the conflict and rolls back the upgrade. All rows and the accepted migration history are intact. |
| Claim two eligible contributions for one owner/place from separate transactions, then replay both | Exactly one base credit. No orphan entitlement. Both retries yield the approved owner-scoped response. |
| Compete two owners for Explorer, reverse submit/approve/claim order and test a tie | Exactly one bonus for the approved winning event; both eligible owners can receive their own base grant. Neither can inspect foreign ledger rows. |
| Cancel after entitlement staging, revoke authority before commit, and retry after simulating a lost commit response | Failed transactions leave no partial records. Committed transactions replay without second credit. Gallery, another Hobbies owner and a revoked session cannot claim or read the reward. |

Baseline disposable tests already include concurrent same-contribution retry, competing owners for one Explorer bonus, foreign and revoked claims, and rejection of duplicate grants during the existing migration. Run `FlightPointsGrantAtomicityPostgresTests` and the existing Map lifecycle and migration partitions in the approved disposable environment. The successor cases above require the accepted schema, ordering and transaction implementation.

## Acceptance owners

- **M5** confirms the governing Explorer event, tie-break, earlier pending submissions and any post-approval invalidation rules.
- **M2** confirms durable user/place identifiers, event stability, existing conflict handling, migration/backfill under deployed RLS roles and a transaction/lock order that avoids granting cross-owner access.
- **M6** confirms approved moderation receipt and audit semantics, the transaction boundary with the Admin workflow, and the owner-visible replay contract. M2 and M6 verify the disposable upgrade, concurrency, rollback, replay and isolation cases before production integration.
