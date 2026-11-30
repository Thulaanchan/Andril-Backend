using System;
using System.Linq;
using System.Threading.Tasks;
using Andril.Economy.Premium;
using Andril.Economy.Wallet;
using Andril.Persistence.Repositories.Economy;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class ApprovedProductCatalogueTests
{
    private readonly ApprovedFinancialCatalogue catalogue = new();
    private readonly ApprovedImmediateUpgradeBilling billing = new();

    [Theory]
    [InlineData("ANDRIL-LEARNING-MONTHLY", "USD", 149, 0, "learning-monthly")]
    [InlineData("ANDRIL-HOBBIES-MONTHLY", "USD", 149, 0, "hobbies-monthly")]
    [InlineData("ANDRIL-SOCIAL-MONTHLY", "USD", 149, 0, "social-monthly")]
    [InlineData("ANDRIL-FULL-1M", "USD", 299, 0, "full-monthly")]
    [InlineData("ANDRIL-FULL-3M", "USD", 799, 0, "full-quarterly")]
    [InlineData("ANDRIL-FULL-6M", "USD", 1499, 0, "full-half-yearly")]
    public void PremiumInternalSkusResolveExactApprovedPricesAndPlans(
        string sku, string expectedCurrency, int expectedPrice, long expectedCoins, string expectedPlan)
    {
        var product = catalogue.RequireProduct(sku);

        Assert.Equal(sku, product.Id);
        Assert.Equal(expectedCurrency, product.Currency);
        Assert.Equal(expectedPrice, product.MinorUnits);
        Assert.Equal(expectedCoins, product.Coins);
        Assert.Equal(expectedPlan, product.PremiumPlan);
        Assert.Equal("M2-premium-reference-v1", product.CatalogueVersion);
    }

    [Theory]
    [InlineData("learning-monthly", 149, "learning")]
    [InlineData("hobbies-monthly", 149, "hobbies")]
    [InlineData("social-monthly", 149, "social")]
    [InlineData("full-monthly", 299, "full")]
    [InlineData("full-quarterly", 799, "full")]
    [InlineData("full-half-yearly", 1499, "full")]
    public void PremiumLegacyIdentitiesResolveExactApprovedPlans(
        string id, int expectedPrice, string expectedCoverage)
    {
        var plan = PremiumReferenceCatalogue.Find(id);

        Assert.Equal(id, plan.Id);
        Assert.Equal(expectedPrice, plan.UsdMinorUnits);
        Assert.Equal(expectedCoverage, plan.Coverage);
    }

    [Theory]
    [InlineData("coins-100", 100, 99)]
    [InlineData("coins-550", 550, 499)]
    [InlineData("coins-1200", 1200, 999)]
    [InlineData("coins-2500", 2500, 1999)]
    [InlineData("100", 100, 99)]
    [InlineData("550", 550, 499)]
    [InlineData("andril-coins-1200", 1200, 999)]
    public void CoinPackagesResolveExactTiersAndPricing(
        string id, long expectedCoins, int expectedPrice)
    {
        var product = catalogue.RequireProduct(id);

        Assert.Equal(id, product.Id);
        Assert.Equal("USD", product.Currency);
        Assert.Equal(expectedPrice, product.MinorUnits);
        Assert.Equal(expectedCoins, product.Coins);
        Assert.Null(product.PremiumPlan);
        Assert.Equal(CoinPackageCatalogue.Version, product.CatalogueVersion);
    }

    [Fact]
    public void UnknownProductThrowsFinancialContractException()
    {
        Assert.Throws<FinancialContractException>(() => catalogue.RequireProduct("unknown-sku"));
    }

    [Fact]
    public async Task ApprovedImmediateUpgradeBillingQuotesZeroCreditAndReplacesSources()
    {
        var account = Guid.NewGuid();
        var purchase1 = Guid.NewGuid();
        var purchase2 = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var currentCoverages = new[]
        {
            new PremiumCoverage(purchase1, "learning", now.AddDays(-10), now.AddDays(20), false, false),
            new PremiumCoverage(purchase2, "hobbies", now.AddDays(-5), now.AddDays(25), false, false)
        };

        var quote = await billing.QuoteAsync(account, "full-monthly", currentCoverages, now, default);

        Assert.NotEqual(Guid.Empty, quote.Id);
        Assert.Equal(account, quote.Account);
        Assert.Equal("full-monthly", quote.FullPlan);
        Assert.Equal(0, quote.CreditMinorUnits); // Immediate upgrade without credit (DEC-M2-SUB-01)
        Assert.Equal(2, quote.ReplacedPurchases.Count);
        Assert.Contains(purchase1, quote.ReplacedPurchases);
        Assert.Contains(purchase2, quote.ReplacedPurchases);
        Assert.True(quote.ExpiresAt > quote.CalculatedAt);
    }

    [Fact]
    public async Task ApprovedRenewalEvidenceValidatesAccountAndPurchase()
    {
        var renewal = new ApprovedRenewalEvidence();
        await renewal.RequireCancelledAsync(Guid.NewGuid(), Guid.NewGuid(), default);

        await Assert.ThrowsAsync<FinancialContractException>(
            () => renewal.RequireCancelledAsync(Guid.Empty, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<FinancialContractException>(
            () => renewal.RequireCancelledAsync(Guid.NewGuid(), Guid.Empty, default));
    }
}
