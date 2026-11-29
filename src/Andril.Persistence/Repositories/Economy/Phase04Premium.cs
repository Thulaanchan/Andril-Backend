using Andril.Economy.Premium;
namespace Andril.Persistence.Repositories.Economy;

internal sealed partial class Phase04FinancialStore
{
    internal Task<IReadOnlyList<PremiumCoverage>> ReadCoverageAsync(Guid account, CancellationToken token = default)
        => Run<IReadOnlyList<PremiumCoverage>>([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, false, sql.Connection, sql.Transaction, ct);
            return await CurrentCoverage(account, ct);
        }, token);
    private Task<List<PremiumCoverage>> CurrentCoverage(Guid account, CancellationToken token)
        => sql.Read("SELECT purchase_id,coverage,effective_at,expires_at,renewal_cancelled,revoked FROM andril_economy.premium_coverages WHERE account_id=@p0 AND NOT revoked AND effective_at<=@p1 AND expires_at>@p1 ORDER BY purchase_id",
            r => new PremiumCoverage(r.GetGuid(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2), r.GetFieldValue<DateTimeOffset>(3), r.GetBoolean(4), r.GetBoolean(5)), token, account, clock.GetUtcNow());
    private async Task RequireNoOverlap(Guid account, string coverage, CancellationToken token, DateTimeOffset? starts = null, DateTimeOffset? ends = null)
    {
        var count = await sql.Scalar<long>("SELECT count(*) FROM andril_economy.premium_coverages WHERE account_id=@p0 AND NOT revoked AND expires_at>@p1 AND effective_at<@p2 AND (coverage=@p3 OR coverage='full' OR @p3='full')", token, account, starts ?? clock.GetUtcNow(), ends ?? DateTimeOffset.MaxValue, coverage);
        if (count > 0) throw new FinancialContractException("coverage_overlap");
        // Also prevent duplicate/overlapping purchase reservations. Pending orders are
        // retained until a verified terminal provider outcome; users cannot self-cancel paid work.
        var pending = await sql.Scalar<long>("SELECT count(*) FROM andril_economy.purchase_orders WHERE account_id=@p0 AND premium_plan IS NOT NULL AND fulfillment='Pending' AND verification IN ('Pending','Successful') AND (premium_plan LIKE @p1 OR premium_plan LIKE 'full-%' OR @p2='full')", token, account, coverage + "-%", coverage);
        // During fulfillment the current pending order is expected. Caller passes dates.
        if (pending > (starts.HasValue ? 1 : 0)) throw new FinancialContractException("purchase_overlap");
    }
    internal Task<ApprovedUpgradeQuote?> CreateUpgradeQuoteAsync(Guid account, string fullPlan, IApprovedUpgradeBilling billing, CancellationToken token = default)
    {
        var plan = PremiumReferenceCatalogue.Find(fullPlan);
        if (plan.Coverage != "full") throw new FinancialContractException("upgrade_plan");
        return Run<ApprovedUpgradeQuote?>([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, true, sql.Connection, sql.Transaction, ct);
            var current = await CurrentCoverage(account, ct); var now = clock.GetUtcNow();
            if (current.Count == 0 || current.Any(p => p.Coverage == "full")) throw new FinancialContractException("upgrade_eligibility");
            var q = await billing.QuoteAsync(account, fullPlan, current, now, ct);
            if (q.Id == Guid.Empty || q.Account != account || q.FullPlan != fullPlan || q.CreditMinorUnits < 0 || q.CalculatedAt > now || q.ExpiresAt <= now
                || q.ExpiresAt <= q.CalculatedAt || string.IsNullOrWhiteSpace(q.BillingVersion)
                || !q.ReplacedPurchases.Order().SequenceEqual(current.Select(p => p.Purchase).Order())) throw new FinancialContractException("billing_quote");
            await sql.Execute("INSERT INTO andril_economy.premium_upgrade_quotes(id,account_id,full_plan,credit_minor_units,calculated_at,expires_at,billing_version,replaced_purchases,source_intent) VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8)", ct, q.Id, account, q.FullPlan, q.CreditMinorUnits, q.CalculatedAt, q.ExpiresAt, q.BillingVersion, q.ReplacedPurchases.ToArray(), Intent(current));
            if (q.CreditMinorUnits > plan.UsdMinorUnits) { await Reconcile(account, q.Id, "upgrade_credit_exceeds_price", ct); return null; }
            return q;
        }, token);
    }
    private async Task<ApprovedUpgradeQuote> GetQuote(Guid id, Guid account, CancellationToken token)
    {
        var rows = await sql.Read("SELECT id,account_id,full_plan,credit_minor_units,calculated_at,expires_at,billing_version,replaced_purchases FROM andril_economy.premium_upgrade_quotes WHERE id=@p0 AND account_id=@p1 FOR UPDATE",
            r => new ApprovedUpgradeQuote(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetFieldValue<DateTimeOffset>(4), r.GetFieldValue<DateTimeOffset>(5), r.GetString(6), r.GetFieldValue<Guid[]>(7)), token, id, account);
        return rows.SingleOrDefault() ?? throw new FinancialContractException("quote_owner");
    }
    private async Task RequireQuoteSources(ApprovedUpgradeQuote quote, CancellationToken token)
    {
        var hash = await sql.Scalar<string>("SELECT source_intent FROM andril_economy.premium_upgrade_quotes WHERE id=@p0 AND account_id=@p1", token, quote.Id, quote.Account);
        if (hash != Intent(await CurrentCoverage(quote.Account, token))) throw new FinancialContractException("quote_sources_changed");
    }
    internal Task RecordRenewalCancellationAsync(Guid account, Guid purchase, IApprovedRenewalEvidence provider, CancellationToken token = default)
        => Run([account], async ct =>
        {
            await authority.RequirePurchaseAsync(account, true, sql.Connection, sql.Transaction, ct);
            await provider.RequireCancelledAsync(account, purchase, ct);
            var changed = await sql.Execute("UPDATE andril_economy.premium_coverages SET renewal_cancelled=true WHERE account_id=@p0 AND purchase_id=@p1", ct, account, purchase);
            if (changed != 1) throw new FinancialContractException("coverage_owner"); return true;
        }, token);
}
internal interface IApprovedRenewalEvidence
{
    Task RequireCancelledAsync(Guid account, Guid purchase, CancellationToken token);
}
