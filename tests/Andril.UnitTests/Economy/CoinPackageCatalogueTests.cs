using System;
using System.Linq;
using Andril.Economy.Wallet;
using Xunit;

namespace Andril.UnitTests.Economy;

public sealed class CoinPackageCatalogueTests
{
    [Fact]
    public void Packages_ContainsApprovedFourTiers()
    {
        Assert.Equal(4, CoinPackageCatalogue.Packages.Count);

        var tier100 = CoinPackageCatalogue.Find("coins-100");
        Assert.Equal(100, tier100.Coins);
        Assert.Equal(99, tier100.UsdMinorUnits);
        Assert.Equal(0, tier100.BonusPercent);

        var tier550 = CoinPackageCatalogue.Find("coins-550");
        Assert.Equal(550, tier550.Coins);
        Assert.Equal(499, tier550.UsdMinorUnits);
        Assert.Equal(10, tier550.BonusPercent);

        var tier1200 = CoinPackageCatalogue.Find("coins-1200");
        Assert.Equal(1200, tier1200.Coins);
        Assert.Equal(999, tier1200.UsdMinorUnits);
        Assert.Equal(20, tier1200.BonusPercent);

        var tier2500 = CoinPackageCatalogue.Find("coins-2500");
        Assert.Equal(2500, tier2500.Coins);
        Assert.Equal(1999, tier2500.UsdMinorUnits);
        Assert.Equal(25, tier2500.BonusPercent);
    }

    [Fact]
    public void Find_WithInvalidId_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => CoinPackageCatalogue.Find("unsupported-coins"));
    }

    [Fact]
    public void Packages_HasApprovedVersionString()
    {
        Assert.Equal("2026-11-29", CoinPackageCatalogue.Version);
    }
}
