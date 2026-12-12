using System.Security.Cryptography;
using System.Security.Claims;
using Andril.API.Authentication;
using Andril.Common.Accounts;
using Andril.Common.Accounts.Policies;
using Andril.Common.Accounts.StarterModules;
using Andril.Persistence.DbContexts;
using Andril.Persistence.Repositories.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

public sealed class AccountsRuntimeGrantPostgresTests
{
    private const string Issuer = "andril_accounts_grant_issuer";
    private const string Runtime = "andril_accounts_runtime";

    [LocalPostgresFact]
    public async Task HostedEightIdPrefix_UpgradeFailureRollsBackAndRetryClosesBroadPolicy()
    {
        await using var fixture = await LocalAccountDatabase.CreateAsync(
            "20261120152336_AddPrivateProfilePhotos");
        await using var owner = fixture.Open();
        Assert.Equal(8, (await owner.Database.GetAppliedMigrationsAsync()).Count());
        await owner.Database.ExecuteSqlRawAsync("""
            GRANT USAGE ON SCHEMA andril_identity TO andril_accounts_runtime;
            GRANT SELECT ON andril_identity.accounts TO andril_accounts_runtime;
            CREATE POLICY runtime_select ON andril_identity.accounts
                FOR SELECT TO andril_accounts_runtime USING (true);
            """);
        var now = DateTimeOffset.UtcNow;
        await owner.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
            VALUES ({Guid.NewGuid()},{Guid.NewGuid()},{now},{now}),
                   ({Guid.NewGuid()},{Guid.NewGuid()},{now},{now})
            """);
        var settings = new NpgsqlConnectionStringBuilder(
            owner.Database.GetDbConnection().ConnectionString) { Pooling = false };
        await using var runtime = await OpenRuntimeAsync(settings);
        Assert.Equal(2L, await Scalar<long>(runtime,
            "SELECT count(*) FROM andril_identity.accounts"));

        await owner.GetService<IMigrator>().MigrateAsync(
            "20261202090000_EconomyWebhookReplayLedger");
        Assert.Equal(2L, await Scalar<long>(runtime,
            "SELECT count(*) FROM andril_identity.accounts"));
        await owner.Database.ExecuteSqlRawAsync(
            "CREATE TABLE andril_identity.runtime_operation_grants (collision integer)");
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            owner.Database.MigrateAsync());
        Assert.Equal(PostgresErrorCodes.DuplicateTable, failure.SqlState);
        Assert.DoesNotContain("20261205010000_AccountsRuntimeOperationGrants",
            await owner.Database.GetAppliedMigrationsAsync());
        Assert.False(await owner.Database.SqlQueryRaw<bool>("""
            SELECT (to_regprocedure('andril_identity.runtime_grant_matches(uuid,text)') IS NOT NULL)
                AS "Value"
            """).SingleAsync());
        await owner.Database.ExecuteSqlRawAsync(
            "DROP TABLE andril_identity.runtime_operation_grants");
        await owner.Database.MigrateAsync();
        Assert.Contains("20261205010000_AccountsRuntimeOperationGrants",
            await owner.Database.GetAppliedMigrationsAsync());
        Assert.Equal(0L, await Scalar<long>(runtime,
            "SELECT count(*) FROM andril_identity.accounts"));
        await owner.Database.MigrateAsync();
        Assert.Equal(0L, await Scalar<long>(runtime,
            "SELECT count(*) FROM andril_identity.accounts"));
    }

    [LocalPostgresFact]
    public async Task RestrictedRuntime_RequiresIndependentBackendAndTransactionBoundGrant()
    {
        var maintenance = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES")) { Pooling = false };
        Assert.Equal("127.0.0.1", maintenance.Host);
        Assert.InRange(maintenance.Port, 1, 65535);
        Assert.Equal("postgres", maintenance.Database);
        var issuerPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var fixture = await LocalAccountDatabase.CreateAsync();
        var owner = fixture.Open();
        var dbName = new NpgsqlConnectionStringBuilder(owner.Database.GetDbConnection().ConnectionString).Database;
        Assert.Matches("^andril_m2_test_[0-9a-f]{32}$", dbName);
        maintenance.Database = dbName;
        var issuerCreated = false;
        var serviceRoleCreated = false;
        try
        {
            await using var setup = new NpgsqlConnection(maintenance.ConnectionString);
            await setup.OpenAsync();
            // Issuer and role name are constants; password is generated in memory
            // from base64 characters and never written to a log or source file.
            var issuerPreexisted = await Scalar<bool>(setup,
                $"SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{Issuer}')");
            if (!issuerPreexisted)
            {
                await Exec(setup,
                    $"CREATE ROLE {Issuer} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{issuerPassword}'");
                issuerCreated = true;
            }
            else
            {
                await Exec(setup,
                    $"ALTER ROLE {Issuer} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS PASSWORD '{issuerPassword}'");
            }

            var servicePreexisted = await Scalar<bool>(setup,
                "SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'service_role')");
            if (!servicePreexisted)
            {
                await Exec(setup,
                    "CREATE ROLE service_role NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS");
                serviceRoleCreated = true;
            }

            foreach (var policyRole in new[] { "anon", "authenticated" })
            {
                var policyPreexisted = await Scalar<bool>(setup,
                    $"SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{policyRole}')");
                if (!policyPreexisted)
                {
                    await Exec(setup,
                        $"CREATE ROLE {policyRole} NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOBYPASSRLS");
                }
            }

            if (UsesCiRuntimeLogin)
                await Exec(setup, "GRANT service_role TO CURRENT_USER WITH SET TRUE, INHERIT FALSE");
            await Exec(setup, $"GRANT CONNECT ON DATABASE \"{dbName}\" TO {Issuer}");
            await Exec(setup, $"""
                GRANT USAGE ON SCHEMA andril_identity TO {Runtime}, {Issuer};
                GRANT SELECT, INSERT ON andril_identity.accounts,
                    andril_identity.account_language_preferences,
                    andril_identity.account_demographics,
                    andril_identity.account_policy_records,
                    andril_identity.account_starter_memberships TO {Runtime};
                GRANT SELECT ON andril_identity.private_module_profiles TO {Runtime};
                GRANT INSERT (id,account_id,module,created_at_utc)
                    ON andril_identity.private_module_profiles TO {Runtime};
                GRANT UPDATE (language,updated_at_utc)
                    ON andril_identity.account_language_preferences TO {Runtime};
                GRANT UPDATE (updated_at_utc) ON andril_identity.accounts TO {Runtime};
                GRANT UPDATE (date_of_birth,gender,updated_at_utc)
                    ON andril_identity.account_demographics TO {Runtime};
                GRANT UPDATE (display_name,bio,visibility)
                    ON andril_identity.private_module_profiles TO {Runtime};
                GRANT EXECUTE ON FUNCTION
                    andril_identity.runtime_grant_matches(uuid,text),
                    andril_identity.runtime_account_grant_matches(uuid,text) TO {Runtime};
                GRANT EXECUTE ON FUNCTION
                    andril_identity.issue_runtime_operation_grant(uuid,text,integer,bigint) TO {Issuer};
                CREATE POLICY runtime_select ON andril_identity.accounts
                    FOR SELECT TO {Runtime} USING (true);
                CREATE POLICY runtime_select ON andril_identity.account_language_preferences
                    FOR SELECT TO {Runtime} USING (true);
                CREATE POLICY runtime_select ON andril_identity.private_module_profiles
                    FOR SELECT TO {Runtime} USING (true);
                """);

            var subjectA = Guid.NewGuid();
            var subjectB = Guid.NewGuid();
            var accountA = Guid.NewGuid();
            var accountB = Guid.NewGuid();
            var profileA = Guid.NewGuid();
            var profileOtherModule = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await owner.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES ({accountA},{subjectA},{now},{now}),({accountB},{subjectB},{now},{now});
                INSERT INTO andril_identity.account_language_preferences
                    (account_id,language,created_at_utc,updated_at_utc)
                VALUES ({accountA},'en',{now},{now}),({accountB},'en',{now},{now});
                INSERT INTO andril_identity.private_module_profiles
                    (id,account_id,module,created_at_utc)
                VALUES ({profileA},{accountA},'learning',{now}),
                       ({profileOtherModule},{accountA},'social',{now});
                """);

