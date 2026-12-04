using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Andril.API.Authentication;
using Andril.API.Authorization.Admin;
using Andril.API.Authorization.Groups;
using Andril.API.Extensions;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Economy.FlightPoints;
using Andril.Groups.Entities;
using Andril.Groups.Interfaces;
using Andril.Groups.Policies;
using Andril.Groups.Services;
using Andril.Hobbies.Connections;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Preferences;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Andril.SecurityTests.Hobbies;

public sealed class WorkstreamDHobbiesRuntimeTests
{
    private sealed class StubPrivateProfileService(PrivateProfileDto profile) : IPrivateProfileService
    {
        public Task<PrivateProfileDto> CreateAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(profile);
        public Task<PrivateProfileDto> GetAsync(string module, CancellationToken cancellationToken = default) =>
            Task.FromResult(profile);
        public Task<T> WithAuthorizedProfileAsync<T>(string module, Func<PrivateProfileDto, Task<T>> action,
            CancellationToken cancellationToken = default) => action(profile);
        public Task<T> WithSerializableLearningProfileAsync<T>(Func<PrivateProfileDto, Task<T>> action,
            CancellationToken cancellationToken = default) => action(profile);
    }

    private sealed class StubGroupEvidenceProvider(AuthoritativeGroupProfileEvidence? evidence) : IGroupAuthoritativeEvidenceProvider
    {
        public Task<AuthoritativeGroupProfileEvidence?> GetProfileEvidenceAsync(Guid profileId, string module,
            CancellationToken cancellationToken = default) => Task.FromResult(evidence);
        public Task<AuthoritativeGroupStateEvidence?> GetGroupEvidenceAsync(Guid groupId, GroupModuleScope scope,
            CancellationToken cancellationToken = default) => Task.FromResult<AuthoritativeGroupStateEvidence?>(null);
        public Task<AuthoritativeGroupMembershipEvidence?> GetMembershipEvidenceAsync(Guid groupId, Guid profileId,
            CancellationToken cancellationToken = default) => Task.FromResult<AuthoritativeGroupMembershipEvidence?>(null);
        public Task<bool> IsGroupOwnerAsync(Guid groupId, Guid profileId,
            CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<int> GetCurrentMemberCountAsync(Guid groupId, GroupModuleScope scope,
            CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<int?> GetGroupCapacityAsync(Guid groupId, GroupModuleScope scope,
            CancellationToken cancellationToken = default) => Task.FromResult<int?>(null);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    [Fact]
    public void HobbiesWorkstreamDExtensions_DefaultOff_DoNotRegisterServicesOrMapRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuth>("Test", _ => { });
        builder.Services.AddAuthorization();

        builder.Services.AddVerifiedHobbiesCommunity(builder.Configuration);
        builder.Services.AddVerifiedHobbiesClubs(builder.Configuration);
        builder.Services.AddVerifiedHobbiesMap(builder.Configuration);
        builder.Services.AddVerifiedHobbiesFlightPoints(builder.Configuration);

        using var app = builder.Build();
        app.MapVerifiedHobbiesCommunity();
        app.MapVerifiedHobbiesMap();
        app.MapVerifiedHobbiesFlightPoints();

        var dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        Assert.Empty(dataSource.Endpoints);
        Assert.Null(app.Services.GetService<IHobbiesPreferencesRepository>());
        Assert.Null(app.Services.GetService<IHobbiesDiscoveryAndConnectionRepository>());
        Assert.Null(app.Services.GetService<IGalleryActorContext>());
    }

    [Fact]
    public void HobbiesWorkstreamD_ExcludeAllEventsFeatures_AndRejectEventConfiguration()
    {
        var eventConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hobbies:Clubs:Enabled"] = "true",
                ["Hobbies:Clubs:EnableEvents"] = "true"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedHobbiesClubs(eventConfig));

        var communityEventConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hobbies:Community:Enabled"] = "true",
                ["Hobbies:Events:Enabled"] = "true"
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddVerifiedHobbiesCommunity(communityEventConfig));

        var hobbiesTypes = typeof(HobbiesPreferences).Assembly.GetTypes();
        Assert.DoesNotContain(hobbiesTypes, t =>
            t.Name.Contains("Event", StringComparison.OrdinalIgnoreCase)
            || (t.Namespace?.Contains("Event", StringComparison.OrdinalIgnoreCase) ?? false));
    }

    [Fact]
    public async Task HobbiesClubs_C04ProfileEnforcement_RejectsIncompleteProfiles_WhenEnabled()
    {
        var now = DateTimeOffset.UtcNow;
        var accountId = Guid.NewGuid();
        var profileId = Guid.NewGuid();
        var evidence = new AuthoritativeGroupProfileEvidence(profileId, "hobbies", IsActive: true, IsRestricted: false, VerifiedAge: null, now.AddMinutes(-1));

        var incompleteNoDisplayName = new PrivateProfileDto(profileId, "hobbies", now)
        {
            DisplayName = "   ",
            Bio = "Hobby bio",
            Visibility = "private"
        };
        var enforced = GroupActorContext.CreateWithHobbiesC04Enforcement(
            new StubPrivateProfileService(incompleteNoDisplayName),
            new StubGroupEvidenceProvider(evidence),
            TimeProvider.System);
        Assert.Null(await enforced.GetCurrentActorAsync("hobbies"));

        var incompleteWrongVisibility = incompleteNoDisplayName with { DisplayName = "Hobbyist", Visibility = "public" };
        var enforcedVisibility = GroupActorContext.CreateWithHobbiesC04Enforcement(
            new StubPrivateProfileService(incompleteWrongVisibility),
            new StubGroupEvidenceProvider(evidence),
            TimeProvider.System);
        Assert.Null(await enforcedVisibility.GetCurrentActorAsync("hobbies"));

        var complete = incompleteNoDisplayName with { DisplayName = "Hobbyist", Bio = null, Visibility = "private" };
        var enforcedComplete = GroupActorContext.CreateWithHobbiesC04Enforcement(
            new StubPrivateProfileService(complete),
            new StubGroupEvidenceProvider(evidence),
            TimeProvider.System);
        Assert.NotNull(await enforcedComplete.GetCurrentActorAsync("hobbies"));
    }

    [Fact]
    public void FlightPointsRewardProducer_RemainsStrictlySeparateFromLearningXpAndEconomyCoins()
    {
        var ctorParams = typeof(FlightPointsRewardProducerService).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType.FullName ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(ctorParams, p =>
            p.Contains("Xp", StringComparison.OrdinalIgnoreCase)
            || p.Contains("Coin", StringComparison.OrdinalIgnoreCase)
            || p.Contains("Wallet", StringComparison.OrdinalIgnoreCase)
            || p.Contains("Learning", StringComparison.OrdinalIgnoreCase));

        Assert.Throws<ArgumentException>(() =>
            HobbiesConnection.Request(Guid.NewGuid(), Guid.Empty, DateTimeOffset.UtcNow));
        var pairA = Guid.NewGuid();
        var conn = HobbiesConnection.Request(pairA, Guid.NewGuid(), DateTimeOffset.UtcNow);
        Assert.Throws<UnauthorizedAccessException>(() =>
            conn.Apply(Guid.NewGuid(), HobbiesConnectionAction.Accept, 1, DateTimeOffset.UtcNow));
    }
}
