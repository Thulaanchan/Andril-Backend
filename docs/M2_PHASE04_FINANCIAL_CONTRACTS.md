# Phase 4 API inventory and UI mapping

Evidence date: 29 November 2026 (Asia/Colombo). Business decision date: 28 November 2026. Decision AND-M2-PHASE04-FINAL-REVISED-PRODUCT-DECISIONS-20261128 is M2 selection, not invented cross-owner approval. Candidate APIs and journals require explicit approved composition; shared startup remains inactive.

All paths below are under /api/v1/economy. These are implemented candidate routes in MapPhase04Finance, not default active routes. AddPhase04Finance requires explicit authority/catalogue/provider factories; billing and renewal evidence are optional registrations and unavailable operations deny. Existing WalletController/VirtualGiftsController retain NonController. No duplicate active controller, payment webhook success factory, arbitrary credit/debit/refund or admin route.

Every route requires authentication. The wrapper requires a confirmed current subject, resolves the internal account through the existing IWalletAccountResolver, and rechecks the caller before returning. DTOs reject unmapped fields, including injected account/wallet IDs. Every response uses no-store. No client price, coin quantity, state, benefit or provider success claim is trusted.

| Requirement | HTTP | Group-relative route | Request | Response | Preconditions / flow / boundary |
|---|---|---|---|---|---|
| R25 | GET | /wallet | none | FinancialBalance(coins) | Owned account; fresh financial authority; no write |
| R25 | GET | /wallet/history | limit,offset | CoinTransactionReceipt[] with category reason and no reference | Owned account; main financial history; max100; stable pagination |
| R25/R28 | POST | /modules/{module}/transfers | recipientProfile,requestKey,amount; product absent | id,module,kind,coins,acceptedAt | Explicit module transfer authority; positive amount; zero fee |
| R28 | POST | /modules/{module}/gifts | recipientProfile,requestKey,product; amount0 | id,module,kind,coins,acceptedAt,deliveryState | Server-approved gift/price; transaction-bound recipient relationship authority and current limits; delivery remains pending until a trusted adapter records success |
| R25/R28 | GET | /modules/{module}/transactions | limit,offset | ModuleFinancialHistory[] | Only that module; same-module profile references; no account IDs |
| R27 | POST | /purchases | requestKey,product,optional upgradeQuote | PurchaseReceipt | Server catalogue and adapter; frozen commercial terms; Pending durable order |
| R27 | GET | /purchases | filter=all|premium|coins,limit,offset | PurchaseReceipt[] | Owned verified history only; pending statuses via single order |
| R27 | GET | /purchases/{id} | none | PurchaseReceipt | Exact account ownership; no arbitrary lookup |
| R27 | POST | /purchases/{id}/verify | evidence | PurchaseReceipt | Trusted adapter authentication; exact caller/purchase/value binding; does not fulfill |
| R27/R26 | POST | /purchases/{id}/recover | none | PurchaseReceipt | Durable successful verification; idempotent wallet/coverage fulfillment |
| R26 | GET | /premium | none | PremiumCoverage[] | Current nonrevoked unexpired coverage; no benefit or activation grant |
| R26 | POST | /premium/upgrade-quotes | fullPlan | ApprovedUpgradeQuote or null for recorded excess-credit review | Approved billing contract, current individual coverage; source revalidation |
| R26 | POST | /premium/{purchase}/cancel-renewal | none | renewalCancelled=true | Actual supported provider cancellation evidence; paid coverage retained |

Transactions and dependencies: wallet/settlement reads and writes hold financial authority and wallet scopes through release/commit; settlement also binds current private identities/relationship fences; purchase events commit separately from recoverable fulfillment. Tables are existing wallet/ledger/gift plus six SQL-owned journals listed in the migration report. UUID request keys, account/operation scope, immutable intent and provider IDs determine idempotency. Opposite wallet locks use deterministic ordering. External provider cancellation/notification is not automatically atomic with this boundary.

Common outcomes:200 accepted/read/exact replay;400 malformed/unknown-body fields/invalid argument;401 missing or unconfirmed identity;403 denied ownership/authority/value binding/unsupported request;409 incompatible key, overlapping purchase/coverage, consumed quote or insufficient coins;503 missing explicit contract/store availability. Gift settlement requires `IPhase04GiftRecipientAuthorization`; its absence denies gift mutation with 503. A successful coin settlement and one pending delivery outbox row commit atomically; retries return that row's state and cannot enqueue a second debit. Historical gift rows are marked `reconciliation_required` because delivery evidence is unavailable. No provider delivery is claimed by the financial transaction. Framework routing/binding may return404/400 before handler. Safe generic ProblemDetails omit internal SQL, tokens, provider evidence and account mappings. No success is returned before a durable financial commit. Pending verification and reconciliation-required are explicit purchase states rather than grants.

## Actual inspected screen mapping (A/B/C)

