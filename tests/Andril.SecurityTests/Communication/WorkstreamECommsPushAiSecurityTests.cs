using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Policies;
using Andril.API.Extensions;
using Andril.API.Integrations.AI;
using Andril.API.Integrations.RTC;
using Andril.Common.Accounts;
using Andril.Communication.Chat;
using Andril.Communication.Interfaces;
using Andril.Communication.Notifications;
using Andril.Communication.Services;
using Andril.Persistence.DbContexts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Andril.SecurityTests.Communication;

public sealed class WorkstreamECommsPushAiSecurityTests
{
    [Fact]
    public async Task VerifiedChatAndNotificationsRoutes_RequireConfirmedIdentity_AndWirePushOrchestrationFailClosed()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=offline_check;Username=unused;Password=unused",
            ["ConnectionStrings:AndrilMessagingRuntime"] = "Host=127.0.0.1;Port=5432;Database=offline_check;Username=andril_chat_runtime;Password=unused",
            ["ConnectionStrings:AndrilMessagingGrantIssuer"] = "Host=127.0.0.1;Port=5432;Database=offline_check;Username=andril_chat_grant_issuer;Password=unused",
            ["Communication:Chat:Enabled"] = "true",
            ["Communication:Chat:RealtimeEnabled"] = "true",
            ["Notifications:EnablePersistence"] = "true",
            ["Notifications:EnablePushDeviceTokens"] = "true"
        });

        builder.Services.AddAuthentication("TestScheme")
            .AddScheme<AuthenticationSchemeOptions, DenyByDefaultTestAuthHandler>("TestScheme", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddDbContext<AccountsDbContext>(options =>
            options.UseNpgsql("Host=127.0.0.1;Port=5432;Database=offline_check;Username=unused;Password=unused"));
        builder.Services.AddScoped<IAccountService, DenyByDefaultAccountService>();
        builder.Services.AddNotifications();
        builder.Services.AddVerifiedCommunicationChatRuntime(builder.Configuration);
        builder.Services.AddVerifiedNotificationsRuntime(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedCommunicationChatRuntime();
        app.MapVerifiedNotificationsRuntime();
        await app.StartAsync();

        var endpointDataSource = app.Services.GetRequiredService<EndpointDataSource>();
        var chatAndPushEndpoints = endpointDataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e =>
                e.RoutePattern.RawText is { } raw &&
                (raw.Contains("/api/v1/communication/chat", StringComparison.Ordinal)
                 || raw.Contains("/hubs/chat", StringComparison.Ordinal)
                 || raw.Contains("/api/v1/notifications/", StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(chatAndPushEndpoints);
        Assert.Contains(chatAndPushEndpoints, e => e.RoutePattern.RawText!.Contains("/hubs/chat", StringComparison.Ordinal));
        Assert.Contains(chatAndPushEndpoints, e => e.RoutePattern.RawText!.Contains("/devices", StringComparison.Ordinal));

        foreach (var endpoint in chatAndPushEndpoints)
        {
            Assert.Contains(endpoint.Metadata, m => m.GetType().Name == "ConfirmedIdentityRequired");
        }

        // Verify fail-closed push orchestration + device store registration when persistence flags are active.
        using (var scope = app.Services.CreateScope())
        {
            Assert.NotNull(scope.ServiceProvider.GetService<NotificationPushOrchestrationService>());
            Assert.IsType<DenyAllNotificationPushSender>(scope.ServiceProvider.GetRequiredService<INotificationPushSender>());
            Assert.NotNull(scope.ServiceProvider.GetService<INotificationDeviceTokenLifecycle>());
            Assert.NotNull(scope.ServiceProvider.GetService<INotificationDeviceRegistrationAccessReader>());
        }

        var client = app.GetTestClient();
        var unauthChatResponse = await client.GetAsync("/api/v1/communication/chat/conversations/" + Guid.NewGuid() + "/messages");
        Assert.True(unauthChatResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        var unauthHubResponse = await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", content: null);
        Assert.True(unauthHubResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        var unauthDeviceResponse = await client.PostAsync(
            "/api/v1/notifications/social/devices",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.True(unauthDeviceResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        var unauthPrefsResponse = await client.GetAsync("/api/v1/notifications/social/preferences");
        Assert.True(unauthPrefsResponse.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        using (var scope = app.Services.CreateScope())
        {
            Assert.IsType<Andril.Persistence.Repositories.Communication.PostgresNotificationChannelPreferenceStore>(
                scope.ServiceProvider.GetRequiredService<INotificationChannelPreferenceReader>());
            Assert.IsType<Andril.Persistence.Repositories.Communication.PostgresNotificationChannelPreferenceStore>(
                scope.ServiceProvider.GetRequiredService<INotificationChannelPreferenceWriter>());
            Assert.IsType<Andril.Persistence.Repositories.Communication.PostgresNotificationEventPublisher>(
                scope.ServiceProvider.GetRequiredService<INotificationEventPublisher>());
        }

        // B04-T22: MoodTone continues failing closed across all modules without approved Social vocabulary.
        var conversationId = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Learning, conversationId, "hi", "calm"));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Hobbies, conversationId, "hi", "playful"));
        Assert.Throws<ArgumentException>(() => ChatTextMessageDraft.Create(ChatModule.Social, conversationId, "hi", "romantic"));
    }

    [Fact]
    public void LiveKitCallingReadiness_FailsClosedByDefault_RejectsPlaceholders_AndHidesSecrets()
    {
        var emptyReport = LiveKitReadinessInspector.Inspect(new ConfigurationBuilder().Build());
        Assert.False(emptyReport.Enabled);
        Assert.False(emptyReport.Configured);
        Assert.Equal("fail_closed_disabled", emptyReport.ReadinessState);

        var placeholderConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveKit:Enabled"] = "true",
                ["Communication:LiveKit:ApiEndpoint"] = "https://rtc.andril.example/",
                ["Communication:LiveKit:RtcEndpoint"] = "wss://rtc.andril.example/",
                ["Communication:LiveKit:ApiKey"] = "replace-me",
                ["Communication:LiveKit:ApiSecret"] = "short"
            })
            .Build();
        var placeholderReport = LiveKitReadinessInspector.Inspect(placeholderConfig);
        Assert.True(placeholderReport.Enabled);
        Assert.False(placeholderReport.Configured);
        Assert.Equal("blocked_invalid_configuration", placeholderReport.ReadinessState);

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveKit:Enabled"] = "true",
                ["Communication:LiveKit:ApiEndpoint"] = "https://rtc.andril.example/",
                ["Communication:LiveKit:RtcEndpoint"] = "wss://rtc.andril.example/",
                ["Communication:LiveKit:ApiKey"] = "LKAPI_SYNTHETIC_KEY_01",
                ["Communication:LiveKit:ApiSecret"] = "SYNTHETIC_LIVEKIT_SECRET_AT_LEAST_32_BYTES_LONG_0123456789"
            })
            .Build();
        var validReport = LiveKitReadinessInspector.Inspect(validConfig);
        Assert.True(validReport.Configured);
        Assert.Equal("ready_configured", validReport.ReadinessState);
        Assert.Null(validReport.BlockingReason);

        var optionsString = new LiveKitCallingOptions
        {
            ApiKey = "sensitive-key",
            ApiSecret = "sensitive-secret-value-over-32-bytes"
        }.ToString();
        Assert.DoesNotContain("sensitive", optionsString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AiProviderReadiness_FailsClosedByDefault_Enforces500GraphemeLimit_AndWiresHardenedHttpClientWhenValid()
    {
        var emptyReport = AiProviderReadinessInspector.Inspect(new ConfigurationBuilder().Build());
        Assert.False(emptyReport.Enabled);
        Assert.False(emptyReport.Configured);
        Assert.Equal("fail_closed_disabled", emptyReport.ReadinessState);

        var emptyServices = new ServiceCollection();
        emptyServices.AddVerifiedAiProviderHttpClient(new ConfigurationBuilder().Build());
        using (var emptyProvider = emptyServices.BuildServiceProvider())
        {
            Assert.Null(emptyProvider.GetService<IHttpClientFactory>());
        }

        // B04-T25: 500 Unicode text element cap remains identical regardless of tier.
        Assert.Equal(500, AiPrototypeLimits.MaxUserTextElements);
        var tooLongDto = new AiChatSubmissionRequest(Guid.NewGuid(), new string('a', 501));
        Assert.False(Validator.TryValidateObject(tooLongDto, new ValidationContext(tooLongDto), new List<ValidationResult>(), validateAllProperties: true));
        var validLengthDto = new AiChatSubmissionRequest(Guid.NewGuid(), new string('a', 500));
        Assert.True(Validator.TryValidateObject(validLengthDto, new ValidationContext(validLengthDto), new List<ValidationResult>(), validateAllProperties: true));

        // Valid provider config registers hardened IHttpClientFactory client ("OpenAiResponses") without secrets in ToString().
        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Provider:Enabled"] = "true",
                ["Ai:Provider:Provider"] = "OpenAiResponses",
                ["Ai:Provider:ApiKey"] = "sk_test_synthetic_valid_key_value_012345",
                ["Ai:Provider:OperationTimeoutSeconds"] = "25"
            })
            .Build();
        var validReport = AiProviderReadinessInspector.Inspect(validConfig);
        Assert.True(validReport.Configured);
        Assert.Equal("ready_configured", validReport.ReadinessState);

        var services = new ServiceCollection();
        services.AddVerifiedAiProviderHttpClient(validConfig);
        using var provider = services.BuildServiceProvider();
        var httpFactory = provider.GetRequiredService<IHttpClientFactory>();
        var client = httpFactory.CreateClient(AiExternalProviderOptions.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(25), client.Timeout);
        Assert.Empty(client.DefaultRequestHeaders);

        var redacted = new AiExternalProviderOptions { ApiKey = "secret-bearer-token" }.ToString();
        Assert.DoesNotContain("secret-bearer-token", redacted, StringComparison.Ordinal);

        // B05-T15: Configured AI provider wires OpenAiResponsesDispatchBoundary and OpenAiLearningResponseProvider
        // while still enforcing the 500-grapheme limit for both Free and Premium.
        var aiServices = new ServiceCollection();
        aiServices.AddSingleton<IConfiguration>(validConfig);
        aiServices.AddSingleton<IAiPrivacyNoticeGate>(new AllowAllAiPrivacyGate());
        aiServices.AddVerifiedLearningAiRuntime(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Learning:AiRuntime:Enabled"] = "true",
                ["Learning:AiRuntime:RuntimeRole"] = "learning_ai_role",
                ["Ai:Provider:Enabled"] = "true",
                ["Ai:Provider:Provider"] = "OpenAiResponses",
                ["Ai:Provider:ApiKey"] = "sk_test_synthetic_valid_key_value_012345"
            })
            .Build());
        using var aiProvider = aiServices.BuildServiceProvider();
        Assert.IsType<OpenAiResponsesDispatchBoundary>(aiProvider.GetRequiredService<IAiProviderDispatchBoundary>());
        var responseProvider = Assert.IsType<OpenAiLearningResponseProvider>(aiProvider.GetRequiredService<IAiResponseProvider>());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            responseProvider.GenerateAsync(new AiProviderPrompt(Andril.AI.ChatBox.AiModule.Learning, new string('x', 501))));
    }

    [Fact]
    public void LiveKitCallingClient_MintsParticipantToken_AndVerifiesSignedWebhook_WhileFailingClosedWhenTampered()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveKit:Enabled"] = "true",
                ["Communication:LiveKit:ApiEndpoint"] = "https://rtc.andril.example/",
                ["Communication:LiveKit:RtcEndpoint"] = "wss://rtc.andril.example/",
                ["Communication:LiveKit:ApiKey"] = "LKAPI_SYNTHETIC_KEY_01",
                ["Communication:LiveKit:ApiSecret"] = "SYNTHETIC_LIVEKIT_SECRET_AT_LEAST_32_BYTES_LONG_0123456789"
            })
            .Build();

        var services = new ServiceCollection();
        LiveKitCallingClient.AddHttpClient(services, config);
        using var sp = services.BuildServiceProvider();
        var client = new LiveKitCallingClient(sp.GetRequiredService<IHttpClientFactory>(), config);

        Assert.True(client.IsConfigured);
        var cred = client.IssueParticipantToken("room-1", "actor-1", "video");
        Assert.Equal("room-1", cred.RoomName);
        Assert.Equal("actor-1", cred.Identity);
        Assert.Equal(3, cred.Token.Split('.').Length);
        Assert.DoesNotContain(cred.Token, cred.ToString(), StringComparison.Ordinal);

        // Tampered or missing webhook authorization strictly fails closed:
        var body = System.Text.Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"event\":\"room_started\",\"room\":{\"name\":\"room-1\"}}");
        Assert.Null(client.VerifyWebhook(body, null));
        Assert.Null(client.VerifyWebhook(body, "Bearer invalid.jwt.token"));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing_exp")]
    [InlineData("expired")]
    [InlineData("wrong_algorithm")]
    [InlineData("wrong_issuer")]
    [InlineData("missing_hash")]
    [InlineData("wrong_hash")]
    [InlineData("invalid_body_shape")]
    public void LiveKitWebhookRequiresHs256IssuerAndFiniteLifetime(string variant)
    {
        const string apiKey = "test-livekit-key";
        const string secret = "SYNTHETIC_LIVEKIT_SECRET_AT_LEAST_32_BYTES_LONG_0123456789";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Communication:LiveKit:Enabled"] = "true",
                ["Communication:LiveKit:ApiEndpoint"] = "https://rtc.andril.example/",
                ["Communication:LiveKit:RtcEndpoint"] = "wss://rtc.andril.example/",
                ["Communication:LiveKit:ApiKey"] = apiKey,
                ["Communication:LiveKit:ApiSecret"] = secret
            })
            .Build();
        var services = new ServiceCollection();
        LiveKitCallingClient.AddHttpClient(services, config);
        using var sp = services.BuildServiceProvider();
        var client = new LiveKitCallingClient(sp.GetRequiredService<IHttpClientFactory>(), config);
        var body = Encoding.UTF8.GetBytes(variant == "invalid_body_shape"
            ? "[]"
            : "{\"id\":\"evt_1\",\"event\":\"room_started\",\"room\":{\"name\":\"room-1\"}}");
        var now = DateTime.UtcNow;
        var claims = new List<Claim>();
        if (variant != "missing_hash")
        {
            var digest = variant == "wrong_hash" ? new byte[32] : SHA256.HashData(body);
            claims.Add(new Claim("sha256", Convert.ToBase64String(digest)));
        }

        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
            variant == "wrong_algorithm" ? SecurityAlgorithms.HmacSha384 : SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(
            issuer: variant == "wrong_issuer" ? "foreign-issuer" : apiKey,
            claims: claims,
            notBefore: variant == "expired" ? now.AddMinutes(-2) : now.AddSeconds(-1),
            expires: variant == "missing_exp" ? null : variant == "expired" ? now.AddMinutes(-1) : now.AddMinutes(1),
            signingCredentials: credentials);
        var verified = client.VerifyWebhook(body, "Bearer " + new JwtSecurityTokenHandler().WriteToken(jwt));

        Assert.Equal(variant == "valid", verified is not null);
        if (verified is not null)
        {
            Assert.Equal("evt_1", verified.EventId);
            Assert.Equal("room-1", verified.RoomName);
        }
    }

    private sealed class AllowAllAiPrivacyGate : IAiPrivacyNoticeGate
    {
        public Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) =>
            Task.FromResult(AiPrivacyNoticeGateOutcome.Satisfied);
    }

    private sealed class DenyByDefaultAccountService : IAccountService
    {
        public Task<AccountDto?> GetMeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<AccountDto?>(null);

        public Task<AccountDto> InitializeAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unauthenticated offline test host.");
    }

    private sealed class DenyByDefaultTestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(AuthenticateResult.NoResult());
    }
}
