# ANDRIL Backend Deployment & Governance Readiness (`B03-T05`)

Repository: `Thulaanchan/Andril-Backend` | Target trunk: `Develop`

---

## 1. Runtime Probes & Health Checks

| Endpoint | Purpose | Auth | Status Behavior |
| --- | --- | --- | --- |
| `GET /health` | Process liveness probe | Anonymous | Always `200 OK` `{ "status": "ok" }` when host is responsive |
| `GET /health/ready` | Production dependency & configuration readiness | Anonymous | `200 OK` `{ "status": "ready", ... }` only when `ConnectionStrings:AndrilAccounts` connects to PostgreSQL (`SELECT 1`) and `SupabaseAuth` (`ProjectUrl`, `SigningAlgorithm`) is configured; otherwise `503 Service Unavailable` with fail-closed component state (no secrets or connection strings emitted) |

---

## 2. Fail-Closed Production Configuration Matrix

All feature runtimes default to disabled unless explicitly opted in and backed by restricted PostgreSQL runtime roles:

1. **Identity & Accounts:** `ConnectionStrings:AndrilAccounts`, `SupabaseAuth:ProjectUrl`, `SupabaseAuth:SigningAlgorithm`, `SupabaseAuth:Audience`, and `AccountSessions` / `AccountLifecycle` / `AccountPrivacyAndLocations` opt-in flags.
2. **Financial & Premium (`Economy:Runtime:Enabled`):** Restricted `AndrilAccounts` / finance role, real `IWalletAccountResolver` + `LiveFinancialAuthority`. Live PSP verification stays fail closed (`503 psp_provider_contract`) until Stripe / Apple StoreKit 2 / Google Play credentials and adapters are registered.
3. **Private Storage (`ProfilePhotos`, `AdditionalProfilePhotos`, `Gallery`, `MapPrivateMedia`):** Fails closed without licensed SixLabors (`ANDRIL_PROFILE_PHOTO_PROCESSOR`) and valid `https://<project>.supabase.co` + `sb_secret_` bucket credentials.
4. **Learning, Hobbies, Social, Shared Groups, Communication:** Require module-specific `EnablePersistence` / `Enabled` flags and dedicated least-privilege `RuntimeRole`s.

---

## 3. External Repository Governance Rollout (`B02-T02` — Manual Admin Action Only)

Automated PRs never mutate GitHub repository settings. Repository administrators should configure a GitHub Ruleset on `Develop` enforcing:

- **Restrict deletions & block force pushes:** Enabled on `refs/heads/Develop`.
- **Require a pull request before merging:** Enabled (minimum 1 approving review, dismiss stale approvals when new commits are pushed).
- **Require conversation resolution before merging:** Enabled.
- **Require status checks to pass before merging (strict up-to-date branch required):**
  1. `report` (`ANDRIL Member-02 QA`)
  2. `postgres` (`ANDRIL Member-02 QA` — `143/143`)
  3. `offline` (`ANDRIL Member-02 QA`)
  4. `secrets` (`ANDRIL Member-02 QA`)
  5. `build-and-test` (`ANDRIL Backend CI`)
  6. `gallery-postgres` (`ANDRIL Member-03 Gallery QA` — `89/89`)
  7. `map-postgres` (`ANDRIL Member-03 Map QA`)
  8. `social-questionnaire-postgres` (`ANDRIL Member-05 Social PostgreSQL`)
