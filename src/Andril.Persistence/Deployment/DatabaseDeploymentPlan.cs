using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Andril.Persistence.Deployment;

/// <summary>
/// Authoritative, dependency-ordered deployment manifest covering all 20 migration-backed
/// EF Core contexts plus external canonical entitlement SQL (<c>B05-T06</c>).
/// Never disables RLS or modifies previously merged migrations.
/// </summary>
public static class DatabaseDeploymentPlan
{
    public sealed record MigrationTrack(
        int Order,
        string Name,
        Type ContextType,
        string Schema,
        string HistoryTable,
        Func<NpgsqlConnection, DbContext> CreateDbContext);

    public sealed record OfflineVerificationResult(
        int TrackCount,
        IReadOnlyList<string> FailedTracks)
    {
        public bool AllClean => FailedTracks.Count == 0;
    }

    public sealed record DeploymentSummary(
        int MigratedTracks,
        bool CanonicalEntitlementsInstalled);

    public sealed record TrackMigrationInventory(int Order, string Name, IReadOnlyList<string> MigrationIds)
    {
        public int Count => MigrationIds.Count;
    }

    public sealed record CompiledMigrationInventory(
        IReadOnlyList<TrackMigrationInventory> Tracks)
    {
        public int TrackCount => Tracks.Count;
        public int TotalMigrationIdCount => Tracks.Sum(track => track.Count);
    }

    /// <summary>Offline EF migration ID inventory derived from compiled contexts (no database connection).</summary>
    public static CompiledMigrationInventory GetCompiledMigrationInventory()
    {
        const string offlineConnection = "Host=127.0.0.1;Database=andril_offline_inventory;Username=unused;Password=unused";
        var tracks = new List<TrackMigrationInventory>(OrderedTracks.Count);
        foreach (var track in OrderedTracks)
        {
            using var connection = new NpgsqlConnection(offlineConnection);
            using var db = track.CreateDbContext(connection);
            tracks.Add(new TrackMigrationInventory(
                track.Order,
                track.Name,
                db.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray()));
        }

        return new CompiledMigrationInventory(tracks);
    }

