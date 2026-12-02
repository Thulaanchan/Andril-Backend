using Andril.Common.Moderation;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Communication;
using Andril.Persistence.Repositories.Moderation;
using Andril.Persistence.Repositories.Social;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamFCommunicationPostgresTests
{
    [Fact]
    public void WorkstreamFDbContexts_HaveNoPendingModelChanges()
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

        var socialRuntimeOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var socialRuntimeDb = new SocialRuntimeDbContext(socialRuntimeOptions);
        Assert.False(socialRuntimeDb.Database.HasPendingModelChanges());
    }

    [LocalPostgresFact]
    public async Task MessagingNotificationsAndModerationCases_WorkEndToEndOnPostgresWithStrictIsolationAndMoodToneFailClosed()
    {
        await using var store = await SocialLifecycleDatabase.CreateAsync();
        await MigrateAllAsync(store.Database.ConnectionString);

        var alice = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var bob = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var reviewer = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");
        var outsider = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: false, module: "social");

        var messagingOptions = new DbContextOptionsBuilder<MessagingStoreDbContext>()
            .UseNpgsql(store.Database.ConnectionString)
            .Options;
        await using (var messagingDb = new MessagingStoreDbContext(messagingOptions))
        {
            var messaging = new PostgresMessagingStore(messagingDb);
            var conversationId = Guid.NewGuid();
            Assert.True(await messaging.CreateOrGetConversationAsync(alice.Subject, ChatModule.Social, conversationId, alice.Profile, bob.Profile));

            // Unapproved MoodTone must fail closed:
            await Assert.ThrowsAsync<ArgumentException>(() =>
                messaging.AppendMessageAsync(alice.Subject, ChatModule.Social, conversationId, alice.Profile, Guid.NewGuid(), "hello", "warm"));

            var saved = await messaging.AppendMessageAsync(
                alice.Subject,
                ChatModule.Social,
                conversationId,
                alice.Profile,
                Guid.NewGuid(),
                "verified runtime message",
                moodTone: null);
            Assert.NotNull(saved);

            var aliceHistory = await messaging.ReadMessagesAsync(alice.Subject, ChatModule.Social, conversationId, alice.Profile, 10);
            Assert.Single(aliceHistory);
            var bobHistory = await messaging.ReadMessagesAsync(bob.Subject, ChatModule.Social, conversationId, bob.Profile, 10);
            Assert.Single(bobHistory);


            // Replays return the original committed values; conflicting payloads never masquerade as success.
            var replay = await messaging.AppendMessageAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved!.MessageId, "verified runtime message");
            Assert.Equal(saved, replay);
            Assert.Null(await messaging.AppendMessageAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved.MessageId, "conflicting payload"));
            Assert.Null(await messaging.AppendMessageAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, saved.MessageId, "verified runtime message"));

            // An existing direct conversation has an immutable pair, including under retries.
            Assert.True(await messaging.CreateOrGetConversationAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, alice.Profile));
            Assert.False(await messaging.CreateOrGetConversationAsync(outsider.Subject, ChatModule.Social,
                conversationId, outsider.Profile, bob.Profile));
            Assert.False(await messaging.CreateOrGetConversationAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, outsider.Profile));
            Assert.Empty(await messaging.ReadMessagesAsync(outsider.Subject, ChatModule.Social,
                conversationId, outsider.Profile, 10));

            // Delivery and read are recipient acknowledgements, never inferred from server dispatch.
            Assert.False(await messaging.RecordReceiptAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved.MessageId, read: true));
            Assert.False(await messaging.RecordReceiptAsync(outsider.Subject, ChatModule.Social,
                conversationId, outsider.Profile, saved.MessageId, read: true));
            Assert.False(await messaging.RecordReceiptAsync(bob.Subject, ChatModule.Learning,
                conversationId, bob.Profile, saved.MessageId, read: true));
            Assert.True(await messaging.RecordReceiptAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, saved.MessageId, read: false));
            var delivered = Assert.Single(await messaging.ReadReceiptsAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved.MessageId));
            Assert.Equal(bob.Profile, delivered.RecipientProfileId);
            Assert.Null(delivered.ReadAtUtc);
            Assert.True(await messaging.RecordReceiptAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, saved.MessageId, read: true));
            var read = Assert.Single(await messaging.ReadReceiptsAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved.MessageId));
            Assert.Equal(delivered.DeliveredAtUtc, read.DeliveredAtUtc);
            Assert.NotNull(read.ReadAtUtc);
            Assert.True(read.ReadAtUtc >= read.DeliveredAtUtc);
            Assert.True(await messaging.RecordReceiptAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, saved.MessageId, read: false));
            Assert.True(await messaging.RecordReceiptAsync(bob.Subject, ChatModule.Social,
                conversationId, bob.Profile, saved.MessageId, read: true));
            Assert.Equal(read, Assert.Single(await messaging.ReadReceiptsAsync(alice.Subject, ChatModule.Social,
                conversationId, alice.Profile, saved.MessageId)));
            Assert.Empty(await messaging.ReadReceiptsAsync(outsider.Subject, ChatModule.Social,
                conversationId, outsider.Profile, saved.MessageId));

            // Non-participant outsider cannot read messages:
            var outsiderHistory = await messaging.ReadMessagesAsync(outsider.Subject, ChatModule.Social, conversationId, outsider.Profile, 10);
            Assert.Empty(outsiderHistory);
        }

        // B03-T28: Notifications Postgres recipient access & persistence under isolated NotificationsDbContext:
        await using (var accounts = store.Database.OpenAccounts())
        {
            var reader = new PostgresNotificationRecipientAccessReader(accounts);
            var resolved = await reader.ResolveOwnedActiveScopeAsync(alice.Account, NotificationModule.Social);
            Assert.NotNull(resolved);
            Assert.Equal(alice.Profile, resolved!.RecipientModuleProfileId);

            var underage = await SocialQuestionnaireHttpPostgresTests.SeedAsync(store, active: true, minor: true, module: "social");
            Assert.Null(await reader.ResolveOwnedActiveScopeAsync(underage.Account, NotificationModule.Social));
        }

        var notificationOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(store.Database.ConnectionString, npgsql =>
                npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
            .Options;
        await using (var notificationsDb = new NotificationsDbContext(notificationOptions))
        {
            var repo = new PostgresNotificationRepository(notificationsDb);
            var scope = new NotificationModuleScope(NotificationModule.Social, alice.Profile);
            var entry = new NotificationEntry(
                Guid.NewGuid(),
                scope,
                "match",
                "New Match",
                "Someone liked you back",
                DateTimeOffset.UtcNow);
            await repo.AddAsync(entry);

            var found = await repo.FindAsync(scope, entry.Id);
            Assert.NotNull(found);
            var otherScope = new NotificationModuleScope(NotificationModule.Social, bob.Profile);
            Assert.Null(await repo.FindAsync(otherScope, entry.Id));
            Assert.True(await repo.TryMarkReadAsync(scope, entry.Id, DateTimeOffset.UtcNow));
        }

        // B03-T29: Moderation Case human review strictly separated from ordinary admin grants:
        var socialRuntimeOptions = new DbContextOptionsBuilder<SocialRuntimeDbContext>()
            .UseNpgsql(store.Database.ConnectionString)
            .Options;
        await using (var modDb = new SocialRuntimeDbContext(socialRuntimeOptions))
        {
            var caseStore = new PostgresModerationCaseStore(modDb);
            var grantRevision = Guid.NewGuid();
            await modDb.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_moderation.reviewer_grants(
                    reviewer_account_id, module, grant_revision,
                    can_inspect_metadata, can_assign_reviewer, can_inspect_evidence, can_record_decision,
                    is_active, updated_at_utc)
                VALUES (
                    {reviewer.Account}, 'social', {grantRevision},
                    true, true, true, true, true, CURRENT_TIMESTAMP);
                """);

            var reportId = Guid.NewGuid();
            var report = new ModerationReport(reportId, alice.Profile, bob.Profile, "social_profile", "social", DateTimeOffset.UtcNow);
            var modCase = new ModerationCase(Guid.NewGuid(), reportId, "social", DateTimeOffset.UtcNow);
            var opened = await caseStore.OpenBoundCaseAsync(report, modCase);
            Assert.True(opened.Succeeded);

            var reportRepo = new StubModerationReportRepository(report);
            var service = new ModerationCaseCoordinationService(caseStore, caseStore, caseStore, caseStore, reportRepo);

            // Non-reviewer outsider is strictly denied:
            var outsiderInspect = await service.InspectEvidenceAsync(outsider.Account, modCase.CaseId, "social", 1);
            Assert.Equal(ModerationCaseOutcome.ReviewerUnauthorized, outsiderInspect.Outcome);

            // Granted human reviewer assigns, inspects minimized evidence (recorded in audit), and records decision:
            var assigned = await service.AssignReviewerAsync(reviewer.Account, modCase.CaseId, "social", reviewer.Account, 1, 1);
            Assert.True(assigned.Succeeded);

            var inspected = await service.InspectEvidenceAsync(reviewer.Account, modCase.CaseId, "social", 1);
            Assert.True(inspected.Succeeded);
            Assert.NotNull(inspected.Value);

            var decided = await service.RecordDecisionAsync(
                reviewer.Account,
                modCase.CaseId,
                "social",
                Guid.NewGuid(),
                ModerationCaseDecisionKind.NoViolation,
                assigned.Value!.CaseRevision,
                assigned.Value.AssignmentRevision,
                assigned.Value.EvidenceRevision);
            Assert.True(decided.Succeeded);
            Assert.Equal(ModerationCaseLifecycleState.Decided, decided.Value!.State);
        }
    }

    private static async Task MigrateAllAsync(string connectionString)
    {
        await using (var messagingDb = new MessagingStoreDbContext(
            new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(connectionString).Options))
        {
            await messagingDb.Database.MigrateAsync();
        }

        await using (var notificationsDb = new NotificationsDbContext(
            new DbContextOptionsBuilder<NotificationsDbContext>()
                .UseNpgsql(connectionString, npgsql =>
                    npgsql.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications"))
                .Options))
        {
            await notificationsDb.Database.MigrateAsync();
        }

        await using (var socialRuntimeDb = new SocialRuntimeDbContext(
            new DbContextOptionsBuilder<SocialRuntimeDbContext>().UseNpgsql(connectionString).Options))
        {
            await socialRuntimeDb.Database.MigrateAsync();
        }
    }

    private sealed class StubModerationReportRepository(ModerationReport stored) : IModerationReportRepository
    {
        public Task AddAsync(ModerationReport report, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModerationReport?> FindByIdAsync(Guid reportId, string moduleScope, CancellationToken cancellationToken = default) =>
            Task.FromResult(reportId == stored.ReportId && moduleScope == stored.ModuleScope ? stored : null);
    }
}
