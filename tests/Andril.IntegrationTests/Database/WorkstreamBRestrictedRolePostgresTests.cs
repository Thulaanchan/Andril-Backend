using System.Security.Cryptography;
using Andril.Persistence.Configurations;
using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class WorkstreamBRestrictedRolePostgresTests
{
    [LocalPostgresFact]
    public async Task HobbiesGallery_RestrictedRole_IsFencedToSessionProfileAndPublicDenied()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var gallery = fixture.OpenGallery(fixture.OwnerConnection))
            await gallery.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var mediaA = Guid.NewGuid();
        var mediaB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies."GalleryMedia"
            ("Id","OwnerModuleProfileId","Module","Title","Category","MediaType","StorageObjectKey","IsPrivate","IsDeleted","CreatedAtUtc")
            VALUES
            ('{mediaA}', '{ownerA}', 'Hobbies', 'Owner A Photo', 'Nature', 'image/jpeg', 'obj-a', true, false, '{now:O}'),
            ('{mediaB}', '{ownerB}', 'Hobbies', 'Owner B Photo', 'Nature', 'image/jpeg', 'obj-b', true, false, '{now:O}');
            INSERT INTO andril_hobbies."GalleryPreferences" ("OwnerModuleProfileId", "CoverMediaId")
            VALUES ('{ownerA}', '{mediaA}'), ('{ownerB}', '{mediaB}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_schema_privilege('public', 'andril_hobbies', 'USAGE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.\"GalleryMedia\"', 'SELECT')"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies."GalleryMedia",
                andril_hobbies."GalleryPreferences",
                andril_hobbies."GalleryUploadOperations" TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();

        // Missing session profile -> 0 rows visible, insert denied by RLS.
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.\"GalleryMedia\""));
        var deniedInsert = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(runtime, $"""
            INSERT INTO andril_hobbies."GalleryMedia"
            ("Id","OwnerModuleProfileId","Module","Title","Category","MediaType","StorageObjectKey","IsPrivate","IsDeleted","CreatedAtUtc")
            VALUES ('{Guid.NewGuid()}', '{ownerB}', 'Hobbies', 'Spoofed', 'Nature', 'image/jpeg', 'obj-spoof', true, false, '{now:O}')
            """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedInsert.SqlState);

        // Bound to ownerA -> sees ONLY ownerA, foreign update/insert fail closed.
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.hobbies_profile', '{ownerA}', true)", tx);
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.\"GalleryMedia\"", tx));
        Assert.Equal(ownerA, await ScalarQueryAsync<Guid>(runtime, "SELECT \"OwnerModuleProfileId\" FROM andril_hobbies.\"GalleryMedia\"", tx));
        Assert.Equal(0, await ExecCountAsync(runtime, $"UPDATE andril_hobbies.\"GalleryMedia\" SET \"Title\"='Tamper' WHERE \"OwnerModuleProfileId\"='{ownerB}'", tx));
        await tx.CommitAsync();
    }

    [LocalPostgresFact]
    public async Task HobbiesMapAndFlightPoints_RestrictedRole_IsFencedAndLedgerImmutableAndCrossOwnerReversalDenied()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var map = fixture.OpenMap(fixture.OwnerConnection))
            await map.Database.MigrateAsync();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var attraction = Guid.NewGuid();
        var contribA = Guid.NewGuid();
        var sessionA = Guid.NewGuid();
        var grantA = Guid.NewGuid();
        var grantB = Guid.NewGuid();
        var contribB = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        const string emptyEvidence = "{}";
        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_hobbies.map_attractions (attraction_id, name, latitude, longitude)
            VALUES ('{attraction}', 'Harbour Overlook', 6.9271, 79.8612);
            INSERT INTO andril_hobbies.map_contribution_capture_sessions
            (session_id, owner_hobbies_module_profile_id, attraction_id, started_at_utc)
            VALUES ('{sessionA}', '{ownerA}', '{attraction}', '{now:O}'), ('{sessionB}', '{ownerB}', '{attraction}', '{now:O}');
            INSERT INTO andril_hobbies.map_contributions
            (contribution_id, owner_hobbies_module_profile_id, attraction_id, capture_session_id, private_photo_storage_object_key, description, location_evidence, submitted_at_utc, moderation_status)
            VALUES
            ('{contribA}', '{ownerA}', '{attraction}', '{sessionA}', 'k-a', 'desc a', '{emptyEvidence}'::jsonb, '{now:O}', 1),
            ('{contribB}', '{ownerB}', '{attraction}', '{sessionB}', 'k-b', 'desc b', '{emptyEvidence}'::jsonb, '{now:O}', 1);
            INSERT INTO andril_hobbies.flight_point_ledger
            (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id, entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
            VALUES
            ('{grantA}', '{ownerA}', '{contribA}', '{attraction}', 1, 1, 5, 'key-a', NULL, '{now:O}'),
            ('{grantB}', '{ownerB}', '{contribB}', '{attraction}', 1, 1, 5, 'key-b', NULL, '{now:O}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.flight_point_ledger', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_hobbies.map_private_media', 'SELECT')"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_hobbies TO "{fixture.RuntimeRole}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON andril_hobbies.flight_point_ledger,
                andril_hobbies.map_contributions,
                andril_hobbies.map_contribution_capture_sessions,
                andril_hobbies.map_private_media,
                andril_hobbies.map_moderation_receipts,
                andril_hobbies.map_attractions TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.hobbies_profile', '{ownerA}', true)", tx);

        // Restricted role sees only ownerA's ledger & contributions (never ownerB), and can still read public attractions.
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.flight_point_ledger", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.map_contributions", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_hobbies.map_attractions", tx));

        // Even with SQL DML grants, RLS blocks ledger DELETE and cross-owner reversal INSERT.
        Assert.Equal(0, await ExecCountAsync(runtime, $"DELETE FROM andril_hobbies.flight_point_ledger WHERE ledger_entry_id = '{grantA}'", tx));
        var deniedCrossReversal = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(runtime, $"""
            INSERT INTO andril_hobbies.flight_point_ledger
            (ledger_entry_id, owner_hobbies_module_profile_id, contribution_id, attraction_id, entry_type, reward_type, points_delta, idempotency_key, reversed_entry_id, created_at_utc)
            VALUES ('{Guid.NewGuid()}', '{ownerA}', '{contribA}', '{attraction}', 2, 1, -5, 'rev-cross', '{grantB}', '{now:O}')
            """, tx));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, deniedCrossReversal.SqlState);
        await tx.RollbackAsync();
    }

    [LocalPostgresFact]
    public async Task Accounts_RestrictedRole_EnforcesPublicRevocationSessionScopeAndDeniesAdminTables()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var accounts = fixture.OpenAccounts(fixture.OwnerConnection))
            await accounts.Database.MigrateAsync();

        var subjectA = Guid.NewGuid();
        var accountA = Guid.NewGuid();
        var accountB = Guid.NewGuid();
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts (id, supabase_user_id, created_at_utc, updated_at_utc)
            VALUES ('{accountA}', '{subjectA}', '{now:O}', '{now:O}'), ('{accountB}', '{Guid.NewGuid()}', '{now:O}', '{now:O}');
            INSERT INTO andril_identity.private_module_profiles (id, account_id, module, created_at_utc, display_name, canonical_display_name, visibility)
            VALUES
            ('{profileA}', '{accountA}', 'hobbies', '{now:O}', 'Alpha User', 'alpha user', 'private'),
            ('{profileB}', '{accountB}', 'hobbies', '{now:O}', 'Beta User', 'beta user', 'private');
            INSERT INTO andril_identity.account_privacy_settings
            (account_id, profile_discoverability, ghost_mode_enabled, direct_messaging_policy, allow_friend_requests, show_active_module, created_at_utc, updated_at_utc)
            VALUES ('{accountA}', 'private', true, 'none', false, false, '{now:O}', '{now:O}'),
                   ('{accountB}', 'private', true, 'none', false, false, '{now:O}', '{now:O}');
            """);

        foreach (var table in new[]
        {
            "accounts", "private_module_profiles", "account_profile_locations",
            "profile_additional_photos", "account_privacy_settings",
            "admin_permission_grants", "admin_permission_grant_audit"
        })
        {
            Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT has_table_privilege('public', 'andril_identity.{table}', 'SELECT')"));
            Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
                $"SELECT relrowsecurity FROM pg_catalog.pg_class WHERE oid = 'andril_identity.{table}'::regclass"));
        }

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_identity TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_identity.private_module_profiles,
                andril_identity.account_privacy_settings,
                andril_identity.admin_permission_grants TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.account', '{accountA}', true)", tx);

        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.private_module_profiles", tx));
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.account_privacy_settings", tx));
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_identity.admin_permission_grants", tx));
        await tx.CommitAsync();
    }

    [LocalPostgresFact]
    public async Task Economy_RestrictedRole_EnforcesPublicRevocationFinanceAccountsAndPreservesNoForceEntitlements()
    {
        await using var fixture = await RestrictedFixture.CreateAsync();
        await using (var accounts = fixture.OpenAccounts(fixture.OwnerConnection))
            await accounts.Database.MigrateAsync();
        await using (var economy = fixture.OpenEconomy(fixture.OwnerConnection))
            await economy.Database.MigrateAsync();

        var entitlementSql = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "install-canonical-entitlements.sql"));
        await fixture.ExecOwnerAsync(entitlementSql);
        // Re-run Harden migration grants/revocations idempotently after install script or run DDL check:
        await using (var economy = fixture.OpenEconomy(fixture.OwnerConnection))
        {
            await economy.Database.ExecuteSqlRawAsync("""
                SELECT pg_catalog.set_config('search_path', 'pg_catalog,public', false);
                """);
        }

        var accA = Guid.NewGuid();
        var accB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await fixture.ExecOwnerAsync($"""
            INSERT INTO andril_identity.accounts (id, supabase_user_id, created_at_utc, updated_at_utc)
            VALUES ('{accA}', '{Guid.NewGuid()}', '{now:O}', '{now:O}'), ('{accB}', '{Guid.NewGuid()}', '{now:O}', '{now:O}');
            INSERT INTO andril_economy.coin_wallets (account_id, balance, updated_at_utc)
            VALUES ('{accA}', 100, '{now:O}'), ('{accB}', 200, '{now:O}');
            """);

        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_schema_privilege('public', 'andril_economy', 'USAGE')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.coin_wallets', 'SELECT')"));
        Assert.False(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT has_table_privilege('public', 'andril_economy.coin_transactions', 'SELECT')"));

        // Hard invariant from install-canonical-entitlements.sql: premium_entitlements MUST stay RLS enabled WITHOUT FORCE.
        Assert.True(await fixture.ScalarAsync<bool>(fixture.OwnerConnection,
            "SELECT relrowsecurity AND NOT relforcerowsecurity FROM pg_catalog.pg_class WHERE oid = 'andril_economy.premium_entitlements'::regclass"));

        await fixture.ExecOwnerAsync($"""
            GRANT USAGE ON SCHEMA andril_economy TO "{fixture.RuntimeRole}";
            GRANT SELECT ON andril_economy.coin_wallets, andril_economy.coin_transactions, andril_economy.gift_transactions TO "{fixture.RuntimeRole}";
            """);

        await using var runtime = new NpgsqlConnection(fixture.RuntimeConnection);
        await runtime.OpenAsync();
        Assert.Equal(0L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.coin_wallets"));

        await using var tx = await runtime.BeginTransactionAsync();
        await ExecAsync(runtime, $"SELECT set_config('andril.finance_accounts', '{{{accA}}}', true)", tx);
        Assert.Equal(1L, await ScalarQueryAsync<long>(runtime, "SELECT count(*) FROM andril_economy.coin_wallets", tx));
        Assert.Equal(100L, await ScalarQueryAsync<long>(runtime, "SELECT balance FROM andril_economy.coin_wallets", tx));
        await tx.CommitAsync();
    }

    private static async Task<T> ScalarQueryAsync<T>(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        var val = await cmd.ExecuteScalarAsync();
        return (T)val!;
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> ExecCountAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return await cmd.ExecuteNonQueryAsync();
    }

    private sealed class RestrictedFixture : IAsyncDisposable
    {
        private readonly string _maintenance;
        private readonly string _dbName;
        private readonly string _ownerRole;
        private bool _createdDb;
        internal string RuntimeRole { get; }
        internal string OwnerConnection { get; }
        internal string RuntimeConnection { get; }

        private RestrictedFixture(string maintenance, string dbName, string ownerRole, string runtimeRole, string ownerConn, string runtimeConn)
        {
            _maintenance = maintenance;
            _dbName = dbName;
            _ownerRole = ownerRole;
            RuntimeRole = runtimeRole;
            OwnerConnection = ownerConn;
            RuntimeConnection = runtimeConn;
        }

        internal static async Task<RestrictedFixture> CreateAsync()
        {
            var raw = Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES");
            var settings = new NpgsqlConnectionStringBuilder(raw ?? throw new InvalidOperationException("ANDRIL_M2_TEST_POSTGRES is required."));
            if (settings.Host is not ("localhost" or "127.0.0.1" or "::1") || settings.Database != "postgres")
                throw new InvalidOperationException("Loopback disposable postgres maintenance DB is required.");

            settings.Pooling = false;
            settings.IncludeErrorDetail = false;
            var maintenance = settings.ConnectionString;
            var suffix = Guid.NewGuid().ToString("N");
            var dbName = $"andril_m2_test_{suffix}";
            var ownerRole = $"m2_migrate_{suffix}";
            var runtimeRole = $"m2_runtime_{suffix}";
            var ownerPw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var runtimePw = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

            await using var admin = new NpgsqlConnection(maintenance);
            await admin.OpenAsync();

            var createdDb = false;
            try
            {
                await using (var cmd = new NpgsqlCommand($"""
                    CREATE ROLE "{ownerRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{ownerPw}';
                    CREATE ROLE "{runtimeRole}" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{runtimePw}';
                    GRANT "{ownerRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    GRANT "{runtimeRole}" TO CURRENT_USER WITH SET TRUE, INHERIT FALSE;
                    """, admin))
                {
                    await cmd.ExecuteNonQueryAsync();
                }

                await using (var cmd = new NpgsqlCommand($"CREATE DATABASE \"{dbName}\" OWNER \"{ownerRole}\" TEMPLATE template0", admin))
                    await cmd.ExecuteNonQueryAsync();
                createdDb = true;

                var ownerBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = ownerRole, Password = ownerPw };
                var runtimeBuilder = new NpgsqlConnectionStringBuilder(maintenance) { Database = dbName, Username = runtimeRole, Password = runtimePw };
                var f = new RestrictedFixture(maintenance, dbName, ownerRole, runtimeRole, ownerBuilder.ConnectionString, runtimeBuilder.ConnectionString)
                {
                    _createdDb = createdDb
                };
                await f.ExecOwnerAsync($"REVOKE ALL ON DATABASE \"{dbName}\" FROM PUBLIC; GRANT CONNECT ON DATABASE \"{dbName}\" TO \"{runtimeRole}\";");
                return f;
            }
            catch
            {
                if (createdDb)
                    await DisposablePostgresCleanup.DrainAndDropAsync(maintenance, dbName, ownerRole, null);
                await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{runtimeRole}\"; DROP ROLE IF EXISTS \"{ownerRole}\";", admin);
                await drop.ExecuteNonQueryAsync();
                throw;
            }
        }

        internal async Task ExecOwnerAsync(string sql)
        {
            await using var conn = new NpgsqlConnection(OwnerConnection);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        internal async Task<T> ScalarAsync<T>(string connStr, string sql)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            return (T)(await cmd.ExecuteScalarAsync())!;
        }

        internal HobbiesGalleryDbContext OpenGallery(string conn) => new(
            new DbContextOptionsBuilder<HobbiesGalleryDbContext>().UseNpgsql(conn, HobbiesDatabaseOptions.ConfigureGalleryHistory).Options);

        internal HobbiesMapDbContext OpenMap(string conn) => new(
            new DbContextOptionsBuilder<HobbiesMapDbContext>().UseNpgsql(conn, HobbiesDatabaseOptions.ConfigureMapHistory).Options);

        internal AccountsDbContext OpenAccounts(string conn) => new(
            new DbContextOptionsBuilder<AccountsDbContext>().UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options);

        internal EconomyDbContext OpenEconomy(string conn) => new(
            new DbContextOptionsBuilder<EconomyDbContext>().UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory_Economy", "andril_economy")).Options);

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            if (_createdDb)
                await DisposablePostgresCleanup.DrainAndDropAsync(_maintenance, _dbName, _ownerRole, RuntimeConnection);

            await using var admin = new NpgsqlConnection(_maintenance);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{RuntimeRole}\"; DROP ROLE IF EXISTS \"{_ownerRole}\";", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
