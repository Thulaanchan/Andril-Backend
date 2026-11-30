# M2 Phase5 API acceptance inventory

Baseline:77ea4762ef6e63295753ae8a75a51d610757de9b, after safe synchronization and verified PR669 merge19ee768f5ddc60c4122c7267b03d9030bdb89a6d. M5 formal approval names candidate0ea830f2633536ba20afcf7397076690cdf4403a (submitted shortly after merge; exact timing retained in evidence).

## Count definition and runtime truth

Unique HTTP method + canonical parameterized path, ignoring route constraints and not multiplying by module values. Scope:M2 Common controllers except M4 Notifications, Economy controllers, explicit M2 lifecycle/financial mapping. Other-owner routes, health/OpenAPI infrastructure and C# service methods are excluded.

**55 unique implemented source operation keys**:14 active functional default operations +4 default-mapped readiness-gated photo operations +18 explicit opt-in operations +17 dormant contract-gated operations +2 rejected legacy transports. Thus18 operations are actually mapped in shared startup.55 is not a claim of55 usable public endpoints.

Controller source has39 declarations (18 default+21 dormant), explicit extensions18;2 wallet GET aliases overlap.39+18-2=55. The2 rejected transports remain NonController and are replaced by module-authorized routes; no unsafe legacy route is activated or removed from history. Runtime/OpenAPI comparison executes default and controlled opt-in hosts separately.

