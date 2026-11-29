# DEC-M1-CAT-01 — Versioned Learning catalogue integration

The user supplied approved authority `AND-M5-M1-CATALOGUE-AUTH-20261129` in B6-P14.
This records that supplied approval; it does not assert a separate repository document or
responsible-owner review that has not occurred. No routine M5 reapproval is required.

Learning owns a complete versioned PostgreSQL catalogue in `andril_learning`, with separate
`__EFMigrationsHistory_LearningCatalogue`. UUID skill/category identities survive renaming;
publication UUIDs are opaque revisions, not permission credentials. Old publications and
historical preferences are preserved. No production skills, taxonomy, count or size is seeded.
The initial Product review packet is `docs/learning/catalogue-product-review.json`.

Publication is an atomic serializable append and compare-and-swap of a single current head.
Unique operation/revision keys and a fixed catalogue resource lock prevent concurrent duplicate
publication. Unknown commits are not replayed. Administrator publication is a backend-only
contract: M6 must supply current, Product-publication-bound curation authority held through
commit/revocation and separately reviewed database privileges. No curation endpoint, permissive
authority or ordinary-runtime write grant is registered.

Catalogue and Home reads use the existing authoritative M2 Learning owner serializable callback.
The fixed `lock_current_catalogue()` function locks only the current catalogue head after the
account/membership/profile resource boundary. It grants no UPDATE permission to readers. A
changed post-snapshot head produces a serialization failure; a later publisher waits for read
release. Its owner is verified non-superuser/non-bypass along with the existing resource helpers.
All four new tables use FORCE RLS; ordinary roles receive SELECT and narrow function execution
only. No foreign-owner table grants, startup migration, grant or activation occurs.

The opt-in catalogue API exposes only active approved skills, category IDs/labels and revision.
The existing `ILearningSkillCatalogueReader` receives complete current eligibility facts, so
existing Setup selection validation retains its approved overlap/lifecycle rules. Goal validation
continues using the existing domain. Catalogue reads neither initialize nor rewrite preferences.

Home uses the actual persisted preference revision, all scoped selections and goals in the same
M2 transaction as the current catalogue. The existing completion rule requires at least one
approved active Learning selection and a valid goal; teaching-only or retired skills do not count.
No completed flag, feed, ranking or XP is fabricated. Empty unpublished authority returns 503;
incomplete setup denies admission. Preferences remain intact on retirement or lifecycle denial.

Production Setup mutations now have a separate M2-backed repository; the isolated repository
is not relabelled. Existing revision/goal/selection preparation runs under the real M2 callback,
profile revision lock and catalogue fence. Stable operation receipts are committed atomically;
stale storage/catalogue revisions and duplicate operations conflict without partial persistence.
No-op goal edits preserve the revision. An unknown commit is reported without replay; the
receipt remains backend evidence for operator reconciliation, not a retry credential. No
automatic reconciliation or mutation replay is introduced. Existing HTTP handlers, strict DTOs,
Idempotency-Key and status conventions are reused behind a separate default-off Setup switch.
The new Learning migration forces RLS on receipts using the existing trusted-owner provisioning
pattern; M2 must review its order before the separate catalogue migration. Publisher data and
M6 curation authority remain required to populate the catalogue. Live AI, retention and XP
earning holds are unchanged.

The public backend preflight result's existing factories are now callable by Persistence
implementations of its public interface. All evidence properties remain JsonIgnore and are
not client DTOs or credentials; every repository independently revalidates under M2.

Versioned OpenAPI and deterministic generated Dart transport models accompany the catalogue
route. They establish client contracts, not Flutter injection/device acceptance or deployed
availability. M2/M6 migration/permission review is required before production activation.

The former architecture call-graph allowlist covered only earlier delivered contracts.
B6-P14 explicitly approves this additional production composition. Its allowlist is extended
only for the named catalogue, Setup and Home backend contracts. Default startup must still
register no Learning runtime; enabled composition must retain the actual M2 profile service,
no standalone Learning context options, no administrator publisher and no synthetic authority.
Both disabled/enabled routing and the additional architecture invariants are regression-tested.
