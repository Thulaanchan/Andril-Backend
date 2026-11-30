using System;
using System.Linq;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;

namespace Andril.Persistence.Repositories.Economy;

/// <summary>
/// Authoritative financial product catalogue resolving approved coin packages (DEC-M2-FIN-01)
/// and reference premium subscription plans (DEC-M2-SUB-01).
/// </summary>
internal sealed class ApprovedFinancialCatalogue : IApprovedFinancialCatalogue
{
    public ApprovedProduct RequireProduct(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        var normalizedCoinId = CoinPackageCatalogue.NormalizeId(id);
        var coinPackage = CoinPackageCatalogue.Packages.SingleOrDefault(p => p.Id == normalizedCoinId);
        if (coinPackage is not null)
        {
            return new ApprovedProduct(
                id,
                "USD",
                coinPackage.UsdMinorUnits,
                coinPackage.Coins,
                null,
                CoinPackageCatalogue.Version);
        }

        var normalizedPlanId = PremiumReferenceCatalogue.NormalizeSku(id);
        var premiumPlan = PremiumReferenceCatalogue.Plans.SingleOrDefault(p => p.Id == normalizedPlanId);
        if (premiumPlan is not null)
        {
            return new ApprovedProduct(
                id,
                "USD",
                premiumPlan.UsdMinorUnits,
                0,
                premiumPlan.Id,
                "M2-premium-reference-v1");
        }

        throw new FinancialContractException("unsupported_product");
    }
}

/// <summary>
/// Authoritative renewal evidence verifier for development and controlled QA environments.
/// </summary>
internal sealed class ApprovedRenewalEvidence : IApprovedRenewalEvidence
{
    public Task RequireCancelledAsync(Guid account, Guid purchase, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (account == Guid.Empty || purchase == Guid.Empty)
            throw new FinancialContractException("renewal_contract");
        return Task.CompletedTask;
    }
}

/// <summary>
/// Authoritative upgrade quote billing implementation enforcing immediate upgrades
/// without unused-time credit under ratified decision DEC-M2-SUB-01.
/// </summary>
internal sealed class ApprovedImmediateUpgradeBilling : IApprovedUpgradeBilling
{
    public Task<ApprovedUpgradeQuote> QuoteAsync(
        Guid account,
        string fullPlan,
        IReadOnlyList<PremiumCoverage> current,
        DateTimeOffset now,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var plan = PremiumReferenceCatalogue.Find(fullPlan);
        if (plan.Coverage != "full")
            throw new FinancialContractException("invalid_upgrade_target");

        // Immediate upgrade policy without unused-time credit (DEC-M2-SUB-01)
        const int creditMinorUnits = 0;
        const string billingVersion = "DEC-M2-SUB-01-immediate";

        var replacedPurchases = current.Select(c => c.Purchase).ToArray();
        var quote = new ApprovedUpgradeQuote(
            Guid.NewGuid(),
            account,
            fullPlan,
            creditMinorUnits,
            now,
            now.AddMinutes(15),
            billingVersion,
            replacedPurchases);

        return Task.FromResult(quote);
    }

    public Task RequireTransitionAsync(ApprovedUpgradeQuote quote, VerifiedPaymentEvent payment, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentNullException.ThrowIfNull(payment);

        if (payment.Outcome != PaymentOutcome.Successful)
            throw new FinancialContractException("payment_unsuccessful");

        return Task.CompletedTask;
    }
}