            await using var runtime = await OpenRuntimeAsync(maintenance);
            Assert.Equal(Runtime, await Scalar<string>(runtime, "SELECT session_user"));
            Assert.Equal(0L, await Scalar<long>(runtime, "SELECT count(*) FROM andril_identity.accounts"));
            await Exec(runtime, $"SELECT set_config('andril.subject','{subjectB}',false),set_config('andril.account','{accountB}',false),set_config('andril.module','social',false)");
            Assert.Equal(0L, await Scalar<long>(runtime, "SELECT count(*) FROM andril_identity.accounts"));
            Assert.False(await Scalar<bool>(runtime,
                "SELECT has_table_privilege(current_user,'andril_identity.\"__EFMigrationsHistory\"','SELECT')"));
            Assert.False(await Scalar<bool>(runtime,
                "SELECT has_table_privilege(current_user,'andril_identity.private_profile_photos','SELECT')"));
            Assert.False(await Scalar<bool>(runtime,
                "SELECT has_function_privilege(current_user,'andril_identity.issue_runtime_operation_grant(uuid,text,integer,bigint)','EXECUTE')"));
            Assert.False(await Scalar<bool>(runtime,
                "SELECT has_table_privilege(current_user,'andril_identity.runtime_operation_grants','SELECT,INSERT,UPDATE,DELETE')"));

