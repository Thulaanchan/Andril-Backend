using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Andril.AI.ChatBox;
using Andril.AI.Interfaces;
using Andril.API.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.AI;

public sealed class ControlledLearningAiEndpointTests
{
    private const string Root = ControlledLearningAiEndpoints.Root;
    private sealed class Authority : IAiActorAuthorization, IAiPrivacyAcknowledgementRepository
    {
        internal AiAuthorizedActor? Actor = new(Guid.NewGuid(), Guid.NewGuid(), AiModule.Learning);
        internal AiAcknowledgementOutcome Outcome = AiAcknowledgementOutcome.Available;
        internal bool RevokeDuringRead, Throw;
        internal int Reads, Writes;
        internal readonly AiAcknowledgementState State = new("SYNTHETIC-POLICY-ONLY", true, new(Guid.NewGuid(), 1));
        public Task<AiAuthorizedActor?> GetAuthorizedActorAsync(AiModule module, CancellationToken cancellationToken = default)
            => Task.FromResult(Actor);
        public Task<AiAcknowledgementResult> ReadAsync(AiAuthorizedActor actor, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Throw) throw new InvalidOperationException("PRIVATE_DATABASE_PAYLOAD");
            if (RevokeDuringRead) Actor = null;
            return Task.FromResult(new AiAcknowledgementResult(Outcome, State));
        }
        public Task<AiAcknowledgementResult> AcknowledgeAsync(AiAuthorizedActor actor, string reviewedPolicyVersion, Guid operationId,
            AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default)
        {
            Writes++;
            return Task.FromResult(new AiAcknowledgementResult(reviewedPolicyVersion == State.PolicyVersion ? Outcome : AiAcknowledgementOutcome.Conflict, State));
        }
        public Task<AiAcknowledgementResult> RevokeAsync(AiAuthorizedActor actor, Guid operationId,
            AiAcknowledgementRevision? expectedRevision, CancellationToken cancellationToken = default)
        {
            Writes++;
            return Task.FromResult(new AiAcknowledgementResult(Outcome, State with { Acknowledged = false }));
        }
    }
    private sealed class Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            Request.Headers.Authorization.ToString() == "Bearer SYNTHETIC-ONLY"
                ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new("sub", "synthetic")], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
    private sealed class Host(WebApplication app, HttpClient client, Authority authority) : IAsyncDisposable
    {
        internal HttpClient Client => client;
        internal Authority State => authority;
        internal static async Task<Host> Create(bool authenticated = true, bool dependencies = true, bool mapped = true)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
            builder.Services.AddAuthentication("synthetic").AddScheme<AuthenticationSchemeOptions, Authentication>("synthetic", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddControlledLearningAiOpenApi();
            var state = new Authority();
            if (dependencies)
            {
                builder.Services.AddSingleton<IAiActorAuthorization>(state);
                builder.Services.AddSingleton<IAiPrivacyAcknowledgementRepository>(state);
            }
            var app = builder.Build(); app.UseControlledLearningAiPrivacy(); app.UseAuthentication(); app.UseAuthorization();
            if (mapped) app.MapControlledLearningAi();
            app.MapOpenApi();
            await app.StartAsync(); var client = app.GetTestClient();
            if (authenticated) client.DefaultRequestHeaders.Authorization = new("Bearer", "SYNTHETIC-ONLY");
            return new(app, client, state);
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.DisposeAsync(); }
    }

    [Fact] public async Task RoutesAreAbsentWithoutExplicitPublication()
    {
        await using var h = await Host.Create(mapped: false);
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync(Root + "/acknowledgement")).StatusCode);
    }
    [Fact] public async Task OpenApiPublishesOnlyTheControlledLearningRoutesAndBearerRequirement()
    {
        await using var h = await Host.Create();
        var response = await h.Client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = json.RootElement.GetProperty("paths");
        Assert.Equal(4, paths.EnumerateObject().Count());
        Assert.True(paths.GetProperty(Root + "/acknowledgement").TryGetProperty("get", out _));
        Assert.True(paths.GetProperty(Root + "/acknowledgement").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty(Root + "/acknowledgement/revoke").TryGetProperty("post", out _));
        Assert.True(paths.TryGetProperty(Root + "/tools/{tool}", out _));
        Assert.True(paths.TryGetProperty(Root + "/conversations/{conversationId}/messages", out _));
        Assert.Equal("bearer", json.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("supabaseBearer").GetProperty("scheme").GetString());
        Assert.DoesNotContain("PRIVATE_DATABASE_PAYLOAD", json.RootElement.ToString());
    }
    [Fact] public async Task AnonymousRequestIsChallengedWithoutReadingEvidence()
    {
        await using var h = await Host.Create(authenticated: false);
        var response = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore); Assert.Equal(0, h.State.Reads);
    }
    [Fact] public async Task CurrentOwnerReadsAndRevokesWithoutProcessingPermission()
    {
        await using var h = await Host.Create();
        var read = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode); Assert.True(read.Headers.CacheControl?.NoStore);
        var revoke = await h.Client.PostAsJsonAsync(Root + "/acknowledgement/revoke", new { operationId = Guid.NewGuid(), expectedRevision = h.State.State.Revision });
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.Contains("\"acknowledged\":false", await revoke.Content.ReadAsStringAsync());
        Assert.Equal(1, h.State.Writes);
    }
    [Theory] [InlineData(AiModule.Hobbies)] [InlineData(AiModule.Social)]
    public async Task CrossModuleAuthorityCannotReachAcknowledgement(AiModule module)
    {
        await using var h = await Host.Create(); h.State.Actor = h.State.Actor! with { Module = module };
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.GetAsync(Root + "/acknowledgement")).StatusCode);
        Assert.Equal(0, h.State.Reads);
    }
    [Fact] public async Task RevocationBeforeReleaseWithholdsEvidence()
    {
        await using var h = await Host.Create(); h.State.RevokeDuringRead = true;
        var response = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain(h.State.State.PolicyVersion, await response.Content.ReadAsStringAsync());
    }
    [Theory] [InlineData(AiAcknowledgementOutcome.Denied,403)] [InlineData(AiAcknowledgementOutcome.Conflict,409)]
    [InlineData(AiAcknowledgementOutcome.CommitUnknown,409)] [InlineData(AiAcknowledgementOutcome.Unavailable,503)]
    public async Task NonSuccessfulOutcomesNeverDiscloseState(AiAcknowledgementOutcome outcome, int status)
    {
        await using var h = await Host.Create(); h.State.Outcome = outcome;
        var response = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(status, (int)response.StatusCode);
        Assert.DoesNotContain(h.State.State.PolicyVersion, await response.Content.ReadAsStringAsync());
    }
    [Fact] public async Task InfrastructureExceptionsAreConfidential()
    {
        await using var h = await Host.Create(); h.State.Throw = true;
        var response = await h.Client.GetAsync(Root + "/acknowledgement");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("PRIVATE_DATABASE_PAYLOAD", await response.Content.ReadAsStringAsync());
    }
    [Fact] public async Task MissingAuthoritiesFailClosed()
    {
        await using var h = await Host.Create(dependencies: false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await h.Client.GetAsync(Root + "/acknowledgement")).StatusCode);
    }
    [Fact] public async Task StalePolicyAndMalformedRevisionCannotBecomeAcknowledgement()
    {
        await using var h = await Host.Create();
        var stale = await h.Client.PostAsJsonAsync(Root + "/acknowledgement", new { operationId = Guid.NewGuid(), reviewedPolicyVersion = "STALE-SYNTHETIC", expectedRevision = h.State.State.Revision });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var malformed = await h.Client.PostAsJsonAsync(Root + "/acknowledgement", new { operationId = Guid.Empty, reviewedPolicyVersion = h.State.State.PolicyVersion });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode); Assert.Equal(1, h.State.Writes);
    }
    [Theory] [InlineData("search_classrooms",503)] [InlineData("discover_learning_partners",503)]
    [InlineData("join_classroom",400)] [InlineData("send_message",400)] [InlineData("read_diary",400)]
    public async Task ExactlyTwoReadOnlyToolsAreRecognizedWithoutInventingReaders(string tool, int status)
    {
        await using var h = await Host.Create();
        var response = await h.Client.PostAsJsonAsync(Root + "/tools/" + tool, new { query = "synthetic" });
        Assert.Equal(status, (int)response.StatusCode);
    }
    [Theory] [InlineData("accountId")] [InlineData("module")] [InlineData("consent")] [InlineData("premium")]
    public async Task ClientAuthorityFieldsAreRejected(string field)
    {
        await using var h = await Host.Create();
        using var body = new StringContent("{\"query\":\"synthetic\",\"" + field + "\":\"forged\"}", Encoding.UTF8, "application/json");
        var response = await h.Client.PostAsync(Root + "/tools/search_classrooms", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
    }
    [Theory] [InlineData(500,503)] [InlineData(501,400)]
    public async Task SubmissionLimitDoesNotDependOnPremiumClaims(int length, int status)
    {
        await using var h = await Host.Create();
        var response = await h.Client.PostAsJsonAsync(Root + "/conversations/" + Guid.NewGuid() + "/messages", new { operationId = Guid.NewGuid(), text = new string('x', length) });
        Assert.Equal(status, (int)response.StatusCode); Assert.Equal(0, h.State.Writes);
    }
}
