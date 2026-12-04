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