            await using var tx = await runtime.BeginTransactionAsync();
            var backend = await Scalar<int>(runtime, "SELECT pg_backend_pid()", tx);
            var transactionId = await Scalar<long>(runtime, "SELECT txid_current()", tx);
            var issuerSettings = new NpgsqlConnectionStringBuilder(maintenance.ConnectionString)
            {
                Username = Issuer, Password = issuerPassword, Passfile = "", Pooling = false
            };
            await using var issuer = new NpgsqlConnection(issuerSettings.ConnectionString);
            await issuer.OpenAsync();
            Assert.Equal(Issuer, await Scalar<string>(issuer, "SELECT session_user"));
            Assert.False(await Scalar<bool>(issuer,
                "SELECT has_table_privilege(current_user,'andril_identity.runtime_operation_grants','SELECT,INSERT,UPDATE,DELETE')"));
            Assert.False(await Scalar<bool>(issuer,
                "SELECT has_table_privilege(current_user,'andril_identity.accounts','SELECT,INSERT,UPDATE,DELETE')"));
            await using var issue = new NpgsqlCommand("SELECT andril_identity.issue_runtime_operation_grant(@s,@m,@p,@t)", issuer);
            issue.Parameters.AddWithValue("s", subjectA);
            issue.Parameters.AddWithValue("m", "learning");
            issue.Parameters.AddWithValue("p", backend);
            issue.Parameters.AddWithValue("t", transactionId);
            var token = Assert.IsType<Guid>(await issue.ExecuteScalarAsync());
            await Exec(runtime, $"SELECT set_config('andril.accounts_grant','{token}',true)", tx);
            Assert.Equal(subjectA, await Scalar<Guid>(runtime,
                "SELECT supabase_user_id FROM andril_identity.accounts", tx));
            Assert.Equal(accountA, await Scalar<Guid>(runtime,
                "SELECT account_id FROM andril_identity.account_language_preferences", tx));
            Assert.Equal("learning", await Scalar<string>(runtime,
                "SELECT module FROM andril_identity.private_module_profiles", tx));
            await Exec(runtime, $"SELECT set_config('andril.subject','{subjectB}',true),set_config('andril.account','{accountB}',true),set_config('andril.module','social',true)", tx);
            Assert.Equal(subjectA, await Scalar<Guid>(runtime,
                "SELECT supabase_user_id FROM andril_identity.accounts", tx));
            Assert.Equal("learning", await Scalar<string>(runtime,
                "SELECT module FROM andril_identity.private_module_profiles", tx));
            await Exec(runtime, "UPDATE andril_identity.account_language_preferences SET language='ta'", tx);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => Exec(runtime,
                "UPDATE andril_identity.account_language_preferences SET created_at_utc=clock_timestamp()", tx));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            await tx.RollbackAsync();

            // The same pooled backend may still carry a session-level token value.
            // The transaction-bound grant cannot be replayed in a later transaction.
            await Exec(runtime, $"SELECT set_config('andril.accounts_grant','{token}',false)");
            await using var later = await runtime.BeginTransactionAsync();
            Assert.Equal(0L, await Scalar<long>(runtime,
                "SELECT count(*) FROM andril_identity.accounts", later));
            await later.RollbackAsync();
            await Exec(runtime, "RESET andril.accounts_grant; RESET andril.subject; RESET andril.account; RESET andril.module");

            // Exercise the production command interceptor on the same restricted
            // backend, including a nontransactional read and pooled identity switch.
            var accessor = new HttpContextAccessor();
            void SelectIdentity(Guid subject)
            {
                var context = new DefaultHttpContext();
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", subject.ToString()), new Claim("role", "authenticated"),
                     new Claim("is_anonymous", "false")], "verified-bearer"));
                context.Features.Set(new ConfirmedIdentityFeature(subject));
                accessor.HttpContext = context;
            }
            var runtimeConfig = new NpgsqlConnectionStringBuilder(maintenance.ConnectionString)
            {
                Username = Runtime, Password = UsesCiRuntimeLogin ? CiRuntimePassword() : "", Passfile = ""
            };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:AndrilAccounts"] = runtimeConfig.ConnectionString,
                    ["ConnectionStrings:AndrilAccountsGrantIssuer"] = issuerSettings.ConnectionString
                }).Build();
            var interceptor = new AccountsRuntimeGrantInterceptor(accessor, configuration);
            await using (var accountDb = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
                .UseNpgsql(runtime, contextOwnsConnection: false)
                .AddInterceptors(interceptor, new AccountsRuntimeTransactionInterceptor(interceptor)).Options))
            {
                var repository = new AccountRepository(accountDb);
                SelectIdentity(subjectA);
                Assert.Equal(accountA, (await repository.FindBySubjectAsync(subjectA))?.Id);
                Assert.Null(await repository.FindBySubjectAsync(subjectB));
                SelectIdentity(subjectB);
                Assert.Equal(accountB, (await repository.FindBySubjectAsync(subjectB))?.Id);
                Assert.Null(await repository.FindBySubjectAsync(subjectA));
                var subjectC = Guid.NewGuid();
                SelectIdentity(subjectC);
                var created = await repository.GetOrCreateAsync(subjectC, now);
                Assert.Equal(subjectC, created.SupabaseUserId);
                Assert.Equal(created.Id, (await repository.GetOrCreateAsync(subjectC, now.AddMinutes(1))).Id);
                var preferences = new LanguagePreferenceRepository(accountDb);
                Assert.Equal("ta", (await preferences.WriteAsync(created.Id, "ta", false, now)).Language);
                Assert.Equal("ta", (await preferences.FindAsync(created.Id))?.Language);
                Assert.Null(await preferences.FindAsync(accountB));
                var demographics = new AccountDemographicsRepository(accountDb);
                Assert.Equal(created.Id, (await demographics.SaveAsync(created.Id,
                    new DateOnly(2000, 1, 1), "other", now)).AccountId);
                Assert.Null(await demographics.FindAsync(accountB));
                var policyRecords = new AccountPolicyRepository(accountDb);
                await policyRecords.AppendAsync(created.Id,
                    [new(PolicyActions.TermsAgreed, "v1"),
                     new(PolicyActions.PrivacyAcknowledged, "v1")], now);
                Assert.Equal(2, (await policyRecords.ReadAsync(created.Id)).Count);
                Assert.Empty(await policyRecords.ReadAsync(accountB));
                var starter = new StarterModuleRepository(accountDb);
                var selection = await starter.SelectAsync(created.Id,
                    _ => StarterMembership.Create(created.Id, "learning", false, now));
                Assert.Equal("learning", selection.Membership?.Module);
                var profile = await new PrivateProfileRepository(accountDb).GetOrCreateAsync(
                    created.Id, "learning", _ => { }, TimeProvider.System);
                Assert.Equal(created.Id, profile.AccountId);
                Assert.Equal("learning", profile.Module);
                // A transaction snapshot is established by the interceptor before
                // the separate issuer commits its grant. Exercise repeated reads
                // through the actual restricted runtime and production interceptor.
                foreach (var isolation in new[] { System.Data.IsolationLevel.RepeatableRead,
                    System.Data.IsolationLevel.Serializable })
                {
                    SelectIdentity(subjectA);
                    await using var strong = await accountDb.Database.BeginTransactionAsync(isolation);
                    Assert.Equal(accountA, (await repository.FindBySubjectAsync(subjectA))?.Id);
                    Assert.Null(await repository.FindBySubjectAsync(subjectB));
                    Assert.Equal(accountA, (await repository.FindBySubjectAsync(subjectA))?.Id);
                    await strong.RollbackAsync();
                }
                accessor.HttpContext!.Features.Set<ConfirmedIdentityFeature>(null!);
                await Assert.ThrowsAsync<AccountStoreUnavailableException>(() =>
                    repository.FindBySubjectAsync(subjectC));
            }
            // The actual runtime login above must have session_user == Runtime.
            // For the NOLOGIN API roles, test their effective ACLs on a separate
            // fixture connection. SET ROLE is sufficient for these ACL checks,
            // but is deliberately never used to impersonate the Accounts runtime.
            await using (var deniedConnection = new NpgsqlConnection(maintenance.ConnectionString))
            {
                await deniedConnection.OpenAsync();
                foreach (var deniedRole in new[] { "anon", "authenticated", "service_role" })
                {
                    await Exec(deniedConnection, UsesCiRuntimeLogin
                        ? $"SET ROLE {deniedRole}" : $"SET SESSION AUTHORIZATION {deniedRole}");
                    try
                    {
                        Assert.Equal(deniedRole, await Scalar<string>(deniedConnection, "SELECT current_user"));
                        Assert.False(await Scalar<bool>(deniedConnection,
                            "SELECT has_schema_privilege(current_user,'andril_identity','USAGE')"));
                        var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
                            Scalar<long>(deniedConnection, "SELECT count(*) FROM andril_identity.accounts"));
                        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, blocked.SqlState);
                    }
                    finally
                    {
                        await Exec(deniedConnection, UsesCiRuntimeLogin ? "RESET ROLE" : "RESET SESSION AUTHORIZATION");
                    }
                }
            }

            var downgrade = await Assert.ThrowsAsync<PostgresException>(() =>
                owner.GetService<IMigrator>().MigrateAsync(
                    "20261202090000_EconomyWebhookReplayLedger"));
            Assert.Equal(PostgresErrorCodes.RaiseException, downgrade.SqlState);
            Assert.Contains("20261205010000_AccountsRuntimeOperationGrants",
                await owner.Database.GetAppliedMigrationsAsync());
            await owner.Database.MigrateAsync();
            Assert.Contains("20261205010000_AccountsRuntimeOperationGrants",
                await owner.Database.GetAppliedMigrationsAsync());
            await owner.Database.MigrateAsync();
        }
        finally
        {
            await owner.DisposeAsync();
            await fixture.DisposeAsync();
            if (issuerCreated || serviceRoleCreated)
            {
                maintenance.Database = "postgres";
                await using var admin = new NpgsqlConnection(maintenance.ConnectionString);
                await admin.OpenAsync();
                if (issuerCreated) await Exec(admin, $"DROP ROLE {Issuer}");
                if (serviceRoleCreated) await Exec(admin, "DROP ROLE service_role");
            }
        }
    }

    private static bool UsesCiRuntimeLogin =>
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    private static string CiRuntimePassword() =>
        Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_ACCOUNTS_RUNTIME_PASSWORD")
        is { Length: 64 } password && password.All(Uri.IsHexDigit)
            ? password : throw new InvalidOperationException("Disposable Accounts runtime credential unavailable.");

    private static async Task<NpgsqlConnection> OpenRuntimeAsync(NpgsqlConnectionStringBuilder maintenance)
    {
        var settings = new NpgsqlConnectionStringBuilder(maintenance.ConnectionString)
        {
            Pooling = false,
            IncludeErrorDetail = false
        };
        if (UsesCiRuntimeLogin)
        {
            if (settings.Host != "127.0.0.1" || settings.Port != 55432 ||
                settings.Username != "andril_qa_fixture" ||
                !System.Text.RegularExpressions.Regex.IsMatch(settings.Database ?? "", "^andril_m2_test_[0-9a-f]{32}$"))
                throw new InvalidOperationException("Unexpected disposable CI runtime target.");
            settings.Username = Runtime;
            settings.Password = CiRuntimePassword();
            settings.Passfile = "";
        }
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync();
            if (!UsesCiRuntimeLogin)
            {
                // Retain the previously verified local superuser rehearsal path.
                // Never use SET ROLE as a substitute for the real session identity.
                Assert.True(await Scalar<bool>(connection,
                    "SELECT rolsuper FROM pg_roles WHERE rolname = session_user"));
                await Exec(connection, $"SET SESSION AUTHORIZATION {Runtime}");
            }
            Assert.Equal(Runtime, await Scalar<string>(connection, "SELECT session_user"));
            Assert.True(await Scalar<bool>(connection, """
                SELECT NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb
                    AND NOT rolcreaterole AND NOT rolinherit
                FROM pg_roles WHERE rolname = session_user
                """));
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task Exec(NpgsqlConnection connection, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(NpgsqlConnection connection, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        return (T)(await command.ExecuteScalarAsync())!;
    }
}
