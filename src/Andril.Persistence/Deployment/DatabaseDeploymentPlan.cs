using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Andril.Persistence.Deployment;

/// <summary>
/// Authoritative, dependency-ordered deployment manifest covering all 20 migration-backed
/// EF Core contexts plus external canonical entitlement SQL (<c>B05-T06</c>).
/// Never disables RLS or modifies previously merged migrations.
/// </summary>
public static class DatabaseDeploymentPlan
{
    public sealed record MigrationTrack(
        int Order,
        string Name,
        Type ContextType,
        string Schema,
        string HistoryTable,
        Func<string, DbContext> CreateDbContext);

    public sealed record OfflineVerificationResult(
        int TrackCount,
        IReadOnlyList<string> FailedTracks)
    {
        public bool AllClean => FailedTracks.Count == 0;
    }

    public sealed record DeploymentSummary(
        int MigratedTracks,
        bool CanonicalEntitlementsInstalled);

    public static IReadOnlyList<MigrationTrack> OrderedTracks { get; } =
    [
        new(1, "Accounts", typeof(AccountsDbContext), AccountsDbContextFactory.Schema, AccountsDbContextFactory.MigrationsHistoryTableName,
            cs => new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(AccountsDbContextFactory.MigrationsHistoryTableName, AccountsDbContextFactory.Schema)).Options)),
        new(2, "FinancialAuthority", typeof(FinancialAuthorityDbContext), FinancialAuthorityDbContext.Schema, FinancialAuthorityDbContext.History,
            cs => new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options)),
        new(3, "Economy", typeof(EconomyDbContext), EconomyDbContextFactory.Schema, EconomyDbContextFactory.MigrationsHistoryTableName,
            cs => new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(EconomyDbContextFactory.MigrationsHistoryTableName, EconomyDbContextFactory.Schema)).Options)),
        new(4, "Groups", typeof(GroupsDbContext), GroupsDbContext.Schema, GroupsDbContextFactory.MigrationsHistoryTableName,
            cs => new GroupsDbContext(new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(GroupsDbContextFactory.MigrationsHistoryTableName, GroupsDbContext.Schema)).Options)),
        new(5, "LearningCatalogue", typeof(LearningCatalogueDbContext), "andril_learning", "__EFMigrationsHistory_LearningCatalogue",
            cs => new LearningCatalogueDbContext(new DbContextOptionsBuilder<LearningCatalogueDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningCatalogue", "andril_learning")).Options)),
        new(6, "Learning", typeof(LearningDbContext), "andril_learning", "__EFMigrationsHistory_Learning",
            cs => new LearningDbContext(new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Learning", "andril_learning")).Options)),
        new(7, "LearningCircles", typeof(LearningCirclesDbContext), "andril_learning", "__EFMigrationsHistory_LearningCircles",
            cs => new LearningCirclesDbContext(new DbContextOptionsBuilder<LearningCirclesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningCircles", "andril_learning")).Options)),
        new(8, "LearningPeerActivities", typeof(LearningPeerActivitiesDbContext), "andril_learning", "__EFMigrationsHistory_LearningPeers",
            cs => new LearningPeerActivitiesDbContext(new DbContextOptionsBuilder<LearningPeerActivitiesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPeers", "andril_learning")).Options)),
        new(9, "LearningPrivateActivities", typeof(LearningPrivateActivitiesDbContext), "andril_learning", "__EFMigrationsHistory_LearningPrivateActivities",
            cs => new LearningPrivateActivitiesDbContext(new DbContextOptionsBuilder<LearningPrivateActivitiesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPrivateActivities", "andril_learning")).Options)),
        new(10, "LearningPublications", typeof(LearningPublicationsDbContext), "andril_learning", "__EFMigrationsHistory_LearningPublications",
            cs => new LearningPublicationsDbContext(new DbContextOptionsBuilder<LearningPublicationsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPublications", "andril_learning")).Options)),
        new(11, "LearningXpRead", typeof(LearningXpReadDbContext), "andril_learning", "__EFMigrationsHistory_LearningXpRead",
            cs => new LearningXpReadDbContext(new DbContextOptionsBuilder<LearningXpReadDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningXpRead", "andril_learning")).Options)),
        new(12, "LearningAi", typeof(LearningAiDbContext), LearningAiDbContext.Schema, LearningAiDbContext.HistoryTable,
            cs => new LearningAiDbContext(new DbContextOptionsBuilder<LearningAiDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(LearningAiDbContext.HistoryTable, LearningAiDbContext.Schema)).Options)),
        new(13, "Diary", typeof(DiaryDbContext), "andril_diary", "__EFMigrationsHistory_Diary",
            cs => new DiaryDbContext(new DbContextOptionsBuilder<DiaryDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Diary", "andril_diary")).Options)),
        new(14, "HobbiesCommunity", typeof(HobbiesCommunityDbContext), "andril_hobbies", "__EFMigrationsHistory_HobbiesCommunity",
            cs => new HobbiesCommunityDbContext(new DbContextOptionsBuilder<HobbiesCommunityDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_HobbiesCommunity", "andril_hobbies")).Options)),
        new(15, "HobbiesGallery", typeof(HobbiesGalleryDbContext), HobbiesDatabaseOptions.Schema, "__EFMigrationsHistory_Gallery",
            cs => new HobbiesGalleryDbContext(new DbContextOptionsBuilder<HobbiesGalleryDbContext>().UseNpgsql(cs, HobbiesDatabaseOptions.ConfigureGalleryHistory).Options)),
        new(16, "HobbiesMap", typeof(HobbiesMapDbContext), HobbiesDatabaseOptions.Schema, "__EFMigrationsHistory_Map",
            cs => new HobbiesMapDbContext(new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(cs, HobbiesDatabaseOptions.ConfigureMapHistory).Options)),
        new(17, "Social", typeof(SocialDbContext), SocialDbContext.Schema, SocialDbContextFactory.MigrationsHistoryTableName,
            cs => new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(SocialDbContextFactory.MigrationsHistoryTableName, SocialDbContext.Schema)).Options)),
        new(18, "SocialRuntime", typeof(SocialRuntimeDbContext), "andril_social", "__EFMigrationsHistory_SocialRuntime",
            cs => new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_SocialRuntime", "andril_social")).Options)),
        new(19, "MessagingStore", typeof(MessagingStoreDbContext), "andril_chat", "__EFMigrationsHistory_Messaging",
            cs => new MessagingStoreDbContext(new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Messaging", "andril_chat")).Options)),
        new(20, "Notifications", typeof(NotificationsDbContext), "andril_notifications", "__EFMigrationsHistory_Notifications",
            cs => new NotificationsDbContext(new DbContextOptionsBuilder<NotificationsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")).Options))
    ];

    public static OfflineVerificationResult VerifyAllTracksOffline()
    {
        const string offlineConnection = "Host=127.0.0.1;Database=andril_offline_check;Username=unused;Password=unused";
        var failed = new List<string>();
        var distinctHistoryKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var track in OrderedTracks)
        {
            if (!distinctHistoryKeys.Add($"{track.Schema}.{track.HistoryTable}"))
            {
                failed.Add($"{track.Name}: duplicate history table {track.Schema}.{track.HistoryTable}");
            }

            using var db = track.CreateDbContext(offlineConnection);
            if (!db.Database.GetMigrations().Any())
            {
                failed.Add($"{track.Name}: no EF migrations found");
                continue;
            }

            // Contexts using a ModelSnapshot (19 of 20 tracks) must stay strictly aligned; raw-SQL-only
            // frozen tracks without a generated ModelSnapshot (LearningAi) require their initial migration.
            if (db.GetService<IMigrationsAssembly>().ModelSnapshot is not null
                && db.Database.HasPendingModelChanges())
            {
                failed.Add($"{track.Name}: pending EF model changes");
            }
        }

        return new OfflineVerificationResult(OrderedTracks.Count, failed);
    }

    public static async Task<DeploymentSummary> DeployAllAsync(
        string connectionString,
        string? installCanonicalEntitlementsSql = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var host = builder.Host ?? string.Empty;
        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal);

        if (!isLoopback && builder.SslMode < SslMode.VerifyFull)
        {
            throw new InvalidOperationException("Non-loopback PostgreSQL deployments require SslMode=VerifyFull.");
        }

        var migrated = 0;
        foreach (var track in OrderedTracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var db = track.CreateDbContext(connectionString);
            await db.Database.MigrateAsync(cancellationToken);
            migrated++;
        }

        var installedEntitlements = false;
        if (!string.IsNullOrWhiteSpace(installCanonicalEntitlementsSql))
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand(installCanonicalEntitlementsSql, conn);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            installedEntitlements = true;
        }

        return new DeploymentSummary(migrated, installedEntitlements);
    }
}
