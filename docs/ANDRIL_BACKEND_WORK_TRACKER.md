# ANDRIL Backend Completion Work Tracker — Batch 02

Repository: `Thulaanchan/Andril-Backend` | Working branch: `Member-5` | Target: `Develop`

> Status definitions: **Implemented** (code present on branch/PR), **Merged** (integrated to `Develop`), **Verified** (mandatory CI + PostgreSQL/offline QA passed).

## Checkpoint

- `Develop` HEAD: `f15ae674135ed610055be9ea8b67ca4eab7697f3`
- `Member-5` pre-recovery HEAD: `84c11619398b99624f5481c3211f87c05b3ccebf` (PR `#833`, open)
- Preserved external state: PR `#827` untouched; 3 unstaged UTF-8 BOM-only working-tree files preserved excluded from commits.

## Task Ledger (B02-T01 .. B02-T20)

| Task | Scope / Summary | Implemented | Merged | Verified | PR / SHA / QA Evidence | Blockers / Notes |
| --- | --- | --- | --- | --- | --- | --- |
| B02-T01 | Resolve Windows PowerShell ANSI/em-dash encoding mismatch in `Test-VerifyMember02Results.ps1` | Yes | Yes | Yes | Batch 02 early PR -> Develop | Resolved |
| B02-T02 | Repository protections, rulesets, and mandatory checks on `Develop` | Blocked | No | No | Retained governance blocker | Requires authorized repository admin configuration |
| B02-T03 | Admin grant / persistence audit recovery | Yes | Yes | Yes | PR `#830` / `#831` | Resolved |
| B02-T04 | Foundation runtime / verification parity | Yes | Yes | Yes | PR `#831`, post-merge `Develop` `9041aaad5f7ac74db88b249811ed9e3acdd33553` (5/5 workflows passed) | None |
| B02-T05 | Post-merge foundation verification | Yes | Yes | Yes | PR `#831` post-merge CI `46729394627`, `46729394361`, `46729394692`, `46729394433`, `46729394575` | None |
| B02-T06..T09 | Workstream A: `TrustedProfileExecutionContracts`, `PostgresTrustedProfileTransactionExecutor`, `HobbiesC04ProfileCompletionAuthority`, `AccountBackedHobbiesProfileAccessReader`, `CurrentLearningOwnerBoundary`, manifests & PG tests | Yes | Yes | Yes | PR `#832` merged to `f15ae674135ed610055be9ea8b67ca4eab7697f3`; 8/8 PR checks + 5/5 post-merge `Develop` CI (`46739692129`, `46739692199`, `46739692100`, `46739692064`, `46739691970`); M2 `143/143`, M5 `246/246`, Gallery+Map passed | None |
| B02-T10..T15 | Workstream B: DB privilege revocations, RLS hardening & restricted-role PG tests across Gallery, Map/FlightPoints, Accounts, Economy/Entitlements + manifests | Yes | Pending | Pending | PR `#833` (in recovery); prior run `84c1161`: `gallery-postgres`/`map-postgres`/`build-and-test`/`offline`/`secrets` passed; recovered `20261202010200_HardenAccountsPrivilegesAndRls.cs` + `WorkstreamBRestrictedRolePostgresTests.cs`; local `43/43` ArchitectureTests + Release build (`0` errors) + `M2=143, offlineOnly=852, M5=59` | Awaiting hosted `8/8` CI (`M2 143/143`, `M5 250/250`) and merge |
| B02-T16..T19 | Workstream C: Gallery runtime, Map runtime, Profile-photo integration, Secure API registration & OpenAPI validation | Pending | No | No | Subagent research complete | Queued immediately after PR `#833` merge |
| B02-T20 | Workstream D: Integrated acceptance, final synchronization, completion metrics & API readiness | Pending | No | No | Pending | Queued after Workstream C merge |

## Workstream Risk Register & Prevention Checks

- **Workstream B (Accounts & Economy PostgreSQL):**
  - *Risk:* Adding permissive policies to `account_policy_records`, `account_starter_memberships`, `private_module_profiles`, or referencing ungranted tables in `private_profile_photos` RLS breaks `0`-policy contracts and throws `42501`.
  - *Prevention:* Preserve `0` added migration policies on those 6 restricted tables; bind `account_profile_locations` & `profile_additional_photos` to `andril.account` + `andril.module` + verified `andril.subject`; bind `account_language_preferences` & `account_privacy_settings` to `andril.account` + verified `andril.subject`. Execute negative tests outside committed transactions to avoid `25P02`.
- **Workstream C (API Runtime, Photos, OpenAPI):**
  - *Risk:* Removing `[NonController]` breaks `HobbiesGalleryControllerTests`/`HobbiesMapControllerTests`; unscoped registration activates insecure `HobbiesMapController` (`X-Profile-Id`/`sub`-as-`ProfileId`/fabricated `10.0`); referencing `SixLabors.ImageSharp` without license breaks offline CI.
  - *Prevention:* Keep explicit opt-in verified Minimal API extensions (`AddVerifiedHobbiesGallery`/`MapVerifiedHobbiesGallery`, `AddVerifiedHobbiesMap`/`MapVerifiedHobbiesMap`), gate `Andril.ProfilePhotoProcessor` on `'$(SixLaborsLicenseFile)' != '' or '$(SixLaborsLicenseKey)' != ''`, and verify OpenAPI specs fail-closed/parity checks.
