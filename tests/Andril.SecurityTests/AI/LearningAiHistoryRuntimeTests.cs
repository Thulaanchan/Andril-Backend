using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.AI.ChatBox;
using Andril.AI.DTOs;
using Andril.AI.Interfaces;
using Andril.AI.Services;
using Andril.API.Extensions;
using Andril.API.Integrations.AI;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.AI;

public sealed class LearningAiHistoryRuntimeTests
{
    private const string Root = ControlledLearningAiEndpoints.Root + "/conversations";
    private sealed class State : IAiActorAuthorization, IAiPrivacyNoticeGate, IAiPrivateHistoryRepository
    {
        internal AiAuthorizedActor? Actor = new(Guid.NewGuid(), Guid.NewGuid(), AiModule.Learning);
        internal AiPrivacyNoticeGateOutcome Privacy = AiPrivacyNoticeGateOutcome.Satisfied;
        internal bool RevokeDuringRead, Throw;
        internal int Reads;
        internal readonly Guid Conversation = Guid.NewGuid();
        public Task<AiAuthorizedActor?> GetAuthorizedActorAsync(AiModule module, CancellationToken cancellationToken = default) => Task.FromResult(Actor);
        public Task<AiPrivacyNoticeGateOutcome> EvaluateAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default) => Task.FromResult(Privacy);
        public Task<AiPrivateHistoryResult> ReadAsync(AiAuthorizedActor actor, Guid? id, int limit, bool messages, CancellationToken cancellationToken = default)
        {
            Reads++; if (Throw) throw new InvalidOperationException("PRIVATE-STORAGE-PAYLOAD");
            if (RevokeDuringRead) Privacy = AiPrivacyNoticeGateOutcome.ConsentRequired;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new AiPrivateHistoryResult(AiPrivateHistoryOutcome.Available,
                new AiHistoryPage<AiConversationSummary>([new(Conversation, now, now, now.AddDays(14))]),
                messages ? new AiHistoryPage<AiHistoryMessage>([new(Guid.NewGuid(), "user", "PRIVATE-HISTORY-TEXT", now)]) : null));
        }
    }
    private sealed class Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers.Authorization.ToString() == "Bearer SYNTHETIC-ONLY"
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new("sub", "SYNTHETIC-ONLY")], Scheme.Name)), Scheme.Name))
            : AuthenticateResult.NoResult());
    }
    private sealed class Host(WebApplication app, HttpClient client, State state) : IAsyncDisposable
    {
        internal HttpClient Client => client; internal State State => state;
        internal static async Task<Host> Create(bool authenticated = true)
        {
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            b.WebHost.UseTestServer(); b.Logging.ClearProviders(); b.Services.AddControlledLearningAiOpenApi();
            b.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, Authentication>("synthetic", _ => { }); b.Services.AddAuthorization();
            var state = new State(); b.Services.AddSingleton<IAiPrivateHistoryRepository>(state);
            b.Services.AddSingleton(new AiPrivacyNoticeGuard(state, state));
            var app = b.Build(); app.UseControlledLearningAiPrivacy(); app.UseAuthentication(); app.UseAuthorization();
            app.MapControlledLearningAiHistory(); app.MapOpenApi(); await app.StartAsync(); var client = app.GetTestClient();
            if (authenticated) client.DefaultRequestHeaders.Authorization = new("Bearer", "SYNTHETIC-ONLY");
            return new(app, client, state);
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.DisposeAsync(); }
    }

    [Fact] public void DefaultConfigurationAddsNoAiRuntimeServices()
    {
        var services = new ServiceCollection(); services.AddVerifiedLearningAiHistory(new ConfigurationBuilder().Build()); Assert.Empty(services);
    }
    [Fact] public void EnabledCompositionRequiresRoleAndCurrentPrivacyAuthority()
    {
        var services = new ServiceCollection();
        IConfiguration Config(string? role) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Learning:AiHistory:Enabled"] = "true", ["Learning:AiHistory:RuntimeRole"] = role }).Build();
        Assert.Throws<InvalidOperationException>(() => services.AddVerifiedLearningAiHistory(Config(null)));
        Assert.Throws<InvalidOperationException>(() => services.AddVerifiedLearningAiHistory(Config("synthetic_read_role")));
        services.AddSingleton<IAiPrivacyNoticeGate>(new State()); services.AddVerifiedLearningAiHistory(Config("synthetic_read_role"));
        Assert.Contains(services, d => d.ServiceType == typeof(IAiPrivateHistoryRepository));
        Assert.Contains(services, d => d.ServiceType == typeof(IAiActorAuthorization) && d.ImplementationType == typeof(AccountBackedAiActorAuthorization));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IAiResponseProvider) || d.ServiceType == typeof(IAiProviderDispatchBoundary) ||
            d.ServiceType == typeof(IAiConversationRepository) || d.ServiceType == typeof(IAiOperationRepository));
    }
    [Fact] public async Task AnonymousHistoryIsChallengedAndNotCached()
    {
        await using var h = await Host.Create(false); var r = await h.Client.GetAsync(Root + "?limit=10");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode); Assert.True(r.Headers.CacheControl?.NoStore); Assert.Equal(0, h.State.Reads);
    }
    [Theory] [InlineData(0)] [InlineData(101)]
    public async Task InvalidReadLimitsDoNotQueryPrivateStorage(int limit)
    {
        await using var h = await Host.Create(); var r = await h.Client.GetAsync(Root + "?limit=" + limit);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode); Assert.Equal(0, h.State.Reads);
    }
    [Theory] [InlineData(AiPrivacyNoticeGateOutcome.ConsentRequired)] [InlineData(AiPrivacyNoticeGateOutcome.NoticeRequired)] [InlineData(AiPrivacyNoticeGateOutcome.Denied)]
    public async Task MissingCurrentConsentDeniesHistory(AiPrivacyNoticeGateOutcome outcome)
    {
        await using var h = await Host.Create(); h.State.Privacy = outcome;
        var r = await h.Client.GetAsync(Root + $"/{h.State.Conversation}/messages?limit=10");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode); Assert.Equal(0, h.State.Reads);
        Assert.DoesNotContain("PRIVATE-HISTORY-TEXT", await r.Content.ReadAsStringAsync());
    }
    [Fact] public async Task ConsentRevocationBeforeReleaseWithholdsMessages()
    {
        await using var h = await Host.Create(); h.State.RevokeDuringRead = true;
        var r = await h.Client.GetAsync(Root + $"/{h.State.Conversation}/messages?limit=10");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode); Assert.Equal(1, h.State.Reads);
        Assert.DoesNotContain("PRIVATE-HISTORY-TEXT", await r.Content.ReadAsStringAsync());
    }
    [Theory] [InlineData(AiModule.Hobbies)] [InlineData(AiModule.Social)]
    public async Task OtherModuleActorsCannotReadLearningHistory(AiModule module)
    {
        await using var h = await Host.Create(); h.State.Actor = h.State.Actor! with { Module = module };
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync(Root + "?limit=10")).StatusCode); Assert.Equal(0, h.State.Reads);
    }
    [Fact] public async Task HistoryAndOpenApiExposeOnlyFrontendProjections()
    {
        await using var h = await Host.Create();
        Assert.Equal(HttpStatusCode.OK, (await h.Client.GetAsync(Root + "?limit=10")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Client.GetAsync(Root + "/" + h.State.Conversation)).StatusCode);
        var r = await h.Client.GetAsync(Root + $"/{h.State.Conversation}/messages?limit=10");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode); Assert.True(r.Headers.CacheControl?.NoStore);
        var body = await r.Content.ReadAsStringAsync(); Assert.Contains("PRIVATE-HISTORY-TEXT", body);
        Assert.DoesNotContain("accountId", body); Assert.DoesNotContain("moduleProfileId", body); Assert.DoesNotContain("operationId", body);
        using var json = System.Text.Json.JsonDocument.Parse(await h.Client.GetStringAsync("/openapi/v1.json"));
        var paths = json.RootElement.GetProperty("paths"); Assert.Equal(3, paths.EnumerateObject().Count());
        Assert.True(paths.GetProperty(Root + "/{conversationId}/messages").TryGetProperty("get", out _));
    }
    [Fact] public async Task StorageFailureIsUnavailableWithoutPrivateErrorPayload()
    {
        await using var h = await Host.Create(); h.State.Throw = true;
        var r = await h.Client.GetAsync(Root + "?limit=10"); Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.DoesNotContain("PRIVATE-STORAGE-PAYLOAD", await r.Content.ReadAsStringAsync());
    }
}
