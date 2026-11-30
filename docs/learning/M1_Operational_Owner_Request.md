# M1 consolidated operational owner request — B6-P19

Existing DEC-M1-CAT-01, TC-01–TC-05, TD-01–TD-07 and cross-member implementation approvals
remain accepted. This requests concrete operational bindings and content, not renewed general
implementation permission. Do not enable held functionality from a configuration flag alone.

PR #730 was squash-merged as `1089d44fc527c2b4f4dac0aed952ddfce251c807`; both build-and-test
checks and Social PostgreSQL passed. The catalogue publication API and delivered Setup/Home
contracts remain default-off. No production publication, admin grant or live AI is enabled.

| Responsible owner | Exact deliverable needed | Existing integration seam / acceptance condition |
|---|---|---|
| Product, supported by M1/M5 | Identify or supply the actual proposed initial skills/categories, stable UUIDs, category membership, labels and approved lifecycle statuses. Approve the exact complete revision and publication reference. The existing review packet contains zero proposed entries; that is not an approved empty production catalogue. | `docs/learning/catalogue-product-review.json`; `LearningCataloguePublication`. No invented catalogue size, taxonomy or production content. |
| M6 | Exact Learning-scoped catalogue curation permission identifier; authoritative current grant source; required administrative MFA/session checks; and revocation coordination held through the publisher callback's commit. Bind the exact Product-approved complete payload, not only its claimed reference. | `IAdminPermissionReader.HasPermissionAsync(verifiedSubject, permission, "learning", ct)` for preflight; `ILearningCatalogueCurationAuthority.WithAuthorizedPublicationAsync(operationId, publication, action, ct)` for coordinated publication. Permission configuration is not a grant. |
| M2 with M6/release operator | Review the existing Learning receipt FORCE RLS migration, separate LearningCatalogue migration history, `lock_current_catalogue()` ownership/fencing, publisher-role privileges and SELECT-only reader grants. Supply target-environment migration order and restricted-role evidence before deployment. | No startup/hosted migration or broad foreign-owner grant. Catalogue publication and private preferences use existing M2 account/membership/resource coordination. |
| M5 with M2/M6 | Exact Learning Circle binding to the real M5 group resource: resource kind, binding lookup, and explicit read/create-goal/edit-goal/update-progress capability identifiers. Supply current lifecycle, visibility/blocking and membership evidence plus coordination with revocation through read release/commit. | `ILearningActivityAuthority.AuthorizeAsync(actor, Circle, action, resourceId, creation, ct)`. Active authorized membership may permit reads under approved rules; write capabilities must be explicit. No domain-ID or membership-only inference. |
| M2/M6 | Real AI processing-policy producer and approved current publication/version, authoritative revocation ingestion, distinction between notice acknowledgement and processing consent, plus approved admission configuration and atomic quota/budget reservation authority. No quota values or Premium entitlements are inferred. | `IAiPrivacyPolicyVersionSource`, `IAiPrivacyNoticeGate` and `IAiOperationRepository.AdmitAsync`. Learning-only owner/consent enforcement and 500-character Free/Premium parity remain mandatory. |
| Responsible transport owner with M2/M6 | Concrete provider claim-to-send/revocation ordering guarantee, acceptance/receipt semantics, cancellation behavior and ambiguous-send reconciliation evidence. | Existing dispatch journal/provider boundary and atomic conversation-result integration. No database locks across provider calls or automatic replay; live dispatch remains disabled. |

Previously recorded cleanup-worker grant/retention eligibility and XP earning-policy decisions
remain unchanged and disabled. They are not reopened or inferred by this request.

M1 can bind and test supplied authoritative contracts. Product content, administrator grants,
Circle capabilities and AI operational policy cannot be fabricated by adapter code. Existing
frontend DTOs and controlled acceptance can be used while production activation stays held.
