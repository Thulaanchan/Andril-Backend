using System.Data.Common;
using Andril.API.Authorization.Groups;
using Andril.API.Integrations.Groups;
using Andril.Common.Accounts.Onboarding;
using Andril.Common.Accounts.Profiles;
using Andril.Groups.Interfaces;
using Andril.Groups.Lifecycle;
using Andril.Groups.Services;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Groups;
using Andril.Shared.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Andril.API.Extensions;

internal sealed record HobbiesClubC04Options(bool EnforceC04Completion);

public static class SharedGroupsRuntimeExtensions
{
    public static IServiceCollection AddVerifiedHobbiesClubs(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.GetValue<bool>("Hobbies:Clubs:Enabled"))
        {
            return services;
        }

        // Reject any Events configuration under Hobbies Clubs because Hobbies explicitly excludes Events.
        if (configuration.GetValue<bool>("Hobbies:Clubs:EnableEvents")
            || configuration.GetValue<bool>("Hobbies:Events:Enabled"))
        {
            throw new InvalidOperationException("Hobbies Clubs excludes Event capabilities.");
        }

        var clubsRole = configuration["Hobbies:Clubs:RuntimeRole"] ?? configuration["SharedGroups:RuntimeRole"];
        var configured = new ConfigurationBuilder()
            .AddConfiguration(configuration)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SharedGroups:EnablePersistence"] = "true",
                ["SharedGroups:EnableHobbies"] = "true",
                ["SharedGroups:EnforceHobbiesC04Completion"] = "true",
                ["SharedGroups:RuntimeRole"] = clubsRole
            })
            .Build();

        return services.AddVerifiedSharedGroupsPersistence(configured);
    }

    public static IServiceCollection AddVerifiedSharedGroupsPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("SharedGroups:EnablePersistence")) return services;
        var role = configuration["SharedGroups:RuntimeRole"];
        var connection = configuration.GetConnectionString("AndrilAccounts");
        if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Shared Groups requires an Accounts connection and a restricted runtime role.");

        NpgsqlConnectionStringBuilder settings;
        try { settings = new(connection) { IncludeErrorDetail = false, PersistSecurityInfo = false }; }
        catch (ArgumentException) { throw new InvalidOperationException("The Shared Groups database configuration is invalid."); }
        if (string.IsNullOrWhiteSpace(settings.Host) || string.IsNullOrWhiteSpace(settings.Database))
            throw new InvalidOperationException("The Shared Groups database configuration is invalid.");

        var modules = new HashSet<string>(StringComparer.Ordinal);
        if (configuration.GetValue<bool>("SharedGroups:EnableLearning")) modules.Add("learning");
        if (configuration.GetValue<bool>("SharedGroups:EnableHobbies")) modules.Add("hobbies");
        if (configuration.GetValue<bool>("SharedGroups:EnableSocial")) modules.Add("social");
        if (modules.Count == 0) throw new InvalidOperationException("Enable at least one explicit Shared Groups module.");

        var enforceHobbiesC04 = configuration.GetValue<bool>("SharedGroups:EnforceHobbiesC04Completion")
            || configuration.GetValue<bool>("Hobbies:Clubs:Enabled");
        services.AddSingleton(new GroupsRuntime(role, modules));
        services.TryAddSingleton(new HobbiesClubC04Options(enforceHobbiesC04));
        services.AddDbContext<GroupsDbContext>(options => options.UseNpgsql(settings.ConnectionString, provider =>
            provider.MigrationsHistoryTable(GroupsDbContextFactory.MigrationsHistoryTableName, GroupsDbContext.Schema)));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped(provider => new GroupsPostgresScope(provider.GetRequiredService<AccountsDbContext>(),
            provider.GetRequiredService<DbContextOptions<GroupsDbContext>>(), provider.GetRequiredService<IPrivateProfileService>(),
            provider.GetRequiredService<ICurrentUser>(), role, modules, enforceHobbiesC04));
        services.TryAddScoped(provider => new PostgresGroupAuthorityWriter(provider.GetRequiredService<DbContextOptions<GroupsDbContext>>(),
            provider.GetRequiredService<ICurrentUser>(), provider.GetRequiredService<IOnboardingIdentity>(), role, modules));
        services.TryAddScoped<PostgresGroupEntryRepository>();
        services.TryAddScoped<IGroupEntryRepository>(provider => provider.GetRequiredService<PostgresGroupEntryRepository>());
        services.TryAddScoped<IGroupAuthoritativeEvidenceProvider, PostgresGroupEvidenceProvider>();
        services.TryAddScoped<IGroupMembershipTransactionRepository, PostgresGroupMembershipTransactionRepository>();
        services.TryAddScoped<PostgresGroupReadRepository>();
        services.TryAddScoped<IGroupDiscoveryReadRepository>(provider => provider.GetRequiredService<PostgresGroupReadRepository>());
        services.TryAddScoped<IGroupPersonalParticipationReadRepository>(provider => provider.GetRequiredService<PostgresGroupReadRepository>());
        services.TryAddScoped<PostgresGroupHostRequests>();
        services.TryAddScoped(provider => new GroupMembershipOperationService(
            provider.GetRequiredService<IGroupMembershipTransactionRepository>(),
            provider.GetRequiredService<IGroupAuthoritativeEvidenceProvider>(), provider.GetRequiredService<IGroupActorContext>()));
        services.TryAddScoped<IGroupMembershipOperationService>(provider => provider.GetRequiredService<GroupMembershipOperationService>());
        services.TryAddScoped<GroupManagementService>();
        services.AddGroupActorContextServices();
        services.AddGroupDiscoveryServices();
        services.AddGroupPersonalParticipationServices();
        services.TryAddSingleton<GroupDormancyCoordinator>();
        services.TryAddScoped<IGroupLifecycleTransactionAuthority, PostgresGroupLifecycleTransactionAuthority>();
        services.TryAddScoped<IGroupMessageActivityAuthority, PostgresGroupMessageActivityAuthority>();
        services.TryAddScoped<PostgresGroupLifecycleRepository>();

        if (configuration.GetValue<bool>("SharedGroups:EnableDormancyWorker"))
        {
            var pollingSeconds = configuration.GetValue<int?>("SharedGroups:DormancyWorker:PollingIntervalSeconds") ?? 3600;
            var batchSize = configuration.GetValue<int?>("SharedGroups:DormancyWorker:BatchSize") ?? GroupDormancyWorker.DefaultBatchSize;

            services.AddHostedService<GroupDormancyWorker>(provider =>
            {
                var coordinator = provider.GetRequiredService<GroupDormancyCoordinator>();
                var logger = provider.GetRequiredService<ILogger<GroupDormancyWorker>>();
                var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
                var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

                return new GroupDormancyWorker(
                    coordinator,
                    logger,
                    clock,
                    TimeSpan.FromSeconds(pollingSeconds),
                    batchSize,
                    candidateProvider: async (batch, ct) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var repo = scope.ServiceProvider.GetRequiredService<PostgresGroupLifecycleRepository>();
                        return await repo.GetDormancyCandidatesAsync(batch, ct);
                    },
                    activityProvider: async (group, ct) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var repo = scope.ServiceProvider.GetRequiredService<PostgresGroupLifecycleRepository>();
                        return await repo.GetMessageActivityEvidenceAsync(group, ct);
                    },
                    archivalAction: async (group, reqId, rev, ct) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var repo = scope.ServiceProvider.GetRequiredService<PostgresGroupLifecycleRepository>();
                        return await repo.ArchiveAsync(group, reqId, rev, ct);
                    },
                    requestIdGenerator: null,
                    deletionAction: async (group, reqId, rev, ct) =>
                    {
                        await using var scope = scopeFactory.CreateAsyncScope();
                        var repo = scope.ServiceProvider.GetRequiredService<PostgresGroupLifecycleRepository>();
                        return await repo.CompleteDeletionAsync(group, reqId, rev, ct);
                    },
                    holdChecker: null, // Fail closed: no deletion without genuine M6 hold authority
                    cleanupChecker: null); // Fail closed: no deletion without genuine M2/M4 cleanup acceptance
            });
        }

        services.AddHostedService<GroupsStartupCheck>();
        return services;
    }

    private sealed record GroupsRuntime(string Role, IReadOnlySet<string> Modules);

    private sealed class GroupsStartupCheck(IServiceScopeFactory services, GroupsRuntime runtime) : IHostedService
    {
        public async Task StartAsync(CancellationToken token)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var groups = scope.ServiceProvider.GetRequiredService<GroupsDbContext>();
                var accounts = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
                var groupSettings = new NpgsqlConnectionStringBuilder(groups.Database.GetConnectionString());
                var accountSettings = new NpgsqlConnectionStringBuilder(accounts.Database.GetConnectionString());
                if (groupSettings.Host != accountSettings.Host || groupSettings.Port != accountSettings.Port
                    || groupSettings.Database != accountSettings.Database || groupSettings.Username != accountSettings.Username
                    || (await groups.Database.GetPendingMigrationsAsync(token)).Any())
                    throw new InvalidOperationException("Shared Groups requires current Group migrations on the same database as Accounts.");

                await using var transaction = await groups.Database.BeginTransactionAsync(token);
                await VerifyAuthorityAsync(groups, token);
                await VerifyEntitlementInstallationAsync(groups, token);
                await groups.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('role', {runtime.Role}, true)", token);
                await VerifyRuntimeAsync(groups, token);
                await transaction.RollbackAsync(token);
            }
            catch (Exception error) when (error is DbException or TimeoutException
                or InvalidOperationException { InnerException: DbException or TimeoutException })
            {
                throw new InvalidOperationException("Shared Groups database verification failed.");
            }
        }

        private async Task VerifyAuthorityAsync(GroupsDbContext groups, CancellationToken token)
        {
            bool ready = await groups.Database.SqlQuery<bool>($"""
                SELECT NOT EXISTS (
                    SELECT FROM (VALUES
                        ('andril_groups.creator_entitlement(uuid,text)', 'andril_economy.premium_entitlements', true),
                        ('andril_groups.pair_is_blocked(uuid,uuid,text)', 'andril_social.social_profile_blocks', {runtime.Modules.Contains("social")}),
                        ('andril_groups.profile_is_restricted(uuid,text)', 'andril_social.social_profile_restrictions', {runtime.Modules.Contains("social")})
                    ) AS dependencies(signature, relation_name, required)
                    LEFT JOIN pg_namespace fn ON fn.nspname = split_part(dependencies.signature, '.', 1)
                    LEFT JOIN pg_proc f ON f.pronamespace = fn.oid
                        AND f.proname || '(' || replace(oidvectortypes(f.proargtypes), ', ', ',') || ')' = split_part(dependencies.signature, '.', 2)
                    LEFT JOIN pg_namespace rn ON rn.nspname = split_part(dependencies.relation_name, '.', 1)
                    LEFT JOIN pg_class relation ON relation.relnamespace = rn.oid
                        AND relation.relname = split_part(dependencies.relation_name, '.', 2)
                    LEFT JOIN pg_roles owner_role ON owner_role.oid = f.proowner
                    WHERE dependencies.required AND (f.oid IS NULL OR relation.oid IS NULL OR NOT f.prosecdef
                        OR NOT has_schema_privilege(f.proowner, relation.relnamespace, 'USAGE')
                        OR NOT has_table_privilege(f.proowner, relation.oid, 'SELECT')
                        OR (dependencies.relation_name = 'andril_economy.premium_entitlements' AND
                            (relation.relkind NOT IN ('r', 'p')
                             OR NOT has_table_privilege(f.proowner, relation.oid, 'UPDATE,DELETE,TRUNCATE')
                             OR EXISTS (SELECT FROM (VALUES ('account_id', 'uuid'), ('tier', 'integer'),
                                    ('is_active', 'boolean'), ('expires_at_utc', 'timestamp with time zone')) AS required(column_name, column_type)
                                WHERE NOT EXISTS (SELECT FROM pg_attribute attribute WHERE attribute.attrelid = relation.oid
                                    AND attribute.attname = required.column_name AND NOT attribute.attisdropped
                                    AND attribute.atttypid = to_regtype(required.column_type)))))
                        OR (relation.relrowsecurity AND NOT (owner_role.rolsuper OR owner_role.rolbypassrls
                            OR (NOT relation.relforcerowsecurity AND pg_has_role(f.proowner, relation.relowner, 'USAGE'))
                            OR (dependencies.relation_name LIKE 'andril_social.%'
                                AND EXISTS (SELECT FROM pg_policy p WHERE p.polrelid = relation.oid AND p.polname = 'social_safety_authority'
                                    AND p.polpermissive AND p.polcmd IN ('*','r') AND pg_get_expr(p.polqual, p.polrelid) = 'true'
                                    AND EXISTS (SELECT FROM unnest(p.polroles) role_id WHERE
                                        CASE WHEN role_id = 0 THEN true ELSE pg_has_role(f.proowner, role_id, 'USAGE') END))
                                AND NOT EXISTS (SELECT FROM pg_policy p WHERE p.polrelid = relation.oid AND NOT p.polpermissive
                                    AND p.polcmd IN ('*','r') AND EXISTS (SELECT FROM unnest(p.polroles) role_id WHERE
                                        CASE WHEN role_id = 0 THEN true ELSE pg_has_role(f.proowner, role_id, 'USAGE') END)))))
                        OR (dependencies.relation_name LIKE 'andril_social.%' AND NOT coalesce(
                            has_function_privilege(f.proowner, (SELECT p.oid FROM pg_proc p JOIN pg_namespace pn ON pn.oid = p.pronamespace
                                WHERE pn.nspname = 'andril_social' AND p.proname = 'social_safety_lock' AND p.pronargs = 0), 'EXECUTE'), false)))
                ) AS "Value"
                """).SingleAsync(token);
            if (!ready) throw new InvalidOperationException("A selected Shared Groups module lacks its canonical database authority.");
        }

        private static async Task VerifyEntitlementInstallationAsync(GroupsDbContext groups, CancellationToken token)
        {
            bool ready = await groups.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (
                    SELECT FROM pg_namespace econ_ns
                    JOIN pg_class entitlement ON entitlement.relnamespace = econ_ns.oid AND entitlement.relname = 'premium_entitlements'
                    JOIN pg_class journal ON journal.relnamespace = econ_ns.oid AND journal.relname = 'premium_entitlement_transitions'
                    JOIN pg_proc apply ON apply.pronamespace = econ_ns.oid AND apply.proname = 'apply_subscription_transition'
                        AND replace(oidvectortypes(apply.proargtypes), ', ', ',') = 'uuid,uuid,timestamp with time zone,integer,timestamp with time zone,text,text'
                    JOIN pg_proc revision ON revision.pronamespace = econ_ns.oid AND revision.proname = 'subscription_transition_revision'
                        AND replace(oidvectortypes(revision.proargtypes), ', ', ',') = 'uuid'
                    WHERE econ_ns.nspname = 'andril_economy'
                        AND entitlement.relrowsecurity AND NOT entitlement.relforcerowsecurity
                        AND journal.relkind = 'r' AND journal.relrowsecurity AND NOT journal.relforcerowsecurity
                        AND apply.prosecdef AND revision.prosecdef AND apply.proowner = entitlement.relowner
                        AND apply.proowner = journal.relowner AND revision.proowner = apply.proowner
                        AND EXISTS (SELECT FROM pg_constraint constraint_record WHERE constraint_record.conrelid = entitlement.oid
                            AND constraint_record.conname = 'ck_premium_entitlements_supported_state' AND constraint_record.convalidated)
                        AND NOT EXISTS (SELECT FROM aclexplode(coalesce(apply.proacl, acldefault('f', apply.proowner)))
                            WHERE grantee = 0 AND privilege_type = 'EXECUTE')
                        AND NOT EXISTS (SELECT FROM aclexplode(coalesce(revision.proacl, acldefault('f', revision.proowner)))
                            WHERE grantee = 0 AND privilege_type = 'EXECUTE')
                        AND NOT EXISTS (SELECT FROM (VALUES (entitlement.relacl, entitlement.relowner), (journal.relacl, journal.relowner))
                            AS protected(acl, owner) CROSS JOIN LATERAL aclexplode(coalesce(protected.acl, acldefault('r', protected.owner)))
                            WHERE grantee <> protected.owner AND privilege_type IN ('INSERT', 'UPDATE', 'DELETE', 'TRUNCATE'))
                        AND NOT EXISTS (SELECT FROM pg_attribute attribute CROSS JOIN LATERAL aclexplode(attribute.attacl) grant_entry
                            WHERE attribute.attrelid IN (entitlement.oid, journal.oid) AND NOT attribute.attisdropped
                                AND grant_entry.grantee <> entitlement.relowner AND grant_entry.privilege_type IN ('INSERT', 'UPDATE'))
                        AND EXISTS (SELECT FROM aclexplode(apply.proacl) grant_entry JOIN pg_roles provisioner ON provisioner.oid = grant_entry.grantee
                            WHERE grant_entry.privilege_type = 'EXECUTE' AND provisioner.rolcanlogin AND NOT provisioner.rolsuper
                                AND NOT provisioner.rolbypassrls AND NOT provisioner.rolcreaterole AND NOT provisioner.rolcreatedb
                                AND NOT pg_has_role(provisioner.oid, apply.proowner, 'MEMBER')
                                AND has_schema_privilege(provisioner.oid, apply.pronamespace, 'USAGE')
                                AND has_function_privilege(provisioner.oid, revision.oid, 'EXECUTE')
                                AND NOT has_any_column_privilege(provisioner.oid, entitlement.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                                AND NOT has_any_column_privilege(provisioner.oid, journal.oid, 'SELECT,INSERT,UPDATE,REFERENCES'))
                ) AS "Value"
                """).SingleAsync(token);
            if (!ready) throw new InvalidOperationException("Shared Groups requires the restricted canonical entitlement installation.");
        }

        private static async Task VerifyRuntimeAsync(GroupsDbContext groups, CancellationToken token)
        {
            bool ready = await groups.Database.SqlQueryRaw<bool>("""
                SELECT (current_user <> session_user AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb AND NOT rolcreaterole
                    AND has_schema_privilege('andril_groups', 'USAGE') AND NOT has_schema_privilege('andril_groups', 'CREATE')
                    AND NOT EXISTS (SELECT FROM pg_namespace schema WHERE schema.nspname = 'andril_economy'
                        AND (has_schema_privilege(schema.oid, 'CREATE') OR EXISTS (SELECT FROM pg_proc authority
                            WHERE authority.pronamespace = schema.oid
                                AND authority.proname IN ('apply_subscription_transition', 'subscription_transition_revision')
                                AND has_function_privilege(authority.oid, 'EXECUTE'))))
                    AND NOT EXISTS (SELECT FROM unnest(ARRAY[
                        'andril_groups.owns_current_profile(uuid,text)', 'andril_groups.read_group_details(uuid,text,uuid)',
                        'andril_groups.create_group(uuid,text,integer,uuid,text,text,text,boolean)',
                        'andril_groups.update_group(uuid,text,uuid,text,text,text,boolean,bigint)',
                        'andril_groups.mutate_membership(uuid,text,uuid,uuid,text,bigint)', 'andril_groups.write_authority(text,uuid,text,boolean)',
                        'andril_groups.read_profile_evidence(uuid,text,uuid)', 'andril_groups.read_participation_evidence(uuid,text,uuid)',
                        'andril_groups.read_group_capacity(uuid,uuid)', 'andril_groups.read_discovery(uuid,text,integer,text,integer)',
                        'andril_groups.read_own_participation(uuid,text,uuid)', 'andril_groups.read_host_requests(uuid,text,uuid,uuid,integer)'
                    ]) AS functions(signature) WHERE NOT coalesce(has_function_privilege(to_regprocedure(signature), 'EXECUTE'), false))
                    AND NOT EXISTS (SELECT FROM unnest(ARRAY[
                        'andril_groups.groups', 'andril_groups.memberships', 'andril_groups.join_requests', 'andril_groups.capabilities',
                        'andril_groups.audit', 'andril_groups.classroom_host_grants', 'andril_groups.module_blocks',
                        'andril_groups.module_restrictions', 'andril_groups.moderator_grants', 'andril_groups.authority_audit'
                    ]) AS tables(name) LEFT JOIN pg_class relation ON relation.oid = to_regclass(tables.name)
                        WHERE relation.oid IS NULL OR NOT row_security_active(relation.oid)
                            OR pg_has_role(current_user, relation.relowner, 'MEMBER')
                            OR has_any_column_privilege(relation.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                            OR has_table_privilege(relation.oid, 'DELETE,TRUNCATE,TRIGGER'))
                    AND NOT EXISTS (SELECT FROM unnest(ARRAY[
                        'andril_identity.private_module_profiles', 'andril_identity.account_demographics', 'andril_identity.accounts',
                        'andril_economy.premium_entitlements', 'andril_economy.premium_entitlement_transitions', 'andril_social.social_profile_blocks', 'andril_social.social_profile_restrictions'
                    ]) AS tables(name)
                        JOIN pg_namespace schema ON schema.nspname = split_part(tables.name, '.', 1)
                        JOIN pg_class relation ON relation.relnamespace = schema.oid AND relation.relname = split_part(tables.name, '.', 2)
                        WHERE has_any_column_privilege(relation.oid, 'SELECT,INSERT,UPDATE,REFERENCES')
                            OR has_table_privilege(relation.oid, 'DELETE,TRUNCATE,TRIGGER'))
                ) AS "Value" FROM pg_roles WHERE rolname = current_user
                """).SingleAsync(token);
            if (!ready) throw new InvalidOperationException("Shared Groups database privileges are invalid.");
        }

        public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    }
}
