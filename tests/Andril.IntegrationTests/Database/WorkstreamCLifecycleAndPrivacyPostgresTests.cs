using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Lifecycle;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Privacy;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.IntegrationTests.Lifecycle;
using Andril.Persistence.Accounts;
using Andril.Persistence.Repositories.Common;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using ModuleNames = Andril.Common.Accounts.StarterModules.StarterModules;

namespace Andril.IntegrationTests.Database;

[Collection("ControlledLifecyclePostgreSQL")]
public sealed class WorkstreamCLifecycleAndPrivacyPostgresTests
{
    [LocalPostgresFact]
    public async Task PostgresModuleLifecycleRuntimeStore_ExecutesRealTransitionsAndEnforcesStandingAndCrossSubjectIsolation()
    {
        await using var fixture = await ControlledLifecycleDatabase.CreateAsync(age: 25, consent: true);
        await using var db = fixture.Open();
        var now = DateTimeOffset.UtcNow;

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({fixture.AccountId}, 'Active', 1, {now});
                """);
            await tx.CommitAsync();
        }

        var actor = new TestActor(fixture.Subject);
        var authority = new MutableOwnerAuthority(fixture.Subject);
        var store = new PostgresModuleLifecycleRuntimeStore(db, actor, fixture.Authority, authority);
        var lifecycle = new OfflineModuleLifecycleService(store);
        var nav = new ModuleNavigationService(actor, store);

        // Initial neverActivated
        var initial = await nav.ReadOwnStatusAsync(ModuleNames.Learning, CancellationToken.None);
        Assert.Equal(ModuleNavigationState.NeverActivated, initial.State);

        // Activate Learning -> revision 1
        var activateKey = Guid.NewGuid();
        var activated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Learning, activateKey, false, null, ModuleLifecycleOperation.Activate, new(fixture.AccountId, ModuleNames.Learning)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("active", activated.State);
        Assert.Equal(1, activated.Revision);

        var afterActivate = await nav.ReadOwnStatusAsync(ModuleNames.Learning, CancellationToken.None);
        Assert.Equal(ModuleNavigationState.Active, afterActivate.State);
        Assert.Equal(1, afterActivate.Revision);

        // Deactivate Learning -> revision 2
        var deactivated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Learning, Guid.NewGuid(), false, 1, ModuleLifecycleOperation.Deactivate, new(fixture.AccountId, ModuleNames.Learning)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("inactive", deactivated.State);
        Assert.Equal(2, deactivated.Revision);

        // Reactivate Learning -> revision 3
        var reactivated = await lifecycle.ExecuteAsync(
            fixture.Subject,
            new(ModuleNames.Learning, Guid.NewGuid(), false, 2, ModuleLifecycleOperation.Reactivate, new(fixture.AccountId, ModuleNames.Learning)),
            Guid.NewGuid(),
            CancellationToken.None);
        Assert.Equal("active", reactivated.State);
        Assert.Equal(3, reactivated.Revision);

        // Cross-subject caller denied cleanly
        var foreignDenied = await Assert.ThrowsAsync<ModuleLifecycleException>(() =>
            lifecycle.ExecuteAsync(
                Guid.NewGuid(),
                new(ModuleNames.Learning, Guid.NewGuid(), false, 3, ModuleLifecycleOperation.Deactivate, new(fixture.AccountId, ModuleNames.Learning)),
                Guid.NewGuid(),
                CancellationToken.None));
        Assert.Equal(ModuleLifecycleDenial.UnconfirmedAccount, foreignDenied.Denial);

        // Suspended owner state denies further deactivation/reactivation
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_owner_states
                SET state = 'Suspended', revision = 2, changed_at_utc = {now.AddSeconds(5)}
                WHERE account_id = {fixture.AccountId};
                """);
            await tx.CommitAsync();
        }

        var suspendedEx = await Assert.ThrowsAsync<ModuleLifecycleException>(() =>
            lifecycle.ExecuteAsync(
                fixture.Subject,
                new(ModuleNames.Learning, Guid.NewGuid(), false, 3, ModuleLifecycleOperation.Deactivate, new(fixture.AccountId, ModuleNames.Learning)),
                Guid.NewGuid(),
                CancellationToken.None));
        Assert.Equal(ModuleLifecycleDenial.AuthorityDenied, suspendedEx.Denial);
    }

    [LocalPostgresFact]
    public async Task AccountPrivacyAndLocationRuntime_HttpEndpoints_EnforceActiveStandingRlsAndModuleScoping()
    {
        await using var fixture = await ControlledLifecycleDatabase.CreateAsync(age: 25, consent: true);
        await using var db = fixture.Open();
        var now = DateTimeOffset.UtcNow;

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true),
                       set_config('andril.module', 'learning', true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.account_owner_states (account_id, state, revision, changed_at_utc)
                VALUES ({fixture.AccountId}, 'Active', 1, {now});
                INSERT INTO andril_identity.account_starter_memberships (account_id, module, activated_at_utc)
                VALUES ({fixture.AccountId}, 'learning', {now});
                INSERT INTO andril_identity.account_module_lifecycles (account_id, module, state, revision, first_activated_at_utc, state_changed_at_utc)
                VALUES ({fixture.AccountId}, 'learning', 'active', 1, {now}, {now});
                """);
            var profile = PrivateModuleProfile.Create(fixture.AccountId, ModuleNames.Learning, now);
            profile.SetDraftFields(new("Privacy Owner", "Security Lead", "private"));
            db.PrivateProfiles.Add(profile);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var actor = new TestActor(fixture.Subject);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(
        [
            new("AccountPrivacy:Enabled", "true")
        ]);
        builder.Services.AddAuthentication("Test").AddScheme<TestAuthOptions, TestAuthHandler>("Test", o => o.Subject = fixture.Subject);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton<ICurrentUser>(actor);
        builder.Services.AddSingleton<IOnboardingIdentity>(actor);
        builder.Services.AddSingleton<IPolicyCatalogProvider>(fixture.Authority);
        builder.Services.AddScoped<IAccountRepository>(_ => new AccountRepository(db));
        builder.Services.AddScoped<IAccountService>(sp =>
            new AccountService(actor, sp.GetRequiredService<IAccountRepository>(), TimeProvider.System));
        builder.Services.AddScoped<IStarterModuleRepository>(_ => new StarterModuleRepository(db));
        builder.Services.AddScoped<IPrivateProfileRepository>(_ => new PrivateProfileRepository(db));
        builder.Services.AddScoped<IPrivateProfileService, PrivateProfileService>();
        builder.Services.AddScoped<ITrustedProfileTransactionExecutor>(_ =>
            new PostgresTrustedProfileTransactionExecutor(
                db,
                actor,
                actor,
                fixture.Authority,
                TimeProvider.System));
        builder.Services.AddVerifiedAccountPrivacyAndLocations(builder.Configuration);

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapVerifiedAccountPrivacyAndLocations();
        await app.StartAsync();

        using var client = app.GetTestClient();

        // Anonymous approved locations succeeds
        using var approvedLocs = await client.GetAsync("/api/v1/account/locations");
        Assert.Equal(HttpStatusCode.OK, approvedLocs.StatusCode);

        // Privacy GET creates defaults, PUT updates cleanly under RLS
        using var getPrivacy = await client.GetAsync("/api/v1/account/privacy");
        Assert.Equal(HttpStatusCode.OK, getPrivacy.StatusCode);
        Assert.Contains("no-store", getPrivacy.Headers.CacheControl?.ToString() ?? string.Empty);

        using var putPrivacy = await client.PutAsJsonAsync("/api/v1/account/privacy", new UpdatePrivacySettingsRequest(
            PrivacySettingsPolicy.DiscoverabilityContactsOnly, true, PrivacySettingsPolicy.MessagingFriendsOnly, false, false));
        Assert.Equal(HttpStatusCode.OK, putPrivacy.StatusCode);
        var updatedPrivacy = await putPrivacy.Content.ReadFromJsonAsync<UserPrivacySettingsDto>();
        Assert.NotNull(updatedPrivacy);
        Assert.True(updatedPrivacy.GhostModeEnabled);

        // Learning profile location PUT -> GET -> cross-module denied -> invalid city 400 -> DELETE
        using var putLoc = await client.PutAsJsonAsync("/api/v1/account/profiles/learning/location",
            new UpdateProfileLocationRequest("Colombo", "Western"));
        Assert.Equal(HttpStatusCode.OK, putLoc.StatusCode);
        var savedLoc = await putLoc.Content.ReadFromJsonAsync<ProfileLocationDto>();
        Assert.Equal("Colombo", savedLoc?.City);

        using var getLoc = await client.GetAsync("/api/v1/account/profiles/learning/location");
        Assert.Equal(HttpStatusCode.OK, getLoc.StatusCode);

        using var wrongModLoc = await client.GetAsync("/api/v1/account/profiles/hobbies/location");
        Assert.Equal(HttpStatusCode.Forbidden, wrongModLoc.StatusCode);

        using var badCity = await client.PutAsJsonAsync("/api/v1/account/profiles/learning/location",
            new UpdateProfileLocationRequest("NotARealCityXYZ", "Nowhere"));
        Assert.Equal(HttpStatusCode.BadRequest, badCity.StatusCode);

        using var delLoc = await client.DeleteAsync("/api/v1/account/profiles/learning/location");
        Assert.Equal(HttpStatusCode.NoContent, delLoc.StatusCode);

        // Suspend owner standing -> privacy & profile location denied immediately (403)
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT set_config('andril.subject', {fixture.Subject.ToString()}, true),
                       set_config('andril.account', {fixture.AccountId.ToString()}, true)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE andril_identity.account_owner_states
                SET state = 'Suspended', revision = 2, changed_at_utc = {now.AddSeconds(10)}
                WHERE account_id = {fixture.AccountId};
                """);
            await tx.CommitAsync();
        }

        using var deniedPrivacy = await client.GetAsync("/api/v1/account/privacy");
        Assert.Equal(HttpStatusCode.Forbidden, deniedPrivacy.StatusCode);
        using var deniedLocation = await client.GetAsync("/api/v1/account/profiles/learning/location");
        Assert.Equal(HttpStatusCode.Forbidden, deniedLocation.StatusCode);
    }

    private sealed class TestActor(Guid subject) : ICurrentUser, IOnboardingIdentity
    {
        public bool IsAuthenticated => true;
        public Guid? UserId => subject;
        public bool IsConfirmedFor(Guid value) => value == subject;
    }

    private sealed class MutableOwnerAuthority(Guid expectedSubject) : IAccountOwnerLifecycleAuthority
    {
        private readonly Guid _version = Guid.NewGuid();
        public Task<AccountOwnerAuthority> ReadAsync(Guid subject, Guid account, AccountOwnerOperation operation, CancellationToken cancellationToken) =>
            Task.FromResult(subject == expectedSubject
                ? new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Satisfied, _version, _version, true)
                : new AccountOwnerAuthority(AccountOwnerAuthorityOutcome.Denied, Guid.Empty, Guid.Empty, false));
    }

    private sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public Guid Subject { get; set; }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<TestAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Options.Subject.ToString()),
                new Claim("sub", Options.Subject.ToString())
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