| Asset | A: UI/response mapping | B: functional rules | C: nonfunctional/error states |
|---|---|---|---|
| SET-05_Premium.png | Membership coverage → GET/premium; six exact reference cards; continue → owned purchase/verify/recover; upgrade requires server quote | Multiple individuals allowed; Full prevents overlapping individuals; unknown benefits remain inactive; no Dating auto-enable | Load/empty/free, confirm, pending, success only after verified fulfillment, denied, conflict, provider cancellation/error and reconciliation must be distinct. No client arithmetic for credit or fixed-day month assumption. |
| SET-06_Payment_History.png | All/Premium/Coins filters → GET/purchases; verified receipt statuses; empty result is200[] | Owned verified purchases; pending order lookup separate; no duplicated restore or fake refund success | Pagination, loading, empty, denied, conflict and unavailable states; do not turn failed fetch into empty history. Safe receipts only, no payment evidence/private IDs. |
| SET-07_Coin_Wallet.png | Verified balance → GET/wallet; history → GET/wallet/history; approved packages → server catalogue bound purchase | Approved transfers conserve coins across wallets; sent virtual gifts debit sender coins without automatically crediting transferable coins to recipients. Coin package prices shown pending approval in asset. Referral reward placeholder is not a new bonus or Phase5 implementation; XP/FP remain separate. | Balance refresh after durable settlement; pending payment never inflates balance; insufficient funds/conflict/denial/unknown commit/error distinct. No local optimistic financial success. |

Gifts and transfers require reviewed module-specific UI contracts beyond these Shared Core reference screens. No uninspected gift/transfer screen or original approved screen ID was invented. Flutter/images unchanged. UI cancellation cannot reverse a settled transaction; provider renewal cancellation is a distinct operation.

Acceptance: signed JWT HTTP test checks401, confirmed account mapping, no-store balance body, strict injected-ID400, replay-safe settled response with no main-account IDs, block denial and cross-account payment binding. Shared startup draft-route isolation remains a security regression. Runtime route activation/rate limiting/OpenAPI/shared owner sign-off remain specific gates.

# Phase 4 database migration report

Evidence date: 29 November 2026 (Asia/Colombo). Business decision date: 28 November 2026. Decision AND-M2-PHASE04-FINAL-REVISED-PRODUCT-DECISIONS-20261128 is M2 selection, not invented cross-owner approval. Candidate APIs and journals require explicit approved composition; shared startup remains inactive.

Forward migration:20261129010000_Phase04FinancialJournals, EconomyDbContext, existing andril_economy.__EFMigrationsHistory_Economy. Accounts migrations must exist first. Published InitialEconomy and canonical entitlement installer/authority are unchanged. The EF target Designer/current snapshot are advanced for wallet ownership DeleteBehavior.Restrict; six explicitly SQL-owned journals use parameterized commands inside the same existing EconomyDbContext transaction and are intentionally not EF entities. No second DbContext, ledger or backend stack.

| Table | Main constraints / purpose |
|---|---|
| coin_settlements | Sender/recipient Accounts RESTRICT FKs, module/kind checks, positive coins, no same-account settlement, account+kind+request-key uniqueness, private profile references, immutable intent/record, durable pending notification |
| purchase_orders | Account RESTRICT FK, account/key and provider/transaction uniqueness, exact commercial snapshot, distinct verification/fulfillment states, verified dates and optional upgrade quote FK |
| payment_events | Provider/event primary key, purchase RESTRICT FK, immutable intent/outcome/transaction/time |
| premium_coverages | Purchase primary/FK and account RESTRICT FK, exact module/Full coverage, effective/expiry check, renewal cancellation/revocation flags |
| financial_reconciliation | Account RESTRICT FK, account/reference/reason uniqueness, immutable attributable case/time |
| premium_upgrade_quotes | Account RESTRICT FK, quote identity, nonnegative credit, calculation/expiry check, billing/source intent, source purchase UUID array, unique consumption |

FORCE RLS and transaction-local finance_accounts scope protect all new journals; no default runtime grants or superuser/bypass capability. Existing wallet account FK advances from Cascade to Restrict. Ledger, gift, settlement, provider-event and reconciliation triggers reject history UPDATE/DELETE. Unknown or hidden wallet reads and non-one updates deny. Trusted identity/relationship fences and actual restricted-role grants still require source-owner activation review; a GUC alone is not authentication.

Profile references/source-purchase arrays are validated through the explicit authority/billing source contract and owned coverage queries; the new migration does not invent or rewrite another module's profile schema. Canonical premium_entitlements remains external to Economy EF migrations; no automatic legacy Active/plan conversion or new global premium grant.

Downgrade transactionally refuses any retained settlement, purchase, quote/reconciliation, existing ledger/gift history or nonzero balance before dropping the new journals/protections. Its temporary owner NO FORCE inspection rolls back on refusal; test proves FORCE remains. Empty forward/down preserves canonical entitlement authority under existing mandatory regression. No published migration rewritten or persistent/hosted database touched. Only disposable QA databases received this migration. Production rollout, runtime grants and contract activation are not performed.

