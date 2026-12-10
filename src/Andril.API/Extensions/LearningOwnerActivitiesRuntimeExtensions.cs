using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.Profiles;
using Andril.Learning.Activities;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Learning;
using Andril.Shared.Authentication;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Andril.API.Extensions;

/// <summary>Explicit Learning owner, peer, and Shared-Group-backed Circle activity foundations.</summary>
public static class LearningOwnerActivitiesRuntimeExtensions
{
    private sealed record Enabled;

    public static IServiceCollection AddVerifiedLearningOwnerActivities(this IServiceCollection services, IConfiguration configuration)
    {
        bool owners = configuration.GetValue<bool>("Learning:OwnerActivities:Enabled");
        bool peers = configuration.GetValue<bool>("Learning:PeerActivities:Enabled");
        bool circles = configuration.GetValue<bool>("Learning:CircleActivities:Enabled");
        if (!owners && !peers && !circles) return services;

        var role = configuration["Learning:OwnerActivities:RuntimeRole"];
        var peerRole = configuration["Learning:PeerActivities:RuntimeRole"];
        var circleRole = configuration["Learning:CircleActivities:RuntimeRole"];

        if ((owners && string.IsNullOrWhiteSpace(role))
            || (peers && string.IsNullOrWhiteSpace(peerRole))
            || (circles && string.IsNullOrWhiteSpace(circleRole)))
            throw new InvalidOperationException("Learning activities require explicit restricted runtime roles.");

        if (circles && (!configuration.GetValue<bool>("SharedGroups:EnablePersistence")
            || !configuration.GetValue<bool>("SharedGroups:EnableLearning")))
            throw new InvalidOperationException("Learning Circles require verified Shared Groups persistence and Learning authorization.");

        services.AddSingleton(new Enabled());
        services.AddScoped<ILearningActivitiesRepository>(sp =>
        {
            var db = sp.GetRequiredService<AccountsDbContext>();
            var user = sp.GetRequiredService<ICurrentUser>();
            var profiles = sp.GetRequiredService<IPrivateProfileService>();
            var policies = peers || circles ? sp.GetRequiredService<IPolicyCatalogProvider>() : null;

            var ownerRepo = owners ? LearningOwnerActivityPersistence.Create(db, user, profiles, role!) : null;
            var peerRepo = peers ? LearningPeerActivityPersistence.Create(db, user, profiles, policies!, peerRole!) : null;
            var circleRepo = circles ? LearningCircleActivityPersistence.Create(db, user, profiles, policies!, circleRole!) : null;
            return new RoutedActivities(ownerRepo, peerRepo, circleRepo);
        });
        // The communication bridge is part of peer activities only. Owners and Circles
        // must not install a Learning connection authority, even a deny-all fallback.
        if (peers)
            services.TryAddScoped<ILearningConnectionAccessReader>(sp =>
                sp.GetRequiredService<ILearningActivitiesRepository>() as ILearningConnectionAccessReader
                    ?? new DenyAllLearningConnectionAccessReader());
        return services;
    }

    public static WebApplication MapVerifiedLearningOwnerActivities(this WebApplication app)
    {
        if (app.Services.GetService<Enabled>() is not null) app.MapControlledLearningActivities();
        return app;
    }

    private sealed class RoutedActivities(
        ILearningActivitiesRepository? owners,
        ILearningActivitiesRepository? peers,
        ILearningActivitiesRepository? circles) : ILearningActivitiesRepository, ILearningConnectionAccessReader
    {
        private ILearningActivitiesRepository? For(LearningActivityKind kind) => kind switch
        {
            LearningActivityKind.GrowthSelfReport or LearningActivityKind.MentorshipOffer => owners,
            LearningActivityKind.Circle => circles,
            _ => peers
        };

        private static Task<LearningActivityResult> Missing(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new LearningActivityResult(LearningActivityOutcome.Unavailable));
        }

        public Task<LearningActivityResult> CreateAsync(LearningActivityKind kind, CreateLearningActivityRequest request, CancellationToken cancellationToken = default) =>
            For(kind)?.CreateAsync(kind, request, cancellationToken) ?? Missing(cancellationToken);

        public Task<LearningActivityResult> ReadAsync(LearningActivityKind kind, Guid id, CancellationToken cancellationToken = default) =>
            For(kind)?.ReadAsync(kind, id, cancellationToken) ?? Missing(cancellationToken);

        public Task<LearningActivityResult> ListAsync(LearningActivityKind kind, Guid? after = null, int limit = 50, CancellationToken cancellationToken = default) =>
            For(kind)?.ListAsync(kind, after, limit, cancellationToken) ?? Missing(cancellationToken);

        public Task<LearningActivityResult> ChangeAsync(LearningActivityKind kind, Guid id, ChangeLearningActivityRequest request, CancellationToken cancellationToken = default) =>
            For(kind)?.ChangeAsync(kind, id, request, cancellationToken) ?? Missing(cancellationToken);

        public Task<Guid?> ResolveAcceptedPeerProfileAsync(Guid connectionId, Guid actorProfileId,
            CancellationToken cancellationToken = default) =>
            peers is ILearningConnectionAccessReader reader
                ? reader.ResolveAcceptedPeerProfileAsync(connectionId, actorProfileId, cancellationToken)
                : Task.FromResult<Guid?>(null);
    }

    private sealed class DenyAllLearningConnectionAccessReader : ILearningConnectionAccessReader
    {
        public Task<Guid?> ResolveAcceptedPeerProfileAsync(Guid connectionId, Guid actorProfileId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<Guid?>(null);
        }
    }
}
