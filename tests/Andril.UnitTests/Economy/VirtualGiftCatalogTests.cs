using Andril.Economy.VirtualGifts;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class VirtualGiftCatalogTests
{
    [Fact]
    public void DefaultCatalogIsEmptyUntilAnApprovedProductSetIsSupplied()
    {
        var catalog = new ConfiguredVirtualGiftCatalog();

        Assert.Empty(catalog.GetAllActiveGifts());
        Assert.Null(catalog.FindGift("legacy_unapproved_gift"));
        Assert.False(catalog.IsValidGift("legacy_unapproved_gift"));
    }

    [Fact]
    public void ExplicitCatalogResolvesItsOwnActiveProducts()
    {
        var gift = new VirtualGift("fixture_gift", "Fixture", "Test fixture only", 7, "Social", "fixture", true);
        var catalog = new ConfiguredVirtualGiftCatalog([gift]);

        Assert.Equal([gift], catalog.GetAllActiveGifts());
        Assert.Equal(gift, catalog.FindGift("FIXTURE_GIFT"));
        Assert.True(catalog.IsValidGift("fixture_gift"));
    }

    [Fact]
    public void ExplicitCatalogKeepsInactiveProductsUnavailableAndRejectsInvalidOrDuplicateProducts()
    {
        var inactive = new VirtualGift("inactive", "Inactive", "Fixture", 1, "Social", "fixture", false);
        var duplicate = new VirtualGift("fixture", "Fixture", "Fixture", 1, "Social", "fixture", true);
        var catalog = new ConfiguredVirtualGiftCatalog([inactive]);

        Assert.Empty(catalog.GetAllActiveGifts());
        Assert.Null(catalog.FindGift("inactive"));
        Assert.Throws<ArgumentException>(() => new ConfiguredVirtualGiftCatalog([duplicate, duplicate with { GiftId = "FIXTURE" }]));
        Assert.Throws<ArgumentException>(() => new ConfiguredVirtualGiftCatalog([duplicate with { CoinCost = 0 }]));
    }

    [Fact]
    public void GiftRecordSelfGiftIsRejectedRegardlessOfCatalogActivation()
    {
        var accountId = Guid.NewGuid();
        Assert.Throws<InvalidGiftOperationException>(() => GiftTransactionRecord.Create(
            accountId, accountId, "fixture_gift", 7, "social", "idemp_self", "To myself", DateTimeOffset.UtcNow));
    }
}
