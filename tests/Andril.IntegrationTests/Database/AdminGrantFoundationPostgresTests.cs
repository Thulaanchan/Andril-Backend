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

    [LocalPostgresFact]
    public async Task ExpiredAndSuspendedGrantsNeverAuthorizeModuleAccess()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject = Guid.NewGuid();
            var account = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now);
                INSERT INTO andril_identity.admin_permission_grants(
                  subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@past,@expiry,NULL);
                """, db))
            {
                seed.Parameters.AddWithValue("account", account);
                seed.Parameters.AddWithValue("subject", subject);
                seed.Parameters.AddWithValue("now", now);
                seed.Parameters.AddWithValue("past", now.AddDays(-2));
                seed.Parameters.AddWithValue("expiry", now.AddDays(-1));
                await seed.ExecuteNonQueryAsync();
            }

            async Task<bool> Read(string permission, string scope)
            {
                await using var query = new NpgsqlCommand(
                    "SELECT andril_identity.admin_permission_current(@subject,@permission,@scope)", db);
                query.Parameters.AddWithValue("subject",subject);
                query.Parameters.AddWithValue("permission",permission);
                query.Parameters.AddWithValue("scope",scope);
                return await query.ExecuteScalarAsync() is true;
            }

            Assert.False(await Read("moderation.case.read", "hobbies"));
            await using (var renewal = new NpgsqlCommand("""
                UPDATE andril_identity.admin_permission_grants
                SET expires_at_utc=@expiry,revision=revision+1
                WHERE subject_id=@subject AND module_scope='hobbies'
                """, db))
            {
                renewal.Parameters.AddWithValue("expiry", now.AddDays(1));
                renewal.Parameters.AddWithValue("subject",subject);
                Assert.Equal(1,await renewal.ExecuteNonQueryAsync());
            }
            Assert.True(await Read("moderation.case.read", "hobbies"));
            Assert.False(await Read("moderation.case.read", "learning"));
            Assert.False(await Read("moderation.case.read", "social"));
            Assert.False(await Read("moderation.case.read", ""));
            await using (var suspend = new NpgsqlCommand("""
                UPDATE andril_identity.account_owner_states
                SET state='Suspended',revision=revision+1,changed_at_utc=@changed
                WHERE account_id=@account
                """, db))
            {
                suspend.Parameters.AddWithValue("account",account);
                suspend.Parameters.AddWithValue("changed",now.AddSeconds(1));
                Assert.Equal(1,await suspend.ExecuteNonQueryAsync());
            }
            Assert.False(await Read("moderation.case.read","hobbies"));
        });
    }

    [LocalPostgresFact]
    public async Task DuplicateAuditKeyCannotOverwriteAndFailedTransactionLeavesNoGrant()
    {
        await WithDisposableDatabase(async connection =>
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            var subject=Guid.NewGuid();
            var account=Guid.NewGuid();
            var operatorSubject=Guid.NewGuid();
            var operatorAccount=Guid.NewGuid();
            var requestKey=Guid.NewGuid();
            var now=DateTimeOffset.UtcNow;
            await using (var seed = new NpgsqlCommand("""
                INSERT INTO andril_identity.accounts(id,supabase_user_id,created_at_utc,updated_at_utc)
                VALUES (@account,@subject,@now,@now),
                       (@operatorAccount,@operatorSubject,@now,@now);
                INSERT INTO andril_identity.account_owner_states(account_id,state,revision,changed_at_utc)
                VALUES (@account,'Active',1,@now),(@operatorAccount,'Active',1,@now);
                """, db))
            {
                seed.Parameters.AddWithValue("account",account);
                seed.Parameters.AddWithValue("subject",subject);
                seed.Parameters.AddWithValue("operatorAccount",operatorAccount);
                seed.Parameters.AddWithValue("operatorSubject",operatorSubject);
                seed.Parameters.AddWithValue("now",now);
                await seed.ExecuteNonQueryAsync();
            }

            // Simulate an operation that wrote a grant but lost operator authority
            // before its audit could be committed.
            await using(var tx=await db.BeginTransactionAsync())
            {
                await using var grant=new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grants(
                      subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                    VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@expiry,NULL)
                    """,db,tx);
                grant.Parameters.AddWithValue("subject",subject);
                grant.Parameters.AddWithValue("now",now);
                grant.Parameters.AddWithValue("expiry",now.AddHours(1));
                Assert.Equal(1,await grant.ExecuteNonQueryAsync());
                await tx.RollbackAsync();
            }

            await using(var missing=new NpgsqlCommand("""
                SELECT COUNT(*) FROM andril_identity.admin_permission_grants
                WHERE subject_id=@subject
                """,db))
            {
                missing.Parameters.AddWithValue("subject",subject);
                Assert.Equal(0L,Convert.ToInt64(await missing.ExecuteScalarAsync()));
            }

            // Insert only into this disposable test database: no runtime authority activation.
            await using(var seedGrant=new NpgsqlCommand("""
                INSERT INTO andril_identity.admin_permission_grants(
                  subject_id,permission,module_scope,active,revision,granted_at_utc,expires_at_utc,revoked_at_utc)
                VALUES (@subject,'moderation.case.read','hobbies',true,1,@now,@expiry,NULL)
                """,db))
            {
                seedGrant.Parameters.AddWithValue("subject",subject);
                seedGrant.Parameters.AddWithValue("now",now);
                seedGrant.Parameters.AddWithValue("expiry",now.AddHours(1));
                await seedGrant.ExecuteNonQueryAsync();
            }

            async Task InsertAudit(string hash)
            {
                await using var audit=new NpgsqlCommand("""
                    INSERT INTO andril_identity.admin_permission_grant_audit(
                      request_key,subject_id,operator_subject_id,permission,module_scope,
                      operation,intent_hash,resulting_revision,recorded_at_utc)
                    VALUES(@key,@subject,@operator,'moderation.case.read','hobbies',
                      'Grant',@hash,1,@now)
                    """,db);
                audit.Parameters.AddWithValue("key",requestKey);
                audit.Parameters.AddWithValue("subject",subject);
                audit.Parameters.AddWithValue("operator",operatorSubject);
                audit.Parameters.AddWithValue("hash",hash);
                audit.Parameters.AddWithValue("now",now);
                await audit.ExecuteNonQueryAsync();
            }
            await InsertAudit(new string('A',64));
            var duplicate=await Assert.ThrowsAsync<PostgresException>(
                () => InsertAudit(new string('B',64)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation,duplicate.SqlState);
            await using var read=new NpgsqlCommand(
                "SELECT intent_hash FROM andril_identity.admin_permission_grant_audit WHERE request_key=@key",db);
            read.Parameters.AddWithValue("key",requestKey);
            Assert.Equal(new string('A',64),await read.ExecuteScalarAsync());
        });
    }

    private static async Task WithDisposableDatabase(Func<string,Task> body)
    {
        var raw=Environment.GetEnvironmentVariable("ANDRIL_M2_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Explicit M2 disposable PostgreSQL is required.");
        var settings=new NpgsqlConnectionStringBuilder(raw);
        if (settings.Host is not ("127.0.0.1" or "localhost" or "::1") ||
            settings.Database != "postgres")
            throw new InvalidOperationException("Only loopback postgres maintenance database is allowed.");
        settings.Host="127.0.0.1";
        settings.Pooling=false;
        settings.IncludeErrorDetail=false;
        await using var admin=new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using(var guard=new NpgsqlCommand(
            "SELECT inet_server_addr() IN ('127.0.0.1'::inet, '::1'::inet)",admin))
            if(await guard.ExecuteScalarAsync() is not true)
                throw new InvalidOperationException("Non-loopback PostgreSQL rejected.");
        var dbname="andril_m6_admin_test_"+Guid.NewGuid().ToString("N");
        await using(var create=new NpgsqlCommand($"CREATE DATABASE \"{dbname}\" TEMPLATE template0",admin))
            await create.ExecuteNonQueryAsync();
        try
        {
            settings.Database=dbname;
            var conn=settings.ConnectionString;
            await using(var ctx=new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>()
                .UseNpgsql(conn,o=>o.MigrationsHistoryTable("__EFMigrationsHistory","andril_identity")).Options))
                await ctx.Database.MigrateAsync();
            await body(conn);
        }
        finally
        {
            await using var cleanup=new NpgsqlCommand($"DROP DATABASE \"{dbname}\"",admin);
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
