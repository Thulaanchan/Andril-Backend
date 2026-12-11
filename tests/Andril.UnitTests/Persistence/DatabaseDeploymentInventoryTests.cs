using Andril.Persistence.Deployment;
using Xunit;

namespace Andril.UnitTests.Persistence;

public sealed class DatabaseDeploymentInventoryTests
{
    [Fact]
    public void CompiledMigrationInventory_Sums20Tracks_And111MigrationIds()
    {
        var inventory = DatabaseDeploymentPlan.GetCompiledMigrationInventory();
        Assert.Equal(20, inventory.TrackCount);
        Assert.Equal(111, inventory.TotalMigrationIdCount);
        Assert.Equal(inventory.TotalMigrationIdCount, inventory.Tracks.Sum(track => track.Count));
        Assert.Equal(DatabaseDeploymentPlan.OrderedTracks.Select(t => t.Name).ToArray(),
            inventory.Tracks.OrderBy(t => t.Order).Select(t => t.Name).ToArray());
    }

    [Fact]
    public void CompiledMigrationInventory_PerTrackCounts_MatchReviewedBreakdown()
    {
        var expected = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["Accounts"] = 22,
            ["Economy"] = 4,
            ["FinancialAuthority"] = 5,
            ["Social"] = 11,
            ["SocialRuntime"] = 14,
            ["Groups"] = 12,
            ["Learning"] = 6,
            ["LearningCatalogue"] = 1,
            ["LearningCircles"] = 1,
            ["LearningPeerActivities"] = 2,
            ["LearningPrivateActivities"] = 1,
            ["LearningPublications"] = 1,
            ["LearningXpRead"] = 1,
            ["LearningAi"] = 1,
            ["Diary"] = 1,
            ["HobbiesGallery"] = 3,
            ["HobbiesMap"] = 7,
            ["HobbiesCommunity"] = 2,
            ["MessagingStore"] = 13,
            ["Notifications"] = 3,
        };
        var inventory = DatabaseDeploymentPlan.GetCompiledMigrationInventory();
        foreach (var track in inventory.Tracks)
        {
            Assert.True(expected.TryGetValue(track.Name, out var count),
                $"Unexpected track name {track.Name}");
            Assert.Equal(count, track.Count);
            Assert.Equal(track.MigrationIds.Count, track.Count);
            Assert.Equal(track.MigrationIds, track.MigrationIds.Order(StringComparer.Ordinal).ToArray());
        }
    }

    [Fact]
    public void HostedInputManifestBaseline_MatchesCompiledInventory_At111MigrationIds()
    {
        var compiled = DatabaseDeploymentPlan.GetCompiledMigrationInventory().TotalMigrationIdCount;
        Assert.Equal(111, compiled);
        Assert.Equal(111, AcceptedDeploymentBaselines.HostedInputManifestMigrationCount);
        Assert.Equal(0, compiled - AcceptedDeploymentBaselines.HostedInputManifestMigrationCount);
    }
}