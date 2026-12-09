# Team API functional acceptance — AND-QA-API-212-20261204

Status: **IN PROGRESS**. Baseline Develop `b23de9359eb7aaa4caa6dd840542f4d53ee03cc6` (merged PR #866).

The canonical register [team-api-functional-acceptance.v1.json](team-api-functional-acceptance.v1.json) lists exactly 212 unique HTTP operations, grouped by inventory owner. It is a working register, not a release certificate. Stable IDs are assigned in this initial register and must not be regenerated when adding operations.

| Owner | Operations |
| --- | ---: |
| M1-Learning | 45 |
| M2-SharedCore-Economy | 58 |
| M3-Hobbies | 29 |
| M4-Communication | 22 |
| M5-Social-Groups | 43 |
| M6-Admin-Moderation | 13 |
| System | 2 |
| Total | 212 |

## Evidence levels

- **Composition PASS**: verified in the prior CI run linked in the register; the isolated Program uses real registrations, but suppresses application-owned hosted startup workers.
- **Anonymous boundary**: new CI test issues one credential-free request for each of the 207 expected bearer operations, using synthetic route values. It checks the intended endpoint, exact 401 and Bearer challenge. Three public reads check expected status; the unavailable synthetic database must give readiness 503. Two webhook routes are checked for transport metadata only, never dispatched.
- **Authenticated positive / negative**: use disposable PostgreSQL, approved scoped roles and synthetic accounts; prove persistence, returned schema, isolation, validation, and relevant replay/rollback rules. Candidate tests in the register are only leads, not acceptance evidence. A test name or suite-level pass cannot establish an individual operation's complete acceptance.
- **Public/provider functional**: verify contract outputs; verify Stripe and LiveKit signatures/replay with approved sandbox evidence. No live financial or communications writes.
- **Hosted runtime**: use the normal TeamIntegration host with all startup gates intact. Existing hosted migrations and provider readiness must be independently proven. Do not substitute a synthetic host for this step.

## Run the first executable acceptance gate

```powershell
dotnet test tests/Andril.SecurityTests -c Release --filter FullyQualifiedName~TeamRuntimeInventoryTests
```

The existing backend CI runs this suite. The first batch is pending until exact-head CI reports results; the register deliberately does not pre-mark its results. Review failures by operation ID/method/path. For functional acceptance, record exact commit, CI run/test method, environment, expected/actual status, persistence/negative evidence and result; never record tokens, private data or provider secrets. Mark PASS only with sufficient scoped execution evidence. BLOCKED requires a concrete missing dependency. Keep eight policy-blocked Learning AI operations outside the active 212.

## Next batches

Use existing PostgreSQL HTTP suites for Learning, Shared Core/Economy, Hobbies, Communication, Social/Groups and Admin/Moderation. Map exact assertions, execute missing cases on disposable data, and separately validate configured hosted services. Existing M5 documentation is a starting point, not a new blanket acceptance decision. No migrations or external provider operations are authorized by this register.

## Batch 2A — M5 scoped PostgreSQL evidence

The previous exact-head CI run [47396820801](https://github.com/Thulaanchan/Andril-Backend/actions/runs/47396820801) passed all 286 required database tests with zero skips. All 43 M5 rows now link to exact manifest test methods and a description of the observed HTTP behavior; 41 rows have observed positive HTTP evidence and 28 have explicit negative HTTP evidence. These counts overlap. The recommendation evaluate route has only fail-closed HTTP evidence; no successful provider execution is claimed. POST group leave and DELETE relationship revocation have newly extended active-state tests, awaiting fresh CI. The register's overall functional acceptance remains PENDING; prior scoped evidence is not an approval of the hosted environment. Batch 1 anonymous checks were verified at 090cbfcc93850fa2c96d728ffea3298ab663a4cb.

## Cross-owner evidence review — all 212 operations

PR #868 passed all five workflows; [database run 47399860647](https://github.com/Thulaanchan/Andril-Backend/actions/runs/47399860647) passed 286/286 required tests with zero skips, including active group leave and active DELETE unmatch. All 212 register rows now have an evidence review disposition. 50 additional non-M5 rows have reviewed direct HTTP observations; 119 remaining rows require exact direct HTTP review/execution. The related test classes/manifests on those rows are candidates, not confirmed HTTP passes. System readiness 503 is not a healthy deployment result. Two additional Hobbies GET readback assertions are implemented and await fresh CI. Final functional acceptance and hosted Supabase remain pending.

| Owner | Operations | Reviewed scoped HTTP | Further direct HTTP review |
|---|---:|---:|---:|
| M1-Learning | 45 | 12 | 33 |
| M2-SharedCore-Economy | 58 | 17 | 41 |
| M3-Hobbies | 29 | 19 | 10 |
| M4-Communication | 22 | 0 | 22 |
| M5-Social-Groups | 43 | 43 | 0 |
| M6-Admin-Moderation | 13 | 0 | 13 |
| System | 2 | 2 | 0 |
