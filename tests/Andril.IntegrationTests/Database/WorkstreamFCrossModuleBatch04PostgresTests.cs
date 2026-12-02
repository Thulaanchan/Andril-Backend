using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamFCrossModuleBatch04PostgresTests
{
    [Fact]
    public void WorkstreamFDbContexts_HaveNoPendingModelChanges()
    {
        const string offline = "Host=127.0.0.1;Database=offline_check;Username=unused";

        using (var accounts = new AccountsDbContext(
            new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(offline, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options))
            Assert.False(accounts.Database.HasPendingModelChanges());

        using (var learning = new LearningDbContext(
            new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(offline).Options))
            Assert.False(learning.Database.HasPendingModelChanges());

        using (var gallery = new HobbiesGalleryDbContext(
            new DbContextOptionsBuilder<HobbiesGalleryDbContext>().UseNpgsql(offline).Options))
            Assert.False(gallery.Database.HasPendingModelChanges());

        using (var community = new HobbiesCommunityDbContext(
            new DbContextOptionsBuilder<HobbiesCommunityDbContext>().UseNpgsql(offline).Options))
            Assert.False(community.Database.HasPendingModelChanges());

        using (var map = new HobbiesMapDbContext(
            new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(offline).Options))
            Assert.False(map.Database.HasPendingModelChanges());

        using (var social = new SocialDbContext(
            new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(offline).Options))
            Assert.False(social.Database.HasPendingModelChanges());

        using (var groups = new GroupsDbContext(
            new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(offline).Options))
            Assert.False(groups.Database.HasPendingModelChanges());

        using (var economy = new EconomyDbContext(
            new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(offline, n => n.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options))
            Assert.False(economy.Database.HasPendingModelChanges());

        using (var notifications = new NotificationsDbContext(
            new DbContextOptionsBuilder<NotificationsDbContext>().UseNpgsql(offline, n => n.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")).Options))
            Assert.False(notifications.Database.HasPendingModelChanges());

        using (var messaging = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(offline).Options))
            Assert.False(messaging.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task CrossModuleIsolation_RevocationPropagation_AndConcurrentUpdates_HoldAcrossThreeModulesOnPostgres()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();

        await using (var notificationsDb = new NotificationsDbContext(
            new DbContextOptionsBuilder<NotificationsDbContext>()
                .UseNpgsql(store.Database.ConnectionString, npgsql =>
                    npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
                .Options))
        {
            await notificationsDb.Database.MigrateAsync();
        }

        await using (var messagingDb = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            await messagingDb.Database.MigrateAsync();
        }

        // Seed confirmed users across all three starter modules (Learning, Hobbies, Social) plus Bob & underage Social user.
        var learningUser = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "learning");
        var hobbiesUser = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "hobbies");
        var alice = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var bob = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var underage = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: true, module: "social");

        var roleName = "andril_b04_wsf_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wsf_" + Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var roleCmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_notifications TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.register_device_token(uuid,varchar,uuid,uuid,varchar,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.revoke_device_token(uuid,varchar,uuid,uuid,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.is_active_device_registration(uuid,varchar,uuid,uuid) TO "{roleName}";
                """, owner);
            await roleCmd.ExecuteNonQueryAsync();
        }

        // 1. Verify each module user resolves ONLY its own active module scope while cross-module & underage probes return null:
        await using (var accounts = store.Database.OpenAccounts())
        {
            var access = new PostgresNotificationRecipientAccessReader(accounts);
            var learningScope = await access.ResolveOwnedActiveScopeAsync(learningUser.Account, NotificationModule.Learning);
            var hobbiesScope = await access.ResolveOwnedActiveScopeAsync(hobbiesUser.Account, NotificationModule.Hobbies);
            var socialScope = await access.ResolveOwnedActiveScopeAsync(alice.Account, NotificationModule.Social);

            Assert.Equal(learningUser.Profile, learningScope?.RecipientModuleProfileId);
            Assert.Equal(hobbiesUser.Profile, hobbiesScope?.RecipientModuleProfileId);
            Assert.Equal(alice.Profile, socialScope?.RecipientModuleProfileId);

            // Cross-module scope checks fail closed:
            Assert.Null(await access.ResolveOwnedActiveScopeAsync(learningUser.Account, NotificationModule.Social));
            Assert.Null(await access.ResolveOwnedActiveScopeAsync(hobbiesUser.Account, NotificationModule.Learning));
            Assert.Null(await access.ResolveOwnedActiveScopeAsync(alice.Account, NotificationModule.Hobbies));

            // Underage minor on Social is denied:
            Assert.Null(await access.ResolveOwnedActiveScopeAsync(underage.Account, NotificationModule.Social));
        }

        // 2. Verify cross-module and cross-account isolation + revocation propagation under restricted role:
        var restrictedConn = new NpgsqlConnectionStringBuilder(store.Database.ConnectionString)
        {
            Username = roleName,
            Password = rolePassword,
            Pooling = false
        }.ConnectionString;

        var restrictedNotificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(restrictedConn, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;

        var learningScopeObj = new NotificationModuleScope(NotificationModule.Learning, learningUser.Profile);
        var hobbiesScopeObj = new NotificationModuleScope(NotificationModule.Hobbies, hobbiesUser.Profile);
        var socialScopeObj = new NotificationModuleScope(NotificationModule.Social, alice.Profile);
        var regId = Guid.NewGuid();

        await using (var restrictedDb = new NotificationsDbContext(restrictedNotificationsOptions))
        {
            var tokenStore = new PostgresNotificationDeviceTokenStore(restrictedDb);
            Assert.True(await tokenStore.RegisterOrRotateAsync(alice.Account, socialScopeObj, regId, "b04_wsf_push_token_v1"));

            // Cross-module or cross-account hijack attempts must fail closed:
            Assert.False(await tokenStore.IsAuthorizedActiveRegistrationAsync(
                alice.Account, new NotificationPushRequest(Guid.NewGuid(), new NotificationModuleScope(NotificationModule.Learning, alice.Profile), regId)));
            Assert.False(await tokenStore.RevokeAsync(learningUser.Account, learningScopeObj, regId));
            Assert.False(await tokenStore.RevokeAsync(hobbiesUser.Account, hobbiesScopeObj, regId));
            Assert.False(await tokenStore.RevokeAsync(bob.Account, socialScopeObj, regId));

            // Owner revocation propagates immediately:
            Assert.True(await tokenStore.RevokeAsync(alice.Account, socialScopeObj, regId));
            Assert.False(await tokenStore.IsAuthorizedActiveRegistrationAsync(
                alice.Account, new NotificationPushRequest(Guid.NewGuid(), socialScopeObj, regId)));
        }

        // 3. Verify concurrent notification read marking & isolated module messaging persistence:
        var ownerNotificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(store.Database.ConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;

        var notifId = Guid.NewGuid();
        await using (var n1 = new NotificationsDbContext(ownerNotificationsOptions))
        {
            var repo = new PostgresNotificationRepository(n1);
            await repo.AddAsync(new NotificationEntry(notifId, learningScopeObj, "milestone", "Badge", "Unlocked", DateTimeOffset.UtcNow));

            // Hobbies & Social scopes cannot see or mark Learning notification:
            Assert.Null(await repo.FindAsync(hobbiesScopeObj, notifId));
            Assert.False(await repo.TryMarkReadAsync(socialScopeObj, notifId, DateTimeOffset.UtcNow));
        }

        // Two concurrent mark-read calls against separate DbContext instances never corrupt state:
        await using (var c1 = new NotificationsDbContext(ownerNotificationsOptions))
        await using (var c2 = new NotificationsDbContext(ownerNotificationsOptions))
        {
            var r1 = new PostgresNotificationRepository(c1);
            var r2 = new PostgresNotificationRepository(c2);
            var results = await Task.WhenAll(
                r1.TryMarkReadAsync(learningScopeObj, notifId, DateTimeOffset.UtcNow),
                r2.TryMarkReadAsync(learningScopeObj, notifId, DateTimeOffset.UtcNow));
            Assert.Contains(true, results);
        }

        await using (var m1 = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            var chat = new PostgresMessagingStore(m1);
            var socialConvId = Guid.NewGuid();
            Assert.True(await chat.CreateOrGetConversationAsync(alice.Subject, ChatModule.Social, socialConvId, alice.Profile, bob.Profile));

            // Learning & Hobbies users or cross-module access cannot append or read Social conversation:
            Assert.Null(await chat.AppendMessageAsync(learningUser.Subject, ChatModule.Social, socialConvId, learningUser.Profile, Guid.NewGuid(), "wrong user/module", null));
            Assert.Empty(await chat.ReadMessagesAsync(alice.Subject, ChatModule.Learning, socialConvId, learningUser.Profile, 10));
        }
    }
}
