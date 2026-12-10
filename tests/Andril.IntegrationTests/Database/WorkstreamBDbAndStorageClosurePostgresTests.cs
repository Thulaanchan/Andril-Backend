using Andril.Economy.Premium;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Deployment;
using Andril.Persistence.Repositories.Hobbies;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamBDbAndStorageClosurePostgresTests
{
    [Fact]
    public void WorkstreamBDbContexts_All20TracksHaveNoPendingModelChanges()
    {
        var result = DatabaseDeploymentPlan.VerifyAllTracksOffline();
        Assert.Equal(20, result.TrackCount);
        Assert.True(result.AllClean, string.Join("; ", result.FailedTracks));
    }

    [LocalPostgresFact]
    public async Task FullDeploymentPlan_GalleryOrphanQueue_AndSubscriptionExpiry_WorkEndToEndOnPostgres()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        var entitlementSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));

        var summary = await DatabaseDeploymentPlan.DeployAllAsync(store.Database.ConnectionString, entitlementSql);
        Assert.Equal(20, summary.MigratedTracks);
        Assert.True(summary.CanonicalEntitlementsInstalled);

        // Verify all 20 migration history tables exist cleanly on PostgreSQL:
        await using (var conn = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await conn.OpenAsync();
            foreach (var track in DatabaseDeploymentPlan.OrderedTracks)
            {
                await using var cmd = new NpgsqlCommand(
                    $"SELECT COUNT(*) FROM \"{track.Schema}\".\"{track.HistoryTable}\"", conn);
                var count = (long)(await cmd.ExecuteScalarAsync())!;
                Assert.True(count >= 1, $"Expected >=1 migration row in {track.Schema}.{track.HistoryTable}");
            }
        }

        // Verify Hobbies Gallery orphan queue works exclusively via SECURITY DEFINER RPCs under FORCE RLS:
        var actor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "hobbies");
        var roleName = "andril_b05_wsb_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wsb_" + Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var roleCmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_hobbies TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_hobbies.enqueue_gallery_orphan(uuid,uuid,text,varchar,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_hobbies.claim_due_gallery_orphans(integer,uuid,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_hobbies.complete_gallery_orphan(uuid,uuid,timestamptz) TO "{roleName}";
                """, owner);
            await roleCmd.ExecuteNonQueryAsync();
        }

        var restrictedConn = new NpgsqlConnectionStringBuilder(store.Database.ConnectionString)
        {
            Username = roleName,
            Password = rolePassword,
            Pooling = false
        }.ConnectionString;

        await using (var restricted = new NpgsqlConnection(restrictedConn))
        {
            await restricted.OpenAsync();
            await using var directDenied = new NpgsqlCommand("SELECT COUNT(*) FROM andril_hobbies.gallery_orphan_queue", restricted);
            await Assert.ThrowsAnyAsync<PostgresException>(() => directDenied.ExecuteScalarAsync());
        }

        var restrictedGalleryOptions = new DbContextOptionsBuilder<HobbiesGalleryDbContext>()
            .UseNpgsql(restrictedConn, Persistence.Configurations.HobbiesDatabaseOptions.ConfigureGalleryHistory)
            .Options;
        var queueStore = new PostgresGalleryOrphanQueueStore(new SimpleDbContextFactory<HobbiesGalleryDbContext>(restrictedGalleryOptions));

        var mediaId = Guid.NewGuid();
        var claimId = Guid.NewGuid();
        Assert.True(await queueStore.EnqueueOrphanAsync(actor.Profile, mediaId, "hobbies-gallery-private/test/orphan.jpg", "deleted_media"));
        var claimed = await queueStore.ClaimDueOrphansAsync(10, claimId);
        var orphan = Assert.Single(claimed);
        Assert.Equal("hobbies-gallery-private/test/orphan.jpg", orphan.StorageObjectKey);
        Assert.True(await queueStore.CompleteOrphanAsync(orphan.Id, claimId));
        Assert.Empty(await queueStore.ClaimDueOrphansAsync(10, Guid.NewGuid()));

        // Verify overdue PremiumEntitlement expires deterministically without modifying prior Economy migrations:
        var economyOptions = new DbContextOptionsBuilder<EconomyDbContext>()
            .UseNpgsql(store.Database.ConnectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy"))
            .Options;
        var past = DateTimeOffset.UtcNow.AddDays(-2);
        await using (var eco = new EconomyDbContext(economyOptions))
        {
            var record = EntitlementRecord.CreateDefault(actor.Account, past.AddDays(-30));
            record.ActivateSubscription(SubscriptionTier.PremiumMonthly, past, "stripe", "sub_b05_test_01", past.AddDays(-30));
            eco.PremiumEntitlements.Add(record);
            await eco.SaveChangesAsync();

            var now = DateTimeOffset.UtcNow;
            var expired = await eco.PremiumEntitlements
                .Where(e => e.AccountId == actor.Account && e.IsActive && e.ExpiresAtUtc != null && e.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(e => e.IsActive, false)
                    .SetProperty(e => e.Tier, SubscriptionTier.Free)
                    .SetProperty(e => e.ExpiresAtUtc, (DateTimeOffset?)null)
                    .SetProperty(e => e.UpdatedAtUtc, now));
            Assert.Equal(1, expired);
        }
    }

    private sealed class SimpleDbContextFactory<TContext>(DbContextOptions<TContext> options) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => (TContext)Activator.CreateInstance(typeof(TContext), options)!;
    }
}
