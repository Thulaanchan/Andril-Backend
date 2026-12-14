using Andril.API.Authorization.Economy;
using Andril.Economy.VirtualGifts;
using Xunit;

namespace Andril.SecurityTests.Economy;

public sealed class ApprovedGiftPriceTests
{
    [Theory]
    [InlineData("fixture-gift")]
    [InlineData("SOC-G01")]
    [InlineData("gift_coffee")]
    public void UnapprovedProductNeverEstablishesAPrice(string product) =>
        Assert.Equal(0, LiveFinancialAuthority.ResolveGiftPrice(new ConfiguredVirtualGiftCatalog(), product));

    [Fact]
    public void OnlyExplicitActiveCataloguePriceIsUsed()
    {
        var catalog = new ConfiguredVirtualGiftCatalog([
            new("approved-test", "Synthetic", "Test only", 17, "social", "test", true),
            new("inactive-test", "Synthetic", "Test only", 8, "social", "test", false)
        ]);
        Assert.Equal(17, LiveFinancialAuthority.ResolveGiftPrice(catalog, "approved-test"));
        Assert.Equal(0, LiveFinancialAuthority.ResolveGiftPrice(catalog, "inactive-test"));
        Assert.Equal(0, LiveFinancialAuthority.ResolveGiftPrice(catalog, "fixture-unapproved"));
    }
}