    public static IReadOnlyList<MigrationTrack> OrderedTracks { get; } =
    [
        new(1, "Accounts", typeof(AccountsDbContext), AccountsDbContextFactory.Schema, AccountsDbContextFactory.MigrationsHistoryTableName,
            cs => new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(AccountsDbContextFactory.MigrationsHistoryTableName, AccountsDbContextFactory.Schema)).Options)),
        new(2, "Economy", typeof(EconomyDbContext), EconomyDbContextFactory.Schema, EconomyDbContextFactory.MigrationsHistoryTableName,
            cs => new EconomyDbContext(new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(EconomyDbContextFactory.MigrationsHistoryTableName, EconomyDbContextFactory.Schema)).Options)),
        new(3, "FinancialAuthority", typeof(FinancialAuthorityDbContext), FinancialAuthorityDbContext.Schema, FinancialAuthorityDbContext.History,
            cs => new FinancialAuthorityDbContext(new DbContextOptionsBuilder<FinancialAuthorityDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(FinancialAuthorityDbContext.History, FinancialAuthorityDbContext.Schema)).Options)),
        new(4, "Social", typeof(SocialDbContext), SocialDbContext.Schema, SocialDbContextFactory.MigrationsHistoryTableName,
            cs => new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(SocialDbContextFactory.MigrationsHistoryTableName, SocialDbContext.Schema)).Options)),
        new(5, "SocialRuntime", typeof(SocialRuntimeDbContext), "andril_social", "__EFMigrationsHistory_SocialRuntime",
            cs => new SocialRuntimeDbContext(new DbContextOptionsBuilder<SocialRuntimeDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_SocialRuntime", "andril_social")).Options)),
        new(6, "Groups", typeof(GroupsDbContext), GroupsDbContext.Schema, GroupsDbContextFactory.MigrationsHistoryTableName,
            cs => new GroupsDbContext(new DbContextOptionsBuilder<GroupsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(GroupsDbContextFactory.MigrationsHistoryTableName, GroupsDbContext.Schema)).Options)),
        new(7, "Learning", typeof(LearningDbContext), "andril_learning", "__EFMigrationsHistory_Learning",
            cs => new LearningDbContext(new DbContextOptionsBuilder<LearningDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Learning", "andril_learning")).Options)),
        new(8, "LearningCatalogue", typeof(LearningCatalogueDbContext), "andril_learning", "__EFMigrationsHistory_LearningCatalogue",
            cs => new LearningCatalogueDbContext(new DbContextOptionsBuilder<LearningCatalogueDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningCatalogue", "andril_learning")).Options)),
        new(9, "LearningCircles", typeof(LearningCirclesDbContext), "andril_learning", "__EFMigrationsHistory_LearningCircles",
            cs => new LearningCirclesDbContext(new DbContextOptionsBuilder<LearningCirclesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningCircles", "andril_learning")).Options)),
        new(10, "LearningPeerActivities", typeof(LearningPeerActivitiesDbContext), "andril_learning", "__EFMigrationsHistory_LearningPeers",
            cs => new LearningPeerActivitiesDbContext(new DbContextOptionsBuilder<LearningPeerActivitiesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPeers", "andril_learning")).Options)),
        new(11, "LearningPrivateActivities", typeof(LearningPrivateActivitiesDbContext), "andril_learning", "__EFMigrationsHistory_LearningPrivateActivities",
            cs => new LearningPrivateActivitiesDbContext(new DbContextOptionsBuilder<LearningPrivateActivitiesDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPrivateActivities", "andril_learning")).Options)),
        new(12, "LearningPublications", typeof(LearningPublicationsDbContext), "andril_learning", "__EFMigrationsHistory_LearningPublications",
            cs => new LearningPublicationsDbContext(new DbContextOptionsBuilder<LearningPublicationsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningPublications", "andril_learning")).Options)),
        new(13, "LearningXpRead", typeof(LearningXpReadDbContext), "andril_learning", "__EFMigrationsHistory_LearningXpRead",
            cs => new LearningXpReadDbContext(new DbContextOptionsBuilder<LearningXpReadDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_LearningXpRead", "andril_learning")).Options)),
        new(14, "LearningAi", typeof(LearningAiDbContext), LearningAiDbContext.Schema, LearningAiDbContext.HistoryTable,
            cs => new LearningAiDbContext(new DbContextOptionsBuilder<LearningAiDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable(LearningAiDbContext.HistoryTable, LearningAiDbContext.Schema)).Options)),
        new(15, "Diary", typeof(DiaryDbContext), "andril_diary", "__EFMigrationsHistory_Diary",
            cs => new DiaryDbContext(new DbContextOptionsBuilder<DiaryDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Diary", "andril_diary")).Options)),
        new(16, "HobbiesGallery", typeof(HobbiesGalleryDbContext), HobbiesDatabaseOptions.Schema, "__EFMigrationsHistory_Gallery",
            cs => new HobbiesGalleryDbContext(new DbContextOptionsBuilder<HobbiesGalleryDbContext>().UseNpgsql(cs, HobbiesDatabaseOptions.ConfigureGalleryHistory).Options)),
        new(17, "HobbiesMap", typeof(HobbiesMapDbContext), HobbiesDatabaseOptions.Schema, "__EFMigrationsHistory_Map",
            cs => new HobbiesMapDbContext(new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(cs, HobbiesDatabaseOptions.ConfigureMapHistory).Options)),
        new(18, "HobbiesCommunity", typeof(HobbiesCommunityDbContext), "andril_hobbies", "__EFMigrationsHistory_HobbiesCommunity",
            cs => new HobbiesCommunityDbContext(new DbContextOptionsBuilder<HobbiesCommunityDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_HobbiesCommunity", "andril_hobbies")).Options)),
        new(19, "MessagingStore", typeof(MessagingStoreDbContext), "andril_chat", "__EFMigrationsHistory_Messaging",
            cs => new MessagingStoreDbContext(new DbContextOptionsBuilder<MessagingStoreDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Messaging", "andril_chat")).Options)),
        new(20, "Notifications", typeof(NotificationsDbContext), "andril_notifications", "__EFMigrationsHistory_Notifications",
            cs => new NotificationsDbContext(new DbContextOptionsBuilder<NotificationsDbContext>().UseNpgsql(cs, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Notifications", "andril_notifications")).Options))
    ];

    // The session pooler ignores startup Options. Select and verify the owner on
    // the physical connection that EF will use, before EF can issue migration SQL.
    internal static async Task<NpgsqlConnection> OpenTrackConnectionAsync(
        string connectionString, MigrationTrack track, CancellationToken cancellationToken)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        var login = (settings.Username ?? string.Empty).Split('.')[0];
        var dedicated = login == "andril_deployment_migrator";
        if (dedicated)
        {
            if (!string.IsNullOrEmpty(settings.Options))
                throw new InvalidOperationException("Deployment owner selection rejects caller options.");
            settings.Pooling = false;
        }
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            if (dedicated)
            {
                var owner = track.Order == 1 ? "andril_accounts_migrator" : "andril_application_owner";
                await using (var verifyLogin = new NpgsqlCommand("SELECT current_user::text = @login AND session_user::text = @login AND pg_has_role(session_user, @owner, 'SET')", connection))
                {
                    verifyLogin.Parameters.AddWithValue("login", login);
                    verifyLogin.Parameters.AddWithValue("owner", owner);
                    if (await verifyLogin.ExecuteScalarAsync(cancellationToken) is not true)
                        throw new InvalidOperationException("Dedicated login or SET-only owner membership differs.");
                }
                // Owner is chosen from two constants, never from caller input.
                await using (var selectRole = new NpgsqlCommand($"SET ROLE {owner}", connection))
                    await selectRole.ExecuteNonQueryAsync(cancellationToken);
                await using var verifyOwner = new NpgsqlCommand("SELECT current_user::text = @owner AND session_user::text = @login", connection);
                verifyOwner.Parameters.AddWithValue("owner", owner);
                verifyOwner.Parameters.AddWithValue("login", login);
                if (await verifyOwner.ExecuteScalarAsync(cancellationToken) is not true)
                    throw new InvalidOperationException("Effective migration owner was not established.");
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
    public static OfflineVerificationResult VerifyAllTracksOffline()
    {
        const string offlineConnection = "Host=127.0.0.1;Database=andril_offline_check;Username=unused;Password=unused";
        var failed = new List<string>();
        var distinctHistoryKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var track in OrderedTracks)
        {
            if (!distinctHistoryKeys.Add($"{track.Schema}.{track.HistoryTable}"))
            {
                failed.Add($"{track.Name}: duplicate history table {track.Schema}.{track.HistoryTable}");
            }

            using var connection = new NpgsqlConnection(offlineConnection);
            using var db = track.CreateDbContext(connection);
            if (!db.Database.GetMigrations().Any())
            {
                failed.Add($"{track.Name}: no EF migrations found");
                continue;
            }

            // Contexts using a ModelSnapshot (19 of 20 tracks) must stay strictly aligned; raw-SQL-only
            // frozen tracks without a generated ModelSnapshot (LearningAi) require their initial migration.
            if (db.GetService<IMigrationsAssembly>().ModelSnapshot is not null
                && db.Database.HasPendingModelChanges())
            {
                failed.Add($"{track.Name}: pending EF model changes");
            }
        }

        return new OfflineVerificationResult(OrderedTracks.Count, failed);
    }

    public static async Task<DeploymentSummary> DeployAllAsync(
        string connectionString,
        string? installCanonicalEntitlementsSql = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var host = builder.Host ?? string.Empty;
        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal);

        if (!isLoopback && builder.SslMode < SslMode.VerifyFull)
        {
            throw new InvalidOperationException("Non-loopback PostgreSQL deployments require SslMode=VerifyFull.");
        }

        // Reject unknown or out-of-order history entries before the first DDL statement.
        // EF's per-track migration call alone does not establish this whole-plan boundary.
        await VerifyAppliedMigrationPrefixesAsync(connectionString, cancellationToken);

        if (isLoopback && !await AuthSessionsStubExistsAsync(connectionString, cancellationToken))
            await EnsureDisposableAuthSessionsStubAsync(connectionString, cancellationToken);

        var migrated = 0;
        var installedEntitlements = false;
        foreach (var track in OrderedTracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Canonical entitlements are a dependency of Groups, not a post-deployment step.
            if (track.ContextType == typeof(GroupsDbContext)
                && !string.IsNullOrWhiteSpace(installCanonicalEntitlementsSql))
            {
                await using var conn = await OpenTrackConnectionAsync(connectionString, track, cancellationToken);
                var state = await ReadCanonicalEntitlementStateAsync(conn, cancellationToken);
                if (state == 1)
                {
                    await using var cmd = new NpgsqlCommand(installCanonicalEntitlementsSql, conn);
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                    if (await ReadCanonicalEntitlementStateAsync(conn, cancellationToken) != 2)
                        throw new InvalidOperationException("Canonical entitlement installation did not produce the expected objects.");
                }
                else if (state != 2)
                    throw new InvalidOperationException("Canonical entitlement objects are partial or incompatible; review before retry.");
                installedEntitlements = true;
            }

            await using var trackConnection = await OpenTrackConnectionAsync(connectionString, track, cancellationToken);
            await using var db = track.CreateDbContext(trackConnection);
            try { await db.Database.MigrateAsync(cancellationToken); } catch (Exception error) { throw new InvalidOperationException($"Migration track {track.Name} failed: {error.Message}", error); }
            var expected = db.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
            var actual = (await db.Database.GetAppliedMigrationsAsync(cancellationToken))
                .Order(StringComparer.Ordinal).ToArray();
            if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                throw new InvalidOperationException($"Migration history mismatch in {track.Name}.");
            if (track.Order == 1 && (builder.Username ?? string.Empty).Split('.')[0] == "andril_deployment_migrator")
            {
                await using var owner = await OpenTrackConnectionAsync(connectionString, track, cancellationToken);
                await using var grant = new NpgsqlCommand("""
                    GRANT USAGE ON SCHEMA andril_identity TO andril_application_owner;
                    GRANT SELECT, REFERENCES ON TABLE andril_identity.accounts,
                        andril_identity.private_module_profiles, andril_identity.account_demographics,
                        andril_identity.account_module_lifecycles, andril_identity.account_owner_states,
                        andril_identity.account_policy_records, andril_identity.account_privacy_settings,
                        andril_identity.account_starter_memberships TO andril_application_owner;
                    """, owner);
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }            migrated++;
        }

        return new DeploymentSummary(migrated, installedEntitlements);
    }

    private static async Task<bool> AuthSessionsStubExistsAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT to_regclass('auth.sessions') IS NOT NULL", conn);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Minimal Supabase-auth parity for loopback disposable PostgreSQL only.
    /// Production hosts already expose <c>auth.sessions</c> from the auth provider.
    /// </summary>
    public static async Task EnsureDisposableAuthSessionsStubAsync(
        string connectionString,
        CancellationToken cancellationToken = default,
        params string[] grantSelectToRoles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var host = builder.Host ?? string.Empty;
        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal);
        if (!isLoopback)
            throw new InvalidOperationException("Auth session stubs are only permitted on loopback disposable databases.");

        var database = builder.Database ?? string.Empty;
        if (database.Length == 0
            || (!database.Equals("postgres", StringComparison.Ordinal)
                && !database.StartsWith("andril_m2_test_", StringComparison.Ordinal)
                && !database.StartsWith("andril_social_test_", StringComparison.Ordinal)
                && !database.StartsWith("andril_m2_qa_", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "Auth session stubs are only permitted on disposable integration-test database names.");
        }

        var roles = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(builder.Username))
            roles.Add(builder.Username);
        foreach (var role in grantSelectToRoles)
        {
            if (!string.IsNullOrWhiteSpace(role))
                roles.Add(role);
        }

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        var quoting = new NpgsqlCommandBuilder();
        await using (var cmd = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS auth;
            CREATE TABLE IF NOT EXISTS auth.sessions (
                id uuid PRIMARY KEY,
                user_id uuid NOT NULL,
                not_after timestamptz NULL);
            REVOKE ALL ON SCHEMA auth FROM PUBLIC;
            REVOKE ALL ON TABLE auth.sessions FROM PUBLIC;
            """, conn))
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var role in roles)
        {
            var quoted = quoting.QuoteIdentifier(role);
            await using var grant = new NpgsqlCommand($"""
                GRANT USAGE ON SCHEMA auth TO {quoted};
                GRANT SELECT ON auth.sessions TO {quoted};
                """, conn);
            await grant.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var known = new NpgsqlCommand("""
            DO $grant$ BEGIN
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'andril_application_owner') THEN
                    GRANT USAGE ON SCHEMA auth TO andril_application_owner;
                    GRANT SELECT ON auth.sessions TO andril_application_owner;
                END IF;
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'andril_accounts_migrator') THEN
                    GRANT USAGE ON SCHEMA auth TO andril_accounts_migrator;
                    GRANT SELECT ON auth.sessions TO andril_accounts_migrator;
                END IF;
            END $grant$;
            """, conn))
        {
            await known.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public static async Task VerifyAppliedMigrationPrefixesAsync(
        string connectionString, CancellationToken cancellationToken = default)
    {
        foreach (var track in OrderedTracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var trackConnection = await OpenTrackConnectionAsync(connectionString, track, cancellationToken);
            await using var db = track.CreateDbContext(trackConnection);
            var source = db.Database.GetMigrations().Order(StringComparer.Ordinal).ToArray();
            var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken))
                .Order(StringComparer.Ordinal).ToArray();
            if (applied.Length > source.Length ||
                !applied.SequenceEqual(source.Take(applied.Length), StringComparer.Ordinal))
                throw new InvalidOperationException($"Migration history is incompatible in {track.Name}.");
        }
    }

    // 1 = Economy's base table only, 2 = complete canonical installation,
    // 0 = partial/incompatible. Never infer completion from one object alone.
    private static async Task<int> ReadCanonicalEntitlementStateAsync(NpgsqlConnection conn,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT
              to_regclass('andril_economy.premium_entitlements') IS NOT NULL,
              to_regclass('andril_economy.premium_entitlement_transitions') IS NOT NULL,
              to_regprocedure('andril_economy.subscription_transition_revision(uuid)') IS NOT NULL,
              to_regprocedure('andril_economy.apply_subscription_transition(uuid,uuid,timestamptz,integer,timestamptz,text,text)') IS NOT NULL,
              EXISTS (SELECT 1 FROM pg_catalog.pg_constraint
                  WHERE conrelid = to_regclass('andril_economy.premium_entitlements')
                    AND conname = 'ck_premium_entitlements_supported_state'
                    AND contype = 'c' AND convalidated),
              EXISTS (SELECT 1 FROM pg_catalog.pg_class c
                  WHERE c.oid = to_regclass('andril_economy.premium_entitlements')
                    AND c.relkind = 'r' AND c.relowner = current_user::regrole
                    AND c.relrowsecurity AND NOT c.relforcerowsecurity),
              EXISTS (SELECT 1 FROM pg_catalog.pg_class c
                  WHERE c.oid = to_regclass('andril_economy.premium_entitlement_transitions')
                    AND c.relkind = 'r' AND c.relowner = current_user::regrole
                    AND c.relrowsecurity),
              EXISTS (SELECT 1 FROM pg_catalog.pg_proc p
                  WHERE p.oid = to_regprocedure('andril_economy.apply_subscription_transition(uuid,uuid,timestamptz,integer,timestamptz,text,text)')
                    AND p.proowner = current_user::regrole AND p.prosecdef),
              EXISTS (SELECT 1 FROM pg_catalog.pg_proc p
                  WHERE p.oid = to_regprocedure('andril_economy.subscription_transition_revision(uuid)')
                    AND p.proowner = current_user::regrole AND p.prosecdef)
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var baseTable = reader.GetBoolean(0);
        var additions = Enumerable.Range(1, 4).Select(reader.GetBoolean).ToArray();
        var protections = Enumerable.Range(5, 4).All(reader.GetBoolean);
        if (additions.All(x => !x)) return 1;
        return baseTable && additions.All(x => x) && protections ? 2 : 0;
    }
}
