using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.Common.Accounts.Onboarding;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authorization.Admin;

public sealed class WorkstreamAAdminAndMfaSecurityTests
{
    [Fact]
    public async Task SupabaseCurrentMfaEvidenceReader_RequiresAal2FreshAmrVerifiedFactorAndActiveSession()
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var reader = CreateMfaReader(
            subject,
            sessionId,
            now,
            aal: "aal2",
            amrJson: $"[{{\"method\":\"totp\",\"timestamp\":{now.AddMinutes(-2).ToUnixTimeSeconds()}}}]",
            factorResult: SupabaseMfaFactorVerification.Verified,
            sessionValid: true);

        Assert.True(await reader.HasCurrentMfaAsync(subject));
    }

    [Fact]
    public async Task SupabaseCurrentMfaEvidenceReader_DeniesWhenSessionValidatorIsMissing()
    {
        var subject = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var reader = CreateMfaReader(
            subject, Guid.NewGuid(), now, "aal2",
            $"[{{\"method\":\"totp\",\"timestamp\":{now.AddSeconds(-30).ToUnixTimeSeconds()}}}]",
            SupabaseMfaFactorVerification.Verified, true,
            omitSessionValidator: true);

        Assert.False(await reader.HasCurrentMfaAsync(subject));
    }

    [Fact]
    public async Task BridgeAdminProviderSessionValidator_DeniesWithoutProviderSessionProjection()
    {
        var validator = new BridgeAdminProviderSessionValidator(TimeProvider.System);
        Assert.False(await validator.IsCurrentSessionActiveAsync(
            Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task SupabaseCurrentMfaEvidenceReader_DeniesSessionRevokedDuringFactorVerification()
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var session = new RevocableSessionValidator(subject, sessionId);
        var reader = CreateMfaReader(
            subject, sessionId, now, "aal2",
            $"[{{\"method\":\"totp\",\"timestamp\":{now.AddSeconds(-30).ToUnixTimeSeconds()}}}]",
            SupabaseMfaFactorVerification.Verified, true,
            sessionValidatorOverride: session,
            onFactorVerification: () => session.Valid = false);

        Assert.False(await reader.HasCurrentMfaAsync(subject));
    }

    [Theory]
    [InlineData("aal1", 120, SupabaseMfaFactorVerification.Verified, true)]
    [InlineData("aal2", 1200, SupabaseMfaFactorVerification.Verified, true)] // stale > 900s default
    [InlineData("aal2", -120, SupabaseMfaFactorVerification.Verified, true)] // future timestamp
    [InlineData("aal2", 120, SupabaseMfaFactorVerification.MissingOrUnverified, true)]
    [InlineData("aal2", 120, SupabaseMfaFactorVerification.Unavailable, true)]
    [InlineData("aal2", 120, SupabaseMfaFactorVerification.Verified, false)] // revoked provider session
    public async Task SupabaseCurrentMfaEvidenceReader_FailsClosedOnWeakStaleUnverifiedOrRevokedEvidence(
        string aal,
        int amrAgeSeconds,
        SupabaseMfaFactorVerification factorResult,
        bool sessionValid)
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var reader = CreateMfaReader(
            subject,
            sessionId,
            now,
            aal: aal,
            amrJson: $"[{{\"method\":\"totp\",\"timestamp\":{now.AddSeconds(-amrAgeSeconds).ToUnixTimeSeconds()}}}]",
            factorResult: factorResult,
            sessionValid: sessionValid,
            includeClientFakeHeader: true);

        Assert.False(await reader.HasCurrentMfaAsync(subject));
    }

    [Fact]
    public async Task SupabaseCurrentMfaEvidenceReader_RejectsPasswordOnlyAmrAndClientBooleanClaims()
    {
        var subject = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var reader = CreateMfaReader(
            subject,
            sessionId,
            now,
            aal: "aal2",
            amrJson: $"[{{\"method\":\"password\",\"timestamp\":{now.AddSeconds(-30).ToUnixTimeSeconds()}}}]",
            factorResult: SupabaseMfaFactorVerification.Verified,
            sessionValid: true,
            includeClientFakeHeader: true,
            extraClaim: new Claim("mfa_verified", "true"));

        Assert.False(await reader.HasCurrentMfaAsync(subject));
    }

    [Fact]
    public async Task HttpSupabaseMfaFactorVerifier_MatchesAmrAgainstVerifiedFactorsOnly()
    {
        var subject = Guid.NewGuid();
        var verifiedJson = $$"""
            {
              "id": "{{subject:D}}",
              "is_anonymous": false,
              "role": "authenticated",
              "aud": "authenticated",
              "email": "operator@andril.example",
              "email_confirmed_at": "2026-11-01T00:00:00Z",
              "factors": [
                { "id": "f-unverified", "factor_type": "webauthn", "status": "unverified" },
                { "id": "f-totp", "factor_type": "totp", "status": "verified" }
              ]
            }
            """;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SupabaseAuth:ProjectUrl"] = "https://andriltestref.supabase.co",
                ["SupabaseAuth:SigningAlgorithm"] = "ES256",
                ["SupabaseIdentity:PublishableKey"] = "sb_publishable_test_key_12345"
            })
            .Build();

        var verifier = new HttpSupabaseMfaFactorVerifier(
            new HttpClient(new StubHttpHandler(verifiedJson)),
            config,
            TimeProvider.System);

        Assert.Equal(
            SupabaseMfaFactorVerification.Verified,
            await verifier.VerifyVerifiedMfaFactorAsync(subject, "tok", ["totp"], CancellationToken.None));

        Assert.Equal(
            SupabaseMfaFactorVerification.MissingOrUnverified,
            await verifier.VerifyVerifiedMfaFactorAsync(subject, "tok", ["webauthn"], CancellationToken.None));
    }

    [Theory]
    [InlineData("admin.grant.issue", null, true)]
    [InlineData("admin.audit.read", null, true)]
    [InlineData("admin.audit.read", "hobbies", false)]
    [InlineData("hobbies.map.moderation", "hobbies", true)]
    [InlineData("hobbies.map.moderation", "social", false)]
    [InlineData("learning.catalogue.publish", "learning", true)]
    [InlineData("learning.catalogue.publish", "hobbies", false)]
    [InlineData("moderation.case.read", "social", true)]
    [InlineData("moderation.case.read", null, false)]
    [InlineData("arbitrary.unreviewed.perm", "hobbies", false)]
    public void ApprovedAdminPermissions_EnforceVocabularyAndExactScope(string permission, string? scope, bool expected)
    {
        Assert.Equal(expected, ApprovedAdminPermissions.IsApproved(permission, scope));
    }

    [Fact]
    public async Task AdminRuntime_RemainsDisabledAndFailClosedOnDefaultHost()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();

        Assert.IsType<DenyAllAdminPermissionReader>(scope.ServiceProvider.GetRequiredService<IAdminPermissionReader>());
        Assert.Null(scope.ServiceProvider.GetService<IAdminCurrentMfaEvidenceReader>());
        Assert.Null(scope.ServiceProvider.GetService<IAdminGrantMutationAuthority>());

        var endpoints = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints;
        Assert.DoesNotContain(endpoints, e => e.DisplayName?.Contains("/api/v1/admin/access-control", StringComparison.OrdinalIgnoreCase) == true);

        var client = factory.CreateClient();
        var grantsRes = await client.GetAsync("/api/v1/admin/access-control/audit");
        Assert.True(grantsRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound);
    }

    private static SupabaseCurrentMfaEvidenceReader CreateMfaReader(
        Guid subject,
        Guid sessionId,
        DateTimeOffset now,
        string aal,
        string amrJson,
        SupabaseMfaFactorVerification factorResult,
        bool sessionValid,
        bool includeClientFakeHeader = false,
        Claim? extraClaim = null,
        bool omitSessionValidator = false,
        IAdminProviderSessionValidator? sessionValidatorOverride = null,
        Action? onFactorVerification = null)
    {
        var claims = new List<Claim>
        {
            new("sub", subject.ToString("D")),
            new("role", "authenticated"),
            new("is_anonymous", "false"),
            new("session_id", sessionId.ToString("D")),
            new("exp", now.AddMinutes(10).ToUnixTimeSeconds().ToString()),
            new("aal", aal),
            new("amr", amrJson)
        };
        if (extraClaim is not null)
            claims.Add(extraClaim);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))
        };
        httpContext.Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "jwt-token").ToString();
        if (includeClientFakeHeader)
            httpContext.Request.Headers["X-Mfa-Verified"] = "true";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        return new SupabaseCurrentMfaEvidenceReader(
            new StubCurrentUser(subject),
            new StubOnboardingIdentity(subject),
            accessor,
            new StubFactorVerifier(factorResult, onFactorVerification),
            config,
            new FixedClock(now),
            omitSessionValidator ? null : sessionValidatorOverride ?? new StubSessionValidator(subject, sessionId, sessionValid));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubCurrentUser(Guid subject) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public string? Email => "op@andril.example";
        public string? Role => "authenticated";
    }

    private sealed class StubOnboardingIdentity(Guid subject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid target) => target == subject;
    }

    private sealed class StubFactorVerifier(SupabaseMfaFactorVerification result, Action? onVerify = null) : ISupabaseMfaFactorVerifier
    {
        public Task<SupabaseMfaFactorVerification> VerifyVerifiedMfaFactorAsync(
            Guid subject, string accessToken, IReadOnlyCollection<string> claimedAmrMethods, CancellationToken cancellationToken)
        {
            onVerify?.Invoke();
            return Task.FromResult(result);
        }
    }

    private sealed class RevocableSessionValidator(Guid subject, Guid session) : IAdminProviderSessionValidator
    {
        public bool Valid { get; set; } = true;
        public Task<bool> IsCurrentSessionActiveAsync(Guid s, Guid sid, CancellationToken cancellationToken) =>
            Task.FromResult(Valid && s == subject && sid == session);
    }

    private sealed class StubSessionValidator(Guid subject, Guid session, bool valid) : IAdminProviderSessionValidator
    {
        public Task<bool> IsCurrentSessionActiveAsync(Guid s, Guid sid, CancellationToken cancellationToken) =>
            Task.FromResult(valid && s == subject && sid == session);
    }

    private sealed class StubHttpHandler(string jsonBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json")
            });
    }
}
