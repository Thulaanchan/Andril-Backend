using System.Data;
using Andril.API.Authentication;
using Andril.API.Extensions;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Common.Accounts.StarterModules;
using Andril.Hobbies.Interfaces;
using Andril.Hobbies.Map.Contributions;
using Andril.Hobbies.Map.Places;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Andril.Persistence.Repositories.Hobbies;
using Andril.Shared.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Andril.SecurityTests.Authorization.Hobbies;

public sealed class HobbiesRuntimeRegistrationTests
{
    [Fact]
    public void OptInHobbiesGalleryAndMap_RemainDisabledByDefault()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        services.AddVerifiedHobbiesGallery(config);
        services.AddVerifiedHobbiesMap(config);

        var checker = services.BuildServiceProvider().GetRequiredService<IServiceProviderIsService>();
        Assert.False(checker.IsService(typeof(IGalleryService)));
        Assert.False(checker.IsService(typeof(HobbiesGalleryDbContext)));
        Assert.False(checker.IsService(typeof(HobbiesMapDbContext)));
        Assert.False(checker.IsService(typeof(IMapContributionAttractionAccessReader)));
    }

    [Theory]
    [InlineData("Hobbies:Gallery:Enabled", "AddVerifiedHobbiesGallery")]
    [InlineData("Hobbies:Map:Enabled", "AddVerifiedHobbiesMap")]
    public void OptInHobbiesRuntimes_RejectMissingOrUnsafeRuntimeRoleNames(string flagKey, string mode)
    {
        foreach (var badRole in new[] { "", "   ", "bad; DROP ROLE postgres;" })
        {
            var services = new ServiceCollection();
            var prefix = flagKey.Replace(":Enabled", string.Empty, StringComparison.Ordinal);
            var config = new ConfigurationBuilder().AddInMemoryCollection(
            [
                new(flagKey, "true"),
                new($"{prefix}:RuntimeRole", badRole),
                new("Database:ConnectionString", "Host=127.0.0.1;Database=andril;Username=runtime")
            ]).Build();

            Assert.Throws<InvalidOperationException>(() =>
            {
                if (mode == "AddVerifiedHobbiesGallery")
                    services.AddVerifiedHobbiesGallery(config);
                else
                    services.AddVerifiedHobbiesMap(config);
            });
        }
    }

    [Fact]
    public void EnabledHobbiesGalleryAndMap_RegisterVerifiedAdaptersAndKeepMediaAndVisibilityFailClosed()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Hobbies:Gallery:Enabled", "true"),
            new("Hobbies:Gallery:RuntimeRole", "hobbies_gallery_runtime"),
            new("Hobbies:Map:Enabled", "true"),
            new("Hobbies:Map:RuntimeRole", "hobbies_map_runtime"),
            new("Database:ConnectionString", "Host=127.0.0.1;Database=andril;Username=runtime")
        ]).Build();

        services.AddSingleton<ICurrentUser, FakeUser>();
        services.AddSingleton<IOnboardingIdentity, FakeIdentity>();
        services.AddSingleton<IAccountRepository, FakeAccounts>();
        services.AddSingleton<ITrustedProfileTransactionExecutor, FakeExecutor>();
        services.AddSingleton<IHobbiesC04ProfileCompletionAuthority, HobbiesC04ProfileCompletionAuthority>();
        services.AddSingleton(TimeProvider.System);
        services.AddVerifiedHobbiesGallery(config);
        services.AddVerifiedHobbiesMap(config);

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;

        Assert.IsType<HobbiesGalleryDbContext>(sp.GetRequiredService<HobbiesGalleryDbContext>());
        Assert.IsType<HobbiesMapDbContext>(sp.GetRequiredService<HobbiesMapDbContext>());
        Assert.IsType<PostgresMapAttractionAccessReader>(sp.GetRequiredService<IMapContributionAttractionAccessReader>());
        Assert.Equal("DenyAllGalleryPrivateMediaAccessReader", sp.GetRequiredService<IGalleryPrivateMediaAccessReader>().GetType().Name);
        Assert.IsType<DenyAllMapContributionPhotoEvidenceReader>(sp.GetRequiredService<IMapContributionPhotoEvidenceReader>());
        Assert.IsType<MapContributionCaptureSessionService>(sp.GetRequiredService<MapContributionCaptureSessionService>());
    }

    private sealed class FakeUser : ICurrentUser
    {
        public bool IsAuthenticated => false;
        public Guid? UserId => null;
    }

    private sealed class FakeIdentity : IOnboardingIdentity
    {
        public bool IsConfirmedFor(Guid userId) => false;
    }

    private sealed class FakeAccounts : IAccountRepository
    {
        public Task<Account?> FindBySubjectAsync(Guid supabaseUserId, CancellationToken cancellationToken = default) => Task.FromResult<Account?>(null);
        public Task<Account> GetOrCreateAsync(Guid supabaseUserId, DateTimeOffset utcNow, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeExecutor : ITrustedProfileTransactionExecutor
    {
        public Task<T> ExecuteAsync<T>(string module, TrustedProfileOperation operation, ITrustedProfileOperationAuthority authority, Func<TrustedProfileContext, CancellationToken, Task<T>> action, Func<T, CancellationToken, Task>? release, CancellationToken cancellationToken = default, bool allowMissingProfileOnInspect = false, IsolationLevel isolationLevel = IsolationLevel.RepeatableRead)
            => throw new NotSupportedException();
    }
}
