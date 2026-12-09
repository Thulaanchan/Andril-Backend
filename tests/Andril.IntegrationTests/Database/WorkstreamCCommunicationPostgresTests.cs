using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamCCommunicationPostgresTests
{
    [LocalPostgresFact]
    public async Task ChatGroupSyncReceiptsCallSessionsAndNotificationPreferences_WorkEndToEndOnPostgres()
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

        await using (var groupsDb = new GroupsDbContext(
            new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
        {
            await groupsDb.Database.MigrateAsync();
        }

        var alice = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var bob = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var outsider = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");

        await using (var accounts = store.Database.OpenAccounts())
        {
            await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states(account_id, state, revision, changed_at_utc)
                VALUES ({alice.Account}, 'Active', 1, CURRENT_TIMESTAMP),
                       ({bob.Account}, 'Active', 1, CURRENT_TIMESTAMP),
                       ({outsider.Account}, 'Active', 1, CURRENT_TIMESTAMP)
                ON CONFLICT (account_id) DO NOTHING;
                """);
        }

        var messagingOptions = new DbContextOptionsBuilder<MessagingStoreDbContext>()
            .UseNpgsql(store.Database.ConnectionString)
            .Options;
        await using (var messagingDb = new MessagingStoreDbContext(messagingOptions))
        {
            var messaging = new PostgresMessagingStore(messagingDb);
            var convId = Guid.NewGuid();
            Assert.True(await messaging.CreateOrGetConversationAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, bob.Profile));

            // Immutable direct pair: outsider cannot join or hijack.
            Assert.False(await messaging.CreateOrGetConversationAsync(outsider.Subject, ChatModule.Social, convId, outsider.Profile, bob.Profile));
            Assert.False(await messaging.CreateOrGetConversationAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, outsider.Profile));

            // Canonical message idempotency:
            var msgId = Guid.NewGuid();
            var saved = await messaging.AppendMessageAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId, "hello world");
            Assert.NotNull(saved);
            var replay = await messaging.AppendMessageAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId, "hello world");
            Assert.Equal(saved, replay);
            Assert.Null(await messaging.AppendMessageAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId, "tampered text"));

            // Receipts: sender cannot ack own message; read implies delivered and never regresses.
            Assert.False(await messaging.RecordMessageReceiptAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId, "read"));
            Assert.False(await messaging.RecordMessageReceiptAsync(outsider.Subject, ChatModule.Social, convId, outsider.Profile, msgId, "read"));
            Assert.True(await messaging.RecordMessageReceiptAsync(bob.Subject, ChatModule.Social, convId, bob.Profile, msgId, "delivered"));
            var deliveredOnly = Assert.Single(await messaging.ReadMessageReceiptsAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId));
            Assert.Null(deliveredOnly.ReadAtUtc);
            Assert.True(await messaging.RecordMessageReceiptAsync(bob.Subject, ChatModule.Social, convId, bob.Profile, msgId, "read"));
            var readReceipt = Assert.Single(await messaging.ReadMessageReceiptsAsync(alice.Subject, ChatModule.Social, convId, alice.Profile, msgId));
            Assert.Equal(deliveredOnly.DeliveredAtUtc, readReceipt.DeliveredAtUtc);
            Assert.NotNull(readReceipt.ReadAtUtc);

            // Conversation listing & unread count:
            var bobConvs = await messaging.ListConversationsAsync(bob.Subject, ChatModule.Social, bob.Profile, 20);
            Assert.Contains(bobConvs, c => c.ConversationId == convId && c.UnreadCount == 0);

            // Group conversation sync + departed member deactivation:
            var groupId = Guid.NewGuid();
            var groupConvId = Guid.NewGuid();
            await using (var groupsDb = new GroupsDbContext(
                new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
            {
                await groupsDb.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO andril_groups.groups(id, module, kind, name, creator_profile_id, visibility, is_discoverable, is_active, is_open, revision)
                    VALUES ({groupId}, 'social', 3, 'Social Zone Chat', {alice.Profile}, 'public', true, true, true, 1);
                    INSERT INTO andril_groups.memberships(group_id, module, profile_id, joined_at_utc, departed_at_utc)
                    VALUES ({groupId}, 'social', {alice.Profile}, CURRENT_TIMESTAMP, NULL),
                           ({groupId}, 'social', {bob.Profile}, CURRENT_TIMESTAMP, NULL);
                    """);
            }

            var syncedGroupConv = await messaging.CreateOrSyncGroupConversationAsync(alice.Subject, ChatModule.Social, groupConvId, groupId, alice.Profile);
            Assert.Equal(groupConvId, syncedGroupConv);
            Assert.NotNull(await messaging.AppendMessageAsync(bob.Subject, ChatModule.Social, groupConvId, bob.Profile, Guid.NewGuid(), "group hello"));

            // Depart Bob from group and resync -> Bob is deactivated in group chat:
            await using (var groupsDb = new GroupsDbContext(
                new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(store.Database.ConnectionString).Options))
            {
                await groupsDb.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE andril_groups.memberships
                       SET departed_at_utc = CURRENT_TIMESTAMP
                     WHERE group_id = {groupId} AND module = 'social' AND profile_id = {bob.Profile};
                    """);
            }
            Assert.Equal(groupConvId, await messaging.CreateOrSyncGroupConversationAsync(alice.Subject, ChatModule.Social, groupConvId, groupId, alice.Profile));
            Assert.Null(await messaging.AppendMessageAsync(bob.Subject, ChatModule.Social, groupConvId, bob.Profile, Guid.NewGuid(), "after departure"));
            Assert.Empty(await messaging.ReadMessagesAsync(bob.Subject, ChatModule.Social, groupConvId, bob.Profile, 10));

            // Call session lifecycle & webhook replay deduplication:
            var callId = Guid.NewGuid();
            Assert.True(await messaging.CreateCallSessionAsync(callId, ChatModule.Social, convId, "audio", $"room-{callId:N}", alice.Subject, alice.Profile, bob.Profile));
            Assert.True(await messaging.TransitionCallSessionAsync(callId, 1, "ringing"));
            Assert.True(await messaging.TransitionCallSessionAsync(callId, 2, "accepted"));
            Assert.False(await messaging.TransitionCallSessionAsync(callId, 2, "ended")); // stale version rejected
            Assert.True(await messaging.TransitionCallSessionAsync(callId, 3, "ended"));
            Assert.False(await messaging.TransitionCallSessionAsync(callId, 4, "active")); // terminal cannot reopen
            Assert.True(await messaging.TryRecordCallWebhookEventAsync("evt-1", $"room-{callId:N}", "room_started", "fp-1"));
            Assert.False(await messaging.TryRecordCallWebhookEventAsync("evt-1", $"room-{callId:N}", "room_started", "fp-1"));
        }

        // B05-T13: Notification preferences + event producer + underage/inactive denial:
        await using (var notificationsDb = new NotificationsDbContext(notificationsOptions))
        await using (var accounts = store.Database.OpenAccounts())
        {
            var prefStore = new PostgresNotificationChannelPreferenceStore(notificationsDb);
            var scope = new NotificationModuleScope(NotificationModule.Social, alice.Profile);
            Assert.Null(await prefStore.GetForScopeAsync(scope));
            Assert.False(await prefStore.SetAsync(bob.Account, scope, true, true, false));
            Assert.True(await prefStore.SetAsync(alice.Account, scope, true, true, false));
            var savedPrefs = await prefStore.GetForScopeAsync(scope);
            Assert.NotNull(savedPrefs);
            Assert.True(savedPrefs!.InAppEnabled);
            Assert.True(savedPrefs.PushEnabled);
            Assert.False(savedPrefs.EmailEnabled);

            var publisher = new PostgresNotificationEventPublisher(
                new PostgresNotificationRecipientAccessReader(accounts),
                new PostgresNotificationRepository(notificationsDb),
                prefStore);
            var published = await publisher.PublishAsync(alice.Account, NotificationModule.Social, "match", "New Match", "Preview");
            Assert.NotNull(published);

            // Disable InApp -> publisher suppresses notification:
            Assert.True(await prefStore.SetAsync(alice.Account, scope, false, true, false));
            Assert.Null(await publisher.PublishAsync(alice.Account, NotificationModule.Social, "match", "Suppressed", "Preview"));

            // Underage Social account denied:
            var minor = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: true, module: "social");
            await accounts.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states(account_id, state, revision, changed_at_utc)
                VALUES ({minor.Account}, 'Active', 1, CURRENT_TIMESTAMP)
                ON CONFLICT (account_id) DO NOTHING;
                """);
            Assert.False(await prefStore.SetAsync(minor.Account, new NotificationModuleScope(NotificationModule.Social, minor.Profile), true, true, true));
        }
    }
}
