using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamECommsPushAiPostgresTests
{
    [Fact]
    public void WorkstreamEDbContexts_HaveNoPendingModelChanges()
    {
        var messagingOptions = new DbContextOptionsBuilder<MessagingStoreDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var messagingDb = new MessagingStoreDbContext(messagingOptions);
        Assert.False(messagingDb.Database.HasPendingModelChanges());

        var notificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused", npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;
        using var notificationsDb = new NotificationsDbContext(notificationsOptions);
        Assert.False(notificationsDb.Database.HasPendingModelChanges());

        var entity = Assert.Single(notificationsDb.Model.GetEntityTypes());
        Assert.Equal(typeof(NotificationPersistenceRecord), entity.ClrType);

        var migrations = notificationsDb.Database.GetMigrations().ToArray();
        Assert.Contains("20261202050100_InitialNotificationsPersistence", migrations);
        Assert.Contains("20261202100000_NotificationsDeviceTokensPersistence", migrations);
    }

    [LocalPostgresFact]
    public async Task DeviceTokenLifecycle_PushOrchestration_AndRestrictedRoleIsolation_WorkEndToEndOnPostgres()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();

        await using (var messagingDb = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            await messagingDb.Database.MigrateAsync();
        }

        var notificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(store.Database.ConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;
        await using (var notificationsDb = new NotificationsDbContext(notificationsOptions))
        {
            await notificationsDb.Database.MigrateAsync();
        }

        var alice = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var bob = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");

        var roleName = "andril_b04_wse_" + Guid.NewGuid().ToString("N")[..10];
        var rolePassword = "Wse_" + Guid.NewGuid().ToString("N");
        await using (var owner = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var cmd = new NpgsqlCommand($"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{rolePassword}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS;
                GRANT USAGE ON SCHEMA andril_notifications TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.register_device_token(uuid,varchar,uuid,uuid,varchar,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.revoke_device_token(uuid,varchar,uuid,uuid,timestamptz) TO "{roleName}";
                GRANT EXECUTE ON FUNCTION andril_notifications.is_active_device_registration(uuid,varchar,uuid,uuid) TO "{roleName}";
                """, owner);
            await cmd.ExecuteNonQueryAsync();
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
            await using var dmlDenied = new NpgsqlCommand("SELECT COUNT(*) FROM andril_notifications.device_tokens", restricted);
            await Assert.ThrowsAnyAsync<PostgresException>(() => dmlDenied.ExecuteScalarAsync());
        }

        var aliceSocialScope = new NotificationModuleScope(NotificationModule.Social, alice.Profile);
        var aliceLearningScope = new NotificationModuleScope(NotificationModule.Learning, alice.Profile);
        var registrationId = Guid.NewGuid();
        const string initialRawToken = "fcm_secret_raw_token_alpha_001";
        const string rotatedRawToken = "fcm_secret_raw_token_beta_002";

        var restrictedNotificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(restrictedConn, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;

        await using (var restrictedDb = new NotificationsDbContext(restrictedNotificationsOptions))
        {
            var tokenStore = new PostgresNotificationDeviceTokenStore(restrictedDb);

            Assert.True(await tokenStore.RegisterOrRotateAsync(alice.Account, aliceSocialScope, registrationId, initialRawToken));

            // Cross-account and cross-module hijack attempts must fail closed:
            Assert.False(await tokenStore.RegisterOrRotateAsync(bob.Account, aliceSocialScope, registrationId, "attacker_token"));
            Assert.False(await tokenStore.RevokeAsync(bob.Account, aliceSocialScope, registrationId));
            Assert.False(await tokenStore.IsAuthorizedActiveRegistrationAsync(
                alice.Account,
                new NotificationPushRequest(Guid.NewGuid(), aliceLearningScope, registrationId)));

            // Duplicate token across a distinct registration ID must be denied:
            Assert.False(await tokenStore.RegisterOrRotateAsync(bob.Account, new NotificationModuleScope(NotificationModule.Social, bob.Profile), Guid.NewGuid(), initialRawToken));

            // Rotation by owner succeeds:
            Assert.True(await tokenStore.RegisterOrRotateAsync(alice.Account, aliceSocialScope, registrationId, rotatedRawToken));
            Assert.True(await tokenStore.IsAuthorizedActiveRegistrationAsync(
                alice.Account,
                new NotificationPushRequest(Guid.NewGuid(), aliceSocialScope, registrationId)));
        }

        // Verify stored token is hashed, never raw plaintext:
        await using (var owner = new NpgsqlConnection(store.Database.ConnectionString))
        {
            await owner.OpenAsync();
            await using var checkCmd = new NpgsqlCommand(
                "SELECT provider_token_hash FROM andril_notifications.device_tokens WHERE registration_id = @id", owner);
            checkCmd.Parameters.AddWithValue("id", registrationId);
            var storedHash = (string?)await checkCmd.ExecuteScalarAsync();
            Assert.NotNull(storedHash);
            Assert.Equal(64, storedHash!.Length);
            Assert.NotEqual(initialRawToken, storedHash);
            Assert.NotEqual(rotatedRawToken, storedHash);
        }

        // Seed notification and run NotificationPushOrchestrationService end-to-end with fail-closed DenyAllNotificationPushSender:
        var notificationId = Guid.NewGuid();
        await using (var ownerNotifications = new NotificationsDbContext(notificationsOptions))
        {
            var repo = new PostgresNotificationRepository(ownerNotifications);
            await repo.AddAsync(new NotificationEntry(
                notificationId,
                aliceSocialScope,
                "match",
                "Push Test",
                "Push preview text",
                DateTimeOffset.UtcNow));

            await using var accounts = store.Database.OpenAccounts();
            await using var restrictedDb = new NotificationsDbContext(restrictedNotificationsOptions);
            var recipientReader = new PostgresNotificationRecipientAccessReader(accounts);
            var tokenStore = new PostgresNotificationDeviceTokenStore(restrictedDb);
            var orchestration = new NotificationPushOrchestrationService(
                recipientReader,
                repo,
                new AllowPushPreferencesReader(),
                tokenStore,
                new DenyAllNotificationPushSender());

            var pushAttempt = await orchestration.TrySendAsync(alice.Account, NotificationModule.Social, notificationId, registrationId);
            Assert.False(pushAttempt.WasAccepted);
            Assert.Equal(NotificationPushOutcome.NotSent, pushAttempt.Outcome);

            // Revocation blocks device registration immediately:
            Assert.True(await tokenStore.RevokeAsync(alice.Account, aliceSocialScope, registrationId));
            Assert.False(await tokenStore.IsAuthorizedActiveRegistrationAsync(
                alice.Account,
                new NotificationPushRequest(notificationId, aliceSocialScope, registrationId)));
        }
    }

    private sealed class AllowPushPreferencesReader : INotificationChannelPreferenceReader
    {
        public Task<NotificationChannelPreferences?> GetForScopeAsync(
            NotificationModuleScope authorizedScope,
            CancellationToken cancellationToken = default)
            => Task.FromResult<NotificationChannelPreferences?>(
                new NotificationChannelPreferences(authorizedScope, inAppEnabled: true, pushEnabled: true, emailEnabled: false));
    }
}
