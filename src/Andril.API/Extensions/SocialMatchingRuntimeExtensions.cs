using System.Data.Common;
using Andril.API.Authorization.Social;
using Andril.API.Integrations.RTC;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Social;
using Andril.Shared.Authentication;
using Andril.Shared.Contracts;
using Andril.Social.Entities;
using Andril.Social.Interfaces;
using Andril.Social.Matching;
using Andril.Social.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Andril.API.Extensions;

public static class SocialMatchingRuntimeExtensions
{
    public static IServiceCollection AddVerifiedSocialMatchingPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("SocialMatching:EnablePersistence")) return services;
        var runtimeRole = configuration["SocialMatching:RuntimeRole"];
        var connection = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(runtimeRole) || string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Social matching requires an Accounts connection and a restricted runtime role.");

        NpgsqlConnectionStringBuilder settings;
        try { settings = new NpgsqlConnectionStringBuilder(connection) { IncludeErrorDetail = false, PersistSecurityInfo = false }; }
        catch (ArgumentException) { throw new InvalidOperationException("The Social matching database configuration is invalid."); }
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database))
            throw new InvalidOperationException("The Social matching database configuration is invalid.");

        bool distances = configuration.GetValue<bool>("SocialMatching:EnableDistanceDiscovery");
        if (distances)
        {
            var cellSize = configuration.GetValue<decimal?>("SocialMatching:Location:CellSizeDegrees");
            var maximumAge = configuration.GetValue<TimeSpan?>("SocialMatching:Location:MaximumAge");
            if (cellSize is null || maximumAge is null)
                throw new InvalidOperationException("Social distance discovery requires an explicit cell size and freshness limit.");
            services.AddSingleton(new SocialLocationSettings(cellSize.Value, maximumAge.Value));
            services.TryAddScoped<PostgresSocialLocationRepository>();
        }

        if (!services.Any(descriptor => descriptor.ServiceType == typeof(DbContextOptions<SocialDbContext>)))
            services.AddSocialPersistence(options => options.UseNpgsql(settings.ConnectionString, provider =>
                provider.MigrationsHistoryTable(SocialDbContextFactory.MigrationsHistoryTableName, SocialDbContext.Schema)),
                enforceIdentityDiscriminator: true);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped(provider => new PostgresSocialQuestionnaireLifecycleRepository(
            provider.GetRequiredService<AccountsDbContext>(), provider.GetRequiredService<DbContextOptions<SocialDbContext>>(),
            provider.GetRequiredService<ICurrentUser>(), runtimeRole));
        services.TryAddScoped<PostgresSocialProfileEvidenceRepository>();
        var interestSelections = configuration.GetValue<bool>("SocialMatching:EnableInterestSelections");
        if (interestSelections) services.TryAddScoped<PostgresSocialInterestRepository>();
        var personality = configuration.GetValue<bool>("SocialMatching:EnablePersonality");
        if (personality) services.TryAddScoped<PostgresSocialPersonalityRepository>();
        var explicitEligibility = configuration.GetValue<bool>("SocialMatching:EnableExplicitEligibilityProjection");
        services.TryAddScoped(provider => new PostgresSocialMatchingEvidenceReader(
            provider.GetRequiredService<PostgresSocialQuestionnaireLifecycleRepository>(),
            interestSelections,
            personality,
            explicitEligibility));
        services.TryAddScoped(provider => new PostgresSocialMatchingEvidenceProvider(provider.GetRequiredService<PostgresSocialMatchingEvidenceReader>(),
            provider.GetService<SocialLocationSettings>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddScoped<ISocialDiscoveryEvidenceProvider>(provider => provider.GetRequiredService<PostgresSocialMatchingEvidenceProvider>());
        services.TryAddScoped<ISocialRelationshipEvidenceProvider>(provider => provider.GetRequiredService<PostgresSocialMatchingEvidenceProvider>());
        services.TryAddScoped(provider => new PostgresSocialRelationshipTransactionRepository(
            provider.GetRequiredService<AccountsDbContext>(), provider.GetRequiredService<DbContextOptions<SocialDbContext>>(),
            provider.GetRequiredService<ICurrentUser>(), runtimeRole));
        services.TryAddScoped<ISocialRelationshipTransactionRepository>(provider => provider.GetRequiredService<PostgresSocialRelationshipTransactionRepository>());
        services.TryAddScoped<ISocialRelationshipListRepository>(provider => provider.GetRequiredService<PostgresSocialRelationshipTransactionRepository>());
        services.TryAddScoped<SocialRelationshipListAccessService>();
        var receivedLikes = configuration.GetValue<bool>("SocialMatching:EnableReceivedLikes");
        if (receivedLikes)
        {
            services.TryAddScoped<ISocialReceivedLikesRepository>(provider =>
                provider.GetRequiredService<PostgresSocialRelationshipTransactionRepository>());
            services.TryAddScoped<SocialReceivedLikesAccessService>();
        }
        services.TryAddScoped(provider => new PostgresSocialSafetyRepository(provider.GetRequiredService<DbContextOptions<SocialDbContext>>(),
            provider.GetRequiredService<ICurrentUser>(), provider.GetRequiredService<IOnboardingIdentity>(), runtimeRole));
        services.TryAddScoped<ISocialDiscoveryAccessService, SocialDiscoveryAccessService>();
        services.AddSocialRelationshipServices();
        services.TryAddScoped<IChatMatchAuthorizationVerifier>(provider =>
        {
            var relationshipRepository = provider.GetRequiredService<ISocialRelationshipTransactionRepository>();
            var profileService = provider.GetService<IPrivateProfileService>();
            var currentUser = provider.GetService<ICurrentUser>();
            var onboardingIdentity = provider.GetService<IOnboardingIdentity>();
            var accountsDb = provider.GetService<AccountsDbContext>();
            var socialDbOptions = provider.GetService<DbContextOptions<SocialDbContext>>();

            var composedRepository = (profileService is not null && onboardingIdentity is not null && currentUser is not null && accountsDb is not null)
                ? new TransactionalSocialRelationshipReadAdapter(relationshipRepository, profileService, onboardingIdentity, currentUser, accountsDb)
                : relationshipRepository;

            Func<CancellationToken, Task<Guid?>>? profileResolver =
                (profileService is not null && onboardingIdentity is not null && currentUser is not null && accountsDb is not null)
                    ? async ct =>
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (!currentUser.IsAuthenticated ||
                                currentUser.UserId is not Guid subject ||
                                subject == Guid.Empty ||
                                !onboardingIdentity.IsConfirmedFor(subject))
                            {
                                return null;
                            }

                            var profile = await profileService.GetAsync("social", ct);
                            if (profile is null ||
                                profile.ProfileId == Guid.Empty ||
                                !string.Equals(profile.Module, "social", StringComparison.Ordinal))
                            {
                                return null;
                            }

                            var ownedProfileId = await (from row in accountsDb.PrivateProfiles.AsNoTracking()
                                                        join account in accountsDb.Accounts.AsNoTracking() on row.AccountId equals account.Id
                                                        where account.SupabaseUserId == subject && row.Id == profile.ProfileId && row.Module == "social"
                                                        select (Guid?)row.Id).SingleOrDefaultAsync(ct);

                            if (ownedProfileId != profile.ProfileId ||
                                !currentUser.IsAuthenticated ||
                                currentUser.UserId != subject ||
                                !onboardingIdentity.IsConfirmedFor(subject))
                            {
                                return null;
                            }

                            return ownedProfileId;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            return null;
                        }
                    }
                    : null;

            Func<Guid, Guid, CancellationToken, Task<bool>>? blockChecker =
                (profileService is not null && onboardingIdentity is not null && currentUser is not null && accountsDb is not null && socialDbOptions is not null)
                    ? async (initiator, recipient, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (initiator == Guid.Empty || recipient == Guid.Empty || initiator == recipient)
                        {
                            return true;
                        }

                        if (!currentUser.IsAuthenticated ||
                            currentUser.UserId is not Guid subject ||
                            subject == Guid.Empty ||
                            !onboardingIdentity.IsConfirmedFor(subject))
                        {
                            return true;
                        }

                        try
                        {
                            async Task<bool> EvaluateDecisionAsync(PrivateProfileDto authorizedProfile)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (authorizedProfile.ProfileId != initiator ||
                                    !string.Equals(authorizedProfile.Module, "social", StringComparison.Ordinal) ||
                                    !currentUser.IsAuthenticated ||
                                    currentUser.UserId != subject ||
                                    !onboardingIdentity.IsConfirmedFor(subject))
                                {
                                    return true;
                                }

                                var accountId = await accountsDb.Accounts.AsNoTracking()
                                    .Where(row => row.SupabaseUserId == subject)
                                    .Select(row => row.Id)
                                    .SingleOrDefaultAsync(ct);

                                if (accountId == Guid.Empty)
                                {
                                    return true;
                                }

                                if (accountsDb.Database.CurrentTransaction is not { SupportsSavepoints: true } transaction)
                                {
                                    return true;
                                }

                                var scopedOptions = new DbContextOptionsBuilder<SocialDbContext>(socialDbOptions)
                                    .UseNpgsql(accountsDb.Database.GetDbConnection())
                                    .Options;
                                await using var db = new SocialDbContext(scopedOptions);
                                await db.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);

                                const string savepointName = "andril_social_safety_decision";
                                await transaction.CreateSavepointAsync(savepointName, ct);
                                try
                                {
                                    var previous = await db.Database.SqlQueryRaw<SafetySessionScope>("""
                                        SELECT current_setting('role') AS "Role",
                                            coalesce(current_setting('andril.subject', true), '') AS "Subject",
                                            coalesce(current_setting('andril.account', true), '') AS "Account",
                                            coalesce(current_setting('andril.module', true), '') AS "Module"
                                        """).SingleAsync(ct);

                                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                                        SELECT set_config('andril.subject', {subject.ToString()}, true),
                                            set_config('andril.account', {accountId.ToString()}, true),
                                            set_config('andril.module', 'social', true),
                                            set_config('role', {runtimeRole}, true)
                                        """, ct);

                                    var restrictedRole = await db.Database.SqlQueryRaw<bool>("""
                                        SELECT (current_user <> session_user AND NOT rolsuper AND NOT rolbypassrls
                                            AND NOT rolcreatedb AND NOT rolcreaterole) AS "Value"
                                        FROM pg_roles WHERE rolname = current_user
                                        """).SingleAsync(ct);

                                    if (!restrictedRole)
                                    {
                                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                                            SELECT set_config('role', {previous.Role}, true),
                                                set_config('andril.subject', {previous.Subject}, true),
                                                set_config('andril.account', {previous.Account}, true),
                                                set_config('andril.module', {previous.Module}, true)
                                            """, ct);
                                        await transaction.ReleaseSavepointAsync(savepointName, ct);
                                        return true;
                                    }

                                    var decision = await db.Database.SqlQuery<string>($"""
                                        SELECT decision AS "Value" FROM andril_social.social_safety_decision({initiator}, {recipient})
                                        """).SingleOrDefaultAsync(ct);

                                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                                        SELECT set_config('role', {previous.Role}, true),
                                            set_config('andril.subject', {previous.Subject}, true),
                                            set_config('andril.account', {previous.Account}, true),
                                            set_config('andril.module', {previous.Module}, true)
                                        """, ct);
                                    await transaction.ReleaseSavepointAsync(savepointName, ct);

                                    return !string.Equals(decision, "allowed", StringComparison.Ordinal);
                                }
                                catch
                                {
                                    await transaction.RollbackToSavepointAsync(savepointName, CancellationToken.None);
                                    await transaction.ReleaseSavepointAsync(savepointName, CancellationToken.None);
                                    throw;
                                }
                            }

                            if (accountsDb.Database.CurrentTransaction is null)
                            {
                                return await profileService.WithAuthorizedProfileAsync("social", EvaluateDecisionAsync, ct);
                            }

                            var verifiedProfile = await profileService.GetAsync("social", ct);
                            return await EvaluateDecisionAsync(verifiedProfile);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            return true;
                        }
                    }
                    : null;

            return new ChatMatchAuthorizationVerifier(
                composedRepository,
                currentUser,
                profileResolver,
                blockChecker);
        });
        services.AddCommunicationAuthorizationAdapter();
        services.AddSingleton(new MatchingRuntime(runtimeRole, distances, interestSelections, personality, receivedLikes, explicitEligibility));
        services.AddHostedService<MatchingStartupCheck>();
        return services;
    }

    private sealed record SafetySessionScope(string Role, string Subject, string Account, string Module);

    private sealed class TransactionalSocialRelationshipReadAdapter(
        ISocialRelationshipTransactionRepository inner,
        IPrivateProfileService profileService,
        IOnboardingIdentity onboardingIdentity,
        ICurrentUser currentUser,
        AccountsDbContext accountsDb) : ISocialRelationshipTransactionRepository
    {
        public async Task<SocialRelationshipSnapshot> GetRelationshipStateAsync(
            SocialProfilePairKey pairKey,
            Guid requestingProfileId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!pairKey.Contains(requestingProfileId))
                throw new ProfileAccessDeniedException();

            if (!currentUser.IsAuthenticated ||
                currentUser.UserId is not Guid subject ||
                subject == Guid.Empty ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                throw new ProfileAccessDeniedException();
            }

            if (accountsDb.Database.CurrentTransaction is null)
            {
                return await profileService.WithAuthorizedProfileAsync("social", profile =>
                {
                    if (profile.ProfileId != requestingProfileId ||
                        !string.Equals(profile.Module, "social", StringComparison.Ordinal) ||
                        !currentUser.IsAuthenticated ||
                        currentUser.UserId != subject ||
                        !onboardingIdentity.IsConfirmedFor(subject))
                    {
                        throw new ProfileAccessDeniedException();
                    }

                    return inner.GetRelationshipStateAsync(pairKey, requestingProfileId, cancellationToken);
                }, cancellationToken);
            }

            var currentProfile = await profileService.GetAsync("social", cancellationToken);
            if (currentProfile.ProfileId != requestingProfileId ||
                !string.Equals(currentProfile.Module, "social", StringComparison.Ordinal) ||
                !currentUser.IsAuthenticated ||
                currentUser.UserId != subject ||
                !onboardingIdentity.IsConfirmedFor(subject))
            {
                throw new ProfileAccessDeniedException();
            }

            return await inner.GetRelationshipStateAsync(pairKey, requestingProfileId, cancellationToken);
        }

        public Task<SocialDirectionalInterest?> GetDirectionalInterestAsync(
            SocialProfilePairKey pairKey,
            Guid actingProfileId,
            CancellationToken cancellationToken = default) =>
            inner.GetDirectionalInterestAsync(pairKey, actingProfileId, cancellationToken);

        public Task<SocialDirectionalInterest?> GetReciprocalInterestAsync(
            SocialProfilePairKey pairKey,
            Guid actingProfileId,
            CancellationToken cancellationToken = default) =>
            inner.GetReciprocalInterestAsync(pairKey, actingProfileId, cancellationToken);

        public Task<SocialInterestTransactionResult> RecordInterestAndTryMatchAsync(
            SocialProfilePairKey pairKey,
            Guid actingProfileId,
            bool isPositive,
            DateTime timestampUtc,
            CancellationToken cancellationToken = default) =>
            inner.RecordInterestAndTryMatchAsync(pairKey, actingProfileId, isPositive, timestampUtc, cancellationToken);

        public Task<SocialRevocationTransactionResult> RevokeMatchAsync(
            SocialProfilePairKey pairKey,
            Guid actingProfileId,
            DateTime timestampUtc,
            CancellationToken cancellationToken = default) =>
            inner.RevokeMatchAsync(pairKey, actingProfileId, timestampUtc, cancellationToken);
    }

    private sealed record MatchingRuntime(string Role, bool Distances, bool Interests, bool Personality, bool ReceivedLikes, bool ExplicitEligibility);

    private sealed class MatchingStartupCheck(IServiceScopeFactory serviceScopes, MatchingRuntime runtime) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                await using var serviceScope = serviceScopes.CreateAsyncScope();
                var database = serviceScope.ServiceProvider.GetRequiredService<SocialDbContext>();
                var identity = serviceScope.ServiceProvider.GetRequiredService<AccountsDbContext>();
                var social = new NpgsqlConnectionStringBuilder(database.Database.GetConnectionString());
                var accounts = new NpgsqlConnectionStringBuilder(identity.Database.GetConnectionString());
                if (social.Host != accounts.Host || social.Port != accounts.Port || social.Database != accounts.Database || social.Username != accounts.Username
                    || (await database.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
                    throw new InvalidOperationException("Social matching requires the current migrations on the Accounts database.");
                await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
                await database.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role', {runtime.Role}, true)", cancellationToken);
                var ready = await database.Database.SqlQuery<bool>($"""
                    SELECT (current_user <> session_user AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb AND NOT rolcreaterole
                        AND has_schema_privilege('andril_social', 'USAGE') AND NOT has_schema_privilege('andril_social', 'CREATE')
                        AND NOT EXISTS (SELECT 1 FROM unnest(ARRAY[
                            'andril_social.questionnaire_owner_visible(uuid)', 'andril_social.social_reciprocal_interest(uuid,uuid)',
                            'andril_social.try_form_social_match(uuid,uuid,uuid,timestamp with time zone)', 'andril_social.social_safety_lock()',
                            'andril_social.social_safety_decision(uuid,uuid)', 'andril_social.set_social_block(uuid,boolean)',
                            'andril_social.set_social_restriction(uuid,boolean)', 'andril_social.read_social_matching_evidence(uuid,uuid,integer)'
                        ]) AS required(signature) WHERE NOT has_function_privilege(required.signature, 'EXECUTE'))
                        AND NOT EXISTS (SELECT 1 FROM unnest(ARRAY[
                            'andril_social.social_directional_interests', 'andril_social.social_matches', 'andril_social.social_matching_preferences',
                            'andril_social.social_location_evidence', 'andril_social.social_profile_blocks', 'andril_social.social_profile_restrictions',
                            'andril_social.social_safety_audit', 'andril_social.social_moderation_grants'
                        ]) AS entry(name) JOIN pg_class relation ON relation.oid = entry.name::regclass
                            WHERE NOT row_security_active(relation.oid) OR pg_has_role(current_user, relation.relowner, 'MEMBER'))
                        AND NOT EXISTS (SELECT 1 FROM unnest(ARRAY[
                            'andril_social.social_profile_blocks', 'andril_social.social_profile_restrictions', 'andril_social.social_safety_audit',
                            'andril_social.social_moderation_grants', 'andril_identity.private_module_profiles', 'andril_identity.account_demographics'
                        ]) AS entry(name)
                            JOIN pg_namespace schema ON schema.nspname = split_part(entry.name, '.', 1)
                            JOIN pg_class relation ON relation.relnamespace = schema.oid AND relation.relname = split_part(entry.name, '.', 2)
                            WHERE has_any_column_privilege(relation.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                                OR has_table_privilege(relation.oid, 'DELETE,TRUNCATE'))
                        AND (NOT {runtime.Interests} OR (
                            NOT EXISTS (SELECT FROM unnest(ARRAY['andril_social.read_social_interest_catalogue(uuid)',
                                'andril_social.read_own_social_interests(uuid)', 'andril_social.replace_own_social_interests(uuid,uuid[])',
                                'andril_social.read_social_matching_interests(uuid,uuid,integer)']) signature
                                WHERE NOT coalesce(has_function_privilege(to_regprocedure(signature),'EXECUTE'), false))
                            AND NOT coalesce(has_function_privilege(to_regprocedure('andril_social.provision_social_interest(uuid,text,boolean)'), 'EXECUTE'), false)
                            AND NOT EXISTS (SELECT FROM unnest(ARRAY['social_interest_catalogue',
                                'social_interest_selection_state', 'social_interest_selections']) entry(table_name)
                                LEFT JOIN pg_class r ON r.relnamespace = to_regnamespace('andril_social') AND r.relname = entry.table_name
                                WHERE r.oid IS NULL OR NOT row_security_active(r.oid) OR pg_has_role(current_user, r.relowner, 'MEMBER')
                                    OR has_any_column_privilege(r.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                                    OR has_table_privilege(r.oid, 'DELETE,TRUNCATE'))))
                        AND (NOT {runtime.Personality} OR (
                            NOT EXISTS (SELECT FROM unnest(ARRAY['andril_social.read_social_matching_personality(uuid,uuid,integer)',
                                'andril_social.set_social_archetype_confirmation(uuid,uuid,integer,integer,integer)',
                                'andril_social.set_social_personality_preferences(uuid,text,text,text)']) signature
                                WHERE NOT coalesce(has_function_privilege(to_regprocedure(signature),'EXECUTE'), false))
                            AND EXISTS (SELECT FROM pg_class r WHERE r.oid = to_regclass('andril_social.social_archetype_confirmations')
                                AND row_security_active(r.oid) AND NOT pg_has_role(current_user, r.relowner, 'MEMBER')
                                AND NOT has_any_column_privilege(r.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                                AND NOT has_table_privilege(r.oid, 'DELETE,TRUNCATE'))))
                        AND has_table_privilege('andril_social.social_directional_interests', 'SELECT')
                        AND has_table_privilege('andril_social.social_directional_interests', 'INSERT')
                        AND has_column_privilege('andril_social.social_directional_interests', 'is_positive', 'UPDATE')
                        AND has_column_privilege('andril_social.social_directional_interests', 'recorded_at_utc', 'UPDATE')
                        AND NOT has_table_privilege('andril_social.social_directional_interests', 'DELETE,TRUNCATE')
                        AND NOT has_column_privilege('andril_social.social_directional_interests', 'actor_profile_id', 'UPDATE')
                        AND NOT has_column_privilege('andril_social.social_directional_interests', 'target_profile_id', 'UPDATE')
                        AND has_table_privilege('andril_social.social_matches', 'SELECT')
                        AND has_column_privilege('andril_social.social_matches', 'state', 'UPDATE')
                        AND has_column_privilege('andril_social.social_matches', 'revoked_at_utc', 'UPDATE')
                        AND NOT has_table_privilege('andril_social.social_matches', 'INSERT,DELETE,TRUNCATE')
                        AND NOT has_column_privilege('andril_social.social_matches', 'first_profile_id', 'UPDATE')
                        AND NOT has_column_privilege('andril_social.social_matches', 'second_profile_id', 'UPDATE')
                        AND has_table_privilege('andril_social.social_matching_preferences', 'SELECT')
                        AND has_table_privilege('andril_social.social_matching_preferences', 'INSERT')
                        AND has_column_privilege('andril_social.social_matching_preferences', 'revision', 'UPDATE')
                        AND NOT has_column_privilege('andril_social.social_matching_preferences', 'profile_id', 'UPDATE')
                        AND NOT has_table_privilege('andril_social.social_matching_preferences', 'DELETE,TRUNCATE')
                        AND (NOT {runtime.Distances} OR (has_table_privilege('andril_social.social_location_evidence', 'SELECT')
                            AND has_table_privilege('andril_social.social_location_evidence', 'INSERT')
                            AND has_column_privilege('andril_social.social_location_evidence', 'revision', 'UPDATE')
                            AND NOT has_column_privilege('andril_social.social_location_evidence', 'profile_id', 'UPDATE')
                            AND NOT has_table_privilege('andril_social.social_location_evidence', 'DELETE,TRUNCATE')))) AS "Value"
                    FROM pg_roles WHERE rolname = current_user
                    """).SingleAsync(cancellationToken);
                if (!ready) throw new InvalidOperationException("Social matching database privileges are invalid.");
                if (runtime.ReceivedLikes)
                {
                    var disclosureReady = await database.Database.SqlQuery<bool>($"""
                        SELECT NOT EXISTS (SELECT FROM unnest(ARRAY[
                            'andril_social.acknowledge_received_like_disclosure(uuid,text,boolean)',
                            'andril_social.authorize_received_like(uuid,uuid,uuid,text)',
                            'andril_social.read_received_likes(uuid,timestamp with time zone,uuid,integer)'
                        ]) signature WHERE NOT coalesce(has_function_privilege(to_regprocedure(signature),'EXECUTE'),false))
                        AND NOT EXISTS (SELECT FROM unnest(ARRAY[
                            'andril_social.received_like_legacy_pairs','andril_social.social_pass_history',
                            'andril_social.social_disclosure_acknowledgements','andril_social.social_interest_disclosures'
                        ]) name LEFT JOIN pg_class r ON r.oid=to_regclass(name)
                            WHERE r.oid IS NULL OR NOT row_security_active(r.oid) OR pg_has_role(current_user,r.relowner,'MEMBER')
                                OR has_any_column_privilege(r.oid,'SELECT,INSERT,UPDATE,REFERENCES')
                                OR has_table_privilege(r.oid,'DELETE,TRUNCATE')) AS "Value"
                        """).SingleAsync(cancellationToken);
                    if (!disclosureReady) throw new InvalidOperationException("Received Likes database privileges are invalid.");
                }
                if (runtime.ExplicitEligibility)
                {
                    var eligibilityReady = await database.Database.SqlQuery<bool>($"""
                        SELECT coalesce(has_function_privilege(
                            to_regprocedure('andril_social.read_social_matching_eligibility(uuid,uuid,integer)'),
                            'EXECUTE'), false) AS "Value"
                        """).SingleAsync(cancellationToken);
                    if (!eligibilityReady) throw new InvalidOperationException("Social matching explicit eligibility privilege is invalid.");
                }
                await transaction.RollbackAsync(cancellationToken);
            }
            catch (Exception error) when (error is DbException or TimeoutException or InvalidOperationException { InnerException: DbException or TimeoutException })
            {
                throw new InvalidOperationException("Social matching database verification failed.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
