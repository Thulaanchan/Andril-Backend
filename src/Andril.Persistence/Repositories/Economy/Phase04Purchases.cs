using Andril.Economy.Premium;
using Andril.Economy.Wallet;

namespace Andril.Persistence.Repositories.Economy;

internal sealed partial class Phase04FinancialStore
{
    internal Task<PurchaseReceipt> CreatePurchaseAsync(Guid account, Guid key, string product,
        IApprovedFinancialCatalogue catalogue, IPhase04PaymentAdapter adapter, Guid? upgradeQuote = null, CancellationToken token = default)
    {
        if (account == Guid.Empty || key == Guid.Empty || string.IsNullOrWhiteSpace(adapter.Provider)) throw new FinancialContractException("purchase");
        var offer = catalogue.RequireProduct(product);
        if (offer.Id != product || offer.MinorUnits <= 0 || (offer.Currency.Length != 3 || offer.Currency.Any(c => c is < 'A' or > 'Z')) || string.IsNullOrWhiteSpace(offer.CatalogueVersion)
            || (offer.Coins > 0) == (offer.PremiumPlan is not null) || offer.Coins < 0) throw new FinancialContractException("catalogue");
        if (offer.PremiumPlan is not null)
        {
            var p = PremiumReferenceCatalogue.Find(offer.PremiumPlan);
            if (p.UsdMinorUnits != offer.MinorUnits || offer.Currency != "USD") throw new FinancialContractException("price");
        }
        return Run([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, true, sql.Connection, sql.Transaction, ct);
            var old = await sql.Read("SELECT id,account_id,product,verification,fulfillment,created_at,provider,upgrade_quote FROM andril_economy.purchase_orders WHERE account_id=@p0 AND request_key=@p1",
                r => (Receipt: ReadPurchase(r), Provider: r.GetString(6), Quote: r.IsDBNull(7) ? (Guid?)null : r.GetGuid(7)), ct, account, key);
            if (old.Count > 0) { if (old[0].Receipt.Product != product || old[0].Provider != adapter.Provider || old[0].Quote != upgradeQuote) throw new FinancialContractException("idempotency_conflict"); return old[0].Receipt; }
            var price = offer.MinorUnits;
            if (upgradeQuote is Guid quoteId)
            {
                var q = await GetQuote(quoteId, account, ct);
                if (q.FullPlan != offer.PremiumPlan || q.ExpiresAt <= clock.GetUtcNow()) throw new FinancialContractException("quote_expired");
                await RequireQuoteSources(q, ct);
                var pendingPremium = await sql.Scalar<long>("SELECT count(*) FROM andril_economy.purchase_orders WHERE account_id=@p0 AND premium_plan IS NOT NULL AND fulfillment='Pending' AND verification IN ('Pending','Successful')", ct, account);
                if (pendingPremium > 0) throw new FinancialContractException("purchase_overlap");
                price = checked(price - q.CreditMinorUnits);
                if (price <= 0) throw new FinancialContractException("provider_zero_payment_contract");
                var consumed = await sql.Scalar<Guid?>("SELECT consumed_by FROM andril_economy.premium_upgrade_quotes WHERE id=@p0", ct, quoteId);
                if (consumed.HasValue) throw new FinancialContractException("quote_consumed");
            }
            else if (offer.PremiumPlan is not null) { await RequireNoOverlap(account, PremiumReferenceCatalogue.Find(offer.PremiumPlan).Coverage, ct); }
            var id = Guid.NewGuid(); var now = clock.GetUtcNow();
            await sql.Execute("INSERT INTO andril_economy.purchase_orders(id,account_id,request_key,product,catalogue_version,provider,currency,minor_units,coins,premium_plan,verification,fulfillment,created_at,upgrade_quote) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,'Pending','Pending',@p10,@p11)", ct, id, account, key, product, offer.CatalogueVersion, adapter.Provider, offer.Currency, price, offer.Coins, offer.PremiumPlan, now, upgradeQuote);
            if (upgradeQuote.HasValue) await sql.Execute("UPDATE andril_economy.premium_upgrade_quotes SET consumed_by=@p0 WHERE id=@p1", ct, id, upgradeQuote.Value);
            return new PurchaseReceipt(id, account, product, "Pending", "Pending", now);
        }, token);
    }
    internal async Task<PurchaseReceipt> AcceptProviderEventAsync(string evidence, IPhase04PaymentAdapter adapter, CancellationToken token = default, Guid? expectedAccount = null, Guid? expectedPurchase = null)
    {
        var e = await adapter.VerifyAsync(evidence, token);
        if ((expectedAccount.HasValue && e.Account != expectedAccount.Value) || (expectedPurchase.HasValue && e.Purchase != expectedPurchase.Value)) throw new FinancialContractException("event_owner");
        if (e.Provider != adapter.Provider || string.IsNullOrWhiteSpace(e.EventId) || string.IsNullOrWhiteSpace(e.TransactionId)
            || e.Purchase == Guid.Empty || e.Account == Guid.Empty || !Enum.IsDefined(e.Outcome)) throw new FinancialContractException("unverified_event");
        return await Run([e.Account], async ct =>
        {
            // Established financial obligations are not discarded because spending is disabled.
            await authority.RequirePurchaseAsync(e.Account, false, sql.Connection, sql.Transaction, ct);
            var p = await LoadPurchase(e.Purchase, e.Account, ct);
            if (p.Product != e.Product || p.Provider != e.Provider || p.Currency != e.Currency || p.MinorUnits != e.MinorUnits
                || (p.ProviderTransaction is not null && p.ProviderTransaction != e.TransactionId)) throw new FinancialContractException("event_mismatch");
            if (p.PremiumPlan is not null && e.Outcome == PaymentOutcome.Successful && (e.EffectiveAt is null || e.ExpiresAt is null || e.ExpiresAt <= e.EffectiveAt)) throw new FinancialContractException("provider_dates");
            var hash = Intent(e);
            var prior = await sql.Read("SELECT purchase_id,intent FROM andril_economy.payment_events WHERE provider=@p0 AND event_id=@p1", r => (Purchase: r.GetGuid(0), Hash: r.GetString(1)), ct, e.Provider, e.EventId);
            if (prior.Count > 0) { if (prior[0].Purchase != e.Purchase || prior[0].Hash != hash) throw new FinancialContractException("event_replay_conflict"); return p.Receipt; }
            // Refund/chargeback is terminal here; prior pending/failure events cannot undo it.
            var current = p.Receipt.Verification; var next = current;
            if (current is not ("Refunded" or "Chargeback"))
            {
                if (e.Outcome is PaymentOutcome.Refunded or PaymentOutcome.Chargeback) next = e.Outcome.ToString();
                else if (current != "Successful" && e.Outcome != PaymentOutcome.Pending) next = e.Outcome.ToString();
            }
            await sql.Execute("INSERT INTO andril_economy.payment_events(provider,event_id,purchase_id,intent,outcome,provider_transaction,created_at) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6)", ct, e.Provider, e.EventId, e.Purchase, hash, e.Outcome.ToString(), e.TransactionId, clock.GetUtcNow());
            var fulfillment = p.Receipt.Fulfillment;
            if (next is "Refunded" or "Chargeback")
            {
                fulfillment = "ReconciliationRequired";
                await Reconcile(e.Account, e.Purchase, "verified_" + next.ToLowerInvariant(), ct);

                if (p.PremiumPlan is not null)
                {
                    var revokedAt = clock.GetUtcNow();
                    await sql.Execute(
                        "UPDATE andril_economy.premium_coverages SET renewal_cancelled=true,revoked=true WHERE purchase_id=@p0 AND account_id=@p1",
                        ct, e.Purchase, e.Account);

                    var entitlementsTable = await sql.Scalar<string?>(
                        "SELECT to_regclass('andril_economy.premium_entitlements')::text", ct);
                    if (!string.IsNullOrEmpty(entitlementsTable))
                    {
                        var remainingActive = await sql.Scalar<long>(
                            "SELECT count(*) FROM andril_economy.premium_coverages WHERE account_id=@p0 AND NOT revoked AND expires_at>@p1",
                            ct, e.Account, revokedAt);
                        if (remainingActive == 0)
                        {
                            await sql.Execute(
                                "UPDATE andril_economy.premium_entitlements SET tier=0,is_active=false,expires_at_utc=NULL,updated_at_utc=GREATEST(updated_at_utc,@p1) WHERE account_id=@p0",
                                ct, e.Account, revokedAt);
                        }
                    }
                }
                // No policy for coin clawback, recipient recovery or partial entitlement refund allocation
                // is invented. Preserve lineage and route the verified obligation for review.
            }
            await sql.Execute("UPDATE andril_economy.purchase_orders SET verification=@p0,fulfillment=@p1,provider_transaction=@p2,effective_at=COALESCE(effective_at,@p3),expires_at=COALESCE(expires_at,@p4) WHERE id=@p5", ct, next, fulfillment, e.TransactionId, e.Outcome == PaymentOutcome.Successful ? e.EffectiveAt : null, e.Outcome == PaymentOutcome.Successful ? e.ExpiresAt : null, e.Purchase);
            return p.Receipt with { Verification = next, Fulfillment = fulfillment };
        }, token);
    }
    internal Task<PurchaseReceipt> FulfillAsync(Guid account, Guid purchase, IApprovedUpgradeBilling? billing = null, CancellationToken token = default)
        => Run([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, false, sql.Connection, sql.Transaction, ct);
            var p = await LoadPurchase(purchase, account, ct);
            if (p.Receipt.Fulfillment == "Complete") return p.Receipt;
            if (p.Receipt.Verification != "Successful" || p.Receipt.Fulfillment != "Pending") throw new FinancialContractException("unverified_or_reconciliation");
            var now = clock.GetUtcNow();
            if (p.Coins > 0)
            {
                await new PostgresCoinWalletRepository(db).EnsureWallet(account, now, ct);
                var before = await sql.Balance(account, ct);
                var after = checked(before + p.Coins);
                await sql.WriteBalance(account, after, now, ct);
                await PostgresCoinWalletRepository.InsertLedger(sql, CoinTransactionRecord.Create(account, p.Coins, after, CoinTransactionType.PurchaseCredit, "Verified purchase", "p4_buy_" + purchase.ToString("N"), purchase.ToString("D"), now), ct);
            }
            else
            {
                var plan = PremiumReferenceCatalogue.Find(p.PremiumPlan!);
                if (p.EffectiveAt is null || p.ExpiresAt is null || p.ExpiresAt <= p.EffectiveAt) throw new FinancialContractException("provider_dates");
                if (p.UpgradeQuote.HasValue)
                {
                    if (p.EffectiveAt > now || p.ExpiresAt <= now) throw new FinancialContractException("upgrade_effective_dates");
                    if (billing is null) throw new FinancialContractException("billing_contract");
                    var quote = await GetQuote(p.UpgradeQuote.Value, account, ct);
                    await RequireQuoteSources(quote, ct);
                    var payment = new VerifiedPaymentEvent(p.Provider, "fulfillment", p.ProviderTransaction!, purchase, account, p.Product, p.Currency, p.MinorUnits, PaymentOutcome.Successful, p.EffectiveAt, p.ExpiresAt);
                    await billing.RequireTransitionAsync(quote, payment, ct);
                    // A provider call is not atomic with PostgreSQL. This contract must supply
                    // durable, idempotent provider evidence and support reconciliation on unknown outcomes.
                    foreach (var source in quote.ReplacedPurchases)
                        await sql.Execute("UPDATE andril_economy.premium_coverages SET renewal_cancelled=true,revoked=true WHERE purchase_id=@p0 AND account_id=@p1", ct, source, account);
                }
                else await RequireNoOverlap(account, plan.Coverage, ct, p.EffectiveAt, p.ExpiresAt);
                await sql.Execute("INSERT INTO andril_economy.premium_coverages(purchase_id,account_id,coverage,effective_at,expires_at) VALUES(@p0,@p1,@p2,@p3,@p4)", ct, purchase, account, plan.Coverage, p.EffectiveAt.Value, p.ExpiresAt.Value);
                var entitlementsTable = await sql.Scalar<string?>(
                    "SELECT to_regclass('andril_economy.premium_entitlements')::text", ct);
                if (!string.IsNullOrEmpty(entitlementsTable))
                {
                    var tier = plan.Coverage == "full" ? 2 : 1;
                    await sql.Execute("""
                        INSERT INTO andril_economy.premium_entitlements (
                            account_id, tier, is_active, expires_at_utc,
                            provider, external_subscription_id, created_at_utc, updated_at_utc)
                        VALUES (@p0, @p1, true, @p2, @p3, @p4, @p5, @p5)
                        ON CONFLICT (account_id) DO UPDATE SET
                            tier = GREATEST(premium_entitlements.tier, EXCLUDED.tier),
                            is_active = true,
                            expires_at_utc = GREATEST(COALESCE(premium_entitlements.expires_at_utc, EXCLUDED.expires_at_utc), EXCLUDED.expires_at_utc),
                            provider = EXCLUDED.provider,
                            external_subscription_id = EXCLUDED.external_subscription_id,
                            updated_at_utc = GREATEST(premium_entitlements.updated_at_utc, EXCLUDED.updated_at_utc)
                        """, ct, account, tier, p.ExpiresAt.Value, p.Provider, p.ProviderTransaction, now);
                }
            }
            await sql.Execute("UPDATE andril_economy.purchase_orders SET fulfillment='Complete' WHERE id=@p0", ct, purchase);
            return p.Receipt with { Fulfillment = "Complete" };
        }, token);
    internal Task<PurchaseReceipt> ReadPurchaseAsync(Guid account, Guid purchase, CancellationToken token = default)
        => Run([account], async ct => (await LoadPurchase(purchase, account, ct)).Receipt, token);
    internal Task<IReadOnlyList<PurchaseReceipt>> ReadPurchaseHistoryAsync(Guid account, string filter = "all", int limit = 20, int offset = 0, CancellationToken token = default)
    {
        if (filter is not ("all" or "premium" or "coins") || limit < 1 || limit > 100 || offset < 0) throw new FinancialContractException("history");
        return Run<IReadOnlyList<PurchaseReceipt>>([account], async ct => await sql.Read("SELECT id,account_id,product,verification,fulfillment,created_at FROM andril_economy.purchase_orders WHERE account_id=@p0 AND verification IN ('Successful','Refunded','Chargeback') AND (@p1='all' OR (@p1='premium' AND premium_plan IS NOT NULL) OR (@p1='coins' AND coins>0)) ORDER BY created_at DESC,id DESC LIMIT @p2 OFFSET @p3", ReadPurchase, ct, account, filter, limit, offset), token);
    }
    private static PurchaseReceipt ReadPurchase(System.Data.Common.DbDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5));
    private async Task<StoredPurchase> LoadPurchase(Guid id, Guid account, CancellationToken token)
    {
        var rows = await sql.Read("SELECT id,account_id,product,verification,fulfillment,created_at,provider,currency,minor_units,coins,premium_plan,provider_transaction,effective_at,expires_at,upgrade_quote FROM andril_economy.purchase_orders WHERE id=@p0 AND account_id=@p1 FOR UPDATE",
            r => new StoredPurchase(ReadPurchase(r), r.GetString(6), r.GetString(7), r.GetInt32(8), r.GetInt64(9), r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12), r.IsDBNull(13) ? null : r.GetFieldValue<DateTimeOffset>(13), r.IsDBNull(14) ? null : r.GetGuid(14)), token, id, account);
        return rows.SingleOrDefault() ?? throw new FinancialContractException("purchase_owner");
    }
    private sealed record StoredPurchase(PurchaseReceipt Receipt, string Provider, string Currency, int MinorUnits, long Coins, string? PremiumPlan, string? ProviderTransaction, DateTimeOffset? EffectiveAt, DateTimeOffset? ExpiresAt, Guid? UpgradeQuote)
    { internal string Product => Receipt.Product; }
}
