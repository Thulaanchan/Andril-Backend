using System.Security.Claims;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.Accounts;
using Andril.Persistence.Repositories.Economy.Authority;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authentication;

public sealed class AccountLifecycleAndPrivacyRuntimeTests
{
    [Fact]
    public void OptInWorkstreamCRuntimes_RemainDisabledByDefault()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        services.AddVerifiedAccountSessions(config);
        services.AddVerifiedAccountLifecycle(config);
        services.AddVerifiedAccountPrivacyAndLocations(config);

        var checker = services.BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();
        Assert.False(checker.IsService(typeof(PostgresModuleLifecycleRuntimeStore)));
        Assert.False(checker.IsService(typeof(IModuleLifecycleStore)));
        Assert.False(checker.IsService(typeof(IUserPrivacySettingsService)));
        Assert.False(checker.IsService(typeof(IProfileLocationRepository)));
    }

    [Fact]
    public void AddSupabaseIdentityVerification_DoesNotTreatLoopbackFlagAsProductionDevelopment()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("SupabaseAuth:AllowLoopbackQaIssuer", "true"),
            new("SupabaseAuth:SigningAlgorithm", "ES256"),
            new("SupabaseAuth:Audience", "authenticated"),
            new("SupabaseAuth:ProjectUrl", "http://127.0.0.1:15431/"),
            new("ConnectionStrings:FinancialSessionAuthority", "Host=127.0.0.1;Database=andril;Username=reader"),
            new("FinancialAuthority:ProviderSessionProjection", "andril_security_authority.read_session"),
            new("FinancialAuthority:ProviderIssuer", "http://127.0.0.1:15431")
        ]).Build();

        var prodServices = new ServiceCollection();
        prodServices.AddSupabaseIdentityVerification(config, isDevelopment: false);
        Assert.DoesNotContain(prodServices, d => d.ServiceType == typeof(IProviderCurrentSessionReader));

        var devServices = new ServiceCollection();
        devServices.AddSupabaseIdentityVerification(config, isDevelopment: true);
        Assert.Contains(devServices, d => d.ServiceType == typeof(IProviderCurrentSessionReader));
    }

    [Fact]
    public void TryReadSessionClaims_RejectsMissingSessionExpiredTokenAndUnconfirmedIdentity()
    {
        var subject = Guid.NewGuid();
        var session = Guid.NewGuid();
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var ctx = new DefaultHttpContext();

        // Missing auth -> 401
        Assert.False(AccountSessionRuntimeExtensions.TryReadSessionClaims(
            ctx, new FakeUser(subject, false), new FakeIdentity(subject), clock, out _, out _, out var code1));
        Assert.Equal(StatusCodes.Status401Unauthorized, code1);

        // Unconfirmed -> 403
        Assert.False(AccountSessionRuntimeExtensions.TryReadSessionClaims(
            ctx, new FakeUser(subject, true), new FakeIdentity(Guid.NewGuid()), clock, out _, out _, out var code2));
        Assert.Equal(StatusCodes.Status403Forbidden, code2);

        // Missing session_id -> 401
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", subject.ToString())], "Test"));
        Assert.False(AccountSessionRuntimeExtensions.TryReadSessionClaims(
            ctx, new FakeUser(subject, true), new FakeIdentity(subject), clock, out _, out _, out var code3));
        Assert.Equal(StatusCodes.Status401Unauthorized, code3);

        // Expired token -> 401
        var expired = clock.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds().ToString();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("session_id", session.ToString()), new Claim("exp", expired)], "Test"));
        Assert.False(AccountSessionRuntimeExtensions.TryReadSessionClaims(
            ctx, new FakeUser(subject, true), new FakeIdentity(subject), clock, out _, out _, out var code4));
        Assert.Equal(StatusCodes.Status401Unauthorized, code4);

        // Valid future token -> 200
        var validExp = clock.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds().ToString();
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("session_id", session.ToString()), new Claim("exp", validExp)], "Test"));
        Assert.True(AccountSessionRuntimeExtensions.TryReadSessionClaims(
            ctx, new FakeUser(subject, true), new FakeIdentity(subject), clock, out var outSub, out var outSess, out var code5));
        Assert.Equal(StatusCodes.Status200OK, code5);
        Assert.Equal(subject, outSub);
        Assert.Equal(session, outSess);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeUser(Guid? id, bool authed) : ICurrentUser
    {
        public bool IsAuthenticated => authed;
        public Guid? UserId => id;
    }

    private sealed class FakeIdentity(Guid confirmedSubject) : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid userId) => userId != Guid.Empty && userId == confirmedSubject;
    }
}
