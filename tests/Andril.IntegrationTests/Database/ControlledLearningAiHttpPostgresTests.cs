using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.AI.Services;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class ControlledLearningAiHttpPostgresTests
{
    private const string Root = ControlledLearningAiEndpoints.Root;
    private sealed class Policy : IAiPrivacyPolicyVersionSource
    {
        internal string? Version = "SYNTHETIC-HTTP-POLICY";
        public Task<string?> ReadCurrentVersionAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(Version); }
    }
    private sealed class Actor(LearningAiConversationPostgresFixture fixture) : IAiActorAuthorization
    {
        public Task<AiAuthorizedActor?> GetAuthorizedActorAsync(AiModule module, CancellationToken cancellationToken = default)
            => Task.FromResult<AiAuthorizedActor?>(module == AiModule.Learning ? fixture.Actor() : null);
    }
    private sealed class Provider : IAiResponseProvider
    {
        internal int Calls;
        public Task<AiProviderResponse> GenerateAsync(AiProviderPrompt prompt, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); Calls++; return Task.FromResult(new AiProviderResponse("PRIVATE-SYNTHETIC-HTTP-REPLY", true)); }
    }
    // Controlled test authority only: this is NOT a concrete production revocation guarantee.
    private sealed class SyntheticDispatch : IAiProviderDispatchBoundary
    {
        public async Task<AiProviderDispatchReceipt> DispatchAsync(AiProviderDispatchBinding binding, Func<CancellationToken, Task> send, CancellationToken cancellationToken = default)
        { await send(cancellationToken); return new(AiProviderDispatchOutcome.Sent); }
    }
    private sealed class Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new("sub", "CONTROLLED-SYNTHETIC-ONLY")], Scheme.Name)), Scheme.Name)));
    }
    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client => client;
        internal static async Task<Host> Create(LearningAiConversationPostgresFixture fixture, Policy policy, Provider provider, IAiProviderDispatchBoundary? dispatch = null)
        {
            var b = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            b.WebHost.UseTestServer(); b.Logging.ClearProviders();
            b.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, Authentication>("synthetic", _ => { });
            b.Services.AddAuthorization();
            b.Services.AddSingleton<IAiActorAuthorization>(new Actor(fixture));
            b.Services.AddSingleton<IAiPrivacyAcknowledgementRepository>(fixture.Acknowledgements(policy));
            b.Services.AddSingleton(new AiCoordinatedConversationResultService(fixture.ClassroomPrivacy(), fixture.Acknowledgements(policy),
                fixture.DispatchOperations(policy), fixture.Repository(), dispatch ?? new SyntheticDispatch(), provider));
            var app = b.Build(); app.UseControlledLearningAiPrivacy(); app.UseAuthentication(); app.UseAuthorization();
            app.MapControlledLearningAi(); await app.StartAsync(); return new(app, app.GetTestClient());
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.DisposeAsync(); }
    }

    [LocalPostgresFact]
    public async Task NoticeReadAcknowledgeRevokeAndStalePolicyUseRestrictedDurableRepository()
    {
        await using var f = await LearningAiConversationPostgresFixture.Create(); var policy = new Policy();
        await using var h = await Host.Create(f, policy, new Provider());
        var missing = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode); Assert.Contains("\"acknowledgement\":null", await missing.Content.ReadAsStringAsync());
        var saved = await h.Client.PostAsJsonAsync(Root + "/acknowledgement", new { operationId = Guid.NewGuid(), reviewedPolicyVersion = policy.Version });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode); Assert.True(saved.Headers.CacheControl?.NoStore);
        var stored = await f.Acknowledgements(policy).ReadAsync(f.Actor()); Assert.True(stored.State!.Acknowledged);
        var revoked = await h.Client.PostAsJsonAsync(Root + "/acknowledgement/revoke", new { operationId = Guid.NewGuid(), expectedRevision = stored.State.Revision });
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode); Assert.False((await f.Acknowledgements(policy).ReadAsync(f.Actor())).State!.Acknowledged);
        policy.Version = "NEW-SYNTHETIC-POLICY";
        var stale = await h.Client.PostAsJsonAsync(Root + "/acknowledgement", new { operationId = Guid.NewGuid(), reviewedPolicyVersion = "SYNTHETIC-HTTP-POLICY" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [LocalPostgresFact]
    public async Task SubmissionUsesAtomicResultBoundaryWithoutReleasingProviderTextOrReplayingDuplicate()
    {
        await using var f = await LearningAiConversationPostgresFixture.Create(); var policy = new Policy(); var provider = new Provider();
        await f.Acknowledgements(policy).AcknowledgeAsync(f.Actor(), policy.Version!, Guid.NewGuid(), null);
        var operation = Guid.NewGuid(); var conversation = await f.Repository().CreateWithUserMessageAsync(f.Actor(), operation, "synthetic request");
        await using var h = await Host.Create(f, policy, provider);
        var response = await h.Client.PostAsJsonAsync(Root + $"/conversations/{conversation.ConversationId}/messages", new { operationId = operation, text = "synthetic request" });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode); Assert.Empty(await response.Content.ReadAsStringAsync());
        var messages = await f.Repository().ReadRecentMessagesAsync(f.Actor(), conversation.ConversationId, 10);
        Assert.Equal(2, messages.Count); Assert.Equal("PRIVATE-SYNTHETIC-HTTP-REPLY", messages[1].Text);
        var duplicate = await h.Client.PostAsJsonAsync(Root + $"/conversations/{conversation.ConversationId}/messages", new { operationId = operation, text = "synthetic request" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode); Assert.Equal(1, provider.Calls);
        Assert.Equal(2, (await f.Repository().ReadRecentMessagesAsync(f.Actor(), conversation.ConversationId, 10)).Count);
    }

    [LocalPostgresFact]
    public async Task MissingTransportGuaranteeNeverDispatchesOrPersistsAssistantMessage()
    {
        await using var f = await LearningAiConversationPostgresFixture.Create(); var policy = new Policy(); var provider = new Provider();
        await f.Acknowledgements(policy).AcknowledgeAsync(f.Actor(), policy.Version!, Guid.NewGuid(), null);
        var operation = Guid.NewGuid(); var conversation = await f.Repository().CreateWithUserMessageAsync(f.Actor(), operation, "synthetic request");
        await using var h = await Host.Create(f, policy, provider, new UnavailableAiProviderDispatchBoundary());
        var response = await h.Client.PostAsJsonAsync(Root + $"/conversations/{conversation.ConversationId}/messages", new { operationId = operation, text = "synthetic request" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); Assert.Equal(0, provider.Calls);
        Assert.Single(await f.Repository().ReadRecentMessagesAsync(f.Actor(), conversation.ConversationId, 10));
    }
}
