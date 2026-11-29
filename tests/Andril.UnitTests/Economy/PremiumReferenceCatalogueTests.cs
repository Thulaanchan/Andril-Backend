using Andril.Economy.Premium;
using Xunit;
namespace Andril.UnitTests.Economy;

public sealed class PremiumReferenceCatalogueTests
{
    [Fact]
    public void ExactSixM2ReferencePackagesUseIntegerUsdMinorUnits()
    {
        Assert.Equal(6, PremiumReferenceCatalogue.Plans.Count);
        Assert.Equal(new[] { 149, 149, 149, 299, 799, 1499 }, PremiumReferenceCatalogue.Plans.Select(p => p.UsdMinorUnits));
        Assert.Equal(new[] { 1, 1, 1, 1, 3, 6 }, PremiumReferenceCatalogue.Plans.Select(p => p.CalendarMonths));
        Assert.Equal(new[] { "learning", "hobbies", "social", "full", "full", "full" }, PremiumReferenceCatalogue.Plans.Select(p => p.Coverage));
        Assert.Throws<ArgumentException>(() => PremiumReferenceCatalogue.Find("invented-plan"));
    }
}
