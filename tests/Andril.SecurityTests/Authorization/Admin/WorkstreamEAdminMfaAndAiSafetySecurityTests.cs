using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Learning;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Learning.Entities;
using Andril.Learning.Interfaces;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
}
