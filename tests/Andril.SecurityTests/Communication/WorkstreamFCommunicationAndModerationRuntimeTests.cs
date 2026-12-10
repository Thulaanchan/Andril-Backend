using Andril.API.Extensions;
using Andril.API.Communication;
using Andril.Common.Moderation;
using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Persistence.DbContexts;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Andril.SecurityTests.Communication;

public sealed class WorkstreamFCommunicationAndModerationRuntimeTests
{
    [Fact]
    public async Task DefaultConfiguration_KeepsChatNotificationsCallingAndModerationCaseFailClosedWithoutRoutes()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        services.AddNotifications();
        services.AddModerationCaseAuthority();
        services.AddVerifiedCommunicationChatRuntime(config);
        services.AddVerifiedNotificationsRuntime(config);
        services.AddVerifiedModerationCaseRuntime(config);

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // B03-T26 / B03-T27: Default Chat persistence & SignalR remain off.
        Assert.Null(scope.ServiceProvider.GetService<MessagingStoreDbContext>());

        // B03-T28: Notifications repository remains DenyAll & push/device registration are absent/fail-closed by default.
        Assert.IsType<DenyAllNotificationRepository>(scope.ServiceProvider.GetRequiredService<INotificationRepository>());
        Assert.IsType<DenyAllNotificationRecipientAccessReader>(scope.ServiceProvider.GetRequiredService<INotificationRecipientAccessReader>());
        Assert.Null(scope.ServiceProvider.GetService<INotificationPushSender>());
        Assert.Null(scope.ServiceProvider.GetService<INotificationDeviceRegistrationAccessReader>());

        // B03-T29: ModerationCase remains DenyAll by default & requires explicit IModerationReportRepository.
        Assert.IsType<DenyAllModerationCaseReviewerAuthority>(scope.ServiceProvider.GetRequiredService<IModerationCaseReviewerAuthority>());
        Assert.IsType<DenyAllModerationCaseRepository>(scope.ServiceProvider.GetRequiredService<IModerationCaseRepository>());
        Assert.Null(scope.ServiceProvider.GetService<IModerationReportRepository>());
        Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<ModerationCaseCoordinationService>());

        // Verify PushSender fails closed (never fakes FCM/APNs dispatch).
        var pushResult = await new DenyAllNotificationPushSender()
            .SendAsync(new NotificationPushRequest(
                Guid.NewGuid(),
                new NotificationModuleScope(NotificationModule.Social, Guid.NewGuid()),
                Guid.NewGuid()));
        Assert.False(pushResult.WasAccepted);
        Assert.Equal(NotificationPushOutcome.NotSent, pushResult.Outcome);
    }

    [Fact]
    public void ChatMoodTone_FailsClosedAcrossLearningHobbiesAndUnapprovedSocial()
    {
        var convId = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Learning, convId, "hi", "warm"));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Hobbies, convId, "hi", "calm"));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Social, convId, "hi", "warm"));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Social, convId, "hi", ""));

        var valid = ChatTextMessageDraft.Create(ChatModule.Social, convId, "hello", null);
        Assert.Null(valid.MoodTone);
    }

    [Fact]
    public void ChatMoodTone_UsesOnlyExplicitSocialVocabulary_AndFailsClosedOnInvalidConfiguration()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Empty(SocialMoodToneVocabularyConfiguration.Read(empty));

        var approvedConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:SocialMoodTones:0"] = "approved-tone"
        }).Build();
        var approved = SocialMoodToneVocabularyConfiguration.Read(approvedConfig);
        Assert.Single(approved);
        Assert.Equal("approved-tone", ChatTextMessageDraft.Create(
            ChatModule.Social, Guid.NewGuid(), "hello", "approved-tone", approved).MoodTone);
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(
            ChatModule.Social, Guid.NewGuid(), "hello", "Approved-tone", approved));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(
            ChatModule.Learning, Guid.NewGuid(), "hello", "approved-tone", approved));

        var duplicateConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Communication:Chat:SocialMoodTones:0"] = "same",
            ["Communication:Chat:SocialMoodTones:1"] = "same"
        }).Build();
        Assert.Empty(SocialMoodToneVocabularyConfiguration.Read(duplicateConfig));
    }

    [Fact]
    public async Task EnabledFlagsWithoutConnectionString_FailClosed_AndDefaultRoutesStayClean()
    {
        var emptyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:Chat:Enabled"] = "true",
                ["Notifications:EnablePersistence"] = "true",
                ["Moderation:Cases:Enabled"] = "true"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedCommunicationChatRuntime(emptyConfig));
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedNotificationsRuntime(emptyConfig));
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedModerationCaseRuntime(emptyConfig));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=nonexistent;Username=nobody;Password=nobody",
            ["Supabase:JwtIssuer"] = "https://example.invalid/auth/v1",
            ["Supabase:JwtAudience"] = "authenticated",
            ["Supabase:JwksJson"] = "{\"keys\":[]}"
        });
        builder.Services.AddAuthorization();
        builder.Services.AddNotifications();
        builder.Services.AddModerationReportAuthorization();
        builder.Services.AddVerifiedCommunicationChatRuntime(builder.Configuration);
        builder.Services.AddVerifiedNotificationsRuntime(builder.Configuration);
        builder.Services.AddVerifiedModerationCaseRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.MapVerifiedCommunicationChatRuntime();
        app.MapVerifiedModerationCaseRuntime();

        var routes = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(routes, r => r.Contains("/api/v1/communication/chat", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routes, r => r.Contains("/hubs/chat", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(routes, r => r.Contains("/api/v1/moderation/cases", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ChatDbContext_RemainsIsolatedAndNonChatMessagingStoreIsClean()
    {
        var chatContexts = typeof(AccountsDbContext).Assembly.GetTypes()
            .Where(t => typeof(DbContext).IsAssignableFrom(t) && t.Name.Contains("Chat", StringComparison.Ordinal))
            .ToArray();
        var single = Assert.Single(chatContexts);
        Assert.Equal("Andril.Persistence.Repositories.Communication.ChatDbContext", single.FullName);

        var messagingOptions = new DbContextOptionsBuilder<MessagingStoreDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var messagingDb = new MessagingStoreDbContext(messagingOptions);
        Assert.False(messagingDb.Database.HasPendingModelChanges());

        var notificationsOptions = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=offline_check;Username=unused")
            .Options;
        using var notificationsDb = new NotificationsDbContext(notificationsOptions);
        Assert.False(notificationsDb.Database.HasPendingModelChanges());
    }
}