Sandbox-only shipping endpoints:0. Five purchase HTTP operations are exercised in controlled signed-HTTP tests with a synthetic payment adapter; these are annotations on the18 opt-ins, not extra endpoints. No genuine sandbox-provider or production-provider acceptance is claimed. Twelve selected internal boundary contracts are listed separately in the evidence inventory (not a count of every C# method/repository interface). One intended approved photo-removal HTTP binding remains missing pending exact route/activation acceptance; its internal implementation already exists. Unspecified administrative/catalogue/notification interfaces are dependencies, not invented missing route names.

## Implemented method/path inventory

| Requirement | Method/path | Category | Source |
|---|---|---|---|
| R30 | `DELETE /api/v1/account/profiles/{module}/location` | DORMANT — CONTRACT-GATED | ProfileLocationController.ClearProfileLocation |
| R30 | `DELETE /api/v1/account/profiles/{module}/photos/additional/{slotIndex}` | DORMANT — CONTRACT-GATED | AdditionalProfilePhotosController.DeleteSlot |
| R30 | `GET /api/v1/account/eligibility` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountEligibilityController.Get |
| R30 | `GET /api/v1/account/lifecycle` | OPT-IN — ACTIVATION GATED | AccountOwnerLifecycleApi |
| R30 | `GET /api/v1/account/locations` | DORMANT — CONTRACT-GATED | ProfileLocationController.GetApprovedLocations |
| R30 | `GET /api/v1/account/me` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountController.GetMe |
| R30 | `GET /api/v1/account/policies/status` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountPolicyController.Get |
| R30 | `GET /api/v1/account/preferences/language` | ACTIVE — IMPLEMENTED AND VERIFIED | LanguagePreferenceController.Get |
| R30 | `GET /api/v1/account/privacy` | DORMANT — CONTRACT-GATED | PrivacySettingsController.Get |
| R30 | `GET /api/v1/account/profiles/{module}` | ACTIVE — IMPLEMENTED AND VERIFIED | PrivateProfilesController.Get |
| R30 | `GET /api/v1/account/profiles/{module}/display-name/availability` | DORMANT — CONTRACT-GATED | DisplayNameAvailabilityController.CheckAvailability |
| R30 | `GET /api/v1/account/profiles/{module}/location` | DORMANT — CONTRACT-GATED | ProfileLocationController.GetProfileLocation |
| R30 | `GET /api/v1/account/profiles/{module}/photos/additional` | DORMANT — CONTRACT-GATED | AdditionalProfilePhotosController.GetSlots |
| R30 | `GET /api/v1/account/profiles/{module}/photos/additional/{slotIndex}` | DORMANT — CONTRACT-GATED | AdditionalProfilePhotosController.GetSlot |
| R30 | `GET /api/v1/account/profiles/{module}/photos/additional/{slotIndex}/content` | DORMANT — CONTRACT-GATED | AdditionalProfilePhotosController.GetSlotContent |
| R30 | `GET /api/v1/account/profiles/{module}/photos/current` | MAPPED — READINESS GATED | ProfilePhotosController.Current |
| R30 | `GET /api/v1/account/profiles/{module}/photos/{uploadId}` | MAPPED — READINESS GATED | ProfilePhotosController.Get |
| R30 | `GET /api/v1/account/profiles/{module}/photos/{uploadId}/content` | MAPPED — READINESS GATED | ProfilePhotosController.Content |
| R30 | `GET /api/v1/account/profiles/{module}/setup-status` | DORMANT — CONTRACT-GATED | PrivateProfilesController.GetSetupStatus |
| R30 | `GET /api/v1/account/starter-module` | ACTIVE — IMPLEMENTED AND VERIFIED | StarterModuleController.Get |
| R30 | `GET /api/v1/account/welcome/{module}` | DORMANT — CONTRACT-GATED | ModuleWelcomeController.GetStatus |
| R31 | `GET /api/v1/economy/gifts/catalog` | DORMANT — CONTRACT-GATED | VirtualGiftsController.GetCatalog |
| R31 | `GET /api/v1/economy/modules/{module}/transactions` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `GET /api/v1/economy/premium` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `GET /api/v1/economy/premium/catalogue` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `GET /api/v1/economy/purchases` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `GET /api/v1/economy/purchases/{id}` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `GET /api/v1/economy/wallet` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi (dormant legacy controller alias deduplicated) |
| R31 | `GET /api/v1/economy/wallet/history` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi (dormant legacy controller alias deduplicated) |
| R30 | `GET /api/v1/onboarding/status` | ACTIVE — IMPLEMENTED AND VERIFIED | OnboardingController.Get |
| R30 | `PATCH /api/v1/account/preferences/language` | ACTIVE — IMPLEMENTED AND VERIFIED | LanguagePreferenceController.Patch |
| R30 | `POST /api/v1/account/initialize` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountController.Initialize |
| R30 | `POST /api/v1/account/lifecycle/deactivate` | OPT-IN — ACTIVATION GATED | AccountOwnerLifecycleApi |
| R30 | `POST /api/v1/account/lifecycle/delete` | OPT-IN — ACTIVATION GATED | AccountOwnerLifecycleApi |
| R30 | `POST /api/v1/account/lifecycle/reactivate` | OPT-IN — ACTIVATION GATED | AccountOwnerLifecycleApi |
| R30 | `POST /api/v1/account/policies/acknowledgments` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountPolicyController.Post |
| R30 | `POST /api/v1/account/profiles/{module}` | ACTIVE — IMPLEMENTED AND VERIFIED | PrivateProfilesController.Post |
| R30 | `POST /api/v1/account/profiles/{module}/photos/additional/{slotIndex}` | DORMANT — CONTRACT-GATED | AdditionalProfilePhotosController.UploadToSlot |
| R30 | `POST /api/v1/account/profiles/{module}/photos/{requestId}` | MAPPED — READINESS GATED | ProfilePhotosController.Post |
| R30 | `POST /api/v1/account/profiles/{module}/submit` | DORMANT — CONTRACT-GATED | PrivateProfilesController.Submit |
| R30 | `POST /api/v1/account/starter-module` | ACTIVE — IMPLEMENTED AND VERIFIED | StarterModuleController.Post |
| R30 | `POST /api/v1/account/welcome/{module}/get-started` | DORMANT — CONTRACT-GATED | ModuleWelcomeController.GetStarted |
| R31 | `POST /api/v1/economy/gifts/send` | REJECTED LEGACY TRANSPORT — RETAINED DORMANT | VirtualGiftsController.SendGift |
| R31 | `POST /api/v1/economy/modules/{module}/gifts` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/modules/{module}/transfers` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/premium/upgrade-quotes` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/premium/{purchase}/cancel-renewal` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/purchases` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/purchases/{id}/recover` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/purchases/{id}/verify` | OPT-IN — ACTIVATION GATED | Phase04FinancialApi |
| R31 | `POST /api/v1/economy/wallet/transfer` | REJECTED LEGACY TRANSPORT — RETAINED DORMANT | WalletController.Transfer |
| R30 | `PUT /api/v1/account/eligibility` | ACTIVE — IMPLEMENTED AND VERIFIED | AccountEligibilityController.Submit |
| R30 | `PUT /api/v1/account/privacy` | DORMANT — CONTRACT-GATED | PrivacySettingsController.Put |
| R30 | `PUT /api/v1/account/profiles/{module}` | ACTIVE — IMPLEMENTED AND VERIFIED | PrivateProfilesController.Put |
| R30 | `PUT /api/v1/account/profiles/{module}/location` | DORMANT — CONTRACT-GATED | ProfileLocationController.SetProfileLocation |

## Independent corrections

- Lifecycle and finance opt-in mappings now declare typed200 JSON responses and safe400/401/403/409/503 ProblemDetails in generated OpenAPI. Named lifecycle/settlement/renewal projections preserve existing JSON shape. Shared bearer metadata is reused by controlled tests and Program; default readiness descriptions remain accurate.
- New explicit opt-in GET `/api/v1/economy/premium/catalogue` returns the existing six M2 reference plans under current financial authority. Prices remain module149 US cents; Full299/799/1499 for1/3/6 calendar months. This is not provider offer verification, a benefit grant or a proration formula.
- Financial requests recheck cancellation/current caller/confirmation after account resolution and before response release; database exceptions become safe503. This does not undo a durable commit after later cancellation or replace transaction-held settlement authority.
- No default route, provider, billing rule, benefit, financial amount, grant, schema, migration, notification service or frontend source is activated/changed.
- Existing photo upload and private content operations now describe raw `application/octet-stream` input and `image/jpeg` binary output. Their processor readiness gate is unchanged. Direct internal test calls replace reflection selectors in the held local correction; native finding-specific historical acceptance remains a separate security requirement.

## Frontend consumption and gates

Use generated OpenAPI from the same activated environment, not dormant controller attributes. Actual frontend client allowlists account me/initialize/onboarding plus module-owned operations; some local language and eligibility repositories remain local/unconfigured. Backend contract verification is not proof of their live wiring. Existing12 SET reference screens remain identifiable; removed remote-session and Restricted lifecycle controls are rejected integration scope, not new screens. No Flutter files changed.

Account lifecycle states are Active/Suspended/Deactivated/Deleted. Existing legacy restriction enforcement remains until safe migration; user-facing remote sessions stay rejected. M6 authority/assisted deletion/owner verification, retention/purge, relationship transfer permissions/catalogues/limits, upgrade billing/renewal, Premium benefits/canonical publication, payment provider/refunds and M4 durable notification contracts remain gated. FP-B01/FP-B02 interfaces are still unregistered; no M3 reward engine changes. QA-B01 and PR656 review gap stay independent of CI/merge. The recovered earlier12-screen/deferred reports are reused; unavailable other-profile evidence/standing originals are not fabricated.

## Verification

M2ApiInventoryAcceptanceTests compares reflection/source with actual EndpointDataSource and generated OpenAPI, confirms no default lifecycle/finance/privacy/additional activation, and checks all18 explicit opt-ins have authorization, typed200 and safe error schemas. Financial caller-change/confirmation-loss/store-error HTTP tests run without a registered store to prove denial before store resolution. One added mandatory signed-HTTP PostgreSQL method verifies reference catalogue, purchase recovery replay, scoped gift history and conservation using synthetic authority/provider evidence. Preserve all130 prior required methods plus the new method; skip counts are not passes. Actual final CI/review/PR evidence is retained outside Git in Phase05-Evidence-20261129; production/consumer end-to-end readiness remains separate.
