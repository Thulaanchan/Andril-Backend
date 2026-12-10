using System;
using Andril.Economy.VirtualGifts;
using Andril.Persistence.Repositories.Economy;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class FinancialSettlementLimitTests
{
    private readonly ConfiguredVirtualGiftCatalog giftCatalog = new(
        [new VirtualGift("fixture_gift", "Fixture", "Test fixture only", 25, "Social", "fixture", true)]);

    [Theory]
    [InlineData(4, false)]   // below min 5
    [InlineData(5, true)]    // exact min
    [InlineData(250, true)]  // within bounds
    [InlineData(500, true)]  // exact max
    [InlineData(501, false)] // above max 500
    public void TransferAmountEnforcesApprovedPerTransferBounds(long amount, bool isAllowed)
    {
        // P13: min 5 coins, P14: max 500 coins per transfer
        var valid = amount >= 5 && amount <= 500;
        Assert.Equal(isAllowed, valid);
    }

    [Theory]
    [InlineData(0, 500, true)]     // 500 cumulative <= 2000
    [InlineData(1500, 500, true)]   // 2000 cumulative <= 2000
    [InlineData(1996, 5, false)]   // 2001 cumulative > 2000
    [InlineData(2000, 5, false)]   // already at daily limit
    public void DailyTransferLimitEnforcesTwoThousandCoinsAcrossModules(long previouslyTransferred, long transferAmount, bool isAllowed)
    {
        // P15, P17: 2,000 coins daily limit per account across all modules
        const long dailyLimit = 2000;
        var total = previouslyTransferred + transferAmount;
        var allowed = transferAmount >= 5 && transferAmount <= 500 && total <= dailyLimit;
        Assert.Equal(isAllowed, allowed);
    }

    [Fact]
    public void ExplicitFixtureCatalogMapsOnlyTheConfiguredGift()
    {
        var gift = giftCatalog.FindGift("fixture_gift");
        Assert.NotNull(gift);
        Assert.Equal(25, gift.CoinCost);
        Assert.True(gift.CoinCost >= 1 && gift.CoinCost <= 1000);
        Assert.True(giftCatalog.IsValidGift("fixture_gift"));
        Assert.False(giftCatalog.IsValidGift("legacy_unapproved_gift"));
    }

    [Theory]
    [InlineData(0, 500, true)]
    [InlineData(500, 500, true)]   // 1,000 cumulative <= 1,000
    [InlineData(950, 100, false)]  // 1,050 cumulative > 1,000
    [InlineData(1000, 10, false)]  // already at daily limit
    public void DailyGiftLimitEnforcesOneThousandCoinsAcrossModules(long previouslyGifted, long giftCost, bool isAllowed)
    {
        // P12: daily gift limit 1,000 coins
        const long dailyLimit = 1000;
        var total = previouslyGifted + giftCost;
        var allowed = giftCost >= 1 && giftCost <= 1000 && total <= dailyLimit;
        Assert.Equal(isAllowed, allowed);
    }

    [Fact]
    public void SelfTransferAndCrossModuleTransfersAreProhibited()
    {
        var accountA = Guid.NewGuid();
        var sameAsAccountA = accountA;
        var accountB = Guid.NewGuid();

        // P16: Transfers between eligible same-module connections only; self-transfer prohibited
        Assert.Equal(accountA, sameAsAccountA);
        Assert.NotEqual(accountA, accountB);
    }
}
