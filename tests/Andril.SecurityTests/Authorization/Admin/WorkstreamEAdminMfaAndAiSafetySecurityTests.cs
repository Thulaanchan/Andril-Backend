using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Learning;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Persistence.Repositories.Moderation;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class WorkstreamEAdminMfaAndAiSafetySecurityTests
{
    [Fact]
    public async Task BridgeAdminProviderSessionValidator_And_MfaReader_FailClosedWhenSessionValidatorMissingOrRevokedMidFlight()
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();

        var nullBridge = new BridgeAdminProviderSessionValidator(null!);
        Assert.False(await nullBridge.IsCurrentSessionActiveAsync(subject, sessionId, CancellationToken.None));

        var httpAccessor = CreateHttpContextAccessor(subject, sessionId, "aal2", DateTimeOffset.UtcNow.AddMinutes(-1));
        var readerWithoutValidator = new SupabaseCurrentMfaEvidenceReader(
            new StubCurrentUser(subject),
            new StubOnboardingIdentity(subject),
            httpAccessor,
            new StubFactorVerifier(SupabaseMfaFactorVerification.Verified),
            new ConfigurationBuilder().Build(),
            TimeProvider.System,
            sessionValidator: null);
        Assert.False(await readerWithoutValidator.HasCurrentMfaAsync(subject));

        var callCount = 0;
        var midFlightRevokedValidator = new DelegateSessionValidator((_, _, _) =>
        {
            callCount++;
            return Task.FromResult(callCount == 1);
        });
        var readerWithRevokedValidator = new SupabaseCurrentMfaEvidenceReader(
            new StubCurrentUser(subject),
            new StubOnboardingIdentity(subject),
            httpAccessor,
            new StubFactorVerifier(SupabaseMfaFactorVerification.Verified),
            new ConfigurationBuilder().Build(),
            TimeProvider.System,
            midFlightRevokedValidator);
        Assert.False(await readerWithRevokedValidator.HasCurrentMfaAsync(subject));
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task BridgeAdminProviderSessionValidator_RequiresActiveOwnedSession()
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var provider = new ActiveProviderSessionReader();
        var ownedSessionActive = true;
        var bridge = new BridgeAdminProviderSessionValidator(TimeProvider.System, provider,
            (owner, session, _) => Task.FromResult(ownedSessionActive && owner == subject && session == sessionId));
        var unwiredBridge = new BridgeAdminProviderSessionValidator(TimeProvider.System, provider);

        Assert.True(await bridge.IsCurrentSessionActiveAsync(subject, sessionId, CancellationToken.None));
        ownedSessionActive = false;
        Assert.False(await bridge.IsCurrentSessionActiveAsync(subject, sessionId, CancellationToken.None));
        Assert.False(await unwiredBridge.IsCurrentSessionActiveAsync(subject, sessionId, CancellationToken.None));
    }

    private sealed class ActiveProviderSessionReader : IProviderCurrentSessionReader
    {
        public Task<ProviderCurrentSession> ReadAsync(Guid subject, Guid session, CancellationToken token) =>
            Task.FromResult(new ProviderCurrentSession(subject, session, true, null, "current"));
    }

    [Fact]
    public async Task LearningCatalogueCurationAuthority_FailsClosedWhenMfaReaderIsNull()
    {
        var subject = Guid.NewGuid();
        var authority = new AdminPermissionBackedLearningCatalogueCurationAuthority(
            new StubCurrentUser(subject),
            new StubOnboardingIdentity(subject),
            new AllowAllAdminReader(),
            "learning.catalogue.publish",
            mfa: null);

        var categoryId = Guid.NewGuid();
        var pub = new LearningCataloguePublication(
            Guid.NewGuid(),
            "PROD-CAT-2026-02",
            [new LearningCatalogueCategory(categoryId, "Science")],
            [new LearningCatalogueSkill(Guid.NewGuid(), categoryId, "Physics", true, LearningSkillCatalogueStatus.Active)]);

        var executed = false;
        var outcome = await authority.WithAuthorizedPublicationAsync(
            Guid.NewGuid(),
            pub,
            _ => { executed = true; return Task.FromResult(LearningCatalogueOutcome.Available); });

        Assert.Equal(LearningCatalogueOutcome.Denied, outcome);
        Assert.False(executed);
    }

    [Fact]
    public async Task AdminAiSafetyEndpoints_ExposePendingFlagsRoute_AndRequireConfirmedAuth()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=unused;Username=nobody;Password=nobody",
            ["AiSafety:AdminReview:Enabled"] = "true"
        });
        builder.Services.AddAuthentication().AddJwtBearer();
        builder.Services.AddAdminModuleAuthorization();
        builder.Services.AddVerifiedAdminAiSafetyRuntime(builder.Configuration, isDevelopment: true);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedAdminAiSafetyRuntime();
        await app.StartAsync();

        var client = app.GetTestClient();
        var flagsResponse = await client.GetAsync("/api/v1/admin/ai-safety/flags?moduleScope=learning");
        Assert.Equal(HttpStatusCode.Unauthorized, flagsResponse.StatusCode);

        var decisionResponse = await client.PostAsync($"/api/v1/admin/ai-safety/flags/{Guid.NewGuid():D}/decisions", null);
        Assert.Equal(HttpStatusCode.Unauthorized, decisionResponse.StatusCode);
    }

    [Fact]
    public async Task Ad15AiSafetyFlagLookupAndDecision_EnforcesAuthMfaScopeRevisionReplayConcurrencyAndRedaction()
    {
        var subject = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var flagId = Guid.NewGuid();
        var missingFlagId = Guid.NewGuid();
        var mfaActive = true;
        var socialPermissionActive = true;
        var store = new InMemoryAd15Store(flagId, "social");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:AndrilAccounts"] = "Host=127.0.0.1;Port=5432;Database=unused;Username=nobody;Password=nobody",
            ["AiSafety:AdminReview:Enabled"] = "true"
        });
        builder.Services.AddAuthentication("Ad15Test")
            .AddScheme<AuthenticationSchemeOptions, Ad15TestAuthHandler>("Ad15Test", _ => { });
        builder.Services.AddAdminModuleAuthorization();
        builder.Services.AddVerifiedAdminAiSafetyRuntime(builder.Configuration, isDevelopment: true);
        builder.Services.Replace(ServiceDescriptor.Scoped<ICurrentUser>(_ => new StubCurrentUser(subject)));
        builder.Services.Replace(ServiceDescriptor.Scoped<IOnboardingIdentity>(_ => new StubOnboardingIdentity(subject)));
        builder.Services.Replace(ServiceDescriptor.Singleton<IAccountRepository>(new StubAccountRepo(subject)));
        builder.Services.Replace(ServiceDescriptor.Scoped<IAdminCurrentMfaEvidenceReader>(_ => new DelegateMfaReader(() => mfaActive)));
        builder.Services.Replace(ServiceDescriptor.Scoped<IAdminPermissionReader>(_ => new ScopedAdminReader((scope, perm) =>
            perm == AdminAiSafetyRuntimeExtensions.ReviewPermission && scope == "social" && socialPermissionActive)));
        builder.Services.Replace(ServiceDescriptor.Singleton<IAdminAiSafetyReviewStore>(store));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedAdminAiSafetyRuntime();
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", subject.ToString("D"));

        // 1. Authorized exact lookup (200, no-store, revision=1, redacted)
        var lookup = await client.GetAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}?moduleScope=social");
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
        Assert.Equal("no-store", lookup.Headers.CacheControl?.ToString());
        var lookupBody = await lookup.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(lookupBody))
        {
            Assert.Equal(flagId, doc.RootElement.GetProperty("flagId").GetGuid());
            Assert.Equal(1L, doc.RootElement.GetProperty("revision").GetInt64());
            Assert.Equal("PendingHumanReview", doc.RootElement.GetProperty("decisionStatus").GetString());
            Assert.False(doc.RootElement.TryGetProperty("actorAccountId", out _));
            Assert.False(doc.RootElement.TryGetProperty("conversationId", out _));
        }

        // 2. Cross-module & unknown flag denial
        var crossModule = await client.GetAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}?moduleScope=learning");
        Assert.Equal(HttpStatusCode.Forbidden, crossModule.StatusCode);
        var notFound = await client.GetAsync($"/api/v1/admin/ai-safety/flags/{missingFlagId:D}?moduleScope=social");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        // Missing expectedRevision must fail before reaching the legacy decision path.
        var missingRevision = await client.PostAsJsonAsync(
            $"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions",
            new { moduleScope = "social", decisionId = Guid.NewGuid(), outcome = "Cleared" });
        Assert.Equal(HttpStatusCode.BadRequest, missingRevision.StatusCode);
        Assert.Equal(0, store.AuditCount);

        // 3. Stale expectedRevision -> 409 Conflict
        var staleDecisionId = Guid.NewGuid();
        var staleResp = await client.PostAsJsonAsync(
            $"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions",
            new { moduleScope = "social", decisionId = staleDecisionId, outcome = "Cleared", expectedRevision = 99L });
        Assert.Equal(HttpStatusCode.Conflict, staleResp.StatusCode);

        // 4. Mismatched Idempotency-Key -> 400 BadRequest
        using (var badIdem = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions"))
        {
            badIdem.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            badIdem.Content = JsonContent.Create(new { moduleScope = "social", decisionId = Guid.NewGuid(), outcome = "Cleared", expectedRevision = 1L });
            var badResp = await client.SendAsync(badIdem);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // 5. Concurrent decisions: only one succeeds (200, revision=2), the other conflicts (409)
        var d1 = Guid.NewGuid();
        var d2 = Guid.NewGuid();
        var t1 = client.PostAsJsonAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions",
            new { moduleScope = "social", decisionId = d1, outcome = "ContentRemoved", expectedRevision = 1L });
        var t2 = client.PostAsJsonAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions",
            new { moduleScope = "social", decisionId = d2, outcome = "Cleared", expectedRevision = 1L });
        var concurrent = await Task.WhenAll(t1, t2);
        Assert.Single(concurrent, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(concurrent, r => r.StatusCode == HttpStatusCode.Conflict);
        var winner = concurrent.First(r => r.StatusCode == HttpStatusCode.OK);
        var winnerId = store.LastDecisionId;
        var winnerStatus = store.LastDecisionStatus!;
        Assert.Equal("no-store", winner.Headers.CacheControl?.ToString());

        // 6. Idempotent duplicate replay -> 200 without creating a second audit entry
        using (var replayReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions"))
        {
            replayReq.Headers.Add("Idempotency-Key", winnerId.ToString("D"));
            replayReq.Content = JsonContent.Create(new { moduleScope = "social", decisionId = winnerId, outcome = winnerStatus, expectedRevision = 1L });
            var replayResp = await client.SendAsync(replayReq);
            Assert.Equal(HttpStatusCode.OK, replayResp.StatusCode);
            Assert.Equal(1, store.AuditCount);
        }

        // 7. Revoked MFA or revoked permission -> 403 Forbidden
        mfaActive = false;
        var revokedMfa = await client.GetAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}?moduleScope=social");
        Assert.Equal(HttpStatusCode.Forbidden, revokedMfa.StatusCode);
        mfaActive = true;
        socialPermissionActive = false;
        var revokedPerm = await client.PostAsJsonAsync($"/api/v1/admin/ai-safety/flags/{flagId:D}/decisions",
            new { moduleScope = "social", decisionId = Guid.NewGuid(), outcome = "Cleared", expectedRevision = 2L });
        Assert.Equal(HttpStatusCode.Forbidden, revokedPerm.StatusCode);
    }

    private static HttpContextAccessor CreateHttpContextAccessor(
        Guid subject,
        Guid sessionId,
        string aal,
        DateTimeOffset amrTime)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "valid.token.value").ToString();
        var claims = new[]
        {
            new Claim("sub", subject.ToString("D")),
            new Claim("role", "authenticated"),
            new Claim("is_anonymous", "false"),
            new Claim("session_id", sessionId.ToString("D")),
            new Claim("exp", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString()),
            new Claim("aal", aal),
            new Claim("amr", $"[{{\"method\":\"totp\",\"timestamp\":{amrTime.ToUnixTimeSeconds()}}}]")
        };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        return new HttpContextAccessor { HttpContext = context };
    }

    private sealed class StubCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public string? Email => "admin@andril.example";
    }

    private sealed class StubOnboardingIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid userId) => userId == subject;
    }

    private sealed class StubFactorVerifier(SupabaseMfaFactorVerification result) : ISupabaseMfaFactorVerifier
    {
        public Task<SupabaseMfaFactorVerification> VerifyVerifiedMfaFactorAsync(
            Guid subject, string accessToken, IReadOnlyCollection<string> presentedMethods, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }

    private sealed class DelegateSessionValidator(
        Func<Guid, Guid, CancellationToken, Task<bool>> handler) : IAdminProviderSessionValidator
    {
        public Task<bool> IsCurrentSessionActiveAsync(Guid subject, Guid sessionId, CancellationToken cancellationToken) =>
            handler(subject, sessionId, cancellationToken);
    }

    private sealed class AllowAllAdminReader : IAdminPermissionReader
    {
        public Task<bool> HasPermissionAsync(string actorId, string permission, string? moduleScope = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class ScopedAdminReader(Func<string?, string, bool> check) : IAdminPermissionReader
    {
        public Task<bool> HasPermissionAsync(string actorId, string permission, string? moduleScope = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(check(moduleScope, permission));
    }

    private sealed class DelegateMfaReader(Func<bool> active) : IAdminCurrentMfaEvidenceReader
    {
        public Task<bool> HasCurrentMfaAsync(Guid subject, CancellationToken cancellationToken = default) =>
            Task.FromResult(active());
    }

    private sealed class StubAccountRepo(Guid subject) : IAccountRepository
    {
        private readonly Account _account = Account.Create(subject, DateTimeOffset.UtcNow);
        public Task<Account?> FindBySubjectAsync(Guid s, CancellationToken cancellationToken = default) =>
            Task.FromResult<Account?>(s == subject ? _account : null);
        public Task<Account?> FindByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Account?>(null);
        public Task<Account> GetOrCreateAsync(Guid s, DateTimeOffset now, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Ad15TestAuthHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var header) ||
                !Guid.TryParse(header.Parameter, out var subject))
                return Task.FromResult(AuthenticateResult.NoResult());
            var id = new ClaimsIdentity([
                new("sub", subject.ToString("D")),
                new("role", "authenticated"),
                new("is_anonymous", "false")
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), Scheme.Name)));
        }
    }

    private sealed class InMemoryAd15Store(Guid flagId, string module) : IAdminAiSafetyReviewStore
    {
        private readonly object _gate = new();
        private long _revision = 1;
        private string _status = "PendingHumanReview";
        private Guid? _decisionId;
        private Guid? _reviewerId;
        private DateTimeOffset? _decidedAt;
        public int AuditCount { get; private set; }
        public Guid LastDecisionId => _decisionId ?? Guid.Empty;
        public string? LastDecisionStatus => _status;

        public Task<IReadOnlyList<PostgresAiSafetyReviewGateway.AiSafetyPendingFlagSummary>> ListPendingFlagsAsync(
            Guid reviewerAccountId, string moduleScope, int limit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PostgresAiSafetyReviewGateway.AiSafetyPendingFlagSummary>>([]);

        public Task<PostgresAiSafetyReviewGateway.AiSafetyFlagDetailResult> GetFlagAsync(
            Guid reviewerAccountId, Guid id, string moduleScope, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (id != flagId || !string.Equals(moduleScope, module, StringComparison.Ordinal))
                    return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyFlagDetailResult("NotFound", null));
                return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyFlagDetailResult("Found",
                    new PostgresAiSafetyReviewGateway.AiSafetyFlagDetail(
                        flagId, module, 1, "SHA256:TEST", Guid.NewGuid(), _revision, _status, _decisionId, _decidedAt, DateTimeOffset.UtcNow)));
            }
        }

        public Task<PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult> RecordHumanDecisionAsync(
            Guid id, Guid reviewerAccountId, string moduleScope, Guid decisionId, string decisionStatus,
            long? expectedRevision = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (id != flagId || !string.Equals(moduleScope, module, StringComparison.Ordinal))
                    return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult("NotFound", id, null));
                if (_decisionId == decisionId && _reviewerId == reviewerAccountId && _status == decisionStatus)
                    return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult("Decided", id, _status, _revision, _decidedAt, _decisionId));
                if (_status != "PendingHumanReview" || (expectedRevision is not null && _revision != expectedRevision))
                    return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult("Conflict", id, _status, _revision, _decidedAt, _decisionId));
                _revision++;
                _status = decisionStatus;
                _decisionId = decisionId;
                _reviewerId = reviewerAccountId;
                _decidedAt = DateTimeOffset.UtcNow;
                AuditCount++;
                return Task.FromResult(new PostgresAiSafetyReviewGateway.AiSafetyHumanDecisionResult("Decided", id, _status, _revision, _decidedAt, _decisionId));
            }
        }
    }
}
