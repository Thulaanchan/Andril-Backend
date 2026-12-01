using Andril.Persistence.DbContexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Andril.IntegrationTests.Database;

/// <summary>Real disposable PostgreSQL verification only. No shared/production databases.
/// Uses the existing M2 local test opt-in and its verified account migration chain.
/// </summary>
public sealed class AdminGrantFoundationPostgresTests
{
    [LocalPostgresFact]
    public async Task GrantReadEnforcesModuleRevocationAccountStateAndAuditImmutability()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject = Guid.NewGuid();
            var account = Guid.NewGuid();
            var operatorSubject = Guid.NewGuid();
            var operatorAccount = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now),
                       (@operator_account,@operator_subject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now),(@operator_account,'Active',1,@now);
                """,db))
            {
                seed.Parameters.AddWithValue("account",account);
                seed.Parameters.AddWithValue("subject",subject);
                seed.Parameters.AddWithValue("operator_account",operatorAccount);
                seed.Parameters.AddWithValue("operator_subject",operatorSubject);
                seed.Parameters.AddWithValue("now",now);
                await seed.ExecuteNonQueryAsync();
            }

            async Task<bool> Allowed(string permission,string scope)
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT andril_identity.admin_permission_current(@subject,@permission,@scope)",db);
                cmd.Parameters.AddWithValue("subject",subject);
                cmd.Parameters.AddWithValue("permission",permission);
                cmd.Parameters.AddWithValue("scope",scope);
                return await cmd.ExecuteScalarAsync() is true;
            }
            Assert.False(await Allowed("moderation.case.read","hobbies"));

            await using (var grant = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grants(
                    subject_id,permission,module_scope,active,revision,
                    granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@until,NULL)
                """,db))
            {
                grant.Parameters.AddWithValue("subject",subject);
                grant.Parameters.AddWithValue("now",now);
                grant.Parameters.AddWithValue("until",now.AddHours(1));
                await grant.ExecuteNonQueryAsync();
            }
            Assert.True(await Allowed("moderation.case.read","hobbies"));
            Assert.False(await Allowed("moderation.case.read","learning"));
            Assert.False(await Allowed("moderation.case.read","social"));
            Assert.False(await Allowed("moderation.case.write","hobbies"));

            var key=Guid.NewGuid();
            await using (var audit = new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grant_audit(
                    request_key,subject_id,operator_subject_id,permission,module_scope,
                    operation,intent_hash,resulting_revision,recorded_at_utc)
                VALUES(@key,@subject,@operator,'moderation.case.read','hobbies',
                       'Grant',@hash,1,@now)
                """,db))
            {
                audit.Parameters.AddWithValue("key",key);
                audit.Parameters.AddWithValue("subject",subject);
                audit.Parameters.AddWithValue("operator",operatorSubject);
                audit.Parameters.AddWithValue("hash",new string('A',64));
                audit.Parameters.AddWithValue("now",now);
                await audit.ExecuteNonQueryAsync();
            }
            await using (var mutate = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grant_audit
                   SET operation = 'Revoke' WHERE request_key=@key
                """,db))
            {
                mutate.Parameters.AddWithValue("key",key);
                var error=await Assert.ThrowsAsync<PostgresException>(()=>mutate.ExecuteNonQueryAsync());
                Assert.Equal("55000",error.SqlState);
            }

            await using (var revoke = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grants
                   SET active=false,revoked_at_utc=@now,revision=revision+1
                 WHERE subject_id=@subject AND permission='moderation.case.read'
                   AND module_scope='hobbies'
                """,db))
            {
                revoke.Parameters.AddWithValue("subject",subject);
                revoke.Parameters.AddWithValue("now",now);
                await revoke.ExecuteNonQueryAsync();
            }
            Assert.False(await Allowed("moderation.case.read","hobbies"));
        });
    }

    [Fact]
    public async Task RejectsNonLoopbackAndNonDisposableConnectionTargets()
    {
        foreach (var valid in new[]
        {
            "Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres",
            "Host=localhost;Port=54320;Database=postgres;Username=postgres",
            "Host=::1;Port=5432;Database=postgres;Username=postgres"
        })
        {
            var builder = ValidateLoopbackMaintenanceConnection(valid);
            Assert.False(builder.Pooling);
            Assert.False(builder.IncludeErrorDetail);
        }

        foreach (var unsafeTarget in new[]
        {
            null,
            "",
            "Host=db.example.invalid;Port=5432;Database=postgres;Username=postgres",
            "Host=172.17.0.2;Port=5432;Database=postgres;Username=postgres",
            "Host=127.0.0.1;Port=5432;Database=andril_prod;Username=postgres",
            "Host=127.0.0.1;Port=5432;Database=postgres"
        })
        {
            Assert.Throws<InvalidOperationException>(() => ValidateLoopbackMaintenanceConnection(unsafeTarget));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => DisposablePostgresCleanup.DrainAndDropAsync(
            "Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres",
            "andril_m6_admin_test_unexpected"));
    }

    internal static NpgsqlConnectionStringBuilder ValidateLoopbackMaintenanceConnection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("Explicit M2 disposable PostgreSQL is required.");
        var settings = new NpgsqlConnectionStringBuilder(raw);
        if (settings.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            settings.Database != "postgres" ||
            string.IsNullOrWhiteSpace(settings.Username))
            throw new InvalidOperationException("Only loopback postgres maintenance database is allowed.");
        settings.Pooling = false;
        settings.IncludeErrorDetail = false;
        return settings;
    }

    private static async Task WithDisposableDatabase(Func<string,Task> body)
    {
        var settings = ValidateLoopbackMaintenanceConnection(Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES"));
        var adminConnection = settings.ConnectionString;
        var dbname = "andril_m2_test_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(adminConnection))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{dbname}\" TEMPLATE template0", admin);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            settings.Database = dbname;
            var conn = settings.ConnectionString;
            await using (var ctx = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
                .UseNpgsql(conn, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "andril_identity")).Options))
                await ctx.Database.MigrateAsync();
            await body(conn);
        }
        finally
        {
            await DisposablePostgresCleanup.DrainAndDropAsync(adminConnection, dbname);
        }
    }
}