# Exact Phase 4 and carried-forward dependencies

Evidence date: 29 November 2026 (Asia/Colombo). Business decision date: 28 November 2026. Decision AND-M2-PHASE04-FINAL-REVISED-PRODUCT-DECISIONS-20261128 is M2 selection, not invented cross-owner approval. Candidate APIs and journals require explicit approved composition; shared startup remains inactive.

| Existing requirement | Specific missing authority/integration | Owner / next action |
|---|---|---|
| R25/R28 Learning | Accepted-connection settlement authorization with current private profile/lifecycle/privacy/block fences; explicit transfer approval and existing limits | M1/M2: approve and bind source-specific adapter; association alone is not permission |
| R25/R28 Hobbies | Equivalent accepted Hobbies connection/fence; explicit transfer approval and limits | M3/M2: approve and bind; keep Flight Points ledger separate |
| R25/R28 Dating | Existing ISocialMatchRepository is read-only and explicitly not eligibility/financial authorization; need mutual match, opt-in18+, lifecycle/block/moderation fence and explicit transfer contract | M5/M2: approve coordinated settlement authority |
| R25 catalogue | Actual approved coin package IDs/quantities/prices/currency/availability/purchase rules not recovered | Commercial owner/M2: provide versioned approved catalogue; fixture100cents/100coins is not approval |
| R28 catalogue/limits | Legacy hardcoded gift rows exist but no recovered attributable catalogue/limit approval establishes activation | M2/M5/module owners: verify actual approved products/limits; do not infer from source constants |
| R26 credit | Authoritative unused-paid-time formula, calculation timestamp, rounding, eligible amounts, tax and provider-adjusted payment | Billing/M5/M2: supply approved formula and durable evidence contract; no invented proration |
| R26 transition/renewal | Supported idempotent provider stop-renewal, quote and partial-failure reconciliation; automatic renewal and scheduling | Provider/billing owners: approve actual evidence/transition adapter before activation |
| R26 benefits/canonical source | Per-module approved benefits and safe publication from per-purchase coverage into existing canonical entitlement consumers | M1/M3/M5/M2: reconcile current canonical Groups reader and source-fence protocol; never grant cross-module benefits blindly |
| R27 sandbox/production | Actual signed external sandbox adapter unavailable; production provider selection deferred | M2/provider/security owner: select/approve and verify exact event ownership/value/environment/authenticity; test-only success must stay out of runtime |
| R27 refunds | Approved unspent/spent-origin, partial allocation, Premium revocation and disposal/recipient recovery treatment | Policy/billing/M6: provide attributable policy; reconciliation is implemented, automatic clawback/negative debt not |
| R25/R28 notifications | M4 INotificationRepository exists but is unauthenticated persistence, not the durable authorized finance-event handoff | M4/M2: approve module-scoped event/delivery/replay contract and verify retries; pending record is not delivered |
| R29 administration | Actual approved financial adjustment permission identifiers, validation, audit and suspicious-review interface/thresholds | M6: supply real contract; no arbitrary admin endpoint, penalty or hold invented |
| Phase3A lifecycle | Production owner routes, current standing source, suspension/release/assisted deletion/owner verification, downstream fences and legacy Restricted migration | M2/M6/consumers: preserve and resolve exact earlier register; spending directly affected remains gated |
| Phase3A retention | Approved financial/security/personal/backup erasure and holds unavailable | Policy owners: resolve before irreversible purge; no purge or retention period invented |
| Governance | Historical QA-B01 (#651/#652) and #656 submitted-review gap | Required reviewer/M5/M6: reconcile attributable evidence; a merge is not approval |
| Historical records | Four standing/environment originals, original15 business records and approved12-screen mapping remain unrecovered | Record/source owners: recover originals; FIX03/current M2 scope used without invented full authority |

Dependencies are grouped once under actual R25–R29 and carried-forward IDs; no invented approval or duplicate dependency number. FP-B01/FP-B02 original handoffs remain missing; existing FlightPointsLedgerRepository and unregistered Map eligibility reader retained, no reward behavior implemented. No cross-owner business implementation, Flutter, scanner disposition or workflow is changed.

Targeted Learning reconciliation: LearningConnection and approved AND-M1-B5-P13-LEARNING-PEER-AUTHORITY exist, including current private ownership, peer-purpose lifecycle reads and M5 blocking fences. Those approved purposes/grants are not an explicit gift/transfer settlement contract and cannot be borrowed to authorize financial work. No duplicate connection model was created or M1 writer modified. The finance adapter must reconcile that existing source and exact permitted financial purpose. Existing approved Group benefits (Free5/50, Premium unlimited/100 under M5 unified decision) remain on the existing canonical reader; the new purchase coverage does not silently publish a global entitlement from one individual module.
